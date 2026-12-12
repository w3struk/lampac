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
    /// <summary>Collaps через /lite/collaps?rjson: поиск orid, озвучки, проверка серии.</summary>
    public static class Collaps
    {
        public static async Task<string> SearchCollaps(
            string title, int year, TelegramConf conf, HttpClient http, NotifyCache cache, CancellationToken ct = default)
        {
            var cacheKey = $"collaps_search:{title}:{year}";
            var cached = cache.Get<string>(cacheKey);
            if (cached != null) return cached;

            if (string.IsNullOrEmpty(conf.notify.lampac_host)) return null;

            try
            {
                var token = !string.IsNullOrEmpty(conf.notify.lampac_token) ? $"&token={conf.notify.lampac_token}" : "";
                var url = $"{conf.notify.lampac_host}/lite/collaps?rjson=true&title={Uri.EscapeDataString(title)}&year={year}{token}";
                var body = await LampacBridge.GetStringAsync(http, url, ct);
                if (string.IsNullOrEmpty(body) || body == "null") return null;

                var json = JObject.Parse(body);
                var data = json["data"] as JArray;
                if (data == null || data.Count == 0) return null;

                string bestOrid = null;
                int bestScore = -1;
                foreach (var item in data)
                {
                    var itemUrl = item.Value<string>("url") ?? "";
                    var itemTitle = item.Value<string>("title") ?? "";
                    var itemYear = item.Value<int?>("year") ?? 0;
                    var oridMatch = Regex.Match(itemUrl, @"orid=(\d+)");
                    if (!oridMatch.Success) continue;

                    int score = 0;
                    if (itemYear == year) score += 10;
                    else if (Math.Abs(itemYear - year) <= 1) score += 5;
                    if (itemTitle.Equals(title, StringComparison.OrdinalIgnoreCase)) score += 5;
                    if (score > bestScore) { bestScore = score; bestOrid = oridMatch.Groups[1].Value; }
                }

                Console.WriteLine($"[Telegram] SearchCollaps: '{title}' year={year} -> orid={bestOrid}");
                if (!string.IsNullOrEmpty(bestOrid)) cache.Set(cacheKey, bestOrid);
                return bestOrid;
            }
            catch (Exception ex) { Console.WriteLine($"[Telegram] SearchCollaps error: {ex.Message}"); return null; }
        }

        public static async Task<string> SearchCollapsMulti(
            List<string> titles, int year, TelegramConf conf, HttpClient http, NotifyCache cache, CancellationToken ct = default)
        {
            if (titles.Count == 1)
                return await SearchCollaps(titles[0], year, conf, http, cache, ct);

            var tasks = titles.Select(t => SearchCollaps(t, year, conf, http, cache, ct)).ToArray();
            await Task.WhenAll(tasks);

            foreach (var task in tasks)
                if (!string.IsNullOrEmpty(task.Result))
                    return task.Result;

            return null;
        }

        public static async Task<List<VoiceInfo>> GetCollapsVoices(
            string collapsOrid, int season, TelegramConf conf, HttpClient http, NotifyCache cache, CancellationToken ct = default)
        {
            var cacheKey = $"collaps_voices:{collapsOrid}:{season}";
            var cached = cache.Get<List<VoiceInfo>>(cacheKey);
            if (cached != null) return cached;

            var result = new List<VoiceInfo>();
            if (string.IsNullOrEmpty(collapsOrid) || string.IsNullOrEmpty(conf.notify.lampac_host)) return result;

            try
            {
                var token = !string.IsNullOrEmpty(conf.notify.lampac_token) ? $"&token={conf.notify.lampac_token}" : "";
                var url = $"{conf.notify.lampac_host}/lite/collaps?rjson=true&orid={collapsOrid}&s={season}{token}";
                var body = await LampacBridge.GetStringAsync(http, url, ct);
                if (string.IsNullOrEmpty(body) || body == "null") return result;

                var json = JObject.Parse(body);
                var data = json["data"] as JArray;
                if (data == null || data.Count == 0) return result;

                // Берём details из первого эпизода
                var details = data[0]?.Value<string>("details") ?? data[0]?.Value<string>("voice_name") ?? "";
                if (!string.IsNullOrEmpty(details))
                {
                    int id = 1;
                    foreach (var v in details.Split(','))
                    {
                        var name = v.Trim().Trim('"');
                        if (!string.IsNullOrEmpty(name) && name.Length > 1)
                            result.Add(new VoiceInfo { id = id++, name = name, source = "collaps" });
                    }
                }
            }
            catch (Exception ex) { Console.WriteLine($"[Telegram] GetCollapsVoices error: {ex.Message}"); }

            if (result.Count > 0) cache.Set(cacheKey, result);
            return result;
        }

        public static async Task<int> CheckCollapsVoice(
            Subscription sub, TelegramConf conf, HttpClient http, NotifyCache cache, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(conf.notify.lampac_host))
                return sub.last_voice_episode;

            var orid = sub.collaps_orid;
            if (string.IsNullOrEmpty(orid))
            {
                orid = await SearchCollaps(sub.title, 0, conf, http, cache, ct);
                if (!string.IsNullOrEmpty(orid))
                {
                    sub.collaps_orid = orid;
                    Console.WriteLine($"[Telegram] Collaps auto-found orid={orid} for {sub.title}");
                }
                else return sub.last_voice_episode;
            }

            try
            {
                var token = !string.IsNullOrEmpty(conf.notify.lampac_token) ? $"&token={conf.notify.lampac_token}" : "";
                var url = $"{conf.notify.lampac_host}/lite/collaps?rjson=true&orid={orid}&s={sub.last_season}{token}";

                Console.WriteLine($"[Telegram] Collaps check: {sub.title} voice={sub.voice} s={sub.last_season}");

                var body = await LampacBridge.GetStringAsync(http, url, ct);
                if (string.IsNullOrEmpty(body) || body == "null") return sub.last_voice_episode;

                var json = JObject.Parse(body);
                var data = json["data"] as JArray;
                if (data == null) return sub.last_voice_episode;

                int maxEp = 0;
                foreach (var ep in data)
                {
                    var epNum = ep.Value<int?>("e") ?? 0;
                    var details = ep.Value<string>("details") ?? ep.Value<string>("voice_name") ?? "";
                    if (details.Contains(sub.voice, StringComparison.OrdinalIgnoreCase) && epNum > maxEp)
                        maxEp = epNum;
                }

                Console.WriteLine($"[Telegram] Collaps result: {sub.title} voice={sub.voice} episodes={maxEp} (was {sub.last_voice_episode})");
                return maxEp;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Telegram] Collaps check error: {ex.Message}");
                return sub.last_voice_episode;
            }
        }
    }
}
