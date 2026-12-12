#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Telegram.Auth;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;
using Telegram.Gate;

namespace Telegram.Bot
{
    /// <summary>
    /// QR/deep-link вход и заявки на доступ: подтверждение живой сессии, запрос доступа,
    /// одобрение/отклонение админом и старый список токен-строк QRAuth. Пароль не создаётся:
    /// доступ — это UID устройства, привязанный к Telegram и записанный AccsdbSync.
    /// </summary>
    public static class QrAccessFlow
    {
        const string BtnRequestAccess = "🔑  Запросить доступ";
        const int UsersPageSize = 8;
        const int LegacyPageSize = 20;

        static readonly TimeSpan RequestCooldown = TimeSpan.FromMinutes(10);
        static readonly ConcurrentDictionary<long, DateTime> _lastRequest = new();
        static readonly ConcurrentDictionary<long, string> _pendingRequesterNames = new();
        static readonly ConcurrentDictionary<long, string> _pendingUsernames = new();
        static readonly ConcurrentDictionary<long, string> _pendingQrSessions = new();
        static readonly ConcurrentDictionary<long, int> _usersMenuMessageId = new();

        /// <summary>/start qr_&lt;id&gt; или /start tg_&lt;id&gt;: при активном доступе
        /// показываем кнопку подтверждения, иначе запоминаем сессию и просим доступ.</summary>
        public static async Task HandleQrStartAsync(ITelegramBotClient bot, Message msg, string sessionId, bool fromQr, CancellationToken ct)
        {
            long userId = msg.From?.Id ?? 0;
            long chatId = msg.Chat.Id;

            if (msg.Chat.Type != ChatType.Private || chatId != userId)
            {
                await bot.SendMessage(chatId, "Вход через Telegram — только в личном чате с ботом.", cancellationToken: ct);
                return;
            }

            if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Length > 32)
            {
                await bot.SendMessage(chatId, "Некорректная ссылка входа.", cancellationToken: ct);
                return;
            }

            var existing = ModInit.Store.FindByTelegramId(userId.ToString());
            if (!ModInit.Store.IsActive(existing))
            {
                // Админ уже заведён EnsureAdminUsers; если запись почему-то неактивна,
                // обычная панель ему всё равно полезнее тупика с «запросить доступ».
                if (Text.IsAdmin(userId))
                {
                    await SendWelcomeAsync(bot, msg, ct);
                    return;
                }

                _pendingQrSessions[userId] = sessionId;

                // Скан уже означает намерение войти: заявка уходит админам сразу,
                // без лишнего нажатия «Запросить доступ».
                if (msg.From is { } from)
                {
                    string? error = await SubmitAccessRequestAsync(bot, from, ct);
                    if (error != null)
                        await bot.SendMessage(chatId, error, cancellationToken: ct);
                    else if (!ModInit.conf.notify_admins_on_pending_provision)
                        await bot.SendMessage(chatId, RequestSentText, cancellationToken: ct);
                }

                return;
            }

            if (Text.IsAdmin(userId))
            {
                // Роль доверенная: скан с подтверждённого телефона админа сразу выдаёт
                // доступ показанному устройству, без лишнего нажатия.
                string? error = await ConfirmSessionAsync(userId, msg.From?.Username, sessionId, fromQr, ct);
                await bot.SendMessage(chatId, error ?? "✅  Вход подтверждён. Lampa на экране войдёт сама.", cancellationToken: ct);
                return;
            }

            var kb = new InlineKeyboardMarkup(new[]
            {
                new[] { InlineKeyboardButton.WithCallbackData("✅  Подтвердить вход", (fromQr ? "qrauth:" : "tgauth:") + sessionId) }
            });

            await bot.SendMessage(chatId,
                fromQr
                    ? "🖥  Кто-то отсканировал QR-код на экране входа Lampa.\n\nЕсли это вы — нажмите кнопку ниже."
                    : "🖥  Кто-то пытается войти в Lampa через Telegram.\n\nЕсли это вы — нажмите кнопку ниже.",
                replyMarkup: kb, cancellationToken: ct);
        }

        static async Task SendWelcomeAsync(ITelegramBotClient bot, Message msg, CancellationToken ct)
        {
            long userId = msg.From?.Id ?? 0;
            long chatId = msg.Chat.Id;

            if (Text.IsAdmin(userId))
            {
                await bot.SendMessage(chatId,
                    "👑  Привет, админ!\n\nЭтот бот подтверждает вход в Lampa через Telegram и обрабатывает заявки на доступ.",
                    replyMarkup: BotTexts.Menu(true), cancellationToken: ct);
                return;
            }

            var kb = new InlineKeyboardMarkup(new[]
            {
                new[] { InlineKeyboardButton.WithCallbackData(BtnRequestAccess, "reqaccess") }
            });

            await bot.SendMessage(chatId,
                BotTexts.Start(ModInit.conf) + "\n\nЭтот бот подтверждает вход в Lampa через Telegram и может запросить для вас доступ у администратора.",
                replyMarkup: kb, cancellationToken: ct);
        }

