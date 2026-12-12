#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Telegram.Notify;

namespace Telegram.Auth
{
    public enum TelegramAuthBindFailureKind
    {
        UserNotFound,
        UserDisabled,
        DeviceConflict
    }

    public sealed class TelegramAuthBindException : Exception
    {
        public TelegramAuthBindFailureKind FailureKind { get; }

        public TelegramAuthBindException(TelegramAuthBindFailureKind failureKind, string message)
            : base(message)
        {
            FailureKind = failureKind;
        }
    }

    public partial class TelegramStore
    {
        public enum SetUserDisabledOutcome
        {
            Ok,
            NotFound,
            CannotDisableAdmin
        }

        public SetUserDisabledOutcome TrySetUserDisabled(string telegramId, bool disabled)
        {
            lock (TelegramStore.IoLock)
            {
            if (string.IsNullOrWhiteSpace(telegramId))
                return SetUserDisabledOutcome.NotFound;

            var users = GetUsers();
            var user = users.FirstOrDefault(u => string.Equals(u.TelegramId, telegramId, StringComparison.Ordinal));
            if (user == null)
                return SetUserDisabledOutcome.NotFound;

            if (disabled && string.Equals(user.Role, "admin", StringComparison.OrdinalIgnoreCase))
                return SetUserDisabledOutcome.CannotDisableAdmin;

            user.Disabled = disabled;
            user.RegistrationPending = false;

            // Устройства не выключаем: disable только банит их в accsdb. Иначе при
            // включении аккаунта Active=false у всех, и «Включить» ничего не возвращает.
            SaveUsers(users);

            if (disabled)
            {
                if (ShouldSyncAccsdb())
                {
                    foreach (var d in user.Devices ?? new List<DeviceRecord>())
                    {
                        if (!string.IsNullOrWhiteSpace(d.Uid))
                            AccsdbSync.SetBanByUid(d.Uid.Trim(), true, user.TelegramId);
                    }

                    AccsdbSync.SetBanByTelegramId(user.TelegramId, true);
                }

                return SetUserDisabledOutcome.Ok;
            }

            if (ShouldSyncAccsdb())
            {
                foreach (var d in user.Devices ?? new List<DeviceRecord>())
                {
                    if (d.Active && !string.IsNullOrWhiteSpace(d.Uid))
                        AccsdbSync.SetBanByUid(d.Uid.Trim(), false);
                }

                // Старые парольные строки QRAuth (без ids) возвращаем: disable банил их
                // через SetBanByTelegramId, а устройства разбаниваем только активные.
                AccsdbSync.UnbanLegacyPasswordRows(user.TelegramId);

                // Только активные устройства. Без этой строки SetBanByTelegramId снимал
                // бан со всех строк tg_id, включая удалённые и отключённые устройства.
                if (IsActive(user))
                {
                    foreach (var d in user.Devices ?? new List<DeviceRecord>())
                    {
                        if (d.Active && !string.IsNullOrWhiteSpace(d.Uid))
                            SyncDeviceToAccsdb(user, d.Uid);
                    }
                }
            }

            return SetUserDisabledOutcome.Ok;
        
            }
        }

        public enum PendingDecisionOutcome
        {
            Ok,
            NotFound,
            NotPending,
            CannotRejectAdmin
        }

        public PendingDecisionOutcome TryApproveRegistrationPending(string telegramId)
        {
            lock (TelegramStore.IoLock)
            {
            var tid = telegramId?.Trim();
            if (string.IsNullOrEmpty(tid))
                return PendingDecisionOutcome.NotFound;

            var users = GetUsers();
            var user = users.FirstOrDefault(u => string.Equals(u.TelegramId, tid, StringComparison.Ordinal));
            if (user == null)
                return PendingDecisionOutcome.NotFound;
            if (!IsRegistrationPending(user))
                return PendingDecisionOutcome.NotPending;

            user.RegistrationPending = false;
            user.Disabled = false;
            user.ApprovedBy = "admin-approved";
            SaveUsers(users);
            if (ShouldSyncAccsdb() && IsActive(user))
            {
                foreach (var d in user.Devices ?? new List<DeviceRecord>())
                {
                    if (d.Active && !string.IsNullOrWhiteSpace(d.Uid))
                        SyncDeviceToAccsdb(user, d.Uid);
                }
            }

            return PendingDecisionOutcome.Ok;
        
            }
        }

        public PendingDecisionOutcome TryRejectRegistrationPending(string telegramId)
        {
            lock (TelegramStore.IoLock)
            {
            var tid = telegramId?.Trim();
            if (string.IsNullOrEmpty(tid))
                return PendingDecisionOutcome.NotFound;

            var users = GetUsers();
            var user = users.FirstOrDefault(u => string.Equals(u.TelegramId, tid, StringComparison.Ordinal));
            if (user == null)
                return PendingDecisionOutcome.NotFound;
            if (!IsRegistrationPending(user))
                return PendingDecisionOutcome.NotPending;
            if (string.Equals(user.Role, "admin", StringComparison.OrdinalIgnoreCase))
                return PendingDecisionOutcome.CannotRejectAdmin;

            if (ShouldSyncAccsdb())
            {
                foreach (var d in user.Devices ?? new List<DeviceRecord>())
                {
                    if (!string.IsNullOrWhiteSpace(d.Uid))
                        AccsdbSync.RemoveUid(d.Uid);
                }
            }

            users.Remove(user);
            SaveUsers(users);
            return PendingDecisionOutcome.Ok;
        
            }
        }

