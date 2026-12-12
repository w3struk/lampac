#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Telegram.Auth;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;

namespace Telegram.Bot
{
    /// <summary>Инлайн-подменю: клавиатура даёт три входа (устройства, подписки, админка),
    /// детали открываются кнопками. Старые команды и колбэки продолжают работать.</summary>
    public static class Menu
    {
        public static Task ShowDevicesAsync(ITelegramBotClient bot, long chatId, CancellationToken ct) =>
            bot.SendMessage(chatId, "📱 Устройства\n\nПривязанные к вашему Telegram.", replyMarkup: new InlineKeyboardMarkup(new[]
            {
                new[] { InlineKeyboardButton.WithCallbackData("👤 Статус", "menu:dev:status"), InlineKeyboardButton.WithCallbackData("📱 Список", "menu:dev:list") },
                new[] { InlineKeyboardButton.WithCallbackData("✏️ Переименовать", "menu:dev:rename"), InlineKeyboardButton.WithCallbackData("🔗 Как привязать", "menu:dev:how") }
            }), cancellationToken: ct);

        public static Task ShowSubscriptionsAsync(ITelegramBotClient bot, long chatId, CancellationToken ct) =>
            bot.SendMessage(chatId, "🔔 Подписки\n\nУведомления о новых сериях и озвучках.", replyMarkup: new InlineKeyboardMarkup(new[]
            {
                new[] { InlineKeyboardButton.WithCallbackData("📋 Мои подписки", "menu:sub:list"), InlineKeyboardButton.WithCallbackData("🔄 Проверить", "menu:sub:check") },
                new[] { InlineKeyboardButton.WithCallbackData("🔕 Отключить уведомления", "menu:sub:unlink"), InlineKeyboardButton.WithCallbackData("ℹ️ Как подписаться", "menu:sub:how") }
            }), cancellationToken: ct);

        public static Task ShowAdminAsync(ITelegramBotClient bot, long chatId, CancellationToken ct) =>
            bot.SendMessage(chatId, "⚙️ Админка", replyMarkup: new InlineKeyboardMarkup(new[]
            {
                new[] { InlineKeyboardButton.WithCallbackData("👥 Пользователи", "menu:adm:users"), InlineKeyboardButton.WithCallbackData("📊 Статистика", "menu:adm:stats") },
                new[] { InlineKeyboardButton.WithCallbackData("🧹 Очистка", "menu:adm:cleanup") }
            }), cancellationToken: ct);

        public static async Task<bool> TryHandleCallbackAsync(ITelegramBotClient bot, CallbackQuery cb, CancellationToken ct)
        {
            string? data = cb.Data;
            if (data == null || !data.StartsWith("menu:", StringComparison.Ordinal))
                return false;

            long userId = cb.From.Id;
            long chatId = cb.Message?.Chat.Id ?? cb.From.Id;

            // Все menu: действия — личные/админские; в группе не отдаём ни данные,
            // ни управление даже если админ нажал пересланную кнопку.
            if (chatId != userId)
            {
                await bot.AnswerCallbackQuery(cb.Id, "Только в личном чате.", showAlert: true, cancellationToken: ct);
                return true;
            }

            switch (data)
            {
                case "menu:dev:status":
                    await Devices.MeAsync(bot, chatId, userId.ToString(), ct);
                    break;
                case "menu:dev:list":
                    await Devices.ShowCardsAsync(bot, chatId, userId.ToString(), ct);
                    break;
                case "menu:dev:rename":
                    await bot.SendMessage(chatId, "Отправьте: `/devicename <uid> <имя>`", parseMode: Telegram.Bot.Types.Enums.ParseMode.Markdown, cancellationToken: ct);
                    break;
                case "menu:dev:how":
                    await bot.SendMessage(chatId,
                        "Откройте Lampa на устройстве. На экране входа появится QR — отсканируйте его телефоном и подтвердите вход. Уже привязанное устройство входит без экрана.",
                        cancellationToken: ct);
                    break;

                case "menu:sub:list":
                    await Notify.ShowSubscriptionsAsync(bot, chatId, ct);
                    break;
                case "menu:sub:check":
                    await Notify.CheckAsync(bot, chatId, ct);
                    break;
                case "menu:sub:unlink":
                    await Notify.UnlinkAsync(bot, chatId, userId, ct);
                    break;
                case "menu:sub:how":
                    await bot.SendMessage(chatId,
                        "Подписка оформляется в Lampa: откройте карточку сериала и нажмите 🔔. Выберите озвучку — уведомления придут в этот чат.",
                        cancellationToken: ct);
                    break;

                case "menu:adm:users":
                    if (!Text.IsAdmin(userId)) { await AnswerAsync(bot, cb, "Недоступно.", ct); return true; }
                    await QrAccessFlow.ShowUsersAsync(bot, chatId, userId, 0, ct);
                    break;
                case "menu:adm:stats":
                    if (!Text.IsAdmin(userId)) { await AnswerAsync(bot, cb, "Недоступно.", ct); return true; }
                    await QrAccessFlow.ShowStatsAsync(bot, chatId, userId, ct);
                    break;
                case "menu:adm:cleanup":
                    if (!Text.IsAdmin(userId)) { await AnswerAsync(bot, cb, "Недоступно.", ct); return true; }
                    await Admin.CleanupAsync(bot, chatId, userId, ct);
                    break;

                default:
                    return false;
            }

            await AnswerAsync(bot, cb, null, ct);
            return true;
        }

        static async Task AnswerAsync(ITelegramBotClient bot, CallbackQuery cb, string? text, CancellationToken ct)
        {
            try
            {
                await bot.AnswerCallbackQuery(cb.Id, text, showAlert: text != null, cancellationToken: ct);
            }
            catch (Exception)
            {
                // колбэк мог устареть, это не ошибка
            }
        }
    }
}
