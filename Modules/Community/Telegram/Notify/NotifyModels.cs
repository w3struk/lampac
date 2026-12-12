#nullable enable
using System;
using System.Collections.Concurrent;
using System.Linq;

namespace Telegram.Notify
{
    public class TgUser
    {
        public long chat_id { get; set; }

        public string username { get; set; } = "";

        public string lampac_uid { get; set; } = "";

        public DateTime linked_at { get; set; }
    }

    public class Subscription
    {
        public long chat_id { get; set; }

        public int tmdb_id { get; set; }

        public string media_type { get; set; } = "tv";

        public string title { get; set; } = "";

        /// <summary>Озвучка; пусто — любая.</summary>
        public string voice { get; set; } = "";

        /// <summary>"mirage" или "collaps".</summary>
        public string voice_source { get; set; } = "";

        public string mirage_orid { get; set; } = "";

        public int mirage_voice_id { get; set; }

        public string collaps_orid { get; set; } = "";

        public int kp_id { get; set; }

        public int last_season { get; set; }

        public int last_episode { get; set; }

        public int last_voice_episode { get; set; }

        public DateTime subscribed_at { get; set; }
    }

    /// <summary>Новая серия из Trakt/TMDB — то, что уходит в сообщение.</summary>
    public class EpisodeInfo
    {
        public string show_name { get; set; } = "";

        public int season { get; set; }

        public int episode { get; set; }

        public string title { get; set; } = "";

        public string air_date { get; set; } = "";

        public string overview { get; set; } = "";

        public string image_url { get; set; } = "";
    }

    /// <summary>Озвучка любого источника; имена полей — часть ответа для Lampa.</summary>
    public class VoiceInfo
    {
        public int id { get; set; }

        public string name { get; set; } = "";

        public string source { get; set; } = "";
    }

    public class MirageSearchResult
    {
        public string orid { get; set; } = "";

        public string title { get; set; } = "";

        public int year { get; set; }
    }

    /// <summary>
    /// Кеш ответов провайдеров на 30 минут. Передаётся вызывающим явно, чтобы у модуля
    /// не было общего статического состояния.
    /// </summary>
    public sealed class NotifyCache
    {
        static readonly TimeSpan Ttl = TimeSpan.FromMinutes(30);

        readonly ConcurrentDictionary<string, (object result, DateTime cached_at)> _map = new();

        public T? Get<T>(string key) where T : class
        {
            if (_map.TryGetValue(key, out var entry) && DateTime.UtcNow - entry.cached_at < Ttl)
                return entry.result as T;

            return null;
        }

        public void Set(string key, object value)
        {
            _map[key] = (value, DateTime.UtcNow);

            // Чистим старые записи, когда словарь разросся.
            if (_map.Count > 200)
                foreach (var k in _map.Where(kv => DateTime.UtcNow - kv.Value.cached_at > Ttl).Select(kv => kv.Key).ToList())
                    _map.TryRemove(k, out _);
        }
    }
}