        /// <summary>Callback-ветки доступа. Возвращает false для чужих префиксов, чтобы
        /// роутер мог отдать их следующей задаче.</summary>
        public static async Task<bool> TryHandleCallbackAsync(ITelegramBotClient bot, CallbackQuery cb, CancellationToken ct)
        {
            string data = cb.Data ?? "";

            if (data == "reqaccess") { await HandleRequestAccessAsync(bot, cb, ct); return true; }
            if (data.StartsWith("grant:", StringComparison.Ordinal)) { await HandleGrantAsync(bot, cb, data.Substring(6), ct); return true; }
            if (data.StartsWith("deny:", StringComparison.Ordinal)) { await HandleDenyAsync(bot, cb, data.Substring(5), ct); return true; }
            if (data.StartsWith("qrauth:", StringComparison.Ordinal)) { await HandleQrAuthAsync(bot, cb, data.Substring(7), fromQr: true, ct); return true; }
            if (data.StartsWith("tgauth:", StringComparison.Ordinal)) { await HandleQrAuthAsync(bot, cb, data.Substring(7), fromQr: false, ct); return true; }
            if (data == "ulist" || data.StartsWith("ulist:", StringComparison.Ordinal)) { await HandleUListAsync(bot, cb, data, ct); return true; }
            if (data.StartsWith("uview:", StringComparison.Ordinal)) { await HandleUViewAsync(bot, cb, data.Substring(6), ct); return true; }
            if (data.StartsWith("ublockask:", StringComparison.Ordinal)) { await HandleUBlockAskAsync(bot, cb, data.Substring(10), ct); return true; }
            if (data.StartsWith("ublockconfirm:", StringComparison.Ordinal)) { await HandleUBlockConfirmAsync(bot, cb, data.Substring(14), ct); return true; }
            if (data.StartsWith("uunblock:", StringComparison.Ordinal)) { await HandleUUnblockAsync(bot, cb, data.Substring(9), ct); return true; }
            if (data.StartsWith("udel:", StringComparison.Ordinal)) { await HandleUDeleteAskAsync(bot, cb, data.Substring(6), ct); return true; }
            if (data.StartsWith("udelok:", StringComparison.Ordinal)) { await HandleUDeleteAsync(bot, cb, data.Substring(8), ct); return true; }

            return false;
        }

        static async Task HandleQrAuthAsync(ITelegramBotClient bot, CallbackQuery cb, string sessionId, bool fromQr, CancellationToken ct)
        {
            string? error = await ConfirmSessionAsync(cb.From.Id, cb.From.Username, sessionId, fromQr, ct);
            if (error != null)
            {
                await bot.AnswerCallbackQuery(cb.Id, error, showAlert: true, cancellationToken: ct);
                return;
            }

            await bot.AnswerCallbackQuery(cb.Id, "✅  Готово", cancellationToken: ct);

            long chatId = cb.Message?.Chat.Id ?? 0;
            int msgId = cb.Message?.MessageId ?? 0;
            if (chatId != 0 && msgId != 0)
            {
                try
                {
                    await bot.EditMessageText(chatId, msgId, fromQr
                        ? "✅  Вход подтверждён. Lampa на экране войдёт сама."
                        : "✅  Вход подтверждён. Вернитесь в Lampa — вход выполнится сам.", cancellationToken: ct);
                }
                catch (Exception ex)
                {
                    FileLog.Write("[Telegram] QR confirm edit failed", ex);
                }
            }
        }

        /// <summary>Привязывает устройство из сессии и подтверждает вход. null — успех,
        /// иначе текст ошибки для пользователя.</summary>
        static async Task<string?> ConfirmSessionAsync(long userId, string? username, string sessionId, bool fromQr, CancellationToken ct)
        {
            string telegramId = userId.ToString();
            string expired = fromQr
                ? "Ссылка устарела, отсканируйте QR заново."
                : "Ссылка устарела. Нажмите «Войти через Telegram» ещё раз.";

            string? uid = QrSessions.Uid(sessionId);
            if (string.IsNullOrWhiteSpace(uid))
                return expired;

            {
                var existing = ModInit.Store.FindByTelegramId(telegramId);
                if (existing != null
                    && !existing.Disabled
                    && !existing.RegistrationPending
                    && !ModInit.Store.IsActive(existing))
                    return "Доступ истёк. Запросите доступ у администратора.";

                try
                {
                    var outcome = ModInit.Store.BindDevice(telegramId, username, uid, null, "qr");
                    var bound = ModInit.Store.FindByTelegramId(telegramId);

                    if (outcome.PendingAdminApproval || bound?.RegistrationPending == true)
                        return "Заявка ожидает одобрения администратора.";

                    if (bound == null || !ModInit.Store.IsActive(bound))
                    {
                        ModInit.Store.TryUnbindDevice(telegramId, uid);
                        return "Доступ истёк. Запросите доступ у администратора.";
                    }
                }
                catch (TelegramAuthBindException ex)
                {
                    FileLog.Write($"[Telegram] QR bind failed (tgId={telegramId})", ex);
                    return ex.FailureKind switch
                    {
                        TelegramAuthBindFailureKind.UserDisabled => "Доступ не активен.",
                        TelegramAuthBindFailureKind.DeviceConflict => "Это устройство уже привязано к другому аккаунту.",
                        _ => "Доступ не активен. Запросите доступ у администратора."
                    };
                }
                catch (Exception ex)
                {
                    FileLog.Write($"[Telegram] QR bind failed (tgId={telegramId})", ex);
                    return "Ошибка на сервере, смотри tgbot.log.";
                }
            }

            if (!QrSessions.Confirm(sessionId))
            {
                ModInit.Store.TryUnbindDevice(telegramId, uid);
                return expired;
            }

            return null;
        }

        static async Task HandleRequestAccessAsync(ITelegramBotClient bot, CallbackQuery cb, CancellationToken ct)
        {
            string? error = await SubmitAccessRequestAsync(bot, cb.From, ct);
            await bot.AnswerCallbackQuery(cb.Id, error ?? RequestSentText,
                showAlert: error != null, cancellationToken: ct);
        }

