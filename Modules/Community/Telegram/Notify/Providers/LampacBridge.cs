#nullable enable
using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Shared;

namespace Telegram.Notify.Providers
{
    /// <summary>Запросы к самому Lampac (`/lite/*`, `/externalids`, `/tmdb/*`). На серверах
    /// с accsdb такие маршруты закрыты; локальный запрос проходит с заголовком `lcrqpasswd`.</summary>
    internal static class LampacBridge
    {
        public static async Task<string> GetStringAsync(HttpClient client, string url, CancellationToken ct = default)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);

            LocalAuth.AddPassword(request, url);

            using var response = await client.SendAsync(request, ct);
            return await response.Content.ReadAsStringAsync(ct);
        }
    }
}

namespace Telegram.Notify.Providers
{
    /// <summary>Пароль Lampac допустим только для локального моста: на удалённый
    /// notify.lampac_host он не отправляется.</summary>
    internal static class LocalAuth
    {
        public static bool IsLoopback(string? url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return false;

            if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
                return true;

            // uri.Host для IPv6 — "[::1]"; DnsSafeHost даёт "::1".
            return IPAddress.TryParse(uri.DnsSafeHost, out var ip) && IPAddress.IsLoopback(ip);
        }

        public static void AddPassword(HttpRequestMessage request, string? url)
        {
            if (!string.IsNullOrEmpty(CoreInit.rootPasswd) && IsLoopback(url))
                request.Headers.TryAddWithoutValidation("lcrqpasswd", CoreInit.rootPasswd);
        }
    }
}
