using CodeWalker.GameFiles;
using CodeWalker.Utils;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class TextureViewerWindow : Window
    {
        private const int MaxCurrentMipCacheEntries = 24;

        private readonly string inputPath;
        private readonly string sourcePath;
        private readonly string workspaceDirectory;
        private readonly ObservableCollection<TextureItem> items = new ObservableCollection<TextureItem>();
        private readonly Func<string, Task> saveCallback;
        private readonly Func<CancellationToken, Task<byte[]>> readInput;
        private readonly Func<CancellationToken, RpfPreviewResource> readPreviewResource;
        private readonly Stack<string> undo = new Stack<string>();
        private readonly object cacheLock = new object();
        private readonly Dictionary<MipCacheKey, BitmapSource> currentMipCache = new Dictionary<MipCacheKey, BitmapSource>();
        private readonly LinkedList<MipCacheKey> currentMipLru = new LinkedList<MipCacheKey>();
        private readonly List<int> thumbnailMipsUsed = new List<int>();

        private byte[] initialInputHash;
        private bool initialInputUnpacked;
        private CancellationTokenSource windowCancellation = new CancellationTokenSource();
        private CancellationTokenSource thumbnailCancellation;
        private CancellationTokenSource previewCancellation;
        private Task initialPreviewTask = Task.CompletedTask;
        private Task activePreviewTask = Task.CompletedTask;
        private Task thumbnailPopulationTask = Task.CompletedTask;
        private readonly TaskCompletionSource<bool> initialLoadCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        private int loadGeneration;
        private int previewVersion;
        private int decodedPreviewMipCount;
        private bool modified;
        private bool workspacePrepared;
        private bool writing;
        private double previewZoom = 1.0;

        internal bool IsOriginalPrepared => workspacePrepared;
        internal double LastOpenMs { get; private set; }
        internal double LastMetadataMs { get; private set; }
        internal double LastFirstTextureMs { get; private set; }
        internal int DecodedPreviewMipCount => Volatile.Read(ref decodedPreviewMipCount);

        internal IReadOnlyList<int> ThumbnailMipIndicesUsed
        {
            get
            {
                lock (cacheLock) return thumbnailMipsUsed.ToArray();
            }
        }

        public TextureViewerWindow(string inputPath, string displayName, Func<string, Task> saveCallback = null)
            : this(inputPath, displayName, saveCallback, token => File.ReadAllBytesAsync(inputPath, token))
        {
        }

        internal TextureViewerWindow(string inputPath, string displayName, Func<string, Task> saveCallback,
            Func<CancellationToken, Task<byte[]>> readInput,
            Func<CancellationToken, RpfPreviewResource> readPreviewResource = null)
        {
            InitializeComponent();
            this.inputPath = inputPath;
            this.saveCallback = saveCallback;
            this.readInput = readInput;
            this.readPreviewResource = readPreviewResource;
            if (CheckerboardBorder != null)
            {
                CheckerboardBorder.Visibility = ExplorerSettings.Current.TextureShowCheckerboard
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
            TitleText.Text = displayName;
            TextureList.ItemsSource = items;
            CollectionViewSource.GetDefaultView(items).Filter = value => value is TextureItem item &&
                (string.IsNullOrWhiteSpace(TextureFilterBox?.Text) || item.Name.IndexOf(TextureFilterBox.Text.Trim(), StringComparison.OrdinalIgnoreCase) >= 0);

            workspaceDirectory = Path.Combine(Path.GetTempPath(), "RpfExplorer", "TextureViewer", Guid.NewGuid().ToString("N"));
            sourcePath = Path.Combine(workspaceDirectory, "working.ytd");

            StatusText.Text = "Загрузка списка текстур…";
            Loaded += async (_, __) => await LoadTexturesAsync();
            Closing += Window_Closing;
            Closed += (_, __) => CleanupWorkspace();
        }

        internal Task WaitForInitialPreviewAsync() => initialLoadCompleted.Task;
        internal Task WaitForActivePreviewAsync() => activePreviewTask ?? Task.CompletedTask;
        internal Task WaitForThumbnailsAsync() => thumbnailPopulationTask ?? Task.CompletedTask;

        private async Task EnsureWorkspaceInitializedAsync()
        {
            if (workspacePrepared) return;
            if (initialInputHash == null) throw new InvalidOperationException("Дождитесь загрузки YTD.");
            var token = windowCancellation.Token;
            var expectedHash = initialInputHash;
            var validateUnpacked = initialInputUnpacked;
            await Task.Run(async () =>
            {
                var bytes = await readInput(token).ConfigureAwait(false);
                var fingerprint = validateUnpacked ? RpfPreviewResource.FromPacked(bytes).HashContents() : SHA256.HashData(bytes);
                if (!fingerprint.AsSpan().SequenceEqual(expectedHash))
                    throw new InvalidOperationException("Исходный YTD изменился. Откройте его заново перед редактированием.");
                Directory.CreateDirectory(workspaceDirectory);
                await File.WriteAllBytesAsync(sourcePath, bytes, token).ConfigureAwait(false);
            }, token);
            workspacePrepared = true;
        }

        private async Task LoadTexturesAsync(string selectName = null)
        {
            var openWatch = Stopwatch.StartNew();
            var generation = ++loadGeneration;
            var isInitialLoad = !initialLoadCompleted.Task.IsCompleted;
            var token = windowCancellation.Token;
            var readWorkspace = workspacePrepared;

            CancelAndDisposeAsync(ref thumbnailCancellation);
            CancelAndDisposeAsync(ref previewCancellation);
            thumbnailCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            var thumbToken = thumbnailCancellation.Token;

            lock (cacheLock)
            {
                currentMipCache.Clear();
                currentMipLru.Clear();
                thumbnailMipsUsed.Clear();
            }

            try
            {
                var metadataWatch = Stopwatch.StartNew();
                var loaded = await Task.Run(async () =>
                {
                    byte[] hash = null;
                    YtdFile ytd = null;
                    var preview = readWorkspace ? null : readPreviewResource?.Invoke(token);
                    if (preview != null)
                    {
                        try
                        {
                            ytd = YtdTextureDecoder.LoadYtd(inputPath, preview);
                            hash = preview.HashContents();
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            AppLog.Write("[TEXTURE_VIEWER] Native resource preview failed: " + ex.Message);
                            preview = null;
                            ytd = null;
                        }
                    }
                    if (readWorkspace)
                    {
                        ytd = YtdTextureDecoder.LoadYtd(sourcePath);
                    }
                    else if (ytd == null)
                    {
                        var data = await readInput(token).ConfigureAwait(false);
                        ytd = YtdTextureDecoder.LoadYtd(inputPath, data);
                        hash = SHA256.HashData(data);
                    }
                    var textures = YtdTextureDecoder.GetTextures(ytd);
                    var list = new List<TextureItem>(textures.Count);
                    for (var i = 0; i < textures.Count; i++)
                    {
                        var tex = textures[i];
                        var name = string.IsNullOrWhiteSpace(tex.Name) ? "texture_" + i : tex.Name;
                        var mips = Math.Max(1, (int)tex.Levels);
                        list.Add(new TextureItem
                        {
                            Name = name,
                            Texture = tex,
                            Width = tex.Width,
                            Height = tex.Height,
                            MipCount = mips,
                            Dimensions = tex.Width + "x" + tex.Height,
                            Format = tex.Format.ToString(),
                            Mips = mips.ToString(CultureInfo.InvariantCulture),
                            Depth = tex.Depth.ToString(CultureInfo.InvariantCulture),
                            Usage = tex.Usage.ToString(),
                            Flags = tex.UsageFlags.ToString()
                        });
                    }
                    return (list, hash, unpacked: preview != null);
                }, token);
                metadataWatch.Stop();
                LastMetadataMs = metadataWatch.Elapsed.TotalMilliseconds;

                if (generation != loadGeneration || token.IsCancellationRequested) return;

                if (initialInputHash == null)
                {
                    initialInputHash = loaded.hash;
                    initialInputUnpacked = loaded.unpacked;
                }
                items.Clear();
                foreach (var item in loaded.list)
                {
                    items.Add(item);
                }

                StatusText.Text = FormatTextureCount(items.Count);

                var selected = items.FirstOrDefault(x => string.Equals(x.Name, selectName, StringComparison.OrdinalIgnoreCase))
                    ?? items.FirstOrDefault();

                var previewWatch = Stopwatch.StartNew();
                if (selected != null)
                {
                    if (ReferenceEquals(TextureList.SelectedItem, selected))
                    {
                        ConfigureSelectionUi(selected);
                        initialPreviewTask = UpdatePreviewAsync();
                    }
                    else
                    {
                        TextureList.SelectedItem = selected;
                    }
                    await (initialPreviewTask ?? Task.CompletedTask);
                }
                else
                {
                    TextureImage.Source = null;
                }

                openWatch.Stop();
                LastOpenMs = openWatch.Elapsed.TotalMilliseconds;
                LastFirstTextureMs = previewWatch.Elapsed.TotalMilliseconds;
                AppLog.Write(string.Format(CultureInfo.InvariantCulture,
                    "[TEXTURE_VIEWER] openMs={0:F1} metadataMs={1:F1} textures={2} decodedMips={3} originalPrepared={4}",
                    LastOpenMs, metadataWatch.Elapsed.TotalMilliseconds, items.Count, DecodedPreviewMipCount, IsOriginalPrepared));

                if (isInitialLoad)
                {
                    initialLoadCompleted.TrySetResult(true);
                }

                thumbnailPopulationTask = PopulateThumbnailsAsync(generation, loaded.list, thumbToken);
            }
            catch (OperationCanceledException)
            {
                if (isInitialLoad) initialLoadCompleted.TrySetCanceled();
            }
            catch (Exception ex)
            {
                StatusText.Text = "Texture Viewer error: " + ex.Message;
                if (isInitialLoad) initialLoadCompleted.TrySetException(ex);
            }
        }

        private async Task PopulateThumbnailsAsync(int generation, IReadOnlyList<TextureItem> targetItems, CancellationToken token)
        {
            if (targetItems == null || targetItems.Count == 0) return;
            var watch = Stopwatch.StartNew();
            var batch = new List<(TextureItem Item, ImageSource Thumb)>(4);
            var batchClock = Stopwatch.StartNew();

            try
            {
                for (var i = 0; i < targetItems.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (generation != loadGeneration) return;

                    var item = targetItems[i];
                    var decoded = await Task.Run(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (item.Texture == null) return (Thumb: (ImageSource)null, UsedMip: 0);
                        try
                        {
                            var bmp = YtdTextureDecoder.DecodeThumbnailBitmap(item.Texture, 64, padToSquare: false, out var usedMip);
                            return (Thumb: (ImageSource)bmp, UsedMip: usedMip);
                        }
                        catch
                        {
                            return (Thumb: (ImageSource)null, UsedMip: 0);
                        }
                    }, token);

                    if (token.IsCancellationRequested || generation != loadGeneration) return;
                    if (decoded.Thumb != null)
                    {
                        lock (cacheLock) thumbnailMipsUsed.Add(decoded.UsedMip);
                        batch.Add((item, decoded.Thumb));
                    }

                    if (batch.Count >= 4 || batchClock.ElapsedMilliseconds >= 60 || i == targetItems.Count - 1)
                    {
                        if (batch.Count > 0)
                        {
                            var commit = batch.ToArray();
                            batch.Clear();
                            batchClock.Restart();
                            await Dispatcher.InvokeAsync(() =>
                            {
                                if (token.IsCancellationRequested || generation != loadGeneration) return;
                                foreach (var entry in commit)
                                {
                                    entry.Item.Thumbnail = entry.Thumb;
                                }
                            }, DispatcherPriority.Background);
                        }
                    }
                }

                AppLog.Write(string.Format(CultureInfo.InvariantCulture,
                    "[TEXTURE_VIEWER] thumbnailsMs={0:F1} count={1}",
                    watch.Elapsed.TotalMilliseconds, targetItems.Count));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLog.Write("TEXTURE THUMBNAIL POPULATION FAIL: " + ex.Message);
            }
        }

        private void TextureList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!(TextureList.SelectedItem is TextureItem item)) return;
            ConfigureSelectionUi(item);
            initialPreviewTask = UpdatePreviewAsync();
        }

        private void ConfigureSelectionUi(TextureItem item)
        {
            NameText.Text = item.Name;
            DimensionsText.Text = item.Dimensions + (item.Depth != "1" ? " × " + item.Depth : "");
            FormatText.Text = item.Format;
            MipText.Text = "Mip-уровней: " + item.Mips + "\nИспользование: " + (item.Usage == "UNKNOWN" ? "не указано" : item.Usage);
            MipText.ToolTip = item.Flags;
        }

        private void TextureList_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            var item = WpfTreeHelper.FindParent<ListBoxItem>(e.OriginalSource as DependencyObject);
            if (item != null) item.IsSelected = true;
        }

        private void TextureFilterBox_TextChanged(object sender, TextChangedEventArgs e) => CollectionViewSource.GetDefaultView(items)?.Refresh();

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            var step = Math.Clamp(ExplorerSettings.Current.TextureZoomStep, 1.05, 1.5);
            if (e.Key == Key.D0 || e.Key == Key.NumPad0)
            {
                e.Handled = true;
                SetPreviewZoom(1.0);
            }
            else if (e.Key == Key.OemPlus || e.Key == Key.Add)
            {
                e.Handled = true;
                SetPreviewZoom(previewZoom * step);
            }
            else if (e.Key == Key.OemMinus || e.Key == Key.Subtract)
            {
                e.Handled = true;
                SetPreviewZoom(previewZoom / step);
            }
        }

        private void PreviewScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            e.Handled = true;
            var step = Math.Clamp(ExplorerSettings.Current.TextureZoomStep, 1.05, 1.5);
            var factor = e.Delta > 0 ? step : (1.0 / step);
            SetPreviewZoom(previewZoom * factor, e.GetPosition(PreviewScrollViewer));
        }

        private void PreviewScrollViewer_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left) SetPreviewZoom(1.0);
        }

        private void SetPreviewZoom(double targetZoom, Point? viewportPoint = null)
        {
            var clamped = Math.Max(0.1, Math.Min(16.0, targetZoom));
            if (Math.Abs(clamped - previewZoom) < 0.0001) return;

            var oldZoom = previewZoom;
            previewZoom = clamped;
            if (PreviewScaleTransform != null)
            {
                if (!viewportPoint.HasValue && UiAnimations.ShouldAnimateMicro)
                {
                    UiAnimations.AnimateScaleTo(PreviewScaleTransform, clamped, baseMs: 115.0);
                }
                else
                {
                    PreviewScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    PreviewScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    PreviewScaleTransform.ScaleX = clamped;
                    PreviewScaleTransform.ScaleY = clamped;
                }
            }

            if (PreviewScrollViewer != null && viewportPoint.HasValue)
            {
                var p = viewportPoint.Value;
                var scaleRatio = clamped / oldZoom;
                var nextX = (PreviewScrollViewer.HorizontalOffset + p.X) * scaleRatio - p.X;
                var nextY = (PreviewScrollViewer.VerticalOffset + p.Y) * scaleRatio - p.Y;
                PreviewScrollViewer.ScrollToHorizontalOffset(Math.Max(0, nextX));
                PreviewScrollViewer.ScrollToVerticalOffset(Math.Max(0, nextY));
            }

            StatusText.Text = $"{FormatTextureCount(items.Count)} · Масштаб: {(int)Math.Round(previewZoom * 100)}%";
        }

        private Task UpdatePreviewAsync()
        {
            activePreviewTask = UpdatePreviewCoreAsync();
            return activePreviewTask;
        }

        private async Task UpdatePreviewCoreAsync()
        {
            if (!(TextureList.SelectedItem is TextureItem item) || item.Texture == null || TextureImage == null)
            {
                return;
            }

            CancelAndDisposeAsync(ref previewCancellation);
            var cts = CancellationTokenSource.CreateLinkedTokenSource(windowCancellation.Token);
            previewCancellation = cts;
            var token = cts.Token;
            var version = ++previewVersion;
            var generation = loadGeneration;
            const int mip = 0;

            try
            {
                var currentKey = new MipCacheKey(generation, item.Name, mip);
                BitmapSource baseCurrent;
                lock (cacheLock)
                {
                    currentMipCache.TryGetValue(currentKey, out baseCurrent);
                }

                if (baseCurrent == null)
                {
                    baseCurrent = await Task.Run(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        var decoded = YtdTextureDecoder.DecodeMipBitmap(item.Texture, mip, out _);
                        Interlocked.Increment(ref decodedPreviewMipCount);
                        return decoded;
                    }, token);

                    lock (cacheLock)
                    {
                        if (generation == loadGeneration)
                        {
                            PutLru(currentMipCache, currentMipLru, currentKey, baseCurrent, MaxCurrentMipCacheEntries);
                        }
                    }
                }

                if (token.IsCancellationRequested || version != previewVersion || generation != loadGeneration) return;
                if (!ReferenceEquals(TextureList.SelectedItem, item)) return;

                TextureImage.Source = baseCurrent;
                if (UiAnimations.ShouldAnimateMicro)
                {
                    UiAnimations.AnimateFadeIn(TextureImage, baseMs: 120.0, startOpacity: 0.35);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (version == previewVersion)
                {
                    StatusText.Text = "Ошибка декодирования текстуры: " + ex.Message;
                }
            }
        }

        private static void PutLru(Dictionary<MipCacheKey, BitmapSource> map, LinkedList<MipCacheKey> lru, MipCacheKey key, BitmapSource value, int maxEntries)
        {
            if (map.ContainsKey(key))
            {
                lru.Remove(key);
                lru.AddLast(key);
                map[key] = value;
                return;
            }

            map[key] = value;
            lru.AddLast(key);
            while (map.Count > maxEntries && lru.First != null)
            {
                var oldest = lru.First.Value;
                lru.RemoveFirst();
                map.Remove(oldest);
            }
        }

        private async void Export_Click(object sender, RoutedEventArgs e)
        {
            if (!(TextureList.SelectedItem is TextureItem item) || item.Texture == null) return;
            var dialog = new SaveFileDialog { Filter = "PNG image|*.png", FileName = item.Name + ".png" };
            if (dialog.ShowDialog() != true) return;
            try
            {
                StatusText.Text = "Экспорт PNG…";
                await Task.Run(() =>
                {
                    var key = new MipCacheKey(loadGeneration, item.Name, 0);
                    BitmapSource bmp;
                    lock (cacheLock) currentMipCache.TryGetValue(key, out bmp);
                    bmp ??= YtdTextureDecoder.DecodeMipBitmap(item.Texture, 0, out _);
                    YtdTextureDecoder.SaveBitmapAsPng(bmp, dialog.FileName);
                });
                StatusText.Text = "PNG экспортирован: " + Path.GetFileName(dialog.FileName);
            }
            catch (Exception ex) { StatusText.Text = "Ошибка экспорта PNG: " + ex.Message; }
        }

        private async void ExportDds_Click(object sender, RoutedEventArgs e)
        {
            if (!(TextureList.SelectedItem is TextureItem item) || item.Texture == null) return;
            var dialog = new SaveFileDialog { Filter = "DDS texture|*.dds", FileName = item.Name + ".dds" };
            if (dialog.ShowDialog() != true) return;
            try
            {
                await Task.Run(() => File.WriteAllBytes(dialog.FileName, DDSIO.GetDDSFile(item.Texture)));
                StatusText.Text = "DDS экспортирован";
            }
            catch (Exception ex) { StatusText.Text = "Ошибка экспорта DDS: " + ex.Message; }
        }

        private async void Replace_Click(object sender, RoutedEventArgs e) { if (!(TextureList.SelectedItem is TextureItem item)) return; var d = TextureDialog(false); if (d.ShowDialog() != true) return; await MutateAsync(item.Name, "--replace-texture", sourcePath, item.Name, d.FileName); }
        private async void Add_Click(object sender, RoutedEventArgs e) { var d = TextureDialog(false); if (d.ShowDialog() != true) return; var name = PromptName("Добавить текстуру", Path.GetFileNameWithoutExtension(d.FileName)); if (name == null) return; await MutateAsync(name, "--add-texture", sourcePath, d.FileName, name); }
        private async void Delete_Click(object sender, RoutedEventArgs e) { if (!(TextureList.SelectedItem is TextureItem item)) return; if (MessageBox.Show(this, "Удалить «" + item.Name + "»?", "Texture Viewer", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return; await MutateAsync(null, "--delete-texture", sourcePath, item.Name); }
        private async void Rename_Click(object sender, RoutedEventArgs e) { if (!(TextureList.SelectedItem is TextureItem item)) return; var name = PromptName("Переименовать текстуру", item.Name); if (name == null || name == item.Name) return; await MutateAsync(name, "--rename-texture", sourcePath, item.Name, name); }

        private async void Parameters_Click(object sender, RoutedEventArgs e)
        {
            if (!(TextureList.SelectedItem is TextureItem item)) return;
            var mips = int.TryParse(item.Mips, out var parsed) ? parsed : item.MipCount;
            var dialog = new TextureParametersWindow(item.Name, item.Format, mips, item.Usage) { Owner = this };
            if (dialog.ShowDialog() != true) return;
            await MutateAsync(item.Name, "--texture-properties", sourcePath, item.Name, dialog.SelectedFormat,
                dialog.SelectedMipLevels.ToString(), dialog.SelectedUsage);
        }

        private async void BatchExport_Click(object sender, RoutedEventArgs e)
        {
            var d = new OpenFolderDialog { Title = "Папка экспорта текстур" };
            if (d.ShowDialog() != true) return;
            try
            {
                var snapshot = items.ToList();
                StatusText.Text = "Пакетный экспорт " + snapshot.Count + " текстур…";
                var count = await Task.Run(() =>
                {
                    var exported = 0;
                    foreach (var item in snapshot)
                    {
                        if (item.Texture == null) continue;
                        var safeName = string.Concat((item.Name ?? ("texture_" + exported)).Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
                        var ddsPath = Path.Combine(d.FolderName, safeName + ".dds");
                        File.WriteAllBytes(ddsPath, DDSIO.GetDDSFile(item.Texture));
                        try
                        {
                            var bmp = YtdTextureDecoder.DecodeMipBitmap(item.Texture, 0, out _);
                            YtdTextureDecoder.SaveBitmapAsPng(bmp, Path.Combine(d.FolderName, safeName + ".png"));
                        }
                        catch { }
                        exported++;
                    }
                    return exported;
                });
                StatusText.Text = "Экспортировано DDS + PNG: " + count;
            }
            catch (Exception ex) { StatusText.Text = "Ошибка пакетного экспорта: " + ex.Message; }
        }

        private async void Undo_Click(object sender, RoutedEventArgs e)
        {
            if (writing) return;
            if (undo.Count == 0) { StatusText.Text = "Нет операций для отмены"; return; }
            writing = true;
            try
            {
                var snapshot = undo.Peek();
                File.Copy(snapshot, sourcePath, true);
                undo.Pop();
                File.Delete(snapshot);
                modified = true;
                UpdateModifiedState();
                await LoadTexturesAsync();
                StatusText.Text = "Последняя операция отменена";
            }
            catch (Exception ex) { StatusText.Text = "Ошибка отмены: " + ex.Message; }
            finally { writing = false; }
        }

        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            if (writing) return;
            if (!modified) { StatusText.Text = "Нет изменений"; return; }
            if (saveCallback == null) { StatusText.Text = "Этот YTD открыт только для чтения"; return; }
            writing = true;
            try
            {
                await saveCallback(sourcePath);
                modified = false;
                CleanupUndo();
                UpdateModifiedState();
                StatusText.Text = "YTD сохранён";
            }
            catch (Exception ex) { StatusText.Text = "Ошибка сохранения: " + ex.Message; }
            finally { writing = false; }
        }

        private async Task MutateAsync(string selectName, string command, params string[] args)
        {
            if (writing) return;
            writing = true;
            var output = sourcePath + ".edited.ytd";
            var hasSnapshot = false;
            try
            {
                await EnsureWorkspaceInitializedAsync();
                PushUndo();
                hasSnapshot = true;
                StatusText.Text = "Запись YTD…";
                var handled = await Task.Run(() => InProcessYtdEditor.TryExecute(command, args, output));
                if (!handled)
                {
                    await RunHostAsync(new[] { command }.Concat(args).Concat(new[] { output }).ToArray());
                }
                CommitOutput(output);
                await LoadTexturesAsync(selectName);
                StatusText.Text = "Изменение готово. Нажмите «Сохранить».";
            }
            catch (Exception ex)
            {
                if (hasSnapshot) RestoreFailedMutation(output);
                StatusText.Text = ex.Message;
            }
            finally { writing = false; }
        }

        private void PushUndo() { var path = Path.Combine(workspaceDirectory, "undo-" + Guid.NewGuid().ToString("N") + ".ytd"); File.Copy(sourcePath, path, true); undo.Push(path); }
        private void CommitOutput(string output) { if (!File.Exists(output)) throw new InvalidDataException("Host не создал выходной YTD"); File.Copy(output, sourcePath, true); File.Delete(output); modified = true; UpdateModifiedState(); }
        private void RestoreFailedMutation(string output) { try { if (File.Exists(output)) File.Delete(output); } catch { } if (undo.Count > 0) { var snapshot = undo.Pop(); try { File.Copy(snapshot, sourcePath, true); File.Delete(snapshot); } catch { } } }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            if (writing) { e.Cancel = true; return; }
            if (!modified) return;
            var result = DarkConfirmDialog.Show(
                this,
                "Texture Viewer",
                "В YTD есть несохранённые изменения. Закрыть без сохранения?",
                allowCancel: false,
                yesLabel: "Закрыть",
                noLabel: "Отмена");
            if (result != MessageBoxResult.Yes) e.Cancel = true;
        }

        private void CleanupUndo() { foreach (var path in undo) try { File.Delete(path); } catch { } undo.Clear(); }

        private void CleanupWorkspace()
        {
            CancelAndDisposeAsync(ref thumbnailCancellation);
            CancelAndDisposeAsync(ref previewCancellation);
            CancelAndDisposeAsync(ref windowCancellation);
            CleanupUndo();
            try { if (Directory.Exists(workspaceDirectory)) Directory.Delete(workspaceDirectory, true); } catch { }
        }

        private static void CancelAndDisposeAsync(ref CancellationTokenSource cts)
        {
            var current = Interlocked.Exchange(ref cts, null);
            if (current == null) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { current.Cancel(); } catch { }
                try { current.Dispose(); } catch { }
            });
        }

        private static OpenFileDialog TextureDialog(bool multi) => new OpenFileDialog { Filter = "Textures|*.dds;*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff", Multiselect = multi };

        private static string FormatTextureCount(int count)
        {
            var mod100 = count % 100; var mod10 = count % 10;
            var word = mod100 >= 11 && mod100 <= 14 ? "текстур" : mod10 == 1 ? "текстура" : mod10 >= 2 && mod10 <= 4 ? "текстуры" : "текстур";
            return count + " " + word;
        }

        private void UpdateModifiedState()
        {
            if (ModifiedText != null) ModifiedText.Text = modified ? "Есть несохранённые изменения" : "Исходный YTD";
            if (ModifiedText != null) ModifiedText.Foreground = (Brush)FindResource(modified ? "Accent" : "Muted");
            if (UndoButton != null) UndoButton.IsEnabled = undo.Count > 0;
        }

        private string PromptName(string title, string initial)
        {
            var input = new TextBox { Text = initial, Margin = new Thickness(12, 8, 12, 8), MinWidth = 300 };
            var ok = new Button { Content = "Готово", IsDefault = true, Margin = new Thickness(4), Padding = new Thickness(12, 4, 12, 4) };
            var cancel = new Button { Content = "Отмена", IsCancel = true, Margin = new Thickness(4), Padding = new Thickness(12, 4, 12, 4) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(8) };
            buttons.Children.Add(cancel); buttons.Children.Add(ok);
            var panel = new DockPanel(); DockPanel.SetDock(buttons, Dock.Bottom); panel.Children.Add(buttons); panel.Children.Add(input);
            var dialog = new Window { Title = title, Owner = this, Content = panel, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = FindResource("Panel") as Brush, Foreground = FindResource("Text") as Brush };
            ok.Click += (_, __) => dialog.DialogResult = true;
            input.SelectAll(); input.Focus();
            return dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(input.Text) ? input.Text.Trim() : null;
        }

        private static async Task RunHostAsync(params string[] args)
        {
            var host = ConverterExecutable.Modern;
            var quoted = string.Join(" ", args.Select(x => "\"" + x.Replace("\"", "\\\"") + "\""));
            using var process = Process.Start(new ProcessStartInfo { FileName = host, UseShellExecute = false, CreateNoWindow = true, Arguments = quoted });
            if (process == null) throw new InvalidOperationException("Не удалось запустить texture converter");
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) throw new InvalidOperationException("Texture converter завершился с кодом " + process.ExitCode + ". Подробности в логе ModelConverter.");
        }

        private readonly struct MipCacheKey : IEquatable<MipCacheKey>
        {
            public MipCacheKey(int generation, string name, int mip)
            {
                Generation = generation;
                Name = name ?? string.Empty;
                Mip = mip;
            }

            public int Generation { get; }
            public string Name { get; }
            public int Mip { get; }

            public bool Equals(MipCacheKey other) => Generation == other.Generation && Mip == other.Mip && string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase);
            public override bool Equals(object obj) => obj is MipCacheKey other && Equals(other);
            public override int GetHashCode() => HashCode.Combine(Generation, StringComparer.OrdinalIgnoreCase.GetHashCode(Name), Mip);
        }

        private sealed class TextureItem : INotifyPropertyChanged
        {
            private ImageSource thumbnail;

            public string Name { get; set; }
            public Texture Texture { get; set; }
            public int Width { get; set; }
            public int Height { get; set; }
            public int MipCount { get; set; }
            public string Dimensions { get; set; }
            public string Format { get; set; }
            public string Mips { get; set; }
            public string Depth { get; set; }
            public string Usage { get; set; }
            public string Flags { get; set; }

            public ImageSource Thumbnail
            {
                get => thumbnail;
                set
                {
                    if (ReferenceEquals(thumbnail, value)) return;
                    thumbnail = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
                }
            }

            public event PropertyChangedEventHandler PropertyChanged;
        }
    }
}
