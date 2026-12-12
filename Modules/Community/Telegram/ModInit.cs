#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Shared;
using Shared.Models.AppConf;
using Shared.Models.Events;
using Shared.Models.Module;
using Shared.Models.Module.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Shared.Services;
using YamlDotNet.Serialization;
using Telegram.Auth;
using Telegram.Gate;

namespace Telegram
{
    public class ModInit : IModuleLoaded, IModuleConfigure
    {
        static bool _storageReady;
        static string? _storageDir;
        static bool _accsCleanupDone;

        // FileCache resolves plugins/override relative to the process working directory,
        // same as OidcAuth/ModInit.cs — not AppDomain.BaseDirectory.
        static readonly string DenyPagePath = Path.GetFullPath(
            Path.Combine("plugins", "override", "deny.js"));

        static readonly object _denySync = new();
        static string _denyHash = "";
        static bool _oidcOwnsDeny;
        static bool _oidcOwnsGate;
        static readonly List<WafLimitRootMap> _wafOwned = new();
        static Timer? _denyTimer;
        static Timer? _posterTimer;

        public static TelegramConf conf = new();

        /// <summary>Каталог модуля из initspace.path: по нему ищем tg-notify.js и прочие файлы.</summary>
        public static string modpath = "";

        /// <summary>Имя бота из getMe: конфиг пересобирается на каждый reload, а имя
        /// должно пережить перезагрузку, иначе экран входа теряет QR.</summary>
        static string _resolvedBotUsername = "";

        public static TelegramStore Store { get; private set; } = null!;

        /// <summary>Вход по UID и sync в accsdb включены.</summary>
        public static bool authEnabled;

        /// <summary>Экран входа включён.</summary>
        public static bool gateEnabled;

        /// <summary>Уведомления включены.</summary>
        public static bool notifyEnabled;

        public void Configure(ConfigureModel app)
        {
            if (!_storageReady)
                UpdateConfFromInit();

            app.services.AddHostedService<Telegram.Bot.TelegramBotHost>();
        }

        public void Loaded(InitspaceModel initspace)
        {
            modpath = initspace.path;
            UpdateConfFromInit();
            EventListener.UpdateInitFile += UpdateConfFromInit;
            EventListener.Accsdb += AllowQrRoutes;

            Directory.CreateDirectory(Path.GetDirectoryName(DenyPagePath)!);
            SyncDenyPage();
            EventListener.UpdateInitFile += SyncDenyPage;
            _denyTimer?.Dispose();
            _denyTimer = new Timer(_ => SyncDenyPage(), null,
                TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));

            // Обновление обоев: страница запрашивает манифест только при отсутствии wall.jpg,
            // поэтому после первого прогона без таймера набор не обновлялся.
            _posterTimer?.Dispose();
            _posterTimer = new Timer(_ =>
            {
                if (gateEnabled && conf.gate.poster_wall)
                    _ = PosterWall.RefreshAsync(conf.gate.poster_source ?? "trending");
            }, null, TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(10));
        }

        public void Dispose()
        {
            EventListener.UpdateInitFile -= UpdateConfFromInit;
            EventListener.UpdateInitFile -= SyncDenyPage;
            EventListener.Accsdb -= AllowQrRoutes;
            _denyTimer?.Dispose();
            _posterTimer?.Dispose();
        }


