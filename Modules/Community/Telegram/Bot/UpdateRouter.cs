#nullable enable
using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Telegram.Auth;
using Telegram.Bot;
using Telegram.Bot.Types;

namespace Telegram.Bot
{
    /// <summary>
    /// Делит апдейты между сценариями: callback-кнопки (включая отписку `unsub_`),
    /// /start с префиксом QR/deep-link или уведомлений, команды устройств, уведомлений
    /// и админки, меню и помощь.
    /// </summary>
    public static class UpdateRouter
    {
        static readonly Regex CommandRe = new(
            @"^/(?<cmd>[A-Za-z0-9_]+)(?:@[A-Za-z0-9_]+)?(?:\s+(?<args>.*))?$",
            RegexOptions.Compiled);

        public static async Task RouteAsync(ITelegramBotClient bot, Update update, CancellationToken ct)
        {
            if (update.CallbackQuery is { } callback)
            {
                FileLog.Write($"[Telegram] callback {callback.Data}");

                // Все callback-кнопки (кроме разве что будущих публичных) управляют
                // личными/админскими данными; в группе их не обслуживаем.
                long callbackChatId = callback.Message?.Chat.Id ?? callback.From.Id;
                if (callbackChatId != callback.From.Id)
                {
                    try { await bot.AnswerCallbackQuery(callback.Id, "Только в личном чате.", showAlert: true, cancellationToken: ct); }
                    catch { /* кнопка могла быть уже отвечена */ }
                    return;
                }

                if (Notify.IsUnsubCallback(callback.Data))
                {
                    await Notify.TryHandleUnsubAsync(bot, callback, ct);
                    return;
                }

                if (!await Menu.TryHandleCallbackAsync(bot, callback, ct)
                    && !await Devices.TryHandleCallbackAsync(bot, callback, ct)
                    && !await QrAccessFlow.TryHandleCallbackAsync(bot, callback, ct)
                    && !await Callbacks.TryHandleAsync(bot, callback, ct))
                {
                    try { await bot.AnswerCallbackQuery(callback.Id, cancellationToken: ct); }
                    catch { /* кнопка могла быть уже отвечена */ }
                }
                return;
            }

            // Старый бот брал Message ?? EditedMessage: правка текста обрабатывается так же.
            var message = update.Message ?? update.EditedMessage;
            if (message is not { Text: { } raw })
                return;

            long chatId = message.Chat.Id;
            string tgId = (message.From?.Id ?? chatId).ToString();
            string username = message.From?.Username ?? "";
            string text = BotTexts.Normalize(raw);

            if (text == BotTexts.Normalize(BotTexts.LegacyPassword))
            {
                await Text.ReplyAsync(bot, chatId, "Пароли больше не выдаются, вход через Telegram.", ct);
                return;
            }

            long senderId = message.From?.Id ?? 0;

            // В группе разрешены только /start и /help; остальные команды и кнопки
            // отдают личные/админские данные и должны идти в личку.
            if (chatId != senderId
                && !text.StartsWith("/start", StringComparison.OrdinalIgnoreCase)
                && !text.Equals("/help", StringComparison.OrdinalIgnoreCase))
            {
                await bot.SendMessage(chatId, "Управление — только в личном чате с ботом.", cancellationToken: ct);
                return;
            }

            if (text == BotTexts.BtnDevices || text == BotTexts.LegacyDevices)
            {
                await Menu.ShowDevicesAsync(bot, chatId, ct);
                return;
            }

            if (text == BotTexts.BtnSubs || text == BotTexts.LegacySubs)
            {
                await Menu.ShowSubscriptionsAsync(bot, chatId, ct);
                return;
            }

            if (text == BotTexts.BtnAdmin || text == BotTexts.LegacyUsers)
            {
                if (!Text.IsAdmin(senderId)) { await Text.HelpAsync(bot, chatId, ct); return; }
                await Menu.ShowAdminAsync(bot, chatId, ct);
                return;
            }

            if (text == BotTexts.LegacyStatus)
            {
                await Devices.MeAsync(bot, chatId, tgId, ct);
                return;
            }

            if (text == BotTexts.LegacyCheck)
            {
                await Notify.CheckAsync(bot, chatId, ct);
                return;
            }

            if (text == BotTexts.LegacyUnlink)
            {
                await Notify.UnlinkAsync(bot, chatId, senderId, ct);
                return;
            }

            if (text == BotTexts.LegacyStats)
            {
                if (!Text.IsAdmin(senderId)) { await Text.HelpAsync(bot, chatId, ct); return; }
                await QrAccessFlow.ShowStatsAsync(bot, chatId, senderId, ct);
                return;
            }

            if (text == BotTexts.BtnHelp || text == BotTexts.LegacyHelp
                || text.Equals("ulist", System.StringComparison.OrdinalIgnoreCase))
            {
                if (text.Equals("ulist", System.StringComparison.OrdinalIgnoreCase))
                {
                    await QrAccessFlow.ShowUsersAsync(bot, chatId, senderId, 0, ct);
                    return;
                }

                await Text.HelpAsync(bot, chatId, ct);
                return;
            }

            var match = CommandRe.Match(text);
            if (match.Success)
            {
                string command = match.Groups["cmd"].Value.ToLowerInvariant();
                string args = match.Groups["args"].Success ? match.Groups["args"].Value.Trim() : "";

                switch (command)
                {
                    case "start" when args.Length == 0:
                        await Text.StartAsync(bot, chatId, ct);
                        return;

                    case "start" when args.StartsWith("qr_", System.StringComparison.Ordinal) || args.StartsWith("tg_", System.StringComparison.Ordinal):
                        await QrAccessFlow.HandleQrStartAsync(bot, message, args.Substring(3), fromQr: args[0] == 'q', ct);
                        return;

                    // Привязка для уведомлений: /start link_<uid> или /start link64_<base64url>.
                    case "start" when Notify.IsLinkPayload(args):
                        await Notify.TryHandleStartAsync(bot, message, args, ct);
                        return;

                    case "start":
                        await Text.StartAsync(bot, chatId, ct);
                        return;

                    case "ulist":
                        await QrAccessFlow.ShowUsersAsync(bot, chatId, message.From?.Id ?? 0, 0, ct);
                        return;

                    case "help":
                        await Text.HelpAsync(bot, chatId, ct);
                        return;

                    case "me":
                        await Devices.MeAsync(bot, chatId, tgId, ct);
                        return;

                    case "devices":
                        await Devices.ListAsync(bot, chatId, tgId, ct);
                        return;

                    case "devicename":
                        await Devices.DeviceNameAsync(bot, chatId, tgId, args, ct);
                        return;

                    case "list":
                    case "subs":
                        await Notify.ShowSubscriptionsAsync(bot, chatId, ct);
                        return;

                    case "stats":
                        if (!Text.IsAdmin(message.From?.Id ?? 0)) { await Text.HelpAsync(bot, chatId, ct); return; }
                        await QrAccessFlow.ShowStatsAsync(bot, chatId, message.From?.Id ?? 0, ct);
                        return;

                    case "check":
                        await Notify.CheckAsync(bot, chatId, ct);
                        return;

                    case "unlink":
                        await Notify.UnlinkAsync(bot, chatId, message.From?.Id ?? 0, ct);
                        return;

                    case "users":
                        await Admin.UsersAsync(bot, chatId, message.From?.Id ?? 0, ct);
                        return;

                    case "user":
                        await Admin.UserAsync(bot, chatId, message.From?.Id ?? 0, args, ct);
                        return;

                    case "setuser":
                        await Admin.SetUserAsync(bot, chatId, message.From?.Id ?? 0, args, ct);
                        return;

                    case "cleanup":
                        await Admin.CleanupAsync(bot, chatId, message.From?.Id ?? 0, ct);
                        return;
                }

                await Text.HelpAsync(bot, chatId, ct);
                return;
            }

            await Text.HelpAsync(bot, chatId, ct);
        }
    }
}
