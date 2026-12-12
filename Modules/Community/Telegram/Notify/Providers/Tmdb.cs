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
    /// <summary>TMDB: эпизоды, still, текущий сезон. Fallback, когда Trakt не настроен или шоу не нашёл.</summary>
    public static class Tmdb
    {
        public static async Task<List<EpisodeInfo>> CheckViaTmdb(
            Subscription sub, TelegramConf conf, HttpClient http, CancellationToken ct = default)
        {
            var result = new List<EpisodeInfo>();
            string apiKey = conf.notify.tmdb_api_key;
            string lang = conf.notify.tmdb_lang;

            var show = JObject.Parse(await http.GetStringAsync($"https://api.themoviedb.org/3/tv/{sub.tmdb_id}?api_key={apiKey}&language={lang}", ct));
            var lastSeason = show.Value<int>("number_of_seasons");
            var showName = show.Value<string>("name") ?? sub.title;
            var season = JObject.Parse(await http.GetStringAsync($"https://api.themoviedb.org/3/tv/{sub.tmdb_id}/season/{lastSeason}?api_key={apiKey}&language={lang}", ct));
            var episodes = season["episodes"] as JArray;
            if (episodes == null) return result;

            foreach (JObject ep in episodes)
            {
                int sNum = ep.Value<int>("season_number"), eNum = ep.Value<int>("episode_number");
                var airDate = ep.Value<string>("air_date");
                if (sNum < sub.last_season || (sNum == sub.last_season && eNum <= sub.last_episode)) continue;
                if (string.IsNullOrEmpty(airDate) || !DateTime.TryParse(airDate, out var airDt) || airDt.Date > DateTime.UtcNow.Date) continue;

                var still = ep.Value<string>("still_path");
                result.Add(new EpisodeInfo
                {
                    show_name = showName,
                    season = sNum,
                    episode = eNum,
                    title = ep.Value<string>("name") ?? "",
                    air_date = airDate,
                    image_url = !string.IsNullOrEmpty(still) ? $"https://image.tmdb.org/t/p/w500{still}" : null
                });
            }
            return result;
        }

        public static async Task<string> GetTmdbStill(
            int tmdbId, int season, int episode, TelegramConf conf, HttpClient http, CancellationToken ct = default)
        {
            try
            {
                var data = JObject.Parse(await http.GetStringAsync(
                    $"https://api.themoviedb.org/3/tv/{tmdbId}/season/{season}/episode/{episode}?api_key={conf.notify.tmdb_api_key}", ct));
                var still = data.Value<string>("still_path");
                return !string.IsNullOrEmpty(still) ? $"https://image.tmdb.org/t/p/w500{still}" : null;
            }
            catch { return null; }
        }

        // Получить полную информацию об эпизоде (название, описание, картинка)
        public static async Task<(string title, string overview, string imageUrl)> GetTmdbEpisodeInfo(
            int tmdbId, int season, int episode, TelegramConf conf, HttpClient http, CancellationToken ct = default)
        {
            string apiKey = conf.notify.tmdb_api_key;
            string lang = conf.notify.tmdb_lang;

            try
            {
                var data = JObject.Parse(await http.GetStringAsync(
                    $"https://api.themoviedb.org/3/tv/{tmdbId}/season/{season}/episode/{episode}?api_key={apiKey}&language={lang}", ct));
                var still = data.Value<string>("still_path");
                var title = data.Value<string>("name") ?? "";
                var overview = data.Value<string>("overview") ?? "";
                var imageUrl = !string.IsNullOrEmpty(still) ? $"https://image.tmdb.org/t/p/w500{still}" : null;

                // Если описание пустое на русском, попробуем английский
                if (string.IsNullOrEmpty(overview))
                {
                    try
                    {
                        var dataEn = JObject.Parse(await http.GetStringAsync(
                            $"https://api.themoviedb.org/3/tv/{tmdbId}/season/{season}/episode/{episode}?api_key={apiKey}&language=en-US", ct));
                        overview = dataEn.Value<string>("overview") ?? "";
                        if (string.IsNullOrEmpty(title)) title = dataEn.Value<string>("name") ?? "";
                    }
                    catch { }
                }

                return (title, overview, imageUrl);
            }
            catch { return ("", "", null); }
        }

        // Определить последний вышедший сезон
        public static async Task<int> GetCurrentSeason(
            int tmdbId, TelegramConf conf, HttpClient http, CancellationToken ct = default)
        {
            string traktClientId = conf.notify.trakt_client_id;

            // Сначала Trakt
            if (!string.IsNullOrEmpty(traktClientId))
            {
                try
                {
                    var searchReq = new HttpRequestMessage(HttpMethod.Get, $"https://api.trakt.tv/search/tmdb/{tmdbId}?type=show");
                    searchReq.Headers.Add("trakt-api-key", traktClientId);
                    searchReq.Headers.Add("trakt-api-version", "2");
                    var searchResp = await http.SendAsync(searchReq, ct);

                    if (searchResp.IsSuccessStatusCode)
                    {
                        var searchData = JArray.Parse(await searchResp.Content.ReadAsStringAsync(ct));
                        if (searchData.Count > 0)
                        {
                            var slug = searchData[0]?["show"]?["ids"]?.Value<string>("slug");
                            if (!string.IsNullOrEmpty(slug))
                            {
                                var sReq = new HttpRequestMessage(HttpMethod.Get, $"https://api.trakt.tv/shows/{slug}/seasons?extended=full");
                                sReq.Headers.Add("trakt-api-key", traktClientId);
                                sReq.Headers.Add("trakt-api-version", "2");
                                var sResp = await http.SendAsync(sReq, ct);

                                if (sResp.IsSuccessStatusCode)
                                {
                                    var seasons = JArray.Parse(await sResp.Content.ReadAsStringAsync(ct));
                                    var lastAired = seasons
                                        .Where(s => s.Value<int>("number") > 0 && s.Value<int>("aired_episodes") > 0)
                                        .OrderByDescending(s => s.Value<int>("number"))
                                        .FirstOrDefault();

                                    if (lastAired != null)
                                    {
                                        var result = lastAired.Value<int>("number");
                                        Console.WriteLine($"[Telegram] Trakt current season for tmdb {tmdbId}: {result} (total seasons: {seasons.Count})");
                                        return result;
                                    }
                                    else
                                    {
                                        Console.WriteLine($"[Telegram] Trakt: no aired seasons found for tmdb {tmdbId}");
                                    }
                                }
                            }
                        }
                    }
                }
                catch (Exception ex) { Console.WriteLine($"[Telegram] GetCurrentSeason Trakt error: {ex.Message}"); }
            }

            // Fallback — TMDB: проверяем каждый сезон на наличие вышедших эпизодов
            try
            {
                Console.WriteLine($"[Telegram] GetCurrentSeason TMDB fallback for {tmdbId}");
                var show = JObject.Parse(await http.GetStringAsync(
                    $"https://api.themoviedb.org/3/tv/{tmdbId}?api_key={conf.notify.tmdb_api_key}&language={conf.notify.tmdb_lang}", ct));

                var tmdbSeasons = show["seasons"] as JArray;
                if (tmdbSeasons != null)
                {
                    // Ищем последний сезон с episode_count > 0 и air_date <= сегодня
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
                    Console.WriteLine($"[Telegram] TMDB current season for {tmdbId}: {bestSeason}");
                    return bestSeason;
                }

                return show.Value<int>("number_of_seasons");
            }
            catch { return 1; }
        }
    }
}
