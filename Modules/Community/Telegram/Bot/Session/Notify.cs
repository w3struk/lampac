#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;
using Telegram.Auth;
using Telegram.Notify;

namespace Telegram.Bot
{
    /// <summary>
    /// Сценарий уведомлений в боте: `/start link_/link64_`, `/list`, `/check`, `/unlink`,
    /// кнопки меню и отписка `unsub_`. Поведение перенесено из прежнего модуля уведомлений;
    /// хранилище — общее с <see cref="Controllers.NotifyController"/>.
    /// </summary>
    public static class Notify
    {
        // Telegram пропускает в параметре deep-link только A-Za-z0-9_- и не длиннее 64 символов,
        // а uid бывает email-ом: «@» и «.» обрывают параметр, и бот получает голый /start.
        // Такой uid уходит в base64url с префиксом link64_; безопасный — как раньше, link_{uid}.
        const string LinkPrefix = "link_";
        const string LinkPrefix64 = "link64_";
        const string LinkPrefixToken = "linkt_";
        const int DeepLinkMaxLength = 64;

        static NotifyStore Store => NotifyRuntime.Store;

        public static string BuildLinkPayload(string uid)
        {
            if (Regex.IsMatch(uid, "^[A-Za-z0-9_-]+$"))
                return LinkPrefix + uid;

            string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(uid))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');

            // Длинный email не влезет и так; прежний формат хотя бы работает командой
            // «/start link_{uid}», набранной боту вручную.
            return LinkPrefix64.Length + encoded.Length <= DeepLinkMaxLength
                ? LinkPrefix64 + encoded
                : LinkPrefix + uid;
        }

        public static bool IsLinkPayload(string? payload) =>
            !string.IsNullOrEmpty(payload)
            && (payload.StartsWith(LinkPrefix, StringComparison.Ordinal)
                || payload.StartsWith(LinkPrefix64, StringComparison.Ordinal)
                || payload.StartsWith(LinkPrefixToken, StringComparison.Ordinal));

        public static bool TryParseLinkPayload(string payload, out string uid)
        {
            uid = "";

            if (payload.StartsWith(LinkPrefixToken, StringComparison.Ordinal))
                return Telegram.Notify.LinkTokens.TryTake(payload.Substring(LinkPrefixToken.Length), out uid);

            if (payload.StartsWith(LinkPrefix64, StringComparison.Ordinal))
            {
                string encoded = payload.Substring(LinkPrefix64.Length).Replace('-', '+').Replace('_', '/');
                encoded = encoded.PadRight(encoded.Length + (4 - encoded.Length % 4) % 4, '=');
                try
                {
                    uid = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
                }
                catch (FormatException)
                {
                    return false;
                }
            }
            else if (payload.StartsWith(LinkPrefix, StringComparison.Ordinal))
            {
                uid = payload.Substring(LinkPrefix.Length);
            }

            return !string.IsNullOrEmpty(uid);
        }

        /// <summary>`/start link_…`: привязка чата к uid для подписок.</summary>
        public static async Task TryHandleStartAsync(ITelegramBotClient bot, Message message, string payload, CancellationToken ct)
        {
            long chatId = message.Chat.Id;
            long fromId = message.From?.Id ?? 0;
            bool tokenPayload = payload.StartsWith(LinkPrefixToken, StringComparison.Ordinal);

            // Не принимаем link_/linkt_ в группах: иначе группа подписывается на чужой uid,
            // а token потребляется до проверки. Только личный чат с ботом.
            if (message.Chat.Type != ChatType.Private || chatId != fromId)
            {
                await bot.SendMessage(chatId, "Привязка уведомлений — только в личном чате с ботом.", cancellationToken: ct);
                return;
            }

            if (!TryParseLinkPayload(payload, out var uid))
            {
                await Text.StartAsync(bot, chatId, ct);
                return;
            }

            if (fromId <= 0 || (!tokenPayload && !IsOwnedByChat(uid, fromId)))
            {
                await bot.SendMessage(chatId,
                    "Этот UID не привязан к вашему Telegram-аккаунту. Откройте привязку из Lampa заново.",
                    cancellationToken: ct);
                return;
            }

            if (!Store.Link(chatId, message.From?.Username ?? "", uid, replaceGroup: true))
            {
                await bot.SendMessage(chatId, "Этот UID уже привязан к другому чату. Отвяжите его там или обратитесь к администратору бота.", cancellationToken: ct);
                return;
            }

            await bot.SendMessage(chatId,
                "✅ *Аккаунт привязан!*\n\nИспользуйте кнопки ниже для управления.",
                parseMode: ParseMode.Markdown,
                replyMarkup: BotTexts.Menu(Text.IsAdmin(chatId)),
                cancellationToken: ct);
        }

        /// <summary>link_/link64_ без token — только uid, которым владеет отправитель.
        /// Иначе любой, кто знает чужой uid, привязывает чужие уведомления к своему чату.
        /// linkt_ — одноразовый bearer-токен, выписанный авторизованному uid.</summary>
        static bool IsOwnedByChat(string uid, long fromId)
        {
            string tg = fromId.ToString();

            var user = ModInit.Store.FindByUid(uid);
            if (user != null)
                return string.Equals(user.TelegramId, tg, StringComparison.Ordinal)
                    && !AccsdbSync.UidOwnedByOtherTelegram(uid, tg);

            var row = AccsdbSync.FindDirectRow(uid);
            if (row == null)
                return false;

            string? owner = AccsdbSync.RowOwnerTelegramId(row) ?? AccsdbSync.CommentTelegramId(row);
            return string.Equals(owner, tg, StringComparison.Ordinal);
        }

