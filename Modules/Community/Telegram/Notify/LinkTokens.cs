#nullable enable
using System;
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Telegram.Notify
{
    /// <summary>Одноразовые токены привязки чата. QR и deep-link не содержат uid:
    /// токен живёт 5 минут и сгорает при первом `/start`.</summary>
    public static class LinkTokens
    {
        sealed record Entry(string Uid, DateTime ExpiresAt);

        static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);
        static readonly ConcurrentDictionary<string, Entry> _tokens = new(StringComparer.Ordinal);

        public static string Create(string uid)
        {
            Cleanup();

            string token;
            do { token = RandomId(); } while (!_tokens.TryAdd(token, new Entry(uid, DateTime.UtcNow + Ttl)));

            return token;
        }

        public static bool TryTake(string token, out string uid)
        {
            uid = "";
            if (string.IsNullOrWhiteSpace(token) || !_tokens.TryRemove(token, out var entry))
                return false;

            if (entry.ExpiresAt < DateTime.UtcNow)
                return false;

            uid = entry.Uid;
            return true;
        }

        static void Cleanup()
        {
            var now = DateTime.UtcNow;
            foreach (var pair in _tokens)
                if (pair.Value.ExpiresAt < now)
                    _tokens.TryRemove(pair.Key, out _);
        }

        static string RandomId()
        {
            Span<byte> bytes = stackalloc byte[9];
            RandomNumberGenerator.Fill(bytes);
            return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        }
    }
}
