#nullable enable
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using Shared;
using Shared.Attributes;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Telegram.Auth;

namespace Telegram.Controllers
{
    [Authorization("access denied")]
    public class TelegramAuthController : BaseController
    {
        public const string MutationsSecretHeaderName = "X-TelegramAuth-Mutations-Secret";

        static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver(),
            NullValueHandling = NullValueHandling.Ignore
        };

        static TelegramStore store => ModInit.Store;

        [HttpGet]
        [AllowAnonymous]
        [Route("/tg/auth/status")]
        public ActionResult Status([FromQuery] string uid)
        {
            if (string.IsNullOrWhiteSpace(uid))
                return JsonError(400, "uid is required");

            var status = store.GetStatus(uid);
            return JsonOk(status);
        }

        [HttpGet]
        [AllowAnonymous]
        [Route("/tg/auth/me")]
        public ActionResult Me([FromQuery] string uid)
        {
            if (!HasMutationAccess())
                return MutationUnauthorized();

            if (string.IsNullOrWhiteSpace(uid))
                return JsonError(400, "uid is required");

            var user = store.FindByUid(uid);
            if (user == null)
                return JsonError(404, "user not found for uid");

            return JsonOk(user);
        }

        [HttpPost]
        [AllowAnonymous]
        [Route("/tg/auth/bind/start")]
        public ActionResult BindStart([FromBody] BindStartRequest? request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Uid))
                return JsonError(400, "uid is required");

            var response = new
            {
                ok = true,
                pending = true,
                uid = request.Uid,
                message = "Привяжи UID в Telegram-боте."
            };

            return JsonOk(response);
        }

        [HttpPost]
        [AllowAnonymous]
        [Route("/tg/auth/bind/complete")]
        public ActionResult BindComplete([FromBody] BindCompleteRequest? request)
        {
            if (!HasMutationAccess())
                return MutationUnauthorized();

            if (request == null || string.IsNullOrWhiteSpace(request.Uid) || string.IsNullOrWhiteSpace(request.TelegramId))
                return JsonError(400, "uid and telegramId are required");

            try
            {
                var bindOutcome = store.BindDevice(request.TelegramId, request.Username, request.Uid, request.DeviceName, "manual-complete");
                return JsonOk(new
                {
                    ok = true,
                    message = bindOutcome.PendingAdminApproval
                        ? "Устройство привязано; доступ включит администратор"
                        : "Устройство привязано",
                    uid = request.Uid,
                    telegramId = request.TelegramId,
                    newUserProvisioned = bindOutcome.NewUserProvisioned,
                    pendingAdminApproval = bindOutcome.PendingAdminApproval
                });
            }
            catch (TelegramAuthBindException ex) when (ex.FailureKind == TelegramAuthBindFailureKind.UserNotFound)
            {
                return JsonError(404, "user not found", "Включите auto_provision_users в Telegram или добавьте пользователя в users.json.");
            }
            catch (TelegramAuthBindException ex) when (ex.FailureKind == TelegramAuthBindFailureKind.UserDisabled)
            {
                return JsonError(403, "user disabled", "Аккаунт отключён администратором.");
            }
            catch (TelegramAuthBindException ex) when (ex.FailureKind == TelegramAuthBindFailureKind.DeviceConflict)
            {
                return JsonError(409, "device conflict", ex.Message);
            }
            catch (Exception ex)
            {
                return JsonError(500, "bind failed", ex.Message);
            }
        }

        [HttpGet]
        [AllowAnonymous]
        [Route("/tg/auth/user/by-telegram")]
        public ActionResult UserByTelegram([FromQuery] string telegramId)
        {
            if (!HasMutationAccess())
                return MutationUnauthorized();

            if (string.IsNullOrWhiteSpace(telegramId))
                return JsonError(400, "telegramId is required");

            var user = store.FindByTelegramId(telegramId);
            if (user == null)
            {
                return JsonOk(new
                {
                    found = false,
                    telegramId
                });
            }

            var registrationPending = TelegramStore.IsRegistrationPending(user);
            return JsonOk(new
            {
                found = true,
                telegramId = user.TelegramId,
                username = user.TgUsername,
                role = user.Role,
                lang = user.Lang,
                approvedBy = user.ApprovedBy,
                createdAt = user.CreatedAt,
                expiresAt = user.ExpiresAt,
                disabled = user.Disabled,
                registrationPending,
                active = store.IsActive(user),
                deviceCount = (user.Devices ?? new List<DeviceRecord>()).Count(d => d.Active),
                maxDevices = store.GetMaxDevices(user)
            });
        }

        [HttpGet]
        [AllowAnonymous]
        [Route("/tg/auth/admin/users")]
        public ActionResult AdminListUsers()
        {
            if (!HasMutationAccess())
                return MutationUnauthorized();

            var users = store.GetUsers()
                .OrderBy(u => u.TelegramId, StringComparer.Ordinal)
                .Select(u => new
                {
                    telegramId = u.TelegramId,
                    username = u.TgUsername,
                    role = u.Role,
                    disabled = u.Disabled,
                    registrationPending = TelegramStore.IsRegistrationPending(u),
                    active = store.IsActive(u),
                    expiresAt = u.ExpiresAt,
                    deviceCount = (u.Devices ?? new List<DeviceRecord>()).Count(d => d.Active),
                    accs = u.Accs == null
                        ? null
                        : new
                        {
                            u.Accs.group,
                            u.Accs.IsPasswd,
                            u.Accs.ban,
                            u.Accs.ban_msg,
                            u.Accs.comment,
                            u.Accs.ids,
                            u.Accs.@params
                        }
                })
                .ToList();

            return JsonOk(new { ok = true, users });
        }

        [HttpGet]
        [AllowAnonymous]
        [Route("/tg/auth/admin/store/users")]
        public ActionResult AdminGetStoreUsers()
        {
            if (!HasMutationAccess())
                return MutationUnauthorized();

            string raw;
            try
            {
                raw = store.ReadUsersJson();
            }
            catch (Exception ex)
            {
                return JsonError(500, "store read failed", ex.Message);
            }

            try
            {
                raw = JArray.Parse(raw).ToString(Formatting.Indented);
            }
            catch (JsonException)
            {
                // Битый файл отдаём как есть: редактор должен дать его починить.
            }

            return Content(raw, "application/json; charset=utf-8");
        }

        [HttpPost]
        [AllowAnonymous]
        [Route("/tg/auth/admin/store/users")]
        public async Task<ActionResult> AdminSaveStoreUsers()
        {
            if (!HasMutationAccess())
                return MutationUnauthorized();

            string raw;
            using (var reader = new StreamReader(Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true))
                raw = await reader.ReadToEndAsync().ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(raw))
                return JsonError(400, "body is required");

            JArray rows;
            try
            {
                var parsed = JToken.Parse(raw);
                if (parsed.Type != JTokenType.Array)
                    return JsonError(400, "root must be a JSON array", "database/telegram/users.json must be a list of TelegramUserRecord objects");
                rows = (JArray)parsed;
            }
            catch (JsonException ex)
            {
                return JsonError(400, "invalid json", ex.Message);
            }

            if (rows.Count > 10000)
                return JsonError(400, "too many users", "limit is 10000");

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in rows)
            {
                if (item.Type != JTokenType.Object)
                    return JsonError(400, "invalid array item", "each element must be a JSON object");

                string id = (item["TelegramId"] ?? item["telegramId"])?.ToString()?.Trim() ?? "";
                if (id.Length == 0)
                    return JsonError(400, "TelegramId is required", "every store user needs a non-empty TelegramId");

                if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out long numericId) || numericId <= 0)
                    return JsonError(400, "invalid TelegramId", "TelegramId must be a positive integer");

                if (!string.Equals(id, numericId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
                    return JsonError(400, "invalid TelegramId", "TelegramId must not have leading zeros");

                if (!seen.Add(id))
                    return JsonError(400, "duplicate TelegramId", id);
            }

            List<TelegramUserRecord> users;
            try
            {
                users = rows.ToObject<List<TelegramUserRecord>>() ?? new List<TelegramUserRecord>();
            }
            catch (JsonException ex)
            {
                return JsonError(400, "invalid store record", ex.Message);
            }

            var uidOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var user in users)
            {
                user.TelegramId = user.TelegramId?.Trim() ?? "";
                user.TgUsername = user.TgUsername?.Trim() ?? "";
                user.Lang = string.IsNullOrWhiteSpace(user.Lang) ? "ru" : user.Lang.Trim();

                if (!string.Equals(user.Role, "user", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(user.Role, "admin", StringComparison.OrdinalIgnoreCase))
                    return JsonError(400, "invalid role", $"{user.TelegramId}: use user or admin");
                user.Role = string.Equals(user.Role, "admin", StringComparison.OrdinalIgnoreCase) ? "admin" : "user";

                user.Devices ??= new List<DeviceRecord>();
                var localUids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var device in user.Devices)
                {
                    string uid = device.Uid?.Trim() ?? "";
                    if (uid.Length == 0)
                        return JsonError(400, "empty device uid", user.TelegramId);

                    device.Uid = uid;
                    if (!localUids.Add(uid))
                        return JsonError(400, "duplicate device uid", $"{user.TelegramId}: {uid}");

                    if (uidOwners.TryGetValue(uid, out var owner))
                        return JsonError(409, "device uid belongs to another user", $"{uid}: {owner} / {user.TelegramId}");

                    uidOwners[uid] = user.TelegramId;
                }
            }

            // accs.ids другого аккаунта не должен указывать на чужое устройство:
            // иначе bind/patch вернёт этот uid в accsdb и отберёт доступ.
            foreach (var user in users)
            {
                if (user.Accs?.ids == null)
                    continue;

                foreach (var alias in user.Accs.ids)
                {
                    string value = alias?.Trim() ?? "";
                    if (value.Length == 0)
                        continue;

                    if (uidOwners.TryGetValue(value, out var owner)
                        && !string.Equals(owner, user.TelegramId, StringComparison.Ordinal))
                        return JsonError(409, "accs.id belongs to another user's device", $"{value}: {owner} / {user.TelegramId}");
                }
            }

            if (store.AccsdbSyncEnabled)
            {
                foreach (var pair in uidOwners)
                {
                    if (AccsdbSync.UidOwnedByOtherTelegram(pair.Key, pair.Value))
                        return JsonError(409, "device uid already in another users.json row", pair.Key);
                }
            }

            TelegramStore.AdminReplaceUsersOutcome outcome;
            string? replaceError;
            try
            {
                outcome = store.TryReplaceUsersFromAdmin(users, out replaceError);
            }
            catch (Exception ex)
            {
                return JsonError(500, "store write failed", ex.Message);
            }

            if (outcome == TelegramStore.AdminReplaceUsersOutcome.RemovedUserRequiresDelete)
                return JsonError(400, "delete via account endpoint", replaceError);

            return JsonOk(new { ok = true, count = users.Count });
        }

        [HttpGet]
        [AllowAnonymous]
        [Route("/tg/auth/admin/user")]
        public ActionResult AdminGetUser([FromQuery] string telegramId)
        {
            if (!HasMutationAccess())
                return MutationUnauthorized();

            if (string.IsNullOrWhiteSpace(telegramId))
                return JsonError(400, "telegramId is required");

            var user = store.FindByTelegramId(telegramId.Trim());
            if (user == null)
                return JsonError(404, "user not found");

            return JsonOk(new
            {
                ok = true,
                telegramId = user.TelegramId,
                username = user.TgUsername,
                role = user.Role,
                lang = user.Lang,
                approvedBy = user.ApprovedBy,
                createdAt = user.CreatedAt,
                expiresAt = user.ExpiresAt,
                disabled = user.Disabled,
                registrationPending = TelegramStore.IsRegistrationPending(user),
                active = store.IsActive(user),
                deviceCount = (user.Devices ?? new List<DeviceRecord>()).Count(d => d.Active),
                maxDevices = store.GetMaxDevices(user),
                accs = user.Accs,
                devices = (user.Devices ?? new List<DeviceRecord>()).Select(d => new
                {
                    uid = d.Uid,
                    name = d.Name,
                    active = d.Active,
                    linkedAt = d.LinkedAt,
                    lastSeenAt = d.LastSeenAt,
                    source = d.Source
                }).ToList()
            });
        }

        [HttpPost]
        [AllowAnonymous]
        [Route("/tg/auth/admin/user/patch")]
        public async Task<ActionResult> AdminPatchUser()
        {
            if (!HasMutationAccess())
                return MutationUnauthorized();

            string raw;
            using (var reader = new StreamReader(Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true))
                raw = await reader.ReadToEndAsync().ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(raw))
                return JsonError(400, "body is required");

            JObject body;
            try
            {
                body = JObject.Parse(raw);
            }
            catch (JsonReaderException)
            {
                return JsonError(400, "invalid json");
            }

            var tid = body.Value<string>("telegramId");
            if (string.IsNullOrWhiteSpace(tid))
                return JsonError(400, "telegramId is required");

            TelegramStore.AdminPatchUserOutcome outcome;
            string? err;
            try
            {
                outcome = store.TryAdminPatchUser(tid.Trim(), body, out err);
            }
            catch (Exception ex)
            {
                return JsonError(500, "patch failed", ex.Message);
            }
            if (outcome == TelegramStore.AdminPatchUserOutcome.NotFound)
                return JsonError(404, "user not found");
            if (outcome == TelegramStore.AdminPatchUserOutcome.InvalidPayload)
                return JsonError(400, "invalid payload", err);

            return JsonOk(new { ok = true, telegramId = tid.Trim() });
        }

        [HttpPost]
        [AllowAnonymous]
        [Route("/tg/auth/admin/user/delete")]
        public ActionResult AdminDeleteUser([FromBody] AdminDeleteUserRequest? request)
        {
            if (!HasMutationAccess())
                return MutationUnauthorized();

            if (request == null || string.IsNullOrWhiteSpace(request.TelegramId))
                return JsonError(400, "telegramId is required");

            TelegramStore.DeleteUserResult result;
            try
            {
                result = store.TryDeleteUser(request.TelegramId.Trim());
            }
            catch (Exception ex)
            {
                return JsonError(500, "delete failed", ex.Message);
            }

            if (result.Outcome == TelegramStore.DeleteUserOutcome.NotFound)
                return JsonError(404, "user not found");
            if (result.Outcome == TelegramStore.DeleteUserOutcome.CannotDeleteLastAdmin)
                return JsonError(403, "cannot delete last admin", "Нельзя удалить последнего администратора.");
            if (result.Outcome == TelegramStore.DeleteUserOutcome.CannotDeleteConfigAdmin)
                return JsonError(403, "cannot delete config admin", "Этот Telegram ID задан в admin_ids и будет создан заново при перезагрузке конфига.");

            return JsonOk(new
            {
                ok = true,
                telegramId = request.TelegramId.Trim(),
                sweptOnly = result.SweptOnly,
                removedRootRows = result.RemovedRootRows,
                removedNotifyLinks = result.RemovedNotifyLinks,
                removedNotifySubs = result.RemovedNotifySubs
            });
        }

        [HttpPost]
        [AllowAnonymous]
        [Route("/tg/auth/admin/user/disabled")]
        public ActionResult AdminSetUserDisabled([FromBody] AdminSetUserDisabledRequest? request)
        {
            if (!HasMutationAccess())
                return MutationUnauthorized();

            if (request == null || string.IsNullOrWhiteSpace(request.TelegramId))
                return JsonError(400, "telegramId is required");

            TelegramStore.SetUserDisabledOutcome outcome;
            try { outcome = store.TrySetUserDisabled(request.TelegramId.Trim(), request.Disabled); }
            catch (Exception ex) { return JsonError(500, "accsdb sync failed", ex.Message); }
            if (outcome == TelegramStore.SetUserDisabledOutcome.NotFound)
                return JsonError(404, "user not found");
            if (outcome == TelegramStore.SetUserDisabledOutcome.CannotDisableAdmin)
                return JsonError(403, "cannot disable admin", "Нельзя отключить учётную запись с ролью admin.");

            return JsonOk(new
            {
                ok = true,
                telegramId = request.TelegramId.Trim(),
                disabled = request.Disabled
            });
        }

        [HttpPost]
        [AllowAnonymous]
        [Route("/tg/auth/admin/user/pending")]
        public ActionResult AdminResolveRegistrationPending([FromBody] AdminPendingDecisionRequest? request)
        {
            if (!HasMutationAccess())
                return MutationUnauthorized();

            if (request == null || string.IsNullOrWhiteSpace(request.TelegramId))
                return JsonError(400, "telegramId is required");

            var tid = request.TelegramId.Trim();
            if (request.Approve)
            {
                TelegramStore.PendingDecisionOutcome outcome;
                try { outcome = store.TryApproveRegistrationPending(tid); }
                catch (Exception ex) { return JsonError(500, "accsdb sync failed", ex.Message); }
                if (outcome == TelegramStore.PendingDecisionOutcome.NotFound)
                    return JsonError(404, "user not found");
                if (outcome == TelegramStore.PendingDecisionOutcome.NotPending)
                    return JsonError(400, "not pending", "Пользователь не в статусе ожидания подтверждения.");

                return JsonOk(new { ok = true, telegramId = tid, approved = true });
            }
            else
            {
                TelegramStore.PendingDecisionOutcome outcome;
                try { outcome = store.TryRejectRegistrationPending(tid); }
                catch (Exception ex) { return JsonError(500, "accsdb sync failed", ex.Message); }
                if (outcome == TelegramStore.PendingDecisionOutcome.NotFound)
                    return JsonError(404, "user not found");
                if (outcome == TelegramStore.PendingDecisionOutcome.NotPending)
                    return JsonError(400, "not pending", "Пользователь не в статусе ожидания подтверждения.");
                if (outcome == TelegramStore.PendingDecisionOutcome.CannotRejectAdmin)
                    return JsonError(403, "cannot reject admin");

                return JsonOk(new { ok = true, telegramId = tid, rejected = true });
            }
        }

        [HttpGet]
        [AllowAnonymous]
        [Route("/tg/auth/devices")]
        public ActionResult Devices([FromQuery] string telegramId)
        {
            if (!HasMutationAccess())
                return MutationUnauthorized();

            if (string.IsNullOrWhiteSpace(telegramId))
                return JsonError(400, "telegramId is required");

            var user = store.FindByTelegramId(telegramId);
            if (user == null)
                return JsonError(404, "user not found");

            return JsonOk(new
            {
                telegramId = user.TelegramId,
                username = user.TgUsername,
                devices = user.Devices ?? new List<DeviceRecord>()
            });
        }

        [HttpPost]
        [AllowAnonymous]
        [Route("/tg/auth/device/unbind")]
        public ActionResult Unbind([FromBody] DeviceUnbindRequest? request)
        {
            if (!HasMutationAccess())
                return MutationUnauthorized();

            if (request == null || string.IsNullOrWhiteSpace(request.Uid) || string.IsNullOrWhiteSpace(request.TelegramId))
                return JsonError(400, "telegramId and uid are required");

            TelegramStore.UnbindDeviceOutcome outcome;
            try { outcome = store.TryUnbindDevice(request.TelegramId.Trim(), request.Uid.Trim()); }
            catch (Exception ex) { return JsonError(500, "accsdb sync failed", ex.Message); }
            if (outcome == TelegramStore.UnbindDeviceOutcome.UserNotFound)
                return JsonError(404, "user not found");
            if (outcome == TelegramStore.UnbindDeviceOutcome.DeviceNotFound)
                return JsonError(404, "device not found", "UID не найден среди устройств этого пользователя.");

            return JsonOk(new { ok = true, uid = request.Uid.Trim() });
        }

        [HttpPost]
        [AllowAnonymous]
        [Route("/tg/auth/device/reactivate")]
        public ActionResult ReactivateDevice([FromBody] DeviceReactivateRequest? request)
        {
            if (!HasMutationAccess())
                return MutationUnauthorized();

            if (request == null || string.IsNullOrWhiteSpace(request.TelegramId) || string.IsNullOrWhiteSpace(request.Uid))
                return JsonError(400, "telegramId and uid are required");

            TelegramStore.ReactivateDeviceOutcome outcome;
            try { outcome = store.TryReactivateDevice(request.TelegramId.Trim(), request.Uid.Trim()); }
            catch (Exception ex) { return JsonError(500, "accsdb sync failed", ex.Message); }
            if (outcome == TelegramStore.ReactivateDeviceOutcome.UserNotFound)
                return JsonError(404, "user not found");
            if (outcome == TelegramStore.ReactivateDeviceOutcome.UserDisabled)
                return JsonError(403, "user disabled", "Аккаунт отключён администратором.");
            if (outcome == TelegramStore.ReactivateDeviceOutcome.DeviceNotFound)
                return JsonError(404, "device not found", "UID не найден среди ваших устройств.");

            return JsonOk(new { ok = true, uid = request.Uid.Trim() });
        }

        [HttpPost]
        [AllowAnonymous]
        [Route("/tg/auth/device/name")]
        public ActionResult SetDeviceName([FromBody] DeviceSetNameRequest? request)
        {
            if (!HasMutationAccess())
                return MutationUnauthorized();

            if (request == null || string.IsNullOrWhiteSpace(request.Uid))
                return JsonError(400, "uid is required");

            var outcome = store.TrySetActiveDeviceDisplayName(request.Uid, request.Name);
            if (outcome == TelegramStore.SetDeviceDisplayNameOutcome.InvalidUid)
                return JsonError(400, "uid is required");
            if (outcome == TelegramStore.SetDeviceDisplayNameOutcome.NotFoundOrInactive)
                return JsonError(404, "device not found or access inactive", "UID не привязан или срок доступа истёк.");

            return JsonOk(new
            {
                ok = true,
                uid = request.Uid.Trim(),
                name = string.IsNullOrWhiteSpace(request.Name) ? (string?)null : request.Name.Trim()
            });
        }

        [HttpPost]
        [AllowAnonymous]
        [Route("/tg/auth/devices/cleanup")]
        public ActionResult CleanupDevices()
        {
            if (!HasMutationAccess())
                return MutationUnauthorized();

            if (!ModInit.conf.enable_cleanup)
                return JsonError(404, "cleanup disabled");

            try
            {
                var removed = store.CleanupInactiveDevices();
                return JsonOk(new { ok = true, removed });
            }
            catch (Exception ex)
            {
                return JsonError(500, "cleanup failed", ex.Message);
            }
        }

        static readonly ConcurrentDictionary<string, (int Count, DateTime Start)> _mutationFails = new();

        string MutationIp() => requestInfo?.IP ?? HttpContext.Connection.RemoteIpAddress?.ToString() ?? "";

        bool MutationLocked(string ip)
        {
            if (!_mutationFails.TryGetValue(ip, out var entry))
                return false;

            if (DateTime.UtcNow - entry.Start > TimeSpan.FromMinutes(5))
            {
                _mutationFails.TryRemove(ip, out _);
                return false;
            }

            return entry.Count >= 20;
        }

        void MutationFailed(string ip)
        {
            PruneMutationFails();

            _mutationFails.AddOrUpdate(ip,
                _ => (1, DateTime.UtcNow),
                (_, entry) => DateTime.UtcNow - entry.Start > TimeSpan.FromMinutes(5)
                    ? (1, DateTime.UtcNow)
                    : (entry.Count + 1, entry.Start));
        }

        static void PruneMutationFails()
        {
            if (_mutationFails.Count <= 1024)
                return;

            var now = DateTime.UtcNow;
            foreach (var pair in _mutationFails)
                if (now - pair.Value.Start > TimeSpan.FromMinutes(5))
                    _mutationFails.TryRemove(pair.Key, out _);

            if (_mutationFails.Count > 4096)
                _mutationFails.Clear();
        }

        bool HasMutationAccess()
        {
            // Маршруты [AllowAnonymous], поэтому защита от подбора root-пароля своя.
            string ip = MutationIp();
            bool ok = false;

            if (Request.Cookies.TryGetValue("accspasswd", out var passwd)
                && SecretEquals(passwd, CoreInit.rootPasswd))
            {
                ok = true;
            }
            else
            {
                var expected = ModInit.conf.mutations_api_secret?.Trim();
                if (!string.IsNullOrEmpty(expected)
                    && Request.Headers.TryGetValue(MutationsSecretHeaderName, out var supplied))
                    ok = SecretEquals(supplied.ToString().Trim(), expected);
            }

            if (ok)
            {
                _mutationFails.TryRemove(ip, out _);
                return true;
            }

            // Верный пароль проходит даже во время блокировки, иначе спам ошибок
            // с одного IP запирал бы админа. Считаем только неудачные попытки.
            if (MutationLocked(ip))
                return false;

            MutationFailed(ip);
            return false;
        }

        static bool SecretEquals(string? supplied, string? expected)
        {
            if (string.IsNullOrEmpty(supplied) || string.IsNullOrEmpty(expected))
                return false;

            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(supplied),
                Encoding.UTF8.GetBytes(expected));
        }

        ContentResult MutationUnauthorized()
            => MutationLocked(MutationIp()) ? JsonError(429, "too many attempts") : JsonError(401, "unauthorized");

        ContentResult JsonOk(object data)
        {
            return new ContentResult
            {
                Content = JsonConvert.SerializeObject(data, JsonSettings),
                ContentType = "application/json; charset=utf-8",
                StatusCode = 200
            };
        }

        ContentResult JsonError(int status, string error, string? detail = null)
        {
            var payload = new
            {
                error,
                detail
            };
            return new ContentResult
            {
                Content = JsonConvert.SerializeObject(payload, JsonSettings),
                ContentType = "application/json; charset=utf-8",
                StatusCode = status
            };
        }
    }
}
