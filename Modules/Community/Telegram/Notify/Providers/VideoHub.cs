using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Shared;
using Telegram.Auth;

namespace Telegram.Notify.Providers
{
    /// <summary>VideoHub (CDNvideohub) по kinopoisk_id: резолв kp_id, озвучки, проверка серии.</summary>
    public static class VideoHub
    {
        // Резолвер tmdb_id -> kinopoisk_id. Порядок: кеш в подписке -> мост Lampac /externalids -> поиск по названию в KP API.
        // Результат кешируется прямо в sub.kp_id, чтобы не дёргать KP API каждый прогон. -1 = резолв не удался (больше не пытаемся).
        public static async Task<int> GetKpId(
            Subscription sub, TelegramConf conf, HttpClient http, HttpClient httpFast, NotifyCache cache, CancellationToken ct = default)
        {
            if (sub.kp_id > 0) return sub.kp_id;
            if (sub.kp_id == -1) return 0; // ранее не нашли — не долбим API повторно

            // 1) Мост Lampac /externalids (бесплатно, без квоты KP API)
            string imdbId = null;
            if (!string.IsNullOrEmpty(conf.notify.lampac_host))
            {
                try
                {
                    var token = !string.IsNullOrEmpty(conf.notify.lampac_token) ? $"&token={conf.notify.lampac_token}" : "";
                    // serial=1 — сериал: без него мост ищет фильм с тем же tmdb id.
                    var url = $"{conf.notify.lampac_host}/externalids?id={sub.tmdb_id}&serial=1{token}";

                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    // Мост закрыт accsdb; заголовок уходит только на локальный хост.
                    LocalAuth.AddPassword(request, conf.notify.lampac_host);

                    using var response = await httpFast.SendAsync(request, ct);
                    var body = await response.Content.ReadAsStringAsync(ct);

                    if (!string.IsNullOrEmpty(body) && body != "null" && !body.Contains("\"accsdb\":true", StringComparison.Ordinal))
                    {
                        var j = JObject.Parse(body);
                        var kpStr = j.Value<string>("kinopoisk_id");
                        imdbId = j.Value<string>("imdb_id");
                        if (int.TryParse(kpStr, out var kp) && kp > 0)
                        {
                            sub.kp_id = kp;
                            Console.WriteLine($"[Telegram] KP resolved via externalids: {sub.title} -> kp={kp}");
                            return kp;
                        }
                    }
                    else
                    {
                        Console.WriteLine($"[Telegram] externalids denied or empty: {sub.title}");
                    }
                }
                catch (Exception ex) { Console.WriteLine($"[Telegram] externalids error: {ex.Message}"); }
            }

            // 2) Поиск по названию через kinopoiskapiunofficial.tech (нужен ключ kp_api_key)
            if (!string.IsNullOrEmpty(conf.notify.kp_api_key))
            {
                int year = 0;
                string originalTitle = null;
                try
                {
                    var show = JObject.Parse(await http.GetStringAsync(
                        $"https://api.themoviedb.org/3/tv/{sub.tmdb_id}?api_key={conf.notify.tmdb_api_key}&language={conf.notify.tmdb_lang}", ct));
                    originalTitle = show.Value<string>("original_name");
                    var firstAir = show.Value<string>("first_air_date") ?? "";
                    if (firstAir.Length >= 4) int.TryParse(firstAir.Substring(0, 4), out year);
                }
                catch (Exception ex) { Console.WriteLine($"[Telegram] GetKpId TMDB info error: {ex.Message}"); }

                var kp = await SearchKpByTitle(sub.title, year, originalTitle, conf, httpFast, cache, ct);
                if (kp > 0)
                {
                    sub.kp_id = kp;
                    Console.WriteLine($"[Telegram] KP resolved via search: {sub.title} -> kp={kp}");
                    return kp;
                }
            }

            sub.kp_id = -1; // пометка «не нашли», чтобы не пытаться каждый раз
            Console.WriteLine($"[Telegram] KP NOT resolved: {sub.title} (tmdb={sub.tmdb_id})");
            return 0;
        }