        public static async Task ShowSubscriptionsAsync(ITelegramBotClient bot, long chatId, CancellationToken ct)
        {
            var userSubs = Store.ByChat(chatId).OrderByDescending(s => s.subscribed_at).ToList();
            if (userSubs.Count == 0)
            {
                await bot.SendMessage(chatId, "📋 Подписок нет. Откройте Lampa, карточку сериала и нажмите 🔔.", cancellationToken: ct);
                return;
            }

            var text = "📋 *Ваши подписки:*\n\n";
            var buttons = new List<List<InlineKeyboardButton>>();
            foreach (var sub in userSubs)
            {
                var v = string.IsNullOrEmpty(sub.voice) ? "Любая озвучка" : sub.voice;
                text += $"• *{EscapeMd(sub.title)}* — {EscapeMd(v)}\n  S{sub.last_season:D2}E{sub.last_episode:D2}";
                if (sub.last_voice_episode > 0) text += $" (озв: E{sub.last_voice_episode:D2})";
                text += "\n";
                buttons.Add(new List<InlineKeyboardButton> {
                    InlineKeyboardButton.WithCallbackData(UnsubscribeLabel(sub.title, v), $"unsub_{sub.tmdb_id}")
                });
            }

            await bot.SendMessage(chatId, text, parseMode: ParseMode.Markdown,
                replyMarkup: new InlineKeyboardMarkup(buttons), cancellationToken: ct);
        }

        /// <summary>Telegram ограничивает текст кнопки 64 символами: длинный тайтл
        /// с озвучкой иначе валит SendMessage с BUTTON_TEXT_INVALID.</summary>
        static string UnsubscribeLabel(string title, string voice)
        {
            string label = $"❌ {title} ({voice})";
            return label.Length <= 64 ? label : label[..63] + "…";
        }

        /// <summary>Проверка не блокирует поллер: ответ и прогон идут в фоне.</summary>
        public static async Task CheckAsync(ITelegramBotClient bot, long chatId, CancellationToken ct)
        {
            if (!ModInit.notifyEnabled)
            {
                await bot.SendMessage(chatId, "🔕 Уведомления отключены.", cancellationToken: ct);
                return;
            }

            Console.WriteLine($"[Telegram] /check from {chatId}");

            _ = Task.Run(async () =>
            {
                try
                {
                    await bot.SendMessage(chatId, "🔍 Проверяю...", cancellationToken: CancellationToken.None);
                    await NotifyChecker.CheckAll(chatId, CancellationToken.None);
                }
                catch (Exception ex) { FileLog.Write("[Telegram] /check error", ex); }
            });

            return;
        }

        public static async Task UnlinkAsync(ITelegramBotClient bot, long chatId, long fromId, CancellationToken ct)
        {
            if (chatId != fromId)
            {
                await bot.SendMessage(chatId, "Отвязать подписки можно только в личном чате.", cancellationToken: ct);
                return;
            }

            if (Store.UserByChat(chatId) != null)
            {
                foreach (var tmdbId in Store.ByChat(chatId).Select(s => s.tmdb_id).Distinct().ToList())
                    Store.Remove(chatId, tmdbId, null);

                Store.Unlink(chatId);

                await bot.SendMessage(chatId, "🔕 Уведомления отключены. Подписки удалены.",
                    replyMarkup: new ReplyKeyboardRemove(), cancellationToken: ct);
            }
            else
            {
                await bot.SendMessage(chatId, "Уведомления не привязаны. Откройте Lampa, карточку сериала и нажмите 🔔 — потом выберите озвучку.", cancellationToken: ct);
            }
        }

        public static bool IsUnsubCallback(string? data) =>
            data != null && data.StartsWith("unsub_", StringComparison.Ordinal);

        public static async Task TryHandleUnsubAsync(ITelegramBotClient bot, CallbackQuery cb, CancellationToken ct)
        {
            long? chatId = cb.Message?.Chat.Id;

            if (chatId != cb.From.Id)
            {
                await AnswerAsync(bot, cb, "Отписка доступна только в личном чате.", ct);
                return;
            }

            if (chatId == null
                || !int.TryParse(cb.Data?.Substring("unsub_".Length), out int tmdbId))
            {
                await AnswerAsync(bot, cb, "Не найдено", ct);
                return;
            }

            if (Store.Remove(chatId.Value, tmdbId, null))
            {
                await AnswerAsync(bot, cb, "Удалено ✅", ct);
                await ShowSubscriptionsAsync(bot, chatId.Value, ct);
                return;
            }

            await AnswerAsync(bot, cb, "Не найдено", ct);
        }

        static async Task AnswerAsync(ITelegramBotClient bot, CallbackQuery cb, string text, CancellationToken ct)
        {
            try { await bot.AnswerCallbackQuery(cb.Id, text, cancellationToken: ct); }
            catch { /* кнопка могла быть уже отвечена */ }
        }

        public static string EscapeMd(string? text) =>
            string.IsNullOrEmpty(text) ? "" : text.Replace("_", "\\_").Replace("*", "\\*").Replace("[", "\\[").Replace("]", "\\]").Replace("`", "\\`");
    }
}
