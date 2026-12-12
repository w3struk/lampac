#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Shared;

namespace Telegram.Auth
{
    public partial class TelegramStore
    {
        readonly TelegramConf _conf;
        readonly string BaseDir;
        readonly string UsersPath;
        readonly string AdminsPath;
        readonly string LangsPath;
        public const int MaxActiveDevicesPerUser = 5;
        public const int AdminUnlimitedDevices = -1;

        public string DataDir => BaseDir;

        public TelegramStore(TelegramConf conf)
        {
            _conf = conf ?? new TelegramConf();
            var rel = string.IsNullOrWhiteSpace(_conf.data_dir)
                ? Path.Combine("database", "telegram")
                // Ведущий разделитель старые конфиги писали как «от корня приложения»,
                // а не файловой системы: сохраняем это поведение при миграции.
                : _conf.data_dir.Trim().TrimStart('/', '\\');
            BaseDir = Path.IsPathRooted(rel)
                ? rel
                : Path.Combine(AppContext.BaseDirectory, rel);
            UsersPath = Path.Combine(BaseDir, "users.json");
            AdminsPath = Path.Combine(BaseDir, "admins.json");
            LangsPath = Path.Combine(BaseDir, "user_langs.json");
        }

        public void EnsureStorage()
        {
            Directory.CreateDirectory(BaseDir);
            if (!File.Exists(UsersPath)) File.WriteAllText(UsersPath, "[]");
            if (!File.Exists(AdminsPath)) File.WriteAllText(AdminsPath, "[]");
            if (!File.Exists(LangsPath)) File.WriteAllText(LangsPath, "{}");
        }

        public void EnsureAdminUsers()
        {
            lock (TelegramStore.IoLock)
            {
            var ids = _conf.admin_ids;
            if (ids == null || ids.Length == 0)
                return;

            var users = GetUsers();
            var changed = false;
            var lang = string.IsNullOrWhiteSpace(_conf.auto_provision_lang) ? "ru" : _conf.auto_provision_lang.Trim();

            foreach (var adminNumericId in ids)
            {
                var telegramId = adminNumericId.ToString(CultureInfo.InvariantCulture);
                var user = users.FirstOrDefault(u => string.Equals(u.TelegramId, telegramId, StringComparison.Ordinal));
                if (user == null)
                {
                    users.Add(new TelegramUserRecord
                    {
                        TelegramId = telegramId,
                        TgUsername = "",
                        Role = "admin",
                        Lang = lang,
                        CreatedAt = DateTime.UtcNow,
                        ApprovedBy = "owner-config",
                        Disabled = false,
                        Devices = new List<DeviceRecord>()
                    });
                    changed = true;
                    continue;
                }

                if (!string.Equals(user.Role, "admin", StringComparison.OrdinalIgnoreCase))
                {
                    user.Role = "admin";
                    changed = true;
                }

                if (user.Disabled)
                {
                    user.Disabled = false;
                    changed = true;
                }

                if (user.RegistrationPending)
                {
                    user.RegistrationPending = false;
                    changed = true;
                }

                if (string.IsNullOrWhiteSpace(user.ApprovedBy))
                {
                    user.ApprovedBy = "owner-config";
                    changed = true;
                }
            }

            if (changed)
                SaveUsers(users);
        
            }
        }

        /// <summary>Один писатель стора из бота и HTTP: общий лок и атомарная запись,
        /// иначе читатель мог увидеть усечённый файл.</summary>
        internal static readonly object IoLock = new();

        public List<TelegramUserRecord> GetUsers()
        {
            lock (IoLock)
            {
                EnsureStorage();
                return JsonConvert.DeserializeObject<List<TelegramUserRecord>>(File.ReadAllText(UsersPath)) ?? new List<TelegramUserRecord>();
            }
        }

        public void SaveUsers(List<TelegramUserRecord> users)
        {
            lock (IoLock)
            {
                EnsureStorage();
                string json = JsonConvert.SerializeObject(users, Formatting.Indented);
                string tmp = UsersPath + ".tmp";

                try
                {
                    File.WriteAllText(tmp, json);
                    File.Move(tmp, UsersPath, overwrite: true);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // data_dir может быть bind-mount файла: rename даёт EBUSY.
                    File.WriteAllText(UsersPath, json);
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                }
            }
        }

        /// <summary>Сырой снимок стора для админского редактора. Читаем под тем же
        /// локом, что и запись, иначе редактор может поймать недописанный файл.</summary>
        public string ReadUsersJson()
        {
            lock (IoLock)
            {
                EnsureStorage();
                return File.ReadAllText(UsersPath);
            }
        }

