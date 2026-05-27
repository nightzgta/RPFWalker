using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace CodeWalker.Localization
{
    public static class UiText
    {
        private static readonly object SyncRoot = new object();
        private static Dictionary<string, string> values;

        public static string T(string key, string fallback)
        {
            EnsureLoaded();
            if (string.IsNullOrWhiteSpace(key)) return fallback ?? string.Empty;

            lock (SyncRoot)
            {
                if (values != null && values.TryGetValue(key, out var value))
                {
                    return value;
                }
            }

            return fallback ?? string.Empty;
        }

        private static void EnsureLoaded()
        {
            if (values != null) return;

            lock (SyncRoot)
            {
                if (values != null) return;
                values = LoadFile();
            }
        }

        private static Dictionary<string, string> LoadFile()
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var path = GetLocalizationPath();
            if (!File.Exists(path)) return result;

            foreach (var rawLine in File.ReadAllLines(path, Encoding.UTF8))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;

                var separator = line.IndexOf('=');
                if (separator <= 0) continue;

                var key = line.Substring(0, separator).Trim();
                var value = line.Substring(separator + 1).Trim();
                if (key.Length == 0) continue;

                result[key] = value
                    .Replace("\\n", Environment.NewLine)
                    .Replace("\\t", "\t");
            }

            return result;
        }

        private static string GetLocalizationPath()
        {
            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "localization", "ru-RU.txt");
        }
    }
}
