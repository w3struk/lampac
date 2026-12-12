#nullable enable
using System;
using System.Linq;
using System.Net;
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Telegram.Gate
{
    /// <summary>
    /// Короткоживущие сессии входа: страница просит id вместе с UID устройства,
    /// кодирует его в deep-link (`?start=qr_<id>`), пользователь подтверждает в боте,
    /// страница опрашивает статус. Хранится в памяти: рестарт просто отменяет сессии.
    /// </summary>
    public static class QrSessions
    {
        class Entry
        {
            public string Uid = "";
            public string Ip = "";
            public bool Confirmed;
            public DateTime ExpiresAt;
        }

        static readonly TimeSpan Ttl = TimeSpan.FromMinutes(3);
        const int MaxSessions = 512;
        const int MaxPerIp = 8;
        static readonly ConcurrentDictionary<string, Entry> _sessions = new(StringComparer.Ordinal);

        public static string? Create(string uid, string ip)
        {
            CleanupExpired();

            string normalized = NormalizeIp(ip);

            // Потолок на IP не даёт одному клиенту занять весь лимит.
            if (_sessions.Count(x => x.Value.Ip == normalized) >= MaxPerIp)
                return null;

            if (_sessions.Count >= MaxSessions)
            {
                // Вытесняем самую старую неподтверждённую сессию: анонимный поток
                // не должен блокировать вход живым посетителям. Подтверждённые не трогаем.
                var oldest = _sessions
                    .Where(x => !x.Value.Confirmed)
                    .OrderBy(x => x.Value.ExpiresAt)
                    .Select(x => x.Key)
                    .FirstOrDefault();

                if (oldest == null)
                    return null;

                _sessions.TryRemove(oldest, out _);
            }

            string id;
            do
            {
                id = RandomId();
            }
            while (!_sessions.TryAdd(id, new Entry
            {
                Uid = uid ?? "",
                Ip = NormalizeIp(ip),
                ExpiresAt = DateTime.UtcNow + Ttl
            }));

            return id;
        }

        public static string? Uid(string id)
        {
            if (string.IsNullOrWhiteSpace(id) || !_sessions.TryGetValue(id, out var entry))
                return null;

            if (entry.ExpiresAt < DateTime.UtcNow)
            {
                _sessions.TryRemove(id, out _);
                return null;
            }

            return entry.Uid;
        }

        public static bool Confirm(string id)
        {
            if (string.IsNullOrWhiteSpace(id) || !_sessions.TryGetValue(id, out var entry))
                return false;

            if (entry.ExpiresAt < DateTime.UtcNow)
            {
                _sessions.TryRemove(id, out _);
                return false;
            }

            entry.Confirmed = true;
            return true;
        }

        /// <summary>Читается страницей; подтверждённая сессия удаляется, чтобы ответ
        /// нельзя было повторить.</summary>
        public static (string status, string? uid) Consume(string id, string ip)
        {
            if (string.IsNullOrWhiteSpace(id) || !_sessions.TryGetValue(id, out var entry))
                return ("expired", null);

            // Статус опрашивает та же страница, что создала сессию. Чужой IP не
            // уничтожает сессию, но и uid не получает.
            if (!string.Equals(entry.Ip, NormalizeIp(ip), StringComparison.Ordinal))
                return ("expired", null);

            if (entry.ExpiresAt < DateTime.UtcNow)
            {
                _sessions.TryRemove(id, out _);
                return ("expired", null);
            }

            if (!entry.Confirmed)
                return ("pending", null);

            _sessions.TryRemove(id, out _);
            return ("confirmed", entry.Uid);
        }

        static void CleanupExpired()
        {
            var now = DateTime.UtcNow;
            foreach (var pair in _sessions)
                if (pair.Value.ExpiresAt < now)
                    _sessions.TryRemove(pair.Key, out _);
        }

        static string NormalizeIp(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return "";

            if (!IPAddress.TryParse(value, out var ip))
                return value;

            if (ip.IsIPv4MappedToIPv6)
                ip = ip.MapToIPv4();

            return ip.ToString();
        }

        static string RandomId()
        {
            Span<byte> bytes = stackalloc byte[9];
            RandomNumberGenerator.Fill(bytes);
            return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        }
    }
}
