using System;
using System.IO;

namespace CodeWalker
{
    public static class CrashLogger
    {
        private static readonly object lockObj = new object();
        private static readonly string logDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CodeWalker",
            "RpfExplorer");
        private static readonly string logPath = Path.Combine(logDirectory, "session.log");

        public static string LogPath => logPath;

        public static void Log(string message)
        {
            try
            {
                lock (lockObj)
                {
                    Directory.CreateDirectory(logDirectory);
                    string timestamp = DateTime.Now.ToString("HH:mm:ss.fff");
                    string logMessage = $"[{timestamp}] {message}";
                    File.AppendAllText(logPath, logMessage + Environment.NewLine);
                    System.Diagnostics.Debug.WriteLine(logMessage);
                }
            }
            catch
            {
            }
        }

        public static void Clear()
        {
            try
            {
                Directory.CreateDirectory(logDirectory);
                if (File.Exists(logPath))
                {
                    File.Delete(logPath);
                }
            }
            catch
            {
            }
        }
    }
}
