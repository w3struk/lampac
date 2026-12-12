using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Telegram.Auth;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Notify.Providers;

namespace Telegram.Notify
{
    /// <summary>
    /// Проверка подписок: новые серии через Trakt/TMDB и новые серии в озвучке через
    /// Mirage/Collaps/RHS/VideoHub. Состояние — явные поля, а не статики модуля.
    /// </summary>
    public sealed class NotifyChecker : IDisposable
    {
        readonly TelegramConf _conf;
        readonly NotifyStore _store;
        readonly ITelegramBotClient _bot;
        readonly HttpClient _http;
        readonly HttpClient _httpFast;
        readonly NotifyCache _cache;
        readonly bool _ownsClients;

        public NotifyChecker(TelegramConf conf, NotifyStore store, ITelegramBotClient bot)
        {
            _conf = conf;
            _store = store;
            _bot = bot;

            (_http, _httpFast) = CreateClients();
            _cache = new NotifyCache();
            _ownsClients = true;
        }

        /// <summary>Общие клиенты и кэш <see cref="NotifyRuntime"/>: чекер их не освобождает.</summary>
        public NotifyChecker(TelegramConf conf, NotifyStore store, ITelegramBotClient bot,
                             HttpClient http, HttpClient httpFast, NotifyCache cache)
        {
            _conf = conf;
            _store = store;
            _bot = bot;
            _http = http;
            _httpFast = httpFast;
            _cache = cache;
        }

        /// <summary>
        /// Клиенты провайдеров с прежними настройками: 30 с для TMDB/Trakt, 8 с для балансеров.
        /// Владелец — вызывающий.
        /// </summary>
        public static (HttpClient http, HttpClient httpFast) CreateClients() =>
            (CreateHttpClient(30), CreateHttpClient(8));

        static HttpClient CreateHttpClient(int timeoutSeconds)
        {
            var client = new HttpClient();
            client.DefaultRequestHeaders.Add("User-Agent", "LampaNotifications/1.0");
            client.DefaultRequestHeaders.Add("Accept", "application/json");
            client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
            return client;
        }

        /// <summary>
        /// Прогон таймера и команды /check. Хранилище, кэш и клиенты — общие
        /// (<see cref="NotifyRuntime"/>), поэтому изменения подписок сразу видны
        /// контроллеру и боту.
        /// </summary>
        static int _running;

        /// <summary>Один прогон на процесс: таймер и `/check` не должны отправлять
        /// уведомление по одной серии дважды.</summary>
        public static async Task CheckAll(long? onlyChatId, CancellationToken ct)
        {
            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            {
                if (onlyChatId.HasValue && TelegramBotHost.Bot is { } busyBot)
                {
                    try { await busyBot.SendMessage(onlyChatId.Value, "Проверка уже идёт, дождитесь результата.", cancellationToken: ct); }
                    catch { }
                }
                return;
            }

            try
            {
                using var checker = new NotifyChecker(ModInit.conf, NotifyRuntime.Store, TelegramBotHost.Bot,
                    NotifyRuntime.Http, NotifyRuntime.HttpFast, NotifyRuntime.Cache);
                await checker.RunAsync(onlyChatId, ct);
            }
            finally
            {
                Interlocked.Exchange(ref _running, 0);
            }
        }

