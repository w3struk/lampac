#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Telegram.Auth;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Telegram.Bot
{
    /// <summary>
    /// Админка по <c>admin_ids</c>: /users, /user, /setuser, /cleanup и кнопки
    /// ap|page|tgid, rp|page|tgid, d|page|tgid, e|page|tgid.
    /// Перенесено из TelegramAuthBot без HTTP-слоя: команды идут в <see cref="ModInit.Store"/>,
    /// поэтому mutations_api_secret и роль admin в базе больше не проверяются — авторитетен
    /// только <see cref="Telegram.Bot.Text.IsAdmin"/> (admin_ids объединяет легаси-списки).
    /// </summary>
    public static class Admin
    {
        const string CbApprovePending = "ap|";
        const string CbRejectPending = "rp|";
        const string CbDisableUser = "d|";
        const string CbEnableUser = "e|";

        static readonly Regex UserRe = new(@"^(\d+)$", RegexOptions.Compiled);
        static readonly Regex SetUserRe = new(@"^(\d+)\s+([a-zA-Z_]+)\s*(.*)$", RegexOptions.Compiled | RegexOptions.Singleline);

        public static Task UsersAsync(ITelegramBotClient bot, long chatId, long senderId, CancellationToken ct) =>
            QrAccessFlow.ShowUsersAsync(bot, chatId, senderId, 0, ct);

        /// <summary>args — хвост /user (telegramId).</summary>
        public static async Task UserAsync(ITelegramBotClient bot, long chatId, long senderId, string args, CancellationToken ct)
        {
            if (!await EnsureAdminAsync(bot, chatId, senderId, ct))
                return;

            string text = args?.Trim() ?? "";
            var m = UserRe.Match(text);
            if (!m.Success)
            {
                await bot.SendMessage(chatId,
                    "<b>Просмотр пользователя (accsdb-поля)</b>\n\n<code>/user &lt;telegramId&gt;</code>\n\nПоказывает <b>accs</b>, срок <b>expiresAt</b>, устройства. Редактирование — <code>/setuser</code>.",
                    parseMode: ParseMode.Html, cancellationToken: ct);
                return;
            }

            string targetId = m.Groups[1].Value;
            var user = ModInit.Store.FindByTelegramId(targetId);
            if (user == null)
            {
                await bot.SendMessage(chatId, "❌ Пользователь не найден.", cancellationToken: ct);
                return;
            }

            bool active = ModInit.Store.IsActive(user);
            bool pending = user.RegistrationPending;
            string expires = user.ExpiresAt.HasValue
                ? user.ExpiresAt.Value.ToString("yyyy-MM-dd HH:mm")
                : "—";
            int maxDev = ModInit.Store.GetMaxDevices(user);
            string maxStr = maxDev == -1 ? "∞" : maxDev.ToString();
            int devCount = user.Devices?.Count(d => d.Active) ?? 0;

            string accsJson = user.Accs == null
                ? "(нет — действуют значения по умолчанию из роли и init)"
                : JsonConvert.SerializeObject(user.Accs, Formatting.Indented);

            var devLines = new List<string>();
            var devices = user.Devices ?? new List<DeviceRecord>();
            foreach (var d in devices.Take(12))
            {
                string nmShow = string.IsNullOrEmpty(d.Name) ? "—" : d.Name;
                devLines.Add($"• <code>{Text.HtmlEsc(d.Uid)}</code> · {Text.HtmlEsc(nmShow)} · {(d.Active ? "on" : "off")}");
            }

            if (devices.Count > 12)
                devLines.Add($"… ещё {devices.Count - 12}");

            string devBlock = devLines.Count > 0 ? string.Join("\n", devLines) : "<i>нет устройств</i>";

            string msg =
                $"<b>Пользователь</b> <code>{Text.HtmlEsc(targetId)}</code>\n" +
                $"@{Text.HtmlEsc(string.IsNullOrEmpty(user.TgUsername) ? "—" : user.TgUsername)} · роль <b>{Text.HtmlEsc(user.Role)}</b> · lang {Text.HtmlEsc(user.Lang)}\n" +
                $"активен: {(active ? "да" : "нет")} · отключён: {(user.Disabled ? "да" : "нет")} · ожидание: {(pending ? "да" : "нет")}\n" +
                $"<b>Срок (ExpiresAt):</b> <code>{Text.HtmlEsc(expires)}</code>\n" +
                $"<b>Устройства:</b> {devCount} / {maxStr}\n\n" +
                "<b>accs</b> (синхронизируется в корневой users.json):\n<pre>" + Text.HtmlEsc(accsJson) + "</pre>\n\n" +
                "<b>Устройства:</b>\n" + devBlock;

            await bot.SendMessage(chatId, msg, parseMode: ParseMode.Html, cancellationToken: ct);
        }

        /// <summary>args — хвост /setuser: "&lt;telegramId&gt; &lt;команда&gt; …" (без @bot).</summary>
        public static async Task SetUserAsync(ITelegramBotClient bot, long chatId, long senderId, string args, CancellationToken ct)
        {
            if (!await EnsureAdminAsync(bot, chatId, senderId, ct))
                return;

            var m = SetUserRe.Match(args?.Trim() ?? "");
            if (!m.Success)
            {
                await bot.SendMessage(chatId, SetUserUsage, parseMode: ParseMode.Html, cancellationToken: ct);
                return;
            }

            string targetId = m.Groups[1].Value;
            string sub = m.Groups[2].Value.Trim().ToLowerInvariant();
            string rest = m.Groups[3].Value.Trim();

            var patch = new JObject { ["telegramId"] = targetId };
            string? err;

            switch (sub)
            {
                case "group":
                    if (string.IsNullOrEmpty(rest))
                        err = "Укажи число или clear.";
                    else if (rest.Equals("clear", StringComparison.OrdinalIgnoreCase))
                    {
                        patch["accsRemove"] = new JArray("group");
                        err = null;
                    }
                    else if (int.TryParse(rest, NumberStyles.Integer, CultureInfo.InvariantCulture, out var g))
                    {
                        patch["accs"] = new JObject { ["group"] = g };
                        err = null;
                    }
                    else
                        err = "group: нужно целое число или clear.";
                    break;

                case "expires":
                    if (string.IsNullOrEmpty(rest))
                        err = "Укажи дату или clear.";
                    else if (rest.Equals("clear", StringComparison.OrdinalIgnoreCase))
                    {
                        patch["expiresAt"] = JValue.CreateNull();
                        err = null;
                    }
                    else
                    {
                        patch["expiresAt"] = rest;
                        err = null;
                    }

                    break;

                case "role":
                    if (!string.Equals(rest, "user", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(rest, "admin", StringComparison.OrdinalIgnoreCase))
                        err = "role: user или admin.";
                    else
                    {
                        patch["role"] = rest.ToLowerInvariant() == "admin" ? "admin" : "user";
                        err = null;
                    }

                    break;

                case "lang":
                    if (string.IsNullOrEmpty(rest))
                        err = "Укажи код языка.";
                    else
                    {
                        patch["lang"] = rest;
                        err = null;
                    }

                    break;

                case "comment":
                    patch["accs"] = new JObject { ["comment"] = rest };
                    err = null;
                    break;

                case "banmsg":
                    patch["accs"] = new JObject { ["ban_msg"] = rest };
                    err = null;
                    break;

                case "passwd":
                    {
                        var p = rest.ToLowerInvariant();
                        if (p is "on" or "1" or "true" or "yes")
                        {
                            patch["accs"] = new JObject { ["IsPasswd"] = true };
                            err = null;
                        }
                        else if (p is "off" or "0" or "false" or "no")
                        {
                            patch["accs"] = new JObject { ["IsPasswd"] = false };
                            err = null;
                        }
                        else
                            err = "passwd: on или off.";
                        break;
                    }

                case "ban":
                    {
                        var p = rest.ToLowerInvariant();
                        if (p is "on" or "1" or "true" or "yes")
                        {
                            patch["accs"] = new JObject { ["ban"] = true };
                            err = null;
                        }
                        else if (p is "off" or "0" or "false" or "no")
                        {
                            patch["accs"] = new JObject { ["ban"] = false };
                            err = null;
                        }
                        else
                            err = "ban: on или off.";
                        break;
                    }

                case "ids":
                    if (string.IsNullOrEmpty(rest))
                        err = "Укажи список uid через запятую или clear.";
                    else if (rest.Equals("clear", StringComparison.OrdinalIgnoreCase))
                    {
                        patch["accsRemove"] = new JArray("ids");
                        err = null;
                    }
                    else
                    {
                        var ids = rest.Split(',', StringSplitOptions.RemoveEmptyEntries)
                            .Select(s => s.Trim())
                            .Where(s => s.Length > 0)
                            .ToList();
                        if (ids.Count == 0)
                            err = "Пустой список ids.";
                        else
                        {
                            patch["accs"] = new JObject { ["ids"] = new JArray(ids) };
                            err = null;
                        }
                    }

                    break;

                case "param":
                    {
                        var eq = rest.IndexOf('=');
                        if (eq < 1 || eq >= rest.Length - 1)
                            err = "Формат: param ключ=значение";
                        else
                        {
                            var k = rest.Substring(0, eq).Trim();
                            var v = rest.Substring(eq + 1);
                            if (string.IsNullOrEmpty(k))
                                err = "Пустой ключ.";
                            else
                            {
                                patch["accs"] = new JObject { ["params"] = new JObject { [k] = v } };
                                err = null;
                            }
                        }

                        break;
                    }

                case "clearparam":
                    if (string.IsNullOrEmpty(rest))
                        err = "Укажи ключ.";
                    else
                    {
                        patch["paramsRemove"] = new JArray(rest.Trim());
                        err = null;
                    }

                    break;

                case "clear":
                    {
                        var keys = rest.Split(new[] { ' ', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                            .Select(s => s.Trim().ToLowerInvariant())
                            .Where(s => s.Length > 0)
                            .ToList();
                        if (keys.Count == 0)
                            err = "Укажи поля: group, ispasswd, ban, ban_msg, comment, ids, params";
                        else
                        {
                            patch["accsRemove"] = new JArray(keys);
                            err = null;
                        }

                        break;
                    }

                default:
                    err = "Неизвестная команда. Смотри <code>/setuser</code> без аргументов.";
                    break;
            }

            if (err != null)
            {
                await bot.SendMessage(chatId, "❌ " + err, parseMode: ParseMode.Html, cancellationToken: ct);
                return;
            }

            var outcome = ModInit.Store.TryAdminPatchUser(targetId, patch, out var errorDetail);
            if (outcome == TelegramStore.AdminPatchUserOutcome.NotFound)
                await bot.SendMessage(chatId, "❌ Пользователь не найден.", cancellationToken: ct);
            else if (outcome == TelegramStore.AdminPatchUserOutcome.InvalidPayload)
                await bot.SendMessage(chatId, "❌ " + (errorDetail ?? "Ошибка payload."), parseMode: ParseMode.Html, cancellationToken: ct);
            else
                await bot.SendMessage(chatId, $"✅ Сохранено для <code>{Text.HtmlEsc(targetId)}</code>.",
                    parseMode: ParseMode.Html, cancellationToken: ct);
        }

        public static async Task CleanupAsync(ITelegramBotClient bot, long chatId, long senderId, CancellationToken ct)
        {
            if (!await EnsureAdminAsync(bot, chatId, senderId, ct))
                return;

            if (!ModInit.conf.enable_cleanup)
            {
                await bot.SendMessage(chatId, "Очистка отключена: <code>enable_cleanup=false</code>.",
                    parseMode: ParseMode.Html, cancellationToken: ct);
                return;
            }

            await bot.SendMessage(chatId, "⏳ Очистка неактивных устройств…", cancellationToken: ct);
            try
            {
                int removed = ModInit.Store.CleanupInactiveDevices();
                await bot.SendMessage(chatId, $"✅ Готово. Удалено записей устройств: {removed}", cancellationToken: ct);
            }
            catch (Exception ex)
            {
                FileLog.Write("[Telegram] cleanup failed", ex);
                await bot.SendMessage(chatId, "❌ Ошибка очистки: " + ex.Message, cancellationToken: ct);
            }
        }

        /// <summary>ap|page|tgid и rp|page|tgid — решение по заявке.</summary>
        public static async Task ResolvePendingAsync(ITelegramBotClient bot, CallbackQuery cb, bool approve, CancellationToken ct)
        {
            if (!await EnsureCallbackAdminAsync(bot, cb, ct))
                return;

            string data = cb.Data ?? "";
            string prefix = approve ? CbApprovePending : CbRejectPending;
            if (!TryParsePageTarget(data, prefix, out int page, out string targetId))
            {
                await AnswerAsync(bot, cb, "Некорректные данные кнопки.", showAlert: true, ct);
                return;
            }

            if (approve)
            {
                var outcome = ModInit.Store.TryApproveRegistrationPending(targetId);
                if (outcome == TelegramStore.PendingDecisionOutcome.NotFound)
                {
                    await AnswerAsync(bot, cb, "Пользователь не найден.", showAlert: true, ct);
                    return;
                }

                if (outcome == TelegramStore.PendingDecisionOutcome.NotPending)
                {
                    await AnswerAsync(bot, cb, "Пользователь не в статусе ожидания подтверждения.", showAlert: true, ct);
                    return;
                }
            }
            else
            {
                var outcome = ModInit.Store.TryRejectRegistrationPending(targetId);
                if (outcome == TelegramStore.PendingDecisionOutcome.CannotRejectAdmin)
                {
                    await AnswerAsync(bot, cb, "Администратора нельзя отклонить.", showAlert: true, ct);
                    return;
                }

                if (outcome == TelegramStore.PendingDecisionOutcome.NotFound)
                {
                    await AnswerAsync(bot, cb, "Пользователь не найден.", showAlert: true, ct);
                    return;
                }

                if (outcome == TelegramStore.PendingDecisionOutcome.NotPending)
                {
                    await AnswerAsync(bot, cb, "Пользователь не в статусе ожидания подтверждения.", showAlert: true, ct);
                    return;
                }
            }

            FileLog.Write($"[Telegram] Заявка {(approve ? "одобрена" : "отклонена")} tgId={targetId}, admin={cb.From.Id}");

            if (approve)
            {
                var approved = ModInit.Store.FindByTelegramId(targetId);
                if (approved != null && !ModInit.Store.IsActive(approved))
                {
                    await AnswerAsync(bot, cb, "Доступ не активирован: срок истёк или запись отключена.", showAlert: true, ct);
                    return;
                }

                await QrAccessFlow.TryCompletePendingLoginAsync(bot, targetId, ct);
            }

            var msg = cb.Message;
            if (msg != null && msg.Text != null && msg.Text.IndexOf("Пользователи", StringComparison.Ordinal) >= 0)
            {
                await QrAccessFlow.ShowUsersAsync(bot, msg.Chat.Id, cb.From.Id, page, ct);
            }
            else if (msg != null)
            {
                string suffix = approve
                    ? "\n\n✅ <b>Подтверждено</b> — доступ включён."
                    : "\n\n❌ <b>Отклонено</b> — запись пользователя удалена из базы.";
                try
                {
                    await bot.EditMessageText(msg.Chat.Id, msg.MessageId, msg.Text + suffix,
                        parseMode: ParseMode.Html, replyMarkup: null, cancellationToken: ct);
                }
                catch (Exception ex)
                {
                    FileLog.Write("[Telegram] pending decision edit failed", ex);
                }
            }

            await AnswerAsync(bot, cb, approve ? "Доступ подтверждён." : "Запись удалена.", ct: ct);
        }

        /// <summary>d|page|tgid и e|page|tgid — отключение/включение пользователя.</summary>
        public static async Task SetDisabledAsync(ITelegramBotClient bot, CallbackQuery cb, bool disable, CancellationToken ct)
        {
            if (!await EnsureCallbackAdminAsync(bot, cb, ct))
                return;

            string data = cb.Data ?? "";
            string prefix = disable ? CbDisableUser : CbEnableUser;
            if (!TryParsePageTarget(data, prefix, out int page, out string targetId))
            {
                await AnswerAsync(bot, cb, "Некорректные данные кнопки.", showAlert: true, ct);
                return;
            }

            string actorTgId = cb.From.Id.ToString();
            if (disable && string.Equals(targetId, actorTgId, StringComparison.Ordinal))
            {
                await AnswerAsync(bot, cb, "Нельзя отключить самого себя.", showAlert: true, ct);
                return;
            }

            var outcome = ModInit.Store.TrySetUserDisabled(targetId, disable);
            if (outcome == TelegramStore.SetUserDisabledOutcome.NotFound)
            {
                await AnswerAsync(bot, cb, "Пользователь не найден.", showAlert: true, ct);
                return;
            }

            if (outcome == TelegramStore.SetUserDisabledOutcome.CannotDisableAdmin)
            {
                await AnswerAsync(bot, cb, "Администратора нельзя отключить.", showAlert: true, ct);
                return;
            }

            var msg = cb.Message;
            if (msg != null)
                await QrAccessFlow.ShowUsersAsync(bot, msg.Chat.Id, cb.From.Id, page, ct);

            await AnswerAsync(bot, cb, disable ? "Доступ отключён." : "Доступ включён.", ct: ct);
        }

        internal static bool TryParsePageTarget(string data, string prefix, out int page, out string targetId)
        {
            page = 0;
            targetId = "";

            if (!data.StartsWith(prefix, StringComparison.Ordinal))
                return false;

            string rest = data.Substring(prefix.Length);
            var parts = rest.Split('|', 2);
            if (parts.Length != 2
                || !int.TryParse(parts[0], out page)
                || page < 0
                || string.IsNullOrWhiteSpace(parts[1]))
                return false;

            targetId = parts[1].Trim();
            return true;
        }

        static async Task<bool> EnsureAdminAsync(ITelegramBotClient bot, long chatId, long senderId, CancellationToken ct)
        {
            if (Text.IsAdmin(senderId))
                return true;

            await bot.SendMessage(chatId, "Команда только для администраторов.", cancellationToken: ct);
            return false;
        }

        static async Task<bool> EnsureCallbackAdminAsync(ITelegramBotClient bot, CallbackQuery cb, CancellationToken ct)
        {
            if (Text.IsAdmin(cb.From.Id))
                return true;

            await AnswerAsync(bot, cb, "Недоступно.", showAlert: true, ct);
            return false;
        }

        static async Task AnswerAsync(ITelegramBotClient bot, CallbackQuery cb, string? text = null, bool showAlert = false, CancellationToken ct = default)
        {
            try { await bot.AnswerCallbackQuery(cb.Id, text, showAlert: showAlert, cancellationToken: ct); }
            catch { /* кнопка могла быть уже отвечена */ }
        }

        const string SetUserUsage =
            "<b>Изменение пользователя (accsdb)</b>\n\n" +
            "<code>/setuser &lt;telegramId&gt; &lt;команда&gt; …</code>\n\n" +
            "<b>Команды:</b>\n" +
            "• <code>group</code> &lt;n&gt; или <code>clear</code>\n" +
            "• <code>expires</code> &lt;дата ISO или yyyy-MM-dd&gt; или <code>clear</code>\n" +
            "• <code>role</code> user | admin\n" +
            "• <code>lang</code> &lt;код&gt;\n" +
            "• <code>comment</code> &lt;текст&gt;\n" +
            "• <code>banmsg</code> &lt;текст&gt;\n" +
            "• <code>passwd</code> on | off\n" +
            "• <code>ban</code> on | off — бан в accsdb (учётка TG активна); текст — <code>banmsg</code>\n" +
            "• <code>ids</code> uid1,uid2 или <code>clear</code>\n" +
            "• <code>param</code> ключ=значение\n" +
            "• <code>clearparam</code> ключ\n" +
            "• <code>clear</code> group ban ban_msg comment … — сброс полей accs\n\n" +
            "Пока аккаунт <b>ожидает подтверждения</b>, UID <b>не попадает</b> в accsdb (при привязке лишний UID удаляется из users.json).\n\n" +
            "После изменения при включённом sync данные уходят в корневой <code>users.json</code>.";
    }
}
