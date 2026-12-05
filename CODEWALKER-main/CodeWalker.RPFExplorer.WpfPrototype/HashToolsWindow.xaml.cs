using CodeWalker.GameFiles;
using System;
using System.Globalization;
using System.Text;
using System.Windows;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class HashToolsWindow : Window
    {
        public HashToolsWindow()
        {
            InitializeComponent();
            UpdateHash();
            UpdateLookup();
        }

        private void InputBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => UpdateHash();
        private void Encoding_Checked(object sender, RoutedEventArgs e) => UpdateHash();

        private void UpdateHash()
        {
            if (HexText == null || SignedText == null || UnsignedText == null || StatusText == null) return;
            try
            {
                var encoding = AsciiRadio?.IsChecked == true ? JenkHashInputEncoding.ASCII : JenkHashInputEncoding.UTF8;
                var hash = new JenkHash(InputBox?.Text ?? string.Empty, encoding);
                HexText.Text = hash.HashHex;
                SignedText.Text = hash.HashInt.ToString(CultureInfo.InvariantCulture);
                UnsignedText.Text = hash.HashUint.ToString(CultureInfo.InvariantCulture);
                StatusText.Text = "Готово · " + encoding;
            }
            catch (Exception ex) { if (StatusText != null) StatusText.Text = "Ошибка генерации: " + ex.Message; }
        }

        private void LookupBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => UpdateLookup();

        private void UpdateLookup()
        {
            var text = LookupBox?.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(text)) { LookupResult.Text = string.Empty; return; }
            if (!TryParseHash(text, out var hash))
            {
                LookupResult.Text = "Некорректный хэш. Используйте 0xXXXXXXXX, unsigned или signed число.";
                return;
            }
            var sb = new StringBuilder();
            sb.AppendLine("Hash: 0x" + hash.ToString("X8", CultureInfo.InvariantCulture));
            sb.AppendLine("Signed: " + unchecked((int)hash));
            sb.AppendLine("Unsigned: " + hash);
            var match = JenkIndex.TryGetString(hash);
            sb.AppendLine(string.IsNullOrWhiteSpace(match) ? "JenkIndex: [нет совпадения]" : "JenkIndex: " + match);
            LookupResult.Text = sb.ToString();
        }

        private static bool TryParseHash(string value, out uint hash)
        {
            hash = 0;
            if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return uint.TryParse(value.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out hash);
            if (uint.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out hash)) return true;
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var signed)) { hash = unchecked((uint)signed); return true; }
            return false;
        }
    }
}