        /// <summary>Отправляет заявку админам и подтверждение пользователю. null — отправлена,
        /// иначе текст причины, которую надо показать.</summary>
        static async Task<string?> SubmitAccessRequestAsync(ITelegramBotClient bot, User from, CancellationToken ct)
        {
            long userId = from.Id;

            var existing = ModInit.Store.FindByTelegramId(userId.ToString());
            if (ModInit.Store.IsActive(existing))
                return "У вас уже есть доступ.";

            // Просроченная запись не превращается в заявку: одобрение не вернуло бы
            // доступ, пока админ не продлит срок.
            if (existing != null && !TelegramStore.IsRegistrationPending(existing)
                && existing.ExpiresAt.HasValue && existing.ExpiresAt.Value.ToUniversalTime() < DateTime.UtcNow)
                return "Срок доступа истёк. Попросите администратора продлить его.";

            if (existing != null && existing.Disabled && !TelegramStore.IsRegistrationPending(existing))
                return "Доступ отключён администратором.";

            var admins = ModInit.conf.admin_ids ?? Array.Empty<long>();
            if (admins.Length == 0)
                return "Администратор не настроен.";

            if (_lastRequest.TryGetValue(userId, out var last) && DateTime.UtcNow - last < RequestCooldown)
                return "Заявка уже отправлена, дождитесь ответа администратора.";

            _lastRequest[userId] = DateTime.UtcNow;

            string name = from.Username is { Length: > 0 } uname
                ? $"@{uname} / {from.FirstName}"
                : from.FirstName;
            _pendingRequesterNames[userId] = name;
            _pendingUsernames[userId] = from.Username ?? "";

            // Заявка живёт в сторе, а не только в памяти: админ увидит её в /users и
            // сможет одобрить, даже если уведомления в Telegram выключены.
            PruneStalePending();
            ModInit.Store.EnsurePendingRequest(userId, from.Username);

            bool notify = ModInit.conf.notify_admins_on_pending_provision;

            if (notify)
            {
                var kb = new InlineKeyboardMarkup(new[]
                {
                    new[]
                    {
                        InlineKeyboardButton.WithCallbackData("✅  Одобрить", "grant:" + userId),
                        InlineKeyboardButton.WithCallbackData("❌  Отклонить", "deny:" + userId)
                    }
                });

                string caption = BuildRequestCard(from);

                InputFile? photo = null;
                try
                {
                    var photos = await bot.GetUserProfilePhotos(userId, limit: 1, cancellationToken: ct);
                    if (photos.Photos.Length > 0)
                        photo = InputFile.FromFileId(photos.Photos[0][^1].FileId);
                }
                catch (Exception ex)
                {
                    FileLog.Write($"[Telegram] GetUserProfilePhotos failed (tgId={userId})", ex);
                }

                foreach (long adminId in admins)
                {
                    try
                    {
                        if (photo != null)
                            await bot.SendPhoto(adminId, photo, caption: caption, parseMode: ParseMode.Html, replyMarkup: kb, cancellationToken: ct);
                        else
                            await bot.SendMessage(adminId, caption, parseMode: ParseMode.Html, replyMarkup: kb, cancellationToken: ct);
                    }
                    catch (Exception ex)
                    {
                        FileLog.Write($"[Telegram] notify admin {adminId} failed", ex);
                    }
                }
            }

            try
            {
                await bot.SendMessage(userId, notify
                    ? "📨  Заявка на доступ отправлена администратору. Как только её одобрят, это устройство войдёт само."
                    : "📨  Заявка на доступ сохранена. Администратор увидит её в списке пользователей.", cancellationToken: ct);
            }
            catch (Exception ex)
            {
                FileLog.Write($"[Telegram] notify user {userId} failed (reqaccess ack)", ex);
            }

            return null;
        }

        /// <summary>Заявка, по которой не приняли решение, не должна держать карты
        /// в памяти вечно: чистим записи старше суток и мёртвые QR-сессии.</summary>
        static void PruneStalePending()
        {
            var cutoff = DateTime.UtcNow.AddDays(-1);

            foreach (var pair in _lastRequest)
            {
                if (pair.Value >= cutoff)
                    continue;

                _lastRequest.TryRemove(pair.Key, out _);
                _pendingRequesterNames.TryRemove(pair.Key, out _);
                _pendingUsernames.TryRemove(pair.Key, out _);
                _pendingQrSessions.TryRemove(pair.Key, out _);
                _usersMenuMessageId.TryRemove(pair.Key, out _);
            }

            foreach (var pair in _pendingQrSessions)
                if (QrSessions.Uid(pair.Value) == null)
                    _pendingQrSessions.TryRemove(pair.Key, out _);
        }

        static string RequestSentText => ModInit.conf.notify_admins_on_pending_provision
            ? "Заявка отправлена администратору."
            : "Заявка сохранена. Администратор увидит её в списке.";

        static string BuildRequestCard(User u)
        {
            string fullName = string.IsNullOrWhiteSpace(u.LastName) ? u.FirstName : $"{u.FirstName} {u.LastName}";
            var lines = new List<string>
            {
                "📥  <b>Новая заявка на доступ</b>",
                "",
                $"👤  <b>{HtmlEsc(fullName)}</b>"
            };
            if (!string.IsNullOrWhiteSpace(u.Username))
                lines.Add($"🔗  @{HtmlEsc(u.Username)}");
            lines.Add($"🆔  <code>{u.Id}</code>");
            if (!string.IsNullOrWhiteSpace(u.LanguageCode))
                lines.Add($"🌐  {HtmlEsc(u.LanguageCode)}");
            if (u.IsPremium)
                lines.Add("⭐  Telegram Premium");

            return string.Join("\n", lines);
        }

