#nullable enable
using System;
using System.IO;

namespace Telegram.Auth
{
    /// <summary>Append-only файловый лог модуля: ошибки бота должны читаться даже когда хост
    /// пишет только в консоль, которую никто не сохраняет.</summary>
    public static class FileLog
    {
        static readonly object _lock = new();
        static string _path = "tgbot.log";

        public static void Configure(string? path)
        {
            if (!string.IsNullOrWhiteSpace(path))
                _path = path;
        }

        public static void Write(string message)
        {
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}";
            try
            {
                lock (_lock)
                    File.AppendAllText(_path, line + Environment.NewLine);
            }
            catch
            {
                // лог не должен ронять бота
            }
        }

        public static void Write(string message, Exception ex) =>
            Write(message + Environment.NewLine + ex);
    }
}
