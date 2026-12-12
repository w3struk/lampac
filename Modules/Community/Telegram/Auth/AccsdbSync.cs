#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Shared;
using Shared.Models.Base;

namespace Telegram.Auth
{
    /// <summary>
    /// Единственный writer корневого users.json. Читает файл как JArray: типизированный
    /// round-trip через AccsUser стирает tg_id у старых токен-строк QRAuth.
    /// </summary>
    internal static class AccsdbSync
    {
        const string UsersFileName = "users.json";
        const string BanMessage = "Доступ заблокирован администратором";

        static readonly object FileLock = new();

        public static void UpsertDevice(TelegramUserRecord user, DeviceRecord device, TelegramConf conf)
        {
            if (user == null || device == null || string.IsNullOrWhiteSpace(device.Uid))
                return;

            string uid = device.Uid.Trim();
            JObject row = BuildRow(user, device, conf);
            JObject? written = null;
            var removedIds = new List<string>();

            Mutate(list =>
            {
                // 1. Строка этого устройства уже есть — обновляем как раньше.
                JObject? found = list.OfType<JObject>()
                    .FirstOrDefault(r => string.Equals(r.Value<string>("id"), uid, StringComparison.OrdinalIgnoreCase));

                if (found != null)
                {
                    // ids канонической строки хранят остальные устройства пользователя:
                    // при обновлении их нельзя затирать пустым BuildRow. Заодно
                    // сворачиваем уже накопившиеся дубли этого Telegram-пользователя.
                    var duplicates = list.OfType<JObject>()
                        .Where(r => !ReferenceEquals(r, found) && IsManagedByTelegram(r, user.TelegramId))
                        .ToList();

                    MergeRows(list, found, duplicates, row, uid, user, removedIds);
                    written = found;
                    return;
                }

                // 2. uid уже лежит в ids[] чужой/shared строки — не переписываем её.
                bool shared = list.OfType<JObject>().Any(r => r["ids"] is JArray ids
                    && ids.Any(x => string.Equals(x.ToString(), uid, StringComparison.OrdinalIgnoreCase)));
                if (shared)
                    return;

                // 3. Одна строка на Telegram-пользователя: только строки, которыми
                // управляет синхронизация (params.telegram_id). Легаси-строки без
                // params.telegram_id не трогаем.
                var managed = list.OfType<JObject>()
                    .Where(r => IsManagedByTelegram(r, user.TelegramId))
                    .ToList();

                if (managed.Count > 0)
                {
                    JObject canonical = managed[0];
                    MergeRows(list, canonical, managed.Skip(1).ToList(), row, uid, user, removedIds, keepId: false);
                    written = canonical;
                    return;
                }

                // 4. Ни устройства, ни строки пользователя нет — создаём.
                list.Add(row);
                written = row;
            });

            if (written != null)
                SyncCache(written);

            if (removedIds.Count > 0)
                RemoveCachedRows(removedIds);
        }

        /// <summary>Строка управляется синхронизацией, если у неё params.telegram_id
        /// совпадает с пользователем. Легаси-строки с одним tg_id не в счёт.</summary>
        static bool IsManagedByTelegram(JObject row, string telegramId)
        {
            if (string.IsNullOrWhiteSpace(telegramId))
                return false;

            if (row["params"] is not JObject parameters)
                return false;

            var value = parameters["telegram_id"];
            return value != null
                && value.Type != JTokenType.Null
                && string.Equals(value.ToString(), telegramId, StringComparison.Ordinal);
        }