        static void ClearPending(long tgId)
        {
            _pendingRequesterNames.TryRemove(tgId, out _);
            _pendingUsernames.TryRemove(tgId, out _);
            _pendingQrSessions.TryRemove(tgId, out _);
            _lastRequest.TryRemove(tgId, out _);
        }

        static async Task HandleGrantAsync(ITelegramBotClient bot, CallbackQuery cb, string tgIdStr, CancellationToken ct)
        {
            if (!Text.IsAdmin(cb.From.Id))
            {
                await bot.AnswerCallbackQuery(cb.Id, "Недоступно.", showAlert: true, cancellationToken: ct);
                return;
            }
            if (!long.TryParse(tgIdStr, out long tgId))
            {
                await bot.AnswerCallbackQuery(cb.Id, cancellationToken: ct);
                return;
            }

            string telegramId = tgId.ToString();
            string requester = _pendingRequesterNames.TryGetValue(tgId, out var pendingName) ? pendingName : telegramId;
            string username = _pendingUsernames.TryGetValue(tgId, out var pendingUsername) ? pendingUsername : "";

            var user = ModInit.Store.FindByTelegramId(telegramId);
            if (user != null && user.Disabled && !user.RegistrationPending)
            {
                await bot.AnswerCallbackQuery(cb.Id, "Пользователь заблокирован.", showAlert: true, cancellationToken: ct);
                return;
            }

            var approveOutcome = ModInit.Store.TryApproveRegistrationPending(telegramId);
            if (approveOutcome == TelegramStore.PendingDecisionOutcome.NotPending)
            {
                ClearPending(tgId);
                await bot.AnswerCallbackQuery(cb.Id, "Заявка уже обработана.", showAlert: true, cancellationToken: ct);
                return;
            }
            if (approveOutcome == TelegramStore.PendingDecisionOutcome.NotFound)
            {
                ClearPending(tgId);
                await bot.AnswerCallbackQuery(cb.Id, "Заявка уже обработана.", showAlert: true, cancellationToken: ct);
                return;
            }

            var approved = ModInit.Store.FindByTelegramId(telegramId);
            if (approved == null)
            {
                ClearPending(tgId);
                await bot.AnswerCallbackQuery(cb.Id, "Пользователь не найден.", showAlert: true, cancellationToken: ct);
                return;
            }

            if (!ModInit.Store.IsActive(approved))
            {
                ClearPending(tgId);
                await bot.AnswerCallbackQuery(cb.Id, "Доступ не активирован: срок истёк или запись отключена.", showAlert: true, cancellationToken: ct);
                return;
            }

            _pendingQrSessions.TryGetValue(tgId, out string? sessionId);
            string? uid = sessionId != null ? QrSessions.Uid(sessionId) : null;

            bool bound = false;
            if (!string.IsNullOrWhiteSpace(uid))
            {
                try
                {
                    ModInit.Store.BindDevice(telegramId, username, uid, null, "qr");
                    bound = true;
                }
                catch (Exception ex)
                {
                    FileLog.Write($"[Telegram] grant bind failed (tgId={telegramId})", ex);
                }
            }

            bool autoConfirmed = bound && sessionId != null && QrSessions.Confirm(sessionId);

            ClearPending(tgId);

            FileLog.Write($"[Telegram] Доступ выдан tgId={telegramId}, admin={cb.From.Id}, autoConfirm={autoConfirmed}");
            await bot.AnswerCallbackQuery(cb.Id, "✅  Доступ выдан.", cancellationToken: ct);
            await TryMarkHandledAsync(bot, cb, "✅", requester, ct);

            string text = autoConfirmed
                ? "✅  Администратор выдал вам доступ к Lampa. Вернитесь в Lampa — вход выполнится сам."
                : "✅  Администратор выдал вам доступ к Lampa.\n\nВернитесь на экран входа Lampa и войдите через Telegram ещё раз.";

            try
            {
                await bot.SendMessage(tgId, text, replyMarkup: BotTexts.Menu(false), cancellationToken: ct);
            }
            catch (Exception ex)
            {
                FileLog.Write($"[Telegram] notify user {tgId} failed", ex);
            }
        }

        /// <summary>Одобрение из `/users`: если у заявки была QR-сессия, привязывает
        /// показанное устройство, чтобы вход завершился без повторного скана.</summary>
        public static async Task TryCompletePendingLoginAsync(ITelegramBotClient bot, string telegramId, CancellationToken ct)
        {
            if (!long.TryParse(telegramId, out long tgId))
                return;

            if (!_pendingQrSessions.TryRemove(tgId, out string? sessionId))
                return;

            _pendingRequesterNames.TryRemove(tgId, out _);
            _pendingUsernames.TryRemove(tgId, out _);
            _lastRequest.TryRemove(tgId, out _);

            string? uid = QrSessions.Uid(sessionId);
            if (string.IsNullOrWhiteSpace(uid))
                return;

            try
            {
                ModInit.Store.BindDevice(telegramId, null, uid, null, "qr");
            }
            catch (Exception ex)
            {
                FileLog.Write($"[Telegram] pending approve bind failed (tgId={telegramId})", ex);
                return;
            }

            if (!QrSessions.Confirm(sessionId))
                return;

            try
            {
                await bot.SendMessage(tgId, "✅  Администратор выдал вам доступ к Lampa. Вернитесь в Lampa — вход выполнится сам.",
                    replyMarkup: BotTexts.Menu(false), cancellationToken: ct);
            }
            catch (Exception ex)
            {
                FileLog.Write($"[Telegram] notify user {tgId} failed (pending approve)", ex);
            }
        }

