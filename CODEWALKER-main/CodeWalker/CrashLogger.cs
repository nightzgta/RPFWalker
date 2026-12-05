namespace CodeWalker
{
    public static class CrashLogger
    {
        public static string LogPath => string.Empty;
        public static bool IsEnabled => AppLogger.IsDebugEnabled;

        public static void Log(string message)
        {
            AppLogger.Debug("LEGACY", message);
        }

        public static void Log(System.Func<string> messageFactory)
        {
            if (!IsEnabled || messageFactory == null) return;
            AppLogger.Debug("LEGACY", messageFactory());
        }

        public static void Error(string category, string message, System.Exception exception = null, string context = null)
        {
            AppLogger.Error(category, message, exception, context);
        }

        public static void Clear()
        {
            // Log storage is intentionally tied to the visible debug console.
            // When the console is closed, logging must not touch the filesystem.
        }
    }
}