        // Нормализация названия для сравнения: убирает апострофы (обычные и типографские),
        // приводит дефисы/двоеточия/точки к пробелам, схлопывает пробелы, lower-case.
        static string NormTitle(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = Regex.Replace(s, @"[\u2018\u2019\u02BC'`]", "");
            s = Regex.Replace(s, @"[-\u2013\u2014:.,]", " ");
            s = Regex.Replace(s, @"\s+", " ").Trim().ToLowerInvariant();
            return s;
        }

        // Поиск kinopoisk_id по названию. Сопоставление нормализованное ('97 vs '97, регистр).
        // Приоритет: имя+TV_SERIES+год -> имя+TV_SERIES -> 0. Мусорный fallback (первый попавшийся) убран:
        // лучше пропустить VideoHub, чем взять чужой фильм.
        public static async Task<int> SearchKpByTitle(
            string title, int year, string originalTitle, TelegramConf conf, HttpClient httpFast, NotifyCache cache, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(conf.notify.kp_api_key) || string.IsNullOrEmpty(title)) return 0;

            var cacheKey = $"kp_search:{title}:{originalTitle}:{year}";
            var cached = cache.Get<string>(cacheKey);
            if (cached != null) return int.TryParse(cached, out var c) ? c : 0;

            var queries = new List<string> { title };
            if (!string.IsNullOrEmpty(originalTitle) && !originalTitle.Equals(title, StringComparison.OrdinalIgnoreCase))
                queries.Add(originalTitle);

            var wantRu = NormTitle(title);
            var wantEn = NormTitle(originalTitle);