        static async Task HandleDenyAsync(ITelegramBotClient bot, CallbackQuery cb, string tgIdStr, CancellationToken ct)
        {
            if (!Text.IsAdmin(cb.From.Id))
            {
                await bot.AnswerCallbackQuery(cb.Id, "Недоступно.", showAlert: true, cancellationToken: ct);
                return;
            }
            if (!long.TryParse(tgIdStr, out long tgId))
            {
                await bot.AnswerCallbackQuery(cb.Id, cancellationToken: ct);
                return;
            }

            string telegramId = tgId.ToString();
            string requester = _pendingRequesterNames.TryGetValue(tgId, out var pendingName) ? pendingName : telegramId;

            var outcome = ModInit.Store.TryRejectRegistrationPending(telegramId);

            _pendingRequesterNames.TryRemove(tgId, out _);
            _pendingUsernames.TryRemove(tgId, out _);
            _pendingQrSessions.TryRemove(tgId, out _);
            _lastRequest.TryRemove(tgId, out _);

            if (outcome == TelegramStore.PendingDecisionOutcome.CannotRejectAdmin)
            {
                await bot.AnswerCallbackQuery(cb.Id, "Администратора нельзя отклонить.", showAlert: true, cancellationToken: ct);
                return;
            }

            if (outcome != TelegramStore.PendingDecisionOutcome.Ok)
            {
                await bot.AnswerCallbackQuery(cb.Id, "Заявка уже обработана.", showAlert: true, cancellationToken: ct);
                return;
            }

            await bot.AnswerCallbackQuery(cb.Id, "Отклонено.", cancellationToken: ct);
            await TryMarkHandledAsync(bot, cb, "❌", requester, ct);

            try
            {
                await bot.SendMessage(tgId, "❌  Администратор отклонил заявку на доступ.", cancellationToken: ct);
            }
            catch (Exception ex)
            {
                FileLog.Write($"[Telegram] notify user {tgId} failed (deny)", ex);
            }
        }

        /// <summary>Список стора с пагинацией и последним блоком «Старые пароли» —
        /// токен-строки QRAuth в корневом users.json (tg_id есть, ids нет).</summary>
        public static async Task ShowUsersAsync(ITelegramBotClient bot, long chatId, long senderId, int page, CancellationToken ct)
        {
            if (!Text.IsAdmin(senderId))
                return;

            var users = ModInit.Store.GetUsers();
            var legacy = ReadLegacyPasswords();

            int pages = Math.Max(1, (users.Count + UsersPageSize - 1) / UsersPageSize);
            if (page < 0) page = 0;
            if (page >= pages) page = pages - 1;

            var lines = new List<string> { $"👥  <b>Пользователи ({users.Count})</b>" };

            if (users.Count == 0)
            {
                lines.Add("Нет пользователей стора.");
            }
            else
            {
                foreach (var u in users.Skip(page * UsersPageSize).Take(UsersPageSize))
                {
                    string icon = ModInit.Store.IsActive(u) ? "✅" : u.Disabled ? "⛔" : "⏳";
                    string name = string.IsNullOrWhiteSpace(u.TgUsername)
                        ? u.TelegramId
                        : $"{u.TelegramId} @{u.TgUsername}";
                    lines.Add($"{icon}  {HtmlEsc(name)} — {HtmlEsc(u.Role)}");
                }

                if (pages > 1)
                    lines.Add($"Страница {page + 1}/{pages}");
            }

            lines.Add("");
            lines.Add($"<b>Старые пароли</b> ({legacy.Count})");
            if (legacy.Count == 0)
                lines.Add("Нет.");

            var rows = new List<InlineKeyboardButton[]>();
            foreach (var pendingUser in users.Skip(page * UsersPageSize).Take(UsersPageSize))
            {
                if (string.Equals(pendingUser.TelegramId, senderId.ToString(), StringComparison.Ordinal))
                    continue;

                string label = string.IsNullOrWhiteSpace(pendingUser.TgUsername)
                    ? pendingUser.TelegramId
                    : "@" + pendingUser.TgUsername;

                if (TelegramStore.IsRegistrationPending(pendingUser))
                {
                    rows.Add(new[]
                    {
                        InlineKeyboardButton.WithCallbackData("✅  " + Truncate(label, 20), "ap|" + page + "|" + pendingUser.TelegramId),
                        InlineKeyboardButton.WithCallbackData("❌  " + Truncate(label, 20), "rp|" + page + "|" + pendingUser.TelegramId)
                    });
                }
                else if (!string.Equals(pendingUser.Role, "admin", StringComparison.OrdinalIgnoreCase))
                {
                    bool disabled = pendingUser.Disabled;
                    rows.Add(new[]
                    {
                        InlineKeyboardButton.WithCallbackData(
                            $"👤 {(disabled ? "✅" : "⛔")}  {Truncate(label, 24)}",
                            (disabled ? "e|" : "d|") + page + "|" + pendingUser.TelegramId),
                        InlineKeyboardButton.WithCallbackData("🗑", "udel|" + page + "|" + pendingUser.TelegramId)
                    });
                }
            }

            foreach (var token in legacy.Take(LegacyPageSize))
            {
                string label = string.IsNullOrWhiteSpace(token.Comment) ? token.TelegramId : token.Comment;
                rows.Add(new[]
                {
                    InlineKeyboardButton.WithCallbackData(
                        $"🔑 {(token.Ban ? "⛔" : "✅")}  {Truncate(label, 24)}",
                        "uview:" + token.Key)
                });
            }

            if (legacy.Count > LegacyPageSize)
                lines.Add($"… старых паролей ещё {legacy.Count - LegacyPageSize}");

            if (pages > 1)
            {
                var nav = new List<InlineKeyboardButton>();
                if (page > 0)
                    nav.Add(InlineKeyboardButton.WithCallbackData("⬅", "ulist:" + (page - 1)));
                if (page < pages - 1)
                    nav.Add(InlineKeyboardButton.WithCallbackData("➡", "ulist:" + (page + 1)));
                if (nav.Count > 0)
                    rows.Add(nav.ToArray());
            }

            await RenderMenuAsync(bot, chatId, string.Join("\n", lines),
                rows.Count > 0 ? new InlineKeyboardMarkup(rows) : null, ct);
        }

