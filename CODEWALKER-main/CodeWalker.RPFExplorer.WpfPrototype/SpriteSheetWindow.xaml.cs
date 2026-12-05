using CodeWalker.Tools;
using Microsoft.Win32;
using CodeWalker.ModernImaging;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>WPF front-end for the shared GIF ↔ sprite-sheet conversion engine.</summary>
    public partial class SpriteSheetWindow : Window
    {
        private const int MaxGridSide = 32;
        private const int MaxFps = 100;
        private readonly ObservableCollection<FrameChoice> frameChoices = new ObservableCollection<FrameChoice>();
        private readonly ToolPreferences preferences;
        private readonly object sourceLock = new object();
        private RasterImage source;
        private string sourcePath;
        private string lastSavedPath;
        private CancellationTokenSource operation;
        private bool suppressModeChange;
        private bool suppressGridTextChanged;

        public SpriteSheetWindow()
        {
            InitializeComponent();
            FramesList.ItemsSource = frameChoices;
            preferences = ToolPreferences.Load();
            ColumnsBox.Text = Clamp(preferences.SpriteSheetColumns, 1, MaxGridSide).ToString();
            RowsBox.Text = Clamp(preferences.SpriteSheetRows, 1, MaxGridSide).ToString();
            FpsBox.Text = Clamp(preferences.SpriteSheetFps, 1, MaxFps).ToString();
            FillEmptyCheck.IsChecked = preferences.SpriteSheetFillEmpty;
            SourceBox.Text = preferences.SpriteSheetSource ?? string.Empty;
            ApplyModeVisibility();
            UpdateSummary();
        }

        private bool SheetToGif => SheetToGifRadio.IsChecked == true;

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            var initial = CleanInputPath(preferences.SpriteSheetSource);
            if (!string.IsNullOrWhiteSpace(initial) && File.Exists(initial))
            {
                _ = LoadSourceAsync(initial, autoAdjustMode: true);
            }
        }

        private void ModeChanged(object sender, RoutedEventArgs e)
        {
            if (!IsInitialized || operation != null || suppressModeChange) return;
            ApplyModeVisibility();
            if (source != null)
            {
                if (!SheetToGif && source.Frames.Count > 1)
                {
                    var probe = SpriteSheetTool.Probe(source);
                    suppressGridTextChanged = true;
                    ColumnsBox.Text = Clamp(probe.Columns, 1, MaxGridSide).ToString();
                    RowsBox.Text = Clamp(probe.Rows, 1, MaxGridSide).ToString();
                    suppressGridTextChanged = false;
                }
                else if (SheetToGif && source.Frames.Count <= 1)
                {
                    GuessSheetGrid(source.Width, source.Height, out var c, out var r);
                    suppressGridTextChanged = true;
                    ColumnsBox.Text = Clamp(c, 1, MaxGridSide).ToString();
                    RowsBox.Text = Clamp(r, 1, MaxGridSide).ToString();
                    suppressGridTextChanged = false;
                }
                RebuildFrames();
                if (SheetToGif && preferences.SpriteSheetAutoDetect) _ = DetectFramesAsync();
                return;
            }
            frameChoices.Clear();
            UpdateSummary();
        }

        private void ApplyModeVisibility()
        {
            if (FpsLabel == null) return;
            FpsLabel.Visibility = SheetToGif ? Visibility.Visible : Visibility.Collapsed;
            FpsBox.Visibility = SheetToGif ? Visibility.Visible : Visibility.Collapsed;
            FillEmptyCheck.Visibility = SheetToGif ? Visibility.Collapsed : Visibility.Visible;
            FramesList.IsEnabled = true;
            FramesHeaderText.Text = SheetToGif ? "Ячейки спрайт-листа" : "Кадры GIF";
            DetectButton.Visibility = SheetToGif ? Visibility.Visible : Visibility.Collapsed;
            SaveButton.Content = SheetToGif ? "Сохранить GIF…" : "Сохранить PNG-лист…";
        }

        private void Browse_Click(object sender, RoutedEventArgs e)
        {
            if (operation != null) return;
            var initial = CleanInputPath(sourcePath ?? SourceBox.Text);
            var dialog = new OpenFileDialog
            {
                CheckFileExists = true,
                InitialDirectory = !string.IsNullOrWhiteSpace(initial) && Directory.Exists(Path.GetDirectoryName(initial))
                    ? Path.GetDirectoryName(initial)
                    : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Filter = "GIF и изображения|*.gif;*.png;*.bmp;*.jpg;*.jpeg;*.webp|Анимированный GIF|*.gif|Изображения|*.png;*.bmp;*.jpg;*.jpeg|Все файлы|*.*",
                Title = SheetToGif ? "Выберите спрайт-лист или GIF" : "Выберите анимированный GIF или изображение"
            };
            if (dialog.ShowDialog(this) == true) _ = LoadSourceAsync(dialog.FileName, autoAdjustMode: true);
        }

        private void LoadPath_Click(object sender, RoutedEventArgs e)
        {
            var typed = CleanInputPath(SourceBox.Text);
            if (string.IsNullOrWhiteSpace(typed) || !File.Exists(typed))
            {
                SetStatus("Файл не найден: " + SourceBox.Text, isError: true);
                return;
            }
            _ = LoadSourceAsync(typed, autoAdjustMode: true);
        }

        private void SourceBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                LoadPath_Click(sender, e);
                e.Handled = true;
            }
        }

        private void SourceBox_LostFocus(object sender, RoutedEventArgs e)
        {
            var typed = CleanInputPath(SourceBox.Text);
            if (!string.IsNullOrWhiteSpace(typed) &&
                File.Exists(typed) &&
                !string.Equals(typed, sourcePath, StringComparison.OrdinalIgnoreCase) &&
                operation == null)
            {
                _ = LoadSourceAsync(typed, autoAdjustMode: true);
            }
        }

        private void Window_DragOver(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
                e.Data.GetData(DataFormats.FileDrop) is string[] files &&
                files.Any(File.Exists))
            {
                e.Effects = DragDropEffects.Copy;
            }
            else
            {
                e.Effects = DragDropEffects.None;
            }
            e.Handled = true;
        }

        private void Window_Drop(object sender, DragEventArgs e)
        {
            if (operation != null) return;
            if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
                e.Data.GetData(DataFormats.FileDrop) is string[] files)
            {
                var first = files.FirstOrDefault(File.Exists);
                if (!string.IsNullOrWhiteSpace(first))
                {
                    _ = LoadSourceAsync(first, autoAdjustMode: true);
                }
            }
        }

        private async Task LoadSourceAsync(string path, bool autoAdjustMode = false)
        {
            path = CleanInputPath(path);
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                SetStatus("Файл не найден.", isError: true);
                return;
            }

            SetStatus("Чтение изображения…");
            SetBusy(true);
            try
            {
                var loaded = await Task.Run(() => RasterImage.Load(path, allFrames: true));
                ReplaceSource(path, loaded);

                if (autoAdjustMode)
                {
                    var shouldBeGifToSheet = loaded.Frames.Count > 1 ||
                        string.Equals(Path.GetExtension(path), ".gif", StringComparison.OrdinalIgnoreCase);
                    suppressModeChange = true;
                    try
                    {
                        if (shouldBeGifToSheet) GifToSheetRadio.IsChecked = true;
                        else SheetToGifRadio.IsChecked = true;
                        ApplyModeVisibility();
                    }
                    finally { suppressModeChange = false; }
                }

                var columns = 1;
                var rows = 1;
                if (!SheetToGif)
                {
                    var probe = SpriteSheetTool.Probe(loaded);
                    columns = probe.Columns;
                    rows = probe.Rows;
                }
                else
                {
                    GuessSheetGrid(loaded.Width, loaded.Height, out columns, out rows);
                }

                suppressGridTextChanged = true;
                ColumnsBox.Text = Clamp(columns, 1, MaxGridSide).ToString();
                RowsBox.Text = Clamp(rows, 1, MaxGridSide).ToString();
                suppressGridTextChanged = false;

                SourceBox.Text = path;
                preferences.SpriteSheetSource = path;
                await RebuildFramesAsync();
                if (SheetToGif && preferences.SpriteSheetAutoDetect) await DetectFramesAsync();
                SetStatus("Загружено: " + Path.GetFileName(path));
            }
            catch (Exception ex)
            {
                SetStatus("Ошибка чтения: " + ex.Message, isError: true);
            }
            finally
            {
                SetBusy(false);
                UpdateSummary();
            }
        }

        private void GridBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!IsInitialized || suppressGridTextChanged || operation != null || source == null) return;
            if (SheetToGif)
            {
                _ = RebuildFramesAsync();
            }
            else
            {
                UpdateSummary();
            }
        }

        private void RebuildFrames() => _ = RebuildFramesAsync();

        private async Task RebuildFramesAsync()
        {
            foreach (var existing in frameChoices)
            {
                existing.PropertyChanged -= FrameChoice_PropertyChanged;
            }
            frameChoices.Clear();

            var img = source;
            if (img == null)
            {
                UpdateSummary();
                return;
            }

            if (!SheetToGif)
            {
                var previews = await Task.Run(() => BuildGifFrameThumbnails(img, 64));
                for (var i = 0; i < previews.Count; i++)
                {
                    var choice = new FrameChoice(i, previews[i], selected: true);
                    choice.PropertyChanged += FrameChoice_PropertyChanged;
                    frameChoices.Add(choice);
                }
            }
            else if (TryGrid(out var columns, out var rows, out _))
            {
                var previews = await Task.Run(() => BuildSheetCellThumbnails(img, columns, rows, 64));
                for (var i = 0; i < previews.Count; i++)
                {
                    var choice = new FrameChoice(i, previews[i], selected: true);
                    choice.PropertyChanged += FrameChoice_PropertyChanged;
                    frameChoices.Add(choice);
                }
            }

            UpdateSummary();
        }

        private void FrameChoice_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(FrameChoice.Selected))
            {
                UpdateSummary();
            }
        }

        private async void Detect_Click(object sender, RoutedEventArgs e) => await DetectFramesAsync();

        private async Task DetectFramesAsync()
        {
            if (!SheetToGif || source == null || !TryGrid(out var columns, out var rows, out _)) return;
            try
            {
                SetStatus("Поиск непустых ячеек…");
                SetBusy(true);
                var image = source;
                var nonEmpty = await Task.Run(() => SpriteSheetTool.DetectNonEmptyFrames(image, columns, rows));
                var selected = new HashSet<int>(nonEmpty);
                foreach (var frame in frameChoices) frame.Selected = selected.Contains(frame.Index);
                SetStatus("Авто: выбрано ячеек " + nonEmpty.Count);
            }
            catch (Exception ex) { SetStatus("Ошибка авто-выбора: " + ex.Message, isError: true); }
            finally { SetBusy(false); UpdateSummary(); }
        }

        private void SelectAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (var frame in frameChoices) frame.Selected = true;
            UpdateSummary();
        }

        private void SelectNone_Click(object sender, RoutedEventArgs e)
        {
            foreach (var frame in frameChoices) frame.Selected = false;
            UpdateSummary();
        }

        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            if (operation != null) return;
            if (source == null)
            {
                var typed = CleanInputPath(SourceBox.Text);
                if (!string.IsNullOrWhiteSpace(typed) && File.Exists(typed))
                {
                    await LoadSourceAsync(typed, autoAdjustMode: true);
                }
            }
            if (source == null) { SetStatus("Сначала выберите изображение.", isError: true); return; }
            if (!TryGrid(out var columns, out var rows, out var error)) { SetStatus(error, isError: true); return; }
            var fps = ParseInt(FpsBox.Text, 12);
            if (SheetToGif && (fps < 1 || fps > MaxFps)) { SetStatus("FPS должен быть от 1 до 100.", isError: true); return; }

            var selectedIndices = frameChoices.Where(item => item.Selected).Select(item => item.Index).ToArray();
            if (selectedIndices.Length == 0) { SetStatus("Выберите хотя бы один кадр.", isError: true); return; }

            var cells = columns * rows;
            if (!SheetToGif && cells < selectedIndices.Length)
            {
                SetStatus($"Сетка {columns}×{rows} ({cells}) меньше числа выбранных кадров ({selectedIndices.Length}).", isError: true);
                return;
            }

            var initialOutDir = !string.IsNullOrWhiteSpace(lastSavedPath) && Directory.Exists(Path.GetDirectoryName(lastSavedPath))
                ? Path.GetDirectoryName(lastSavedPath)
                : !string.IsNullOrWhiteSpace(sourcePath) && Directory.Exists(Path.GetDirectoryName(sourcePath))
                    ? Path.GetDirectoryName(sourcePath)
                    : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

            var dialog = new SaveFileDialog
            {
                AddExtension = true,
                OverwritePrompt = true,
                InitialDirectory = initialOutDir,
                Filter = SheetToGif ? "Анимированный GIF|*.gif" : "PNG спрайт-лист|*.png",
                DefaultExt = SheetToGif ? ".gif" : ".png",
                FileName = Path.GetFileNameWithoutExtension(sourcePath ?? "sprite") + (SheetToGif ? "_anim.gif" : "_sheet.png")
            };
            if (dialog.ShowDialog(this) != true) return;

            var target = NormalizeOutputFilePath(dialog.FileName, SheetToGif ? ".gif" : ".png");
            try
            {
                SetStatus("Создание результата…");
                SetBusy(true);
                var image = source;
                var fillEmpty = FillEmptyCheck.IsChecked == true;
                var sheetToGif = SheetToGif;
                await Task.Run(() => SaveConvertedResult(image, sourcePath, sheetToGif, columns, rows, selectedIndices, fps, fillEmpty, target));

                lastSavedPath = target;
                OpenOutputButton.Visibility = Visibility.Visible;
                preferences.SpriteSheetSource = sourcePath;
                preferences.SpriteSheetColumns = columns;
                preferences.SpriteSheetRows = rows;
                preferences.SpriteSheetFps = fps;
                preferences.SpriteSheetFillEmpty = fillEmpty;
                preferences.SpriteSheetAutoDetect = true;
                preferences.Save();
                SetStatus("Сохранено: " + target);
            }
            catch (Exception ex) { SetStatus("Ошибка сохранения: " + ex.Message, isError: true); }
            finally { SetBusy(false); }
        }

        internal static void SaveConvertedResult(
            RasterImage image,
            string originalSourcePath,
            bool sheetToGif,
            int columns,
            int rows,
            int[] selectedIndices,
            int fps,
            bool fillEmpty,
            string targetFilePath)
        {
            var dir = Path.GetDirectoryName(targetFilePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

            if (sheetToGif)
            {
                using var result = SpriteSheetTool.ToAnimatedGif(image, columns, rows, selectedIndices, fps);
                result.SaveGif(targetFilePath);
                return;
            }

            if (selectedIndices.Length == image.Frames.Count)
            {
                using var result = SpriteSheetTool.ToSpriteSheet(image, columns, rows, fillEmpty);
                result.SavePng(targetFilePath);
                return;
            }

            using var filtered = BuildFilteredImage(image, selectedIndices);
            using var filteredResult = SpriteSheetTool.ToSpriteSheet(filtered, columns, rows, fillEmpty);
            filteredResult.SavePng(targetFilePath);
        }

        private static RasterImage BuildFilteredImage(RasterImage sourceImg, int[] indices)
        {
            RasterImage result = null;
            try
            {
                foreach (var idx in indices)
                {
                    if (idx < 0 || idx >= sourceImg.Frames.Count) continue;
                    using var single = sourceImg.CloneFrame(idx);
                    if (result == null) result = single.Clone();
                    else result.AddFrame(single.RootFrame);
                }
                return result ?? sourceImg.Clone();
            }
            catch
            {
                result?.Dispose();
                throw;
            }
        }

        private void OpenOutputFolder_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(lastSavedPath)) return;
            try
            {
                var arg = File.Exists(lastSavedPath)
                    ? $"/select,\"{lastSavedPath}\""
                    : $"\"{Path.GetDirectoryName(lastSavedPath)}\"";
                Process.Start(new ProcessStartInfo("explorer.exe", arg) { UseShellExecute = true });
            }
            catch { }
        }

        private static List<BitmapSource> BuildGifFrameThumbnails(RasterImage img, int maxThumbSide)
        {
            var list = new List<BitmapSource>(img.Frames.Count);
            for (var i = 0; i < img.Frames.Count; i++)
            {
                list.Add(CreateScaledBitmapFromRegion(img.Frames[i], 0, 0, img.Width, img.Height, maxThumbSide));
            }
            return list;
        }

        private static List<BitmapSource> BuildSheetCellThumbnails(RasterImage img, int columns, int rows, int maxThumbSide)
        {
            var fw = Math.Max(1, img.Width / columns);
            var fh = Math.Max(1, img.Height / rows);
            var list = new List<BitmapSource>(columns * rows);
            for (var i = 0; i < columns * rows; i++)
            {
                var srcX = (i % columns) * fw;
                var srcY = (i / columns) * fh;
                list.Add(CreateScaledBitmapFromRegion(img.RootFrame, srcX, srcY, fw, fh, maxThumbSide));
            }
            return list;
        }

        private static BitmapSource CreateScaledBitmapFromRegion(
            RasterFrame frame,
            int srcX,
            int srcY,
            int srcW,
            int srcH,
            int maxSide)
        {
            var scale = Math.Min(1.0, Math.Min((double)maxSide / Math.Max(1, srcW), (double)maxSide / Math.Max(1, srcH)));
            var dstW = Math.Max(1, (int)Math.Round(srcW * scale));
            var dstH = Math.Max(1, (int)Math.Round(srcH * scale));
            var pixels = new byte[dstW * dstH * 4];

            for (var y = 0; y < dstH; y++)
            {
                var sy = Math.Clamp(srcY + (int)((y + 0.5) * srcH / dstH), 0, frame.Height - 1);
                var rowOffset = y * dstW * 4;
                for (var x = 0; x < dstW; x++)
                {
                    var sx = Math.Clamp(srcX + (int)((x + 0.5) * srcW / dstW), 0, frame.Width - 1);
                    var p = frame[sx, sy];
                    var dstIdx = rowOffset + x * 4;
                    pixels[dstIdx + 0] = p.B;
                    pixels[dstIdx + 1] = p.G;
                    pixels[dstIdx + 2] = p.R;
                    pixels[dstIdx + 3] = p.A;
                }
            }

            var bmp = BitmapSource.Create(dstW, dstH, 96, 96, PixelFormats.Bgra32, null, pixels, dstW * 4);
            bmp.Freeze();
            return bmp;
        }

        private bool TryGrid(out int columns, out int rows, out string error)
        {
            columns = ParseInt(ColumnsBox.Text, 0);
            rows = ParseInt(RowsBox.Text, 0);
            error = null;
            if (columns < 1 || columns > MaxGridSide || rows < 1 || rows > MaxGridSide) { error = "Столбцы и строки должны быть от 1 до 32."; return false; }
            if (source != null && (columns > source.Width || rows > source.Height)) { error = "Сетка не может быть крупнее исходного изображения."; return false; }
            return true;
        }

        private void UpdateSummary()
        {
            if (source == null) { SummaryText.Text = "Источник не выбран."; return; }
            if (!TryGrid(out var columns, out var rows, out _)) { SummaryText.Text = "Проверьте сетку."; return; }
            var selected = frameChoices.Count(item => item.Selected);
            if (SheetToGif)
            {
                var fw = source.Width / columns;
                var fh = source.Height / rows;
                SummaryText.Text = $"Лист {source.Width}×{source.Height} · ячейка {fw}×{fh} · сетка {columns}×{rows} · выбрано {selected}";
            }
            else
            {
                SummaryText.Text = $"Кадр {source.Width}×{source.Height} · кадров {source.Frames.Count} · лист {source.Width * columns}×{source.Height * rows} ({columns}×{rows}) · выбрано {selected}";
            }
        }

        private void SetStatus(string text, bool isError = false)
        {
            if (StatusText == null) return;
            StatusText.Text = text ?? string.Empty;
            StatusText.SetResourceReference(TextBlock.ForegroundProperty, isError ? "Danger" : "Muted");
        }

        private void SetBusy(bool busy)
        {
            if (busy) { operation = new CancellationTokenSource(); SaveButton.IsEnabled = false; }
            else { operation?.Dispose(); operation = null; SaveButton.IsEnabled = true; }
        }

        private void ReplaceSource(string path, RasterImage image)
        {
            lock (sourceLock) { source?.Dispose(); source = image; sourcePath = path; }
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            preferences.SpriteSheetSource = sourcePath ?? CleanInputPath(SourceBox.Text);
            preferences.SpriteSheetColumns = Clamp(ParseInt(ColumnsBox.Text, 4), 1, MaxGridSide);
            preferences.SpriteSheetRows = Clamp(ParseInt(RowsBox.Text, 4), 1, MaxGridSide);
            preferences.SpriteSheetFps = Clamp(ParseInt(FpsBox.Text, 12), 1, MaxFps);
            preferences.SpriteSheetFillEmpty = FillEmptyCheck.IsChecked == true;
            preferences.Save();
            ReplaceSource(null, null);
        }

        private static string CleanInputPath(string value)
        {
            var trimmed = (value ?? string.Empty).Trim();
            if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
                trimmed = trimmed[1..^1].Trim();
            return trimmed;
        }

        private static string NormalizeOutputFilePath(string path, string expectedExt)
        {
            if (Directory.Exists(path))
                return Path.Combine(path, "sprite" + (expectedExt == ".gif" ? "_anim.gif" : "_sheet.png"));
            if (string.IsNullOrWhiteSpace(Path.GetExtension(path)))
                return path + expectedExt;
            return path;
        }

        private static int ParseInt(string value, int fallback) => int.TryParse(value, out var parsed) ? parsed : fallback;
        private static int Clamp(int value, int min, int max) => Math.Max(min, Math.Min(max, value));
        private static void GuessSheetGrid(int width, int height, out int columns, out int rows)
        {
            if (width > height && width % height == 0) { columns = width / height; rows = 1; }
            else if (height > width && height % width == 0) { columns = 1; rows = height / width; }
            else { columns = 4; rows = 4; }
            columns = Clamp(columns, 1, MaxGridSide); rows = Clamp(rows, 1, MaxGridSide);
        }

        private sealed class FrameChoice : INotifyPropertyChanged
        {
            private bool selected;
            public FrameChoice(int index, BitmapSource preview, bool selected = true)
            {
                Index = index;
                Preview = preview;
                this.selected = selected;
            }
            public int Index { get; }
            public BitmapSource Preview { get; }
            public string Label => "#" + (Index + 1);
            public bool Selected { get => selected; set { if (selected == value) return; selected = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Selected))); } }
            public event PropertyChangedEventHandler PropertyChanged;
        }
    }
}
