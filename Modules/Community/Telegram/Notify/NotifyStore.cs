#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Telegram.Auth;

namespace Telegram.Notify
{
    /// <summary>
    /// Файлы уведомлений: `notify_users.json` (массив TgUser) и `notify_subs.json`
    /// (словарь tmdb_id → список подписок). Форматы совпадают с SeriesNotify, импорт —
    /// копирование файлов.
    /// </summary>
    public class NotifyStore
    {
        static readonly object _lock = new();

        readonly string _usersPath;
        readonly string _subsPath;

        List<TgUser> _users = new();
        Dictionary<string, List<Subscription>> _subs = new();

        public static string ResolveDir(TelegramConf conf)
        {
            string dir = string.IsNullOrWhiteSpace(conf.data_dir)
                ? Path.Combine("database", "telegram")
                : conf.data_dir.Trim().TrimStart('/', '\\');

            return Path.IsPathRooted(dir) ? dir : Path.Combine(AppContext.BaseDirectory, dir);
        }

        public NotifyStore(TelegramConf conf)
        {
            string dir = ResolveDir(conf);

            _usersPath = Path.Combine(dir, "notify_users.json");
            _subsPath = Path.Combine(dir, "notify_subs.json");

            Directory.CreateDirectory(dir);
            Load();
        }

        public IReadOnlyList<TgUser> GetUsers()
        {
            lock (_lock)
                return _users.ToList();
        }

        public TgUser? ByUid(string uid)
        {
            if (string.IsNullOrWhiteSpace(uid))
                return null;

            lock (_lock)
                return _users.FirstOrDefault(u => string.Equals(u.lampac_uid, uid, StringComparison.OrdinalIgnoreCase));
        }

        public TgUser? UserByChat(long chatId)
        {
            lock (_lock)
                return _users.FirstOrDefault(u => u.chat_id == chatId);
        }