        public static async Task ShowStatsAsync(ITelegramBotClient bot, long chatId, long senderId, CancellationToken ct)
        {
            if (!Text.IsAdmin(senderId))
                return;

            var users = ModInit.Store.GetUsers();
            int total = users.Count;
            int active = users.Count(u => ModInit.Store.IsActive(u));
            int banned = users.Count(u => u.Disabled);

            string text = $"📊  Статистика\n\nВсего: {total}\n✅  Активных: {active}\n⛔  Заблокированных: {banned}";
            await bot.SendMessage(chatId, text, cancellationToken: ct);
        }

        static async Task HandleUListAsync(ITelegramBotClient bot, CallbackQuery cb, string data, CancellationToken ct)
        {
            if (!Text.IsAdmin(cb.From.Id))
            {
                await bot.AnswerCallbackQuery(cb.Id, "Недоступно.", showAlert: true, cancellationToken: ct);
                return;
            }

            int page = 0;
            int colon = data.IndexOf(':');
            if (colon >= 0)
                int.TryParse(data.Substring(colon + 1), out page);

            await ShowUsersAsync(bot, cb.Message?.Chat.Id ?? cb.From.Id, cb.From.Id, page, ct);
            await bot.AnswerCallbackQuery(cb.Id, cancellationToken: ct);
        }

        static async Task HandleUViewAsync(ITelegramBotClient bot, CallbackQuery cb, string key, CancellationToken ct)
        {
            if (!Text.IsAdmin(cb.From.Id))
            {
                await bot.AnswerCallbackQuery(cb.Id, "Недоступно.", showAlert: true, cancellationToken: ct);
                return;
            }
            if (FindLegacyPassword(key) == null)
            {
                await bot.AnswerCallbackQuery(cb.Id, "Строка не найдена: старых паролей нет.", showAlert: true, cancellationToken: ct);
                return;
            }

            await ShowLegacyCardAsync(bot, cb.Message?.Chat.Id ?? cb.From.Id, cb.From.Id, key, confirmBlock: false, ct);
            await bot.AnswerCallbackQuery(cb.Id, cancellationToken: ct);
        }

        static async Task HandleUBlockAskAsync(ITelegramBotClient bot, CallbackQuery cb, string key, CancellationToken ct)
        {
            if (!Text.IsAdmin(cb.From.Id))
            {
                await bot.AnswerCallbackQuery(cb.Id, "Недоступно.", showAlert: true, cancellationToken: ct);
                return;
            }
            if (FindLegacyPassword(key) == null)
            {
                await bot.AnswerCallbackQuery(cb.Id, "Строка не найдена: старых паролей нет.", showAlert: true, cancellationToken: ct);
                return;
            }

            await ShowLegacyCardAsync(bot, cb.Message?.Chat.Id ?? cb.From.Id, cb.From.Id, key, confirmBlock: true, ct);
            await bot.AnswerCallbackQuery(cb.Id, cancellationToken: ct);
        }

        static async Task HandleUBlockConfirmAsync(ITelegramBotClient bot, CallbackQuery cb, string key, CancellationToken ct)
        {
            if (!Text.IsAdmin(cb.From.Id))
            {
                await bot.AnswerCallbackQuery(cb.Id, "Недоступно.", showAlert: true, cancellationToken: ct);
                return;
            }
            long chatId = cb.Message?.Chat.Id ?? cb.From.Id;
            var token = FindLegacyPassword(key);
            if (token == null)
            {
                await bot.AnswerCallbackQuery(cb.Id, "Строка не найдена: старых паролей нет.", showAlert: true, cancellationToken: ct);
                return;
            }

            {
                AccsdbSync.SetBanByUid(token.Id, true);
                FileLog.Write($"[Telegram] Старый пароль заблокирован: \"{token.Comment}\" (tg_id={token.TelegramId}), admin={cb.From.Id}");
            }

            await ShowUsersAsync(bot, chatId, cb.From.Id, 0, ct);
            await bot.AnswerCallbackQuery(cb.Id, "Заблокировано.", cancellationToken: ct);
        }

        static async Task HandleUUnblockAsync(ITelegramBotClient bot, CallbackQuery cb, string key, CancellationToken ct)
        {
            if (!Text.IsAdmin(cb.From.Id))
            {
                await bot.AnswerCallbackQuery(cb.Id, "Недоступно.", showAlert: true, cancellationToken: ct);
                return;
            }
            long chatId = cb.Message?.Chat.Id ?? cb.From.Id;
            var token = FindLegacyPassword(key);
            if (token == null)
            {
                await bot.AnswerCallbackQuery(cb.Id, "Строка не найдена: старых паролей нет.", showAlert: true, cancellationToken: ct);
                return;
            }

            {
                AccsdbSync.SetBanByUid(token.Id, false);
                FileLog.Write($"[Telegram] Старый пароль разблокирован: \"{token.Comment}\" (tg_id={token.TelegramId}), admin={cb.From.Id}");
            }

            await ShowUsersAsync(bot, chatId, cb.From.Id, 0, ct);
            await bot.AnswerCallbackQuery(cb.Id, "Разблокировано.", cancellationToken: ct);
        }

