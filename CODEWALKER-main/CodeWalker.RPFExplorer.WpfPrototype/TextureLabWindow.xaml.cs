using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class TextureLabWindow : Window
    {
        private readonly List<string> files = new List<string>();
        private readonly ToolPreferences preferences = ToolPreferences.Load();
        private CancellationTokenSource cancellation;

        public TextureLabWindow(IEnumerable<string> initialFiles = null)
        {
            InitializeComponent();
            OutputFolderBox.Text = preferences.TextureLabOutput ?? string.Empty;
            AddFiles(initialFiles ?? Array.Empty<string>());
            Closing += (_, __) => { cancellation?.Cancel(); preferences.TextureLabOutput = OutputFolderBox.Text.Trim(); preferences.Save(); };
        }

        private void AddFiles(IEnumerable<string> paths)
        {
            foreach (var path in paths.Where(IsSupported).Where(File.Exists))
                if (!files.Contains(path, StringComparer.OrdinalIgnoreCase)) files.Add(path);
            FilesList.ItemsSource = null; FilesList.ItemsSource = files;
            if (FilesList.SelectedIndex < 0 && files.Count > 0) FilesList.SelectedIndex = 0;
            if (string.IsNullOrWhiteSpace(OutputFolderBox.Text) && files.Count > 0)
                OutputFolderBox.Text = Path.Combine(Path.GetDirectoryName(files[0]) ?? Environment.CurrentDirectory, "TextureLab");
            StatusText.Text = files.Count + " файл(ов) в очереди";
        }

        private void AddFiles_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog { Multiselect = true, Filter = "Images|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tga;*.dds|All files|*.*" };
            if (dialog.ShowDialog(this) == true) AddFiles(dialog.FileNames);
        }

        private void Window_DragOver(object sender, DragEventArgs e) { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; }
        private void Window_Drop(object sender, DragEventArgs e)
        {
            if (!(e.Data.GetData(DataFormats.FileDrop) is string[] paths)) return;
            AddFiles(paths.SelectMany(path => Directory.Exists(path) ? Directory.EnumerateFiles(path, "*.*", SearchOption.TopDirectoryOnly) : new[] { path }));
        }

        private void Remove_Click(object sender, RoutedEventArgs e)
        {
            foreach (var item in FilesList.SelectedItems.Cast<string>().ToArray()) files.Remove(item);
            FilesList.ItemsSource = null; FilesList.ItemsSource = files; PreviewImage.Source = null;
            StatusText.Text = files.Count + " файл(ов) в очереди";
        }

        private void BrowseOutput_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFolderDialog { Title = "Папка для обработанных текстур", InitialDirectory = OutputFolderBox.Text };
            if (dialog.ShowDialog(this) == true) OutputFolderBox.Text = dialog.FolderName;
        }

        private void FilesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            PreviewImage.Source = null; PreviewHint.Visibility = Visibility.Visible;
            if (!(FilesList.SelectedItem is string path) || path.EndsWith(".dds", StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                using var stream = File.OpenRead(path); var image = new BitmapImage(); image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.StreamSource = stream; image.EndInit(); image.Freeze(); PreviewImage.Source = image; PreviewHint.Visibility = Visibility.Collapsed;
            }
            catch { PreviewHint.Text = "Превью этого формата недоступно"; }
        }

        private void OperationBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (Parameter1Label == null) return;
            var operation = SelectedTag(OperationBox);
            if (operation == "bump") SetParameters("Сила normal", "0.12", "Инвертировать Y", "1", false);
            else if (operation == "spec") SetParameters("Контраст", "3.0", "Яркость", "0.6", true);
            else if (operation == "background") SetParameters("Порог", "25", "Смягчение", "0.4", true);
            else SetParameters("Параметр 1", "0", "Параметр 2", "0", false);
        }

        private void SetParameters(string label1, string value1, string label2, string value2, bool enabled2)
        { Parameter1Label.Text = label1; Parameter1Box.Text = value1; Parameter2Label.Text = label2; Parameter2Box.Text = value2; Parameter2Box.IsEnabled = enabled2; }

        private async void Run_Click(object sender, RoutedEventArgs e)
        {
            if (files.Count == 0) { StatusText.Text = "Сначала добавьте изображения"; return; }
            var outputFolder = OutputFolderBox.Text.Trim(); if (string.IsNullOrEmpty(outputFolder)) { StatusText.Text = "Выберите папку вывода"; return; }
            if (!int.TryParse(WidthBox.Text, out var width) || width < 1 || !int.TryParse(HeightBox.Text, out var height) || height < 0) { StatusText.Text = "Проверьте размер"; return; }
            if (!float.TryParse(Parameter1Box.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var p1) || !float.TryParse(Parameter2Box.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var p2)) { StatusText.Text = "Проверьте параметры"; return; }
            Directory.CreateDirectory(outputFolder); cancellation = new CancellationTokenSource(); RunButton.IsEnabled = false; CancelButton.IsEnabled = true; Progress.Maximum = files.Count; Progress.Value = 0;
            var operation = SelectedTag(OperationBox); var format = SelectedTag(FormatBox); var errors = new List<string>();
            try { foreach (var input in files.ToArray())
            {
                cancellation.Token.ThrowIfCancellationRequested();
                var output = UniqueOutput(outputFolder, input, operation, format); StatusText.Text = "Обработка: " + Path.GetFileName(input);
                try { await RunConverterAsync(input, output, operation, width, height, p1, p2, format, cancellation.Token); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { errors.Add(Path.GetFileName(input) + ": " + ex.Message); }
                Progress.Value++;
            }
            StatusText.Text = errors.Count == 0 ? "Готово: " + files.Count + " файл(ов)" : "Готово с ошибками: " + errors.Count + " · " + string.Join("; ", errors.Take(2)); }
            catch (OperationCanceledException) { StatusText.Text = "Обработка отменена"; }
            finally { RunButton.IsEnabled = true; CancelButton.IsEnabled = false; cancellation.Dispose(); cancellation = null; }
        }

        internal static async Task RunConverterAsync(string input, string output, string operation, int width, int height, float p1, float p2, string format, CancellationToken token)
        {
            if (await Task.Run(() => InProcessYtdEditor.TryProcessTextureLab(input, output, operation, width, height, format), token))
            {
                return;
            }
            var args = new[] { "--texture-lab", input, output, operation, width.ToString(), height.ToString(), p1.ToString(CultureInfo.InvariantCulture), p2.ToString(CultureInfo.InvariantCulture), format };
            var start = new ProcessStartInfo { FileName = ConverterExecutable.Modern, UseShellExecute = false, CreateNoWindow = true, Arguments = string.Join(" ", args.Select(Quote)) };
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Texture converter не запущен"); using var registration = token.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch { } }); await process.WaitForExitAsync(token);
            if (process.ExitCode != 0) throw new InvalidOperationException("converter code " + process.ExitCode);
        }

        private void OpenFolder_Click(object sender, RoutedEventArgs e) { var path = OutputFolderBox.Text.Trim(); if (Directory.Exists(path)) Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true }); }
        private void Cancel_Click(object sender, RoutedEventArgs e) => cancellation?.Cancel();
        private static string SelectedTag(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty;
        private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";
        private static bool IsSupported(string path) { var extension = Path.GetExtension(path).ToLowerInvariant(); return new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tga", ".dds" }.Contains(extension); }
        private static string UniqueOutput(string folder, string input, string operation, string format)
        {
            var suffix = operation == "bump" ? "_normal" : operation == "spec" ? "_spec" : operation == "background" ? "_cutout" : operation == "resize" ? "_resized" : "_converted";
            var extension = format == "png" ? ".png" : ".dds"; var basePath = Path.Combine(folder, Path.GetFileNameWithoutExtension(input) + suffix + extension); var path = basePath; var index = 2;
            while (File.Exists(path)) path = Path.Combine(folder, Path.GetFileNameWithoutExtension(basePath) + "_" + index++ + extension); return path;
        }
    }
}
