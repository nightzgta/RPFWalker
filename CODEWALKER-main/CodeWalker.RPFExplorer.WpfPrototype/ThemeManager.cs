using Microsoft.Win32;
using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal static class ThemeManager
    {
        private const int DwmUseImmersiveDarkMode = 20;
        private const int DwmUseImmersiveDarkModeLegacy = 19;
        private const int DwmWindowCornerPreference = 33;
        private const int DwmCornerRound = 2;

        public static string CurrentMode { get; private set; } = "Dark";
        public static bool IsDarkTheme { get; private set; } = true;

        public static string NormalizeMode(string mode) =>
            string.Equals(mode, "Light", StringComparison.OrdinalIgnoreCase) ? "Light" :
            string.Equals(mode, "System", StringComparison.OrdinalIgnoreCase) ? "System" : "Dark";

        public static void Apply(string mode) =>
            Apply(mode, ExplorerSettings.Current?.AccentColorHex, ExplorerSettings.Current?.ListDensity, ExplorerSettings.Current?.UiFontSize ?? 12.5);

        public static void Apply(string mode, string accentHex, string listDensity = null, double uiFontSize = 12.5)
        {
            var resolved = NormalizeMode(mode);
            CurrentMode = resolved;
            var isDark = resolved == "Light" ? false : resolved == "System" ? ResolveSystemIsDark() : true;
            IsDarkTheme = isDark;

            if (Application.Current == null) return;
            var merged = Application.Current.Resources.MergedDictionaries;
            var assemblyName = typeof(ThemeManager).Assembly.GetName().Name;
            var relativePath = isDark ? "Themes/FluentTokens.Dark.xaml" : "Themes/FluentTokens.Light.xaml";
            var targetUri = new Uri($"/{assemblyName};component/{relativePath}", UriKind.Relative);

            var existingIndex = -1;
            for (var i = 0; i < merged.Count; i++)
            {
                var src = merged[i].Source?.OriginalString ?? string.Empty;
                if (src.IndexOf("FluentTokens.", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    existingIndex = i;
                    break;
                }
            }

            var nextTokens = new ResourceDictionary { Source = targetUri };
            if (existingIndex >= 0)
            {
                merged[existingIndex] = nextTokens;
            }
            else
            {
                merged.Insert(0, nextTokens);
            }

            for (var i = 0; i < merged.Count; i++)
            {
                var src = merged[i].Source?.OriginalString ?? string.Empty;
                if (src.IndexOf("FluentEditors.xaml", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    merged[i] = new ResourceDictionary
                    {
                        Source = new Uri($"/{assemblyName};component/Themes/FluentEditors.xaml", UriKind.Relative)
                    };
                    break;
                }
            }

            ApplyAccent(accentHex, isDark);
            ApplyVisualScale(listDensity ?? ExplorerSettings.Current?.ListDensity, uiFontSize);

            foreach (var window in Application.Current.Windows.OfType<Window>().ToArray())
            {
                ApplyWindowChrome(window);
            }
        }

        public static Color ParseAccentOrDefault(string accentHex)
        {
            if (!string.IsNullOrWhiteSpace(accentHex))
            {
                var text = accentHex.Trim();
                if (!text.StartsWith("#", StringComparison.Ordinal)) text = "#" + text;
                try
                {
                    if (ColorConverter.ConvertFromString(text) is Color c)
                        return Color.FromRgb(c.R, c.G, c.B);
                }
                catch { }
            }
            return Color.FromRgb(0x00, 0x4D, 0xE2);
        }

        public static void ApplyAccent(string accentHex, bool isDark)
        {
            if (Application.Current == null) return;
            var baseColor = ParseAccentOrDefault(accentHex);
            var hoverColor = Blend(baseColor, Colors.White, isDark ? 0.24 : 0.18);
            var pressedColor = Blend(baseColor, Colors.Black, 0.24);
            var softBase = isDark ? Color.FromRgb(0x18, 0x19, 0x1D) : Colors.White;
            var selBase = isDark ? Color.FromRgb(0x14, 0x17, 0x20) : Colors.White;
            var softColor = Blend(softBase, baseColor, isDark ? 0.18 : 0.12);
            var selColor = Blend(selBase, baseColor, isDark ? 0.30 : 0.19);
            var selBorderColor = Blend(selBase, baseColor, isDark ? 0.68 : 0.48);
            var selInactiveColor = Blend(selBase, baseColor, isDark ? 0.18 : 0.11);
            var selInactiveBorderColor = Blend(selBase, baseColor, isDark ? 0.42 : 0.28);
            var groupHeaderColor = isDark ? Blend(baseColor, Colors.White, 0.38) : Blend(baseColor, Colors.Black, 0.16);
            var lum = 0.2126 * baseColor.R + 0.7152 * baseColor.G + 0.0722 * baseColor.B;
            var fgColor = lum > 175 ? Color.FromRgb(0x12, 0x14, 0x1A) : Colors.White;

            var res = Application.Current.Resources;
            res["Accent"] = FrozenBrush(baseColor);
            res["AccentHover"] = FrozenBrush(hoverColor);
            res["AccentPressed"] = FrozenBrush(pressedColor);
            res["AccentSoft"] = FrozenBrush(softColor);
            res["AccentSelection"] = FrozenBrush(selColor);
            res["AccentSelectionBorder"] = FrozenBrush(selBorderColor);
            res["AccentSelectionInactive"] = FrozenBrush(selInactiveColor);
            res["AccentSelectionInactiveBorder"] = FrozenBrush(selInactiveBorderColor);
            res["SelectionForeground"] = FrozenBrush(isDark ? Colors.White : Color.FromRgb(0x16, 0x18, 0x1D));
            res["GroupHeaderText"] = FrozenBrush(groupHeaderColor);
            res["AccentForeground"] = FrozenBrush(fgColor);
            res["ScrollThumbHover"] = FrozenBrush(isDark ? baseColor : Blend(Color.FromRgb(0x8B, 0x94, 0xA6), baseColor, 0.65));
        }

        public static void ApplyVisualScale(string listDensity, double uiFontSize)
        {
            if (Application.Current == null) return;
            var clampedFont = Math.Clamp(uiFontSize, 11.0, 15.0);
            var rowFont = Math.Round(Math.Clamp(clampedFont - 1.0, 10.0, 15.0), 1);
            var rowHeight = string.Equals(listDensity, "Compact", StringComparison.OrdinalIgnoreCase) ? 22.0
                : string.Equals(listDensity, "Comfortable", StringComparison.OrdinalIgnoreCase) ? 32.0
                : 26.0;
            Application.Current.Resources["ExplorerRowFontSize"] = rowFont;
            Application.Current.Resources["ExplorerRowHeight"] = rowHeight;
        }

        private static SolidColorBrush FrozenBrush(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private static Color Blend(Color from, Color to, double t)
        {
            t = Math.Clamp(t, 0.0, 1.0);
            byte Mix(byte a, byte b) => (byte)Math.Clamp((int)Math.Round(a + (b - a) * t), 0, 255);
            return Color.FromRgb(Mix(from.R, to.R), Mix(from.G, to.G), Mix(from.B, to.B));
        }

        public static void ApplyWindowChrome(Window window)
        {
            if (window == null) return;
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return;

            var dark = IsDarkTheme ? 1 : 0;
            try
            {
                if (DwmSetWindowAttribute(handle, DwmUseImmersiveDarkMode, ref dark, sizeof(int)) != 0)
                {
                    DwmSetWindowAttribute(handle, DwmUseImmersiveDarkModeLegacy, ref dark, sizeof(int));
                }

                var corner = DwmCornerRound;
                DwmSetWindowAttribute(handle, DwmWindowCornerPreference, ref corner, sizeof(int));
            }
            catch
            {
                // Ignore DWM attribute failures on older OS builds or non-DWM surfaces.
            }
        }

        private static bool ResolveSystemIsDark()
        {
            if (SystemParameters.HighContrast) return false;
            try
            {
                using var personalize = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                if (personalize?.GetValue("AppsUseLightTheme") is int appsUseLight)
                {
                    return appsUseLight == 0;
                }
            }
            catch
            {
            }
            return true;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    }
}