        static async Task HandleUDeleteAskAsync(ITelegramBotClient bot, CallbackQuery cb, string rest, CancellationToken ct)
        {
            if (!Text.IsAdmin(cb.From.Id))
            {
                await bot.AnswerCallbackQuery(cb.Id, "Недоступно.", showAlert: true, cancellationToken: ct);
                return;
            }

            if (!Admin.TryParsePageTarget("udel|" + rest, "udel|", out int page, out string targetId))
            {
                await bot.AnswerCallbackQuery(cb.Id, "Некорректные данные кнопки.", showAlert: true, cancellationToken: ct);
                return;
            }

            if (string.Equals(targetId, cb.From.Id.ToString(), StringComparison.Ordinal))
            {
                await bot.AnswerCallbackQuery(cb.Id, "Нельзя удалить самого себя.", showAlert: true, cancellationToken: ct);
                return;
            }

            var user = ModInit.Store.FindByTelegramId(targetId);
            if (user == null)
            {
                await bot.AnswerCallbackQuery(cb.Id, "Пользователь не найден.", showAlert: true, cancellationToken: ct);
                await ShowUsersAsync(bot, cb.Message?.Chat.Id ?? cb.From.Id, cb.From.Id, page, ct);
                return;
            }

            string name = string.IsNullOrWhiteSpace(user.TgUsername) ? targetId : $"{targetId} @{user.TgUsername}";
            string text =
                $"🗑  <b>Удалить Telegram-аккаунт?</b>\n\n" +
                $"👤  <code>{HtmlEsc(name)}</code>\n" +
                $"роль: <b>{HtmlEsc(user.Role)}</b> · устройств: {(user.Devices ?? new List<DeviceRecord>()).Count}\n\n" +
                "Будут удалены запись стора, все устройства, привязки уведомлений и все связанные строки users.json. Действие необратимо.";

            var kb = new InlineKeyboardMarkup(new[]
            {
                new[]
                {
                    InlineKeyboardButton.WithCallbackData("🗑  Удалить", "udelok|" + page + "|" + targetId),
                    InlineKeyboardButton.WithCallbackData("Отмена", "ulist:" + page)
                }
            });

            await RenderMenuAsync(bot, cb.Message?.Chat.Id ?? cb.From.Id, text, kb, ct);
            await bot.AnswerCallbackQuery(cb.Id, cancellationToken: ct);
        }

        static async Task HandleUDeleteAsync(ITelegramBotClient bot, CallbackQuery cb, string rest, CancellationToken ct)
        {
            if (!Text.IsAdmin(cb.From.Id))
            {
                await bot.AnswerCallbackQuery(cb.Id, "Недоступно.", showAlert: true, cancellationToken: ct);
                return;
            }

            if (!Admin.TryParsePageTarget("udelok|" + rest, "udelok|", out int page, out string targetId))
            {
                await bot.AnswerCallbackQuery(cb.Id, "Некорректные данные кнопки.", showAlert: true, cancellationToken: ct);
                return;
            }

            if (string.Equals(targetId, cb.From.Id.ToString(), StringComparison.Ordinal))
            {
                await bot.AnswerCallbackQuery(cb.Id, "Нельзя удалить самого себя.", showAlert: true, cancellationToken: ct);
                return;
            }

            TelegramStore.DeleteUserResult result;
            try
            {
                result = ModInit.Store.TryDeleteUser(targetId);
            }
            catch (Exception ex)
            {
                FileLog.Write($"[Telegram] account delete failed tgId={targetId}", ex);
                await bot.AnswerCallbackQuery(cb.Id, "Ошибка удаления. Повторите ещё раз.", showAlert: true, cancellationToken: ct);
                return;
            }

            if (result.Outcome == TelegramStore.DeleteUserOutcome.NotFound)
            {
                await bot.AnswerCallbackQuery(cb.Id, "Пользователь не найден.", showAlert: true, cancellationToken: ct);
                await ShowUsersAsync(bot, cb.Message?.Chat.Id ?? cb.From.Id, cb.From.Id, page, ct);
                return;
            }

            if (result.Outcome == TelegramStore.DeleteUserOutcome.CannotDeleteLastAdmin)
            {
                await bot.AnswerCallbackQuery(cb.Id, "Нельзя удалить последнего администратора.", showAlert: true, cancellationToken: ct);
                return;
            }

            if (result.Outcome == TelegramStore.DeleteUserOutcome.CannotDeleteConfigAdmin)
            {
                await bot.AnswerCallbackQuery(cb.Id, "Этот ID задан в admin_ids и будет создан заново.", showAlert: true, cancellationToken: ct);
                return;
            }

            ForgetPending(targetId);
            FileLog.Write($"[Telegram] Аккаунт удалён tgId={targetId}, admin={cb.From.Id}, rootRows={result.RemovedRootRows}, notify={result.RemovedNotifyLinks}, subs={result.RemovedNotifySubs}");

            await ShowUsersAsync(bot, cb.Message?.Chat.Id ?? cb.From.Id, cb.From.Id, page, ct);
            await bot.AnswerCallbackQuery(cb.Id, "Аккаунт удалён.", cancellationToken: ct);
        }

        static void ForgetPending(string telegramId)
        {
            if (!long.TryParse(telegramId, out long tgId))
                return;

            _pendingRequesterNames.TryRemove(tgId, out _);
            _pendingUsernames.TryRemove(tgId, out _);
            _pendingQrSessions.TryRemove(tgId, out _);
            _lastRequest.TryRemove(tgId, out _);
        }

