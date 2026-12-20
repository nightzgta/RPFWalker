using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class BinarySearchWindow : Window
    {
        private CancellationTokenSource cancellation;
        public BinarySearchWindow() { InitializeComponent(); Closing += (_, __) => cancellation?.Cancel(); }

        private void PickFile_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog { Filter = "Все файлы|*.*", CheckFileExists = true };
            if (dialog.ShowDialog(this) == true) RootBox.Text = dialog.FileName;
        }
        private void PickFolder_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFolderDialog { InitialDirectory = Directory.Exists(RootBox.Text) ? RootBox.Text : null };
            if (dialog.ShowDialog(this) == true) RootBox.Text = dialog.FolderName;
        }
        private async void Search_Click(object sender, RoutedEventArgs e)
        {
            if (cancellation != null) return;
            var root = RootBox.Text.Trim();
            if (!File.Exists(root) && !Directory.Exists(root)) { StatusText.Text = "Выберите существующий файл или каталог."; return; }
            if (!TryParsePattern(PatternBox.Text, HexMode.IsChecked == true, out var pattern, out var error)) { StatusText.Text = error; return; }
            var limit = 500;
            if (!int.TryParse(LimitBox.Text, out limit) || limit < 1) limit = 500;
            var recursive = RecursiveCheck.IsChecked == true;
            var reverse = ReverseCheck.IsChecked == true;
            cancellation = new CancellationTokenSource();
            SearchButton.IsEnabled = false; CancelButton.IsEnabled = true; ResultsList.Items.Clear();
            try
            {
                var token = cancellation.Token;
                var progress = new Progress<string>(path => StatusText.Text = "Поиск: " + path);
                var result = await Task.Run(() => BinarySearchService.Search(root, pattern, recursive, reverse, limit, token, progress));
                foreach (var line in result.Lines) ResultsList.Items.Add(line);
                foreach (var errorLine in result.Errors) ResultsList.Items.Add("Ошибка: " + errorLine);
                StatusText.Text = (result.Canceled ? "Отменено. " : string.Empty) + $"Найдено {result.Count:N0} · файлов {result.FilesScanned:N0} · ошибок {result.ErrorCount}" +
                    (result.Truncated ? $" · показаны первые {limit}" : string.Empty);
            }
            catch (OperationCanceledException) { StatusText.Text = "Поиск отменён."; }
            catch (Exception ex) { StatusText.Text = "Ошибка поиска: " + ex.Message; }
            finally { cancellation.Dispose(); cancellation = null; SearchButton.IsEnabled = true; CancelButton.IsEnabled = false; }
        }
        private void Cancel_Click(object sender, RoutedEventArgs e) => cancellation?.Cancel();

        internal static bool TryParsePattern(string text, bool hex, out byte[] bytes, out string error)
        {
            bytes = null; error = null; text = text ?? string.Empty;
            if (text.Length == 0) { error = "Введите текст или hex-последовательность."; return false; }
            if (!hex) { bytes = System.Text.Encoding.UTF8.GetBytes(text); return true; }
            var compact = new string(text.Where(c => !char.IsWhiteSpace(c) && c != '-' && c != ':').ToArray());
            if (compact.Length == 0 || compact.Length % 2 != 0) { error = "Hex должен содержать целое число байт."; return false; }
            try { bytes = Enumerable.Range(0, compact.Length / 2).Select(i => Convert.ToByte(compact.Substring(i * 2, 2), 16)).ToArray(); return true; }
            catch { error = "Некорректная hex-последовательность."; return false; }
        }
    }
}
