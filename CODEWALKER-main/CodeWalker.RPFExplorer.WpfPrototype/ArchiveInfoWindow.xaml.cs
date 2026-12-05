using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class ArchiveInfoWindow : Window
    {
        private readonly string revealPath;

        internal ArchiveInfoWindow(RpfArchiveInfo info, string formattedSize, bool isNestedArchive = false)
        {
            InitializeComponent();
            info ??= new RpfArchiveInfo();

            ArchiveNameText.Text = string.IsNullOrWhiteSpace(info.Name)
                ? Path.GetFileName(info.Path ?? "archive.rpf")
                : info.Name;

            var versionLabel = DecodeVersionLabel(info.Version);
            VersionText.Text = versionLabel;
            VersionPill.ToolTip = $"Raw magic/version: {info.Version} (0x{info.Version:X8})";

            var enc = string.IsNullOrWhiteSpace(info.Encryption) ? "UNKNOWN" : info.Encryption.Trim().ToUpperInvariant();
            EncryptionText.Text = enc;
            ApplyEncryptionStyle(enc);

            SizeValueText.Text = formattedSize ?? "0 B";
            SizeValueText.ToolTip = $"{info.FileSize:N0} байт";
            FilesValueText.Text = info.GrandTotalFiles.ToString("N0");
            FoldersValueText.Text = info.GrandTotalFolders.ToString("N0");
            NestedRpfValueText.Text = info.GrandTotalRpf.ToString("N0");
            ResourcesValueText.Text = info.ResourceCount.ToString("N0");
            RootEntriesValueText.Text = info.EntryCount.ToString("N0");

            ArchivePathBox.Text = info.Path ?? string.Empty;
            revealPath = isNestedArchive ? null : info.Path;
            RevealExplorerButton.Visibility = File.Exists(revealPath) ? Visibility.Visible : Visibility.Collapsed;
        }

        internal ArchiveInfoWindow(string name, string extension, string path, string physicalPath,
            IEnumerable<FileMetadataField> basic, Func<CancellationToken, Task<IReadOnlyList<FileMetadataField>>> load)
        {
            InitializeComponent();
            Title = "Информация о файле";
            ArchiveNameText.Text = name;
            ArchiveNameText.ToolTip = name;
            VersionText.Text = string.IsNullOrEmpty(extension) ? "ФАЙЛ" : extension;
            EncryptionPill.Visibility = Visibility.Collapsed;
            ArchiveStats.Visibility = Visibility.Collapsed;
            FileStatsPanel.Visibility = Visibility.Visible;
            PathLabel.Text = "ПУТЬ К ФАЙЛУ";
            ArchivePathBox.Text = path;
            revealPath = physicalPath;
            RevealExplorerButton.Visibility = File.Exists(revealPath) ? Visibility.Visible : Visibility.Collapsed;
            var fields = new ObservableCollection<FileMetadataField>(basic);
            FileStats.ItemsSource = fields;
            var loading = new FileMetadataField("Метаданные", "Чтение…");
            fields.Add(loading);
            Loaded += async (_, _) =>
            {
                if (!fields.Contains(loading)) return;
                using var cancellation = new CancellationTokenSource();
                void CancelLoad(object sender, EventArgs args) => cancellation.Cancel();
                Closed += CancelLoad;
                try
                {
                    var details = await load(cancellation.Token);
                    if (cancellation.IsCancellationRequested) return;
                    fields.Remove(loading);
                    foreach (var detail in details) fields.Add(detail);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    AppLog.Write("FILE METADATA ERROR: " + ex.Message);
                    if (!cancellation.IsCancellationRequested)
                        fields[fields.IndexOf(loading)] = new FileMetadataField("Метаданные", "Не удалось прочитать содержимое");
                }
                finally { Closed -= CancelLoad; }
            };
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
            if (string.IsNullOrWhiteSpace(ArchivePathBox.Text)) return;
            Clipboard.SetText(ArchivePathBox.Text);
            CopyPathButton.Content = "Скопировано ✓";
        }

        private void RevealExplorer_Click(object sender, RoutedEventArgs e)
        {
            if (!File.Exists(revealPath)) return;
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{revealPath}\"") { UseShellExecute = true });
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();
    }
}
