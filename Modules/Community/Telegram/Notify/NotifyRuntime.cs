#nullable enable
using System;
using System.Net.Http;

namespace Telegram.Notify
{
    /// <summary>
    /// Общее на процесс состояние уведомлений: одно <see cref="NotifyStore"/>, один
    /// <see cref="NotifyCache"/> и пара HTTP-клиентов. Контроллер, бот и прогон чекера
    /// видят одни данные, поэтому правки не ждут перезапуска.
    /// </summary>
    public static class NotifyRuntime
    {
        static readonly object _sync = new();

        static NotifyStore? _store;
        static NotifyCache? _cache;
        static HttpClient? _http;
        static HttpClient? _httpFast;
        static string? _dir;

        public static NotifyStore Store
        {
            get { EnsureLoaded(); return _store!; }
        }

        public static NotifyCache Cache
        {
            get { EnsureLoaded(); return _cache!; }
        }

        public static HttpClient Http
        {
            get { EnsureLoaded(); return _http!; }
        }

        public static HttpClient HttpFast
        {
            get { EnsureLoaded(); return _httpFast!; }
        }

        /// <summary>Перезагрузка конфига: следующее обращение перечитает notify_*.json
        /// из нового каталога данных. Клиенты не освобождаем: прогон чекера мог уже
        /// захватить их, а Dispose в этот момент обрывает его запросы. Старые экземпляры
        /// доживают до сборки мусора.</summary>
        public static void Reset()
        {
            // Смена ключей или флагов не требует нового стора: иначе прогон,
            // начатый до reload, сохранял бы старый снимок подписок.
            string dir = NotifyStore.ResolveDir(ModInit.conf);

            lock (_sync)
            {
                if (_store != null && string.Equals(_dir, dir, StringComparison.Ordinal))
                    return;

                _http = null;
                _httpFast = null;
                _cache = null;
                _store = null;
                _dir = dir;
            }
        }

        static void EnsureLoaded()
        {
            lock (_sync)
            {
                if (_store != null)
                    return;

                _dir = NotifyStore.ResolveDir(ModInit.conf);
                _store = new NotifyStore(ModInit.conf);
                _cache = new NotifyCache();
                (_http, _httpFast) = NotifyChecker.CreateClients();
            }
        }
    }
}
