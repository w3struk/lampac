#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Telegram.Bot.Types;

namespace Telegram.Bot
{
    /// <summary>
    /// Разбор callback-префиксов задачи 8. Возвращает false для чужих данных, чтобы роутер
    /// мог ответить кнопке сам. qrauth:, tgauth:, grant:, deny:, reqaccess, ulist, uview:,
    /// ublockask:, ublockconfirm:, uunblock: уже обрабатывает <see cref="QrAccessFlow"/>;
    /// unsub_ разбирает роутер до этого класса.
    /// </summary>
    public static class Callbacks
    {
        public static async Task<bool> TryHandleAsync(ITelegramBotClient bot, CallbackQuery cb, CancellationToken ct)
        {
            string data = cb.Data ?? "";

            if (data.StartsWith("unbind:", StringComparison.Ordinal))
            {
                await Devices.TryUnbindAsync(bot, cb, ct);
                return true;
            }

            if (data.StartsWith("react:", StringComparison.Ordinal))
            {
                await Devices.TryReactivateAsync(bot, cb, ct);
                return true;
            }

            if (data.StartsWith("ap|", StringComparison.Ordinal))
            {
                await Admin.ResolvePendingAsync(bot, cb, approve: true, ct);
                return true;
            }

            if (data.StartsWith("rp|", StringComparison.Ordinal))
            {
                await Admin.ResolvePendingAsync(bot, cb, approve: false, ct);
                return true;
            }

            if (data.StartsWith("d|", StringComparison.Ordinal))
            {
                await Admin.SetDisabledAsync(bot, cb, disable: true, ct);
                return true;
            }

            if (data.StartsWith("e|", StringComparison.Ordinal))
            {
                await Admin.SetDisabledAsync(bot, cb, disable: false, ct);
                return true;
            }

            return false;
        }
    }
}