        static void MergeRows(JArray list, JObject canonical, List<JObject> duplicates,
            JObject sourceRow, string uid, TelegramUserRecord user, List<string> removedIds,
            bool keepId = true)
        {
            var mergedIds = new List<string>();
            AddIds(mergedIds, canonical["ids"]);
            AddIds(mergedIds, sourceRow["ids"]);
            AddId(mergedIds, uid);

            foreach (var duplicate in duplicates)
            {
                AddId(mergedIds, duplicate.Value<string>("id"));
                AddIds(mergedIds, duplicate["ids"]);

                if (duplicate.Value<string>("id") is { Length: > 0 } duplicateId)
                    removedIds.Add(duplicateId);

                list.Remove(duplicate);
            }

            // Забаненная строка-дубликат не должна вернуть доступ после слияния.
            // Но явный accs.ban=false (разбан из админки) и уже забаненная каноническая
            // строка сильнее: не перебаниваем и не затираем ban_msg.
            var banned = duplicates.FirstOrDefault(d => d.Value<bool?>("ban") == true);
            if (banned != null && user.Accs?.ban == null && canonical.Value<bool?>("ban") != true)
            {
                sourceRow["ban"] = true;
                sourceRow["ban_msg"] = banned["ban_msg"]?.DeepClone() ?? new JValue(BanMessage);
                sourceRow["bypass_accsdb"] = false;
                FileLog.Write($"[Telegram] accsdb merge: inherited ban uid_len={uid.Length}");
            }

            ApplyRow(canonical, sourceRow, user, keepId);

            string canonicalId = canonical.Value<string>("id") ?? "";
            mergedIds.RemoveAll(x => string.Equals(x, canonicalId, StringComparison.OrdinalIgnoreCase));
            canonical["ids"] = new JArray(mergedIds);
        }

        static void ApplyRow(JObject target, JObject source, TelegramUserRecord user, bool keepId = true)
        {
            // accs.ban == null значит «не управляется здесь»: ручной бан из
            // админки не должен сниматься фоновым resync.
            if (!IsPlaceholderRow(target) && user.Accs?.ban == null && target.Value<bool?>("ban") == true)
            {
                source["ban"] = true;
                source["ban_msg"] = target["ban_msg"]?.DeepClone();
            }

            foreach (var property in source.Properties())
            {
                if (!keepId && property.Name == "id")
                    continue;

                target[property.Name] = property.Value.DeepClone();
            }
        }

