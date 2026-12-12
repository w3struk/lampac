using Shared.Models.AppConf;
using Shared.Models.Module;

namespace Telegram.Auth
{
    public class GateConf
    {
        /// <summary>null — вывести из легаси (QRAuthBot.enable или LampaWeb.telegramAuthGate.enabled).</summary>
        public bool? enabled { get; set; }

        public bool show_qr { get; set; } = true;

        public bool poster_wall { get; set; } = true;

        public string poster_source { get; set; } = "trending";

        public string page_title { get; set; } = "";

        public string page_subtitle { get; set; } = "";

        public string step1_text { get; set; } = "";

        public string step2_text { get; set; } = "";

        public string qr_subcaption { get; set; } = "";

        public string tg_button_text { get; set; } = "";
    }

    public class NotifyConf
    {
        /// <summary>null — вывести из легаси (SeriesNotify.enable).</summary>
        public bool? enable { get; set; }

        public string tmdb_api_key { get; set; } = "";

        public string trakt_client_id { get; set; } = "";

        public string kp_api_key { get; set; } = "";

        public int check_interval_minutes { get; set; } = 60;

        public string tmdb_lang { get; set; } = "ru-RU";

        public string lampac_host { get; set; } = "http://127.0.0.1:9118";

        public string lampac_token { get; set; } = "";
    }

    public class TelegramConf : ModuleBaseConf
    {
        /// <summary>null — вывести из легаси-секций.</summary>
        public bool? enable { get; set; }

        public string data_dir { get; set; } = "database/telegram";

        public string log_path { get; set; } = "tgbot.log";

        public string bot_token { get; set; } = "";

        public string bot_username { get; set; } = "";

        public string service_name { get; set; } = "Lampac";

        public long[] admin_ids { get; set; } = System.Array.Empty<long>();

        public int max_active_devices_per_user { get; set; } = 5;

        public bool auto_provision_users { get; set; }

        public string auto_provision_role { get; set; } = "user";

        public string auto_provision_lang { get; set; } = "ru";

        public int auto_provision_expires_days { get; set; }

        public bool auto_provision_activate_immediately { get; set; }

        public string legacy_import_path { get; set; } = "";

        /// <summary>Каталог старого SeriesNotify: только источник импорта, не рабочий стор.</summary>
        public string legacy_notify_path { get; set; } = "";

        public bool enable_cleanup { get; set; } = true;

        public bool notify_admins_on_pending_provision { get; set; } = true;

        public int accsdb_sync_group_admin { get; set; } = 100;

        public int accsdb_sync_group_user { get; set; }

        /// <summary>Только для внешних HTTP-вызовов админки; бот ходит в сервис напрямую.</summary>
        public string mutations_api_secret { get; set; } = "";

        public GateConf gate { get; set; } = new();

        public NotifyConf notify { get; set; } = new();

    }
}