        /// <summary>Удаляет только наш сгенерированный экран; чужой файл не трогаем.</summary>
        static void DeleteOwnedDenyPage()
        {
            try
            {
                if (!File.Exists(DenyPagePath)) return;

                string head = File.ReadAllText(DenyPagePath);
                if (!head.StartsWith("// Telegram deny-page", StringComparison.Ordinal))
                    return;

                File.Delete(DenyPagePath);
                Shared.Services.FileCache.Invalidate("deny.js");
                Console.WriteLine("[Telegram] gate выключен: plugins/override/deny.js удалён");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Telegram] deny.js delete: {ex.Message}");
            }
        }

        /// <summary>
        /// `/tgbot/qr/*` (сессия входа, обои) зовёт страница входа, то есть посетитель,
        /// который ещё не авторизован. Вместо требования прописать `tgbot/qr` в
        /// accsdb.whitepattern на каждой установке модуль пропускает свои маршруты сам.
        /// Без подтверждённой сессии здесь не отдаются пользовательские данные.
        /// Замечание: accsdb отдаёт 404 на *.jpg/*.png до обработчиков, поэтому у обоев
        /// нет расширения файла.
        /// </summary>
        static bool AllowQrRoutes(Shared.Models.Events.EventAccsdb e)
        {
            if (!gateEnabled)
                return false;

            if (!e.httpContext.Request.Path.StartsWithSegments("/tgbot/qr", StringComparison.OrdinalIgnoreCase))
                return false;

            e.requestInfo.IsAnonymousRequest = true;
            return true;
        }

        void UpdateConfFromInit()
        {
            _mergedRoot = BuildMergedRoot();

            conf = ModuleInvoke.Init("Telegram", new TelegramConf());

            // init.yaml участвует в _mergedRoot, но ModuleInvoke.Init читает только
            // base.conf/init.conf. Досмешиваем секцию Telegram из merged root, иначе
            // значения из init.yaml молча теряются, а Has() блокирует legacy fallback.
            if (Section("Telegram") is JObject mergedTelegram)
            {
                try
                {
                    using var reader = mergedTelegram.CreateReader();
                    JsonSerializer.CreateDefault().Populate(reader, conf);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Telegram] init.yaml overlay skipped: {ex.Message}");
                }
            }

            // Явный null в init.conf переживает JSON-заполнение модели.
            conf.gate ??= new GateConf();
            conf.notify ??= new NotifyConf();
            conf.limit_map ??= new List<WafLimitRootMap>
            {
                new("^(/api/tg|/tg-notify\\.js)", new WafLimitMap { limit = 25, second = 1 }),
                // Анонимное создание QR-сессий иначе ничем не ограничено.
                new("^/tgbot/qr", new WafLimitMap { limit = 10, second = 1 }),
                // Старый TelegramAuth по умолчанию держал 5/с; WAF — единственный
                // тормоз для подбора mutations_api_secret/root-cookie.
                new("^/tg/auth", new WafLimitMap { limit = 5, second = 1 })
            };

            var auth = Present("TelegramAuth") ? LegacySection<LegacyAuth>("TelegramAuth") : null;
            var bot = Present("TelegramAuthBot") ? LegacySection<LegacyBot>("TelegramAuthBot") : null;
            var qr = Present("QRAuthBot") ? LegacySection<LegacyQr>("QRAuthBot") : null;
            var deny = Present("DenyPage") ? LegacySection<LegacyDenyPage>("DenyPage") : null;
            var notify = Present("SeriesNotify") ? LegacySection<LegacyNotify>("SeriesNotify") : null;
            // Секции других модулей читаем из файлов: ModuleInvoke.Init перезаписал бы
            // их запись в current.conf урезанной моделью.
            var gateNode = Present("LampaWeb") ? Section("LampaWeb")?["telegramAuthGate"] as JObject : null;

            if (auth != null && !Has("data_dir") && !string.IsNullOrWhiteSpace(auth.data_dir))
                conf.data_dir = auth.data_dir;

            if (qr != null && !Has("log_path") && !string.IsNullOrWhiteSpace(qr.log_path))
                conf.log_path = qr.log_path;

            if (bot != null && !Has("service_name") && !string.IsNullOrWhiteSpace(bot.service_display_name))
                conf.service_name = bot.service_display_name;

            string? gateServiceName = AsString(gateNode?["serviceName"]);
            if (!Has("service_name") && !string.IsNullOrWhiteSpace(gateServiceName))
                conf.service_name = gateServiceName;

            if (!Has("bot_username"))
            {
                string? username = deny?.tg_target;
                if (string.IsNullOrWhiteSpace(username))
                    username = AsString(gateNode?["botUsername"]);
                if (!string.IsNullOrWhiteSpace(username))
                    conf.bot_username = username.Trim().TrimStart('@');
            }

            if (!Has("admin_ids"))
            {
                var ids = new List<long>();
                void add(long[]? source)
                {
                    if (source == null) return;
                    foreach (var id in source)
                        if (id != 0 && !ids.Contains(id))
                            ids.Add(id);
                }

                add(auth?.owner_telegram_ids);
                add(bot?.owner_telegram_ids);
                add(qr?.admin_ids);
                if (ids.Count > 0)
                    conf.admin_ids = ids.ToArray();
            }

            if (auth != null)
            {
                if (!Has("max_active_devices_per_user") && auth.max_active_devices_per_user > 0)
                    conf.max_active_devices_per_user = auth.max_active_devices_per_user;
                if (!Has("auto_provision_users")) conf.auto_provision_users = auth.auto_provision_users;
                if (!Has("auto_provision_role") && !string.IsNullOrWhiteSpace(auth.auto_provision_role)) conf.auto_provision_role = auth.auto_provision_role;
                if (!Has("auto_provision_lang") && !string.IsNullOrWhiteSpace(auth.auto_provision_lang)) conf.auto_provision_lang = auth.auto_provision_lang;
                if (!Has("auto_provision_expires_days")) conf.auto_provision_expires_days = auth.auto_provision_expires_days;
                if (!Has("auto_provision_activate_immediately")) conf.auto_provision_activate_immediately = auth.auto_provision_activate_immediately;
                if (!Has("legacy_import_path") && !string.IsNullOrWhiteSpace(auth.legacy_import_path)) conf.legacy_import_path = auth.legacy_import_path;
                if (!Has("enable_cleanup")) conf.enable_cleanup = auth.enable_cleanup;
                if (!Has("accsdb_sync_group_admin")) conf.accsdb_sync_group_admin = auth.accsdb_sync_group_admin;
                if (!Has("accsdb_sync_group_user")) conf.accsdb_sync_group_user = auth.accsdb_sync_group_user;
                if (!Has("mutations_api_secret") && !string.IsNullOrWhiteSpace(auth.mutations_api_secret)) conf.mutations_api_secret = auth.mutations_api_secret;
                if (!Has("limit_map") && auth.limit_map is { Count: > 0 })
                {
                    // Не заменяем дефолты: иначе легаси-список без ^/tgbot/qr
                    // отключает лимит на анонимное создание QR-сессий.
                    var merged = new List<WafLimitRootMap>(conf.limit_map ?? new List<WafLimitRootMap>());
                    foreach (var m in auth.limit_map)
                    {
                        if (m == null || string.IsNullOrEmpty(m.pattern))
                            continue;

                        // Явный легаси-лимит заменяет дефолт для того же шаблона.
                        int at = merged.FindIndex(x => string.Equals(x?.pattern, m.pattern, StringComparison.Ordinal));
                        if (at >= 0)
                            merged[at] = m;
                        else
                            merged.Add(m);
                    }
                    conf.limit_map = merged;
                }
            }

            if (bot != null && !Has("notify_admins_on_pending_provision"))
                conf.notify_admins_on_pending_provision = bot.notify_admins_on_pending_provision;

            if (deny != null)
            {
                if (!Has("gate.show_qr")) conf.gate.show_qr = deny.show_qr;
                if (!Has("gate.poster_wall")) conf.gate.poster_wall = deny.poster_wall;
                if (!Has("gate.poster_source") && !string.IsNullOrWhiteSpace(deny.poster_source)) conf.gate.poster_source = deny.poster_source;
                if (!Has("gate.page_title") && !string.IsNullOrWhiteSpace(deny.page_title)) conf.gate.page_title = deny.page_title;
                if (!Has("gate.page_subtitle") && !string.IsNullOrWhiteSpace(deny.page_subtitle)) conf.gate.page_subtitle = deny.page_subtitle;
                if (!Has("gate.step1_text") && !string.IsNullOrWhiteSpace(deny.step1_text)) conf.gate.step1_text = deny.step1_text;
                if (!Has("gate.step2_text") && !string.IsNullOrWhiteSpace(deny.step2_text)) conf.gate.step2_text = deny.step2_text;
                if (!Has("gate.qr_subcaption") && !string.IsNullOrWhiteSpace(deny.qr_subcaption)) conf.gate.qr_subcaption = deny.qr_subcaption;
                if (!Has("gate.tg_button_text") && !string.IsNullOrWhiteSpace(deny.tg_button_text)) conf.gate.tg_button_text = deny.tg_button_text;
            }

            if (notify != null && !Has("legacy_notify_path") && !string.IsNullOrWhiteSpace(notify.data_dir))
                conf.legacy_notify_path = notify.data_dir;

            if (notify != null)
            {
                if (!Has("notify.tmdb_api_key") && !string.IsNullOrWhiteSpace(notify.tmdb_api_key)) conf.notify.tmdb_api_key = notify.tmdb_api_key;
                if (!Has("notify.trakt_client_id") && !string.IsNullOrWhiteSpace(notify.trakt_client_id)) conf.notify.trakt_client_id = notify.trakt_client_id;
                if (!Has("notify.kp_api_key") && !string.IsNullOrWhiteSpace(notify.kp_api_key)) conf.notify.kp_api_key = notify.kp_api_key;
                if (!Has("notify.check_interval_minutes") && notify.check_interval_minutes > 0) conf.notify.check_interval_minutes = notify.check_interval_minutes;
                if (!Has("notify.tmdb_lang") && !string.IsNullOrWhiteSpace(notify.tmdb_lang)) conf.notify.tmdb_lang = notify.tmdb_lang;
                if (!Has("notify.lampac_host") && !string.IsNullOrWhiteSpace(notify.lampac_host)) conf.notify.lampac_host = notify.lampac_host;
                if (!Has("notify.lampac_token") && !string.IsNullOrWhiteSpace(notify.lampac_token)) conf.notify.lampac_token = notify.lampac_token;
            }

            // data_dir не должен совпадать с источником notify (включая дефолтный
            // database/tgnotify): там users.json — TgUser SeriesNotify, а не auth-стор
            // Telegram; TelegramStore перезапишет его.
            bool dataDirBlocked = false;

            if (TryResolveStoreDir(conf.data_dir, "database/telegram", out string dataPath))
            {
                string notifySource = string.IsNullOrWhiteSpace(conf.legacy_notify_path)
                    ? "database/tgnotify"
                    : conf.legacy_notify_path.Trim();

                string notifyPath = ResolveLegacySource(notifySource);
                var comparison = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;

                string dataNorm = Path.TrimEndingDirectorySeparator(dataPath);
                string notifyNorm = Path.TrimEndingDirectorySeparator(notifyPath);

                if (string.Equals(dataNorm, notifyNorm, comparison))
                {
                    string fallbackPath = Path.TrimEndingDirectorySeparator(ResolveStoreDir("database/telegram"));
                    string message;

                    if (string.Equals(fallbackPath, notifyNorm, comparison))
                    {
                        // Нельзя молча переносить auth-стор на тот же каталог: отключаем
                        // модуль и требуем явно развести data_dir и notify-каталог.
                        message = "[Telegram] data_dir и legacy_notify_path указывают на один каталог; Telegram отключён. Разведите каталоги в init.conf.";
                        conf.enable = false;
                        dataDirBlocked = true;
                    }
                    else
                    {
                        message = "[Telegram] data_dir совпадает с legacy_notify_path — использую database/telegram";
                        conf.data_dir = "database/telegram";
                    }

                    Console.WriteLine(message);
                    FileLog.Write(message);
                }
            }

            SelectToken(bot, qr, notify);

            if (!string.IsNullOrWhiteSpace(_resolvedBotUsername))
                conf.bot_username = _resolvedBotUsername;

            bool legacyAuthOn = (auth != null && auth.enable == true) || (bot != null && LegacyOn(bot.enable, bot.bot_token)) || (qr != null && LegacyOn(qr.enable, qr.bot_token));
            bool legacyGateOn = (qr != null && LegacyOn(qr.enable, qr.bot_token)) || AsBool(gateNode?["enabled"]) == true;
            bool legacyNotifyOn = notify != null && LegacyOn(notify.enable, notify.bot_token);

            // Явный `Telegram.enable` сильнее производных легаси-флагов: иначе оставленная
            // секция (например, SeriesNotify) отменяла бы документированный главный флаг.
            bool authOn = conf.enable == true || (conf.enable == null && legacyAuthOn);

            conf.enable ??= legacyAuthOn || legacyGateOn || legacyNotifyOn;
            conf.gate.enabled ??= legacyGateOn;
            conf.notify.enable ??= legacyNotifyOn;

            authEnabled = conf.enable == true && authOn;
            gateEnabled = conf.enable == true && conf.gate.enabled == true;
            notifyEnabled = conf.enable == true && conf.notify.enable == true;

            // Каталог данных и API-ключи уведомлений приходят из конфига: сбрасываем
            // общее хранилище/клиенты, следующее обращение прочитает новый каталог.
            Telegram.Notify.NotifyRuntime.Reset();

            FileLog.Configure(conf.log_path);

            Store = new TelegramStore(conf);

            // Смена data_dir на reload: новый каталог ещё не проходил EnsureStorage/импорт.
            if (!string.Equals(_storageDir, Store.DataDir, StringComparison.Ordinal))
            {
                _storageDir = Store.DataDir;
                _storageReady = false;
                _accsCleanupDone = false;
            }

            bool storageOk = true;

            if (dataDirBlocked)
            {
                _storageReady = true;
                storageOk = false;
            }
            else if (!_storageReady)
            {
                try
                {
                    Store.EnsureStorage();
                }
                catch (Exception ex)
                {
                    // Read-only том или кривой data_dir: не роняем хост, выключаем модуль.
                    Console.WriteLine($"[Telegram] storage unavailable: {ex.Message}");
                    FileLog.Write("[Telegram] storage unavailable", ex);
                    storageOk = false;
                }

                if (storageOk)
                {
                    try
                    {
                        LegacyImport.Run(conf, Store);
                    }
                    catch (Exception ex)
                    {
                        // Битый легаси-файл не должен ронять хост: импорт пропускается,
                        // повторная попытка — при следующем старте.
                        Console.WriteLine($"[Telegram] import skipped: {ex.Message}");
                        FileLog.Write("[Telegram] import skipped", ex);
                    }

                    _storageReady = true;
                }
            }

            if (storageOk)
            {
                try
                {
                    // На каждом reload: новый id в admin_ids должен получить запись до QR-входа.
                    Store.EnsureAdminUsers();
                }
                catch (Exception ex)
                {
                    FileLog.Write("[Telegram] admin users sync failed", ex);
                }

                if (!_accsCleanupDone)
                {
                    _accsCleanupDone = true;

                    try
                    {
                        int cleaned = AccsdbSync.CleanupPlaceholderRows(Store.GetActiveUids());
                        int repaired = Store.RepairPlaceholderDevices();
                        if (cleaned > 0 || repaired > 0)
                            Console.WriteLine($"[Telegram] accsdb cleanup: placeholders={cleaned}, repaired={repaired}");
                    }
                    catch (Exception ex)
                    {
                        FileLog.Write("[Telegram] accsdb cleanup failed", ex);
                    }
                }
            }

            if (!storageOk)
            {
                conf.enable = false;
                authEnabled = false;
                gateEnabled = false;
                notifyEnabled = false;
            }

            // accsdb нужен экрану входа или легаси-входу. `enable: true` ради бота и
            // уведомлений не должен внезапно закрывать веб-интерфейс паролем.
            if (authEnabled && (gateEnabled || legacyAuthOn) && CoreInit.conf != null)
                CoreInit.conf.accsdb.enable = true;

            ApplyWafLimitMapFromConf();

            // Флаги OidcAuth читаем из файлов: ModuleInvoke.Init затёр бы его
            // типизированные значения в current.conf.
            var oidcNode = Section("OidcAuth");
            _oidcOwnsGate = AsBool(oidcNode?["enable"]) == true && (AsBool(oidcNode?["overrideDeny"]) ?? true);

            WarnLegacy(auth, bot, qr, deny, notify, gateNode != null);

            Console.WriteLine($"[Telegram] enable={conf.enable} auth={authEnabled} gate={gateEnabled} notify={notifyEnabled} bot={(conf.enable == true && !string.IsNullOrEmpty(conf.bot_token) ? "on" : "off")}");
        }

        /// <summary>
        /// plugins/override/deny.js — экран входа. Пишется только когда gateEnabled и файл
        /// не занят OidcAuth. Таймер (3 с) и <see cref="EventListener.UpdateInitFile"/> просто
        /// пересобирают строку и сравнивают хэш, поэтому запись идёт только по изменению.
        /// </summary>
        static void SyncDenyPage()
        {
            lock (_denySync)
            {
                try
                {
                    // Бот может резолвить getMe и звать SyncDenyPage раньше Loaded,
                    // когда plugins/override ещё не создан.
                    Directory.CreateDirectory(Path.GetDirectoryName(DenyPagePath)!);

                    if (!gateEnabled)
                    {
                        _denyHash = "";
                        DeleteOwnedDenyPage();
                        return;
                    }

                    if (_oidcOwnsGate)
                    {
                        _denyHash = "";
                        if (!_oidcOwnsDeny)
                        {
                            // Только на переходе: иначе таймер 3с сбрасывает кэш deny.js
                            // каждые 3 секунды, обнуляя минутный Staticache LampaWeb.
                            Shared.Services.FileCache.Invalidate("deny.js");
                            _oidcOwnsDeny = true;
                            Console.WriteLine("[Telegram] plugins/override/deny.js принадлежит OidcAuth (enable && overrideDeny): экран входа Telegram не записан, оставьте один экран.");
                        }
                        return;
                    }
                    _oidcOwnsDeny = false;

                    if (conf.gate.poster_wall)
                        PosterWall.LoadCached(conf.gate.poster_source ?? "trending");

                    string content = GatePage.Build(conf, conf.bot_username);
                    string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
                    if (hash == _denyHash) return;

                    string tmp = DenyPagePath + ".tmp";
                    File.WriteAllText(tmp, content, new UTF8Encoding(false));
                    File.Move(tmp, DenyPagePath, overwrite: true);
                    Shared.Services.FileCache.Invalidate("deny.js");
                    _denyHash = hash;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Telegram] deny.js: {ex.Message}");
                }
            }
        }

        /// <summary>getMe ответил: запоминаем имя на процесс и пересобираем экран входа,
        /// который на старте мог быть записан без QR.</summary>
        public static void SetResolvedBotUsername(string? username)
        {
            if (string.IsNullOrWhiteSpace(username))
                return;

            _resolvedBotUsername = username.Trim().TrimStart('@');
            conf.bot_username = _resolvedBotUsername;
            SyncDenyPage();
        }

        static void SelectToken(LegacyBot? bot, LegacyQr? qr, LegacyNotify? notify)
        {
            // Явно заданный bot_token (в том числе пустой) не заменяется легаси-токеном.
            string chosen = Has("bot_token")
                ? FirstToken(conf.bot_token) ?? ""
                : FirstToken(conf.bot_token) ?? FirstToken(bot?.bot_token) ?? FirstToken(qr?.bot_token) ?? FirstToken(notify?.bot_token) ?? "";
            conf.bot_token = chosen;

            void warn(string name, string? token)
            {
                string? value = FirstToken(token);
                if (value != null && value != chosen)
                    Console.WriteLine($"[Telegram] токен секции {name} проигнорирован: работает один бот. Её пользователям нужен /start в выбранном боте.");
            }

            warn("TelegramAuthBot", bot?.bot_token);
            warn("QRAuthBot", qr?.bot_token);
            warn("SeriesNotify", notify?.bot_token);
        }

        static readonly HashSet<string> Placeholders = new(StringComparer.OrdinalIgnoreCase)
        {
            "PASTE_YOUR_TELEGRAM_BOT_TOKEN_HERE",
            "YOUR_BOT_TOKEN",
            "ВАШ_ТОКЕН_ОТ_BOTFATHER"
        };

        static string? FirstToken(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            var trimmed = value.Trim();
            return Placeholders.Contains(trimmed) ? null : trimmed;
        }

        /// <summary>Старая секция без `enable` включала модуль (дефолт true). Но пустая
        /// секция-заготовка из примера конфига не должна включать модуль после апгрейда,
        /// поэтому требуем настоящий токен.</summary>
        static bool LegacyOn(bool? value, string? token)
            => value == true || (value == null && IsRealToken(token));

        static bool IsRealToken(string? token)
            => !string.IsNullOrWhiteSpace(token)
               && Regex.IsMatch(token, @"^\d+:[A-Za-z0-9_-]{20,}$");

        static void WarnLegacy(LegacyAuth? auth, LegacyBot? bot, LegacyQr? qr, LegacyDenyPage? deny, LegacyNotify? notify, bool lampaGate)
        {
            void warn(string name, bool present)
            {
                if (present)
                    Console.WriteLine($"[Telegram] секция {name} прочитана как легаси; перенесите её в Telegram.");
            }

            warn("TelegramAuth", auth != null);
            warn("TelegramAuthBot", bot != null);
            warn("QRAuthBot", qr != null);
            warn("DenyPage", deny != null);
            warn("SeriesNotify", notify != null);
            warn("LampaWeb.telegramAuthGate", lampaGate);
        }

        void ApplyWafLimitMapFromConf()
        {
            var waf = CoreInit.conf?.WAF?.limit_map;
            if (waf == null)
                return;

            // Убираем только свои экземпляры: правило оператора с тем же pattern
            // остаётся его правилом и не удаляется.
            if (_wafOwned.Count > 0)
            {
                waf.RemoveAll(x => _wafOwned.Any(o => ReferenceEquals(o, x)));
                _wafOwned.Clear();
            }

            if (conf.enable != true)
                return;

            var ours = conf.limit_map ?? new List<WafLimitRootMap>();
            if (ours.Count == 0)
                return;

            // Перед catch-all `.*`, но после явных строк оператора: его лимиты
            // для /tg/* должны побеждать, а глобальный потолок — нет.
            int at = waf.FindIndex(x => x?.pattern == ".*");
            if (at < 0)
                at = waf.Count;

            foreach (var m in ours)
            {
                if (m == null)
                    continue;

                waf.Insert(at++, m);
                _wafOwned.Add(m);
            }
        }

        #region raw conf
        static JObject? _mergedRoot;

        /// <summary>Секция из base.conf/init.conf/init.yaml (массивы заменяются).</summary>
        static JObject? Section(string name) => _mergedRoot?[name] as JObject;

        static string? AsString(JToken? token)
            => token == null || token.Type == JTokenType.Null ? null : token.ToString();

        static bool? AsBool(JToken? token)
            => token != null && token.Type == JTokenType.Boolean ? token.Value<bool>() : null;

        /// <summary>Один раз на reload: base.conf, затем init.conf, затем init.yaml.</summary>
        static JObject? BuildMergedRoot()
        {
            JObject? root = null;

            foreach (string path in new[] { "base.conf", "init.conf", "init.yaml" })
            {
                var part = ReadSource(path);
                if (part == null)
                    continue;

                root ??= new JObject();
                root.Merge(part, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });
            }

            return root;
        }

        static JObject? ReadSource(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;

                string txt = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(txt)) return null;

                if (path.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase))
                {
                    var yaml = new DeserializerBuilder().IgnoreUnmatchedProperties().Build().Deserialize(new StringReader(txt));
                    return yaml == null ? null : JObject.Parse(JsonConvert.SerializeObject(yaml));
                }

                if (!txt.TrimStart().StartsWith("{")) txt = "{" + txt + "}";
                return JObject.Parse(txt);
            }
            catch
            {
                return null;
            }
        }

        static bool Present(string section) => _mergedRoot?[section] is JObject;

        /// <summary>Путь data_dir/notify так же, как его строят TelegramStore/NotifyStore/LegacyImport:
        /// ведущий / означает каталог приложения, относительный — от AppContext.BaseDirectory.</summary>
        static string ResolveStoreDir(string? value, string fallback = "database/telegram")
        {
            string rel = string.IsNullOrWhiteSpace(value)
                ? fallback
                : value.Trim().TrimStart('/', '\\');

            return Path.GetFullPath(Path.IsPathRooted(rel)
                ? rel
                : Path.Combine(AppContext.BaseDirectory, rel));
        }

        static bool TryResolveStoreDir(string? value, string fallback, out string path)
        {
            try
            {
                path = ResolveStoreDir(value, fallback);
                return true;
            }
            catch
            {
                path = "";
                return false;
            }
        }

        /// <summary>Резолвер как у LegacyImport.FindSource: абсолютный существующий путь
        /// остаётся абсолютным, относительный ищется от CWD и AppContext.BaseDirectory.</summary>
        static string ResolveLegacySource(string value)
        {
            string path = value.Trim();

            if (Path.IsPathRooted(path) && Directory.Exists(path))
                return Path.GetFullPath(path);

            foreach (var root in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            {
                string candidate = Path.Combine(root, path);
                if (Directory.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }

            return ResolveStoreDir(value, "database/tgnotify");
        }

        /// <summary>Легаси-секция из того же merged-дерева, что и Has/Section (включая init.yaml).</summary>
        static T? LegacySection<T>(string name) where T : class
        {
            try
            {
                return Section(name)?.ToObject<T>();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Ключ задан в секции Telegram. Точка — вложенность.</summary>
        static bool Has(string key)
        {
            JToken? node = _mergedRoot?["Telegram"];
            if (node == null) return false;

            foreach (var part in key.Split('.'))
            {
                if (node is not JObject obj || !obj.TryGetValue(part, out var next))
                    return false;

                node = next;
            }

            return node != null && node.Type != JTokenType.Null;
        }
        #endregion

        #region legacy models
        public class LegacyAuth
        {
            public bool? enable { get; set; }
            public string? data_dir { get; set; }
            public long[]? owner_telegram_ids { get; set; }
            public int max_active_devices_per_user { get; set; }
            public bool auto_provision_users { get; set; }
            public string? auto_provision_role { get; set; }
            public string? auto_provision_lang { get; set; }
            public int auto_provision_expires_days { get; set; }
            public bool auto_provision_activate_immediately { get; set; }
            public string? legacy_import_path { get; set; }
            public bool enable_cleanup { get; set; } = true;
            public string? mutations_api_secret { get; set; }
            public int accsdb_sync_group_admin { get; set; } = 100;
            public int accsdb_sync_group_user { get; set; }
            public List<WafLimitRootMap>? limit_map { get; set; }
        }

        public class LegacyBot
        {
            public bool? enable { get; set; }
            public string? bot_token { get; set; }
            public string? service_display_name { get; set; }
            public long[]? owner_telegram_ids { get; set; }
            public long[]? admin_chat_ids { get; set; }
            public bool notify_admins_on_pending_provision { get; set; } = true;
        }

        public class LegacyQr
        {
            public bool? enable { get; set; }
            public string? bot_token { get; set; }
            public long[]? admin_ids { get; set; }
            public string? log_path { get; set; }
        }

        public class LegacyDenyPage
        {
            public string? tg_target { get; set; }
            public bool show_qr { get; set; } = true;
            public bool poster_wall { get; set; } = true;
            public string? poster_source { get; set; }
            public string? page_title { get; set; }
            public string? page_subtitle { get; set; }
            public string? step1_text { get; set; }
            public string? step2_text { get; set; }
            public string? qr_subcaption { get; set; }
            public string? tg_button_text { get; set; }
        }

        public class LegacyNotify
        {
            public bool? enable { get; set; }
            public string? bot_token { get; set; }
            public string? tmdb_api_key { get; set; }
            public string? trakt_client_id { get; set; }
            public string? kp_api_key { get; set; }
            public int check_interval_minutes { get; set; }
            public string? tmdb_lang { get; set; }
            public string? lampac_host { get; set; }
            public string? lampac_token { get; set; }
            public string? data_dir { get; set; }
        }

        #endregion
    }
}