        public Dictionary<string, string> GetLangs()
        {
            lock (IoLock)
            {
                EnsureStorage();
                return JsonConvert.DeserializeObject<Dictionary<string, string>>(File.ReadAllText(LangsPath)) ?? new Dictionary<string, string>();
            }
        }

        public TelegramUserRecord? FindByUid(string uid)
        {
            if (string.IsNullOrWhiteSpace(uid)) return null;
            return GetUsers().FirstOrDefault(u => u.Devices != null
                && u.Devices.Any(d => d.Active && string.Equals(d.Uid, uid, StringComparison.OrdinalIgnoreCase)));
        }

        /// <summary>Пользователь, у которого uid есть в Accs-снапшоте (accs.ids).
        /// Несколько совпадений — null: автопривязка неоднозначна.</summary>
        public TelegramUserRecord? FindUniqueByAccsId(string uid)
        {
            if (string.IsNullOrWhiteSpace(uid))
                return null;

            string key = uid.Trim();
            TelegramUserRecord? found = null;

            foreach (var user in GetUsers())
            {
                if (user.Accs?.ids == null)
                    continue;

                if (!user.Accs.ids.Any(x => !string.IsNullOrWhiteSpace(x)
                    && string.Equals(x.Trim(), key, StringComparison.OrdinalIgnoreCase)))
                    continue;

                if (found != null)
                    return null;

                found = user;
            }

            return found;
        }

        public TelegramUserRecord? FindByTelegramId(string telegramId)
        {
            if (string.IsNullOrWhiteSpace(telegramId)) return null;
            return GetUsers().FirstOrDefault(u => string.Equals(u.TelegramId, telegramId, StringComparison.Ordinal));
        }

        public static bool IsRegistrationPending(TelegramUserRecord? user) => user?.RegistrationPending == true;

        public bool IsActive(TelegramUserRecord? user)
        {
            if (user == null)
                return false;

            if (IsRegistrationPending(user))
                return false;

            if (user.Disabled)
                return false;

            return !user.ExpiresAt.HasValue || user.ExpiresAt.Value.ToUniversalTime() >= DateTime.UtcNow;
        }

        bool ShouldSyncAccsdb() =>
            _conf.enable == true &&
            CoreInit.conf != null && CoreInit.conf.accsdb.enable;

        public bool AccsdbSyncEnabled => ShouldSyncAccsdb();

        void RemoveUidFromAccsdbIfSync(string deviceUid, IEnumerable<string>? remainingActive = null)
        {
            if (!ShouldSyncAccsdb() || string.IsNullOrWhiteSpace(deviceUid))
                return;
            AccsdbSync.RemoveUid(deviceUid.Trim(), remainingActive);
        }

        static IEnumerable<string> ActiveUids(TelegramUserRecord user, string? exclude = null)
        {
            return (user.Devices ?? new List<DeviceRecord>())
                .Where(d => d.Active && !string.IsNullOrWhiteSpace(d.Uid))
                .Where(d => exclude == null || !string.Equals(d.Uid, exclude, StringComparison.OrdinalIgnoreCase))
                .OrderBy(d => d.LinkedAt)
                .Select(d => d.Uid);
        }