        internal const int DeviceDisplayNameMaxLen = 500;

        public enum SetDeviceDisplayNameOutcome
        {
            Ok,
            InvalidUid,
            NotFoundOrInactive
        }

        public enum ReactivateDeviceOutcome
        {
            Ok,
            UserNotFound,
            UserDisabled,
            DeviceNotFound
        }

        public enum UnbindDeviceOutcome
        {
            Ok,
            UserNotFound,
            DeviceNotFound
        }

        public UnbindDeviceOutcome UnbindDevice(string telegramId, string uid)
        {
            lock (TelegramStore.IoLock)
            {
            var tid = telegramId?.Trim();
            var u = uid?.Trim();
            if (string.IsNullOrEmpty(tid) || string.IsNullOrEmpty(u))
                return UnbindDeviceOutcome.DeviceNotFound;

            var users = GetUsers();
            var user = users.FirstOrDefault(x => string.Equals(x.TelegramId, tid, StringComparison.Ordinal));
            if (user == null)
                return UnbindDeviceOutcome.UserNotFound;

            var device = user.Devices?.FirstOrDefault(d => string.Equals(d.Uid, u, StringComparison.OrdinalIgnoreCase));
            if (device == null)
                return UnbindDeviceOutcome.DeviceNotFound;

            device.Active = false;
            SaveUsers(users);
            if (ShouldSyncAccsdb())
                AccsdbSync.RemoveUid(u, ActiveUids(user));
            return UnbindDeviceOutcome.Ok;
        
            }
        }

        /// <summary>Жёсткое удаление: запись устройства уходит из стора, доступ в accsdb
        /// отзывается. Отличие от <see cref="UnbindDevice"/> — устройство нельзя включить обратно.</summary>
        public UnbindDeviceOutcome RemoveDevice(string telegramId, string uid)
        {
            lock (TelegramStore.IoLock)
            {
            var tid = telegramId?.Trim();
            var u = uid?.Trim();
            if (string.IsNullOrEmpty(tid) || string.IsNullOrEmpty(u))
                return UnbindDeviceOutcome.DeviceNotFound;

            var users = GetUsers();
            var user = users.FirstOrDefault(x => string.Equals(x.TelegramId, tid, StringComparison.Ordinal));
            if (user == null)
                return UnbindDeviceOutcome.UserNotFound;

            var device = user.Devices?.FirstOrDefault(d => string.Equals(d.Uid, u, StringComparison.OrdinalIgnoreCase));
            if (device == null)
                return UnbindDeviceOutcome.DeviceNotFound;

            user.Devices!.Remove(device);
            SaveUsers(users);

            if (ShouldSyncAccsdb())
                AccsdbSync.RemoveUid(u, ActiveUids(user));

            return UnbindDeviceOutcome.Ok;
        
            }
        }

        public enum DeleteUserOutcome
        {
            Ok,
            NotFound,
            CannotDeleteLastAdmin,
            CannotDeleteConfigAdmin
        }

        public sealed class DeleteUserResult
        {
            public DeleteUserOutcome Outcome { get; init; }
            public bool SweptOnly { get; init; }
            public int RemovedRootRows { get; init; }
            public int RemovedNotifyLinks { get; init; }
            public int RemovedNotifySubs { get; init; }
        }

