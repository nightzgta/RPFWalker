using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal sealed class FbxImportItem : INotifyPropertyChanged
    {
        private string status = "Ожидает";
        public string SourcePath { get; }
        public string DisplayName => Path.GetFileName(SourcePath);
        public string OutputName => Path.GetFileNameWithoutExtension(SourcePath) + ".ydr";
        public string Status { get => status; set { if (status == value) return; status = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status))); } }
        public event PropertyChangedEventHandler PropertyChanged;
        public FbxImportItem(string path) { SourcePath = path; }
    }

    public partial class FbxImportWindow : Window
    {
        private readonly Func<string, byte[], Task> saveCallback;
        private readonly ObservableCollection<FbxImportItem> items = new ObservableCollection<FbxImportItem>();
        private CancellationTokenSource cancellation;
        private bool running;

        public FbxImportWindow(IEnumerable<string> sourcePaths, Func<string, byte[], Task> saveCallback = null)
        {
            InitializeComponent();
            this.saveCallback = saveCallback;
            FilesList.ItemsSource = items;
            AddPaths(sourcePaths);
            if (items.Count == 0) AddFiles_Click(this, new RoutedEventArgs());
        }

        private void AddPaths(IEnumerable<string> paths)
        {
            foreach (var path in paths ?? Array.Empty<string>())
            {
                if (!File.Exists(path) || !path.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase)) continue;
                if (items.Any(item => string.Equals(item.SourcePath, path, StringComparison.OrdinalIgnoreCase))) continue;
                items.Add(new FbxImportItem(Path.GetFullPath(path)));
            }
            StatusText.Text = items.Count == 0 ? "Добавьте хотя бы один FBX-файл" : items.Count + " файл(ов) готово к конвертации";
        }

        private void AddFiles_Click(object sender, RoutedEventArgs e)
        {
            if (running) return;
            var dialog = new OpenFileDialog { Filter = "FBX files|*.fbx|All files|*.*", Multiselect = true, Title = "Выберите FBX-файлы" };
            if (dialog.ShowDialog(this) == true) AddPaths(dialog.FileNames);
        }

        private void RemoveFile_Click(object sender, RoutedEventArgs e)
        {
            if (running || !(FilesList.SelectedItem is FbxImportItem item)) return;
            items.Remove(item);
            StatusText.Text = items.Count + " файл(ов) готово к конвертации";
        }

        private async void Import_Click(object sender, RoutedEventArgs e)
        {
            if (running || items.Count == 0) return;
            running = true; cancellation = new CancellationTokenSource();
            ImportButton.IsEnabled = false; CancelButton.Content = "Отмена";
            var succeeded = 0; var failed = 0;
            try
            {
                var invert = InvertVCheck.IsChecked != false;
                foreach (var item in items.ToList())
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    item.Status = "Конвертация…"; StatusText.Text = "Конвертация " + item.DisplayName + "…";
                    try
                    {
                        var result = await Task.Run(() => Convert(item.SourcePath, invert), cancellation.Token);
                        if (saveCallback != null) await saveCallback(result.FileName, result.Data);
                        else
                        {
                            var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "RpfExplorer-FbxImport");
                            Directory.CreateDirectory(fallback); File.WriteAllBytes(Path.Combine(fallback, result.FileName), result.Data);
                        }
                        item.Status = "Импортирован"; succeeded++;
                    }
                    catch (OperationCanceledException) { item.Status = "Отменён"; throw; }
                    catch (Exception ex) { item.Status = "Ошибка: " + ex.Message; failed++; AppLog.Write("FBX IMPORT FAIL " + item.SourcePath + ": " + ex); }
                }
                StatusText.Text = "Готово: " + succeeded + " успешно" + (failed > 0 ? ", ошибок: " + failed : string.Empty);
                if (failed == 0) DialogResult = true;
            }
            catch (OperationCanceledException) { StatusText.Text = "Импорт отменён"; }
            finally { running = false; cancellation?.Dispose(); cancellation = null; ImportButton.IsEnabled = true; CancelButton.Content = "Закрыть"; }
        }

        private static FbxResult Convert(string path, bool invertV)
        {
            var bytes = File.ReadAllBytes(path);
            var converter = new CodeWalker.FbxConverter { InvertTexcoordV = invertV };
            var name = Path.GetFileNameWithoutExtension(path);
            var ydr = converter.ConvertToYdr(name, bytes);
            if (ydr == null) throw new InvalidDataException("FBX не содержит поддерживаемую модель или повреждён");
            return new FbxResult(name + ".ydr", ydr.Save());
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            if (running) { cancellation?.Cancel(); return; }
            Close();
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            if (running) { cancellation?.Cancel(); e.Cancel = true; }
        }

        private sealed class FbxResult
        {
            public string FileName { get; }
            public byte[] Data { get; }
            public FbxResult(string fileName, byte[] data) { FileName = fileName; Data = data; }
        }
    }
}
