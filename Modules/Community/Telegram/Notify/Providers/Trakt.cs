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
    /// <summary>Новые серии из Trakt. Если шоу найдено, верим только Trakt, даже когда новых серий 0.</summary>
    public static class Trakt
    {
        public static async Task<(bool found, List<EpisodeInfo> episodes)> CheckViaTrakt(
            Subscription sub, TelegramConf conf, HttpClient http, CancellationToken ct = default)
        {
            var result = new List<EpisodeInfo>();
            string clientId = conf.notify.trakt_client_id;

            var searchReq = new HttpRequestMessage(HttpMethod.Get, $"https://api.trakt.tv/search/tmdb/{sub.tmdb_id}?type=show");
            searchReq.Headers.Add("trakt-api-key", clientId);
            searchReq.Headers.Add("trakt-api-version", "2");
            var searchResp = await http.SendAsync(searchReq, ct);

            Console.WriteLine($"[Telegram] Trakt search tmdb/{sub.tmdb_id}: status={searchResp.StatusCode}");

            if (!searchResp.IsSuccessStatusCode)
            {
                Console.WriteLine($"[Telegram] Trakt search failed: {await searchResp.Content.ReadAsStringAsync(ct)}");
                return (false, result);
            }

            var searchBody = await searchResp.Content.ReadAsStringAsync(ct);
            var searchData = JArray.Parse(searchBody);

            Console.WriteLine($"[Telegram] Trakt search results: {searchData.Count} items");

            if (searchData.Count == 0) return (false, result);

            var showName = searchData[0]?["show"]?.Value<string>("title") ?? sub.title;
            var traktSlug = searchData[0]?["show"]?["ids"]?.Value<string>("slug");
            var traktId = searchData[0]?["show"]?["ids"]?.Value<string>("trakt");
            var showId = traktSlug ?? traktId;

            Console.WriteLine($"[Telegram] Trakt found: {showName}, slug={traktSlug}, id={traktId}, using={showId}");

            if (string.IsNullOrEmpty(showId)) return (false, result);

            // Шоу найдено — с этого момента верим только Trakt
            var seasonsReq = new HttpRequestMessage(HttpMethod.Get, $"https://api.trakt.tv/shows/{showId}/seasons?extended=full");
            seasonsReq.Headers.Add("trakt-api-key", clientId);
            seasonsReq.Headers.Add("trakt-api-version", "2");
            var seasonsResp = await http.SendAsync(seasonsReq, ct);
            if (!seasonsResp.IsSuccessStatusCode) return (true, result); // шоу найдено, но сезоны недоступны — не fallback

            var seasons = JArray.Parse(await seasonsResp.Content.ReadAsStringAsync(ct));
            var seasonsToCheck = seasons
                .Where(s => s.Value<int>("number") >= sub.last_season && s.Value<int>("number") > 0)
                .Where(s => s.Value<int>("aired_episodes") > 0 || s.Value<int>("episode_count") > 0)
                .Select(s => s.Value<int>("number")).OrderBy(n => n).ToList();

            foreach (var seasonNum in seasonsToCheck)
            {
                var epsReq = new HttpRequestMessage(HttpMethod.Get, $"https://api.trakt.tv/shows/{showId}/seasons/{seasonNum}?extended=full");
                epsReq.Headers.Add("trakt-api-key", clientId);
                epsReq.Headers.Add("trakt-api-version", "2");
                var epsResp = await http.SendAsync(epsReq, ct);
                if (!epsResp.IsSuccessStatusCode) continue;

                foreach (JObject ep in JArray.Parse(await epsResp.Content.ReadAsStringAsync(ct)))
                {
                    int sNum = ep.Value<int>("season"), eNum = ep.Value<int>("number");
                    var firstAired = ep.Value<string>("first_aired");
                    if (sNum < sub.last_season || (sNum == sub.last_season && eNum <= sub.last_episode)) continue;
                    if (string.IsNullOrEmpty(firstAired)) continue;
                    if (!DateTime.TryParse(firstAired, null, System.Globalization.DateTimeStyles.RoundtripKind, out var airDt)) continue;
                    if (airDt > DateTime.UtcNow) continue;

                    // Получаем русское описание и картинку из TMDB
                    var (tmdbTitle, tmdbOverview, tmdbImage) = await Tmdb.GetTmdbEpisodeInfo(sub.tmdb_id, sNum, eNum, conf, http, ct);

                    result.Add(new EpisodeInfo
                    {
                        show_name = sub.title, // Русское название из подписки
                        season = sNum,
                        episode = eNum,
                        title = !string.IsNullOrEmpty(tmdbTitle) ? tmdbTitle : (ep.Value<string>("title") ?? ""),
                        air_date = airDt.ToString("yyyy-MM-dd HH:mm UTC"),
                        overview = !string.IsNullOrEmpty(tmdbOverview) ? tmdbOverview : (ep.Value<string>("overview") ?? ""),
                        image_url = tmdbImage
                    });
                }
                await Task.Delay(300);
            }
            return (true, result);
        }
    }
}
