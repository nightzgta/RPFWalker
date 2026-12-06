using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public sealed record SearchHistoryResult(string Name, string Path, string Archive, string Type, string SelectionPath = null);
    public sealed record SearchHistoryItem(string Query, bool Global, int Count, SearchHistoryResult[] Results);

    public partial class MainWindow
    {
        private SearchHistoryItem pendingSearch;
        private bool searchHistoryLoading;
        private Task fileRowStream = Task.CompletedTask;

        private static string TimeLabel(TimeSpan elapsed) => elapsed.TotalSeconds < 1
            ? $"{elapsed.TotalMilliseconds:N0} мс" : $"{elapsed.TotalSeconds:0.00} с";

        private SearchHistoryResult ToRecentResult(FileRow row)
        {
            if (row.GlobalSearchResult is { } hit)
                return new(hit.Name, hit.Path, hit.Archive, hit.Type);

            var node = row.Node;
            if (node == null) return null;
            var physical = node.IsPhysicalFile || node.IsPhysicalDirectory;
            return new(row.Name, physical ? node.SourcePath : row.Path, physical ? null : GetArchivePath(node) ?? currentArchivePath,
                physical ? "physical" : row.IsContainer && !row.IsArchive ? "directory" : node.Type);
        }

        private void CaptureSearch(string query, bool global, IReadOnlyList<FileRow> results)
        {
            if (string.IsNullOrWhiteSpace(query) || query.Length > 256) return;
            pendingSearch = new(query, global, results.Count, results.Take(5).Select(ToRecentResult).OfType<SearchHistoryResult>().ToArray());
            if (!SearchBox.IsKeyboardFocusWithin) RememberSearch();
        }

        private void RememberSearch()
        {
            if (pendingSearch is not { } entry) return;
            pendingSearch = null;
            settings.RecentSearches ??= new();
            settings.RecentSearches.RemoveAll(item => item == null ||
                item.Global == entry.Global && string.Equals(item.Query, entry.Query, StringComparison.OrdinalIgnoreCase));
            settings.RecentSearches.Insert(0, entry);
            if (settings.RecentSearches.Count > 10) settings.RecentSearches.RemoveRange(10, settings.RecentSearches.Count - 10);
        }

        private void RememberLocation(SearchHistoryResult entry)
        {
            if (entry == null || string.IsNullOrWhiteSpace(entry.Path)) return;
            settings.RecentLocations ??= new();
            var previous = settings.RecentLocations.Find(item => SameLocation(item, entry));
            entry = entry with { SelectionPath = entry.SelectionPath ?? previous?.SelectionPath };
            settings.RecentLocations.RemoveAll(item => item == null || SameLocation(item, entry));
            settings.RecentLocations.Insert(0, entry);
            if (settings.RecentLocations.Count > 16) settings.RecentLocations.RemoveRange(16, settings.RecentLocations.Count - 16);
        }

        private static bool SameLocation(SearchHistoryResult item, SearchHistoryResult entry) => item != null &&
            string.Equals(item.Path, entry.Path, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(item.Archive, entry.Archive, StringComparison.OrdinalIgnoreCase);

        private static SearchHistoryResult RecentFolder(RpfNode node, string archive) => new(DisplayName(node),
            node.IsPhysicalDirectory ? node.SourcePath : node.Path, node.IsPhysicalDirectory ? null : archive,
            node.IsPhysicalDirectory ? "physical" : "directory");

        private void RememberCurrentFolderSelection()
        {
            if (currentNode == null || FileList.SelectedItem is not FileRow { GlobalSearchResult: null } row ||
                !ReferenceEquals(row.Node?.Parent, currentNode)) return;
            RememberLocation(RecentFolder(currentNode, ResolveArchivePathForNode(currentNode)) with { SelectionPath = row.Path });
        }

        private void SearchBox_RememberSearch(object sender, KeyboardFocusChangedEventArgs e)
        {
            RememberSearch();
            if (SearchBox.IsKeyboardFocusWithin || SearchHistoryContent.IsKeyboardFocusWithin) return;
            SearchHistoryPopup.IsOpen = false;
        }

        private void Window_CloseSearchHistory(object sender, EventArgs e)
        {
            if (SearchHistoryPopup != null) SearchHistoryPopup.IsOpen = false;
        }

        private void SearchBox_ShowHistory(object sender, RoutedEventArgs e)
        {
            if (SearchHistoryPopup == null || searchHistoryLoading || SearchHistoryPopup.IsOpen || !SearchBox.IsKeyboardFocusWithin) return;
            RememberSearch();
            var queries = (settings.RecentSearches ?? new()).OfType<SearchHistoryItem>().Take(4).ToArray();
            var recent = (settings.RecentLocations ?? new()).OfType<SearchHistoryResult>().Take(4).ToArray();
            if (queries.Length == 0 && recent.Length == 0) return;

            SearchHistoryContent.Children.Clear();
            void Heading(string label)
            {
                var heading = new TextBlock { Text = label, Margin = new Thickness(6, 4, 6, 2), FontSize = 9, FontWeight = FontWeights.SemiBold };
                heading.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                SearchHistoryContent.Children.Add(heading);
            }
            void AddButton(string label, string hint, Func<Task> action, int indent = 0, int? count = null)
            {
                var text = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis };
                var row = new DockPanel();
                if (count is int matches)
                {
                    var badge = new TextBlock { Text = matches.ToString("N0"), Margin = new Thickness(8, 0, 0, 0), FontSize = 10 };
                    badge.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                    DockPanel.SetDock(badge, Dock.Right);
                    row.Children.Add(badge);
                }
                row.Children.Add(text);
                var button = new Button
                {
                    Content = row, ToolTip = hint, Height = 22, MinHeight = 22, FontSize = 11, Padding = new Thickness(6, 0, 6, 0),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(indent, 0, 0, 0),
                    Focusable = false
                };
                button.SetResourceReference(StyleProperty, "ChromeButton");
                button.Click += async (_, _) =>
                {
                    SearchHistoryPopup.IsOpen = false;
                    searchHistoryLoading = true;
                    try { await action(); }
                    catch (Exception ex) { ShowError("Не удалось открыть историю", ex); }
                    finally { searchHistoryLoading = false; }
                };
                SearchHistoryContent.Children.Add(button);
            }
            if (queries.Length > 0) Heading("НЕДАВНИЕ ЗАПРОСЫ");
            foreach (var query in queries)
            {
                AddButton(query.Query, query.Global ? "Глобальный поиск" : "Фильтр папки", () =>
                {
                    GlobalSearchToggle.IsChecked = query.Global;
                    if (SearchBox.Text == query.Query) SearchBox_TextChanged(SearchBox, null);
                    else SearchBox.Text = query.Query;
                    SearchBox.Focus();
                    SearchBox.CaretIndex = SearchBox.Text.Length;
                    return Task.CompletedTask;
                }, count: query.Count);
                if (query.Results?.FirstOrDefault() is { } result)
                    AddButton(result.Name, result.Path, () => JumpToRecentAsync(result), 10);
            }
            if (recent.Length > 0) Heading("НЕДАВНО ОТКРЫТЫЕ");
            foreach (var result in recent) AddButton(result.Name, result.Path, () => JumpToRecentAsync(result));
            SearchHistoryPopup.IsOpen = true;
        }

        private async Task JumpToRecentAsync(SearchHistoryResult entry)
        {
            if (entry == null) return;
            if (entry.Type == "physical" ? !File.Exists(entry.Path) && !Directory.Exists(entry.Path) : !File.Exists(entry.Archive))
            {
                StatusText.Text = "Ресурс был удалён или перемещён";
                return;
            }
            GlobalSearchToggle.IsChecked = false;
            SearchBox.Text = "";
            await OpenSearchResultAsync(new RpfSearchResult
            {
                Name = entry.Name, Path = entry.Path, Archive = entry.Archive ?? "", Type = entry.Type
            });
            await RestoreSelectedPathAsync(entry.SelectionPath);
        }

        private async Task RestoreSelectedPathAsync(string selectionPath)
        {
            if (selectionPath == null) return;
            var displayedRows = FileList.ItemsSource;
            var navigation = navigationVersion;
            await fileRowStream;
            if (navigation != navigationVersion || !ReferenceEquals(displayedRows, FileList.ItemsSource)) return;
            var row = FileList.Items.OfType<FileRow>().FirstOrDefault(candidate =>
                string.Equals(candidate.Path, selectionPath, StringComparison.OrdinalIgnoreCase));
            if (row == null) return;
            FileList.SelectedItem = row;
            FileList.ScrollIntoView(row);
        }
    }
}
