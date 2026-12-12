#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using Shared;
using Shared.Models.Base;
using Telegram.Auth;
using Telegram.Bot;
using Telegram.Bot.Types.Enums;
using Telegram.Notify;
using Telegram.Notify.Providers;

namespace Telegram.Controllers
{
    /// <summary>
    /// HTTP-контракт уведомлений: `tg-notify.js` и `/api/tg/*`. Перенос прежнего
    /// контроллера уведомлений без изменения путей и DTO; хранилище, кэш и клиенты —
    /// общие с ботом через <see cref="NotifyRuntime"/>.
    /// </summary>
    public class NotifyController : BaseController
    {
        /// <summary>Хранилище делится с ботом: привязка из `/start link_` сразу видна
        /// в `/api/tg/status`, без перезагрузки файла.</summary>
        public static NotifyStore Store => NotifyRuntime.Store;

        static HttpClient Http => NotifyRuntime.Http;

        static HttpClient HttpFast => NotifyRuntime.HttpFast;

        static NotifyCache Cache => NotifyRuntime.Cache;

        /// <summary>Прежний `IsRunning` модуля уведомлений: подсистема включена и бот
        /// поднят. Без этого HTTP-слой отвечал бы там, где старый модуль отказывал.</summary>
        static bool BotRunning => ModInit.notifyEnabled && TelegramBotHost.Bot != null;

        [HttpGet]
        [AllowAnonymous]
        [Route("tg-notify.js")]
        public ActionResult TgNotifyPlugin()
        {
            if (!ModInit.notifyEnabled)
                return NotFound();

            // Каталог модуля знает initspace.path: не угадываем раскладку
            // (module/Community/Telegram, mods/Telegram и т.п.).
            string? file = null;
            if (!string.IsNullOrWhiteSpace(ModInit.modpath))
            {
                string own = Path.Combine(ModInit.modpath, "tg-notify.js");
                if (System.IO.File.Exists(own)) file = own;
            }

            foreach (var p in new[]
            {
                "module/Community/Telegram/tg-notify.js",
                "mods/Community/Telegram/tg-notify.js",
                "module/Tg-notify.bot/tg-notify.js", // legacy folder name
                "mods/TelegramBot/tg-notify.js",
                "module/TelegramBot/tg-notify.js",
                "plugins/tg-notify.js",
                "wwwroot/plugins/tg-notify.js"
            })
            {
                if (file != null) break;
                if (System.IO.File.Exists(p)) { file = p; break; }
            }

            if (file == null)
                return Content(string.Empty, "application/javascript; charset=utf-8");

            var js = System.IO.File.ReadAllText(file);
            js = js.Replace("{localhost}", host);
            return Content(js, "application/javascript; charset=utf-8");
        }

        /// <summary>Уведомления привязываются к тому же Telegram, что и устройство:
        /// после QR-входа чат известен, отдельное подтверждение `link_` не нужно.</summary>
        /// <summary>Пробует связать уведомления по нескольким идентичностям запроса.
        /// accsdb может отдать user_uid старого пароля (12 символов), а устройство
        /// в Telegram-сторе живёт под lampac_unic_id из query (8 символов). Возвращает
        /// uid, под которым связь реально есть, либо null.</summary>
        string? EnsureLinked(string uid, string? deviceUid = null, string action = "api")
        {
            var branches = new List<string>();

            foreach (string candidate in Candidates(uid, deviceUid))
            {
                // Легаси-привязка в группе (chat_id < 0) не считается привязкой:
                // пусть GetLink выдаст token, а /start linkt_ перехватит uid у группы
                // в личном чате. Иначе группа продолжает получать уведомления.
                if (Store.ByUid(candidate) is { } linked && linked.chat_id >= 0)
                    return LogLinked(candidate, "notify", action);

                string step = "miss";

                var stored = ModInit.Store.FindByUid(candidate);
                if (stored != null)
                {
                    if (ModInit.Store.IsActive(stored))
                    {
                        if (TryLink(stored, candidate, "device", action))
                            return candidate;

                        step = "device_no_chat";
                    }
                    else
                    {
                        step = "device_inactive";
                    }
                }

                var accsUser = ModInit.Store.FindUniqueByAccsId(candidate);
                if (accsUser != null)
                {
                    if (ModInit.Store.IsActive(accsUser))
                    {
                        if (TryLink(accsUser, candidate, "accs", action))
                            return candidate;

                        step = "accs_no_chat";
                    }
                    else if (step == "miss")
                    {
                        step = "accs_inactive";
                    }
                }

                // Корневая строка accsdb — последний серверный якорь: owner-поля,
                // telegram:<id> в comment или уникальный @username в comment.
                var rootUser = ResolveRootRowOwner(candidate, out string rootStep);
                if (rootUser != null && TryLink(rootUser, candidate, rootStep, action))
                    return candidate;

                if (step == "miss")
                    step = rootStep;

                branches.Add($"{candidate.Length}:{step}");
            }

            string token = Request.Query["token"].ToString();
            string email = Request.Query["account_email"].ToString();
            FileLog.Write($"[Telegram] notify link miss action={action}: user_uid_len={uid?.Length ?? 0}, uid_len={deviceUid?.Length ?? 0}, token_len={token.Length}, account_email_len={email.Length}, branches={string.Join(";", branches)}");
            return null;
        }

