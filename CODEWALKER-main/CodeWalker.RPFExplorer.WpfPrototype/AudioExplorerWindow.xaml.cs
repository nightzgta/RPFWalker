using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class AudioExplorerWindow : Window
    {
        private readonly List<AudioFile> files = new List<AudioFile>();
        private string root;

        public AudioExplorerWindow(string initialFolder = null)
        {
            InitializeComponent();
            if (!string.IsNullOrWhiteSpace(initialFolder) && Directory.Exists(initialFolder)) { root = initialFolder; RefreshFiles(); }
        }

        private void Browse_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFolderDialog { Title = "Папка GTA V", InitialDirectory = root };
            if (dialog.ShowDialog(this) == true) { root = dialog.FolderName; RefreshFiles(); }
        }

        private void Refresh_Click(object sender, RoutedEventArgs e) { if (Directory.Exists(root)) RefreshFiles(); }

        private void RefreshFiles()
        {
            files.Clear();
            try
            {
                foreach (var path in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
                {
                    var extension = Path.GetExtension(path);
                    if (!extension.Equals(".awc", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".rel", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".dat", StringComparison.OrdinalIgnoreCase)) continue;
                    var info = new FileInfo(path); files.Add(new AudioFile(path, extension.TrimStart('.').ToUpperInvariant(), info.Length));
                }
                files.Sort((a, b) => string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase));
                ApplyFilter(); StatusText.Text = $"Найдено файлов: {files.Count} · {root}";
            }
            catch (Exception ex) { StatusText.Text = "Ошибка поиска: " + ex.Message; }
        }

        private void FilterBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();
        private void ApplyFilter()
        {
            var filter = FilterBox?.Text?.Trim() ?? string.Empty;
            FilesList.ItemsSource = files.Where(item => string.IsNullOrEmpty(filter) || item.Path.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (FilesList.SelectedIndex < 0 && FilesList.Items.Count > 0) FilesList.SelectedIndex = 0;
        }

        private void FilesList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => OpenSelected();
        private void OpenSelected_Click(object sender, RoutedEventArgs e) => OpenSelected();
        private void OpenSelected()
        {
            if (!(FilesList.SelectedItem is AudioFile item) || !File.Exists(item.Path)) return;
            var name = Path.GetFileName(item.Path);
            if (item.Extension == "AWC") new AudioViewerWindow(item.Path, name) { Owner = this }.Show();
            else new RelViewerWindow(item.Path, name) { Owner = this }.Show();
        }

        private void FilesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!(FilesList.SelectedItem is AudioFile item)) { SelectedText.Text = "Выберите файл слева"; DetailText.Text = string.Empty; return; }
            SelectedText.Text = Path.GetFileName(item.Path); DetailText.Text = item.Extension + " · " + FormatSize(item.Bytes) + Environment.NewLine + item.Path;
        }

        private static string FormatSize(long bytes) => bytes < 1024 ? bytes + " B" : bytes < 1048576 ? (bytes / 1024d).ToString("0.#") + " KB" : (bytes / 1048576d).ToString("0.#") + " MB";
        private sealed class AudioFile
        {
            public AudioFile(string path, string extension, long bytes) { Path = path; Extension = extension; Bytes = bytes; }
            public string Path { get; } public string Extension { get; } public long Bytes { get; }
            public override string ToString() => System.IO.Path.GetFileName(Path) + "  ·  " + Extension;
        }
    }
}
