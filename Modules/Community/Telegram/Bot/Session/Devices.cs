#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Telegram.Auth;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace Telegram.Bot
{
    /// <summary>
    /// Свои устройства: /me, /devices, /devicename и кнопки unbind:/react:.
    /// Перенесено из TelegramAuthBot; вместо HTTP API — <see cref="ModInit.Store"/>.
    /// </summary>
    public static class Devices
    {
        static readonly Regex UidRe = new(@"^[a-zA-Z0-9_-]{6,20}$", RegexOptions.Compiled);

        const string CbUnbind = "unbind:";
        const string CbReactivate = "react:";

        sealed class RefBucket
        {
            public DateTime Used;
            public ConcurrentDictionary<string, string> Map = new(StringComparer.Ordinal);
        }

        static readonly ConcurrentDictionary<long, RefBucket> RefByChat = new();

        static RefBucket Bucket(long ownerId)
        {
            var bucket = RefByChat.GetOrAdd(ownerId, _ => new RefBucket());
            bucket.Used = DateTime.UtcNow;
            return bucket;
        }

        /// <summary>Telegram ограничивает callback_data 64 байтами, а uid бывает длиннее.
        /// Кнопки носят короткий код; карта — на чат/пользователя, чтобы чужой uid
        /// нельзя было резолвить и один пользователь не ломал кнопки другим.</summary>
        static string Ref(long ownerId, string uid)
        {
            string code = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uid))).ToLowerInvariant()[..8];
            var bucket = Bucket(ownerId);

            if (bucket.Map.Count > 256)
                bucket.Map.Clear();

            bucket.Map[code] = uid;

            if (RefByChat.Count > 1024)
            {
                var cutoff = DateTime.UtcNow.AddHours(-1);
                foreach (var pair in RefByChat)
                    if (pair.Value.Used < cutoff)
                        RefByChat.TryRemove(pair.Key, out _);

                if (RefByChat.Count > 2048)
                    RefByChat.Clear();
            }

            return code;
        }

        static string ResolveRef(long ownerId, string code)
        {
            if (RefByChat.TryGetValue(ownerId, out var bucket) && bucket.Map.TryGetValue(code, out var uid))
            {
                bucket.Used = DateTime.UtcNow;
                return uid;
            }

            // Короткий код после рестарта неизвестен: это устаревшая кнопка,
            // а не uid. Полный uid из старых сообщений пропускаем как есть.
            return Regex.IsMatch(code, "^[0-9a-f]{8}$", RegexOptions.IgnoreCase) ? "" : code;
        }

        static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

        public static async Task MeAsync(ITelegramBotClient bot, long chatId, string tgId, CancellationToken ct)
        {
            string name = ModInit.conf.service_name;
            var user = ModInit.Store.FindByTelegramId(tgId);
            if (user == null)
            {
                await bot.SendMessage(chatId, $"Тебя нет в базе авторизации {Text.HtmlEsc(name)}.",
                    parseMode: ParseMode.Html, replyMarkup: Text.Menu(tgId), cancellationToken: ct);
                return;
            }

            int maxDev = ModInit.Store.GetMaxDevices(user);
            string maxStr = maxDev == -1 ? "∞" : maxDev.ToString();
            string expires = user.ExpiresAt.HasValue
                ? user.ExpiresAt.Value.ToString("yyyy-MM-dd HH:mm")
                : "-";
            string accessNote = user.RegistrationPending
                ? " (ожидает подтверждения)"
                : user.Disabled ? " (отключён администратором)" : "";
            bool active = ModInit.Store.IsActive(user);
            int deviceCount = user.Devices?.Count(d => d.Active) ?? 0;

            string text =
                $"<b>Профиль {Text.HtmlEsc(name)}</b>\n\n" +
                $"<b>Пользователь:</b> @{Text.HtmlEsc(string.IsNullOrEmpty(user.TgUsername) ? "-" : user.TgUsername)}\n" +
                $"<b>Telegram ID:</b> <code>{Text.HtmlEsc(user.TelegramId)}</code>\n" +
                $"<b>Роль:</b> {Text.HtmlEsc(user.Role)}\n" +
                $"<b>Язык:</b> {Text.HtmlEsc(user.Lang)}\n" +
                $"<b>Активен:</b> {(active ? "да" : "нет")}{accessNote}\n" +
                $"<b>Срок доступа:</b> {Text.HtmlEsc(expires)}\n" +
                $"<b>Устройств:</b> {deviceCount} / {maxStr}";

            await bot.SendMessage(chatId, text, parseMode: ParseMode.Html,
                replyMarkup: Text.Menu(tgId), cancellationToken: ct);
        }

        public static async Task ListAsync(ITelegramBotClient bot, long chatId, string tgId, CancellationToken ct)
        {
            var user = ModInit.Store.FindByTelegramId(tgId);
            if (user == null)
            {
                await bot.SendMessage(chatId, $"Тебя нет в базе авторизации {Text.HtmlEsc(ModInit.conf.service_name)}.",
                    parseMode: ParseMode.Html, replyMarkup: Text.Menu(tgId), cancellationToken: ct);
                return;
            }

            var devices = user.Devices ?? new List<DeviceRecord>();
            if (devices.Count == 0)
            {
                await bot.SendMessage(chatId, "У тебя пока нет привязанных устройств.", cancellationToken: ct);
                return;
            }

            string label = string.IsNullOrEmpty(user.TgUsername) ? user.TelegramId : user.TgUsername;
            var lines = new List<string> { $"<b>Устройства @{Text.HtmlEsc(label)}:</b>" };
            var keyboard = new List<InlineKeyboardButton[]>();

            foreach (var d in devices)
            {
                string uid = d.Uid ?? "";
                string devName = string.IsNullOrEmpty(d.Name) ? "без имени" : d.Name;
                string state = d.Active ? "активно" : "отключено";
                lines.Add($"• <code>{Text.HtmlEsc(uid)}</code> — {Text.HtmlEsc(devName)} ({state})");

                if (string.IsNullOrEmpty(uid))
                    continue;

                if (d.Active)
                    keyboard.Add(new[] { InlineKeyboardButton.WithCallbackData($"Отвязать {Truncate(devName, 24)}", CbUnbind + Ref(long.Parse(tgId), uid)) });
                else
                    keyboard.Add(new[] { InlineKeyboardButton.WithCallbackData($"✅ Включить · {Truncate(devName, 24)}", CbReactivate + Ref(long.Parse(tgId), uid)) });
            }

            var markup = keyboard.Count > 0 ? new InlineKeyboardMarkup(keyboard) : null;
            await bot.SendMessage(chatId, string.Join("\n", lines), parseMode: ParseMode.Html,
                replyMarkup: markup, cancellationToken: ct);
        }

        const string CbDevList = "dev:list:";
        const string CbDevRename = "dev:rn:";
        const string CbDevOff = "dev:off:";
        const string CbDevOn = "dev:on:";
        const string CbDevDelete = "dev:del:";
        const string CbDevDeleteOk = "dev:delok:";

        /// <summary>Карточки устройств: каждое отдельным сообщением со своими кнопками.</summary>
        public static async Task ShowCardsAsync(ITelegramBotClient bot, long chatId, string tgId, CancellationToken ct)
        {
            var user = ModInit.Store.FindByTelegramId(tgId);
            if (user == null)
            {
                await bot.SendMessage(chatId, $"Тебя нет в базе авторизации {Text.HtmlEsc(ModInit.conf.service_name)}.",
                    parseMode: ParseMode.Html, replyMarkup: Text.Menu(tgId), cancellationToken: ct);
                return;
            }

            var devices = (user.Devices ?? new List<DeviceRecord>()).Where(d => !string.IsNullOrWhiteSpace(d.Uid)).ToList();
            if (devices.Count == 0)
            {
                await bot.SendMessage(chatId, "У тебя пока нет привязанных устройств.", replyMarkup: Text.Menu(tgId), cancellationToken: ct);
                return;
            }

            foreach (var d in devices)
            {
                string uid = d.Uid;
                string name = string.IsNullOrWhiteSpace(d.Name) ? "Без имени" : d.Name!;
                string state = d.Active ? "активно" : "отключено";
                string icon = d.Active ? "🟢" : "⚪️";

                string text = $"<b>📺 {Text.HtmlEsc(name)}</b>\n" +
                    $"<code>{Text.HtmlEsc(uid)}</code>\n" +
                    $"{icon} {state}";

                var rows = new List<InlineKeyboardButton[]>
                {
                    new[]
                    {
                        InlineKeyboardButton.WithCallbackData("✏️ Переименовать", CbDevRename + Ref(long.Parse(tgId), uid)),
                        d.Active
                            ? InlineKeyboardButton.WithCallbackData("⏸ Отключить", CbDevOff + Ref(long.Parse(tgId), uid))
                            : InlineKeyboardButton.WithCallbackData("▶️ Включить", CbDevOn + Ref(long.Parse(tgId), uid))
                    },
                    new[] { InlineKeyboardButton.WithCallbackData("🗑 Удалить устройство", CbDevDelete + Ref(long.Parse(tgId), uid)) }
                };

                await bot.SendMessage(chatId, text, parseMode: ParseMode.Html,
                    replyMarkup: new InlineKeyboardMarkup(rows), cancellationToken: ct);
            }
        }

        public static async Task<bool> TryHandleCallbackAsync(ITelegramBotClient bot, CallbackQuery cb, CancellationToken ct)
        {
            string? data = cb.Data;
            if (data == null || !data.StartsWith("dev:", StringComparison.Ordinal))
                return false;

            long chatId = cb.Message?.Chat.Id ?? cb.From.Id;
            string tgId = cb.From.Id.ToString();

            if (data == "dev:list")
            {
                await ShowCardsAsync(bot, chatId, tgId, ct);
                await AnswerAsync(bot, cb, null, ct);
                return true;
            }

            string? uid = null;
            string action = "";

            foreach (var prefix in new[] { CbDevRename, CbDevOff, CbDevOn, CbDevDeleteOk, CbDevDelete })
            {
                if (data.StartsWith(prefix, StringComparison.Ordinal))
                {
                    action = prefix;
                    uid = ResolveRef(cb.From.Id, data.Substring(prefix.Length).Trim());
                    break;
                }
            }

            if (string.IsNullOrEmpty(uid))
            {
                await AnswerAsync(bot, cb, "Кнопка устарела, откройте «📱 Устройства».", ct);
                return true;
            }

            // Чужое устройство трогать нельзя: ищем только среди своих.
            var user = ModInit.Store.FindByTelegramId(tgId);
            var device = user?.Devices?.FirstOrDefault(d => string.Equals(d.Uid, uid, StringComparison.OrdinalIgnoreCase));
            if (device == null)
            {
                await AnswerAsync(bot, cb, "Устройство не найдено.", ct);
                return true;
            }

            switch (action)
            {
                case CbDevRename:
                    await bot.SendMessage(chatId,
                        $"Отправьте: <code>/devicename {Text.HtmlEsc(uid)} Новое имя</code>",
                        parseMode: ParseMode.Html, cancellationToken: ct);
                    await AnswerAsync(bot, cb, null, ct);
                    return true;

                case CbDevOff:
                {
                    var outcome = ModInit.Store.UnbindDevice(tgId, uid);
                    await AnswerAsync(bot, cb, outcome == TelegramStore.UnbindDeviceOutcome.Ok ? "Устройство отключено." : "Не удалось отключить.", ct);
                    if (outcome == TelegramStore.UnbindDeviceOutcome.Ok)
                        await ShowCardsAsync(bot, chatId, tgId, ct);
                    return true;
                }

                case CbDevOn:
                {
                    var outcome = ModInit.Store.ReactivateDevice(tgId, uid);
                    await AnswerAsync(bot, cb, outcome == TelegramStore.ReactivateDeviceOutcome.Ok ? "Устройство включено." : "Не удалось включить.", ct);
                    if (outcome == TelegramStore.ReactivateDeviceOutcome.Ok)
                        await ShowCardsAsync(bot, chatId, tgId, ct);
                    return true;
                }

                case CbDevDelete:
                    await bot.SendMessage(chatId,
                        $"Удалить устройство <code>{Text.HtmlEsc(uid)}</code>?\n\nДоступ будет отозван, включить обратно нельзя.",
                        parseMode: ParseMode.Html, replyMarkup: new InlineKeyboardMarkup(new[]
                        {
                            new[] { InlineKeyboardButton.WithCallbackData("🗑 Да, удалить", CbDevDeleteOk + Ref(long.Parse(tgId), uid)) },
                            new[] { InlineKeyboardButton.WithCallbackData("Отмена", "dev:list") }
                        }), cancellationToken: ct);
                    await AnswerAsync(bot, cb, null, ct);
                    return true;

                case CbDevDeleteOk:
                {
                    var outcome = ModInit.Store.RemoveDevice(tgId, uid);
                    await AnswerAsync(bot, cb, outcome == TelegramStore.UnbindDeviceOutcome.Ok ? "Устройство удалено." : "Не удалось удалить.", ct);
                    if (outcome == TelegramStore.UnbindDeviceOutcome.Ok)
                        await ShowCardsAsync(bot, chatId, tgId, ct);
                    return true;
                }
            }

            return false;
        }

        static async Task AnswerAsync(ITelegramBotClient bot, CallbackQuery cb, string? text, CancellationToken ct)
        {
            try { await bot.AnswerCallbackQuery(cb.Id, text, showAlert: text != null, cancellationToken: ct); }
            catch { /* кнопка могла устареть */ }
        }

        /// <summary>args — уже разобранный роутером хвост команды (без /devicename и @bot).</summary>
        public static async Task DeviceNameAsync(ITelegramBotClient bot, long chatId, string tgId, string args, CancellationToken ct)
        {
            string text = args?.Trim() ?? "";
            if (string.IsNullOrEmpty(text))
            {
                await bot.SendMessage(chatId,
                    "<b>Переименование устройства</b>\n\n<code>/devicename &lt;uid&gt; &lt;имя&gt;</code>\n\nПример: <code>/devicename abc12xyz Телевизор в зале</code>\nСброс имени: <code>/devicename abc12xyz -</code>",
                    parseMode: ParseMode.Html, replyMarkup: Text.Menu(tgId), cancellationToken: ct);
                return;
            }

            int firstSpace = text.IndexOf(' ');
            if (firstSpace < 0)
            {
                await bot.SendMessage(chatId, "Нужны UID и имя. Пример: <code>/devicename abc12xyz Телевизор</code>",
                    parseMode: ParseMode.Html, replyMarkup: Text.Menu(tgId), cancellationToken: ct);
                return;
            }

            string uid = text.Substring(0, firstSpace).Trim();
            string newName = text.Substring(firstSpace + 1).Trim();
            if (string.IsNullOrEmpty(newName))
            {
                await bot.SendMessage(chatId, "Укажи новое имя после UID или <code>-</code> для сброса.",
                    parseMode: ParseMode.Html, replyMarkup: Text.Menu(tgId), cancellationToken: ct);
                return;
            }

            if (!UidRe.IsMatch(uid))
            {
                await bot.SendMessage(chatId, "Некорректный UID.",
                    replyMarkup: Text.Menu(tgId), cancellationToken: ct);
                return;
            }

            var user = ModInit.Store.FindByTelegramId(tgId);
            bool owned = user?.Devices?.Any(d =>
                d.Active
                && !string.IsNullOrEmpty(d.Uid)
                && string.Equals(d.Uid, uid, StringComparison.OrdinalIgnoreCase)) == true;
            if (!owned)
            {
                await bot.SendMessage(chatId, "Активного устройства с таким UID у тебя нет. Список — в «📱 Устройства».",
                    replyMarkup: Text.Menu(tgId), cancellationToken: ct);
                return;
            }

            string? apiName = string.Equals(newName, "-", StringComparison.Ordinal) ? null : newName;
            var outcome = ModInit.Store.SetDeviceName(uid, apiName);
            if (outcome == TelegramStore.SetDeviceDisplayNameOutcome.Ok)
            {
                string shown = apiName == null ? "сброшено (без имени)" : $"«{Text.HtmlEsc(apiName)}»";
                await bot.SendMessage(chatId, $"✅ Имя устройства <code>{Text.HtmlEsc(uid)}</code> — {shown}.",
                    parseMode: ParseMode.Html, replyMarkup: Text.Menu(tgId), cancellationToken: ct);
            }
            else
            {
                await bot.SendMessage(chatId,
                    "❌ Не удалось сохранить имя. Если доступ истёк или устройство неактивно — привяжи снова.",
                    replyMarkup: Text.Menu(tgId), cancellationToken: ct);
            }
        }

        public static async Task TryUnbindAsync(ITelegramBotClient bot, CallbackQuery cb, CancellationToken ct)
        {
            string data = cb.Data ?? "";
            string uid = data.Length > CbUnbind.Length ? ResolveRef(cb.From.Id, data.Substring(CbUnbind.Length)) : "";
            string tgId = cb.From.Id.ToString();
            long chatId = cb.Message?.Chat.Id ?? cb.From.Id;
            int msgId = cb.Message?.MessageId ?? 0;

            if (string.IsNullOrEmpty(uid))
            {
                await AnswerAsync(bot, cb, "Кнопка устарела, откройте «📱 Устройства».", ct);
                return;
            }

            var user = ModInit.Store.FindByTelegramId(tgId);
            if (user == null)
            {
                await AnswerAsync(bot, cb, ct);
                if (msgId != 0)
                    await EditAsync(bot, chatId, msgId, $"Тебя нет в базе {Text.HtmlEsc(ModInit.conf.service_name)}.", ct);
                return;
            }

            bool owned = user.Devices?.Any(d => string.Equals(d.Uid, uid, StringComparison.OrdinalIgnoreCase)) == true;
            if (!owned)
            {
                await AnswerAsync(bot, cb, ct);
                if (msgId != 0)
                    await EditAsync(bot, chatId, msgId, "Это устройство не принадлежит тебе.", ct);
                return;
            }

            var outcome = ModInit.Store.UnbindDevice(tgId, uid);
            await AnswerAsync(bot, cb, ct);
            if (msgId == 0)
                return;

            if (outcome == TelegramStore.UnbindDeviceOutcome.Ok)
                await EditAsync(bot, chatId, msgId, $"Устройство {Text.HtmlEsc(uid)} отвязано.", ct);
            else
                await EditAsync(bot, chatId, msgId, "Не удалось отвязать устройство.", ct);
        }

        public static async Task TryReactivateAsync(ITelegramBotClient bot, CallbackQuery cb, CancellationToken ct)
        {
            string data = cb.Data ?? "";
            string uid = data.Length > CbReactivate.Length ? ResolveRef(cb.From.Id, data.Substring(CbReactivate.Length)) : "";
            string tgId = cb.From.Id.ToString();
            long chatId = cb.Message?.Chat.Id ?? cb.From.Id;
            int msgId = cb.Message?.MessageId ?? 0;

            if (string.IsNullOrEmpty(uid))
            {
                await AnswerAsync(bot, cb, "Кнопка устарела, откройте «📱 Устройства».", ct);
                return;
            }

            var user = ModInit.Store.FindByTelegramId(tgId);
            if (user == null)
            {
                await AnswerAsync(bot, cb, ct);
                if (msgId != 0)
                    await EditAsync(bot, chatId, msgId, $"Тебя нет в базе {Text.HtmlEsc(ModInit.conf.service_name)}.", ct);
                return;
            }

            bool owned = user.Devices?.Any(d => string.Equals(d.Uid, uid, StringComparison.OrdinalIgnoreCase)) == true;
            if (!owned)
            {
                await AnswerAsync(bot, cb, ct);
                if (msgId != 0)
                    await EditAsync(bot, chatId, msgId, "Это устройство не принадлежит тебе.", ct);
                return;
            }

            var outcome = ModInit.Store.ReactivateDevice(tgId, uid);
            await AnswerAsync(bot, cb, ct);
            if (msgId == 0)
                return;

            switch (outcome)
            {
                case TelegramStore.ReactivateDeviceOutcome.Ok:
                    await EditAsync(bot, chatId, msgId,
                        $"Устройство <code>{Text.HtmlEsc(uid)}</code> снова активно. Открой приложение и при необходимости нажми «Проверить снова».",
                        ct, html: true);
                    break;

                case TelegramStore.ReactivateDeviceOutcome.UserDisabled:
                    await EditAsync(bot, chatId, msgId, "Доступ отключён администратором.", ct);
                    break;

                default:
                    await EditAsync(bot, chatId, msgId, "Не удалось включить устройство.", ct);
                    break;
            }
        }

        static async Task AnswerAsync(ITelegramBotClient bot, CallbackQuery cb, CancellationToken ct)
        {
            try { await bot.AnswerCallbackQuery(cb.Id, cancellationToken: ct); }
            catch { /* кнопка могла быть уже отвечена */ }
        }

        static async Task EditAsync(ITelegramBotClient bot, long chatId, int msgId, string text, CancellationToken ct, bool html = false)
        {
            try
            {
                if (html)
                    await bot.EditMessageText(chatId, msgId, text, parseMode: ParseMode.Html, cancellationToken: ct);
                else
                    await bot.EditMessageText(chatId, msgId, text, cancellationToken: ct);
            }
            catch (Exception ex)
            {
                FileLog.Write("[Telegram] device edit failed", ex);
            }
        }
    }
}
