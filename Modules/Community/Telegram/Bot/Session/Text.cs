#nullable enable
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Telegram.Auth;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;

namespace Telegram.Bot
{
    public static class Text
    {
        public static bool IsAdmin(long telegramId) =>
            ModInit.conf.admin_ids != null && ModInit.conf.admin_ids.Contains(telegramId);

        public static Task StartAsync(ITelegramBotClient bot, long chatId, CancellationToken ct) =>
            bot.SendMessage(chatId, BotTexts.Start(ModInit.conf),
                replyMarkup: BotTexts.Menu(IsAdmin(chatId)), cancellationToken: ct);

        public static Task HelpAsync(ITelegramBotClient bot, long chatId, CancellationToken ct) =>
            bot.SendMessage(chatId, BotTexts.Help(IsAdmin(chatId)),
                replyMarkup: BotTexts.Menu(IsAdmin(chatId)), cancellationToken: ct);

        public static Task ReplyAsync(ITelegramBotClient bot, long chatId, string text, CancellationToken ct) =>
            bot.SendMessage(chatId, text, cancellationToken: ct);

        public static ReplyKeyboardMarkup Menu(string telegramId) =>
            BotTexts.Menu(long.TryParse(telegramId, out long id) && IsAdmin(id));

        public static string HtmlEsc(string? s) =>
            string.IsNullOrEmpty(s) ? "" : System.Net.WebUtility.HtmlEncode(s);
    }
}