        public bool Link(long chatId, string? username, string lampacUid, bool replaceGroup = false)
        {
            string uid = lampacUid?.Trim() ?? "";
            if (uid.Length == 0)
                return false;

            lock (_lock)
            {
                // Один uid — один чат: иначе повторный link_ с другого аккаунта
                // перехватывает уведомления. Тот же чат обновляет запись.
                var others = _users
                    .Where(u => u.chat_id != chatId
                        && string.Equals(u.lampac_uid, uid, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (others.Count > 0)
                {
                    // Легаси-привязки в группах (chat_id < 0) иначе остаются вечными:
                    // в группе отписка запрещена. Личный чат с подтверждённым владением
                    // перехватывает uid у всех групп; чужой личный чат — нет.
                    if (!replaceGroup || others.Any(u => u.chat_id >= 0))
                        return false;

                    bool subsChanged = false;
                    foreach (var other in others)
                    {
                        _users.Remove(other);
                        foreach (var list in _subs.Values)
                            if (list.RemoveAll(s => s.chat_id == other.chat_id) > 0)
                                subsChanged = true;
                    }

                    if (subsChanged)
                        SaveSubs();
                }

                var user = _users.FirstOrDefault(u => u.chat_id == chatId);
                if (user == null)
                {
                    user = new TgUser { chat_id = chatId };
                    _users.Add(user);
                }

                user.username = username ?? "";
                user.lampac_uid = uid;
                user.linked_at = DateTime.UtcNow;

                SaveUsers();
                return true;
            }
        }

        public void Unlink(long chatId)
        {
            lock (_lock)
            {
                if (_users.RemoveAll(u => u.chat_id == chatId) > 0)
                    SaveUsers();
            }
        }

        /// <summary>Удаляет привязки удалённого Telegram-аккаунта: его личный чат
        /// (chat_id == telegramId) и все личные чаты, привязанные к его устройствам.
        /// Групповой чат не удаляем: в нём подписки общие. Снимаем только lampac_uid,
        /// чтобы уведомления группы не отключились у остальных участников.
        /// Возвращает число удалённых привязок, подписок и отвязанных групп.</summary>
        public (int Users, int Subs, int Unlinked) RemoveAccount(long telegramId, IEnumerable<string> deviceUids)
        {
            var uids = new HashSet<string>(deviceUids ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);

            lock (_lock)
            {
                var personal = new HashSet<long>();
                var groups = new HashSet<long>();

                foreach (var user in _users)
                {
                    bool matches = user.chat_id == telegramId
                        || (!string.IsNullOrWhiteSpace(user.lampac_uid) && uids.Contains(user.lampac_uid));
                    if (!matches)
                        continue;

                    if (user.chat_id < 0)
                        groups.Add(user.chat_id);
                    else
                        personal.Add(user.chat_id);
                }

                if (personal.Count == 0 && groups.Count == 0)
                    return (0, 0, 0);

                int users = _users.RemoveAll(u => personal.Contains(u.chat_id));

                int unlinked = 0;
                foreach (var user in _users)
                {
                    if (!groups.Contains(user.chat_id) || string.IsNullOrEmpty(user.lampac_uid))
                        continue;

                    user.lampac_uid = "";
                    unlinked++;
                }

                int subs = 0;
                foreach (var list in _subs.Values)
                    subs += list.RemoveAll(s => personal.Contains(s.chat_id));

                if (users > 0 || unlinked > 0)
                    SaveUsers();
                if (subs > 0)
                    SaveSubs();

                return (users, subs, unlinked);
            }
        }

        public void Add(Subscription subscription)
        {
            lock (_lock)
            {
                string key = subscription.tmdb_id.ToString();
                if (!_subs.TryGetValue(key, out var list))
                {
                    list = new List<Subscription>();
                    _subs[key] = list;
                }

                list.RemoveAll(s => s.chat_id == subscription.chat_id && s.voice == subscription.voice);
                list.Add(subscription);

                SaveSubs();
            }
        }

        public bool Remove(long chatId, int tmdbId, string? voice)
        {
            lock (_lock)
            {
                string key = tmdbId.ToString();
                if (!_subs.TryGetValue(key, out var list))
                    return false;

                int removed = voice == null
                    ? list.RemoveAll(s => s.chat_id == chatId)
                    : list.RemoveAll(s => s.chat_id == chatId && s.voice == voice);

                if (removed > 0)
                    SaveSubs();

                return removed > 0;
            }
        }

        public IReadOnlyList<Subscription> ByChat(long chatId)
        {
            lock (_lock)
                return _subs.Values.SelectMany(x => x).Where(s => s.chat_id == chatId).ToList();
        }

        public IReadOnlyList<Subscription> All()
        {
            lock (_lock)
                return _subs.Values.SelectMany(x => x).ToList();
        }

        /// <summary>
        /// Записать подписки обратно в файл. Список из <see cref="All"/> содержит
        /// те же объекты, поэтому проверка обновляет `last_episode`/`last_voice_episode`
        /// и вызывает этот метод.
        /// </summary>
        public void Save()
        {
            lock (_lock)
                SaveSubs();
        }

        void Load()
        {
            try
            {
                if (File.Exists(_usersPath))
                    _users = JsonConvert.DeserializeObject<List<TgUser>>(File.ReadAllText(_usersPath)) ?? new();
            }
            catch (Exception ex)
            {
                FileLog.Write("[Telegram] notify users load failed", ex);
            }

            try
            {
                if (File.Exists(_subsPath))
                    _subs = JsonConvert.DeserializeObject<Dictionary<string, List<Subscription>>>(File.ReadAllText(_subsPath)) ?? new();
            }
            catch (Exception ex)
            {
                FileLog.Write("[Telegram] notify subs load failed", ex);
            }
        }

        void SaveUsers()
        {
            WriteAtomic(_usersPath, JsonConvert.SerializeObject(_users, Formatting.Indented));
        }

        void SaveSubs()
        {
            WriteAtomic(_subsPath, JsonConvert.SerializeObject(_subs, Formatting.Indented));
        }

        static void WriteAtomic(string path, string content)
        {
            string tmp = path + ".tmp";

            try
            {
                File.WriteAllText(tmp, content);
                File.Move(tmp, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                File.WriteAllText(path, content);
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }
}
