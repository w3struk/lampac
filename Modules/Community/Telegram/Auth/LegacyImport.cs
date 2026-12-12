#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Telegram.Auth
{
    /// <summary>
    /// Одноразовый импорт данных TelegramAuth и SeriesNotify. Источники не удаляются.
    /// «Пусто» = отсутствует `data_dir/users.json` или он содержит `[]`.
    /// </summary>
    internal static class LegacyImport
    {
        public static void Run(TelegramConf conf, TelegramStore store)
        {
            string dataDir = DataDir(conf);
            string marker = Path.Combine(dataDir, ".migrated.json");

            var done = ReadMarker(marker);
            var sources = new List<string>(done);
            bool storeEmpty = IsEmptyTarget(store);
            bool importedAnything = false;

            // v1 (tokens.json) заменяет стор целиком, поэтому идёт до tgauth: тот мержит.
            foreach (string v1 in V1Sources(conf))
            {
                string full = Path.GetFullPath(v1);
                if (done.Contains(full))
                {
                    Console.WriteLine($"[Telegram] import: v1 {Path.GetFileName(v1)} уже импортирован");
                    continue;
                }

                if (!storeEmpty)
                {
                    Console.WriteLine($"[Telegram] import: v1 {Path.GetFileName(v1)} пропущен (стор уже заполнен)");
                    continue;
                }

                var result = store.ImportFromLegacy(v1);

                // ImportFromLegacy ничего не пишет без tokens.json/users, поэтому
                // отмечаем источник только по реально импортированным пользователям.
                if (result.ImportedUsers > 0)
                {
                    sources.Add(full);
                    importedAnything = true;
                    storeEmpty = false;
                    Console.WriteLine($"[Telegram] import: v1 {Path.GetFileName(v1)} imported (users {result.ImportedUsers}, devices {result.ImportedDevices}, admins {result.ImportedAdmins})");
                }
                else
                {
                    Console.WriteLine($"[Telegram] import: v1 {Path.GetFileName(v1)} skipped (нет tokens.json)");
                }
            }

            string? tgauth = FindSource("database/tgauth");
            if (tgauth != null)
            {
                string full = Path.GetFullPath(tgauth);
                if (done.Contains(full))
                {
                    Console.WriteLine("[Telegram] import: database/tgauth уже импортирован");
                }
                else if (string.Equals(full, Path.GetFullPath(dataDir), StringComparison.Ordinal))
                {
                    Console.WriteLine("[Telegram] import: data_dir указывает на database/tgauth — данные уже на месте");
                    sources.Add(full);
                    importedAnything = true;
                }
                else
                {
                    bool imported = ImportStore(tgauth, store) > 0;
                    imported |= CopyIfEmpty(Path.Combine(tgauth, "user_langs.json"), Path.Combine(dataDir, "user_langs.json"), "user_langs.json");
                    imported |= CopyIfEmpty(Path.Combine(tgauth, "admins.json"), Path.Combine(dataDir, "admins.json"), "admins.json");
                    if (imported)
                    {
                        sources.Add(full);
                        importedAnything = true;
                    }
                }
            }
            else
            {
                Console.WriteLine("[Telegram] import: database/tgauth не найден");
            }

            string notifySource = string.IsNullOrWhiteSpace(conf.legacy_notify_path)
                ? "database/tgnotify"
                : conf.legacy_notify_path.Trim();
            string? tgnotify = FindSource(notifySource);
            if (tgnotify != null)
            {
                string full = Path.GetFullPath(tgnotify);
                if (done.Contains(full))
                {
                    Console.WriteLine("[Telegram] import: database/tgnotify уже импортирован");
                }
                else if (string.Equals(full, Path.GetFullPath(dataDir), StringComparison.Ordinal))
                {
                    Console.WriteLine("[Telegram] import: data_dir указывает на database/tgnotify — копировать нечего");
                }
                else
                {
                    bool imported = CopyIfEmpty(Path.Combine(tgnotify, "users.json"), Path.Combine(dataDir, "notify_users.json"), "notify_users.json");
                    imported |= CopyIfEmpty(Path.Combine(tgnotify, "subscriptions.json"), Path.Combine(dataDir, "notify_subs.json"), "notify_subs.json");
                    if (imported)
                    {
                        sources.Add(full);
                        importedAnything = true;
                    }
                }
            }
            else
            {
                Console.WriteLine("[Telegram] import: database/tgnotify не найден");
            }

            if (!importedAnything)
            {
                if (done.Count > 0)
                    Console.WriteLine("[Telegram] import: все найденные источники уже импортированы");
                return;
            }

            Directory.CreateDirectory(dataDir);
            File.WriteAllText(marker, JsonConvert.SerializeObject(new
            {
                at = DateTime.UtcNow,
                sources = sources.Distinct(StringComparer.Ordinal).ToArray()
            }, Formatting.Indented));

            Console.WriteLine($"[Telegram] import: готово, источников {sources.Distinct(StringComparer.Ordinal).Count()}");
        }

        static HashSet<string> ReadMarker(string marker)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                if (!File.Exists(marker)) return result;

                var json = JObject.Parse(File.ReadAllText(marker));
                if (json["sources"] is JArray arr)
                    foreach (var item in arr)
                        if (item.Type == JTokenType.String && item.Value<string>() is { Length: > 0 } path)
                            result.Add(Path.GetFullPath(path));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Telegram] import: маркер не прочитан ({ex.Message}), считаю пустым");
            }

            return result;
        }

        static IEnumerable<string> V1Sources(TelegramConf conf)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);

            if (!string.IsNullOrWhiteSpace(conf.legacy_import_path))
            {
                string path = conf.legacy_import_path.Trim();
                string? resolved = FindSource(path) ?? (Directory.Exists(path) ? path : null);
                if (resolved != null && seen.Add(Path.GetFullPath(resolved)))
                    yield return resolved;
                else if (resolved == null)
                    Console.WriteLine($"[Telegram] import: legacy_import_path={path} не найден");
            }

            string? legacyTg = FindSource("database/legacy_tgauth");
            if (legacyTg != null && seen.Add(Path.GetFullPath(legacyTg)))
                yield return legacyTg;
        }

        static int ImportStore(string source, TelegramStore store)
        {
            string path = Path.Combine(source, "users.json");
            if (!File.Exists(path))
            {
                Console.WriteLine("[Telegram] import: database/tgauth/users.json отсутствует");
                return 0;
            }

            try
            {
                var imported = JsonConvert.DeserializeObject<List<TelegramUserRecord>>(File.ReadAllText(path));
                if (imported == null || imported.Count == 0)
                {
                    Console.WriteLine("[Telegram] import: database/tgauth/users.json пуст");
                    return 0;
                }

                var current = store.GetUsers();
                int added = 0;
                bool devicesMerged = false;

                foreach (var user in imported)
                {
                    if (string.IsNullOrWhiteSpace(user.TelegramId))
                        continue;

                    var existing = current.FirstOrDefault(u => string.Equals(u.TelegramId, user.TelegramId, StringComparison.Ordinal));
                    if (existing == null)
                    {
                        current.Add(user);
                        added++;
                        continue;
                    }

                    // Пользователя мог создать EnsureAdminUsers до импорта: устройства
                    // объединяем по Uid, а не игнорируем из-за непустого списка.
                    existing.Devices ??= new List<DeviceRecord>();
                    foreach (var device in user.Devices ?? new List<DeviceRecord>())
                    {
                        if (device == null || string.IsNullOrWhiteSpace(device.Uid))
                            continue;
                        if (existing.Devices.Any(d => string.Equals(d.Uid, device.Uid, StringComparison.OrdinalIgnoreCase)))
                            continue;

                        existing.Devices.Add(device);
                        devicesMerged = true;
                    }
                }

                if (added > 0 || devicesMerged)
                    store.SaveUsers(current);

                Console.WriteLine($"[Telegram] import: database/tgauth/users.json imported ({added} users)");
                return added;
            }
            catch (Exception ex)
            {
                FileLog.Write("[Telegram] import users failed", ex);
                return 0;
            }
        }

        static bool CopyIfEmpty(string source, string target, string name)
        {
            if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(target), StringComparison.Ordinal))
            {
                Console.WriteLine($"[Telegram] import: {name} уже на месте (data_dir совпадает с источником)");
                return false;
            }

            if (!File.Exists(source))
            {
                Console.WriteLine($"[Telegram] import: {name} отсутствует в источнике");
                return false;
            }

            if (IsEmptyJson(target))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(source, target, overwrite: true);
                Console.WriteLine($"[Telegram] import: {name} imported");
                return true;
            }

            Console.WriteLine($"[Telegram] import: {name} skipped (цель уже заполнена)");
            return false;
        }

        static bool IsEmptyJson(string path)
        {
            try
            {
                if (!File.Exists(path)) return true;
                var text = File.ReadAllText(path).Trim();
                return text.Length == 0 || text == "[]" || text == "{}";
            }
            catch
            {
                return true;
            }
        }

        static bool IsEmptyTarget(TelegramStore store)
        {
            try
            {
                var users = store.GetUsers();
                return users.Count == 0;
            }
            catch
            {
                return false;
            }
        }

        static string? FindSource(string relative)
        {
            if (Path.IsPathRooted(relative) && Directory.Exists(relative))
                return relative;

            foreach (var root in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            {
                string candidate = Path.Combine(root, relative);
                if (Directory.Exists(candidate))
                    return candidate;
            }

            return null;
        }

        static string DataDir(TelegramConf conf)
        {
            string rel = string.IsNullOrWhiteSpace(conf.data_dir)
                ? Path.Combine("database", "telegram")
                : conf.data_dir.Trim().TrimStart('/', '\\');

            return Path.IsPathRooted(rel) ? rel : Path.Combine(AppContext.BaseDirectory, rel);
        }
    }
}