        static void AddId(List<string> ids, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return;

            string trimmed = value.Trim();
            if (!ids.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                ids.Add(trimmed);
        }

        static void AddIds(List<string> ids, JToken? array)
        {
            if (array is not JArray items)
                return;

            foreach (var item in items)
                AddId(ids, item?.ToString());
        }

        static void RemoveCachedRows(List<string> ids)
        {
            var accsdb = CoreInit.conf?.accsdb;
            if (accsdb?.users == null)
                return;

            lock (accsdb)
            {
                var remaining = accsdb.users
                    .Where(u => u == null || u.id == null || !ids.Contains(u.id, StringComparer.OrdinalIgnoreCase))
                    .ToList();

                accsdb.users = new System.Collections.Concurrent.ConcurrentBag<AccsUser>(remaining);
                accsdb.RefreshUsers();
            }
        }

        public static void RemoveUid(string uid, IEnumerable<string>? remainingActiveUids = null)
        {
            if (string.IsNullOrWhiteSpace(uid))
                return;

            string key = uid.Trim();
            var touched = new List<JObject>();
            var removedRows = new List<string>();
            JObject? promoted = null;
            string action = "missing";

            Mutate(list =>
            {
                foreach (var row in list.OfType<JObject>())
                {
                    if (row["ids"] is not JArray ids)
                        continue;

                    var filtered = new JArray(ids.Where(x => !string.Equals(x.ToString(), key, StringComparison.OrdinalIgnoreCase)));
                    if (filtered.Count == ids.Count)
                        continue;

                    row["ids"] = filtered;
                    touched.Add(row);
                    action = "folded";
                }

                JObject? own = list.OfType<JObject>()
                    .FirstOrDefault(r => string.Equals(r.Value<string>("id"), key, StringComparison.OrdinalIgnoreCase));

                if (own == null)
                    return;

                // Своя строка есть. Если в её ids остались другие активные устройства,
                // повышаем старейшее в id, чтобы не терять их доступ и не плодить строки.
                string? next = null;
                if (remainingActiveUids != null && own["ids"] is JArray ownIds)
                {
                    foreach (string candidate in remainingActiveUids)
                    {
                        if (string.IsNullOrWhiteSpace(candidate) || string.Equals(candidate, key, StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (!ownIds.Any(x => string.Equals(x.ToString(), candidate, StringComparison.OrdinalIgnoreCase)))
                            continue;

                        bool hasOwnRow = list.OfType<JObject>().Any(r => !ReferenceEquals(r, own)
                            && string.Equals(r.Value<string>("id"), candidate, StringComparison.OrdinalIgnoreCase));
                        if (hasOwnRow)
                            continue;

                        next = candidate;
                        break;
                    }
                }

                if (next != null)
                {
                    own["id"] = next;
                    var ids = new JArray((own["ids"] as JArray ?? new JArray())
                        .Where(x => !string.Equals(x.ToString(), key, StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(x.ToString(), next, StringComparison.OrdinalIgnoreCase)));
                    own["ids"] = ids;
                    promoted = own;
                    touched.Add(own);
                    action = "promoted";
                    return;
                }

                // Иначе строку удаляем: держать вечный ban канонической нельзя — он
                // заблокирует слияние новых устройств при следующем bind.
                list.Remove(own);
                removedRows.Add(key);
                action = "deleted";
            });

            var accsdb = CoreInit.conf?.accsdb;
            if (accsdb?.users != null)
            {
                lock (accsdb)
                {
                    foreach (var user in accsdb.users)
                        if (user.ids != null)
                            user.ids = user.ids.Where(id => !string.Equals(id, key, StringComparison.OrdinalIgnoreCase)).ToList();
                    accsdb.RefreshUsers();
                }
            }

            if (removedRows.Count > 0)
                RemoveCachedRows(removedRows);

            foreach (var row in touched)
                SyncCache(row, exact: true);

            // Повышенную строку в кэше ещё нет под новым id — добавляем.
            if (promoted != null)
                SyncCache(promoted);

            string rowKind = action == "folded" ? "folded" : action == "missing" ? "missing" : "own";
            FileLog.Write($"[Telegram] accsdb remove uid_len={key.Length} action={action} row={rowKind}");
        }

        public static void SetBanByUid(string uid, bool ban, string? preserveOwnerTelegramId = null)
        {
            if (string.IsNullOrWhiteSpace(uid))
                return;

            string key = uid.Trim();
            string? preserve = string.IsNullOrWhiteSpace(preserveOwnerTelegramId)
                ? null
                : preserveOwnerTelegramId.Trim();
            JObject? written = null;
            var touched = new List<JObject>();

            Mutate(list =>
            {
                if (ban)
                {
                    // Общая строка с uid в ids иначе продолжит пускать устройство:
                    // RefreshUsers строит карту «последний победил». Но ids строки
                    // самого пользователя не трогаем: secondary-устройства должны
                    // остаться в ids и получить ban канонической строки, а не экран входа.
                    foreach (var shared in list.OfType<JObject>())
                    {
                        if (shared["ids"] is not JArray ids)
                            continue;

                        if (preserve != null
                            && string.Equals(ConflictOwnerTelegramId(shared), preserve, StringComparison.Ordinal))
                            continue;

                        var filtered = new JArray(ids.Where(x => !string.Equals(x.ToString(), key, StringComparison.OrdinalIgnoreCase)));
                        if (filtered.Count == ids.Count)
                            continue;

                        shared["ids"] = filtered;
                        touched.Add(shared);
                    }
                }

                // Только строка с id == uid: FindByKey нашёл бы и общую строку,
                // где uid лежит в ids, и забанил бы весь аккаунт целиком.
                JObject? row = list.OfType<JObject>().FirstOrDefault(r => string.Equals(r.Value<string>("id"), key, StringComparison.OrdinalIgnoreCase));
                if (row == null)
                    return;

                ApplyBan(row, ban);
                written = row;
            });

            if (ban)
            {
                var accsdb = CoreInit.conf?.accsdb;
                if (accsdb?.users != null)
                {
                    lock (accsdb)
                    {
                        foreach (var user in accsdb.users)
                            if (user.ids != null)
                                user.ids = user.ids.Where(id => !string.Equals(id, key, StringComparison.OrdinalIgnoreCase)).ToList();
                        accsdb.RefreshUsers();
                    }
                }
            }

            foreach (var row in touched)
                SyncCache(row, exact: true);

            if (written != null)
                SyncCache(written, exact: true);
        }

        public static void SetBanByTelegramId(string telegramId, bool ban)
        {
            if (string.IsNullOrWhiteSpace(telegramId))
                return;

            string tg = telegramId.Trim();
            var rows = new List<JObject>();

            Mutate(list =>
            {
                foreach (var row in list.OfType<JObject>())
                {
                    if (!string.Equals(ConflictOwnerTelegramId(row), tg, StringComparison.Ordinal))
                        continue;

                    ApplyBan(row, ban);
                    if (row.Value<string>("id") is { Length: > 0 })
                        rows.Add(row);
                }
            });

            foreach (var row in rows)
                SyncCache(row, exact: true);
        }

        /// <summary>Telegram-владелец строки, у которой id совпадает с uid. Строки,
        /// где uid лежит только в ids, не используются: это может быть общий аккаунт.</summary>
        public static string? FindDirectTelegramOwner(string uid)
        {
            if (string.IsNullOrWhiteSpace(uid))
                return null;

            string key = uid.Trim();
            foreach (var row in ReadRows().OfType<JObject>())
            {
                if (!string.Equals(row.Value<string>("id"), key, StringComparison.OrdinalIgnoreCase))
                    continue;

                string? owner = RowTelegramId(row);
                return long.TryParse(owner, out long id) && id > 0 ? id.ToString() : null;
            }

            return null;
        }

        /// <summary>Прямая строка users.json с id == uid (не поиск по ids).</summary>
        public static JObject? FindDirectRow(string uid)
        {
            if (string.IsNullOrWhiteSpace(uid))
                return null;

            string key = uid.Trim();
            return ReadRows().OfType<JObject>()
                .FirstOrDefault(r => string.Equals(r.Value<string>("id"), key, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Владелец из params.telegram_id или tg_id, только положительный id.</summary>
        public static string? RowOwnerTelegramId(JObject row)
        {
            string? owner = RowTelegramId(row);
            return long.TryParse(owner, out long id) && id > 0 ? id.ToString() : null;
        }

        /// <summary>Явный Telegram id в comment: «telegram:123 …».</summary>
        public static string? CommentTelegramId(JObject row)
        {
            string? comment = row.Value<string>("comment");
            if (string.IsNullOrWhiteSpace(comment))
                return null;

            var matches = Regex.Matches(comment, @"telegram:(\d+)", RegexOptions.IgnoreCase)
                .Select(m => m.Groups[1].Value)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            return matches.Count == 1 ? matches[0] : null;
        }

        /// <summary>uid уже принадлежит строке корневого users.json другого Telegram
        /// (или строке без владельца, например старому паролю). Привязка через QR такую
        /// строку перезаписала бы. QRAuth-повреждённые device-строки имеют tg_id=0;
        /// владельца у них берём из comment: telegram:<id>.</summary>
        public static bool UidOwnedByOtherTelegram(string uid, string telegramId)
        {
            if (string.IsNullOrWhiteSpace(uid))
                return false;

            string key = uid.Trim();
            foreach (var row in ReadRows().OfType<JObject>())
            {
                bool matches = string.Equals(row.Value<string>("id"), key, StringComparison.OrdinalIgnoreCase)
                    || (row["ids"] is JArray ids && ids.Any(x => string.Equals(x.ToString(), key, StringComparison.OrdinalIgnoreCase)));
                if (!matches)
                    continue;

                string? owner = ConflictOwnerTelegramId(row);
                if (!string.Equals(owner, telegramId?.Trim(), StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        /// <summary>Владелец для проверки конфликта uid: положительный tg_id/params.telegram_id,
        /// иначе comment: «telegram:<id>». QRAuth пишет tg_id: 0 в чужие строки.</summary>
        static string? ConflictOwnerTelegramId(JObject row)
        {
            string? owner = RowTelegramId(row);
            if (long.TryParse(owner, out long id) && id > 0)
                return id.ToString();

            return CommentTelegramId(row);
        }

        /// <summary>Снимает бан со старых токен-строк QRAuth (у них нет `ids`).
        /// У устройств `ids` есть всегда, поэтому их это не затрагивает.</summary>
        public static void UnbanLegacyPasswordRows(string telegramId)
        {
            if (string.IsNullOrWhiteSpace(telegramId))
                return;

            string tg = telegramId.Trim();
            var touched = new List<JObject>();

            Mutate(list =>
            {
                foreach (var row in list.OfType<JObject>())
                {
                    if (row["ids"] != null)
                        continue;
                    if (!string.Equals(RowTelegramId(row), tg, StringComparison.Ordinal))
                        continue;

                    ApplyBan(row, false);
                    touched.Add(row);
                }
            });

            foreach (var row in touched)
                SyncCache(row, exact: true);
        }

        /// <summary>Строка, которую старый TelegramAuth.RemoveUid создавал вместо
        /// удаления uid: typed AccsUser с group:0, expires:0001-01-01, ban:true,
        /// ids:[], без comment/params.telegram_id/tg_id. Живые строки так не выглядят.</summary>
        public static bool IsPlaceholderRow(JObject? row)
        {
            if (row == null)
                return false;

            int? group = row.Value<int?>("group");
            if (group.HasValue && group.Value != 0)
                return false;

            if (row.Value<bool?>("ban") != true)
                return false;

            if (row["ids"] is not JArray ids || ids.Count > 0)
                return false;

            string? expiresText = row.Value<string>("expires");
            if (string.IsNullOrWhiteSpace(expiresText)
                || !DateTime.TryParse(expiresText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expires)
                || expires.Year > 1)
                return false;

            if (!string.IsNullOrWhiteSpace(row.Value<string>("comment")))
                return false;

            if (row["params"] is JObject parameters && parameters["telegram_id"] != null)
                return false;

            string? tg = row.Value<string>("tg_id");
            if (!string.IsNullOrWhiteSpace(tg) && !string.Equals(tg, "0", StringComparison.Ordinal))
                return false;

            return true;
        }

        /// <summary>Убирает placeholder-строки, чей uid не является активным устройством.
        /// Активные чинятся обычным UpsertDevice в TelegramStore.</summary>
        public static int CleanupPlaceholderRows(IEnumerable<string> activeUids)
        {
            var active = new HashSet<string>(activeUids ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            var removed = new List<string>();

            Mutate(list =>
            {
                foreach (var row in list.OfType<JObject>().ToList())
                {
                    if (!IsPlaceholderRow(row))
                        continue;

                    string? id = row.Value<string>("id");
                    if (string.IsNullOrWhiteSpace(id) || active.Contains(id))
                        continue;

                    list.Remove(row);
                    removed.Add(id);
                }
            });

            if (removed.Count > 0)
                RemoveCachedRows(removed);

            if (removed.Count > 0)
                FileLog.Write($"[Telegram] accsdb placeholder cleaned={removed.Count} row=placeholder_cleaned");

            return removed.Count;
        }

        static void ApplyBan(JObject row, bool ban)
        {
            row["ban"] = ban;
            row["ban_msg"] = ban ? BanMessage : null;
            if (ban)
                row["bypass_accsdb"] = false;
        }

        static JObject BuildRow(TelegramUserRecord tg, DeviceRecord device, TelegramConf conf)
        {
            var accs = tg.Accs;
            int group = accs?.group ?? (string.Equals(tg.Role, "admin", StringComparison.OrdinalIgnoreCase)
                ? conf.accsdb_sync_group_admin
                : conf.accsdb_sync_group_user);

            var ids = new JArray();
            if (accs?.ids != null)
            {
                foreach (var id in accs.ids.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
                    ids.Add(id);
            }

            var parameters = new JObject();
            if (accs?.@params != null)
            {
                foreach (var kv in accs.@params)
                    parameters[kv.Key] = kv.Value == null ? JValue.CreateNull() : JToken.FromObject(kv.Value);
            }

            parameters["telegram_id"] = tg.TelegramId;
            if (!string.IsNullOrWhiteSpace(tg.TgUsername))
                parameters["telegram_username"] = tg.TgUsername.Trim();

            string comment = !string.IsNullOrWhiteSpace(accs?.comment)
                ? accs!.comment!.Trim()
                : !string.IsNullOrWhiteSpace(tg.TgUsername)
                    ? $"telegram:{tg.TelegramId} @{tg.TgUsername.Trim()}"
                    : $"telegram:{tg.TelegramId}";

            return new JObject
            {
                ["id"] = device.Uid.Trim(),
                ["ids"] = ids,
                ["expires"] = ResolveExpires(tg),
                ["group"] = group,
                ["ban"] = accs?.ban == true,
                ["ban_msg"] = string.IsNullOrWhiteSpace(accs?.ban_msg) ? null : accs!.ban_msg!.Trim(),
                ["bypass_accsdb"] = false,
                ["IsPasswd"] = accs?.IsPasswd ?? false,
                ["comment"] = comment,
                ["tg_id"] = tg.TelegramId,
                ["params"] = parameters
            };
        }

        static DateTime ResolveExpires(TelegramUserRecord user)
        {
            if (user.ExpiresAt.HasValue)
            {
                var value = user.ExpiresAt.Value;
                return value.Kind == DateTimeKind.Utc ? value.ToLocalTime() : value;
            }

            int shared = CoreInit.conf?.accsdb?.shared_daytime ?? 0;
            return DateTime.Now.AddDays(shared > 0 ? Math.Max(1, shared) : 365);
        }

        static string? RowTelegramId(JObject row)
        {
            var direct = row["tg_id"];
            if (direct != null && direct.Type != JTokenType.Null)
                return direct.ToString();

            return row["params"]?["telegram_id"]?.ToString();
        }

        static JObject? FindByKey(JArray list, string key)
        {
            foreach (var row in list.OfType<JObject>())
            {
                if (string.Equals(row.Value<string>("id"), key, StringComparison.OrdinalIgnoreCase))
                    return row;

                if (row["ids"] is JArray ids && ids.Any(x => string.Equals(x.ToString(), key, StringComparison.OrdinalIgnoreCase)))
                    return row;
            }

            return null;
        }

        static void Mutate(Action<JArray> change)
        {
            var accsdb = CoreInit.conf?.accsdb;
            lock (FileLock)
            lock (accsdb ?? FileLock)
            {
                string full = EnsureFileUnlocked();
                JArray list = ReadUnlocked(full);

                change(list);

                WriteUnlocked(full, list);
            }
        }

        static void SyncCache(JObject row, bool exact = false)
        {
            var accsdb = CoreInit.conf?.accsdb;
            if (accsdb?.users == null || row == null)
                return;

            AccsUser? source = row.ToObject<AccsUser>();
            if (source == null || string.IsNullOrWhiteSpace(source.id))
                return;

            lock (accsdb)
            {
                AccsUser? cached = exact
                    ? accsdb.users.FirstOrDefault(u => u != null && string.Equals(u.id, source.id, StringComparison.OrdinalIgnoreCase))
                    : accsdb.findUser(source.id)
                        ?? accsdb.users.FirstOrDefault(u => u != null && string.Equals(u.id, source.id, StringComparison.OrdinalIgnoreCase));

                if (cached == null)
                {
                    // Для exact-режима новый stub в кэш не добавляем: ядро подхватит
                    // строку из users.json на следующем RefreshUsers.
                    if (!exact)
                        accsdb.users.Add(source);
                }
                else
                {
                    cached.id = source.id;
                    cached.ids = source.ids ?? new List<string>();
                    cached.IsPasswd = source.IsPasswd;
                    cached.expires = source.expires;
                    cached.group = source.group;
                    cached.bypass_accsdb = source.bypass_accsdb;
                    cached.ban = source.ban;
                    cached.ban_msg = source.ban_msg;
                    cached.comment = source.comment;
                    cached.@params = source.@params;
                }

                accsdb.RefreshUsers();
            }
        }

        /// <summary>Копия всего users.json под теми же блокировками, что и запись.
        /// Читатели не должны открывать файл сами: он может быть недописан.</summary>
        public static JArray ReadRows()
        {
            var accsdb = CoreInit.conf?.accsdb;
            lock (FileLock)
            lock (accsdb ?? FileLock)
            {
                string full = EnsureFileUnlocked();
                return (JArray)ReadUnlocked(full).DeepClone();
            }
        }

        static string EnsureFileUnlocked()
        {
            string full = Path.GetFullPath(UsersFileName);
            string? dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            if (!File.Exists(full))
                File.WriteAllText(full, "[]" + Environment.NewLine);

            return full;
        }

        static JArray ReadUnlocked(string full)
        {
            string text = File.ReadAllText(full);
            if (string.IsNullOrWhiteSpace(text))
                return new JArray();

            try
            {
                return JArray.Parse(text);
            }
            catch (Exception ex)
            {
                // Возврат пустого массива здесь означал бы, что следующая запись затрёт файл.
                throw new InvalidOperationException($"users.json не является корректным JSON-массивом: {full}", ex);
            }
        }

        static void WriteUnlocked(string full, JArray list)
        {
            string json = list.ToString(Formatting.Indented);
            string tmp = full + ".tmp";

            try
            {
                File.WriteAllText(tmp, json);
                File.Move(tmp, full, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // users.json часто монтируют отдельным файлом в контейнер: rename
                // поверх mountpoint даёт EBUSY. Тогда пишем по месту, как старый QRAuthBot.
                File.WriteAllText(full, json);

                try
                {
                    if (File.Exists(tmp))
                        File.Delete(tmp);
                }
                catch
                {
                    // Временный файл останется рядом; данные уже записаны.
                }
            }
        }
    }
}
