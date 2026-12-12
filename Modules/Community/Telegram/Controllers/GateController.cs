#nullable enable
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Shared.Models.Base;
using Telegram.Auth;
using Telegram.Gate;

namespace Telegram.Controllers
{
    /// <summary>
    /// HTTP surface экрана входа. Перенос `QRAuthController` без переименования путей:
    /// они зашиты в сгенерированный `plugins/override/deny.js` и в кэш LampaWeb.
    ///
    /// Обычный контроллер без [Authorization]: сюда приходит посетитель, который ещё не
    /// авторизован. Пропуск через accsdb даёт `ModInit.AllowQrRoutes` (EventListener.Accsdb).
    /// </summary>
    [ApiController]
    [Route("tgbot/qr")]
    public class GateController : ControllerBase
    {
        [HttpGet("start")]
        public ActionResult Start([FromQuery] string? uid)
        {
            if (!ModInit.gateEnabled)
                return NotFound();

            if (string.IsNullOrWhiteSpace(uid))
                return BadRequest(new { error = "uid is required" });

            string clean = uid.Trim();
            if (clean.Length > 128 || !Regex.IsMatch(clean, "^[A-Za-z0-9._@:-]+$"))
                return BadRequest(new { error = "invalid uid" });

            string? session = QrSessions.Create(clean, ClientIp());
            if (session == null)
                return StatusCode(429, new { error = "too many sessions" });

            return Ok(new { session });
        }

        [HttpGet("status")]
        public ActionResult Status([FromQuery] string? session)
        {
            if (!ModInit.gateEnabled)
                return NotFound();

            if (string.IsNullOrWhiteSpace(session))
                return BadRequest(new { error = "session is required" });

            var (status, uid) = QrSessions.Consume(session, ClientIp());
            return Ok(new { status, uid });
        }

        string ClientIp()
        {
            // Как в accsdb: учитывает CF-Connecting-IP и x-client-ip моста.
            var info = HttpContext.Features.Get<RequestModel>();
            if (info != null && !string.IsNullOrWhiteSpace(info.IP))
                return info.IP;

            return HttpContext.Connection.RemoteIpAddress?.ToString() ?? "";
        }

        /// <summary>Манифест обоев для экрана входа. wall=false — страница оставляет
        /// градиентный фон.</summary>
        [HttpGet("posters")]
        public ActionResult Posters()
        {
            if (!ModInit.gateEnabled)
                return NotFound();

            if (!ModInit.conf.gate.poster_wall)
                return Ok(new { count = 0, v = 0, wall = false, state = "disabled" });

            // Набор пересобирается раз в сутки; RefreshAsync — no-op, пока набор свежий,
            // и заодно повторяет неудачную загрузку при следующем открытии страницы.
            _ = PosterWall.RefreshAsync(ModInit.conf.gate.poster_source ?? "trending");

            return Ok(new { count = PosterWall.Count, v = PosterWall.Version, wall = PosterWall.WallPath() != null, state = PosterWall.State });
        }

        /// <summary>Вся стена одним JPEG (PosterWall.BuildWall). Без ".jpg" в пути
        /// намеренно: accsdb отдаёт 404 на *.jpg неавторизованному посетителю ещё до
        /// обработчиков модуля, и EventListener.Accsdb не смог бы пропустить маршрут.</summary>
        [HttpGet("wall")]
        public ActionResult Wall([FromQuery] string? s = null)
        {
            if (!ModInit.gateEnabled)
                return NotFound();

            // ?s=4k: 3840x2160 для экранов шире ~2000 device px (2K/4K); ?s=m: портретная
            // стена для телефонов; иначе 1080p (и фолбэк, если запрошенной нет).
            string? path = (s == "4k" ? PosterWall.WallPath(true) : s == "m" ? PosterWall.PortraitPath() : null) ?? PosterWall.WallPath();
            if (path == null)
                return NotFound();

            // ?v= в URL страницы меняется с каждым обновлённым набором, поэтому долгий кэш безопасен.
            Response.Headers.CacheControl = "public, max-age=86400";
            return PhysicalFile(path, "image/jpeg");
        }

        /// <summary>Заглушка старой страницы входа: 200 без уведомления админов.
        /// Привязки к токену больше нет, но закэшированный старый deny.js может звать маршрут.</summary>
        [HttpPost("login-ping")]
        public ActionResult LoginPing()
        {
            return Ok();
        }
    }
}