        /// <summary>Все uid активных устройств — для чистки placeholder-строк.</summary>
        public HashSet<string> GetActiveUids()
        {
            return GetUsers()
                .SelectMany(u => u.Devices ?? new List<DeviceRecord>())
                .Where(d => d.Active && !string.IsNullOrWhiteSpace(d.Uid))
                .Select(d => d.Uid.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>Активное устройство, у которого в users.json только placeholder:
        /// чиним обычным UpsertDevice, без отдельной магии.</summary>
        public int RepairPlaceholderDevices()
        {
            if (!ShouldSyncAccsdb())
                return 0;

            int repaired = 0;
            var users = GetUsers();

            foreach (var user in users.Where(IsActive))
            {
                foreach (var device in (user.Devices ?? new List<DeviceRecord>())
                    .Where(d => d.Active && !string.IsNullOrWhiteSpace(d.Uid)))
                {
                    var row = AccsdbSync.FindDirectRow(device.Uid);
                    if (!AccsdbSync.IsPlaceholderRow(row))
                        continue;

                    AccsdbSync.UpsertDevice(user, device, _conf);
                    repaired++;
                }
            }

            return repaired;
        }

        void BumpOldestActiveDeviceIfAtDeviceLimit(TelegramUserRecord user)
        {
            var maxDevices = GetMaxDevices(user);
            if (maxDevices <= 0 || user.Devices == null)
                return;

            var activeDevices = user.Devices.Where(d => d.Active).OrderByDescending(d => d.LastSeenAt ?? d.LinkedAt).ToList();
            if (activeDevices.Count < maxDevices)
                return;

            var oldestActive = activeDevices.Last();
            oldestActive.Active = false;
            RemoveUidFromAccsdbIfSync(oldestActive.Uid, ActiveUids(user));
        }

        DeviceRecord DeviceForUpsert(TelegramUserRecord user, string deviceUid)
        {
            var uid = deviceUid.Trim();
            return user.Devices?.FirstOrDefault(d => string.Equals(d.Uid, uid, StringComparison.OrdinalIgnoreCase))
                ?? new DeviceRecord { Uid = uid, Active = true, LinkedAt = DateTime.UtcNow };
        }

        void SyncDeviceToAccsdb(TelegramUserRecord user, string deviceUid)
        {
            if (string.IsNullOrWhiteSpace(deviceUid) || user == null)
                return;

            if (!ShouldSyncAccsdb())
                return;

            var u = deviceUid.Trim();

            if (user.Disabled || IsRegistrationPending(user))
            {
                AccsdbSync.RemoveUid(u);
                return;
            }

            AccsdbSync.UpsertDevice(user, DeviceForUpsert(user, u), _conf);
        }

        public void ResyncUserDevicesToAccsdb(TelegramUserRecord user)
        {
            if (user == null || !ShouldSyncAccsdb())
                return;

            if (user.Disabled || IsRegistrationPending(user))
            {
                foreach (var d in user.Devices ?? Enumerable.Empty<DeviceRecord>())
                {
                    if (!string.IsNullOrWhiteSpace(d.Uid))
                        AccsdbSync.RemoveUid(d.Uid.Trim());
                }

                return;
            }

            foreach (var d in user.Devices ?? Enumerable.Empty<DeviceRecord>())
            {
                if (d.Active && !string.IsNullOrWhiteSpace(d.Uid))
                    SyncDeviceToAccsdb(user, d.Uid.Trim());
            }
        }

        void SyncAccsdbForBind(TelegramUserRecord user, string? deviceUid)
        {
            if (!ShouldSyncAccsdb() || string.IsNullOrWhiteSpace(deviceUid))
                return;

            var u = deviceUid.Trim();

            if (user.Disabled || IsRegistrationPending(user))
            {
                AccsdbSync.RemoveUid(u);
                return;
            }

            if (!IsActive(user))
                return;

            var dev = user.Devices?.FirstOrDefault(d => string.Equals(d.Uid, u, StringComparison.OrdinalIgnoreCase));
            if (dev == null || !dev.Active)
                return;

            SyncDeviceToAccsdb(user, u);
        }

        const string RegistrationPendingApprovedByMarker = "registration-pending";

        static bool LegacyApprovedByIsRegistrationPending(string? approvedBy)
        {
            if (string.IsNullOrWhiteSpace(approvedBy))
                return false;
            return string.Equals(approvedBy.Trim(), RegistrationPendingApprovedByMarker, StringComparison.OrdinalIgnoreCase);
        }

        public ImportResult ImportFromLegacy(string legacyBasePath)
        {
            lock (TelegramStore.IoLock)
            {
            EnsureStorage();

            var legacyTokensPath = Path.Combine(legacyBasePath, "tokens.json");
            var legacyAdminsPath = Path.Combine(legacyBasePath, "admin_ids.json");
            var legacyLangsPath = Path.Combine(legacyBasePath, "user_langs.json");

            var users = new Dictionary<string, TelegramUserRecord>(StringComparer.Ordinal);
            var langs = new Dictionary<string, string>(StringComparer.Ordinal);
            var result = new ImportResult();

            bool hasLangs = File.Exists(legacyLangsPath);
            if (hasLangs)
            {
                try
                {
                    langs = JsonConvert.DeserializeObject<Dictionary<string, string>>(File.ReadAllText(legacyLangsPath))
                        ?? new Dictionary<string, string>(StringComparer.Ordinal);
                    result.ImportedLangs = langs.Count;
                }
                catch (Exception ex)
                {
                    // Битый langs не должен отменять импорт пользователей.
                    FileLog.Write("[Telegram] import langs failed", ex);
                    hasLangs = false;
                }
            }

            bool hasAdmins = File.Exists(legacyAdminsPath);
            var adminIds = new HashSet<string>(StringComparer.Ordinal);
            if (hasAdmins)
            {
                try
                {
                    // Старый формат — массив объектов, но встречается и массив id.
                    var rawAdmins = JsonConvert.DeserializeObject<List<object>>(File.ReadAllText(legacyAdminsPath))
                        ?? new List<object>();

                    foreach (var row in rawAdmins)
                    {
                        string? id = row switch
                        {
                            null => null,
                            IDictionary<string, object> map when map.TryGetValue("telegram_id", out var v) => v?.ToString(),
                            Newtonsoft.Json.Linq.JObject obj => obj["telegram_id"]?.ToString() ?? obj["id"]?.ToString(),
                            _ => row.ToString()
                        };

                        if (!string.IsNullOrWhiteSpace(id))
                            adminIds.Add(id);
                    }
                    result.ImportedAdmins = adminIds.Count;
                }
                catch (Exception ex)
                {
                    FileLog.Write("[Telegram] import admins failed", ex);
                    hasAdmins = false;
                }
            }

            if (File.Exists(legacyTokensPath))
            {
                var raw = JsonConvert.DeserializeObject<List<LegacyTokenRecord>>(File.ReadAllText(legacyTokensPath))
                    ?? new List<LegacyTokenRecord>();

                foreach (var item in raw)
                {
                    if (string.IsNullOrWhiteSpace(item.telegram_id))
                        continue;

                    if (!users.TryGetValue(item.telegram_id, out var user))
                    {
                        var pending = LegacyApprovedByIsRegistrationPending(item.approved_by);
                        var isAdmin = adminIds.Contains(item.telegram_id);
                        if (isAdmin)
                            pending = false;

                        var approvedBy = string.IsNullOrWhiteSpace(item.approved_by)
                            ? "legacy-import"
                            : item.approved_by.Trim();

                        user = new TelegramUserRecord
                        {
                            TelegramId = item.telegram_id,
                            TgUsername = item.tg_username ?? "",
                            ApprovedBy = approvedBy,
                            CreatedAt = item.created_at,
                            ExpiresAt = item.expires_at,
                            Lang = langs.TryGetValue(item.telegram_id, out var lang) ? lang : "ru",
                            Role = isAdmin ? "admin" : "user",
                            Disabled = pending,
                            RegistrationPending = pending,
                            Devices = new List<DeviceRecord>()
                        };
                        users[item.telegram_id] = user;
                    }

                    foreach (var device in item.devices ?? new List<LegacyDeviceRecord>())
                    {
                        if (device == null || string.IsNullOrWhiteSpace(device.uid))
                            continue;

                        if (user.Devices.Any(d => string.Equals(d.Uid, device.uid, StringComparison.OrdinalIgnoreCase)))
                            continue;

                        DateTime linkedAt = item.created_at ?? DateTime.UtcNow;
                        if (!string.IsNullOrWhiteSpace(device.bound_at)
                            && DateTime.TryParse(device.bound_at, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsedLinkedAt))
                            linkedAt = parsedLinkedAt;

                        DateTime? lastSeenAt = null;
                        if (!string.IsNullOrWhiteSpace(device.last_seen) && DateTime.TryParse(device.last_seen, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsedLastSeen))
                            lastSeenAt = parsedLastSeen;

                        user.Devices.Add(new DeviceRecord
                        {
                            Uid = device.uid,
                            Name = device.label,
                            LinkedAt = linkedAt,
                            LastSeenAt = lastSeenAt,
                            Active = true,
                            Source = "legacy-import"
                        });
                        result.ImportedDevices++;
                    }
                }

                result.ImportedUsers = users.Count;
            }

            if (users.Count == 0)
                return result;

            SaveUsers(users.Values.OrderBy(u => u.TelegramId, StringComparer.Ordinal).ToList());

            // Пишем только то, что было в источнике: иначе v1 без langs/admins
            // затирает существующие файлы пустыми объектами.
            if (hasLangs)
                File.WriteAllText(LangsPath, JsonConvert.SerializeObject(langs, Formatting.Indented));
            if (hasAdmins)
                File.WriteAllText(AdminsPath, JsonConvert.SerializeObject(adminIds.OrderBy(x => x, StringComparer.Ordinal).ToList(), Formatting.Indented));

            return result;
        
            }
        }
    }
}