        TelegramUserRecord? ResolveRootRowOwner(string candidate, out string step)
        {
            step = "row_not_found";

            var row = AccsdbSync.FindDirectRow(candidate);
            if (row == null)
                return null;

            string? owner = AccsdbSync.RowOwnerTelegramId(row);
            if (!string.IsNullOrWhiteSpace(owner))
            {
                var user = ModInit.Store.FindByTelegramId(owner);
                if (user == null)
                {
                    step = "owner_user_missing";
                    return null;
                }

                if (!ModInit.Store.IsActive(user))
                {
                    step = "owner_inactive";
                    return null;
                }

                step = "owner";
                return user;
            }

            owner = AccsdbSync.CommentTelegramId(row);
            if (!string.IsNullOrWhiteSpace(owner))
            {
                var user = ModInit.Store.FindByTelegramId(owner);
                if (user == null)
                {
                    step = "comment_id_user_missing";
                    return null;
                }

                if (!ModInit.Store.IsActive(user))
                {
                    step = "comment_id_inactive";
                    return null;
                }

                step = "comment_id";
                return user;
            }

            // @username не доказывает владение: Telegram отдаёт имена повторно.
            // Автолинк только по числовому telegram:<id>.
            step = "no_owner_fields";
            return null;
        }

        bool TryLink(TelegramUserRecord stored, string candidate, string via, string action)
        {
            if (stored == null || string.IsNullOrWhiteSpace(stored.TelegramId))
                return false;

            if (!long.TryParse(stored.TelegramId, out long chatId) || chatId <= 0)
                return false;

            if (!Store.Link(chatId, stored.TgUsername, candidate))
                return false;

            LogLinked(candidate, via, action);
            return true;
        }

        string LogLinked(string candidate, string via, string action)
        {
            FileLog.Write($"[Telegram] notify auto-linked action={action} via={via} uid_len={candidate.Length}");
            return candidate;
        }

