using System;
using System.IO;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal static class AppLog
    {
        private static readonly object Sync = new object();
        public static event Action<string> MessageWritten;
        internal static bool VerboseLoggingEnabled { get; set; }
        public static string LogDirectory => System.IO.Path.Combine(System.IO.Path.GetTempPath(), "RpfExplorerWpf", "logs");
        public static string Path => System.IO.Path.Combine(LogDirectory, "rpf-wpf.log");

        private static bool IsVerboseRequested =>
            VerboseLoggingEnabled ||
            string.Equals(Environment.GetEnvironmentVariable("RPF_EXPLORER_VERBOSE_LOG"), "1", StringComparison.OrdinalIgnoreCase);

        private static bool IsErrorOrCritical(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return false;
            return message.IndexOf("ERROR", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("FAIL", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("EXCEPTION", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("CRASH", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("FATAL", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("ROLLBACK", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("UNHANDLED", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("STDERR", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static void Write(string message)
        {
            if (!IsVerboseRequested && !IsErrorOrCritical(message)) return;
            var line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + message;
            try
            {
                lock (Sync)
                {
                    Directory.CreateDirectory(LogDirectory);
                    File.AppendAllText(Path, line + Environment.NewLine);
                }
            }
            catch { }
            try { MessageWritten?.Invoke(line); } catch { }
        }

        public static string ReadAll()
        {
            try { return File.Exists(Path) ? File.ReadAllText(Path) : string.Empty; }
            catch { return string.Empty; }
        }

        public static void Clear()
        {
            try { lock (Sync) { if (File.Exists(Path)) File.WriteAllText(Path, string.Empty); } } catch { }
        }

        public static string WriteCrashReportToDesktop(string source, Exception ex, string rawDetails = null)
        {
            try
            {
                Directory.CreateDirectory(LogDirectory);
                var fileName = $"RPF_Explorer_Crash_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.log";
                var crashPath = System.IO.Path.Combine(LogDirectory, fileName);

                var sb = new System.Text.StringBuilder(2048);
                sb.AppendLine("=== RPF Walker Crash Report ===");
                sb.AppendLine("Timestamp: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"));
                sb.AppendLine("Source: " + (string.IsNullOrWhiteSpace(source) ? "Unknown" : source));
                sb.AppendLine("AppDir: " + AppContext.BaseDirectory);
                sb.AppendLine("OS: " + Environment.OSVersion);
                sb.AppendLine(".NET Runtime: " + System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription);
                sb.AppendLine();

                if (ex != null)
                {
                    sb.AppendLine("--- Exception ---");
                    sb.AppendLine(ex.ToString());
                    sb.AppendLine();
                }
                else if (!string.IsNullOrWhiteSpace(rawDetails))
                {
                    sb.AppendLine("--- Details ---");
                    sb.AppendLine(rawDetails);
                    sb.AppendLine();
                }

                try
                {
                    if (File.Exists(Path))
                    {
                        var lines = File.ReadAllLines(Path);
                        var tailStart = Math.Max(0, lines.Length - 120);
                        sb.AppendLine("--- Recent rpf-wpf.log ---");
                        for (var i = tailStart; i < lines.Length; i++)
                        {
                            sb.AppendLine(lines[i]);
                        }
                    }
                }
                catch { }

                File.WriteAllText(crashPath, sb.ToString(), System.Text.Encoding.UTF8);
                Write("CRASH LOG WRITTEN: " + crashPath);
                return crashPath;
            }
            catch
            {
                return null;
            }
        }
    }
}
