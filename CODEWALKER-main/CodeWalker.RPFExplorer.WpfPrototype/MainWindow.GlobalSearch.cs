using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class MainWindow
    {
        private readonly Dictionary<RpfNode, SearchTab> searchTabs = new();
        private SearchTab selectedSearch;
        private CancellationTokenSource globalSearchDebounce;
        private bool restoringGlobalSearch;
        private bool showingGlobalSearch => GlobalSearchToggle?.IsChecked == true;
        private const string SearchIconGeometry = "M 8,4.5 A 3.5,3.5 0 1 1 1,4.5 A 3.5,3.5 0 1 1 8,4.5 M 7,7 L 11,11";

        private sealed class SearchTab(ExplorerTreeNode root)
        {
            public ExplorerTreeNode Root { get; } = root;
            public string Query => Root.DisplayName;
            public BulkObservableCollection<FileRow> Rows { get; } = new();
            public CancellationTokenSource Cancellation { get; } = new();
            public Task Work { get; set; }
            public bool Running { get; set; }
            public bool Confirmed { get; set; }
            public string Status { get; set; } = string.Empty;
        }

        private static bool IsSearchNode(RpfNode node) => node?.Type == "search";

        private static Path CreateSearchTabIcon()
        {
            var icon = new Path
            {
                Data = Geometry.Parse(SearchIconGeometry),
                StrokeThickness = 1.65,
                StrokeEndLineCap = PenLineCap.Round,
                Stretch = Stretch.Uniform,
                Width = 12,
                Height = 12,
                Margin = new Thickness(0, 0, 5, 0)
            };
            icon.SetResourceReference(Shape.StrokeProperty, "Text");
            return icon;
        }

        private void InsertRegularRoot(ExplorerTreeNode root)
        {
            var firstSearch = treeRoots.FirstOrDefault(item => IsSearchNode(item.Node));
            if (firstSearch == null) treeRoots.Add(root);
            else treeRoots.Insert(treeRoots.IndexOf(firstSearch), root);
        }

        private void GlobalSearchToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (FileList == null || restoringGlobalSearch) return;
            CancelAndDisposeAsync(ref localFilterCancellation);
            Interlocked.Increment(ref filterVersion);
            if (showingGlobalSearch)
            {
                CancelAndDisposeAsync(ref navigationCancellation);
                EndNavigationBusyOverlay(Interlocked.Increment(ref navigationVersion));
                if (string.IsNullOrWhiteSpace(SearchBox?.Text))
                {
                    ShowSearchPrompt();
                    SearchBox?.Focus();
                }
                else _ = RunGlobalSearchDebouncedAsync(immediate: true);
                return;
            }

            CancelAndDisposeAsync(ref globalSearchDebounce);
            ConfirmSearchTab(selectedSearch);
            selectedSearch = null;
            restoringGlobalSearch = true;
            try { SearchBox?.Clear(); }
            finally { restoringGlobalSearch = false; }

            if (NavProgressBar != null) NavProgressBar.Visibility = Visibility.Collapsed;
            if (currentNode != null)
            {
                FolderTitle.Text = DisplayName(currentNode);
                BreadcrumbText.Text = currentNode.Path;
                RebuildBreadcrumb(currentNode);
                SelectTreeNodeVisual(currentNode);
            }
            RebuildRootTabs();
            RefreshFileListViewAsync(currentNode != null ? (currentRows.Count + " объектов · " + currentNode.Path) : "Локальный фильтр");
        }

        private void ShowSearchPrompt()
        {
            selectedSearch = null;
            MeasureFileListColumns(Array.Empty<FileRow>());
            FileList.ItemsSource = Array.Empty<FileRow>();
            FolderTitle.Text = "Поиск";
            BreadcrumbText.Text = string.Empty;
            StatusText.Text = "Введите запрос для глобального поиска";
            FolderCountText.Text = FileCountText.Text = "0";
            ItemCountText.Text = "0 объектов";
            UpdateSearchEmptyState(false);
            if (NavProgressBar != null) NavProgressBar.Visibility = Visibility.Collapsed;
            RebuildRootTabs();
        }

        private void RestoreGlobalSearch(SearchTab search, bool preserveInput = false)
        {
            CancelAndDisposeAsync(ref globalSearchDebounce);
            CancelAndDisposeAsync(ref localFilterCancellation);
            Interlocked.Increment(ref filterVersion);
            CancelAndDisposeAsync(ref navigationCancellation);
            EndNavigationBusyOverlay(Interlocked.Increment(ref navigationVersion));
            selectedSearch = search;
            restoringGlobalSearch = true;
            try
            {
                GlobalSearchToggle.IsChecked = true;
                if (!preserveInput) SearchBox.Text = search.Query;
            }
            finally { restoringGlobalSearch = false; }
            RestoreTreeVisualSelection(selectedTreeNode, search.Root);
            FolderTitle.Text = search.Query;
            BreadcrumbText.Text = search.Query;
            RebuildBreadcrumb(search.Root.Node);
            RebuildRootTabs();
            DisplayGlobalSearch();
        }

        private void LeaveGlobalSearch()
        {
            if (GlobalSearchToggle?.IsChecked == true) GlobalSearchToggle.IsChecked = false;
        }

        private bool RemoveSearchTab(SearchTab tab)
        {
            if (!searchTabs.Remove(tab.Root.Node)) return false;
            tab.Cancellation.Cancel();
            tab.Cancellation.Dispose();
            var priorSuppression = suppressTreeSelection;
            suppressTreeSelection = true;
            try
            {
                UnregisterTreeNodeSubtree(tab.Root);
                treeRoots.Remove(tab.Root);
            }
            finally { suppressTreeSelection = priorSuppression; }
            return true;
        }

        private void CloseSearchTab(SearchTab tab)
        {
            if (!RemoveSearchTab(tab)) return;
            if (ReferenceEquals(selectedSearch, tab))
            {
                var other = treeRoots.LastOrDefault(item => IsSearchNode(item.Node));
                if (other != null && searchTabs.TryGetValue(other.Node, out var next))
                {
                    ConfirmSearchTab(next);
                    RestoreGlobalSearch(next);
                    return;
                }
                LeaveGlobalSearch();
            }
            RebuildRootTabs();
        }

        private void ConfirmSearchTab(SearchTab search)
        {
            if (search == null || search.Confirmed) return;
            search.Confirmed = true;
            if (!search.Running && search.Work?.IsCompletedSuccessfully == true)
                CaptureSearch(search.Query, true, search.Rows);
        }

        private void ClearSearchTabs()
        {
            CancelAndDisposeAsync(ref globalSearchDebounce);
            foreach (var tab in searchTabs.Values)
            {
                tab.Cancellation.Cancel();
                tab.Cancellation.Dispose();
            }
            searchTabs.Clear();
            selectedSearch = null;
        }

        private bool IsVisibleSearch(SearchTab search) => showingGlobalSearch && ReferenceEquals(selectedSearch, search);

        private void UpdateGlobalSearchCounts(SearchTab search)
        {
            var folders = search.Rows.Count(row => row.IsContainer && !row.IsArchive);
            FolderCountText.Text = folders.ToString();
            FileCountText.Text = (search.Rows.Count - folders).ToString();
            ItemCountText.Text = search.Rows.Count + " объектов";
        }

        private void DisplayGlobalSearch()
        {
            if (!showingGlobalSearch || selectedSearch is not { } search) return;
            if (!search.Running)
                foreach (var row in search.Rows)
                    row.ShowThumbnail = settings.ShowThumbnails;
            var direction = activeSortDirection;
            var property = activeSortProperty;
            var group = settings.GroupFileCategories && property == nameof(FileRow.Name) && !search.Running && search.Rows.Count <= 2000;
            var view = new ListCollectionView(search.Rows)
            {
                CustomSort = Comparer<FileRow>.Create((left, right) => CompareFileRows(left, right, property, direction, group))
            };
            if (group) view.GroupDescriptions.Add(FileRowCategoryGroupDescription.Instance);
            var selection = FileList.SelectedItem;
            MeasureFileListColumns(search.Rows);
            FileList.ItemsSource = view;
            if (selection != null && view.Contains(selection)) FileList.SelectedItem = selection;
            UpdateGlobalSearchCounts(search);
            StatusText.Text = search.Status;
            if (NavProgressBar != null) NavProgressBar.Visibility = search.Running ? Visibility.Visible : Visibility.Collapsed;
            UpdateSearchEmptyState(!search.Running && search.Rows.Count == 0, subtitle: search.Status, isGlobal: true);
        }

        private async Task RunGlobalSearchDebouncedAsync(bool immediate)
        {
            CancelAndDisposeAsync(ref globalSearchDebounce);
            var query = (SearchBox?.Text ?? string.Empty).Trim();
            if (query.Length == 0) return;
            var debounce = new CancellationTokenSource();
            globalSearchDebounce = debounce;
            try
            {
                if (!immediate) await Task.Delay(250, debounce.Token);
                if (debounce.IsCancellationRequested || !showingGlobalSearch) return;

                var existing = searchTabs.Values.FirstOrDefault(tab => string.Equals(tab.Query, query, StringComparison.OrdinalIgnoreCase));
                if (selectedSearch is { Confirmed: false } draft && !ReferenceEquals(draft, existing))
                {
                    var refiningDraft = query.StartsWith(draft.Query, StringComparison.OrdinalIgnoreCase) ||
                        draft.Query.StartsWith(query, StringComparison.OrdinalIgnoreCase);
                    if (refiningDraft) RemoveSearchTab(draft);
                    else ConfirmSearchTab(draft);
                }
                if (existing != null)
                {
                    if (immediate) ConfirmSearchTab(existing);
                    if (!IsVisibleSearch(existing)) RestoreGlobalSearch(existing, preserveInput: true);
                    if (existing.Work != null) await existing.Work;
                    return;
                }

                var roots = CollectGlobalSearchRoots();
                var node = new RpfNode { Name = query, Type = "search", IsLoaded = true };
                var icon = new DrawingImage(new GeometryDrawing(null, new Pen(Brushes.White, 1.65), Geometry.Parse(SearchIconGeometry)));
                icon.Freeze();
                var root = new ExplorerTreeNode(node, query, icon, null);
                var search = new SearchTab(root)
                {
                    Running = roots.Count > 0,
                    Confirmed = immediate,
                    Status = roots.Count > 0 ? $"Поиск «{query}»… " : "Откройте или закрепите папку или RPF для глобального поиска."
                };
                treeRoots.Add(root);
                RegisterTreeNodeSubtree(root);
                searchTabs.Add(node, search);
                RestoreGlobalSearch(search, preserveInput: true);
                if (roots.Count == 0) return;
                search.Work = SearchGlobalTabAsync(search, roots);
                await search.Work;
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (ReferenceEquals(globalSearchDebounce, debounce))
                {
                    globalSearchDebounce = null;
                    debounce.Dispose();
                }
            }
        }

        private async Task SearchGlobalTabAsync(SearchTab search, IReadOnlyList<string> roots)
        {
            const int limit = 5000;
            var token = search.Cancellation.Token;
            var watch = Stopwatch.StartNew();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new List<FileRow>(256);
            var gate = new object();
            var total = 0;
            var scheduled = false;
            var exclusions = settings.SearchExcludedPaths?.ToArray();

            void FlushRows()
            {
                FileRow[] slice;
                lock (gate)
                {
                    scheduled = false;
                    if (token.IsCancellationRequested || pending.Count == 0) return;
                    slice = pending.ToArray();
                    pending.Clear();
                }
                if (IsVisibleSearch(search)) MeasureFileListColumns(slice, growOnly: true);
                search.Rows.AddRange(slice);
                if (IsVisibleSearch(search)) UpdateGlobalSearchCounts(search);
            }

            async Task FlushSoonAsync()
            {
                try
                {
                    if (Volatile.Read(ref total) > 256)
                        await Task.Delay(85, token).ConfigureAwait(false);
                    if (!Dispatcher.HasShutdownStarted)
                        await Dispatcher.InvokeAsync(FlushRows, DispatcherPriority.Background, token);
                }
                catch (OperationCanceledException) { }
            }

            try
            {
                await Task.Run(async () =>
                {
                    foreach (var root in roots)
                    {
                        token.ThrowIfCancellationRequested();
                        var remaining = limit - Volatile.Read(ref total);
                        if (remaining <= 0) break;
                        await SearchWindow.SearchGlobalRootAsync(backend, root, search.Query, exclusions, null, batch =>
                        {
                            if (token.IsCancellationRequested) return;
                            lock (gate)
                            {
                                foreach (var result in batch)
                                {
                                    if (total >= limit) break;
                                    if (!seen.Add((result.Archive ?? string.Empty) + "\0" + result.Path)) continue;
                                    pending.Add(FileRow.FromSearchResult(result, showThumbnail: false));
                                    total++;
                                }
                                if (pending.Count == 0 || scheduled) return;
                                scheduled = true;
                            }
                            _ = FlushSoonAsync();
                        }, token, maxResults: remaining);
                    }
                }, token);
                token.ThrowIfCancellationRequested();
                FlushRows();
                search.Status = search.Rows.Count == 0
                    ? $"По запросу «{search.Query}» ничего не найдено"
                    : $"«{search.Query}» · {search.Rows.Count:N0} совпадений" +
                      (search.Rows.Count >= limit ? " · уточните запрос" : string.Empty);
                search.Status += " · " + TimeLabel(watch.Elapsed);
                if (search.Confirmed) CaptureSearch(search.Query, true, search.Rows);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { search.Status = "Ошибка глобального поиска: " + ex.Message; }
            finally
            {
                search.Running = false;
                if (IsVisibleSearch(search)) DisplayGlobalSearch();
            }
        }
    }
}
