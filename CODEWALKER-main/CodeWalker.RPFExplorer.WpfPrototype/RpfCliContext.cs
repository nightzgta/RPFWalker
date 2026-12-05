using System;
using System.Collections.Generic;
using System.IO;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>
    /// Optional game context passed to rpfcli.  The context is deliberately
    /// separate from command construction so every backend operation receives
    /// the same key/decryption settings without duplicating option handling.
    /// </summary>
    internal sealed class RpfCliContext
    {
        public string GtaPath { get; }
        public bool IsGen9 { get; }

        public bool IsValid => !string.IsNullOrWhiteSpace(GtaPath) && Directory.Exists(GtaPath) &&
            (File.Exists(Path.Combine(GtaPath, IsGen9 ? "gta5_enhanced.exe" : "gta5.exe")) ||
             File.Exists(Path.Combine(GtaPath, "PlayGTAV.exe")));

        private RpfCliContext(string gtaPath, bool isGen9)
        {
            GtaPath = gtaPath;
            IsGen9 = isGen9;
        }

        public static RpfCliContext FromSettings(ExplorerSettings settings)
        {
            var path = settings?.GtaPath?.Trim();
            if (string.IsNullOrWhiteSpace(path)) return null;

            try { path = Path.GetFullPath(path); }
            catch (Exception) { return null; }
            if (!Directory.Exists(path)) return null;

            // Persisted settings from earlier WPF builds did not carry the Gen9
            // flag. Infer it when only the Enhanced executable is available.
            var enhanced = File.Exists(Path.Combine(path, "gta5_enhanced.exe"));
            var legacy = File.Exists(Path.Combine(path, "gta5.exe"));
            var isGen9 = settings.GtaGen9 || (enhanced && !legacy);
            var context = new RpfCliContext(path, isGen9);
            return context.IsValid ? context : null;
        }

        public void AppendArguments(IList<string> arguments)
        {
            if (!IsValid || HasOption(arguments, "--key") || HasOption(arguments, "--gta")) return;
            arguments.Add("--gta");
            arguments.Add(GtaPath);
            if (!HasOption(arguments, "--gen9") && IsGen9) arguments.Add("--gen9");
        }

        private static bool HasOption(IEnumerable<string> arguments, string option)
        {
            foreach (var argument in arguments)
            {
                if (string.Equals(argument, option, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }

    internal interface IRpfCliContextProvider
    {
        RpfCliContext GetContext();
    }

    internal sealed class ExplorerSettingsCliContextProvider : IRpfCliContextProvider
    {
        private readonly Func<ExplorerSettings> settingsAccessor;

        public ExplorerSettingsCliContextProvider(Func<ExplorerSettings> settingsAccessor)
        {
            this.settingsAccessor = settingsAccessor ?? throw new ArgumentNullException(nameof(settingsAccessor));
        }

        public RpfCliContext GetContext() => RpfCliContext.FromSettings(settingsAccessor());
    }
}