            try
            {
                int exactSeriesYear = 0, exactSeries = 0, exactAny = 0;

                foreach (var q in queries)
                {
                    var url = $"https://kinopoiskapiunofficial.tech/api/v2.1/films/search-by-keyword?keyword={Uri.EscapeDataString(q)}";
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Add("X-API-KEY", conf.notify.kp_api_key);
                    req.Headers.Add("accept", "application/json");

                    var resp = await httpFast.SendAsync(req, ct);
                    var body = await resp.Content.ReadAsStringAsync(ct);
                    if (string.IsNullOrEmpty(body)) continue;

                    var films = JObject.Parse(body)["films"] as JArray;
                    if (films == null) continue;

                    foreach (var f in films)
                    {
                        var id = f.Value<int?>("filmId") ?? 0;
                        if (id <= 0) continue;
                        var nRu = NormTitle(f.Value<string>("nameRu"));
                        var nEn = NormTitle(f.Value<string>("nameEn"));
                        int.TryParse(f.Value<string>("year"), out var fy);
                        bool isSeries = (f.Value<string>("type") ?? "") == "TV_SERIES";

                        bool nameMatch =
                            (wantRu.Length > 0 && (nRu == wantRu || (nRu.Length > 3 && wantRu.Length > 3 && (nRu.Contains(wantRu) || wantRu.Contains(nRu))))) ||
                            (wantEn.Length > 0 && (nEn == wantEn || (nEn.Length > 3 && wantEn.Length > 3 && (nEn.Contains(wantEn) || wantEn.Contains(nEn)))));

                        if (!nameMatch) continue;

                        if (isSeries && year > 0 && fy == year && exactSeriesYear == 0) exactSeriesYear = id;
                        if (isSeries && exactSeries == 0) exactSeries = id;
                        if (exactAny == 0) exactAny = id;
                    }

                    if (exactSeriesYear != 0) break;
                }

                int result = exactSeriesYear != 0 ? exactSeriesYear
                           : exactSeries != 0 ? exactSeries
                           : exactAny; // 0, если имя нигде не совпало → VideoHub пропустится

                Console.WriteLine($"[Telegram] SearchKpByTitle: '{title}' (orig='{originalTitle}') year={year} -> kp={result}");
                cache.Set(cacheKey, result.ToString());
                return result;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Telegram] SearchKpByTitle error: {ex.Message}");
                return 0;
            }
        }

        // Список озвучек VideoHub для сезона (для меню плагина). Возвращает VoiceInfo с source="videohub".
        public static async Task<List<VoiceInfo>> GetVideoHubVoices(
            int kpId, int season, TelegramConf conf, HttpClient httpFast, NotifyCache cache, CancellationToken ct = default)
        {
            var result = new List<VoiceInfo>();
            if (kpId <= 0 || string.IsNullOrEmpty(conf.notify.lampac_host)) return result;

            var cacheKey = $"vhub_voices:{kpId}:{season}";
            var cached = cache.Get<List<VoiceInfo>>(cacheKey);
            if (cached != null) return cached;

            try
            {
                var token = !string.IsNullOrEmpty(conf.notify.lampac_token) ? $"&token={conf.notify.lampac_token}" : "";
                var url = $"{conf.notify.lampac_host}/lite/cdnvideohub?rjson=true&kinopoisk_id={kpId}&s={season}{token}";
                var body = await LampacBridge.GetStringAsync(httpFast, url, ct);
                if (string.IsNullOrEmpty(body) || body == "null") return result;

                var json = JObject.Parse(body);
                var voices = json["voice"] as JArray;
                if (voices != null)
                    foreach (var v in voices)
                    {
                        var name = v.Value<string>("name");
                        if (!string.IsNullOrEmpty(name))
                            result.Add(new VoiceInfo { id = 0, name = name, source = "videohub" });
                    }

                cache.Set(cacheKey, result);
            }
            catch (Exception ex) { Console.WriteLine($"[Telegram] GetVideoHubVoices error: {ex.Message}"); }

            return result;
        }

        // Проверка максимального вышедшего эпизода в нужной озвучке через VideoHub.
        public static async Task<int> CheckVideoHubVoice(
            Subscription sub, TelegramConf conf, HttpClient http, HttpClient httpFast, NotifyCache cache, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(conf.notify.lampac_host)) return sub.last_voice_episode;

            int kpId = await GetKpId(sub, conf, http, httpFast, cache, ct);
            if (kpId <= 0) return sub.last_voice_episode;

            try
            {
                var token = !string.IsNullOrEmpty(conf.notify.lampac_token) ? $"&token={conf.notify.lampac_token}" : "";
                // t = имя озвучки, обязательно URL-кодировать (кириллица иначе даёт HTTP 400)
                var tParam = !string.IsNullOrEmpty(sub.voice) ? $"&t={Uri.EscapeDataString(sub.voice)}" : "";
                var url = $"{conf.notify.lampac_host}/lite/cdnvideohub?rjson=true&kinopoisk_id={kpId}&s={sub.last_season}{tParam}{token}";

                Console.WriteLine($"[Telegram] VideoHub check: {sub.title} voice={sub.voice} kp={kpId} s={sub.last_season}");

                var body = await LampacBridge.GetStringAsync(httpFast, url, ct);
                if (string.IsNullOrEmpty(body) || body == "null") return sub.last_voice_episode;

                var json = JObject.Parse(body);
                var data = json["data"] as JArray;
                if (data == null) return sub.last_voice_episode;

                int maxEp = 0;
                foreach (var ep in data)
                {
                    var epNum = ep.Value<int?>("e") ?? 0;
                    if (epNum > maxEp) maxEp = epNum;
                }

                Console.WriteLine($"[Telegram] VideoHub result: {sub.title} voice={sub.voice} episodes={maxEp} (was {sub.last_voice_episode})");
                return maxEp;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Telegram] VideoHub check error: {ex.Message}");
                return sub.last_voice_episode;
            }
        }
    }
}