        /// <summary>Явное удаление Telegram-аккаунта: запись стора, устройства, корневые
        /// строки accsdb и привязки уведомлений. Не вызывается из удаления отдельной
        /// accsdb-строки: отвязка устройства остаётся <see cref="UnbindDevice"/>.
        /// Порядок — сначала отзыв доступа (root, notify), последняя запись стора:
        /// повтор после сбоя идемпотентен.</summary>
        public DeleteUserResult TryDeleteUser(string telegramId)
        {
            lock (TelegramStore.IoLock)
            {
                string tid = telegramId?.Trim() ?? "";
                if (tid.Length == 0)
                    return new DeleteUserResult { Outcome = DeleteUserOutcome.NotFound };

                // admin_ids — единственный источник прав бота; EnsureAdminUsers вернёт
                // такую запись на следующем reload, поэтому удалять её бессмысленно.
                if ((_conf.admin_ids ?? Array.Empty<long>())
                    .Any(id => string.Equals(id.ToString(CultureInfo.InvariantCulture), tid, StringComparison.Ordinal)))
                    return new DeleteUserResult { Outcome = DeleteUserOutcome.CannotDeleteConfigAdmin };

                var users = GetUsers();
                var user = users.FirstOrDefault(u => string.Equals(u.TelegramId, tid, StringComparison.Ordinal));

                if (user != null
                    && string.Equals(user.Role, "admin", StringComparison.OrdinalIgnoreCase)
                    && users.Count(u => !ReferenceEquals(u, user)
                        && string.Equals(u.Role, "admin", StringComparison.OrdinalIgnoreCase)) == 0
                    && (_conf.admin_ids ?? Array.Empty<long>()).Length == 0)
                    return new DeleteUserResult { Outcome = DeleteUserOutcome.CannotDeleteLastAdmin };

                var deviceUids = (user?.Devices ?? new List<DeviceRecord>())
                    .Select(d => d.Uid?.Trim() ?? "")
                    .Where(uid => uid.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                // accs.ids — дополнительные alias'ы этого аккаунта. Их тоже отзываем:
                // иначе удалённый пользователь сохранит вход по alias из ids[].
                var revokedUids = new HashSet<string>(deviceUids, StringComparer.OrdinalIgnoreCase);
                foreach (var alias in user?.Accs?.ids ?? new List<string>())
                {
                    if (!string.IsNullOrWhiteSpace(alias))
                        revokedUids.Add(alias.Trim());
                }

                // Отзыв доступа не должен зависеть от флага «сейчас синхронизировать»:
                // строки, созданные прошлой синхронизацией, остаются в силе.
                var (rootRows, _, protectedUids) = AccsdbSync.RemoveTelegramAccount(tid, revokedUids);

                int notifyLinks = 0;
                int notifySubs = 0;
                int notifyUnlinked = 0;
                if (ModInit.notifyEnabled
                    && long.TryParse(tid, NumberStyles.None, CultureInfo.InvariantCulture, out long chatId))
                {
                    (notifyLinks, notifySubs, notifyUnlinked) = NotifyRuntime.Store.RemoveAccount(chatId, deviceUids);
                    notifyLinks += notifyUnlinked;
                }

                if (user == null)
                {
                    bool swept = rootRows > 0 || notifyLinks > 0 || notifySubs > 0;
                    if (!swept)
                        return new DeleteUserResult { Outcome = DeleteUserOutcome.NotFound };

                    FileLog.Write($"[Telegram] account sweep tgId_len={tid.Length} root_rows={rootRows} notify={notifyLinks} subs={notifySubs}");
                    return new DeleteUserResult
                    {
                        Outcome = DeleteUserOutcome.Ok,
                        SweptOnly = true,
                        RemovedRootRows = rootRows,
                        RemovedNotifyLinks = notifyLinks,
                        RemovedNotifySubs = notifySubs
                    };
                }

                // RemoveAll: ручные дубли TelegramId тоже должны уйти целиком.
                users.RemoveAll(u => string.Equals(u.TelegramId, tid, StringComparison.Ordinal));

                // Чужой accs.ids не должен вернуть удалённые uid при следующем bind.
                // Ключи чужих строк (protectedUids) не трогаем: это устройства другого аккаунта.
                foreach (var other in users)
                {
                    if (other.Accs?.ids == null)
                        continue;

                    other.Accs.ids.RemoveAll(id =>
                    {
                        string alias = id?.Trim() ?? "";
                        return alias.Length > 0
                            && revokedUids.Contains(alias)
                            && !protectedUids.Contains(alias);
                    });
                }

                SaveUsers(users);

                try
                {
                    var langs = GetLangs();
                    if (langs.Remove(tid))
                        File.WriteAllText(LangsPath, JsonConvert.SerializeObject(langs, Formatting.Indented));
                }
                catch (Exception ex)
                {
                    FileLog.Write("[Telegram] account delete lang cleanup failed", ex);
                }

                FileLog.Write($"[Telegram] account deleted tgId_len={tid.Length} root_rows={rootRows} notify={notifyLinks} subs={notifySubs}");

                return new DeleteUserResult
                {
                    Outcome = DeleteUserOutcome.Ok,
                    RemovedRootRows = rootRows,
                    RemovedNotifyLinks = notifyLinks,
                    RemovedNotifySubs = notifySubs
                };
            }
        }

        public ReactivateDeviceOutcome ReactivateDevice(string telegramId, string uid)
        {
            lock (TelegramStore.IoLock)
            {
            var tid = telegramId?.Trim();
            var u = uid?.Trim();
            if (string.IsNullOrEmpty(tid) || string.IsNullOrEmpty(u))
                return ReactivateDeviceOutcome.DeviceNotFound;

            var users = GetUsers();
            var user = users.FirstOrDefault(x => string.Equals(x.TelegramId, tid, StringComparison.Ordinal));
            if (user == null)
                return ReactivateDeviceOutcome.UserNotFound;
            if (IsRegistrationPending(user) || user.Disabled)
                return ReactivateDeviceOutcome.UserDisabled;

            // Очистка пересобирает user.Devices, поэтому ищем устройство после неё:
            // иначе ссылка остаётся вне списка и «включение» сохраняет его удалённым.
            CleanupInactiveDevices(users, 90);

            var device = user.Devices?.FirstOrDefault(d => string.Equals(d.Uid, u, StringComparison.OrdinalIgnoreCase));
            if (device == null)
                return ReactivateDeviceOutcome.DeviceNotFound;
            if (device.Active)
                return ReactivateDeviceOutcome.Ok;

            BumpOldestActiveDeviceIfAtDeviceLimit(user);

            device.Active = true;
            device.LastSeenAt = DateTime.UtcNow;
            SaveUsers(users);
            if (ShouldSyncAccsdb() && IsActive(user) && device.Active)
                SyncDeviceToAccsdb(user, u);
            return ReactivateDeviceOutcome.Ok;
        
            }
        }

        public SetDeviceDisplayNameOutcome SetDeviceName(string uid, string? name)
        {
            lock (TelegramStore.IoLock)
            {
            var u = uid?.Trim();
            if (string.IsNullOrEmpty(u))
                return SetDeviceDisplayNameOutcome.InvalidUid;

            string? resolved = null;
            if (!string.IsNullOrWhiteSpace(name))
            {
                resolved = name.Trim();
                if (resolved.Length > DeviceDisplayNameMaxLen)
                    resolved = resolved.Substring(0, DeviceDisplayNameMaxLen);
            }

            var users = GetUsers();
            foreach (var user in users)
            {
                if (!IsActive(user))
                    continue;

                var dev = user.Devices?.FirstOrDefault(d => d.Active && string.Equals(d.Uid, u, StringComparison.OrdinalIgnoreCase));
                if (dev == null)
                    continue;

                dev.Name = resolved;
                SaveUsers(users);
                return SetDeviceDisplayNameOutcome.Ok;
            }

            return SetDeviceDisplayNameOutcome.NotFoundOrInactive;
        
            }
        }

        // Прежние имена методов: контроллер TelegramAuth переезжает без правок вызовов.
        public UnbindDeviceOutcome TryUnbindDevice(string telegramId, string uid) => UnbindDevice(telegramId, uid);

        public ReactivateDeviceOutcome TryReactivateDevice(string telegramId, string uid) => ReactivateDevice(telegramId, uid);

        public SetDeviceDisplayNameOutcome TrySetActiveDeviceDisplayName(string uid, string? name) => SetDeviceName(uid, name);

        public int GetMaxDevices(TelegramUserRecord? user)
        {
            if (user != null && string.Equals(user.Role, "admin", StringComparison.OrdinalIgnoreCase))
                return AdminUnlimitedDevices;

            int max = _conf.max_active_devices_per_user;
            return max > 0 ? max : MaxActiveDevicesPerUser;
        }

        public const string BindUserNotFoundMessage = "user not found";
        public const string BindUserDisabledMessage = "user disabled";

        /// <summary>Создаёт одобренного администратором пользователя. Держит IoLock, чтобы
        /// параллельный bind или бан не потерялся между GetUsers и SaveUsers.</summary>
        public void CreateApprovedUser(string telegramId, string? username)
        {
            lock (TelegramStore.IoLock)
            {
                var users = GetUsers();
                if (users.Any(u => string.Equals(u.TelegramId, telegramId, StringComparison.Ordinal)))
                    return;

                string role = string.IsNullOrWhiteSpace(_conf.auto_provision_role) ? "user" : _conf.auto_provision_role.Trim();
                if (string.Equals(role, "admin", StringComparison.OrdinalIgnoreCase))
                    role = "user";

                DateTime? expires = _conf.auto_provision_expires_days > 0
                    ? DateTime.UtcNow.AddDays(_conf.auto_provision_expires_days)
                    : null;

                users.Add(new TelegramUserRecord
                {
                    TelegramId = telegramId,
                    TgUsername = username?.Trim() ?? "",
                    Role = role,
                    Lang = string.IsNullOrWhiteSpace(_conf.auto_provision_lang) ? "ru" : _conf.auto_provision_lang.Trim(),
                    CreatedAt = DateTime.UtcNow,
                    ExpiresAt = expires,
                    ApprovedBy = "admin-approved",
                    Disabled = false,
                    RegistrationPending = false,
                    Devices = new List<DeviceRecord>()
                });

                SaveUsers(users);
            }
        }

        /// <summary>Заявка на доступ: запись в сторе со статусом ожидания, чтобы админ
        /// видел её в `/users`, даже когда уведомления в Telegram выключены.</summary>
        public TelegramUserRecord? EnsurePendingRequest(long telegramId, string? username)
        {
            lock (TelegramStore.IoLock)
            {
                string tid = telegramId.ToString(CultureInfo.InvariantCulture);
                var users = GetUsers();
                var existing = users.FirstOrDefault(u => string.Equals(u.TelegramId, tid, StringComparison.Ordinal));
                if (existing != null)
                    return existing;

                // Заявки от чужих Telegram-аккаунтов копятся в users.json: чистим
                // те, что провисели 30 дней и так и не получили устройств.
                int stale = users.RemoveAll(u => IsRegistrationPending(u)
                    && (u.Devices?.Count ?? 0) == 0
                    && (u.CreatedAt ?? DateTime.MinValue).ToUniversalTime() < DateTime.UtcNow.AddDays(-30));
                if (stale > 0)
                    Console.WriteLine($"[Telegram] удалены старые заявки: {stale}");

                string role = string.IsNullOrWhiteSpace(_conf.auto_provision_role) ? "user" : _conf.auto_provision_role.Trim();
                if (string.Equals(role, "admin", StringComparison.OrdinalIgnoreCase))
                    role = "user";

                DateTime? expires = _conf.auto_provision_expires_days > 0
                    ? DateTime.UtcNow.AddDays(_conf.auto_provision_expires_days)
                    : null;

                var user = new TelegramUserRecord
                {
                    TelegramId = tid,
                    TgUsername = username?.Trim() ?? "",
                    Role = role,
                    Lang = string.IsNullOrWhiteSpace(_conf.auto_provision_lang) ? "ru" : _conf.auto_provision_lang.Trim(),
                    CreatedAt = DateTime.UtcNow,
                    ExpiresAt = expires,
                    ApprovedBy = RegistrationPendingApprovedByMarker,
                    Disabled = true,
                    RegistrationPending = true,
                    Devices = new List<DeviceRecord>()
                };
                users.Add(user);
                SaveUsers(users);
                return user;
            }
        }

        public BindDeviceOutcome BindDevice(string telegramId, string? username, string uid, string? deviceName, string source = "manual")
        {
            lock (TelegramStore.IoLock)
            {
            uid = uid?.Trim() ?? "";
            var outcome = new BindDeviceOutcome();
            var users = GetUsers();

            // UID — ключ строки accsdb. Привязка его к второму аккаунту перезаписала бы
            // строку чужого пользователя (группа, срок, комментарий).
            bool uidTaken = users.Any(u => !string.Equals(u.TelegramId, telegramId, StringComparison.Ordinal)
                && u.Devices != null
                && u.Devices.Any(d => string.Equals(d.Uid, uid, StringComparison.OrdinalIgnoreCase)));
            if (uidTaken)
                throw new TelegramAuthBindException(TelegramAuthBindFailureKind.DeviceConflict, "Устройство уже привязано к другому аккаунту.");

            // uid может существовать только строкой корневого users.json (пароль/ids).
            // Подтверждение QR перезаписало бы её данными подтверждающего.
            if (ShouldSyncAccsdb() && AccsdbSync.UidOwnedByOtherTelegram(uid, telegramId))
                throw new TelegramAuthBindException(TelegramAuthBindFailureKind.DeviceConflict, "UID уже принадлежит другому аккаунту в users.json.");

            var user = users.FirstOrDefault(u => u.TelegramId == telegramId);
            if (user == null)
            {
                if (!_conf.auto_provision_users)
                    throw new TelegramAuthBindException(TelegramAuthBindFailureKind.UserNotFound, BindUserNotFoundMessage);

                DateTime? expires = null;
                var days = _conf.auto_provision_expires_days;
                if (days > 0)
                    expires = DateTime.UtcNow.AddDays(days);

                var role = string.IsNullOrWhiteSpace(_conf.auto_provision_role)
                    ? "user"
                    : _conf.auto_provision_role.Trim();
                if (string.Equals(role, "admin", StringComparison.OrdinalIgnoreCase))
                    role = "user";

                var pendingApproval = !_conf.auto_provision_activate_immediately;
                user = new TelegramUserRecord
                {
                    TelegramId = telegramId,
                    TgUsername = username?.Trim() ?? "",
                    Role = role,
                    Lang = string.IsNullOrWhiteSpace(_conf.auto_provision_lang) ? "ru" : _conf.auto_provision_lang.Trim(),
                    CreatedAt = DateTime.UtcNow,
                    ExpiresAt = expires,
                    ApprovedBy = pendingApproval ? RegistrationPendingApprovedByMarker : "auto-provision",
                    Disabled = pendingApproval,
                    RegistrationPending = pendingApproval,
                    Devices = new List<DeviceRecord>()
                };
                users.Add(user);
                outcome.NewUserProvisioned = true;
                outcome.PendingAdminApproval = pendingApproval;
            }
            else if (user.Disabled && !IsRegistrationPending(user))
            {
                throw new TelegramAuthBindException(TelegramAuthBindFailureKind.UserDisabled, BindUserDisabledMessage);
            }
            else if (!string.IsNullOrWhiteSpace(username))
            {
                var trimmed = username.Trim();
                if (!string.Equals(user.TgUsername, trimmed, StringComparison.Ordinal))
                    user.TgUsername = trimmed;
            }

            string? resolvedDeviceName = null;
            if (!string.IsNullOrWhiteSpace(deviceName))
            {
                var t = deviceName.Trim();
                resolvedDeviceName = t.Length > DeviceDisplayNameMaxLen ? t.Substring(0, DeviceDisplayNameMaxLen) : t;
            }

            CleanupInactiveDevices(users, 90);
            user.Devices ??= new List<DeviceRecord>();

            var existing = user.Devices.FirstOrDefault(d => string.Equals(d.Uid, uid, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
            {
                BumpOldestActiveDeviceIfAtDeviceLimit(user);

                user.Devices.Add(new DeviceRecord
                {
                    Uid = uid,
                    Name = resolvedDeviceName,
                    LinkedAt = DateTime.UtcNow,
                    LastSeenAt = DateTime.UtcNow,
                    Active = true,
                    Source = source
                });
            }
            else
            {
                if (!existing.Active)
                    BumpOldestActiveDeviceIfAtDeviceLimit(user);

                existing.Active = true;
                if (!string.IsNullOrWhiteSpace(resolvedDeviceName))
                    existing.Name = resolvedDeviceName;
                existing.LastSeenAt = DateTime.UtcNow;
            }

            SaveUsers(users);
            SyncAccsdbForBind(user, uid);
            return outcome;
        
            }
        }

        public AuthStatusResponse GetStatus(string uid)
        {
            var user = FindByUid(uid);
            if (user == null)
            {
                return new AuthStatusResponse
                {
                    Authorized = false,
                    Pending = true,
                    Message = "Устройство не привязано. Нужна авторизация через Telegram."
                };
            }

            var now = DateTime.UtcNow;
            if (IsRegistrationPending(user))
            {
                return new AuthStatusResponse
                {
                    Authorized = false,
                    Pending = true,
                    RegistrationPending = true,
                    Message = "Аккаунт ожидает подтверждения администратора.",
                    TelegramId = user.TelegramId,
                    Username = user.TgUsername,
                    Role = user.Role,
                    ExpiresAt = user.ExpiresAt,
                    DeviceCount = user.Devices.Count(d => d.Active)
                };
            }

            if (user.Disabled)
            {
                return new AuthStatusResponse
                {
                    Authorized = false,
                    Pending = false,
                    RegistrationPending = false,
                    Message = "Доступ отключён администратором.",
                    TelegramId = user.TelegramId,
                    Username = user.TgUsername,
                    Role = user.Role,
                    ExpiresAt = user.ExpiresAt,
                    DeviceCount = user.Devices.Count(d => d.Active)
                };
            }

            var expired = user.ExpiresAt.HasValue && user.ExpiresAt.Value.ToUniversalTime() < now;
            return new AuthStatusResponse
            {
                Authorized = !expired,
                Pending = false,
                RegistrationPending = false,
                Message = expired ? "Срок доступа истёк." : "OK",
                TelegramId = user.TelegramId,
                Username = user.TgUsername,
                Role = user.Role,
                ExpiresAt = user.ExpiresAt,
                DeviceCount = user.Devices.Count(d => d.Active)
            };
        }

        public int CleanupInactiveDevices(List<TelegramUserRecord>? users = null, int olderThanDays = 90)
        {
            lock (TelegramStore.IoLock)
            {
            users ??= GetUsers();
            var threshold = DateTime.UtcNow.AddDays(-olderThanDays);
            var removed = 0;

            foreach (var user in users)
            {
                // Запись могла прийти с "Devices": null — чистим пустой список,
                // а не пропускаем пользователя: ниже BindDevice ждёт не-null.
                user.Devices ??= new List<DeviceRecord>();

                var before = user.Devices.Count;
                var kept = user.Devices
                    .Where(d => d.Active || ((d.LastSeenAt ?? d.LinkedAt) >= threshold))
                    .ToList();

                foreach (var removedDevice in user.Devices.Except(kept))
                {
                    if (!string.IsNullOrWhiteSpace(removedDevice.Uid))
                        RemoveUidFromAccsdbIfSync(removedDevice.Uid,
                            ActiveUids(user, removedDevice.Uid));
                }

                user.Devices = kept;

                var maxDevices = GetMaxDevices(user);
                if (maxDevices > 0)
                {
                    var activeDevices = user.Devices.Where(d => d.Active).OrderByDescending(d => d.LastSeenAt ?? d.LinkedAt).ToList();
                    if (activeDevices.Count > maxDevices)
                    {
                        foreach (var extra in activeDevices.Skip(maxDevices))
                        {
                            extra.Active = false;
                            RemoveUidFromAccsdbIfSync(extra.Uid, ActiveUids(user));
                        }
                    }
                }

                removed += before - user.Devices.Count;
            }

            SaveUsers(users);
            return removed;
        
            }
        }

        public int CleanupDevices(int maxIdleDays) => CleanupInactiveDevices(null, maxIdleDays);

        public enum AdminReplaceUsersOutcome
        {
            Ok,
            RemovedUserRequiresDelete
        }

        /// <summary>Сохраняет стор из админского редактора и применяет изменения к accsdb.
        /// Удаление аккаунта здесь запрещено: для него есть TryDeleteUser, иначе корневые
        /// строки останутся без владельца.</summary>
        public AdminReplaceUsersOutcome TryReplaceUsersFromAdmin(List<TelegramUserRecord> users, out string? error)
        {
            lock (TelegramStore.IoLock)
            {
                error = null;
                var current = GetUsers();
                var incoming = new HashSet<string>(
                    users.Select(u => u.TelegramId?.Trim() ?? "").Where(x => x.Length > 0),
                    StringComparer.Ordinal);

                var removed = current
                    .Where(u => !incoming.Contains(u.TelegramId?.Trim() ?? ""))
                    .Select(u => u.TelegramId)
                    .ToList();

                if (removed.Count > 0)
                {
                    error = "Удаление аккаунта из редактора запрещено: используйте /tg/auth/admin/user/delete.";
                    return AdminReplaceUsersOutcome.RemovedUserRequiresDelete;
                }

                var oldById = new Dictionary<string, TelegramUserRecord>(StringComparer.Ordinal);
                foreach (var existing in current)
                    oldById.TryAdd(existing.TelegramId, existing);

                SaveUsers(users);

                foreach (var user in users)
                {
                    if (!oldById.TryGetValue(user.TelegramId, out var old))
                    {
                        if (ShouldSyncAccsdb())
                            ResyncUserDevicesToAccsdb(user);
                        continue;
                    }

                    var oldUids = (old.Devices ?? new List<DeviceRecord>())
                        .Select(d => d.Uid?.Trim() ?? "")
                        .Where(uid => uid.Length > 0)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    var newUids = (user.Devices ?? new List<DeviceRecord>())
                        .Select(d => d.Uid?.Trim() ?? "")
                        .Where(uid => uid.Length > 0)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    bool disabledChanged = old.Disabled != user.Disabled;
                    bool pendingChanged = old.RegistrationPending != user.RegistrationPending;
                    bool expiresChanged = old.ExpiresAt != user.ExpiresAt;
                    bool roleChanged = !string.Equals(old.Role, user.Role, StringComparison.OrdinalIgnoreCase);
                    bool accsChanged = !JToken.DeepEquals(
                        JToken.FromObject(old.Accs ?? new TelegramAccsProfile()),
                        JToken.FromObject(user.Accs ?? new TelegramAccsProfile()));
                    bool devicesChanged = !oldUids.SetEquals(newUids)
                        || !JToken.DeepEquals(
                            JToken.FromObject(old.Devices ?? new List<DeviceRecord>()),
                            JToken.FromObject(user.Devices ?? new List<DeviceRecord>()));

                    if (!ShouldSyncAccsdb())
                        continue;

                    if (!disabledChanged && !pendingChanged && !expiresChanged && !roleChanged && !accsChanged && !devicesChanged)
                        continue;

                    foreach (var uid in oldUids.Except(newUids, StringComparer.OrdinalIgnoreCase))
                        AccsdbSync.RemoveUid(uid, ActiveUids(user));

                    if (IsActive(user))
                    {
                        ResyncUserDevicesToAccsdb(user);
                    }
                    else
                    {
                        // Disabled, pending или истёкший срок: активных строк быть не должно.
                        foreach (var uid in newUids)
                            AccsdbSync.RemoveUid(uid);
                    }
                }

                return AdminReplaceUsersOutcome.Ok;
            }
        }

        public enum AdminPatchUserOutcome
        {
            Ok,
            NotFound,
            InvalidPayload
        }

        public AdminPatchUserOutcome TryAdminPatchUser(string telegramId, JObject body, out string? errorDetail)
        {
            lock (TelegramStore.IoLock)
            {
            errorDetail = null;
            if (string.IsNullOrWhiteSpace(telegramId))
            {
                errorDetail = "telegramId is required";
                return AdminPatchUserOutcome.InvalidPayload;
            }

            if (body == null)
            {
                errorDetail = "body is required";
                return AdminPatchUserOutcome.InvalidPayload;
            }

            var users = GetUsers();
            var tid = telegramId.Trim();
            var user = users.FirstOrDefault(u => string.Equals(u.TelegramId, tid, StringComparison.Ordinal));
            if (user == null)
                return AdminPatchUserOutcome.NotFound;

            if (body.ContainsKey("expiresAt"))
            {
                var t = body["expiresAt"];
                if (t == null || t.Type == JTokenType.Null)
                    user.ExpiresAt = null;
                else if (t.Type == JTokenType.String && string.IsNullOrWhiteSpace(t.Value<string>()))
                    user.ExpiresAt = null;
                else
                {
                    var s = t.Type == JTokenType.String ? t.Value<string>() : t.ToString();
                    if (!DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt))
                    {
                        errorDetail = "expiresAt: invalid date";
                        return AdminPatchUserOutcome.InvalidPayload;
                    }

                    user.ExpiresAt = dt;
                }
            }

            if (body.ContainsKey("lang"))
            {
                var s = body["lang"]?.Value<string>()?.Trim();
                if (!string.IsNullOrEmpty(s))
                    user.Lang = s;
            }

            if (body.ContainsKey("role"))
            {
                var r = body["role"]?.Value<string>()?.Trim();
                if (string.IsNullOrEmpty(r))
                {
                    errorDetail = "role: empty";
                    return AdminPatchUserOutcome.InvalidPayload;
                }

                if (!string.Equals(r, "admin", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(r, "user", StringComparison.OrdinalIgnoreCase))
                {
                    errorDetail = "role: use user or admin";
                    return AdminPatchUserOutcome.InvalidPayload;
                }

                user.Role = string.Equals(r, "admin", StringComparison.OrdinalIgnoreCase) ? "admin" : "user";
            }

            if (body["accs"] is JObject accsJo)
            {
                user.Accs ??= new TelegramAccsProfile();
                MergeAccsPatch(user.Accs, accsJo, out var accsErr);
                if (accsErr != null)
                {
                    errorDetail = accsErr;
                    return AdminPatchUserOutcome.InvalidPayload;
                }
            }

            if (body["accsRemove"] is JArray rem)
            {
                user.Accs ??= new TelegramAccsProfile();
                foreach (var x in rem)
                {
                    var key = x.Value<string>()?.Trim();
                    if (!string.IsNullOrEmpty(key))
                        ApplyAccsRemove(user.Accs, key);
                }
            }

            if (body["paramsRemove"] is JArray pr)
            {
                user.Accs ??= new TelegramAccsProfile();
                user.Accs.@params ??= new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var x in pr)
                {
                    var k = x.Value<string>();
                    if (!string.IsNullOrEmpty(k))
                        user.Accs.@params.Remove(k);
                }
            }

            SaveUsers(users);
            ResyncUserDevicesToAccsdb(user);
            return AdminPatchUserOutcome.Ok;
        
            }
        }

        static void MergeAccsPatch(TelegramAccsProfile accs, JObject jo, out string? error)
        {
            error = null;
            if (jo.ContainsKey("group"))
            {
                var t = jo["group"];
                if (t == null || t.Type == JTokenType.Null)
                    accs.group = null;
                else if (t.Type == JTokenType.Integer || t.Type == JTokenType.Float)
                {
                    decimal value;
                    try { value = t.Value<decimal>(); }
                    catch { error = "accs.group: invalid number"; return; }

                    if (value != decimal.Truncate(value) || value < int.MinValue || value > int.MaxValue)
                    {
                        error = "accs.group: out of range";
                        return;
                    }

                    accs.group = (int)value;
                }
                else
                {
                    error = "accs.group: expected integer or null";
                    return;
                }
            }

            if (jo.ContainsKey("IsPasswd"))
            {
                var t = jo["IsPasswd"];
                if (t == null || t.Type == JTokenType.Null)
                    accs.IsPasswd = null;
                else if (t.Type != JTokenType.Boolean)
                {
                    error = "accs.IsPasswd: expected boolean or null";
                    return;
                }
                else
                    accs.IsPasswd = t.Value<bool>();
            }

            if (jo.ContainsKey("ban"))
            {
                var t = jo["ban"];
                if (t == null || t.Type == JTokenType.Null)
                    accs.ban = null;
                else if (t.Type != JTokenType.Boolean)
                {
                    error = "accs.ban: expected boolean or null";
                    return;
                }
                else
                    accs.ban = t.Value<bool>();
            }

            if (jo.ContainsKey("ban_msg"))
            {
                var t = jo["ban_msg"];
                if (t == null || t.Type == JTokenType.Null)
                    accs.ban_msg = null;
                else
                {
                    var s = t.Value<string>()?.Trim();
                    accs.ban_msg = string.IsNullOrEmpty(s) ? null : s;
                }
            }

            if (jo.ContainsKey("comment"))
            {
                var t = jo["comment"];
                if (t == null || t.Type == JTokenType.Null)
                    accs.comment = null;
                else
                {
                    var s = t.Value<string>()?.Trim();
                    accs.comment = string.IsNullOrEmpty(s) ? null : s;
                }
            }

            if (jo.ContainsKey("ids"))
            {
                var arr = jo["ids"] as JArray;
                if (arr == null || arr.Count == 0)
                    accs.ids = null;
                else
                {
                    accs.ids = arr
                        .Select(x => x?.ToString())
                        .Where(s => !string.IsNullOrWhiteSpace(s))
                        .Select(s => s!.Trim())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }
            }

            if (jo["params"] is JObject pjo)
            {
                accs.@params ??= new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var prop in pjo.Properties())
                {
                    if (prop.Value == null || prop.Value.Type == JTokenType.Null)
                        accs.@params.Remove(prop.Name);
                    else
                        accs.@params[prop.Name] = prop.Value.Type == JTokenType.String
                            ? (prop.Value.Value<string>() ?? "")
                            : prop.Value.Type == JTokenType.Integer
                                ? prop.Value.Value<long>()
                                : prop.Value.Type == JTokenType.Float
                                    ? prop.Value.Value<double>()
                                    : prop.Value.Type == JTokenType.Boolean
                                        ? prop.Value.Value<bool>()
                                        : prop.Value.ToString(Formatting.None);
                }
            }
        }

        static void ApplyAccsRemove(TelegramAccsProfile accs, string key)
        {
            switch (key.ToLowerInvariant())
            {
                case "group":
                    accs.group = null;
                    break;
                case "ispasswd":
                case "is_passwd":
                case "passwd":
                    accs.IsPasswd = null;
                    break;
                case "ban":
                    accs.ban = null;
                    break;
                case "ban_msg":
                case "banmsg":
                    accs.ban_msg = null;
                    break;
                case "comment":
                    accs.comment = null;
                    break;
                case "ids":
                    accs.ids = null;
                    break;
                case "params":
                    accs.@params = null;
                    break;
            }
        }
    }
}
