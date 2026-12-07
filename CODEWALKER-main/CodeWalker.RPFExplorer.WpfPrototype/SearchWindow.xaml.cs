using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class SearchWindow : Window
    {
        private readonly RpfCliBackend backend;
        private readonly List<string> roots;
        private readonly string currentRoot;
        private readonly ExplorerSettings settings;
        private readonly Func<RpfSearchResult, Task> openResult;
        private readonly Func<RpfSearchResult, Task> exportXml;
        private readonly BulkObservableCollection<RpfSearchResult> results = new BulkObservableCollection<RpfSearchResult>();
        private CancellationTokenSource cancellation;
        private long searchVersion;

        internal SearchWindow(RpfCliBackend backend, IEnumerable<string> roots, string currentRoot, string initialQuery,
            ExplorerSettings settings, Func<RpfSearchResult, Task> openResult, Func<RpfSearchResult, Task> exportXml, bool forceAllRoots = false, string allRootsLabel = null)
        {
            InitializeComponent();
            this.backend = backend; this.currentRoot = currentRoot; this.settings = settings; this.openResult = openResult; this.exportXml = exportXml;
            this.settings.SearchExcludedPaths ??= new List<string>();
            this.roots = roots.Where(path => File.Exists(path) || Directory.Exists(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            ResultsList.ItemsSource = results;
            ResultsList.SizeChanged += (_, __) => FitResultsColumns();
            QueryBox.ItemsSource = settings.SearchHistory;
            QueryBox.Text = initialQuery ?? string.Empty;
            ExtensionBox.Text = settings.SearchExtension ?? string.Empty;
            PathBox.Text = settings.SearchPathFilter ?? string.Empty;
            MinSizeBox.Text = settings.SearchMinSize ?? string.Empty;
            MaxSizeBox.Text = settings.SearchMaxSize ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(allRootsLabel) && ScopeBox.Items.Count > 0 && ScopeBox.Items[0] is System.Windows.Controls.ComboBoxItem allRootsItem)
                allRootsItem.Content = allRootsLabel;
            ScopeBox.SelectedIndex = forceAllRoots || settings.SearchAllRoots ? 0 : 1;
            Loaded += async (_, __) => { FitResultsColumns(); QueryBox.Focus(); if (!string.IsNullOrWhiteSpace(QueryBox.Text)) await SearchAsync(); };
        }

        private void FitResultsColumns()
        {
            if (ResultsList?.View is GridView view && view.Columns.Count >= 4)
            {
                MainWindow.FitGridViewColumns(
                    ResultsList,
                    view.Columns[0],
                    view.Columns[1],
                    view.Columns[2],
                    view.Columns[3],
                    84,
                    82,
                    0.36);
            }
        }

        private async void Search_Click(object sender, RoutedEventArgs e) => await SearchAsync();
        private void Cancel_Click(object sender, RoutedEventArgs e) => CancelActiveSearchAsync();

        internal Task RunSearchForBenchmarkAsync() => SearchAsync();

        private void CancelActiveSearchAsync()
        {
            var previous = cancellation;
            cancellation = null;
            if (previous == null) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { previous.Cancel(); } catch { }
                try { previous.Dispose(); } catch { }
            });
        }

        private async Task SearchAsync()
        {
            CancelActiveSearchAsync();
            var version = Interlocked.Increment(ref searchVersion);
            var cts = new CancellationTokenSource();
            cancellation = cts;
            var token = cts.Token;

            results.ReplaceAll(Array.Empty<RpfSearchResult>());
            if (SearchEmptyOverlay != null) SearchEmptyOverlay.Visibility = Visibility.Collapsed;
            StatusText.Text = "Поиск…";
            SaveSearchSettings();

            try
            {
                var query = QueryBox.Text.Trim();
                var extension = ExtensionBox.Text.Trim();
                var pathFilter = PathBox.Text.Trim();
                var min = ParseMegabytes(MinSizeBox.Text);
                var max = ParseMegabytes(MaxSizeBox.Text);
                var selectedRoots = (ScopeBox.SelectedIndex == 0 ? roots : new List<string> { currentRoot })
                    .Where(path => !string.IsNullOrWhiteSpace(path) && (File.Exists(path) || Directory.Exists(path)))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                const int maxWindowResults = 25000;
                var excludedPatterns = BuildNormalizedExclusionPatterns(settings.SearchExcludedPaths);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var gate = new object();
                var pendingUi = new List<RpfSearchResult>(256);
                var uiFlushScheduled = 0;
                var matchedTotal = 0;
                var excludedTotal = 0;
                long lastStatusTick = 0;
                var currentProgressText = string.Empty;

                void ScheduleUiFlush(int rootIdx, bool force)
                {
                    if (!force && Interlocked.CompareExchange(ref uiFlushScheduled, 1, 0) != 0) return;
                    _ = Task.Run(async () =>
                    {
                        if (!force) await Task.Delay(110).ConfigureAwait(false);
                        List<RpfSearchResult> slice = null;
                        lock (gate)
                        {
                            if (!force) Volatile.Write(ref uiFlushScheduled, 0);
                            if (pendingUi.Count > 0)
                            {
                                slice = new List<RpfSearchResult>(pendingUi);
                                pendingUi.Clear();
                            }
                        }
                        if (slice == null || slice.Count == 0 || version != Volatile.Read(ref searchVersion) || token.IsCancellationRequested) return;
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (version != Volatile.Read(ref searchVersion) || token.IsCancellationRequested) return;
                            results.AddRange(slice);
                            StatusText.Text = $"Поиск… найдено: {results.Count} · корень {rootIdx + 1}/{selectedRoots.Count}" +
                                (string.IsNullOrEmpty(currentProgressText) ? string.Empty : " · " + currentProgressText);
                        }, DispatcherPriority.Background);
                    });
                }

                for (var index = 0; index < selectedRoots.Count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var remainingWindow = maxWindowResults - Volatile.Read(ref matchedTotal);
                    if (remainingWindow <= 0) break;
                    var rootIndex = index;

                    void HandleBatch(IReadOnlyList<RpfSearchResult> batch)
                    {
                        if (version != Volatile.Read(ref searchVersion) || token.IsCancellationRequested || batch.Count == 0) return;
                        var accepted = new List<RpfSearchResult>(batch.Count);
                        var excludedDelta = 0;
                        lock (gate)
                        {
                            for (var i = 0; i < batch.Count; i++)
                            {
                                if (matchedTotal + accepted.Count >= maxWindowResults) break;
                                var item = batch[i];
                                var identity = (item.Archive ?? string.Empty) + "\0" + (item.Path ?? string.Empty);
                                if (!seen.Add(identity)) continue;
                                if (IsExcludedResult(item, excludedPatterns))
                                {
                                    excludedDelta++;
                                    continue;
                                }
                                accepted.Add(item);
                            }
                            if (accepted.Count > 0)
                            {
                                matchedTotal += accepted.Count;
                                pendingUi.AddRange(accepted);
                            }
                        }

                        if (excludedDelta > 0) Interlocked.Add(ref excludedTotal, excludedDelta);
                        if (accepted.Count == 0) return;
                        ScheduleUiFlush(rootIndex, force: false);
                    }

                    await SearchSingleRootAsync(
                        backend,
                        selectedRoots[index],
                        query,
                        extension,
                        pathFilter,
                        min,
                        max,
                        excludedPatterns,
                        text =>
                        {
                            if (version != Volatile.Read(ref searchVersion) || token.IsCancellationRequested) return;
                            var compact = (text ?? string.Empty).Replace("[search] ", string.Empty);
                            currentProgressText = compact;
                            var now = Environment.TickCount64;
                            var prev = Interlocked.Read(ref lastStatusTick);
                            if (now - prev < 120) return;
                            if (Interlocked.CompareExchange(ref lastStatusTick, now, prev) != prev) return;
                            Dispatcher.BeginInvoke((Action)(() =>
                            {
                                if (version != Volatile.Read(ref searchVersion) || token.IsCancellationRequested) return;
                                StatusText.Text = $"Поиск… найдено: {Volatile.Read(ref matchedTotal)} · корень {rootIndex + 1}/{selectedRoots.Count} · {compact}";
                            }), DispatcherPriority.Background);
                        },
                        HandleBatch,
                        token,
                        maxResults: remainingWindow);
                }

                await Dispatcher.InvokeAsync(() =>
                {
                    if (version != Volatile.Read(ref searchVersion)) return;
                    List<RpfSearchResult> tail = null;
                    lock (gate)
                    {
                        if (pendingUi.Count > 0)
                        {
                            tail = new List<RpfSearchResult>(pendingUi);
                            pendingUi.Clear();
                        }
                    }
                    if (tail != null && tail.Count > 0) results.AddRange(tail);
                    var excluded = Volatile.Read(ref excludedTotal);
                    if (results.Count == 0)
                    {
                        StatusText.Text = "Ничего не найдено · корней: " + selectedRoots.Count +
                            (excluded == 0 ? string.Empty : " · исключено: " + excluded);
                        if (SearchEmptyOverlay != null)
                        {
                            SearchEmptyTitle.Text = "Ничего не найдено";
                            SearchEmptySubtitle.Text = string.IsNullOrEmpty(query)
                                ? "Нет совпадений по заданным фильтрам."
                                : $"По запросу «{query}» совпадений не найдено.";
                            SearchEmptyOverlay.Visibility = Visibility.Visible;
                        }
                    }
                    else
                    {
                        if (SearchEmptyOverlay != null) SearchEmptyOverlay.Visibility = Visibility.Collapsed;
                        var truncatedNote = results.Count >= maxWindowResults ? $" (показаны первые {results.Count})" : string.Empty;
                        StatusText.Text = "Найдено: " + results.Count + truncatedNote + " · корней: " + selectedRoots.Count +
                            (excluded == 0 ? string.Empty : " · исключено: " + excluded);
                    }
                }, DispatcherPriority.Background);
            }
            catch (OperationCanceledException)
            {
                if (version == searchVersion)
                {
                    StatusText.Text = "Поиск отменён · найдено: " + results.Count;
                }
            }
            catch (Exception ex)
            {
                if (version == searchVersion)
                {
                    StatusText.Text = "Ошибка: " + ex.Message;
                    if (results.Count == 0 && SearchEmptyOverlay != null)
                    {
                        SearchEmptyTitle.Text = "Ошибка поиска";
                        SearchEmptySubtitle.Text = ex.Message;
                        SearchEmptyOverlay.Visibility = Visibility.Visible;
                    }
                }
            }
        }

        private void ClearFilters_Click(object sender, RoutedEventArgs e)
        {
            CancelActiveSearchAsync();
            QueryBox.Text = string.Empty;
            ExtensionBox.Text = string.Empty;
            PathBox.Text = string.Empty;
            MinSizeBox.Text = string.Empty;
            MaxSizeBox.Text = string.Empty;
            results.ReplaceAll(Array.Empty<RpfSearchResult>());
            if (SearchEmptyOverlay != null) SearchEmptyOverlay.Visibility = Visibility.Collapsed;
            StatusText.Text = "Фильтры очищены";
            QueryBox.Focus();
        }

        internal static async Task SearchGlobalRootAsync(
            RpfCliBackend backend,
            string rootPath,
            string query,
            IEnumerable<string> rawExcludedPaths,
            Action<string> reportProgress,
            Action<IReadOnlyList<RpfSearchResult>> onBatch,
            CancellationToken token,
            int maxResults = 0)
        {
            var excluded = BuildNormalizedExclusionPatterns(rawExcludedPaths);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void FilteredBatch(IReadOnlyList<RpfSearchResult> batch)
            {
                if (batch == null || batch.Count == 0 || token.IsCancellationRequested) return;
                var accepted = new List<RpfSearchResult>(batch.Count);
                foreach (var item in batch)
                {
                    var key = (item.Archive ?? string.Empty) + "\0" + (item.Path ?? string.Empty);
                    if (!seen.Add(key)) continue;
                    if (IsExcludedResult(item, excluded)) continue;
                    accepted.Add(item);
                }
                if (accepted.Count > 0) onBatch(accepted);
            }

            await SearchSingleRootAsync(backend, rootPath, query, null, null, null, null, excluded, reportProgress, FilteredBatch, token, maxResults);
        }

        private static async Task SearchSingleRootAsync(
            RpfCliBackend backend,
            string rootPath,
            string query,
            string extension,
            string pathFilter,
            long? minSize,
            long? maxSize,
            IReadOnlyList<NormalizedExclusionPattern> excludedPatterns,
            Action<string> reportProgress,
            Action<IReadOnlyList<RpfSearchResult>> onBatch,
            CancellationToken token,
            int maxResults = 0)
        {
            if (string.IsNullOrWhiteSpace(rootPath)) return;
            if (Directory.Exists(rootPath) && RpfNativeBridge.IsAvailable)
            {
                await SearchPhysicalRootNativeAsync(backend, rootPath, query, extension, pathFilter, minSize, maxSize, excludedPatterns, reportProgress, onBatch, token, maxResults);
                return;
            }

            if (File.Exists(rootPath) && RpfNativeBridge.IsAvailable)
            {
                var context = ExplorerSettings.Current != null ? RpfCliContext.FromSettings(ExplorerSettings.Current) : null;
                var (archiveOk, archiveResults, nativeError) = await Task.Run(() =>
                {
                    var ok = RpfNativeBridge.TrySearchArchives(
                        new[] { rootPath },
                        query,
                        extension,
                        pathFilter,
                        minSize,
                        maxSize,
                        context?.GtaPath,
                        context?.IsGen9 == true,
                        token,
                        out var rows,
                        out var err,
                        maxResults);
                    return (ok, rows, err);
                }, token);
                if (archiveOk && archiveResults != null)
                {
                    RpfNativeBridge.EmitBatches(archiveResults, 128, onBatch, token);
                    return;
                }
                if (!string.IsNullOrWhiteSpace(nativeError)) return;
            }

            var progress = new Progress<string>(text => reportProgress?.Invoke(text));
            await backend.SearchStreamAsync(rootPath, query, extension, pathFilter, minSize, maxSize, onBatch, progress, token);
        }

        private static async Task SearchPhysicalRootNativeAsync(
            RpfCliBackend backend,
            string rootPath,
            string query,
            string extension,
            string pathFilter,
            long? minSize,
            long? maxSize,
            IReadOnlyList<NormalizedExclusionPattern> excludedPatterns,
            Action<string> reportProgress,
            Action<IReadOnlyList<RpfSearchResult>> onBatch,
            CancellationToken token,
            int maxResults = 0)
        {
            List<(string Name, string Path, long Size)> hits = null;
            List<string> rpfArchives = null;
            var ok = await Task.Run(() => RpfNativeBridge.TrySearchPhysical(
                rootPath, query, extension, pathFilter, minSize, maxSize, token, out hits, out rpfArchives), token);
            if (!ok)
            {
                await backend.SearchStreamAsync(rootPath, query, extension, pathFilter, minSize, maxSize, onBatch,
                    reportProgress == null ? null : new Progress<string>(reportProgress), token);
                return;
            }

            var emittedCount = 0;
            if (hits != null && hits.Count > 0)
            {
                const int batchSize = 128;
                var buffer = new List<RpfSearchResult>(batchSize);
                foreach (var hit in hits)
                {
                    token.ThrowIfCancellationRequested();
                    if (maxResults > 0 && emittedCount >= maxResults) break;
                    buffer.Add(new RpfSearchResult
                    {
                        Type = "physical",
                        Name = hit.Name,
                        Path = hit.Path,
                        Archive = hit.Path,
                        Size = hit.Size
                    });
                    emittedCount++;
                    if (buffer.Count >= batchSize)
                    {
                        onBatch(buffer);
                        buffer = new List<RpfSearchResult>(batchSize);
                    }
                }
                if (buffer.Count > 0) onBatch(buffer);
            }

            if (maxResults > 0 && emittedCount >= maxResults) return;
            if (rpfArchives == null || rpfArchives.Count == 0) return;
            var eligibleRpfs = new List<string>(rpfArchives.Count);
            foreach (var rpfPath in rpfArchives)
            {
                var stub = new RpfSearchResult { Name = Path.GetFileName(rpfPath), Path = rpfPath, Archive = rpfPath };
                if (!IsExcludedResult(stub, excludedPatterns)) eligibleRpfs.Add(rpfPath);
            }
            if (eligibleRpfs.Count == 0) return;

            var rpfCount = 0;
            var context = ExplorerSettings.Current != null ? RpfCliContext.FromSettings(ExplorerSettings.Current) : null;
            const int firstArchiveBatch = 16;
            const int archiveBatchSize = 32;
            for (var start = 0; start < eligibleRpfs.Count; start += start == 0 ? firstArchiveBatch : archiveBatchSize)
            {
                token.ThrowIfCancellationRequested();
                var remaining = maxResults > 0 ? Math.Max(0, maxResults - emittedCount) : 0;
                if (maxResults > 0 && remaining <= 0) break;

                var count = Math.Min(start == 0 ? firstArchiveBatch : archiveBatchSize, eligibleRpfs.Count - start);
                var chunk = eligibleRpfs.GetRange(start, count);
                rpfCount += count;
                reportProgress?.Invoke($"архивы {rpfCount}/{eligibleRpfs.Count}: {Path.GetFileName(chunk[^1])}");

                var (archiveOk, archiveResults, nativeError) = await Task.Run(() =>
                {
                    var res = RpfNativeBridge.TrySearchArchives(
                        chunk,
                        query,
                        extension,
                        pathFilter,
                        minSize,
                        maxSize,
                        context?.GtaPath,
                        context?.IsGen9 == true,
                        token,
                        out var rows,
                        out var err,
                        remaining);
                    return (res, rows, err);
                }, token);

                if (archiveOk && archiveResults != null)
                {
                    if (archiveResults.Count > 0)
                    {
                        emittedCount += archiveResults.Count;
                        RpfNativeBridge.EmitBatches(archiveResults, 128, onBatch, token);
                    }
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(nativeError)) continue;

                foreach (var rpfPath in chunk)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        await backend.SearchStreamAsync(rpfPath, query, extension, pathFilter, minSize, maxSize, onBatch, null, token);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }
            }
        }

        private void SaveSearchSettings()
        {
            var query = QueryBox.Text.Trim();
            if (!string.IsNullOrEmpty(query))
            {
                settings.SearchHistory.RemoveAll(value => string.Equals(value, query, StringComparison.OrdinalIgnoreCase));
                settings.SearchHistory.Insert(0, query);
                if (settings.SearchHistory.Count > 30) settings.SearchHistory.RemoveRange(30, settings.SearchHistory.Count - 30);
                QueryBox.ItemsSource = null; QueryBox.ItemsSource = settings.SearchHistory;
            }
            settings.SearchExtension = ExtensionBox.Text; settings.SearchPathFilter = PathBox.Text;
            settings.SearchMinSize = MinSizeBox.Text; settings.SearchMaxSize = MaxSizeBox.Text;
            settings.SearchAllRoots = ScopeBox.SelectedIndex == 0; settings.Save();
        }

        private void Exclusions_Click(object sender, RoutedEventArgs e)
        {
            var editor = new Window
            {
                Title = "Исключения поиска",
                Width = 560,
                Height = 410,
                MinWidth = 460,
                MinHeight = 320,
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = (Brush)FindResource("Canvas"),
                Foreground = (Brush)FindResource("Text"),
                ShowInTaskbar = false
            };
            var layout = new Grid { Margin = new Thickness(18) };
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var title = new TextBlock { Text = "Исключить папки и файлы из поиска", FontSize = 14, FontWeight = FontWeights.SemiBold };
            var hint = new TextBlock { Text = "Одна папка, имя файла или часть пути на строку. Например: update\\x64 или cache.",
                Foreground = (Brush)FindResource("Muted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 7, 0, 8) };
            var text = new TextBox
            {
                AcceptsReturn = true,
                AcceptsTab = true,
                Text = string.Join(Environment.NewLine, settings.SearchExcludedPaths ?? new List<string>()),
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                TextWrapping = TextWrapping.NoWrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Padding = new Thickness(8)
            };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
            var cancel = new Button { Content = "Отмена", Width = 86, IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
            cancel.Style = (Style)FindResource("OutlineButton");
            var save = new Button { Content = "Сохранить", Width = 96, IsDefault = true };
            save.Style = (Style)FindResource("GoldButton");
            save.Click += (_, __) =>
            {
                settings.SearchExcludedPaths = text.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(NormalizeExcludePattern).Where(value => !string.IsNullOrWhiteSpace(value))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                settings.Save();
                editor.DialogResult = true;
            };
            buttons.Children.Add(cancel); buttons.Children.Add(save);
            Grid.SetRow(title, 0); Grid.SetRow(hint, 1); Grid.SetRow(text, 2); Grid.SetRow(buttons, 3);
            layout.Children.Add(title); layout.Children.Add(hint); layout.Children.Add(text); layout.Children.Add(buttons);
            editor.Content = layout;
            text.Focus();
            editor.ShowDialog();
            StatusText.Text = "Исключения поиска: " + settings.SearchExcludedPaths.Count;
        }

        private readonly struct NormalizedExclusionPattern
        {
            public NormalizedExclusionPattern(string pattern, bool hasBackslash)
            {
                Pattern = pattern;
                HasBackslash = hasBackslash;
                Prefix = pattern + "\\";
                Middle = "\\" + pattern + "\\";
            }

            public string Pattern { get; }
            public bool HasBackslash { get; }
            public string Prefix { get; }
            public string Middle { get; }
        }

        private static List<NormalizedExclusionPattern> BuildNormalizedExclusionPatterns(IEnumerable<string> rawPatterns)
        {
            var list = new List<NormalizedExclusionPattern>();
            if (rawPatterns == null) return list;
            foreach (var raw in rawPatterns)
            {
                var pattern = NormalizeExcludePattern(raw);
                if (string.IsNullOrWhiteSpace(pattern)) continue;
                list.Add(new NormalizedExclusionPattern(pattern, pattern.Contains("\\", StringComparison.Ordinal)));
            }
            return list;
        }

        private static bool IsExcludedResult(RpfSearchResult result, IReadOnlyList<NormalizedExclusionPattern> patterns)
        {
            if (result == null || patterns == null || patterns.Count == 0) return false;
            var path = NormalizeExcludePattern(result.Path);
            var archive = NormalizeExcludePattern(result.Archive);
            var name = NormalizeExcludePattern(result.Name);
            for (var i = 0; i < patterns.Count; i++)
            {
                var pattern = patterns[i];
                if (!pattern.HasBackslash)
                {
                    if (string.Equals(name, pattern.Pattern, StringComparison.OrdinalIgnoreCase) ||
                        ContainsPathSegment(path, pattern.Pattern) ||
                        ContainsPathSegment(archive, pattern.Pattern))
                    {
                        return true;
                    }
                    continue;
                }
                if (MatchesPath(path, pattern) || MatchesPath(archive, pattern)) return true;
            }
            return false;
        }

        private static bool MatchesPath(string value, NormalizedExclusionPattern pattern)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            return string.Equals(value, pattern.Pattern, StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith(pattern.Prefix, StringComparison.OrdinalIgnoreCase) ||
                value.Contains(pattern.Middle, StringComparison.OrdinalIgnoreCase);
        }

        private static bool ContainsPathSegment(string value, string segment)
        {
            if (string.IsNullOrWhiteSpace(value) || string.IsNullOrWhiteSpace(segment)) return false;
            return value.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries).Any(part => string.Equals(part, segment, StringComparison.OrdinalIgnoreCase));
        }

        private static string NormalizeExcludePattern(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            return value.Trim().Trim('"').Replace('/', '\\').Trim('\\').ToLowerInvariant();
        }

        private void ResultsList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            var item = WpfTreeHelper.FindParent<ListViewItem>(e.OriginalSource as DependencyObject);
            if (item != null) ResultsList.SelectedItem = item.DataContext;
            e.Handled = exportXml == null || ResultsList.SelectedItem is not RpfSearchResult result ||
                result.Type == "directory" || !ExplorerContextMenus.IsXmlResource(result.Name);
        }

        private async void ExportResultXml_Click(object sender, RoutedEventArgs e)
        {
            if (ResultsList.SelectedItem is RpfSearchResult result) await exportXml(result);
        }

        private async void ResultsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (!(ResultsList.SelectedItem is RpfSearchResult result) || openResult == null) return;
            Close();
            await openResult(result);
        }

        private void Export_Click(object sender, RoutedEventArgs e)
        {
            if (results.Count == 0) { StatusText.Text = "Нет результатов для экспорта"; return; }
            var dialog = new SaveFileDialog { Title = "Экспорт результатов поиска", Filter = "CSV UTF-8|*.csv", FileName = "rpf-search.csv", AddExtension = true };
            if (dialog.ShowDialog(this) != true) return;
            var lines = new List<string>
            {
                "# Excluded paths," + Csv(string.Join("; ", settings.SearchExcludedPaths ?? new List<string>())),
                "Name,Type,Size,Path,Archive"
            };
            lines.AddRange(results.Select(item => string.Join(",", Csv(item.Name), Csv(item.Type), item.Size.ToString(), Csv(item.Path), Csv(item.Archive))));
            File.WriteAllLines(dialog.FileName, lines, new UTF8Encoding(true));
            StatusText.Text = "Экспортировано: " + results.Count;
        }

        private static string Csv(string value) => "\"" + (value ?? string.Empty).Replace("\"", "\"\"") + "\"";
        private static long? ParseMegabytes(string value) => double.TryParse(value, out var mb) && mb >= 0 ? (long?)(mb * 1024 * 1024) : null;
        protected override void OnClosed(EventArgs e) { CancelActiveSearchAsync(); base.OnClosed(e); }
    }
}
