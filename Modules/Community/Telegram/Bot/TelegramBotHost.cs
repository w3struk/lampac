#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Telegram.Auth;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Notify;

namespace Telegram.Bot
{
    /// <summary>Один клиент, один GetUpdates. Второй бот на тот же токен даёт 409.</summary>
    public sealed class TelegramBotHost : BackgroundService
    {
        const int Limit = 100;
        const int TimeoutSeconds = 50;

        public static ITelegramBotClient? Bot { get; private set; }

        protected override async Task ExecuteAsync(CancellationToken ct)
        {
            // Цикл уведомлений живёт всё время: он сам смотрит на notifyEnabled и интервал.
            _ = Task.Run(() => NotifyLoopAsync(ct), ct);

            string? token = null;
            long[] adminIds = Array.Empty<long>();
            int? offset = null;

            while (!ct.IsCancellationRequested)
            {
                var conf = ModInit.conf;
                string current = conf.enable == true ? (conf.bot_token ?? "").Trim() : "";

                if (current.Length == 0)
                {
                    if (token != null)
                    {
                        Console.WriteLine("[Telegram] бот остановлен (enable=false или пустой токен)");
                        token = null;
                        adminIds = Array.Empty<long>();
                        offset = null;
                        Bot = null;
                    }

                    try { await Task.Delay(5000, ct); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }

                ITelegramBotClient bot;

                if (!string.Equals(token, current, StringComparison.Ordinal))
                {
                    if (token != null)
                        Console.WriteLine("[Telegram] токен изменился — пересоздаю клиента");

                    bot = new TelegramBotClient(current);
                    Bot = bot;
                    token = current;
                    adminIds = Array.Empty<long>();
                    offset = null;

                    try
                    {
                        var me = await bot.GetMe(ct);
                        ModInit.SetResolvedBotUsername(me.Username);
                        Console.WriteLine($"[Telegram] бот @{conf.bot_username} запущен");
                    }
                    catch (Exception ex)
                    {
                        FileLog.Write("[Telegram] getMe failed", ex);
                        Console.WriteLine("[Telegram] поллер запущен (getMe не ответил)");
                    }

                    await ConfigureCommands(bot, ct);
                    adminIds = conf.admin_ids ?? Array.Empty<long>();
                }
                else
                {
                    bot = Bot!;

                    long[] ids = conf.admin_ids ?? Array.Empty<long>();
                    if (!ids.SequenceEqual(adminIds))
                    {
                        await SyncAdminScopes(bot, adminIds, ids, ct);
                        adminIds = ids;
                    }
                }

                Update[] updates;

                try
                {
                    updates = await bot.GetUpdates(
                        offset,
                        limit: Limit,
                        timeout: TimeoutSeconds,
                        allowedUpdates: new[] { UpdateType.Message, UpdateType.EditedMessage, UpdateType.CallbackQuery },
                        cancellationToken: ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    FileLog.Write("[Telegram] GetUpdates error", ex);
                    try { await Task.Delay(5000, ct); } catch (OperationCanceledException) { break; }
                    continue;
                }

                foreach (var update in updates)
                {
                    offset = update.Id + 1;

                    try
                    {
                        await UpdateRouter.RouteAsync(bot, update, ct);
                    }
                    catch (Exception ex)
                    {
                        FileLog.Write("[Telegram] route error", ex);

                        // Иначе кнопка остаётся в «часиках»: меню и подписки успевают
                        // отправить несколько сообщений до ответа.
                        if (update.CallbackQuery is { } cb)
                        {
                            try { await bot.AnswerCallbackQuery(cb.Id, "Ошибка. Попробуйте ещё раз.", cancellationToken: ct); }
                            catch (Exception ackEx) { FileLog.Write("[Telegram] callback ack failed", ackEx); }
                        }
                    }
                }
            }

            Bot = null;
        }

        /// <summary>Убирает scope снятых админов и переустанавливает команды текущим.</summary>
        static async Task SyncAdminScopes(ITelegramBotClient bot, long[] previous, long[] current, CancellationToken ct)
        {
            foreach (long removed in previous.Except(current))
            {
                try
                {
                    await bot.DeleteMyCommands(scope: new BotCommandScopeChat { ChatId = removed }, cancellationToken: ct);
                }
                catch (Exception ex)
                {
                    FileLog.Write($"[Telegram] DeleteMyCommands failed for {removed}", ex);
                }
            }

            await ConfigureCommands(bot, ct);
        }

        /// <summary>
        /// Первый прогон через 2 минуты, дальше — `notify.check_interval_minutes`. Свой экземпляр
        /// хранилища и клиентов на прогон (см. NotifyChecker.CheckAll), поэтому поллер не ждёт.
        /// </summary>
        static async Task NotifyLoopAsync(CancellationToken ct)
        {
            try { await Task.Delay(TimeSpan.FromMinutes(2), ct); }
            catch (OperationCanceledException) { return; }

            while (!ct.IsCancellationRequested)
            {
                if (ModInit.notifyEnabled)
                {
                    try
                    {
                        await NotifyChecker.CheckAll(null, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                    catch (Exception ex)
                    {
                        FileLog.Write("[Telegram] notify check failed", ex);
                    }
                }

                // Интервал читается каждый круг: правка init.conf применяется без рестарта.
                int minutes = ModInit.conf.notify.check_interval_minutes;
                if (minutes <= 0) minutes = 60;

                try { await Task.Delay(TimeSpan.FromMinutes(minutes), ct); }
                catch (OperationCanceledException) { break; }
            }
        }

        static async Task ConfigureCommands(ITelegramBotClient bot, CancellationToken ct)
        {
            try
            {
                await bot.SetMyCommands(new[]
                {
                    new BotCommand { Command = "start", Description = "Меню" },
                    new BotCommand { Command = "devices", Description = "Устройства" },
                    new BotCommand { Command = "subs", Description = "Подписки" },
                    new BotCommand { Command = "help", Description = "Помощь" }
                }, cancellationToken: ct);
            }
            catch (Exception ex)
            {
                FileLog.Write("[Telegram] SetMyCommands failed", ex);
            }

            // Админские команды — только в личных чатах админов: Set заменяет старый scope QRAuth.
            foreach (var adminId in ModInit.conf.admin_ids ?? Array.Empty<long>())
            {
                try
                {
                    await bot.SetMyCommands(new[]
                    {
                        new BotCommand { Command = "start", Description = "Меню" },
                        new BotCommand { Command = "devices", Description = "Устройства" },
                        new BotCommand { Command = "subs", Description = "Подписки" },
                        new BotCommand { Command = "users", Description = "Пользователи" },
                        new BotCommand { Command = "stats", Description = "Статистика" },
                        new BotCommand { Command = "cleanup", Description = "Очистка устройств" },
                        new BotCommand { Command = "help", Description = "Помощь" }
                    }, scope: new BotCommandScopeChat { ChatId = adminId }, cancellationToken: ct);
                }
                catch (Exception ex)
                {
                    FileLog.Write($"[Telegram] SetMyCommands (admin scope) failed for {adminId}", ex);
                }
            }
        }
    }
}
