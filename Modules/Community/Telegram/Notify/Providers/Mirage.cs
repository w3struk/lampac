using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Telegram.Auth;

namespace Telegram.Notify.Providers
{
    /// <summary>Mirage через /lite/mirage*: поиск, озвучки, проверка максимальной серии.</summary>
    public static class Mirage
    {
        public static async Task<int> CheckMirageVoice(
            Subscription sub, TelegramConf conf, HttpClient http, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(sub.mirage_orid) || string.IsNullOrEmpty(conf.notify.lampac_host))
                return sub.last_voice_episode;

            try
            {
                var token = !string.IsNullOrEmpty(conf.notify.lampac_token) ? $"&token={conf.notify.lampac_token}" : "";
                var url = $"{conf.notify.lampac_host}/lite/mirage?rjson=true&s={sub.last_season}&t={sub.mirage_voice_id}&orid={sub.mirage_orid}{token}";

                Console.WriteLine($"[Telegram] Mirage check: {sub.title} voice={sub.voice} s={sub.last_season} t={sub.mirage_voice_id}");

                var body = await LampacBridge.GetStringAsync(http, url, ct);
                if (string.IsNullOrEmpty(body) || body == "null") return sub.last_voice_episode;

                int maxEp = 0;
                try
                {
                    var json = JObject.Parse(body);
                    var data = json["data"] as JArray;
                    if (data != null)
                        foreach (var ep in data)
                        {
                            var e = ep.Value<int?>("e") ?? 0;
                            if (e > maxEp) maxEp = e;
                        }
                }
                catch
                {
                    // Fallback HTML парсинг
                    var matches = Regex.Matches(body, @"e=""(\d+)""");
                    foreach (Match m in matches)
                        if (int.TryParse(m.Groups[1].Value, out var ep) && ep > maxEp) maxEp = ep;
                }

                Console.WriteLine($"[Telegram] Mirage result: {sub.title} voice={sub.voice} episodes={maxEp} (was {sub.last_voice_episode})");
                return maxEp;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Telegram] Mirage error: {ex.Message}");
                return sub.last_voice_episode;
            }
        }

        public static async Task<List<VoiceInfo>> GetMirageVoices(
            string orid, int season, TelegramConf conf, HttpClient http, NotifyCache cache, CancellationToken ct = default)
        {
            var cacheKey = $"mirage_voices:{orid}:{season}";
            var cached = cache.Get<List<VoiceInfo>>(cacheKey);
            if (cached != null) return cached;

            var result = new List<VoiceInfo>();
            if (string.IsNullOrEmpty(orid) || string.IsNullOrEmpty(conf.notify.lampac_host)) return result;

            try
            {
                var token = !string.IsNullOrEmpty(conf.notify.lampac_token) ? $"&token={conf.notify.lampac_token}" : "";
                var url = $"{conf.notify.lampac_host}/lite/mirage?rjson=true&s={season}&orid={orid}{token}";
                var body = await LampacBridge.GetStringAsync(http, url, ct);
                if (string.IsNullOrEmpty(body) || body == "null") return result;

                try
                {
                    var json = JObject.Parse(body);
                    var voices = json["voice"] as JArray;
                    if (voices != null)
                        foreach (var v in voices)
                        {
                            var name = v.Value<string>("name") ?? "";
                            if (!string.IsNullOrEmpty(name))
                            {
                                int tid = 0;
                                var vUrl = v.Value<string>("url") ?? "";
                                var tm = Regex.Match(vUrl, @"t=(\d+)");
                                if (tm.Success) int.TryParse(tm.Groups[1].Value, out tid);
                                result.Add(new VoiceInfo { id = tid, name = name, source = "mirage" });
                            }
                        }
                }
                catch
                {
                    // Fallback HTML
                    var matches = Regex.Matches(body, @"t=(\d+)&[^""]*""[^>]*>([^<]+)</div>");
                    foreach (Match m in matches)
                        if (int.TryParse(m.Groups[1].Value, out var tid))
                            result.Add(new VoiceInfo { id = tid, name = m.Groups[2].Value.Trim(), source = "mirage" });
                }
            }
            catch (Exception ex) { Console.WriteLine($"[Telegram] GetMirageVoices error: {ex.Message}"); }

            if (result.Count > 0) cache.Set(cacheKey, result);
            return result;
        }

        public static async Task<List<MirageSearchResult>> SearchMirage(
            string title, int year, TelegramConf conf, HttpClient http, NotifyCache cache, CancellationToken ct = default)
        {
            var cacheKey = $"mirage_search:{title}:{year}";
            var cached = cache.Get<List<MirageSearchResult>>(cacheKey);
            if (cached != null) return cached;

            var result = new List<MirageSearchResult>();
            if (string.IsNullOrEmpty(conf.notify.lampac_host)) return result;

            try
            {
                var token = !string.IsNullOrEmpty(conf.notify.lampac_token) ? $"&token={conf.notify.lampac_token}" : "";

                // Помощник: запрос с проглатыванием 503/500/ошибок (возвращает null вместо исключения)
                async Task<string> TryGet(string u)
                {
                    try { return await LampacBridge.GetStringAsync(http, u, ct); }
                    catch { return null; }
                }

                var url = $"{conf.notify.lampac_host}/lite/mirage-search?rjson=true&title={Uri.EscapeDataString(title)}&year={year}{token}";
                var body = await TryGet(url);

                if (string.IsNullOrEmpty(body) || body == "null")
                {
                    // Fallback 1: без rjson
                    url = $"{conf.notify.lampac_host}/lite/mirage-search?title={Uri.EscapeDataString(title)}&year={year}{token}";
                    body = await TryGet(url);
                }

                if (string.IsNullOrEmpty(body) || body == "null")
                {
                    // Fallback 2: очищенное название. Mirage отдаёт 503 на цифрах/апострофах/дефисах в запросе.
                    // "Люди Икс '97" -> "Люди Икс"; "Уидоус-Бэй" -> "Уидоус Бэй"
                    var simple = Regex.Replace(title, @"[\u2018\u2019\u02BC'`]", "");
                    simple = Regex.Replace(simple, @"[-\u2013\u2014]", " ");
                    simple = Regex.Replace(simple, @"\d+", "");
                    simple = Regex.Replace(simple, @"\s+", " ").Trim();
                    if (simple.Length >= 3 && !simple.Equals(title, StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine($"[Telegram] Mirage fallback simplified: '{title}' -> '{simple}'");
                        url = $"{conf.notify.lampac_host}/lite/mirage-search?rjson=true&title={Uri.EscapeDataString(simple)}&year={year}{token}";
                        body = await TryGet(url);
                    }
                }

                if (string.IsNullOrEmpty(body) || body == "null") return result;

                // Попробовать JSON
                try
                {
                    var json = JObject.Parse(body);
                    var data = json["data"] as JArray;
                    if (data != null)
                        foreach (var item in data)
                        {
                            var itemUrl = item.Value<string>("url") ?? "";
                            var itemTitle = item.Value<string>("title") ?? "";
                            var itemYear = item.Value<int?>("year") ?? 0;
                            var oridMatch = Regex.Match(itemUrl, @"orid=([a-f0-9]+)");
                            if (oridMatch.Success)
                                result.Add(new MirageSearchResult { orid = oridMatch.Groups[1].Value, title = itemTitle, year = itemYear });
                        }
                }
                catch
                {
                    // Fallback HTML
                    var matches = Regex.Matches(body, @"data-json='(\{[^']+\})'");
                    foreach (Match m in matches)
                        try
                        {
                            var jj = JObject.Parse(m.Groups[1].Value.Replace("&amp;", "&"));
                            var itemUrl = jj.Value<string>("url") ?? "";
                            var itemTitle = jj.Value<string>("title") ?? "";
                            var itemYear = jj.Value<int?>("year") ?? 0;
                            var oridMatch = Regex.Match(itemUrl, @"orid=([a-f0-9]+)");
                            if (oridMatch.Success)
                                result.Add(new MirageSearchResult { orid = oridMatch.Groups[1].Value, title = itemTitle, year = itemYear });
                        }
                        catch { }
                }

                // Сортировка по точности
                if (result.Count > 1)
                {
                    var searchTitle = title.Trim().ToLowerInvariant();
                    result = result.OrderByDescending(r =>
                    {
                        int score = 0;
                        var it = (r.title ?? "").Trim().ToLowerInvariant();
                        if (it == searchTitle) score += 100;
                        else if (it.Length > 0 && searchTitle.Length > 0 && (it.Contains(searchTitle) || searchTitle.Contains(it)))
                            score += (int)(50.0 * Math.Min(it.Length, searchTitle.Length) / Math.Max(it.Length, searchTitle.Length));
                        if (year > 0 && r.year == year) score += 20;
                        else if (year > 0 && Math.Abs(r.year - year) <= 1) score += 10;
                        return score;
                    }).ToList();
                }

                Console.WriteLine($"[Telegram] SearchMirage: '{title}' year={year} -> {result.Count} results, best: {result.FirstOrDefault()?.title} ({result.FirstOrDefault()?.year})");
            }
            catch (Exception ex) { Console.WriteLine($"[Telegram] SearchMirage error: {ex.Message}"); }

            if (result.Count > 0) cache.Set(cacheKey, result);
            return result;
        }

        // Параллельный поиск по нескольким названиям — все сразу, берём лучший
        public static async Task<(string orid, string title)> SearchMirageMulti(
            List<string> titles, int year, TelegramConf conf, HttpClient http, NotifyCache cache, CancellationToken ct = default)
        {
            var tasks = titles.Select(t => SearchMirage(t, year, conf, http, cache, ct)).ToArray();
            await Task.WhenAll(tasks);

            // Собираем ВСЕХ кандидатов со всех названий (без дублей по orid)
            var all = new List<MirageSearchResult>();
            var seen = new HashSet<string>();
            foreach (var task in tasks)
                foreach (var r in task.Result)
                    if (!string.IsNullOrEmpty(r.orid) && seen.Add(r.orid))
                        all.Add(r);

            if (all.Count == 0) return (null, null);

            // Приоритет 1: точное совпадение года (главный критерий — локализованные названия часто расходятся)
            if (year > 0)
            {
                var byYear = all.Where(r => r.year == year).ToList();
                if (byYear.Count > 0)
                {
                    // среди совпавших по году — предпочесть совпадение названия с любым из искомых
                    var best = byYear.OrderByDescending(r => VoiceSearch.TitleScore(r.title, titles)).First();
                    Console.WriteLine($"[Telegram] SearchMirageMulti: matched by year={year} -> {best.title} orid={best.orid}");
                    return (best.orid, best.title);
                }
            }

            // Приоритет 2: года нет или не совпал — берём лучшего по названию
            var fallback = all.OrderByDescending(r => VoiceSearch.TitleScore(r.title, titles)).First();
            return (fallback.orid, fallback.title);
        }
    }
}
