#nullable enable
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Telegram.Bot.Types.ReplyMarkups;
using Telegram.Auth;

namespace Telegram.Bot
{
    public static class BotTexts
    {
        public const string BtnDevices = "📱 Устройства";
        public const string BtnSubs = "🔔 Подписки";
        public const string BtnHelp = "📖 Помощь";
        public const string BtnAdmin = "⚙️ Админка";

        // Старые подписи reply-клавиатур: продолжают работать, но в меню не выводятся.
        public const string LegacyDevices = "📱 Мои устройства";
        public const string LegacyStatus = "👤 Мой статус";
        public const string LegacySubs = "📋 Подписки";
        public const string LegacyCheck = "🔍 Проверить";
        public const string LegacyHelp = "❓ Помощь";
        public const string LegacyUnlink = "🔓 Отвязать";
        public const string LegacyUsers = "👥 Пользователи";
        public const string LegacyStats = "📊 Статистика";
        public const string LegacyPassword = "🔑  Пароль для входа";

        public static ReplyKeyboardMarkup Menu(bool admin)
        {
            var rows = new List<KeyboardButton[]>
            {
                new[] { new KeyboardButton(BtnDevices), new KeyboardButton(BtnSubs) },
                new[] { new KeyboardButton(BtnHelp) }
            };

            if (admin)
                rows[1] = new[] { new KeyboardButton(BtnHelp), new KeyboardButton(BtnAdmin) };

            return new ReplyKeyboardMarkup(rows) { ResizeKeyboard = true };
        }

        public static string Start(TelegramConf conf) =>
            $"{conf.service_name} · вход и уведомления в Telegram\n\n" +
            "Вход выполняется на экране Lampa по QR-коду. Здесь — устройства, подписки и помощь.";

        public static string Help(bool admin)
        {
            string text =
                "Вход\n" +
                "/start — меню\n" +
                "/devices — устройства\n" +
                "/subs — подписки\n" +
                "/help — помощь";

            if (admin)
            {
                text += "\n\nАдминка\n" +
                    "/users — пользователи\n" +
                    "/stats — статистика\n" +
                    "/cleanup — очистка устройств";
            }

            return text;
        }

        public static string Normalize(string text) =>
            Regex.Replace(text.Trim(), @"\s+", " ");
    }
}
