using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>
    /// The RPF Walker shortcuts are kept as data so they can be edited without
    /// changing the command routing code. Gesture text is intentionally the
    /// standard WPF form (for example, "Ctrl+Shift+F").
    /// </summary>
    internal static class ExplorerKeyBindings
    {
        private static readonly IReadOnlyDictionary<string, string> Defaults =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Refresh"] = "F5", ["Back"] = "Alt+Left", ["BackspaceBack"] = "Backspace", ["Forward"] = "Alt+Right", ["Up"] = "Alt+Up",
                ["FocusAddress"] = "Ctrl+L", ["SearchAll"] = "Ctrl+Shift+F", ["OpenSelected"] = "Enter",
                ["Rename"] = "F2", ["Delete"] = "Delete", ["OpenArchive"] = "Ctrl+O", ["Extract"] = "Ctrl+E",
                ["Copy"] = "Ctrl+C", ["Cut"] = "Ctrl+X", ["Paste"] = "Ctrl+V", ["SelectAll"] = "Ctrl+A",
                ["CreateDirectory"] = "Ctrl+Shift+N", ["ImportFile"] = "Ctrl+I", ["ImportXml"] = "Shift+Insert",
                ["Cancel"] = "Escape"
            };

        public static IReadOnlyDictionary<string, string> GetDefaults() => Defaults;

        public static string GetGesture(ExplorerSettings settings, string command)
        {
            if (settings?.KeyBindings != null && settings.KeyBindings.TryGetValue(command, out var value) &&
                !string.IsNullOrWhiteSpace(value) && TryParse(value, out _)) return value.Trim();
            return Defaults.TryGetValue(command, out var fallback) ? fallback : string.Empty;
        }

        public static void Normalize(ExplorerSettings settings)
        {
            if (settings == null) return;
            settings.KeyBindings ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in Defaults)
                settings.KeyBindings[item.Key] = GetGesture(settings, item.Key);
        }

        public static bool TryParse(string text, out KeyGesture gesture)
        {
            gesture = null;
            if (string.IsNullOrWhiteSpace(text)) return false;
            try
            {
                var converter = new KeyGestureConverter();
                gesture = converter.ConvertFromInvariantString(text.Trim()) as KeyGesture;
                return gesture != null && gesture.Key != Key.None;
            }
            catch { return false; }
        }

        public static bool Matches(KeyEventArgs e, string text)
        {
            if (e == null || !TryParse(text, out var gesture)) return false;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            return key == gesture.Key && (e.KeyboardDevice?.Modifiers ?? Keyboard.Modifiers) == gesture.Modifiers;
        }

        public static string Format(Key key, ModifierKeys modifiers)
        {
            var gesture = new KeyGesture(key, modifiers);
            return gesture.GetDisplayStringForCulture(System.Globalization.CultureInfo.InvariantCulture);
        }

        public static IReadOnlyList<string> Commands() => Defaults.Keys.OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
