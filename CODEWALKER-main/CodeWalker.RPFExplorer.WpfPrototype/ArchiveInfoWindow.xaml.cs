using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class ArchiveInfoWindow : Window
    {
        private readonly RpfArchiveInfo info;

        internal ArchiveInfoWindow(RpfArchiveInfo info, string formattedSize, bool isNestedArchive = false)
        {
            InitializeComponent();
            this.info = info ?? new RpfArchiveInfo();

            ArchiveNameText.Text = string.IsNullOrWhiteSpace(this.info.Name)
                ? Path.GetFileName(this.info.Path ?? "archive.rpf")
                : this.info.Name;

            var versionLabel = DecodeVersionLabel(this.info.Version);
            VersionText.Text = versionLabel;
            VersionPill.ToolTip = $"Raw magic/version: {this.info.Version} (0x{this.info.Version:X8})";

            var enc = string.IsNullOrWhiteSpace(this.info.Encryption) ? "UNKNOWN" : this.info.Encryption.Trim().ToUpperInvariant();
            EncryptionText.Text = enc;
            ApplyEncryptionStyle(enc);

            SizeValueText.Text = formattedSize ?? "0 B";
            SizeValueText.ToolTip = $"{this.info.FileSize:N0} байт";
            FilesValueText.Text = this.info.GrandTotalFiles.ToString("N0");
            FoldersValueText.Text = this.info.GrandTotalFolders.ToString("N0");
            NestedRpfValueText.Text = this.info.GrandTotalRpf.ToString("N0");
            ResourcesValueText.Text = this.info.ResourceCount.ToString("N0");
            RootEntriesValueText.Text = this.info.EntryCount.ToString("N0");

            ArchivePathBox.Text = this.info.Path ?? string.Empty;
            var canReveal = !isNestedArchive && !string.IsNullOrWhiteSpace(this.info.Path) && File.Exists(this.info.Path);
            RevealExplorerButton.Visibility = canReveal ? Visibility.Visible : Visibility.Collapsed;
            RevealExplorerButton.IsEnabled = canReveal;
        }

        private static string DecodeVersionLabel(long version)
        {
            var u = unchecked((uint)version);
            if (u == 0x52504637 || u == 0x37465052) return "RPF7";
            var b0 = (char)(u & 0xFF);
            var b1 = (char)((u >> 8) & 0xFF);
            var b2 = (char)((u >> 16) & 0xFF);
            var b3 = (char)((u >> 24) & 0xFF);
            if (IsAsciiPrintable(b0) && IsAsciiPrintable(b1) && IsAsciiPrintable(b2) && IsAsciiPrintable(b3))
            {
                return new string(new[] { b3, b2, b1, b0 });
            }
            return $"v{version}";
        }

        private static bool IsAsciiPrintable(char c) => c >= 32 && c <= 126;

        private void ApplyEncryptionStyle(string enc)
        {
            Color fg;
            Color bg;
            Color border;
            if (enc == "OPEN")
            {
                fg = Color.FromRgb(0x3F, 0xB9, 0x50);
                bg = Color.FromArgb(0x22, 0x3F, 0xB9, 0x50);
                border = Color.FromArgb(0x70, 0x3F, 0xB9, 0x50);
            }
            else if (enc == "NG")
            {
                fg = Color.FromRgb(0x58, 0xA6, 0xFF);
                bg = Color.FromArgb(0x22, 0x58, 0xA6, 0xFF);
                border = Color.FromArgb(0x70, 0x58, 0xA6, 0xFF);
            }
            else if (enc == "AES")
            {
                fg = Color.FromRgb(0xD2, 0x99, 0x22);
                bg = Color.FromArgb(0x22, 0xD2, 0x99, 0x22);
                border = Color.FromArgb(0x70, 0xD2, 0x99, 0x22);
            }
            else
            {
                fg = Color.FromRgb(0xA8, 0xB0, 0xBE);
                bg = Color.FromArgb(0x22, 0xA8, 0xB0, 0xBE);
                border = Color.FromArgb(0x50, 0xA8, 0xB0, 0xBE);
            }

            EncryptionText.Foreground = new SolidColorBrush(fg);
            EncryptionPill.Background = new SolidColorBrush(bg);
            EncryptionPill.BorderBrush = new SolidColorBrush(border);
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed) DragMove();
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape || e.Key == Key.Enter)
            {
                e.Handled = true;
                Close();
            }
        }

        private void CopyPath_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(info.Path)) return;
            Clipboard.SetText(info.Path);
            CopyPathButton.Content = "Скопировано ✓";
        }

        private void RevealExplorer_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(info.Path) || !File.Exists(info.Path)) return;
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{info.Path}\"") { UseShellExecute = true });
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();
    }
}
