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
    /// <summary>RedHeadSound через /lite/redheadsound?rjson: озвучки и проверка серии.</summary>
    public static class Rhs
    {
        public static async Task<List<VoiceInfo>> GetRHSVoices(
            string title, int year, int season, TelegramConf conf, HttpClient http, NotifyCache cache, CancellationToken ct = default)
        {
            var cacheKey = $"rhs_voices:{title}:{year}:{season}";
            var cached = cache.Get<List<VoiceInfo>>(cacheKey);
            if (cached != null) return cached;

            var result = new List<VoiceInfo>();
            if (string.IsNullOrEmpty(conf.notify.lampac_host)) return result;

            try
            {
                var token = !string.IsNullOrEmpty(conf.notify.lampac_token) ? $"&token={conf.notify.lampac_token}" : "";
                var url = $"{conf.notify.lampac_host}/lite/redheadsound?rjson=true&title={Uri.EscapeDataString(title)}&year={year}&s={season}{token}";
                var body = await LampacBridge.GetStringAsync(http, url, ct);
                if (string.IsNullOrEmpty(body) || body == "null") return result;

                var json = JObject.Parse(body);
                var voices = json["voice"] as JArray;
                if (voices != null)
                    foreach (var v in voices)
                    {
                        var name = v.Value<string>("name") ?? "";
                        if (string.IsNullOrEmpty(name)) continue;

                        int tid = 0;
                        var vUrl = v.Value<string>("url") ?? "";
                        var tm = Regex.Match(vUrl, @"t=(\d+)");
                        if (tm.Success) int.TryParse(tm.Groups[1].Value, out tid);
                        result.Add(new VoiceInfo { id = tid, name = name, source = "rhs" });
                    }

                Console.WriteLine($"[Telegram] GetRHSVoices: '{title}' s{season} -> {result.Count} voices");
            }
            catch (Exception ex) { Console.WriteLine($"[Telegram] GetRHSVoices error: {ex.Message}"); }

            if (result.Count > 0) cache.Set(cacheKey, result);
            return result;
        }

        public static async Task<List<VoiceInfo>> SearchRHSMulti(
            List<string> titles, int year, int season, TelegramConf conf, HttpClient http, NotifyCache cache, CancellationToken ct = default)
        {
            if (titles.Count == 1)
                return await GetRHSVoices(titles[0], year, season, conf, http, cache, ct);

            var tasks = titles.Select(t => GetRHSVoices(t, year, season, conf, http, cache, ct)).ToArray();
            await Task.WhenAll(tasks);

            foreach (var task in tasks)
                if (task.Result.Count > 0)
                    return task.Result;

            return new List<VoiceInfo>();
        }

        public static async Task<int> CheckRHSVoice(
            Subscription sub, TelegramConf conf, HttpClient http, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(sub.voice) || string.IsNullOrEmpty(conf.notify.lampac_host))
                return sub.last_voice_episode;

            try
            {
                var token = !string.IsNullOrEmpty(conf.notify.lampac_token) ? $"&token={conf.notify.lampac_token}" : "";
                var voiceUrl = $"{conf.notify.lampac_host}/lite/redheadsound?rjson=true&title={Uri.EscapeDataString(sub.title)}&year=0&s={sub.last_season}{token}";

                Console.WriteLine($"[Telegram] RHS check: {sub.title} voice={sub.voice} s={sub.last_season}");

                var voiceBody = await LampacBridge.GetStringAsync(http, voiceUrl, ct);
                if (string.IsNullOrEmpty(voiceBody) || voiceBody == "null") return sub.last_voice_episode;

                var voiceJson = JObject.Parse(voiceBody);

                // Ищем озвучку по имени → получаем правильный t=
                int rhsVoiceId = 0;
                var voices = voiceJson["voice"] as JArray;
                if (voices != null)
                    foreach (var v in voices)
                    {
                        var vName = v.Value<string>("name") ?? "";
                        if (vName.Equals(sub.voice, StringComparison.OrdinalIgnoreCase))
                        {
                            var vUrl = v.Value<string>("url") ?? "";
                            var tm = Regex.Match(vUrl, @"t=(\d+)");
                            if (tm.Success) int.TryParse(tm.Groups[1].Value, out rhsVoiceId);
                            break;
                        }
                    }

                if (rhsVoiceId == 0)
                {
                    // Озвучка не найдена по имени — пробуем по details в эпизодах
                    var data0 = voiceJson["data"] as JArray;
                    if (data0 != null)
                    {
                        int maxEp = 0;
                        foreach (var ep in data0)
                        {
                            var details = ep.Value<string>("details") ?? ep.Value<string>("voice_name") ?? "";
                            var e = ep.Value<int?>("e") ?? 0;
                            if (details.Contains(sub.voice, StringComparison.OrdinalIgnoreCase) && e > maxEp)
                                maxEp = e;
                        }
                        if (maxEp > 0)
                        {
                            Console.WriteLine($"[Telegram] RHS result (details): {sub.title} voice={sub.voice} episodes={maxEp} (was {sub.last_voice_episode})");
                            return maxEp;
                        }
                    }
                    return sub.last_voice_episode;
                }

                // Запрос с правильным t=
                var url = $"{conf.notify.lampac_host}/lite/redheadsound?rjson=true&title={Uri.EscapeDataString(sub.title)}&year=0&s={sub.last_season}&t={rhsVoiceId}{token}";
                var body = await LampacBridge.GetStringAsync(http, url, ct);
                if (string.IsNullOrEmpty(body) || body == "null") return sub.last_voice_episode;

                var json = JObject.Parse(body);
                var data = json["data"] as JArray;
                if (data == null) return sub.last_voice_episode;

                int max = 0;
                foreach (var ep in data)
                {
                    var e = ep.Value<int?>("e") ?? 0;
                    if (e > max) max = e;
                }

                Console.WriteLine($"[Telegram] RHS result: {sub.title} voice={sub.voice} t={rhsVoiceId} episodes={max} (was {sub.last_voice_episode})");
                return max;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Telegram] RHS check error: {ex.Message}");
                return sub.last_voice_episode;
            }
        }
    }
}
