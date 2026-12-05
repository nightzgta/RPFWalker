using CodeWalker.Tools;
using CodeWalker.GameFiles;
using CodeWalker.Core.Utils;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System.Windows;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class ToolHubWindow : Window
    {
        private readonly List<string> armorTextures = new List<string>();
        private CancellationTokenSource toolCancellation;
        private readonly ToolPreferences preferences = ToolPreferences.Load();
        private readonly RpfCliBackend backend = new RpfCliBackend();
        public ToolHubWindow()
        {
            InitializeComponent();
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            WeatherOutputBox.Text = string.IsNullOrWhiteSpace(preferences.WeatherOutput) ? Path.Combine(desktop, "Weather XML") : preferences.WeatherOutput; ArmorOutputBox.Text = string.IsNullOrWhiteSpace(preferences.ArmorOutput) ? Path.Combine(desktop, "Armor Packs") : preferences.ArmorOutput;
            BatchExtractOutputBox.Text = string.IsNullOrWhiteSpace(preferences.BatchExtractOutput) ? Path.Combine(desktop, "RPF Extract") : preferences.BatchExtractOutput;
            BatchExtractRootBox.Text = preferences.BatchExtractRoot ?? string.Empty;
            ConvertInputBox.Text = preferences.ConvertInput ?? string.Empty;
            ConvertOutputBox.Text = string.IsNullOrWhiteSpace(preferences.ConvertOutput) ? Path.Combine(desktop, "Gen9 Converted") : preferences.ConvertOutput;
            ConvertSubfoldersCheck.IsChecked = preferences.ConvertSubfolders;
            ConvertOverwriteCheck.IsChecked = preferences.ConvertOverwrite;
            ConvertCopyCheck.IsChecked = preferences.ConvertCopyUnconverted;
            WeatherList.ItemsSource = WeatherTool.WeatherNames.Select(name => new WeatherChoice { Name = name, Selected = true }).ToList();
            ArmorGrid.ItemsSource = ArmorCatalog.Items.Select(item => new ArmorChoice { Definition = item }).ToList();
            Closing += (_, __) => { preferences.WeatherOutput = WeatherOutputBox.Text.Trim(); preferences.ArmorOutput = ArmorOutputBox.Text.Trim(); preferences.BatchExtractRoot = BatchExtractRootBox.Text.Trim(); preferences.BatchExtractOutput = BatchExtractOutputBox.Text.Trim(); preferences.ConvertInput = ConvertInputBox.Text.Trim(); preferences.ConvertOutput = ConvertOutputBox.Text.Trim(); preferences.ConvertSubfolders = ConvertSubfoldersCheck.IsChecked == true; preferences.ConvertOverwrite = ConvertOverwriteCheck.IsChecked == true; preferences.ConvertCopyUnconverted = ConvertCopyCheck.IsChecked == true; preferences.Save(); };
        }

        private void WeatherSource_Click(object sender, RoutedEventArgs e) => PickFile(WeatherSourceBox, "Weather XML|*.xml");
        private void ArmorModel_Click(object sender, RoutedEventArgs e) => PickFile(ArmorModelBox, "Model YDD|*.ydd");
        private void ArmorTexture_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog { Filter = "Texture YTD|*.ytd", Multiselect = true };
            if (dialog.ShowDialog(this) != true) return;
            foreach (var path in dialog.FileNames) if (!armorTextures.Contains(path, StringComparer.OrdinalIgnoreCase)) armorTextures.Add(path);
            ArmorTextureBox.Text = string.Join("; ", armorTextures.Select(Path.GetFileName));
        }
        private void WeatherOutput_Click(object sender, RoutedEventArgs e) => PickFolder(WeatherOutputBox);
        private void ArmorOutput_Click(object sender, RoutedEventArgs e) => PickFolder(ArmorOutputBox);
        private void BatchExtractRpf_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog { Filter = "RPF archive|*.rpf", CheckFileExists = true };
            if (dialog.ShowDialog(this) == true) BatchExtractRootBox.Text = dialog.FileName;
        }
        private void BatchExtractRoot_Click(object sender, RoutedEventArgs e) => PickFolder(BatchExtractRootBox);
        private void BatchExtractOutput_Click(object sender, RoutedEventArgs e) => PickFolder(BatchExtractOutputBox);
        private void ConvertInput_Click(object sender, RoutedEventArgs e) => PickFolder(ConvertInputBox);
        private void ConvertOutput_Click(object sender, RoutedEventArgs e) => PickFolder(ConvertOutputBox);
        private void Window_DragOver(object sender, DragEventArgs e) { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; }
        private void Window_Drop(object sender, DragEventArgs e)
        {
            if (!(e.Data.GetData(DataFormats.FileDrop) is string[] paths)) return; var files = paths.Where(File.Exists).ToArray();
            if (ToolsTabs.SelectedIndex == 0) { var xml = files.FirstOrDefault(path => path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)); if (xml != null) WeatherSourceBox.Text = xml; }
            else if (ToolsTabs.SelectedIndex == 1) { var ydd = files.FirstOrDefault(path => path.EndsWith(".ydd", StringComparison.OrdinalIgnoreCase)); if (ydd != null) ArmorModelBox.Text = ydd; foreach (var ytd in files.Where(path => path.EndsWith(".ytd", StringComparison.OrdinalIgnoreCase))) if (!armorTextures.Contains(ytd, StringComparer.OrdinalIgnoreCase)) armorTextures.Add(ytd); ArmorTextureBox.Text = string.Join("; ", armorTextures.Select(Path.GetFileName)); }
            else if (ToolsTabs.SelectedIndex == 3) { var folder = paths.FirstOrDefault(Directory.Exists); if (folder != null) ConvertInputBox.Text = folder; }
        }

        private void ConvertAssets_Click(object sender, RoutedEventArgs e)
        {
            if (ConvertButton.IsEnabled == false) return;
            var input = ConvertInputBox.Text.Trim();
            var output = ConvertOutputBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(input) || !Directory.Exists(input)) { StatusText.Text = "Convert Assets: выберите существующую исходную папку."; return; }
            if (string.IsNullOrWhiteSpace(output)) { StatusText.Text = "Convert Assets: укажите папку вывода."; return; }
            try
            {
                var fullInput = Path.GetFullPath(input).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var fullOutput = Path.GetFullPath(output).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(fullInput, fullOutput, StringComparison.OrdinalIgnoreCase)) { StatusText.Text = "Convert Assets: исходная и выходная папки должны отличаться."; return; }
                if (!Directory.Exists(fullOutput))
                {
                    var create = MessageBox.Show(this, "Папка вывода не существует. Создать её?", "Convert Assets", MessageBoxButton.YesNo, MessageBoxImage.Question);
                    if (create != MessageBoxResult.Yes) return;
                    Directory.CreateDirectory(fullOutput);
                }
            }
            catch (Exception ex) { StatusText.Text = "Convert Assets: неверный путь · " + ex.Message; return; }

            ConvertLogBox.Clear();
            ConvertButton.IsEnabled = false;
            ConvertProgressBar.Visibility = Visibility.Visible;
            ConvertProgressBar.Value = 0;
            StatusText.Text = "Convert Assets: подготовка…";
            var converter = new Gen9Converter
            {
                InputFolder = input,
                OutputFolder = output,
                ProcessSubfolders = ConvertSubfoldersCheck.IsChecked == true,
                OverwriteExisting = ConvertOverwriteCheck.IsChecked == true,
                CopyUnconverted = ConvertCopyCheck.IsChecked == true,
                QuestionFunc = (message, title) => MessageBox.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes,
                ErrorAction = message => Dispatcher.BeginInvoke(new Action(() => ConvertFailed(message))),
                LogAction = message => Dispatcher.BeginInvoke(new Action(() => AppendConvertLog(message))),
                ProgressAction = value => Dispatcher.BeginInvoke(new Action(() => ConvertProgressBar.Value = Math.Max(0, Math.Min(1, value)))),
                StartStopAction = start => Dispatcher.BeginInvoke(new Action(() => SetConvertRunning(start)))
            };
            try { converter.Convert(); }
            catch (Exception ex) { ConvertFailed(ex.Message); }
        }

        private void AppendConvertLog(string message)
        {
            if (!IsVisible) return;
            ConvertLogBox.AppendText(message + Environment.NewLine);
            ConvertLogBox.ScrollToEnd();
            StatusText.Text = message;
        }

        private void SetConvertRunning(bool running)
        {
            ConvertButton.IsEnabled = !running;
            ConvertProgressBar.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
            if (!running) { ConvertProgressBar.Value = 1; StatusText.Text = "Convert Assets: завершено"; }
            else StatusText.Text = "Convert Assets: выполняется…";
        }

        private void ConvertFailed(string message)
        {
            ConvertButton.IsEnabled = true;
            ConvertProgressBar.Visibility = Visibility.Collapsed;
            StatusText.Text = "Convert Assets: " + message;
            AppendConvertLog("ERROR: " + message);
        }

        private async void GenerateWeather_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var source = WeatherSourceBox.Text.Trim(); var output = WeatherOutputBox.Text.Trim(); if (!File.Exists(source)) throw new FileNotFoundException("Выберите исходный weather XML.");
                var text = File.ReadAllText(source); if (!WeatherTool.LooksLikeWeatherXml(text)) throw new InvalidDataException("В XML не найден токен EXTRASUNNY.");
                var selected = new HashSet<string>(((IEnumerable<WeatherChoice>)WeatherList.ItemsSource).Where(item => item.Selected).Select(item => item.Name)); StatusText.Text = "Создание weather XML…";
                var count = await Task.Run(() => { Directory.CreateDirectory(output); var written = 0; foreach (var file in WeatherTool.Generate(text).Where(file => selected.Contains(file.WeatherName))) { File.WriteAllText(Path.Combine(output, file.FileName), file.Content); written++; } return written; });
                StatusText.Text = "Weather: создано " + count + " XML · " + output;
            }
            catch (Exception ex) { StatusText.Text = "Weather error: " + ex.Message; }
        }

        private async void GenerateArmor_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var model = ArmorModelBox.Text.Trim(); var pack = ArmorPackBox.Text.Trim(); var output = ArmorOutputBox.Text.Trim();
                if (!File.Exists(model) || !model.EndsWith(".ydd", StringComparison.OrdinalIgnoreCase)) throw new FileNotFoundException("Выберите модель YDD.");
                if (armorTextures.Count == 0 || armorTextures.Any(texture => !File.Exists(texture))) throw new FileNotFoundException("Добавьте расцветки YTD.");
                if (string.IsNullOrWhiteSpace(pack) || pack.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new InvalidDataException("Проверьте название пака.");
                var definitions = ((IEnumerable<ArmorChoice>)ArmorGrid.ItemsSource).Where(item => item.Selected).Select(item => item.Definition).ToList(); if (definitions.Count == 0) throw new InvalidOperationException("Выберите хотя бы один бронежилет.");
                var mode = (ArmorConflictBox.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag?.ToString() ?? "replace"; StatusText.Text = "Создание Armor structure…"; BeginCancellableTool();
                var textures = armorTextures.ToArray(); var totals = await Task.Run(() => { var result = new[] { 0, 0 }; foreach (var texture in textures) { toolCancellation.Token.ThrowIfCancellationRequested(); var packName = textures.Length == 1 ? pack : pack + " - " + Path.GetFileNameWithoutExtension(texture); var counts = BuildArmor(model, texture, Path.Combine(output, packName), definitions, mode, toolCancellation.Token); result[0] += counts[0]; result[1] += counts[1]; } return result; }, toolCancellation.Token); StatusText.Text = "Armor: создано " + totals[0] + ", пропущено " + totals[1] + " · " + output;
            }
            catch (OperationCanceledException) { StatusText.Text = "Armor: операция отменена"; }
            catch (Exception ex) { StatusText.Text = "Armor error: " + ex.Message; }
            finally { EndCancellableTool(); }
        }

        private async void BatchExtract_Click(object sender, RoutedEventArgs e)
        {
            var root = BatchExtractRootBox.Text.Trim();
            var output = BatchExtractOutputBox.Text.Trim();
            var patterns = new List<string>();
            if (BatchExtractScriptsCheck.IsChecked == true) patterns.Add("*.ysc");
            if (BatchExtractTexturesCheck.IsChecked == true) patterns.Add("*.ytd");
            if (BatchExtractShadersCheck.IsChecked == true) patterns.Add("*.fxc");
            if (BatchExtractModelsCheck.IsChecked == true) patterns.AddRange(new[] { "*.ydr", "*.ydd", "*.yft" });
            if (string.IsNullOrWhiteSpace(root) || (!File.Exists(root) && !Directory.Exists(root))) { StatusText.Text = "Извлечение: выберите существующий RPF или каталог GTA."; return; }
            if (patterns.Count == 0) { StatusText.Text = "Извлечение: выберите хотя бы одну категорию."; return; }
            if (string.IsNullOrWhiteSpace(output)) { StatusText.Text = "Извлечение: укажите папку вывода."; return; }

            var archives = File.Exists(root)
                ? (Path.GetExtension(root).Equals(".rpf", StringComparison.OrdinalIgnoreCase) ? new[] { Path.GetFullPath(root) } : Array.Empty<string>())
                : Directory.EnumerateFiles(root, "*.rpf", SearchOption.AllDirectories).ToArray();
            if (archives.Length == 0) { StatusText.Text = "Извлечение: RPF архивы не найдены."; return; }

            BeginCancellableTool();
            var token = toolCancellation.Token;
            try
            {
                Directory.CreateDirectory(output);
                var totalWritten = 0;
                var totalMatched = 0;
                var missing = 0;
                for (var archiveIndex = 0; archiveIndex < archives.Length; archiveIndex++)
                {
                    token.ThrowIfCancellationRequested();
                    var archive = archives[archiveIndex];
                    var archiveFolder = BuildBatchArchiveFolder(root, archive, output);
                    Directory.CreateDirectory(archiveFolder);
                    foreach (var pattern in patterns)
                    {
                        token.ThrowIfCancellationRequested();
                        StatusText.Text = $"Извлечение {archiveIndex + 1}/{archives.Length}: {Path.GetFileName(archive)} · {pattern}";
                        try
                        {
                            var json = BatchExtractRawCheck.IsChecked == true
                                ? await backend.ExtractRawAsync(archive, pattern, archiveFolder, token)
                                : await backend.ExtractAsync(archive, pattern, archiveFolder, token);
                            var report = ParseExtractionReport(json);
                            totalMatched += report.Matched;
                            totalWritten += report.Written;
                        }
                        catch (InvalidOperationException ex) when (ex.Message.IndexOf("файлы не найдены", StringComparison.OrdinalIgnoreCase) >= 0 || ex.Message.IndexOf("not found", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            missing++;
                        }
                    }
                }
                StatusText.Text = $"Извлечение завершено: {totalWritten:N0} файлов из {totalMatched:N0} совпадений · архивов {archives.Length}, пустых выборок {missing} · {output}";
            }
            catch (OperationCanceledException) { StatusText.Text = "Извлечение отменено."; }
            catch (Exception ex) { StatusText.Text = "Ошибка извлечения: " + ex.Message; }
            finally { EndCancellableTool(); }
        }

        private static string BuildBatchArchiveFolder(string root, string archive, string output)
        {
            string relative;
            if (Directory.Exists(root))
            {
                relative = Path.GetRelativePath(root, archive);
                relative = Path.ChangeExtension(relative, null);
            }
            else relative = Path.GetFileNameWithoutExtension(archive);
            var safe = string.Join("_", relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Where(part => !string.IsNullOrWhiteSpace(part)).Select(SanitizeFolderPart));
            return Path.Combine(output, string.IsNullOrWhiteSpace(safe) ? "archive" : safe);
        }

        private static string SanitizeFolderPart(string value)
        {
            foreach (var invalid in Path.GetInvalidFileNameChars()) value = value.Replace(invalid, '_');
            return value.Trim();
        }

        private static ExtractionReport ParseExtractionReport(string json)
        {
            try
            {
                using var document = System.Text.Json.JsonDocument.Parse(json);
                var root = document.RootElement;
                var matched = root.TryGetProperty("matched", out var matchedValue) ? matchedValue.GetInt32() : 0;
                var written = root.TryGetProperty("extracted", out var writtenValue) ? writtenValue.GetInt32() : root.TryGetProperty("files", out var files) ? files.GetArrayLength() : 0;
                return new ExtractionReport(matched, written);
            }
            catch { return new ExtractionReport(0, 0); }
        }

        private readonly struct ExtractionReport
        {
            public ExtractionReport(int matched, int written) { Matched = matched; Written = written; }
            public int Matched { get; }
            public int Written { get; }
        }

        private static int[] BuildArmor(string model, string texture, string output, IEnumerable<ArmorDefinition> definitions, string mode, CancellationToken token)
        {
            var written = 0; var skipped = 0; var published = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var definition in definitions) foreach (var target in definition.Targets)
            {
                token.ThrowIfCancellationRequested();
                var folder = Path.Combine(output, target.FolderName); Directory.CreateDirectory(folder); Copy(model, Path.Combine(folder, target.ModelName));
                foreach (var name in target.TextureNames()) Copy(texture, Path.Combine(folder, name));
            }
            return new[] { written, skipped };
            void Copy(string source, string destination)
            {
                if (!published.Add(destination)) return; if (File.Exists(destination)) { if (mode == "skip") { skipped++; return; } if (mode == "stop") throw new IOException("Файл уже существует: " + destination); }
                File.Copy(source, destination, true); written++;
            }
        }

        private void CancelTool_Click(object sender, RoutedEventArgs e) => toolCancellation?.Cancel();
        private void BeginCancellableTool() { toolCancellation?.Dispose(); toolCancellation = new CancellationTokenSource(); CancelToolButton.IsEnabled = true; }
        private void EndCancellableTool() { CancelToolButton.IsEnabled = false; toolCancellation?.Dispose(); toolCancellation = null; }

        private void PickFile(System.Windows.Controls.TextBox box, string filter) { var dialog = new OpenFileDialog { Filter = filter }; if (dialog.ShowDialog(this) == true) box.Text = dialog.FileName; }
        private void PickFolder(System.Windows.Controls.TextBox box) { var dialog = new OpenFolderDialog { InitialDirectory = box.Text }; if (dialog.ShowDialog(this) == true) box.Text = dialog.FolderName; }
        private sealed class WeatherChoice { public string Name { get; set; } public bool Selected { get; set; } public string Label => WeatherTool.BuildFileName(Name); }
        private sealed class ArmorChoice { public ArmorDefinition Definition { get; set; } public bool Selected { get; set; } public string Platform => Definition.Platform; public string Name => Definition.Name; public int Files => Definition.OutputFileCount; }
    }
}
