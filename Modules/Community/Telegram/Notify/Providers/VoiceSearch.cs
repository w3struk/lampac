using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Telegram.Auth;

namespace Telegram.Notify.Providers
{
    /// <summary>
    /// Агрегация для меню Lampa: озвучки четырёх источников (Mirage, Collaps, RHS, VideoHub)
    /// плюс orid/kp_id/сезон, чтобы плагин сразу оформил подписку.
    /// </summary>
    public static class VoiceSearch
    {
        public static async Task<object> GetVoicesApi(
            string title, int year, int season, int tmdbId, TelegramConf conf,
            HttpClient http, HttpClient httpFast, NotifyCache cache, CancellationToken ct = default)
        {
            // Проверяем кеш
            var cacheKey = $"voices:{tmdbId}:{title}:{year}:{season}";
            var cached = cache.Get<object>(cacheKey);
            if (cached != null)
            {
                Console.WriteLine($"[Telegram] GetVoices cache hit: {title}");
                return cached;
            }

            string apiKey = conf.notify.tmdb_api_key;
            string lang = conf.notify.tmdb_lang;

            // Определить актуальный сезон + альтернативное название — параллельно
            int actualSeason = season > 0 ? season : 1;
            var allTitles = new List<string>();

            if (tmdbId > 0)
            {
                // Одним запросом к TMDB получаем и сезон, и альтернативные названия
                try
                {
                    var show = JObject.Parse(await http.GetStringAsync(
                        $"https://api.themoviedb.org/3/tv/{tmdbId}?api_key={apiKey}&language={lang}", ct));

                    var tmdbName = show.Value<string>("name") ?? "";
                    var tmdbOriginal = show.Value<string>("original_name") ?? "";

                    // Определяем сезон из TMDB данных (быстро, без доп. запросов)
                    var tmdbSeasons = show["seasons"] as JArray;
                    if (tmdbSeasons != null)
                    {
                        int bestSeason = 1;
                        foreach (var s in tmdbSeasons)
                        {
                            var sNum = s.Value<int>("season_number");
                            var epCount = s.Value<int>("episode_count");
                            var airDate = s.Value<string>("air_date");
                            if (sNum <= 0 || epCount <= 0) continue;
                            if (!string.IsNullOrEmpty(airDate) && DateTime.TryParse(airDate, out var dt) && dt.Date <= DateTime.UtcNow.Date)
                                bestSeason = sNum;
                        }
                        if (bestSeason > 0) actualSeason = bestSeason;
                    }
                    else
                    {
                        var ns = show.Value<int>("number_of_seasons");
                        if (ns > 0) actualSeason = ns;
                    }

                    Console.WriteLine($"[Telegram] TMDB info: {tmdbName} / {tmdbOriginal}, season={actualSeason}");

                    // Собираем все уникальные названия для поиска
                    // Порядок: Lampa title, TMDB name (ru), TMDB original_name
                    allTitles.Add(title);
                    if (!string.IsNullOrEmpty(tmdbName) && !allTitles.Any(t => t.Equals(tmdbName, StringComparison.OrdinalIgnoreCase)))
                        allTitles.Add(tmdbName);
                    if (!string.IsNullOrEmpty(tmdbOriginal) && !allTitles.Any(t => t.Equals(tmdbOriginal, StringComparison.OrdinalIgnoreCase)))
                        allTitles.Add(tmdbOriginal);
                }
                catch (Exception ex) { Console.WriteLine($"[Telegram] TMDB info error: {ex.Message}"); }
            }

            // Список названий для поиска
            var titles = allTitles.Count > 0 ? allTitles : new List<string> { title };
            Console.WriteLine($"[Telegram] GetVoices titles: [{string.Join(", ", titles)}] season={actualSeason}");

            string mirageOrid = "";
            string collapsOrid = "";
            var allVoices = new List<VoiceInfo>();

            // === ПАРАЛЛЕЛЬНЫЙ поиск по всем источникам ===
            var mirageTask = Mirage.SearchMirageMulti(titles, year, conf, httpFast, cache, ct);
            var collapsTask = Collaps.SearchCollapsMulti(titles, year, conf, httpFast, cache, ct);
            var rhsTask = Rhs.SearchRHSMulti(titles, year, actualSeason, conf, httpFast, cache, ct);

            await Task.WhenAll(mirageTask, collapsTask, rhsTask);

            // Получаем озвучки из найденных источников — параллельно
            var mirageResult = mirageTask.Result;
            var cOrid = collapsTask.Result;
            var rhsVoices = rhsTask.Result;

            if (mirageResult.orid != null) mirageOrid = mirageResult.orid;
            if (!string.IsNullOrEmpty(cOrid)) collapsOrid = cOrid;

            // Запускаем получение озвучек параллельно
            var mirageVoicesTask = !string.IsNullOrEmpty(mirageOrid) ? Mirage.GetMirageVoices(mirageOrid, actualSeason, conf, httpFast, cache, ct) : Task.FromResult(new List<VoiceInfo>());
            var collapsVoicesTask = !string.IsNullOrEmpty(collapsOrid) ? Collaps.GetCollapsVoices(collapsOrid, actualSeason, conf, httpFast, cache, ct) : Task.FromResult(new List<VoiceInfo>());

            await Task.WhenAll(mirageVoicesTask, collapsVoicesTask);

            // Собираем результаты: Mirage → Collaps → RHS (без дубликатов)
            foreach (var v in mirageVoicesTask.Result) { v.source = "mirage"; allVoices.Add(v); }

            var existingNames = new HashSet<string>(allVoices.Select(v => v.name), StringComparer.OrdinalIgnoreCase);
            foreach (var v in collapsVoicesTask.Result)
                if (!existingNames.Contains(v.name)) { allVoices.Add(v); existingNames.Add(v.name); }

            foreach (var v in rhsVoices)
                if (!existingNames.Contains(v.name)) { allVoices.Add(v); existingNames.Add(v.name); }

            // === VideoHub: резолвим kp_id по tmdb и добавляем озвучки ===
            int vhubKp = 0;
            if (tmdbId > 0)
            {
                var probe = new Subscription { tmdb_id = tmdbId, title = title };
                vhubKp = await VideoHub.GetKpId(probe, conf, http, httpFast, cache, ct);
                if (vhubKp > 0)
                {
                    var vhubVoices = await VideoHub.GetVideoHubVoices(vhubKp, actualSeason, conf, httpFast, cache, ct);
                    foreach (var v in vhubVoices)
                        if (!existingNames.Contains(v.name)) { allVoices.Add(v); existingNames.Add(v.name); }
                    Console.WriteLine($"[Telegram] GetVoices VideoHub: kp={vhubKp} voices={vhubVoices.Count}");
                }
            }

            Console.WriteLine($"[Telegram] GetVoices: {title} ({year}) s{actualSeason} — mirage:{mirageOrid} collaps:{collapsOrid} rhs:{rhsVoices.Count} voices:{allVoices.Count}");

            var result = (object)new { success = true, voices = allVoices, orid = mirageOrid, collaps_orid = collapsOrid, kp_id = vhubKp, season = actualSeason };
            if (allVoices.Count > 0) cache.Set(cacheKey, result);
            return result;
        }

        // Очки совпадения названия кандидата с любым из искомых названий
        public static int TitleScore(string candidate, List<string> titles)
        {
            var c = (candidate ?? "").Trim().ToLowerInvariant();
            if (c.Length == 0) return 0;
            int best = 0;
            foreach (var t in titles)
            {
                var s = (t ?? "").Trim().ToLowerInvariant();
                if (s.Length == 0) continue;
                if (c == s) best = Math.Max(best, 100);
                else if (c.Contains(s) || s.Contains(c))
                    best = Math.Max(best, (int)(50.0 * Math.Min(c.Length, s.Length) / Math.Max(c.Length, s.Length)));
            }
            return best;
        }
    }
}