        public async Task RunAsync(long? onlyChatId, CancellationToken ct)
        {
            Console.WriteLine($"[Telegram] CheckAll started, onlyChatId={onlyChatId}");

            if (_bot == null)
            {
                Console.WriteLine("[Telegram] CheckAll skipped: бот не запущен");
                return;
            }

            var allSubs = _store.All().ToList();
            if (onlyChatId.HasValue) allSubs = allSubs.Where(s => s.chat_id == onlyChatId.Value).ToList();

            int notified = 0;

            foreach (var sub in allSubs.Where(s => s.media_type == "tv" && s.chat_id >= 0))
            {
                if (ct.IsCancellationRequested) break;

                try
                {
                    bool hasVoice = !string.IsNullOrEmpty(sub.voice);
                    bool hasMirage = !string.IsNullOrEmpty(sub.mirage_orid);
                    bool hasCollaps = !string.IsNullOrEmpty(sub.collaps_orid);

                    // 1. Проверить новые серии (Trakt/TMDB)
                    var prevSeason = sub.last_season;
                    var newEpisodes = await CheckNewEpisodes(sub, ct);
                    foreach (var ep in newEpisodes)
                    {
                        if (!hasVoice)
                        {
                            await SendEpisodeNotification(sub, ep, ct);
                            notified++;
                        }
                        sub.last_season = ep.season;
                        sub.last_episode = ep.episode;
                    }

                    // Если сезон сменился — обнуляем счётчик озвучек
                    if (sub.last_season > prevSeason && sub.last_voice_episode > 0)
                    {
                        Console.WriteLine($"[Telegram] Season changed {prevSeason}→{sub.last_season} for {sub.title}, resetting voice episode {sub.last_voice_episode}→0");
                        sub.last_voice_episode = 0;
                    }

                    // 2. Проверить озвучки — все источники параллельно
                    if (hasVoice)
                    {
                        int voiceEps = sub.last_voice_episode;

                        var voiceTasks = new List<Task<int>>();
                        if (hasMirage) voiceTasks.Add(Mirage.CheckMirageVoice(sub, _conf, _httpFast, ct));
                        voiceTasks.Add(Collaps.CheckCollapsVoice(sub, _conf, _httpFast, _cache, ct));
                        voiceTasks.Add(Rhs.CheckRHSVoice(sub, _conf, _httpFast, ct));
                        voiceTasks.Add(VideoHub.CheckVideoHubVoice(sub, _conf, _http, _httpFast, _cache, ct));

                        await Task.WhenAll(voiceTasks);

                        foreach (var task in voiceTasks)
                            if (task.Result > voiceEps)
                                voiceEps = task.Result;

                        if (voiceEps > sub.last_voice_episode)
                        {
                            int fromEp = sub.last_voice_episode + 1;
                            int toEp = voiceEps;

                            for (int e = fromEp; e <= toEp; e++)
                            {
                                var (epTitle, epOverview, imgUrl) = await Tmdb.GetTmdbEpisodeInfo(sub.tmdb_id, sub.last_season, e, _conf, _http, ct);

                                var msg = $"🎬 *{EscapeMd(sub.title)}*\n🎙 {EscapeMd(sub.voice)}\n📺 S{sub.last_season:D2}E{e:D2}";
                                if (!string.IsNullOrEmpty(epTitle)) msg += $" — _{EscapeMd(epTitle)}_";
                                if (!string.IsNullOrEmpty(epOverview))
                                {
                                    var desc = epOverview.Length > 300 ? epOverview.Substring(0, 300) + "..." : epOverview;
                                    msg += $"\n\n{EscapeMd(desc)}";
                                }

                                try
                                {
                                    if (!string.IsNullOrEmpty(imgUrl))
                                        await _bot.SendPhoto(sub.chat_id, InputFile.FromUri(imgUrl), caption: msg, parseMode: ParseMode.Markdown, cancellationToken: ct);
                                    else
                                        await _bot.SendMessage(sub.chat_id, msg, parseMode: ParseMode.Markdown, cancellationToken: ct);
                                    notified++;
                                }
                                catch (Exception ex) { Console.WriteLine($"[Telegram] Send voice error: {ex.Message}"); }
                            }

                            sub.last_voice_episode = voiceEps;
                            Console.WriteLine($"[Telegram] Voice update: {sub.title} {sub.voice} now E{voiceEps}");
                        }
                    }

                    await Task.Delay(500);
                }
                catch (Exception ex) { Console.WriteLine($"[Telegram] Check error {sub.tmdb_id}: {ex.Message}"); }
            }

            _store.Save();
            Console.WriteLine($"[Telegram] CheckAll done, notified={notified}");

            if (onlyChatId.HasValue)
                await _bot.SendMessage(onlyChatId.Value, notified > 0 ? $"✅ Уведомлений: {notified}" : "Новых серий/озвучек не найдено.", cancellationToken: ct);
        }

        public async Task<List<EpisodeInfo>> CheckNewEpisodes(Subscription sub, CancellationToken ct)
        {
            bool useTrakt = !string.IsNullOrEmpty(_conf.notify.trakt_client_id);
            if (useTrakt)
            {
                try
                {
                    var (found, episodes) = await Trakt.CheckViaTrakt(sub, _conf, _http, ct);
                    if (found)
                        return episodes; // Trakt нашёл шоу — верим только ему, даже если 0 новых серий

                    // Trakt не нашёл шоу — fallback на TMDB
                    Console.WriteLine($"[Telegram] Trakt: show {sub.tmdb_id} not found, using TMDB");
                    return await Tmdb.CheckViaTmdb(sub, _conf, _http, ct);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Telegram] Trakt error for {sub.tmdb_id}: {ex.Message}, using TMDB");
                    try { return await Tmdb.CheckViaTmdb(sub, _conf, _http, ct); } catch { }
                    return new List<EpisodeInfo>();
                }
            }

            try { return await Tmdb.CheckViaTmdb(sub, _conf, _http, ct); }
            catch { return new List<EpisodeInfo>(); }
        }

        public async Task SendEpisodeNotification(Subscription sub, EpisodeInfo ep, CancellationToken ct)
        {
            if (sub.chat_id < 0)
                return;

            var voice = string.IsNullOrEmpty(sub.voice) ? "" : $"\n🎙 {EscapeMd(sub.voice)}";
            var message = $"🎬 *{EscapeMd(ep.show_name)}*\n📺 S{ep.season:D2}E{ep.episode:D2}";
            if (!string.IsNullOrEmpty(ep.title)) message += $" — _{EscapeMd(ep.title)}_";
            message += voice + $"\n📅 {ep.air_date}";

            if (!string.IsNullOrEmpty(ep.overview))
            {
                var desc = ep.overview.Length > 300 ? ep.overview.Substring(0, 300) + "..." : ep.overview;
                message += $"\n\n{EscapeMd(desc)}";
            }

            try
            {
                if (!string.IsNullOrEmpty(ep.image_url))
                    await _bot.SendPhoto(sub.chat_id, InputFile.FromUri(ep.image_url), caption: message, parseMode: ParseMode.Markdown, cancellationToken: ct);
                else
                    await _bot.SendMessage(sub.chat_id, message, parseMode: ParseMode.Markdown, cancellationToken: ct);
            }
            catch (Exception ex) { Console.WriteLine($"[Telegram] Send error: {ex.Message}"); }
        }

        static string EscapeMd(string text) =>
            string.IsNullOrEmpty(text) ? "" : text.Replace("_", "\\_").Replace("*", "\\*").Replace("[", "\\[").Replace("]", "\\]").Replace("`", "\\`");

        public void Dispose()
        {
            if (!_ownsClients)
                return;

            _http.Dispose();
            _httpFast.Dispose();
        }
    }
}