        static IEnumerable<string> Candidates(string? uid, string? deviceUid)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string? value in new[] { uid, deviceUid })
            {
                if (string.IsNullOrWhiteSpace(value))
                    continue;

                string trimmed = value.Trim();
                if (seen.Add(trimmed))
                    yield return trimmed;
            }
        }

        [HttpPost]
        [Route("/api/tg/subscribe")]
        public async Task<ActionResult> Subscribe()
        {
            if (!BotRunning)
                return Json(new { success = false, msg = "bot_not_running" });

            var uid = ResolveUid(requestInfo, requestInfo.user_uid, Request.Query["uid"].ToString());
            if (string.IsNullOrEmpty(uid))
                return Json(new { success = false, msg = "no_uid" });

            using var reader = new StreamReader(HttpContext.Request.Body);
            JObject json;
            try
            {
                json = JObject.Parse(await reader.ReadToEndAsync());
            }
            catch (Exception)
            {
                return BadRequest(new { success = false, msg = "invalid_json" });
            }

            string title = json.Value<string>("title") ?? "";
            string voice = json.Value<string>("voice") ?? "";

            string? linkedUid = EnsureLinked(uid, null, "subscribe");
            if (linkedUid == null)
                return Json(new { success = false, msg = "not_linked" });

            var user = Store.ByUid(linkedUid);
            if (user == null)
                return Json(new { success = false, msg = "not_linked" });

            string mirageOrid = json.Value<string>("mirage_orid") ?? "";
            string collapsOrid = json.Value<string>("collaps_orid") ?? "";

            // Выбор озвучки исключающий: одна подписка на тайтл, новая заменяет прежнюю
            // (включая «любую»), иначе уведомления продолжают идти по старой.
            Store.Remove(user.chat_id, json.Value<int>("tmdb_id"), null);

            Store.Add(new Subscription
            {
                chat_id = user.chat_id,
                tmdb_id = json.Value<int>("tmdb_id"),
                title = title,
                voice = voice,
                voice_source = json.Value<string>("voice_source") ?? (string.IsNullOrEmpty(mirageOrid) ? "collaps" : "mirage"),
                mirage_orid = mirageOrid,
                mirage_voice_id = json.Value<int>("mirage_voice_id"),
                collaps_orid = collapsOrid,
                kp_id = json.Value<int>("kp_id"),
                last_season = json.Value<int>("season"),
                last_episode = json.Value<int>("episode"),
                last_voice_episode = json.Value<int>("voice_episode"),
                subscribed_at = DateTime.UtcNow
            });

            var bot = TelegramBotHost.Bot;
            if (bot != null)
            {
                string v = string.IsNullOrEmpty(voice) ? "любая озвучка" : voice;
                try
                {
                    await bot.SendMessage(user.chat_id, $"🔔 Подписка!\n*{Telegram.Bot.Notify.EscapeMd(title)}* — {Telegram.Bot.Notify.EscapeMd(v)}",
                        parseMode: ParseMode.Markdown);
                }
                catch { }
            }

            return Json(new { success = true });
        }

        [HttpPost]
        [Route("/api/tg/unsubscribe")]
        public async Task<ActionResult> Unsubscribe()
        {
            if (!BotRunning)
                return Json(new { success = false, msg = "bot_not_running" });

            var uid = ResolveUid(requestInfo, requestInfo.user_uid, Request.Query["uid"].ToString());
            if (string.IsNullOrEmpty(uid))
                return Json(new { success = false, msg = "no_uid" });

            using var reader = new StreamReader(HttpContext.Request.Body);
            JObject json;
            try
            {
                json = JObject.Parse(await reader.ReadToEndAsync());
            }
            catch (Exception)
            {
                return BadRequest(new { success = false, msg = "invalid_json" });
            }

            string? linkedUid = EnsureLinked(uid, null, "unsubscribe");
            if (linkedUid == null)
                return Json(new { success = false, msg = "not_linked" });

            var user = Store.ByUid(linkedUid);
            if (user == null)
                return Json(new { success = false, msg = "not_linked" });

            bool removed = Store.Remove(user.chat_id, json.Value<int>("tmdb_id"), json.Value<string>("voice"));

            return Json(new { success = true, removed });
        }

        [HttpGet]
        [Route("/api/tg/status")]
        public ActionResult Status(int tmdb_id)
        {
            if (!ModInit.notifyEnabled)
                return Json(new { success = false, msg = "notify_disabled" });

            var uid = ResolveUid(requestInfo, requestInfo.user_uid, Request.Query["uid"].ToString());
            if (string.IsNullOrEmpty(uid))
                return Json(new { success = false, msg = "no_uid" });

            string? linkedUid = EnsureLinked(uid, null, "status");
            if (linkedUid == null)
                return Json(new { success = true, subscribed = false, linked = false, voices = new string[0] });

            var user = Store.ByUid(linkedUid);
            if (user == null)
                return Json(new { success = false, msg = "not_linked" });

            var userSubs = Store.ByChat(user.chat_id).Where(s => s.tmdb_id == tmdb_id).ToList();

            return Json(new
            {
                success = true,
                linked = true,
                subscribed = userSubs.Count > 0,
                voices = userSubs.Select(s => s.voice).ToArray()
            });
        }

        [HttpGet]
        [Route("/api/tg/voices")]
        public async Task<ActionResult> Voices(string title, int year, int season, int tmdb_id)
        {
            if (!ModInit.notifyEnabled)
                return Json(new { success = false, msg = "notify_disabled" });

            return Json(await VoiceSearch.GetVoicesApi(
                title ?? "", year, season, tmdb_id, ModInit.conf, Http, HttpFast, Cache,
                HttpContext.RequestAborted));
        }

        [HttpGet]
        [Route("/api/tg/link")]
        public async Task<ActionResult> GetLink()
        {
            // Только аутентифицированный accsdb-пользователь: ?uid= не создаёт identity
            // и не должен выпускать linkt_ на чужой uid. Исключение — notify-only
            // (accsdb выключен): там uid из запроса и есть bearer-идентификатор.
            string uid;
            if (requestInfo.user == null)
            {
                if (CoreInit.conf?.accsdb?.enable != false || !ModInit.notifyEnabled)
                    return Json(new { success = false, msg = "no_uid" });

                uid = (requestInfo.user_uid ?? Request.Query["uid"].ToString()).Trim();
            }
            else
            {
                uid = ResolveUid(requestInfo, requestInfo.user_uid, Request.Query["uid"].ToString());
            }

            if (string.IsNullOrEmpty(uid))
                return Json(new { success = false, msg = "no_uid" });

            if (!BotRunning)
                return Json(new { success = false, msg = "bot_not_running" });

            if (EnsureLinked(uid, null, "link") != null)
                return Json(new { success = true, linked = true });

            var bot = TelegramBotHost.Bot;
            if (bot == null)
                return Json(new { success = false, msg = "bot_not_running" });

            Telegram.Bot.Types.User me;
            try
            {
                me = await bot.GetMe(HttpContext.RequestAborted);
            }
            catch (Exception ex)
            {
                FileLog.Write("[Telegram] getMe failed (link)", ex);
                return Json(new { success = false, msg = "bot_not_running" });
            }

            if (string.IsNullOrWhiteSpace(me.Username))
                return Json(new { success = false, msg = "bot_not_running" });

            // QR и ссылка уходят во внешние сервисы: одноразовый токен вместо uid.
            string token = Telegram.Notify.LinkTokens.Create(uid);
            return Json(new { success = true, link = $"https://t.me/{me.Username}?start=linkt_{token}" });
        }

        /// <summary>
        /// Список всех подписок пользователя с метаданными (для страницы подписок в Lampa)
        /// </summary>
        [HttpGet]
        [Route("/api/tg/subscriptions")]
        public ActionResult Subscriptions()
        {
            if (!ModInit.notifyEnabled)
                return Json(new { success = false, msg = "notify_disabled" });

            var uid = ResolveUid(requestInfo, requestInfo.user_uid, Request.Query["uid"].ToString());
            if (string.IsNullOrEmpty(uid))
                return Json(new { success = false, msg = "no_uid" });

            string? linkedUid = EnsureLinked(uid, null, "subscriptions");
            if (linkedUid == null)
                return Json(new { success = true, linked = false, results = new object[0] });

            var user = Store.ByUid(linkedUid);
            if (user == null)
                return Json(new { success = false, msg = "not_linked" });

            var userSubs = Store.ByChat(user.chat_id)
                .OrderByDescending(s => s.subscribed_at)
                .Select(s => new
                {
                    tmdb_id = s.tmdb_id,
                    title = s.title,
                    media_type = s.media_type ?? "tv",
                    last_season = s.last_season,
                    last_episode = s.last_episode,
                    last_voice_episode = s.last_voice_episode,
                    voice = s.voice ?? "",
                    voice_source = s.voice_source ?? "",
                    subscribed_at = s.subscribed_at.ToString("o")
                })
                .ToArray();

            return Json(new { success = true, linked = true, results = userSubs });
        }

        // Плагин передаёт account_email и uid устройства, сервер выбирает account_email. У кого бот
        // привязан по uid устройства (прежний плагин слал только его), подписки не должны пропасть.
        // Но ?uid= — не второй identity: deviceUid принимается только как alias текущего
        // accsdb-пользователя (id/ids или тот же Telegram-аккаунт в сторе).
        static string ResolveUid(RequestModel? info, string uid, string? deviceUid)
        {
            if (string.IsNullOrWhiteSpace(deviceUid) || string.Equals(deviceUid, uid, StringComparison.OrdinalIgnoreCase))
                return uid;

            var store = Store;
            var deviceUser = store.ByUid(deviceUid);
            if (deviceUser == null || info?.user == null)
                return uid;

            var user = info.user;
            if (string.Equals(user.id, deviceUid, StringComparison.OrdinalIgnoreCase))
                return deviceUid;

            if (user.ids != null && user.ids.Any(x => string.Equals(x, deviceUid, StringComparison.OrdinalIgnoreCase)))
                return deviceUid;

            var sessionUser = store.ByUid(uid);
            if (sessionUser != null && sessionUser.chat_id == deviceUser.chat_id)
                return deviceUid;

            string? accsTg = AccsTelegramId(user);
            if (!string.IsNullOrEmpty(accsTg)
                && long.TryParse(accsTg, out long accsChatId)
                && accsChatId == deviceUser.chat_id)
                return deviceUid;

            return uid;
        }

        static string? AccsTelegramId(AccsUser? user)
        {
            if (user?.@params != null
                && user.@params.TryGetValue("telegram_id", out var raw)
                && raw != null
                && long.TryParse(raw.ToString(), out long id)
                && id > 0)
                return id.ToString();

            if (string.IsNullOrWhiteSpace(user?.comment))
                return null;

            var match = Regex.Match(user.comment, @"telegram:(\d+)", RegexOptions.IgnoreCase);
            return match.Success ? match.Groups[1].Value : null;
        }
    }
}