        static async Task ShowLegacyCardAsync(ITelegramBotClient bot, long chatId, long senderId, string key, bool confirmBlock, CancellationToken ct)
        {
            var token = FindLegacyPassword(key);
            if (token == null)
            {
                await ShowUsersAsync(bot, chatId, senderId, 0, ct);
                return;
            }

            string name = string.IsNullOrWhiteSpace(token.Comment) ? token.TelegramId : token.Comment;
            var lines = new List<string>
            {
                $"👤  <b>{HtmlEsc(name)}</b>",
                "",
                $"🆔  <code>{HtmlEsc(token.TelegramId)}</code>",
                $"{(token.Ban ? "⛔" : "✅")}  статус: <b>{(token.Ban ? "заблокирован" : "активен")}</b>"
            };

            if (confirmBlock)
            {
                lines.Add("");
                lines.Add("🚫  <b>Заблокировать доступ?</b> Это отключит уже открытую сессию в течение ~1 сек.");
            }

            InlineKeyboardButton[] actionRow;
            if (confirmBlock)
            {
                actionRow = new[]
                {
                    InlineKeyboardButton.WithCallbackData("🚫  Подтвердить", "ublockconfirm:" + key),
                    InlineKeyboardButton.WithCallbackData("Отмена", "uview:" + key)
                };
            }
            else if (token.Ban)
            {
                actionRow = new[]
                {
                    InlineKeyboardButton.WithCallbackData("🔓  Разблокировать", "uunblock:" + key),
                    InlineKeyboardButton.WithCallbackData("⬅  Назад", "ulist")
                };
            }
            else
            {
                actionRow = new[]
                {
                    InlineKeyboardButton.WithCallbackData("🚫  Заблокировать", "ublockask:" + key),
                    InlineKeyboardButton.WithCallbackData("⬅  Назад", "ulist")
                };
            }

            await RenderMenuAsync(bot, chatId, string.Join("\n", lines),
                new InlineKeyboardMarkup(new[] { actionRow }), ct);
        }

        static async Task RenderMenuAsync(ITelegramBotClient bot, long chatId, string text, InlineKeyboardMarkup? kb, CancellationToken ct)
        {
            if (_usersMenuMessageId.TryGetValue(chatId, out int msgId))
            {
                try
                {
                    await bot.EditMessageText(chatId, msgId, text, parseMode: ParseMode.Html, replyMarkup: kb, cancellationToken: ct);
                    return;
                }
                catch
                {
                    // сообщение удалено/слишком старое — отправим новое ниже
                }
            }

            var sent = await bot.SendMessage(chatId, text, parseMode: ParseMode.Html, replyMarkup: kb, cancellationToken: ct);
            _usersMenuMessageId[chatId] = sent.MessageId;
        }

        static async Task TryMarkHandledAsync(ITelegramBotClient bot, CallbackQuery cb, string icon, string requester, CancellationToken ct)
        {
            try
            {
                long chatId = cb.Message?.Chat.Id ?? 0;
                int msgId = cb.Message?.MessageId ?? 0;
                if (chatId == 0 || msgId == 0)
                    return;

                string resultText = $"{icon}  {requester}";

                if (cb.Message?.Photo is { Length: > 0 })
                    await bot.EditMessageCaption(chatId, msgId, caption: resultText, cancellationToken: ct);
                else
                    await bot.EditMessageText(chatId, msgId, resultText, cancellationToken: ct);
            }
            catch (Exception ex)
            {
                FileLog.Write("[Telegram] TryMarkHandledAsync failed", ex);
            }
        }

        sealed class LegacyPasswordRow
        {
            public string Id = "";
            public string TelegramId = "";
            public string Comment = "";
            public bool Ban;

            /// <summary>Стабильный не-секретный ключ для callback_data: id — это
            /// старый пароль, его нельзя класть в кнопку.</summary>
            public string Key => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Id))).ToLowerInvariant()[..12];
        }

        static LegacyPasswordRow? FindLegacyPassword(string key) =>
            ReadLegacyPasswords().FirstOrDefault(x => string.Equals(x.Key, key, StringComparison.Ordinal));

        /// <summary>Read-only чтение корневого users.json: строки старых токен-паролей QRAuth
        /// имеют положительный tg_id и не имеют свойства ids. QRAuth-повреждённые
        /// device-строки имеют tg_id: 0 — это не пароли, их пропускаем.</summary>
        static List<LegacyPasswordRow> ReadLegacyPasswords()
        {
            var result = new List<LegacyPasswordRow>();

            JArray list;
            try
            {
                list = AccsdbSync.ReadRows();
            }
            catch (Exception ex)
            {
                FileLog.Write("[Telegram] users.json read failed", ex);
                return result;
            }

            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is not JObject row)
                    continue;

                string? telegramId = row.Value<string>("tg_id");
                if (string.IsNullOrWhiteSpace(telegramId))
                    continue;

                if (!long.TryParse(telegramId, out long telegramIdValue) || telegramIdValue <= 0)
                    continue;

                if (row["ids"] is JArray)
                    continue;

                string id = row.Value<string>("id") ?? "";
                if (string.IsNullOrWhiteSpace(id))
                    continue;

                result.Add(new LegacyPasswordRow
                {
                    Id = id,
                    TelegramId = telegramId,
                    Comment = row.Value<string>("comment") ?? "",
                    Ban = row.Value<bool?>("ban") == true
                });
            }

            return result;
        }

        static string Truncate(string s, int max) => s.Length <= max ? s : s.Substring(0, max - 1) + "…";

        static string HtmlEsc(string s) => System.Net.WebUtility.HtmlEncode(s);
    }
}
