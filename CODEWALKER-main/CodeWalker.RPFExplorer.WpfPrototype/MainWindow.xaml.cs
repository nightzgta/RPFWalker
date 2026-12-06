using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class MainWindow : Window
    {
        private readonly RpfCliBackend backend = new RpfCliBackend();
        private readonly ObservableCollection<ExplorerTreeNode> treeRoots = new ObservableCollection<ExplorerTreeNode>();
        private readonly Dictionary<RpfNode, ExplorerTreeNode> treeNodeMap = new Dictionary<RpfNode, ExplorerTreeNode>();
        private readonly Dictionary<ExplorerTreeNode, CancellationTokenSource> treeExpansionCancellations = new Dictionary<ExplorerTreeNode, CancellationTokenSource>();
        private ExplorerTreeNode selectedTreeNode;
        private List<FileRow> currentRows = new List<FileRow>();
        private string currentArchivePath;
        private CancellationTokenSource operationCancellation;
        private CancellationTokenSource navigationCancellation;
        private long navigationVersion;
        private long completedNavigationVersion;
        private long filterVersion;
        private bool navigationBusyOverlayVisible;
        private long operationStartedAt;
        private RpfNode currentNode;
        private RpfNode rootNode;
        private Stack<HistoryEntry> backHistory = new Stack<HistoryEntry>();
        private Stack<HistoryEntry> forwardHistory = new Stack<HistoryEntry>();
        private readonly Dictionary<RpfNode, RootNavigationState> navigationStates = new Dictionary<RpfNode, RootNavigationState>();
        private bool suppressHistory;
        private bool suppressTreeSelection;
        private bool editMode = true;
        private bool operationRunning;
        private bool operationIsWrite;
        private readonly List<FileRow> copiedEntries = new List<FileRow>();
        private string copiedArchivePath;
        private bool copiedEntriesCut;
        private string gtaRootPath;
        private RpfNode gtaRootNode;
        private readonly Dictionary<RpfNode, string> rootArchivePaths = new Dictionary<RpfNode, string>();
        private CancellationTokenSource folderSizeCancellation;
        private CancellationTokenSource thumbnailCancellation;
        private CancellationTokenSource inspectorPreviewCancellation;
        private CancellationTokenSource globalSearchCancellation;
        private CancellationTokenSource localFilterCancellation;
        private CancellationTokenSource startupRestoreCancellation;
        private long globalSearchVersion;
        private readonly BulkObservableCollection<FileRow> globalSearchRows = new();
        private ExplorerTreeNode globalSearchRoot;
        private string globalSearchQuery = string.Empty;
        private string globalSearchStatus = string.Empty;
        private bool globalSearchRunning;
        private bool restoringGlobalSearch;
        private bool showingGlobalSearch => globalSearchRoot != null && GlobalSearchToggle?.IsChecked == true;

        private long inspectorPreviewVersion;
        private readonly SemaphoreSlim thumbnailGate = new SemaphoreSlim(2, 2);
        private readonly SemaphoreSlim archiveMetadataGate = new SemaphoreSlim(2, 2);
        private const int ThumbnailMemoryCacheLimit = 256;
        private readonly Dictionary<string, ImageSource> thumbnailMemoryCache = new Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<string> thumbnailCacheOrder = new Queue<string>();
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Size, bool Truncated, long StampTicks)> PhysicalFolderSizeCache =
            new System.Collections.Concurrent.ConcurrentDictionary<string, (long Size, bool Truncated, long StampTicks)>(StringComparer.OrdinalIgnoreCase);
        private string activeSortProperty = "Name";
        private ListSortDirection activeSortDirection = ListSortDirection.Ascending;
        private readonly ExplorerSettings settings = ExplorerSettings.Load();
        private Point dragStartPoint;
        private bool fileDragArmed;
        private object pendingSingleSelectItem;
        private int treeCenterVersion;
        private bool outboundDragRunning;
        private bool marqueeArmed;
        private bool marqueeActive;
        private bool marqueeAdditive;
        private Point marqueeStart;
        private HashSet<object> marqueeInitialSelection = new HashSet<object>();
        private ScrollViewer fileListScrollViewer;
        private Border draggingTabBorder;
        private RpfNode draggingTabRoot;
        private double tabDragStartMouseX;
        private double tabDragAnchorLeft;
        private bool tabDragging;
        private FileRow activeInlineRenameRow;
        private bool inlineRenameCommitInFlight;
        private bool restoringTreeSelection;
        private FileSystemWatcher activeDirWatcher;
        private DispatcherTimer autoRefreshTimer;
        private DispatcherTimer physicalPollTimer;
        private HwndSource hwndSource;
        private long lastMouseNavTick;
        private bool pendingAutoRefresh;
        private bool autoRefreshInFlight;
        private string watchedTargetPath;
        private bool watchedIsArchiveFile;
        private long watchedArchiveStampTicks;
        private long watchedArchiveLength;
        private (string Key, GridViewColumn Column)[] columnCatalog;
        private readonly Dictionary<GridViewColumn, double> pendingColumnWidths = new();
        private DispatcherOperation pendingColumnMeasure;
        private static readonly string[] DefaultVisibleColumnKeys = { "Name", "Type", "Size", "Path" };

        internal event Action<NavProfileSample> NavProfileRecorded;
        internal event Action<int> FolderSizeBatchApplied;
        internal NavProfileSample LastNavProfile { get; private set; }
        internal double LastStartupActiveReadyMs { get; private set; }
        internal Task StartupBackgroundRestoreTask { get; private set; } = Task.CompletedTask;

        public MainWindow()
        {
            UiAnimations.Initialize();
            InitializeComponent();
            ArchiveTree.ItemsSource = treeRoots;
            ExplorerKeyBindings.Normalize(settings);
            ThemeManager.Apply(settings.Theme);
            CacheManager.Configure(settings.CacheLimitMb, settings.CacheMaxAgeDays);
            editMode = settings.StartInEditMode;
            UpdateEditModeUi();
            ApplyDebugConsoleVisibility();
            ApplySavedLayout();
            if (!RpfNativeBridge.IsAvailable)
            {
                _ = backend.WarmUpReadWorkerAsync();
            }
            ApplyPreparedFileView(PreparedFileView.Empty);
            UpdateSortHeaderIndicators();
            FileList.PreviewMouseLeftButtonUp += FileList_PreviewMouseLeftButtonUp;
            FileList.LostMouseCapture += FileList_LostMouseCapture;
            CommandBindings.Add(new CommandBinding(NavigationCommands.BrowseBack, (s, args) => { Back_Click(s, args); args.Handled = true; }));
            CommandBindings.Add(new CommandBinding(NavigationCommands.BrowseForward, (s, args) => { Forward_Click(s, args); args.Handled = true; }));
            autoRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
            autoRefreshTimer.Tick += AutoRefreshTimer_Tick;
            physicalPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(950) };
            physicalPollTimer.Tick += PhysicalPollTimer_Tick;
            Activated += MainWindow_Activated;
            StatusText.Text = "Поиск папки GTA V…";
            Loaded += MainWindow_Loaded;
        }

        private void Window_StateChanged(object sender, EventArgs e)
        {
            if (MaxRestorePath == null) return;
            MaxRestorePath.Data = WindowState == WindowState.Maximized
                ? Geometry.Parse("M 0.5,2.5 H 6.5 V 8.5 H 0.5 Z M 2.5,2.5 V 0.5 H 8.5 V 6.5 H 6.5")
                : Geometry.Parse("M 0.5,0.5 H 8.5 V 8.5 H 0.5 Z");
        }

        private void Settings_Click(object sender, RoutedEventArgs e)
        {
            new SettingsWindow(settings, ApplySettingsFromDialog) { Owner = this }.ShowDialog();
        }

        private void ApplySettingsFromDialog()
        {
            if (settings.AddDefaultDlcPacksFavorite(settings.GtaPath)) SaveSettingsQuietly();
            editMode = settings.StartInEditMode;
            UpdateEditModeUi();
            ApplyDebugConsoleVisibility();
            ThemeManager.Apply(settings.Theme, settings.AccentColorHex, settings.ListDensity, settings.UiFontSize);
            ApplyVisibleColumnsFromSettings();
            ApplyInspectorVisibility();
            if (settings.HighlightActiveTreePath)
            {
                if (currentNode != null) SelectTreeNodeVisual(currentNode);
            }
            else
            {
                ClearTreeVisualSelection();
            }
            CacheManager.Configure(settings.CacheLimitMb, settings.CacheMaxAgeDays);
            RebuildRootTabs();
            RebuildPinnedPanel();
            if (currentNode != null) RebuildBreadcrumb(currentNode);
            RefreshFileListViewAsync("Настройки применены");
        }

        private void ApplySavedLayout()
        {
            var defaultW = Math.Max(MinWidth, Math.Min(1360.0, SystemParameters.WorkArea.Width - 60.0));
            var defaultH = Math.Max(MinHeight, Math.Min(820.0, SystemParameters.WorkArea.Height - 60.0));
            if (settings.LayoutVersion < 4)
            {
                settings.WindowLeft = double.NaN;
                settings.WindowTop = double.NaN;
                settings.WindowWidth = defaultW;
                settings.WindowHeight = defaultH;
                settings.Maximized = false;
                settings.ShowInspector = false;
                settings.TreeWidth = 248;
                settings.NameWidth = 340;
                settings.TypeWidth = 135;
                settings.SizeWidth = 96;
                settings.PathWidth = 430;
                settings.ExtensionWidth = 96;
                settings.AttributesWidth = 165;
                settings.ModifiedWidth = 135;
                settings.VisibleColumns = new List<string>(DefaultVisibleColumnKeys);
                settings.LayoutVersion = 4;
                try { settings.Save(); } catch { }
            }
            var savedWidth = double.IsFinite(settings.WindowWidth) && settings.WindowWidth >= MinWidth ? settings.WindowWidth : defaultW;
            var savedHeight = double.IsFinite(settings.WindowHeight) && settings.WindowHeight >= MinHeight ? settings.WindowHeight : defaultH;
            Width = Math.Max(MinWidth, savedWidth);
            Height = Math.Max(MinHeight, savedHeight);
            if (double.IsFinite(settings.WindowLeft) && double.IsFinite(settings.WindowTop))
            {
                var vsLeft = SystemParameters.VirtualScreenLeft;
                var vsTop = SystemParameters.VirtualScreenTop;
                var vsRight = vsLeft + SystemParameters.VirtualScreenWidth;
                var vsBottom = vsTop + SystemParameters.VirtualScreenHeight;
                if (settings.WindowLeft >= vsLeft - Width + 80 && settings.WindowLeft <= vsRight - 80 &&
                    settings.WindowTop >= vsTop - 20 && settings.WindowTop <= vsBottom - 60)
                {
                    Left = settings.WindowLeft;
                    Top = settings.WindowTop;
                    WindowStartupLocation = WindowStartupLocation.Manual;
                }
                else
                {
                    settings.WindowLeft = double.NaN;
                    settings.WindowTop = double.NaN;
                }
            }
            else
            {
                settings.WindowLeft = double.NaN;
                settings.WindowTop = double.NaN;
            }
            var treeW = double.IsFinite(settings.TreeWidth) ? settings.TreeWidth : 248.0;
            TreeColumn.Width = new GridLength(Math.Clamp(treeW, 190, 420));
            InitializeColumnCatalog();
            ApplyVisibleColumnsFromSettings();
            ApplyInspectorVisibility();
            if (settings.Maximized) WindowState = WindowState.Maximized;
        }

        private void InitializeColumnCatalog()
        {
            if (columnCatalog != null) return;
            columnCatalog = new[]
            {
                ("Name", NameColumn),
                ("Type", TypeColumn),
                ("Size", SizeColumn),
                ("Path", PathColumn),
                ("Extension", ExtensionColumn),
                ("Attributes", AttributesColumn),
                ("Modified", ModifiedColumn)
            };
        }

        private void ApplyVisibleColumnsFromSettings()
        {
            InitializeColumnCatalog();
            if (FileGridView == null) return;
            if (settings.VisibleColumns == null || settings.VisibleColumns.Count == 0)
            {
                settings.VisibleColumns = new List<string>(DefaultVisibleColumnKeys);
            }
            var visibleSet = new HashSet<string>(settings.VisibleColumns, StringComparer.OrdinalIgnoreCase);
            visibleSet.Add("Name");

            FileGridView.Columns.Clear();
            foreach (var entry in columnCatalog)
            {
                if (visibleSet.Contains(entry.Key) && entry.Column != null)
                {
                    FileGridView.Columns.Add(entry.Column);
                }
            }
            MeasureFileListColumns();
        }

        private void SaveVisibleColumnsToSettings()
        {
            if (FileGridView != null && columnCatalog != null)
            {
                settings.VisibleColumns = columnCatalog
                    .Where(entry => FileGridView.Columns.Contains(entry.Column))
                    .Select(entry => entry.Key)
                    .ToList();
            }
        }

        private void ApplyInspectorVisibility()
        {
            // Viewer panels always open as standalone windows (no embedded preview pane in Explorer).
            settings.ShowInspector = false;
            if (InspectorPanel != null) InspectorPanel.Visibility = Visibility.Collapsed;
            if (InspectorSplitter != null) InspectorSplitter.Visibility = Visibility.Collapsed;
            if (InspectorSplitterColumn != null) InspectorSplitterColumn.Width = new GridLength(0);
            if (InspectorColumn != null)
            {
                InspectorColumn.MinWidth = 0;
                InspectorColumn.Width = new GridLength(0);
            }
        }

        private void FileListColumnHeader_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is GridViewColumnHeader header &&
                header.Template?.FindName("PART_HeaderGripper", header) is Thumb gripper)
            {
                gripper.IsHitTestVisible = false;
            }
        }

        private void MeasureFileListColumns()
        {
            pendingColumnWidths.Clear();
            foreach (var column in FileGridView.Columns)
            {
                // Reset WPF's previous automatic measurement when the listing changes.
                column.Width = column.ActualWidth;
                column.Width = double.NaN;
            }
        }

        private void FileListCell_WidthNeeded(object sender, EventArgs e)
        {
            var cell = (FileListMeasuredCell)sender;
            var column = columnCatalog.FirstOrDefault(entry => entry.Key == cell.ColumnKey).Column;
            if (column == null || !FileGridView.Columns.Contains(column)) return;

            var requiredWidth = cell.RequiredColumnWidth;
            if (pendingColumnWidths.TryGetValue(column, out var pendingWidth) && pendingWidth >= requiredWidth) return;

            pendingColumnWidths[column] = requiredWidth;
            pendingColumnMeasure ??= Dispatcher.InvokeAsync(ApplyPendingColumnWidths, DispatcherPriority.Loaded);
        }

        private void ApplyPendingColumnWidths()
        {
            pendingColumnMeasure = null;
            foreach (var (column, width) in pendingColumnWidths)
            {
                if (width > column.ActualWidth + 0.5)
                {
                    column.Width = width;
                }
            }
            pendingColumnWidths.Clear();
        }

        internal static void FitGridViewColumns(
            ListView listView,
            GridViewColumn nameCol,
            GridViewColumn typeCol,
            GridViewColumn sizeCol,
            GridViewColumn pathCol,
            double preferredTypeWidth,
            double preferredSizeWidth,
            double nameRatio)
        {
            if (listView == null || nameCol == null || typeCol == null || sizeCol == null || pathCol == null) return;
            var viewportWidth = listView.ActualWidth;
            if (double.IsNaN(viewportWidth) || viewportWidth <= 40) return;

            var avail = Math.Max(240, viewportWidth - SystemParameters.VerticalScrollBarWidth - 10);
            var typeW = Math.Floor(Math.Min(preferredTypeWidth, avail * 0.18));
            var sizeW = Math.Floor(Math.Min(preferredSizeWidth, avail * 0.16));
            var remaining = Math.Max(120, avail - typeW - sizeW);
            var nameW = Math.Floor(remaining * nameRatio);
            var pathW = Math.Max(60, Math.Floor(remaining - nameW));

            nameCol.Width = nameW;
            typeCol.Width = typeW;
            sizeCol.Width = sizeW;
            pathCol.Width = pathW;
        }

        private void ToggleInspector_Click(object sender, RoutedEventArgs e)
        {
            settings.ShowInspector = !settings.ShowInspector;
            ApplyInspectorVisibility();
            try { settings.Save(); } catch { }
            if (settings.ShowInspector && FileList?.SelectedItem is FileRow row) UpdateInspectorPreview(row);
            else ClearInspectorPreview();
        }

        private void ActivateRoot(RpfNode root, bool reset = false)
        {
            if (root == null) return;
            if (rootNode != null) navigationStates[rootNode] = new RootNavigationState(backHistory, forwardHistory);
            rootNode = root;
            if (reset || !navigationStates.TryGetValue(root, out var state))
            {
                backHistory = new Stack<HistoryEntry>(); forwardHistory = new Stack<HistoryEntry>();
                navigationStates[root] = new RootNavigationState(backHistory, forwardHistory);
            }
            else { backHistory = state.Back; forwardHistory = state.Forward; }
            UpdateNavigationButtons();
        }

        private void AddRecent(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            settings.Recent.RemoveAll(value => string.Equals(value, path, StringComparison.OrdinalIgnoreCase));
            settings.Recent.Insert(0, path);
            if (settings.Recent.Count > 15) settings.Recent.RemoveRange(15, settings.Recent.Count - 15);
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            Loaded -= MainWindow_Loaded;
            var startupWatch = Stopwatch.StartNew();
            _ = Task.Run(() => RpfNativeBridge.TryEnsureKeysLoaded(settings.GtaPath, settings.GtaGen9, out _));
            CancelAndDisposeAsync(ref startupRestoreCancellation);
            startupRestoreCancellation = new CancellationTokenSource();
            var startupToken = startupRestoreCancellation.Token;
            var pinnedSet = new HashSet<string>(
                (settings.Favorites ?? new List<string>()).Where(p => !string.IsNullOrWhiteSpace(p)),
                StringComparer.OrdinalIgnoreCase);
            var savedRoots = (settings.OpenRoots ?? new List<string>())
                .Where(path => !string.IsNullOrWhiteSpace(path) && pinnedSet.Contains(path))
                .Concat(pinnedSet)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var arguments = Environment.GetCommandLineArgs();
            if (arguments.Length > 2 && string.Equals(arguments[1], "--model", StringComparison.OrdinalIgnoreCase) && File.Exists(arguments[2]))
            {
                string ycd=null,clip=null;for(var i=3;i<arguments.Length-1;i++){if(string.Equals(arguments[i],"--ycd",StringComparison.OrdinalIgnoreCase))ycd=arguments[++i];else if(string.Equals(arguments[i],"--clip",StringComparison.OrdinalIgnoreCase))clip=arguments[++i];}
                new ModelViewerWindow(arguments[2], Path.GetFileName(arguments[2]), arguments[2], ycd, clip) { Owner = this }.Show();
                StartupBackgroundRestoreTask = RestoreStartupAfterViewerAsync(savedRoots, startupToken);
                return;
            }
            if (arguments.Length > 2 && string.Equals(arguments[1], "--texture", StringComparison.OrdinalIgnoreCase) && File.Exists(arguments[2]))
            {
                var texturePath = Path.GetFullPath(arguments[2]);
                new TextureViewerWindow(texturePath, Path.GetFileName(texturePath), savedPath =>
                {
                    if (!RequireEditMode()) return Task.CompletedTask;
                    File.Copy(savedPath, texturePath, true);
                    return Task.CompletedTask;
                }) { Owner = this }.Show();
                StartupBackgroundRestoreTask = RestoreStartupAfterViewerAsync(savedRoots, startupToken);
                return;
            }
            if (arguments.Length > 2 && string.Equals(arguments[1], "--structured", StringComparison.OrdinalIgnoreCase) && File.Exists(arguments[2]))
            {
                OpenStructuredViewer(arguments[2], Path.GetFileName(arguments[2]));
                StartupBackgroundRestoreTask = RestoreStartupAfterViewerAsync(savedRoots, startupToken);
                return;
            }
            if (arguments.Length > 2 && string.Equals(arguments[1], "--audio", StringComparison.OrdinalIgnoreCase) && File.Exists(arguments[2]))
            {
                new AudioViewerWindow(arguments[2], Path.GetFileName(arguments[2])) { Owner = this }.Show();
                StartupBackgroundRestoreTask = RestoreStartupAfterViewerAsync(savedRoots, startupToken);
                return;
            }
            if (arguments.Length > 1 && (File.Exists(arguments[1]) || Directory.Exists(arguments[1])))
            {
                await OpenPathAsync(arguments[1]);
                LastStartupActiveReadyMs = startupWatch.Elapsed.TotalMilliseconds;
                AppLog.Write("[STARTUP] directPath readyMs=" + LastStartupActiveReadyMs.ToString("F1", CultureInfo.InvariantCulture));
                StartupBackgroundRestoreTask = RestoreDirectLaunchRootsInBackgroundAsync(savedRoots, arguments[1], startupToken);
                return;
            }

            await OpenGtaRootAsync(activateAsCurrent: true);
            LastStartupActiveReadyMs = startupWatch.Elapsed.TotalMilliseconds;
            AppLog.Write("[STARTUP] gtaRoot readyMs=" + LastStartupActiveReadyMs.ToString("F1", CultureInfo.InvariantCulture));
            StartupBackgroundRestoreTask = RestoreSavedRootsInBackgroundAsync(savedRoots, gtaRootPath, startupToken);
        }

        private async Task RestoreStartupAfterViewerAsync(IReadOnlyList<string> savedRoots, CancellationToken token)
        {
            if (token.IsCancellationRequested) return;
            await OpenGtaRootAsync(activateAsCurrent: currentNode == null);
            await RestoreSavedRootsInBackgroundAsync(savedRoots, gtaRootPath, token);
        }

        private async Task RestoreDirectLaunchRootsInBackgroundAsync(IReadOnlyList<string> savedRoots, string launchedPath, CancellationToken token)
        {
            if (token.IsCancellationRequested) return;
            await OpenGtaRootAsync(activateAsCurrent: currentNode == null);
            await RestoreSavedRootsInBackgroundAsync(savedRoots, launchedPath, token);
        }

        private async Task OpenGtaRootAsync(bool activateAsCurrent = true)
        {
            var initialNavVersion = Volatile.Read(ref navigationVersion);
            var gtaPath = await Task.Run(FindGtaVFolder);
            var navSuperseded = !activateAsCurrent ||
                Volatile.Read(ref navigationVersion) != initialNavVersion ||
                currentNode != null;
            if (string.IsNullOrEmpty(gtaPath))
            {
                if (navSuperseded) return;
                ClearTreeRoots();
                ApplyPreparedFileView(PreparedFileView.Empty);
                BreadcrumbPanel.Children.Clear();
                StatusText.Text = "GTA V не найдена · нажмите «Открыть» для выбора RPF";
                return;
            }

            var isGen9 = File.Exists(Path.Combine(gtaPath, "GTA5_Enhanced.exe")) &&
                !File.Exists(Path.Combine(gtaPath, "GTA5.exe"));
            var addedDefaultFavorite = settings.AddDefaultDlcPacksFavorite(gtaPath);
            if (addedDefaultFavorite || !string.Equals(settings.GtaPath, gtaPath, StringComparison.OrdinalIgnoreCase) || settings.GtaGen9 != isGen9)
            {
                settings.GtaPath = gtaPath;
                settings.GtaGen9 = isGen9;
                try { settings.Save(); } catch (Exception ex) { AppLog.Write("GTA SETTINGS SAVE FAIL: " + ex); }
            }

            var root = await Task.Run(() => RpfNode.FromPhysicalDirectory(gtaPath, "GTA V"));
            gtaRootPath = gtaPath;
            gtaRootNode = root;
            _ = Task.Run(() => RpfNativeBridge.TryEnsureKeysLoaded(gtaPath, isGen9, out _));

            if (!activateAsCurrent ||
                Volatile.Read(ref navigationVersion) != initialNavVersion ||
                currentNode != null)
            {
                AddBackgroundRootToTree(root, "GTA V", null, insertAtFront: true, expandRoot: false);
                RebuildRootTabs();
                RebuildPinnedPanel();
                return;
            }

            var prepared = await Task.Run(() => PrepareFileView(root, string.Empty, activeSortProperty, activeSortDirection, settings.ShowThumbnails));
            if (Volatile.Read(ref navigationVersion) != initialNavVersion || currentNode != null)
            {
                AddBackgroundRootToTree(root, "GTA V", null, insertAtFront: true, expandRoot: false);
                RebuildRootTabs();
                RebuildPinnedPanel();
                return;
            }

            rootArchivePaths[root] = null;
            PopulateTree(root, "GTA V", expandRoot: true);
            CommitNavigationAtomic(root, null, prepared, addHistory: false, selectTree: true, resetRootHistory: true);
            Title = "GTA V — RPF Walker";
            StatusText.Text = prepared.AllRows.Count + " объектов · " + gtaPath;
        }

        private void AddBackgroundRootToTree(RpfNode root, string displayName, string archivePath, bool insertAtFront = false, bool expandRoot = false)
        {
            if (root == null) return;
            var rootIdentity = !string.IsNullOrEmpty(archivePath) ? archivePath : root.SourcePath;
            if (ReferenceEquals(root, gtaRootNode) && treeRoots.Any(item => ReferenceEquals(item.Node, gtaRootNode)))
                return;

            if (!string.IsNullOrWhiteSpace(rootIdentity) && treeRoots.Any(item =>
                item.Node != null && string.Equals(
                    rootArchivePaths.TryGetValue(item.Node, out var existingArchive) && !string.IsNullOrEmpty(existingArchive)
                        ? existingArchive
                        : item.Node.SourcePath,
                    rootIdentity,
                    StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            rootArchivePaths[root] = archivePath;
            suppressTreeSelection = true;
            try
            {
                var treeNode = CreateTreeNode(root, displayName);
                if (insertAtFront) treeRoots.Insert(0, treeNode);
                else treeRoots.Add(treeNode);
                RegisterTreeNodeSubtree(treeNode);
                if (expandRoot) treeNode.SetExpandedSilently(true);
            }
            finally
            {
                suppressTreeSelection = false;
            }
            RebuildRootTabs();
            RebuildPinnedPanel();
        }

        internal Task RestoreSavedRootsInBackgroundForTestAsync(IReadOnlyList<string> savedRoots, string skipPath, CancellationToken token) =>
            RestoreSavedRootsInBackgroundAsync(savedRoots, skipPath, token);

        private async Task RestoreSavedRootsInBackgroundAsync(IReadOnlyList<string> savedRoots, string skipPath, CancellationToken token)
        {
            if (savedRoots == null || savedRoots.Count == 0) return;

            foreach (var savedRoot in savedRoots)
            {
                if (token.IsCancellationRequested) break;
                if (string.IsNullOrWhiteSpace(savedRoot)) continue;
                if (!string.IsNullOrWhiteSpace(gtaRootPath) && string.Equals(savedRoot, gtaRootPath, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrWhiteSpace(skipPath) && string.Equals(savedRoot, skipPath, StringComparison.OrdinalIgnoreCase)) continue;

                try
                {
                    if (File.Exists(savedRoot) && savedRoot.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))
                    {
                        var root = await backend.BrowseAsync(savedRoot, null, null, token);
                        if (token.IsCancellationRequested || root == null) continue;
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (!token.IsCancellationRequested)
                            {
                                AddBackgroundRootToTree(root, Path.GetFileName(savedRoot), savedRoot);
                            }
                        }, DispatcherPriority.Background);
                    }
                    else if (Directory.Exists(savedRoot))
                    {
                        var displayName = new DirectoryInfo(savedRoot).Name;
                        if (string.IsNullOrWhiteSpace(displayName)) displayName = savedRoot;
                        var root = await Task.Run(() => RpfNode.FromPhysicalDirectory(savedRoot, displayName), token);
                        if (token.IsCancellationRequested || root == null) continue;
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (!token.IsCancellationRequested)
                            {
                                AddBackgroundRootToTree(root, displayName, null);
                            }
                        }, DispatcherPriority.Background);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    AppLog.Write("BACKGROUND ROOT SKIPPED: " + savedRoot + Environment.NewLine + ex.Message);
                }
            }
        }

        private string FindGtaVFolder()
        {
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(settings.GtaPath)) candidates.Add(settings.GtaPath);
            foreach (var keyPath in new[]
            {
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Rockstar Games\Grand Theft Auto V",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Rockstar Games\Grand Theft Auto V"
            })
            {
                var value = Registry.GetValue(keyPath, "InstallFolder", null) as string;
                if (!string.IsNullOrWhiteSpace(value)) candidates.Add(value);
            }
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            candidates.AddRange(new[]
            {
                Path.Combine(programFiles, "Rockstar Games", "Grand Theft Auto V"),
                Path.Combine(programFilesX86, "Steam", "steamapps", "common", "Grand Theft Auto V"),
                Path.Combine(programFiles, "Epic Games", "GTAV"),
                @"C:\Games\Grand Theft Auto V",
                @"D:\Games\Grand Theft Auto V"
            });
            return candidates.FirstOrDefault(IsGtaInstallPath);
        }

        private static bool IsGtaInstallPath(string path)
        {
            return Directory.Exists(path) &&
                (File.Exists(Path.Combine(path, "GTA5.exe")) ||
                 File.Exists(Path.Combine(path, "GTA5_Enhanced.exe")) ||
                 File.Exists(Path.Combine(path, "PlayGTAV.exe")));
        }

        private async void OpenArchive_Click(object sender, RoutedEventArgs e)
        {
            var initial = settings.Recent.Select(path => Directory.Exists(path) ? path : Path.GetDirectoryName(path)).FirstOrDefault(Directory.Exists);
            const string folderSentinel = "Выбрать текущую папку";
            var dialog = new OpenFileDialog
            {
                Title = "Открыть папку, RPF или поддерживаемый файл",
                InitialDirectory = initial ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Filter = "Поддерживаемые файлы|*.rpf;*.rpf.template;*.ydd;*.ydr;*.yft;*.ytd;*.ymap;*.ytyp;*.ybn;*.ynv;*.ypt;*.ycd;*.awc;*.fxc;*.xml;*.txt;*.meta|RPF Archive|*.rpf;*.rpf.template|GTA V assets|*.ydd;*.ydr;*.yft;*.ytd;*.ymap;*.ytyp;*.ybn;*.ynv;*.ypt;*.ycd;*.awc;*.fxc|Все файлы|*.*",
                CheckFileExists = false,
                CheckPathExists = true,
                ValidateNames = false,
                Multiselect = false,
                FileName = folderSentinel
            };
            if (dialog.ShowDialog(this) != true) return;

            var selectedPath = ResolveUnifiedOpenSelection(dialog.FileName, folderSentinel);
            await OpenPathAsync(selectedPath);
        }

        internal static string ResolveUnifiedOpenSelection(string selectedPath, string folderSentinel)
        {
            if (string.IsNullOrWhiteSpace(selectedPath) || File.Exists(selectedPath) || Directory.Exists(selectedPath)) return selectedPath;

            // OpenFileDialog appends the active filter extension to the placeholder. For example,
            // clicking Open in C:\Desktop can return C:\Desktop\"Выбрать текущую папку.rpf".
            // Strip every appended extension only while recognizing our exact placeholder; an
            // existing real file with the same name has already been handled above.
            var candidate = Path.GetFileName(selectedPath);
            while (!string.IsNullOrEmpty(candidate) && Path.HasExtension(candidate))
                candidate = Path.GetFileNameWithoutExtension(candidate);
            return string.Equals(candidate, folderSentinel, StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(selectedPath)
                : selectedPath;
        }

        private async Task OpenPathAsync(string path)
        {
            var clean = NormalizeInputPath(path);
            if (string.IsNullOrWhiteSpace(clean)) return;

            var directPhysical = ResolveExistingPhysicalPath(clean);
            if (!string.IsNullOrEmpty(directPhysical))
            {
                if (Directory.Exists(directPhysical)) { await OpenPhysicalFolderAsync(directPhysical); return; }
                if (directPhysical.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) || directPhysical.EndsWith(".rpf.template", StringComparison.OrdinalIgnoreCase))
                { await OpenArchiveAsync(directPhysical); return; }
                OpenPhysicalFile(directPhysical);
                return;
            }

            if (TrySplitCompositeArchivePath(clean, out var archivePath, out var internalSubPath))
            {
                await OpenCompositeArchivePathAsync(archivePath, internalSubPath);
                return;
            }

            StatusText.Text = "Путь не найден: " + path;
        }

        private static string NormalizeInputPath(string path)
        {
            var value = (path ?? string.Empty).Trim();
            if (value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"')
            {
                value = value.Substring(1, value.Length - 2).Trim();
            }
            return value.Replace('/', '\\').TrimEnd('\\');
        }

        internal static string BuildFullCompositePath(string archivePath, string internalPath)
        {
            var cleanArchive = NormalizeRpfPath(archivePath).Trim();
            var cleanInternal = (internalPath ?? string.Empty).Trim().Replace('/', '\\');
            if (string.IsNullOrWhiteSpace(cleanArchive)) return cleanInternal;
            if (string.IsNullOrWhiteSpace(cleanInternal)) return cleanArchive;

            var cleanInternalNoTrail = cleanInternal.TrimEnd('\\');
            var archiveFileName = Path.GetFileName(cleanArchive);
            if (cleanInternalNoTrail.Equals(cleanArchive, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(archiveFileName) && cleanInternalNoTrail.Equals(archiveFileName, StringComparison.OrdinalIgnoreCase)))
            {
                return cleanArchive;
            }

            cleanInternal = cleanInternal.TrimStart('\\');
            if (cleanInternal.StartsWith(cleanArchive + "\\", StringComparison.OrdinalIgnoreCase))
            {
                return cleanInternal;
            }

            if (!string.IsNullOrEmpty(archiveFileName) &&
                cleanInternal.StartsWith(archiveFileName + "\\", StringComparison.OrdinalIgnoreCase))
            {
                cleanInternal = cleanInternal.Substring(archiveFileName.Length + 1);
            }

            return string.IsNullOrEmpty(cleanInternal) ? cleanArchive : cleanArchive + "\\" + cleanInternal;
        }

        private string ResolveExistingPhysicalPath(string cleanPath)
        {
            foreach (var candidate in EnumeratePathCandidates(cleanPath))
            {
                if (Directory.Exists(candidate) || File.Exists(candidate)) return candidate;
            }
            return null;
        }

        private IEnumerable<string> EnumeratePathCandidates(string cleanPath)
        {
            if (string.IsNullOrWhiteSpace(cleanPath)) yield break;
            var yielded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (Path.IsPathRooted(cleanPath))
            {
                if (yielded.Add(cleanPath)) yield return cleanPath;
                yield break;
            }

            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (!string.IsNullOrEmpty(desktop))
            {
                if (cleanPath.StartsWith("Desktop\\", StringComparison.OrdinalIgnoreCase))
                {
                    var trimmed = Path.Combine(desktop, cleanPath.Substring("Desktop\\".Length));
                    if (yielded.Add(trimmed)) yield return trimmed;
                }
                else if (cleanPath.StartsWith("Рабочий стол\\", StringComparison.OrdinalIgnoreCase))
                {
                    var trimmed = Path.Combine(desktop, cleanPath.Substring("Рабочий стол\\".Length));
                    if (yielded.Add(trimmed)) yield return trimmed;
                }
                var fromDesktop = Path.Combine(desktop, cleanPath);
                if (yielded.Add(fromDesktop)) yield return fromDesktop;
            }

            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(userProfile))
            {
                var fromProfile = Path.Combine(userProfile, cleanPath);
                if (yielded.Add(fromProfile)) yield return fromProfile;
            }

            var firstSlash = cleanPath.IndexOf('\\');
            var firstSeg = firstSlash > 0 ? cleanPath.Substring(0, firstSlash) : cleanPath;
            foreach (var root in CollectGlobalSearchRoots())
            {
                if (Directory.Exists(root))
                {
                    var combined = Path.Combine(root, cleanPath);
                    if (yielded.Add(combined)) yield return combined;

                    var rootName = Path.GetFileName(root.TrimEnd('\\'));
                    var rootParent = Path.GetDirectoryName(root);
                    if (!string.IsNullOrEmpty(rootName) && !string.IsNullOrEmpty(rootParent) &&
                        string.Equals(rootName, firstSeg, StringComparison.OrdinalIgnoreCase))
                    {
                        var siblingCombined = Path.Combine(rootParent, cleanPath);
                        if (yielded.Add(siblingCombined)) yield return siblingCombined;
                    }
                }
                else if (File.Exists(root))
                {
                    var archiveName = Path.GetFileName(root);
                    var archiveDir = Path.GetDirectoryName(root);
                    if (!string.IsNullOrEmpty(archiveName) && !string.IsNullOrEmpty(archiveDir) &&
                        string.Equals(archiveName, firstSeg, StringComparison.OrdinalIgnoreCase))
                    {
                        var fromArchiveDir = Path.Combine(archiveDir, cleanPath);
                        if (yielded.Add(fromArchiveDir)) yield return fromArchiveDir;
                    }
                }
            }
        }

        private bool TrySplitCompositeArchivePath(string rawPath, out string physicalArchivePath, out string internalSubPath)
        {
            physicalArchivePath = null;
            internalSubPath = string.Empty;
            var clean = NormalizeInputPath(rawPath);
            if (string.IsNullOrWhiteSpace(clean)) return false;

            var sepIdx = clean.IndexOf(" :: ", StringComparison.Ordinal);
            if (sepIdx > 0)
            {
                var left = clean.Substring(0, sepIdx).Trim();
                var right = clean.Substring(sepIdx + 4).Trim().TrimStart('\\');
                var resolvedArchive = ResolveExistingPhysicalPath(left);
                if (!string.IsNullOrEmpty(resolvedArchive) && File.Exists(resolvedArchive))
                {
                    physicalArchivePath = resolvedArchive;
                    internalSubPath = right;
                    return true;
                }
            }

            foreach (var candidate in EnumeratePathCandidates(clean))
            {
                var searchFrom = 0;
                while (searchFrom < candidate.Length)
                {
                    var rpfTplIdx = candidate.IndexOf(".rpf.template\\", searchFrom, StringComparison.OrdinalIgnoreCase);
                    var rpfIdx = candidate.IndexOf(".rpf\\", searchFrom, StringComparison.OrdinalIgnoreCase);

                    int matchEnd;
                    if (rpfTplIdx >= 0 && (rpfIdx < 0 || rpfTplIdx <= rpfIdx))
                    {
                        matchEnd = rpfTplIdx + ".rpf.template".Length;
                    }
                    else if (rpfIdx >= 0)
                    {
                        matchEnd = rpfIdx + ".rpf".Length;
                    }
                    else
                    {
                        break;
                    }

                    var outer = candidate.Substring(0, matchEnd);
                    if (File.Exists(outer))
                    {
                        physicalArchivePath = outer;
                        internalSubPath = candidate.Substring(matchEnd + 1).Trim('\\');
                        return true;
                    }

                    searchFrom = matchEnd + 1;
                }
            }

            return false;
        }

        private async Task<bool> OpenCompositeArchivePathAsync(string physicalArchivePath, string internalSubPath)
        {
            if (string.IsNullOrWhiteSpace(physicalArchivePath) || !File.Exists(physicalArchivePath)) return false;
            if (GlobalSearchToggle != null && GlobalSearchToggle.IsChecked == true)
            {
                GlobalSearchToggle.IsChecked = false;
            }

            var existingRoot = rootArchivePaths.FirstOrDefault(pair =>
                string.Equals(pair.Value, physicalArchivePath, StringComparison.OrdinalIgnoreCase)).Key;
            if (existingRoot == null)
            {
                await OpenArchiveAsync(physicalArchivePath);
            }
            else
            {
                ActivateRoot(existingRoot);
                currentArchivePath = physicalArchivePath;
                SelectTreeNodeVisual(existingRoot);
            }

            if (string.IsNullOrWhiteSpace(internalSubPath)) return true;

            var targetNode = await ResolvePathAsync(internalSubPath);
            if (targetNode != null)
            {
                await NavigateToNodeAsync(targetNode, true);
                return true;
            }

            var normalizedInner = NormalizeRpfPath(internalSubPath).TrimStart('\\');
            var lastSlash = normalizedInner.LastIndexOf('\\');
            var parentDir = lastSlash > 0 ? normalizedInner.Substring(0, lastSlash) : string.Empty;
            var fileName = lastSlash >= 0 ? normalizedInner.Substring(lastSlash + 1) : normalizedInner;

            var parentNode = string.IsNullOrEmpty(parentDir) ? rootNode : await ResolvePathAsync(parentDir);
            if (parentNode == null)
            {
                StatusText.Text = "Путь внутри архива не найден: " + internalSubPath;
                return false;
            }

            await NavigateToNodeAsync(parentNode, true);
            var matched = currentRows.FirstOrDefault(r =>
                string.Equals(r.Name, fileName, StringComparison.OrdinalIgnoreCase) ||
                NormalizeRpfPath(r.Path).EndsWith("\\" + fileName, StringComparison.OrdinalIgnoreCase));

            if (matched == null)
            {
                StatusText.Text = "Элемент не найден в папке: " + fileName;
                return false;
            }

            FileList.SelectedItem = matched;
            FileList.ScrollIntoView(matched);
            FileList.Focus();
            if (!matched.IsContainer)
            {
                await PreviewArchiveEntryAsync(physicalArchivePath, matched.Path, matched.Name, true);
            }
            return true;
        }

        private void OpenPhysicalFile(string path)
        {
            AddRecent(path);
            var name = Path.GetFileName(path);
            RememberLocation(new SearchHistoryResult(name, path, null, "physical"));
            var extension = Path.GetExtension(path).ToLowerInvariant();
            var unsupported = WpfFileRouting.IsExplicitlyUnsupported(name);
            if (extension == ".rel") new RelViewerWindow(path, name, savedPath =>
            {
                if (!RequireEditMode()) return Task.CompletedTask;
                File.Copy(savedPath, path, true);
                return Task.CompletedTask;
            }) { Owner = this }.Show();
            else if (extension == ".fxc") new FxcViewerWindow(path, name, savedPath =>
            {
                if (!RequireEditMode()) return Task.CompletedTask;
                File.Copy(savedPath, path, true);
                return Task.CompletedTask;
            }) { Owner = this }.Show();
            else if (extension == ".ywr" || extension == ".yvr") new RecordingViewerWindow(path, name, savedPath =>
            {
                if (!RequireEditMode()) return Task.CompletedTask;
                File.Copy(savedPath, path, true);
                return Task.CompletedTask;
            }) { Owner = this }.Show();
            else if (IsImageExtension(name)) new ImageViewerWindow(path, name) { Owner = this }.Show();
            else if (IsDistantLightsFile(name)) new DistantLightsViewerWindow(path, name) { Owner = this }.Show();
            else if (extension == ".ytd") new TextureViewerWindow(path, name, savedPath =>
            {
                if (!RequireEditMode()) return Task.CompletedTask;
                File.Copy(savedPath, path, true);
                return Task.CompletedTask;
            }) { Owner = this }.Show();
            else if (extension == ".fbx")
            {
                new FbxImportWindow(new[] { path }, async (fileName, data) =>
                {
                    if (!RequireEditMode()) return;
                    var output = Path.Combine(Path.GetDirectoryName(path) ?? Environment.CurrentDirectory, fileName);
                    File.WriteAllBytes(output, data);
                    StatusText.Text = "Импортирован YDR: " + output;
                    await Task.CompletedTask;
                }) { Owner = this }.Show();
            }
            else if (extension == ".ymf") new PreviewWindow(path, name, editMode ? savedPath =>
            {
                if (!RequireEditMode()) return Task.CompletedTask;
                File.Copy(savedPath, path, true);
                return Task.CompletedTask;
            } : null) { Owner = this }.Show();
            else if (IsStructuredExtension(name)) OpenStructuredViewer(path, name, savedPath =>
            {
                if (!RequireEditMode()) return Task.CompletedTask;
                File.Copy(savedPath, path, true);
                return Task.CompletedTask;
            });
            else if (unsupported)
                ShowUnsupportedFormat(path, name);
            else if (IsModelExtension(name)) new ModelViewerWindow(path, name, path, null, null, savedPath =>
            {
                if (!RequireEditMode()) return Task.CompletedTask;
                File.Copy(savedPath, path, true);
                return Task.CompletedTask;
            }) { Owner = this }.Show();
            else if (extension == ".awc") new AudioViewerWindow(path, name, savedPath =>
            {
                if (!RequireEditMode()) return Task.CompletedTask;
                File.Copy(savedPath, path, true);
                return Task.CompletedTask;
            }) { Owner = this }.Show();
            else new PreviewWindow(path, name, editMode ? savedPath =>
            {
                if (!RequireEditMode()) return Task.CompletedTask;
                File.Copy(savedPath, path, true);
                return Task.CompletedTask;
            } : null) { Owner = this }.Show();
            if (!unsupported || extension == ".ymf" || IsStructuredExtension(name) || extension == ".rel" || extension == ".fxc" || extension == ".ywr" || extension == ".yvr") StatusText.Text = "Открыт файл: " + name;
        }

        private void OpenStructuredViewer(string path, string name, Func<string, Task> save = null,
            string archive = null, string entry = null)
        {
            Window viewer = Path.GetExtension(name).Equals(".ycd", StringComparison.OrdinalIgnoreCase)
                ? new AnimationViewerWindow(path, name, save, archive, entry)
                : new StructuredViewerWindow(path, name, save, archive, entry);
            viewer.Owner = this;
            viewer.Show();
        }

        private Task OpenPhysicalFolderAsync(string folderPath)
        {
            return OpenPhysicalFolderInternalAsync(folderPath);
        }

        private async Task OpenPhysicalFolderInternalAsync(string folderPath)
        {
            if (operationRunning) { StatusText.Text = "Дождитесь завершения или отмените текущую операцию"; return; }
            LeaveGlobalSearch();
            var displayName = new DirectoryInfo(folderPath).Name;
            if (string.IsNullOrWhiteSpace(displayName)) displayName = folderPath;
            Title = displayName + " — RPF Walker";
            BreadcrumbText.Text = folderPath;
            StatusText.Text = "Открытие " + displayName + "…";
            var totalWatch = Stopwatch.StartNew();
            var version = BeginNavigationAttempt(out var token);
            ScheduleDelayedBusyOverlay(version, "Открытие " + displayName + "…", token);
            try
            {
                var cliWatch = Stopwatch.StartNew();
                var root = await Task.Run(() => RpfNode.FromPhysicalDirectory(folderPath, displayName), token);
                var cliMs = cliWatch.Elapsed.TotalMilliseconds;
                if (IsNavigationStale(version, token)) return;

                var prepWatch = Stopwatch.StartNew();
                var query = SearchBox?.Text?.Trim() ?? string.Empty;
                var sortProp = activeSortProperty;
                var sortDir = activeSortDirection;
                var showThumbs = settings.ShowThumbnails;
                var prepared = await Task.Run(() => PrepareFileView(root, query, sortProp, sortDir, showThumbs), token);
                var prepMs = prepWatch.Elapsed.TotalMilliseconds;
                if (IsNavigationStale(version, token)) return;

                var uiWatch = Stopwatch.StartNew();
                rootArchivePaths[root] = null;
                AddRecent(folderPath);
                PopulateTree(root, displayName, expandRoot: false);
                CommitNavigationAtomic(root, null, prepared, addHistory: false, selectTree: true, resetRootHistory: true);
                RememberLocation(RecentFolder(root, null));
                BreadcrumbText.Text = folderPath;
                Title = displayName + " — RPF Walker";
                StatusText.Text = prepared.AllRows.Count + " объектов · " + folderPath + " · " + TimeLabel(totalWatch.Elapsed);
                var uiMs = uiWatch.Elapsed.TotalMilliseconds;
                RecordNavProfileOnRender(version, "open-folder", root, totalWatch, cliMs, prepMs, uiMs, prepared.FilteredSortedRows.Count);
            }
            catch (OperationCanceledException)
            {
                if (version == navigationVersion) StatusText.Text = "Открытие папки отменено";
            }
            catch (Exception ex) { AppLog.Write("OPEN FOLDER FAIL: " + ex); ShowError("Не удалось открыть папку", ex); }
            finally { EndNavigationBusyOverlay(version); }
        }

        internal Task OpenArchiveForBenchmarkAsync(string archivePath) => OpenArchiveAsync(archivePath);

        private async Task OpenArchiveAsync(string archivePath, string restorePath = null, bool preserveHistory = false)
        {
            if (operationRunning) { StatusText.Text = "Дождитесь завершения или отмените текущую операцию"; return; }
            LeaveGlobalSearch();
            AppLog.Write("OPEN REQUEST: " + archivePath);
            var archiveTitle = Path.GetFileName(archivePath);
            Title = archiveTitle + " — RPF Walker";
            BreadcrumbText.Text = archivePath;
            StatusText.Text = "Открытие " + archiveTitle + "…";
            var totalWatch = Stopwatch.StartNew();
            var version = BeginNavigationAttempt(out var token);
            ScheduleDelayedBusyOverlay(version, "Открытие " + archiveTitle + "…", token);
            try
            {
                var cliWatch = Stopwatch.StartNew();
                var root = await backend.BrowseAsync(archivePath, null, null, token);
                var cliMs = cliWatch.Elapsed.TotalMilliseconds;
                if (IsNavigationStale(version, token)) return;

                if (string.IsNullOrWhiteSpace(restorePath))
                {
                    var prepWatch = Stopwatch.StartNew();
                    var query = SearchBox?.Text?.Trim() ?? string.Empty;
                    var sortProp = activeSortProperty;
                    var sortDir = activeSortDirection;
                    var showThumbs = settings.ShowThumbnails;
                    var prepared = await Task.Run(() => PrepareFileView(root, query, sortProp, sortDir, showThumbs), token);
                    var prepMs = prepWatch.Elapsed.TotalMilliseconds;
                    if (IsNavigationStale(version, token)) return;

                    var uiWatch = Stopwatch.StartNew();
                    rootArchivePaths[root] = archivePath;
                    AddRecent(archivePath);
                    PopulateTree(root, Path.GetFileName(archivePath), expandRoot: false);
                    CommitNavigationAtomic(root, archivePath, prepared, addHistory: false, selectTree: true, resetRootHistory: !preserveHistory);
                    RememberLocation(RecentFolder(root, archivePath));
                    BreadcrumbText.Text = archivePath;
                    Title = Path.GetFileName(archivePath) + " — RPF Walker";
                    StatusText.Text = "Открыт " + Path.GetFileName(archivePath);
                    var uiMs = uiWatch.Elapsed.TotalMilliseconds;
                    StatusText.Text += " · " + TimeLabel(totalWatch.Elapsed);
                    RecordNavProfileOnRender(version, "open-archive", root, totalWatch, cliMs, prepMs, uiMs, prepared.FilteredSortedRows.Count);
                    AppLog.Write("OPEN OK: " + archivePath);
                    return;
                }

                RememberCurrentFolderSelection();
                rootArchivePaths[root] = archivePath;
                ActivateRoot(root, !preserveHistory);
                currentArchivePath = archivePath;
                currentNode = root;
                AddRecent(archivePath);
                PopulateTree(root, Path.GetFileName(archivePath), expandRoot: false);
                suppressHistory = true;
                try { await RestorePathAsync(restorePath); }
                finally { suppressHistory = false; }
                BreadcrumbText.Text = archivePath;
                Title = Path.GetFileName(archivePath) + " — RPF Walker";
                StatusText.Text = "Открыт " + Path.GetFileName(archivePath) + " · " + TimeLabel(totalWatch.Elapsed);
                RememberLocation(RecentFolder(currentNode ?? root, archivePath));
                AppLog.Write("OPEN OK: " + archivePath);
            }
            catch (OperationCanceledException)
            {
                if (version == navigationVersion) StatusText.Text = "Операция отменена";
            }
            catch (Exception ex) { AppLog.Write("OPEN FAIL: " + ex); ShowError("Не удалось открыть RPF", ex); }
            finally { EndNavigationBusyOverlay(version); }
        }

        private long BeginNavigationAttempt(out CancellationToken token)
        {
            var version = Interlocked.Increment(ref navigationVersion);
            CancelAndDisposeAsync(ref navigationCancellation);
            navigationCancellation = new CancellationTokenSource();
            token = navigationCancellation.Token;
            return version;
        }

        private static void CancelAndDisposeAsync(ref CancellationTokenSource source)
        {
            var previous = source;
            source = null;
            if (previous == null) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { previous.Cancel(); } catch { }
                try { previous.Dispose(); } catch { }
            });
        }

        private bool IsNavigationStale(long version, CancellationToken token) =>
            token.IsCancellationRequested || version != navigationVersion;

        private async void ScheduleDelayedBusyOverlay(long version, string text, CancellationToken token)
        {
            try
            {
                await Task.Delay(80, token).ConfigureAwait(false);
                if (IsNavigationStale(version, token) || version <= Interlocked.Read(ref completedNavigationVersion) || operationRunning) return;
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
                _ = Dispatcher.InvokeAsync(() =>
                {
                    if (IsNavigationStale(version, token) || version <= Interlocked.Read(ref completedNavigationVersion) || operationRunning) return;
                    navigationBusyOverlayVisible = true;
                    if (StatusText != null) StatusText.Text = text;
                    if (NavProgressBar != null) NavProgressBar.Visibility = Visibility.Visible;
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { AppLog.Write("BUSY OVERLAY SKIPPED: " + ex.Message); }
        }

        private void EndNavigationBusyOverlay(long version)
        {
            while (true)
            {
                var currentCompleted = Interlocked.Read(ref completedNavigationVersion);
                if (version <= currentCompleted) break;
                if (Interlocked.CompareExchange(ref completedNavigationVersion, version, currentCompleted) == currentCompleted) break;
            }
            if (version != navigationVersion) return;
            if (navigationBusyOverlayVisible)
            {
                navigationBusyOverlayVisible = false;
                if (NavProgressBar != null) NavProgressBar.Visibility = Visibility.Collapsed;
            }
        }

        private void RecordNavProfileOnRender(
            long version,
            string kind,
            RpfNode node,
            Stopwatch totalWatch,
            double cliMs,
            double prepMs,
            double uiMs,
            int itemCount)
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (version != navigationVersion) return;
                var totalToRenderMs = totalWatch.Elapsed.TotalMilliseconds;
                var sample = new NavProfileSample(kind, node?.Path ?? string.Empty, totalToRenderMs, cliMs, prepMs, uiMs, itemCount);
                LastNavProfile = sample;
                AppLog.Write(string.Format(
                    CultureInfo.InvariantCulture,
                    "[NAVPROFILE] kind={0} path={1} totalToRenderMs={2:F1} cliMs={3:F1} prepMs={4:F1} uiMs={5:F1} items={6}",
                    sample.Kind, sample.Path, sample.TotalToRenderMs, sample.CliMs, sample.PrepMs, sample.UiMs, sample.ItemCount));
                NavProfileRecorded?.Invoke(sample);
            }, DispatcherPriority.Render);
        }

        private void ClearTreeRoots()
        {
            foreach (var cts in treeExpansionCancellations.Values)
            {
                try { cts.Cancel(); cts.Dispose(); } catch { }
            }
            treeExpansionCancellations.Clear();
            treeRoots.Clear();
            treeNodeMap.Clear();
            selectedTreeNode = null;
        }

        private void RegisterTreeNodeSubtree(ExplorerTreeNode item)
        {
            if (item == null || item.IsPlaceholder || item.Node == null) return;
            treeNodeMap[item.Node] = item;
            foreach (var child in item.Children)
            {
                RegisterTreeNodeSubtree(child);
            }
        }

        private void UnregisterTreeNodeSubtree(ExplorerTreeNode item)
        {
            if (item == null || item.IsPlaceholder) return;
            if (treeExpansionCancellations.TryGetValue(item, out var cts))
            {
                try { cts.Cancel(); cts.Dispose(); } catch { }
                treeExpansionCancellations.Remove(item);
            }
            if (item.Node != null) treeNodeMap.Remove(item.Node);
            if (ReferenceEquals(selectedTreeNode, item)) selectedTreeNode = null;
            foreach (var child in item.Children)
            {
                UnregisterTreeNodeSubtree(child);
            }
        }

        private void PopulateTree(RpfNode root, string archiveName, bool expandRoot = false)
        {
            suppressTreeSelection = true;
            try
            {
                if (ReferenceEquals(root, gtaRootNode))
                {
                    ClearTreeRoots();
                }
                else if (gtaRootNode != null && !treeRoots.Any(item => ReferenceEquals(item.Node, gtaRootNode)))
                {
                    var gtaItem = CreateTreeNode(gtaRootNode, "GTA V");
                    treeRoots.Insert(0, gtaItem);
                    RegisterTreeNodeSubtree(gtaItem);
                }

                var rootIdentity = rootArchivePaths.TryGetValue(root, out var archiveIdentity) && !string.IsNullOrEmpty(archiveIdentity)
                    ? archiveIdentity
                    : root.SourcePath;
                foreach (var duplicate in treeRoots
                    .Where(item => item.Node != null && !ReferenceEquals(item.Node, gtaRootNode) &&
                        string.Equals(
                            rootArchivePaths.TryGetValue(item.Node, out var existingArchive) && !string.IsNullOrEmpty(existingArchive)
                                ? existingArchive
                                : item.Node.SourcePath,
                            rootIdentity,
                            StringComparison.OrdinalIgnoreCase))
                    .ToList())
                {
                    duplicate.SetExpandedSilently(false);
                    UnregisterTreeNodeSubtree(duplicate);
                    treeRoots.Remove(duplicate);
                }

                var rootTreeNode = CreateTreeNode(root, archiveName);
                treeRoots.Add(rootTreeNode);
                RegisterTreeNodeSubtree(rootTreeNode);
                if (expandRoot)
                {
                    rootTreeNode.IsExpanded = true;
                }
            }
            finally
            {
                suppressTreeSelection = false;
            }
            RebuildRootTabs();
            RebuildPinnedPanel();
        }

        private ExplorerTreeNode CreateTreeNode(RpfNode node, string overrideName = null)
        {
            return new ExplorerTreeNode(
                node,
                overrideName ?? DisplayName(node),
                ExplorerIconCache.Get(GetNodeIconKey(node)),
                OnTreeNodeExpanded);
        }

        private static string GetNodeIconKey(RpfNode node)
        {
            if (string.Equals(node?.Name, "GTA V", StringComparison.OrdinalIgnoreCase)) return "gta";
            if (node?.IsPhysicalDirectory == true && string.Equals(node.Name, "update", StringComparison.OrdinalIgnoreCase)) return "folder-update";
            var extension = Path.GetExtension(node?.Name ?? string.Empty).ToLowerInvariant();
            if (node?.Type == "rpf" || extension == ".rpf" ||
                (node?.Name ?? string.Empty).EndsWith(".rpf.template", StringComparison.OrdinalIgnoreCase)) return "rpf";
            if (node?.IsContainer == true)
                return "folder";
            if (extension == ".xml") return "xml";
            if (extension == ".txt" || extension == ".meta") return "text";
            if (extension == ".ydr" || extension == ".ydd") return "drawable";
            if (extension == ".yft") return "fragment";
            if (node?.Type == "resource") return "resource";
            return "file";
        }

        private static string GetExplorerIconPath(string key) => Path.Combine(PackagedAssets.DirectoryPath, "ExplorerIcons", key + ".ico");

        private void OnTreeNodeExpanded(ExplorerTreeNode treeNode)
        {
            if (treeNode == null || treeNode.IsPlaceholder || treeNode.Node == null || treeNode.HasMaterializedChildren) return;
            _ = MaterializeTreeChildrenAsync(treeNode);
        }

        private async Task MaterializeTreeChildrenAsync(ExplorerTreeNode treeNode)
        {
            if (treeNode == null || treeNode.IsPlaceholder || treeNode.Node == null) return;
            if (treeExpansionCancellations.TryGetValue(treeNode, out var existingCts))
            {
                try { existingCts.Cancel(); existingCts.Dispose(); } catch { }
            }
            var cts = new CancellationTokenSource();
            treeExpansionCancellations[treeNode] = cts;
            var token = cts.Token;

            try
            {
                if (!treeNode.Node.IsLoaded)
                {
                    var loaded = await FetchNodeChildrenAsync(treeNode.Node, token);
                    if (token.IsCancellationRequested || loaded == null) return;
                    ApplyLoadedChildrenToNode(treeNode.Node, loaded);
                }

                if (token.IsCancellationRequested || !treeNode.IsExpanded) return;

                var children = await Task.Run(
                    () => treeNode.BuildDirectChildren(DisplayName, GetNodeIconKey),
                    token);

                if (token.IsCancellationRequested || !treeNode.IsExpanded ||
                    !treeNodeMap.TryGetValue(treeNode.Node, out var currentNodeItem) || !ReferenceEquals(currentNodeItem, treeNode)) return;

                ApplyBuiltChildrenToTreeNode(treeNode, children);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLog.Write("TREE EXPAND FAIL: " + treeNode.Node.Path + Environment.NewLine + ex);
                treeNode.SetExpandedSilently(false);
                ShowError("Не удалось раскрыть ветку", ex);
            }
            finally
            {
                if (treeExpansionCancellations.TryGetValue(treeNode, out var current) && ReferenceEquals(current, cts))
                {
                    treeExpansionCancellations.Remove(treeNode);
                }
                cts.Dispose();
            }
        }

        private void ApplyBuiltChildrenToTreeNode(ExplorerTreeNode parent, IReadOnlyList<ExplorerTreeNode> children)
        {
            foreach (var existing in parent.Children.ToList())
            {
                UnregisterTreeNodeSubtree(existing);
            }
            parent.ApplyMaterializedChildren(children);
            if (children != null)
            {
                foreach (var child in children) RegisterTreeNodeSubtree(child);
            }
        }

        private void SyncTreeNodePlaceholder(RpfNode node)
        {
            if (node != null && treeNodeMap.TryGetValue(node, out var treeNode) && !treeNode.HasMaterializedChildren)
            {
                treeNode.SyncPlaceholder();
            }
        }

        private async Task RefreshTreeNodeChildrenIfMaterializedAsync(RpfNode node)
        {
            if (node == null || !treeNodeMap.TryGetValue(node, out var treeNode)) return;
            if (!treeNode.HasMaterializedChildren)
            {
                treeNode.SyncPlaceholder();
                return;
            }
            var children = await Task.Run(() => treeNode.BuildDirectChildren(DisplayName, GetNodeIconKey));
            ApplyBuiltChildrenToTreeNode(treeNode, children);
        }

        private async Task<RpfNode> FetchNodeChildrenAsync(RpfNode node, CancellationToken token)
        {
            if (node == null || node.IsLoaded) return null;
            if (node.IsPhysicalFile && node.Name.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))
            {
                return await backend.BrowseAsync(node.SourcePath, null, null, token);
            }
            if (node.IsPhysicalDirectory)
            {
                return await Task.Run(() => RpfNode.FromPhysicalDirectory(node.SourcePath, node.Name), token);
            }
            var nodeArchivePath = GetArchivePath(node);
            if (string.IsNullOrEmpty(nodeArchivePath)) return null;
            return await backend.BrowseAsync(nodeArchivePath, node.Path, null, token);
        }

        private void ApplyLoadedChildrenToNode(RpfNode node, RpfNode loaded)
        {
            if (node == null || loaded == null) return;
            if (node.IsPhysicalFile && node.Name.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))
            {
                rootArchivePaths[node] = node.SourcePath;
            }
            node.ApplyChildrenFrom(loaded);
            SyncTreeNodePlaceholder(node);
        }

        private async Task EnsureNodeLoadedAsync(RpfNode node, CancellationToken token = default)
        {
            if (node == null || node.IsLoaded) return;
            var loaded = await FetchNodeChildrenAsync(node, token);
            if (loaded != null) ApplyLoadedChildrenToNode(node, loaded);
        }

        private void ArchiveTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
        {
            if (suppressTreeSelection || restoringTreeSelection) return;
            if (!(e.NewValue is ExplorerTreeNode selected) || selected.IsPlaceholder || selected.Node == null || FileList == null) return;
            if (!showingGlobalSearch && ReferenceEquals(selected.Node, currentNode))
            {
                selectedTreeNode = selected;
                return;
            }

            if (operationRunning)
            {
                var prev = selectedTreeNode;
                // Defer visual selection revert until WPF finishes TreeViewItem.OnGotFocus -> ChangeFocus;
                // mutating IsSelected synchronously here triggers infinite Focus() <-> OnGotFocus recursion (0xc00000fd).
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    if (!operationRunning || restoringTreeSelection) return;
                    if (!ReferenceEquals(ArchiveTree.SelectedItem, selected)) return;
                    RestoreTreeVisualSelection(selected, prev);
                    StatusText.Text = "Дождитесь завершения текущей операции";
                }));
                return;
            }

            var node = selected.Node;
            var selectedRoot = GetRoot(node);
            var rootChanged = !ReferenceEquals(selectedRoot, rootNode);
            selectedTreeNode = selected;

            _ = NavigateToNodeAsync(node, !rootChanged && !suppressHistory);
        }

        private void RestoreTreeVisualSelection(ExplorerTreeNode newlySelected, ExplorerTreeNode previousSelected)
        {
            if (restoringTreeSelection) return;
            restoringTreeSelection = true;
            suppressTreeSelection = true;
            try
            {
                if (newlySelected != null && !ReferenceEquals(newlySelected, previousSelected))
                {
                    newlySelected.SetSelectedSilently(false);
                }
                previousSelected?.SetSelectedSilently(true);
                selectedTreeNode = previousSelected;
            }
            finally
            {
                suppressTreeSelection = false;
                restoringTreeSelection = false;
            }
            RebuildRootTabs();
            RebuildPinnedPanel();
        }

        private void ArchiveTree_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            var item = FindVisualParent<TreeViewItem>(e.OriginalSource as DependencyObject);
            if (item != null && item.DataContext is ExplorerTreeNode node && !node.IsPlaceholder)
            {
                item.IsSelected = true;
                item.Focus();
            }
        }

        private ExplorerTreeNode GetSelectedTreeNode()
        {
            if (ArchiveTree.SelectedItem is ExplorerTreeNode selected && !selected.IsPlaceholder && selected.Node != null)
                return selected;
            return selectedTreeNode != null && !selectedTreeNode.IsPlaceholder ? selectedTreeNode : null;
        }

        private void FileList_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            var dep = e.OriginalSource as DependencyObject;
            var item = FindVisualParent<ListViewItem>(dep);
            if (item != null)
            {
                if (!item.IsSelected)
                {
                    FileList.SelectedItems.Clear();
                    item.IsSelected = true;
                    item.Focus();
                }
                return;
            }
            if (WpfTreeHelper.FindParent<GridViewColumnHeader>(dep) == null &&
                WpfTreeHelper.FindParent<Expander>(dep) == null)
            {
                FileList.SelectedItems.Clear();
            }
        }

        private const string CtxIconOpen = "M 2,3 H 5.5 L 7,4.5 H 11 V 10 H 2 Z";
        private const string CtxIconInfo = "M 6,1.5 A 4.5,4.5 0 1,1 5.99,1.5 Z M 6,5.3 V 8.6 M 6,3.4 V 3.9";
        private const string CtxIconExport = "M 6,9 V 2 M 3.5,4.5 L 6,2 L 8.5,4.5 M 2,9 V 11 H 10 V 9";
        private const string CtxIconExportAll = "M 6,8 V 1.5 M 3.5,4 L 6,1.5 L 8.5,4 M 2,7.5 V 11 H 10 V 7.5 M 3.5,9.2 H 8.5";
        private const string CtxIconImport = "M 6,2 V 8.5 M 3.5,6 L 6,8.5 L 8.5,6 M 2,9 V 11 H 10 V 9";
        private const string CtxIconXml = "M 4,3 L 1.5,6 L 4,9 M 8,3 L 10.5,6 L 8,9 M 6.8,2.5 L 5.2,9.5";
        private const string CtxIconCopy = "M 4,4 H 10 V 10 H 4 Z M 2,8 V 2 H 8";
        private const string CtxIconPath = "M 2,9.5 L 4.5,7 M 4.5,4.5 H 7.5 M 7.5,7 L 10,2.5";
        private const string CtxIconRename = "M 2,10 H 4.5 L 10,4.5 L 7.5,2 L 2,7.5 Z";
        private const string CtxIconDelete = "M 2.5,3.5 H 9.5 M 4.5,3.5 V 2 H 7.5 V 3.5 M 3.5,3.5 L 4,10 H 8 L 8.5,3.5";
        private const string CtxIconFolderNew = "M 2,3 H 5.5 L 7,4.5 H 10.5 V 9.5 H 2 Z M 6,6 V 8.5 M 4.75,7.25 H 7.25";
        private const string CtxIconDefrag = "M 2,3 H 4.5 V 5.5 H 2 Z M 5.5,3 H 10 V 5.5 H 5.5 Z M 2,6.5 H 6.5 V 9 H 2 Z M 7.5,6.5 H 10 V 9 H 7.5 Z";
        private const string CtxIconReplace = "M 2.5,4.5 H 9.5 L 7.5,2.5 M 9.5,7.5 H 2.5 L 4.5,9.5";
        private const string CtxIconPaste = "M 3,2.5 H 9 V 10.5 H 3 Z M 4.5,1.5 H 7.5";
        private const string CtxIconPin = "M 4,2 H 8 L 7.2,6 L 9,7.5 H 3 L 4.8,6 Z M 6,7.5 V 11";
        private const string CtxIconClose = "M 2.5,2.5 L 9.5,9.5 M 9.5,2.5 L 2.5,9.5";
        private const string CtxIconExplorer = "M 2,3.5 H 5.2 L 6.5,4.8 H 10.5 V 10 H 2 Z M 7.5,1.5 H 11 V 5 M 11,1.5 L 6.5,6";
        private const string CtxIconUnlock = "M 3,5.5 H 9 V 10.5 H 3 Z M 4.2,5.5 V 3.8 A 1.8,1.8 0 0,1 7.8,3.6";

        private MenuItem MakeContextMenuItem(string header, RoutedEventHandler onClick, object icon = null, string gesture = null, bool enabled = true)
        {
            var mi = new MenuItem
            {
                Header = new TextBlock { Text = header, VerticalAlignment = VerticalAlignment.Center },
                Icon = icon,
                InputGestureText = gesture ?? string.Empty,
                IsEnabled = enabled
            };
            mi.Click += onClick;
            return mi;
        }

        private UIElement BuildContextPathIcon(string data, string brushKey = "TextSecondary")
        {
            var path = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(data),
                Width = 12,
                Height = 12,
                Stretch = Stretch.Uniform,
                StrokeThickness = 1.35,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Fill = System.Windows.Media.Brushes.Transparent
            };
            path.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, brushKey);
            return path;
        }

        private UIElement BuildArchiveFixMenuIcon()
        {
            try
            {
                var bmp = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/Icons/archivefix.ico", UriKind.Absolute));
                bmp.Freeze();
                return new System.Windows.Controls.Image
                {
                    Source = bmp,
                    Width = 14,
                    Height = 14,
                    Stretch = Stretch.Uniform,
                    SnapsToDevicePixels = true
                };
            }
            catch
            {
                return BuildContextPathIcon("M 2,9 L 9,2 M 7.5,2 L 10,4.5 M 3,10 L 10,3", "AccentHover");
            }
        }

        private void ArchiveTreeContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            if (!(sender is ContextMenu menu)) return;
            menu.Items.Clear();
            var treeSel = GetSelectedTreeNode();
            var node = treeSel?.Node;
            if (node == null) return;

            if (ReferenceEquals(node, globalSearchRoot?.Node))
            {
                menu.Items.Add(MakeContextMenuItem("Закрыть поиск", (_, _) => CloseSpecificRoot(node)));
                return;
            }

            var isPhysicalDir = node.IsPhysicalDirectory;
            var isPhysicalRpf = node.IsPhysicalFile && IsRpfName(node.Name);
            var isNestedRpf = !isPhysicalDir && !isPhysicalRpf && (node.Type == "rpf" || IsRpfName(node.Name));
            var isAnyRpf = isPhysicalRpf || isNestedRpf;
            var isRpfDir = !isAnyRpf && !isPhysicalDir && node.IsContainer;
            var isRoot = node.Parent == null;
            var enclosingArchive = isPhysicalRpf ? node.SourcePath : GetArchivePath(node);
            var hasPhysicalArchive = !string.IsNullOrEmpty(enclosingArchive) && File.Exists(enclosingArchive);

            menu.Items.Add(MakeContextMenuItem("Открыть", TreeOpen_Click, BuildContextPathIcon(CtxIconOpen, "AccentHover")));
            if (isAnyRpf)
            {
                menu.Items.Add(MakeContextMenuItem("Информация об архиве…", TreeShowInfo_Click, BuildContextPathIcon(CtxIconInfo, "AccentHover")));
            }
            menu.Items.Add(new Separator());

            if (isPhysicalRpf)
            {
                menu.Items.Add(MakeContextMenuItem("Экспортировать всё из архива…", TreeExtractAllFromArchive_Click, BuildContextPathIcon(CtxIconExportAll, "AccentHover")));
                menu.Items.Add(MakeContextMenuItem("Импортировать файл сюда…", TreeImportFile_Click, BuildContextPathIcon(CtxIconImport, "AccentHover")));
                menu.Items.Add(MakeContextMenuItem("Создать папку", TreeCreateDirectory_Click, BuildContextPathIcon(CtxIconFolderNew)));
            }
            else if (isNestedRpf)
            {
                menu.Items.Add(MakeContextMenuItem("Экспортировать", TreeExportNode_Click, BuildContextPathIcon(CtxIconExport)));
                menu.Items.Add(MakeContextMenuItem("Экспортировать всё из архива…", TreeExtractAllFromArchive_Click, BuildContextPathIcon(CtxIconExportAll, "AccentHover")));
                menu.Items.Add(MakeContextMenuItem("Импортировать файл сюда…", TreeImportFile_Click, BuildContextPathIcon(CtxIconImport, "AccentHover")));
                menu.Items.Add(MakeContextMenuItem("Создать папку", TreeCreateDirectory_Click, BuildContextPathIcon(CtxIconFolderNew)));
            }
            else if (isPhysicalDir)
            {
                menu.Items.Add(MakeContextMenuItem("Импортировать файл сюда…", TreeImportFile_Click, BuildContextPathIcon(CtxIconImport, "AccentHover")));
                menu.Items.Add(MakeContextMenuItem("Создать папку", TreeCreateDirectory_Click, BuildContextPathIcon(CtxIconFolderNew)));
                menu.Items.Add(MakeContextMenuItem("Создать новый RPF…", CreateRpf_Click, BuildContextPathIcon(CtxIconFolderNew, "AccentHover")));
            }
            else if (isRpfDir)
            {
                menu.Items.Add(MakeContextMenuItem("Экспортировать", TreeExportNode_Click, BuildContextPathIcon(CtxIconExport)));
                menu.Items.Add(MakeContextMenuItem("Импортировать файл сюда…", TreeImportFile_Click, BuildContextPathIcon(CtxIconImport, "AccentHover")));
                menu.Items.Add(MakeContextMenuItem("Создать папку", TreeCreateDirectory_Click, BuildContextPathIcon(CtxIconFolderNew)));
            }

            menu.Items.Add(new Separator());
            menu.Items.Add(MakeContextMenuItem("Копировать имя", TreeCopyName_Click, BuildContextPathIcon(CtxIconCopy)));
            menu.Items.Add(MakeContextMenuItem("Копировать путь", TreeCopyPath_Click, BuildContextPathIcon(CtxIconPath)));
            if (isPhysicalRpf || isPhysicalDir)
            {
                menu.Items.Add(MakeContextMenuItem("Открыть в проводнике Windows", TreeOpenInExplorer_Click, BuildContextPathIcon(CtxIconExplorer)));
            }

            if (!isRoot)
            {
                menu.Items.Add(new Separator());
                menu.Items.Add(MakeContextMenuItem("Переименовать", TreeRename_Click, BuildContextPathIcon(CtxIconRename)));
                menu.Items.Add(MakeContextMenuItem("Удалить", TreeDelete_Click, BuildContextPathIcon(CtxIconDelete, "Danger")));
            }

            if (isPhysicalDir)
            {
                menu.Items.Add(new Separator());
                menu.Items.Add(MakeFolderArchiveFixMenuItem(node));
            }
            else if (hasPhysicalArchive && (isAnyRpf || isRpfDir))
            {
                menu.Items.Add(new Separator());
                menu.Items.Add(MakeContextMenuItem("Дефрагментировать RPF", TreeDefragmentArchive_Click, BuildContextPathIcon(CtxIconDefrag)));
                menu.Items.Add(MakeContextMenuItem("Archive Fix", TreeFullFix_Click, BuildArchiveFixMenuIcon()));
                if (RpfNativeBridge.IsAvailable)
                {
                    menu.Items.Add(MakeContextMenuItem("Восстановление RPF", TreeOnyxUnlock_Click, BuildContextPathIcon(CtxIconUnlock, "AccentHover")));
                }
            }

            if (isRoot)
            {
                menu.Items.Add(new Separator());
                menu.Items.Add(MakeContextMenuItem("Закрепить корень", AddFavorite_Click, BuildContextPathIcon(CtxIconPin, "AccentHover")));
                if (!ReferenceEquals(node, gtaRootNode))
                {
                    menu.Items.Add(MakeContextMenuItem("Закрыть этот корень", CloseRoot_Click, BuildContextPathIcon(CtxIconClose)));
                }
            }
        }

        private void FileListContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            if (!(sender is ContextMenu menu)) return;
            menu.Items.Clear();

            MenuItem MakeItem(string header, RoutedEventHandler onClick, object icon = null, string gesture = null, bool enabled = true) =>
                MakeContextMenuItem(header, onClick, icon, gesture, enabled);

            UIElement PathIcon(string data, string brushKey = "TextSecondary") => BuildContextPathIcon(data, brushKey);
            UIElement ArchiveFixIcon() => BuildArchiveFixMenuIcon();

            const string IconOpen = CtxIconOpen;
            const string IconExport = CtxIconExport;
            const string IconExportAll = CtxIconExportAll;
            const string IconImport = CtxIconImport;
            const string IconXml = CtxIconXml;
            const string IconCopy = CtxIconCopy;
            const string IconPath = CtxIconPath;
            const string IconRename = CtxIconRename;
            const string IconDelete = CtxIconDelete;
            const string IconFolderNew = CtxIconFolderNew;
            const string IconDefrag = CtxIconDefrag;
            const string IconReplace = CtxIconReplace;
            const string IconPaste = CtxIconPaste;

            if (FileList.SelectedItems.Count == 1 && FileList.SelectedItem is FileRow infoRow && !infoRow.IsContainer && !infoRow.IsArchive)
                menu.Items.Add(MakeItem("Информация о файле…", ShowInfo_Click, PathIcon(CtxIconInfo, "AccentHover")));

            var selected = SelectedRows();
            if (selected.Count == 0)
            {
                menu.Items.Add(MakeItem("Импортировать файл сюда", ImportFile_Click, PathIcon(IconImport, "AccentHover")));
                menu.Items.Add(MakeItem("Создать папку", CreateDirectory_Click, PathIcon(IconFolderNew)));
                menu.Items.Add(MakeItem("Создать новый RPF…", CreateRpf_Click, PathIcon(IconFolderNew, "AccentHover")));
                var canPaste = copiedEntries.Count > 0 || Clipboard.ContainsFileDropList();
                if (canPaste)
                {
                    menu.Items.Add(MakeItem("Вставить", PasteEntries_Click, PathIcon(IconPaste), "Ctrl+V"));
                }
                if (!string.IsNullOrEmpty(currentArchivePath))
                {
                    menu.Items.Add(new Separator());
                    menu.Items.Add(MakeItem("Экспортировать всё из папки…", ExtractAll_Click, PathIcon(IconExportAll)));
                    menu.Items.Add(new Separator());
                    menu.Items.Add(MakeItem("Дефрагментировать RPF", DefragmentArchive_Click, PathIcon(IconDefrag)));
                    menu.Items.Add(MakeItem("Archive Fix", FullFix_Click, ArchiveFixIcon()));
                }
                return;
            }

            var single = selected.Count == 1 ? selected[0] : null;
            var singleIsPhysicalDir = single?.Node?.IsPhysicalDirectory == true;
            var singleIsRpf = single != null && !singleIsPhysicalDir && (single.Node?.Type == "rpf" || IsRpfName(single.Name));
            var singleIsFolder = single != null && !singleIsRpf && (single.IsContainer || single.Node?.IsPhysicalDirectory == true || single.Node?.Type == "dir");

            if (singleIsRpf)
            {
                menu.Items.Add(MakeItem("Открыть", OpenSelected_Click, PathIcon(IconOpen, "AccentHover"), "Enter"));
                menu.Items.Add(MakeItem("Информация об архиве…", ShowInfo_Click, PathIcon(CtxIconInfo, "AccentHover")));
                menu.Items.Add(new Separator());
                menu.Items.Add(MakeItem("Экспортировать", ExtractSelected_Click, PathIcon(IconExport)));
                menu.Items.Add(MakeItem("Экспортировать всё из архива", ExtractAllFromSelectedArchive_Click, PathIcon(IconExportAll, "AccentHover")));
                menu.Items.Add(MakeItem("Импортировать файл сюда", ImportFile_Click, PathIcon(IconImport, "AccentHover")));
                menu.Items.Add(new Separator());
                menu.Items.Add(MakeItem("Копировать имя", CopyName_Click, PathIcon(IconCopy)));
                menu.Items.Add(MakeItem("Копировать путь", CopyPath_Click, PathIcon(IconPath)));
                menu.Items.Add(new Separator());
                menu.Items.Add(MakeItem("Переименовать", RenameSelected_Click, PathIcon(IconRename), "F2"));
                menu.Items.Add(MakeItem("Удалить", DeleteSelected_Click, PathIcon(IconDelete, "Danger"), "Del"));
                menu.Items.Add(new Separator());
                menu.Items.Add(MakeItem("Дефрагментировать RPF", DefragmentArchive_Click, PathIcon(IconDefrag)));
                menu.Items.Add(MakeItem("Archive Fix", FullFix_Click, ArchiveFixIcon()));
                return;
            }

            if (singleIsFolder)
            {
                menu.Items.Add(MakeItem("Открыть", OpenSelected_Click, PathIcon(IconOpen, "AccentHover"), "Enter"));
                menu.Items.Add(new Separator());
                menu.Items.Add(MakeItem("Экспортировать", ExtractSelected_Click, PathIcon(IconExport)));
                menu.Items.Add(MakeItem("Импортировать файл сюда", ImportFile_Click, PathIcon(IconImport, "AccentHover")));
                menu.Items.Add(MakeItem("Создать папку", CreateDirectory_Click, PathIcon(IconFolderNew)));
                menu.Items.Add(new Separator());
                menu.Items.Add(MakeItem("Копировать имя", CopyName_Click, PathIcon(IconCopy)));
                menu.Items.Add(MakeItem("Копировать путь", CopyPath_Click, PathIcon(IconPath)));
                menu.Items.Add(new Separator());
                menu.Items.Add(MakeItem("Переименовать", RenameSelected_Click, PathIcon(IconRename), "F2"));
                menu.Items.Add(MakeItem("Удалить", DeleteSelected_Click, PathIcon(IconDelete, "Danger"), "Del"));
                if (singleIsPhysicalDir)
                {
                    menu.Items.Add(new Separator());
                    menu.Items.Add(MakeFolderArchiveFixMenuItem(single.Node));
                }
                return;
            }

            // Files (including .ydd / .ytd / .ydr / .ypt / etc.) or multi-selection
            if (single != null)
            {
                menu.Items.Add(MakeItem("Открыть", OpenSelected_Click, PathIcon(IconOpen, "AccentHover"), "Enter"));
                menu.Items.Add(new Separator());
            }
            menu.Items.Add(MakeItem("Экспортировать", ExtractSelected_Click, PathIcon(IconExport)));
            if (selected.Any(row => !row.IsContainer && IsXmlExportableResource(row.Name)))
            {
                menu.Items.Add(MakeItem("Экспортировать XML", ExportXmlSelected_Click, PathIcon(IconXml, "AccentHover")));
            }
            if (single != null && !single.IsContainer && !string.IsNullOrEmpty(currentArchivePath) && editMode)
            {
                menu.Items.Add(MakeItem("Заменить…", ReplaceSelected_Click, PathIcon(IconReplace)));
            }
            menu.Items.Add(new Separator());
            menu.Items.Add(MakeItem("Копировать имя", CopyName_Click, PathIcon(IconCopy)));
            menu.Items.Add(MakeItem("Копировать путь", CopyPath_Click, PathIcon(IconPath)));
            menu.Items.Add(new Separator());
            if (single != null)
            {
                menu.Items.Add(MakeItem("Переименовать", RenameSelected_Click, PathIcon(IconRename), "F2"));
            }
            menu.Items.Add(MakeItem("Удалить", DeleteSelected_Click, PathIcon(IconDelete, "Danger"), "Del"));
        }

        private static bool IsXmlExportableResource(string name)
        {
            var ext = Path.GetExtension(name ?? string.Empty).ToLowerInvariant();
            return ext == ".ydd" || ext == ".ytd" || ext == ".ydr" || ext == ".ypt" || ext == ".yft" ||
                   ext == ".ybn" || ext == ".ymap" || ext == ".ytyp" || ext == ".ymt" || ext == ".ymf" ||
                   ext == ".ycd" || ext == ".rel" || ext == ".ynd" || ext == ".ynv" || ext == ".yvr" ||
                   ext == ".ywr" || ext == ".yld" || ext == ".yed" || ext == ".yfd";
        }

        private static bool IsRpfName(string name) =>
            (name ?? string.Empty).EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) ||
            (name ?? string.Empty).EndsWith(".rpf.template", StringComparison.OrdinalIgnoreCase);

        private static T FindVisualParent<T>(DependencyObject value) where T : DependencyObject =>
            WpfTreeHelper.FindParent<T>(value);

        private static RpfNode GetRoot(RpfNode node)
        {
            while (node?.Parent != null) node = node.Parent;
            return node;
        }

        private string GetArchivePath(RpfNode node)
        {
            while (node != null)
            {
                if (rootArchivePaths.TryGetValue(node, out var archivePath) && !string.IsNullOrEmpty(archivePath)) return archivePath;
                node = node.Parent;
            }
            return null;
        }

        private string GetFavoriteDisplayName(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            if (settings.FavoriteAliases != null &&
                settings.FavoriteAliases.TryGetValue(path, out var alias) &&
                !string.IsNullOrWhiteSpace(alias))
            {
                return alias.Trim();
            }
            var fallback = Path.GetFileName(path.TrimEnd('\\', '/'));
            return string.IsNullOrWhiteSpace(fallback) ? path : fallback;
        }

        private void RenameFavoriteAlias(string targetPath)
        {
            if (string.IsNullOrWhiteSpace(targetPath)) return;
            var currentLabel = GetFavoriteDisplayName(targetPath);
            var defaultName = Path.GetFileName(targetPath.TrimEnd('\\', '/'));
            if (string.IsNullOrWhiteSpace(defaultName)) defaultName = targetPath;

            var prompt = new PromptWindow(
                "Переименовать в избранном",
                "Локальное название (папка или файл на диске не изменятся):",
                currentLabel)
            { Owner = this };
            if (prompt.ShowDialog() != true) return;

            var trimmed = (prompt.Value ?? string.Empty).Trim();
            settings.FavoriteAliases ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(trimmed) || string.Equals(trimmed, defaultName, StringComparison.Ordinal))
            {
                settings.FavoriteAliases.Remove(targetPath);
            }
            else
            {
                settings.FavoriteAliases[targetPath] = trimmed;
            }
            try { settings.Save(); } catch (Exception ex) { AppLog.Write("FAVORITE ALIAS SAVE FAIL: " + ex.Message); }
            RebuildPinnedPanel();
            StatusText.Text = "Избранное переименовано локально: " + GetFavoriteDisplayName(targetPath);
        }

        private void RemoveFavoriteEntry(string targetPath)
        {
            if (string.IsNullOrWhiteSpace(targetPath)) return;
            settings.Favorites?.RemoveAll(v => string.Equals(v, targetPath, StringComparison.OrdinalIgnoreCase));
            settings.FavoriteAliases?.Remove(targetPath);
            try { settings.Save(); } catch (Exception ex) { AppLog.Write("FAVORITE REMOVE SAVE FAIL: " + ex.Message); }
            RebuildPinnedPanel();
        }

        private void Favorites_Click(object sender, RoutedEventArgs e) => ShowSavedPathsMenu(sender as FrameworkElement, settings.Favorites, "Избранное пусто");
        private void Recent_Click(object sender, RoutedEventArgs e) => ShowSavedPathsMenu(sender as FrameworkElement, settings.Recent, "Недавних путей нет");
        private void ShowSavedPathsMenu(FrameworkElement button, IEnumerable<string> paths, string emptyText)
        {
            if (button == null) return;
            var menu = new ContextMenu { PlacementTarget = button };
            var isFavorites = ReferenceEquals(paths, settings.Favorites);
            foreach (var path in paths.Where(value => File.Exists(value) || Directory.Exists(value)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray())
            {
                var displayLabel = isFavorites ? GetFavoriteDisplayName(path) : path;
                var item = new MenuItem { Header = displayLabel, Tag = path, ToolTip = path };
                if (isFavorites)
                {
                    var open = new MenuItem { Header = "Открыть" };
                    open.Click += async (_, __) => await OpenPathAsync(path);
                    var rename = new MenuItem { Header = "Переименовать (локально)…" };
                    rename.Click += (_, __) => RenameFavoriteAlias(path);
                    var remove = new MenuItem { Header = "Убрать из избранного" };
                    remove.Click += (_, __) => RemoveFavoriteEntry(path);
                    item.Items.Add(open);
                    item.Items.Add(rename);
                    item.Items.Add(remove);
                }
                else item.Click += async (_, __) => await OpenPathAsync((string)item.Tag);
                menu.Items.Add(item);
            }
            if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = emptyText, IsEnabled = false });
            menu.IsOpen = true;
        }

        private void AddFavorite_Click(object sender, RoutedEventArgs e)
        {
            var selected = GetSelectedTreeNode();
            if (selected?.Node == null) return;
            var root = GetRoot(selected.Node);
            var path = ReferenceEquals(root, gtaRootNode) ? gtaRootPath : rootArchivePaths.TryGetValue(root, out var archive) && !string.IsNullOrEmpty(archive) ? archive : root.SourcePath;
            if (string.IsNullOrWhiteSpace(path)) return;
            if (!settings.Favorites.Any(value => string.Equals(value, path, StringComparison.OrdinalIgnoreCase)))
            {
                settings.Favorites.Add(path);
                settings.Save();
            }
            RebuildPinnedPanel();
            StatusText.Text = "Закреплено: " + path;
        }

        private void PinCurrent_Click(object sender, RoutedEventArgs e)
        {
            var path = !string.IsNullOrEmpty(currentArchivePath)
                ? currentArchivePath
                : currentNode?.SourcePath ?? gtaRootPath;
            if (string.IsNullOrWhiteSpace(path)) return;
            if (!settings.Favorites.Any(value => string.Equals(value, path, StringComparison.OrdinalIgnoreCase)))
            {
                settings.Favorites.Add(path);
                settings.Save();
            }
            RebuildPinnedPanel();
            if (PinnedExpander != null) PinnedExpander.IsExpanded = true;
            StatusText.Text = "Закреплено: " + Path.GetFileName(path.TrimEnd('\\', '/'));
        }

        private void PersistOpenRootsOrder()
        {
            var pinnedSet = new HashSet<string>(
                (settings.Favorites ?? new List<string>()).Where(p => !string.IsNullOrWhiteSpace(p)),
                StringComparer.OrdinalIgnoreCase);
            settings.OpenRoots = treeRoots.Select(item => item.Node)
                .Where(r => r != null && !ReferenceEquals(r, gtaRootNode))
                .Select(r => rootArchivePaths.TryGetValue(r, out var archive) && !string.IsNullOrEmpty(archive) ? archive : r.SourcePath)
                .Where(p => !string.IsNullOrWhiteSpace(p) && pinnedSet.Contains(p) && (File.Exists(p) || Directory.Exists(p)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            try { settings.Save(); } catch { }
        }

        private static void AnimateTabSlideFrom(Border tab, double fromOffsetX, double durationMs = 135.0)
        {
            if (tab == null) return;
            if (!(tab.RenderTransform is TranslateTransform tt))
            {
                tt = new TranslateTransform();
                tab.RenderTransform = tt;
            }
            tt.BeginAnimation(TranslateTransform.XProperty, null);
            tt.X = 0;
            if (Math.Abs(fromOffsetX) < 0.5) return;
            var anim = new DoubleAnimation(fromOffsetX, 0.0, TimeSpan.FromMilliseconds(durationMs))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            };
            tt.BeginAnimation(TranslateTransform.XProperty, anim);
        }

        private void SwapRootTabVisualAndModel(int fromIdx, int toIdx)
        {
            if (fromIdx == toIdx || fromIdx < 0 || toIdx < 0 || fromIdx >= treeRoots.Count || toIdx >= treeRoots.Count) return;
            if (globalSearchRoot != null && (ReferenceEquals(treeRoots[fromIdx], globalSearchRoot) ||
                ReferenceEquals(treeRoots[toIdx], globalSearchRoot) || ReferenceEquals(treeRoots[toIdx].Node, gtaRootNode) ||
                ReferenceEquals(treeRoots[fromIdx].Node, gtaRootNode))) return;
            treeRoots.Move(fromIdx, toIdx);
            if (RootTabsPanel != null && fromIdx < RootTabsPanel.Children.Count && toIdx < RootTabsPanel.Children.Count)
            {
                var visual = RootTabsPanel.Children[fromIdx];
                RootTabsPanel.Children.RemoveAt(fromIdx);
                RootTabsPanel.Children.Insert(toIdx, visual);
            }
        }

        private void RebuildRootTabs()
        {
            if (RootTabsPanel == null || OpenRootsTabBorder == null) return;
            draggingTabBorder = null;
            draggingTabRoot = null;
            tabDragging = false;
            RootTabsPanel.Children.Clear();
            var roots = treeRoots.Select(item => item.Node).Where(node => node != null).ToList();
            OpenRootsTabBorder.Visibility = roots.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            static string ResolveRootBaseTitle(RpfNode r, RpfNode gtaNode, Dictionary<RpfNode, string> archivePaths)
            {
                if (ReferenceEquals(r, gtaNode)) return "GTA V";
                var raw = DisplayName(r);
                if (!string.IsNullOrWhiteSpace(raw) && raw != "/") return raw;
                var disk = archivePaths.TryGetValue(r, out var a) && !string.IsNullOrEmpty(a) ? a : r.SourcePath;
                var diskName = !string.IsNullOrWhiteSpace(disk) ? Path.GetFileName(disk.TrimEnd('\\', '/')) : null;
                return string.IsNullOrWhiteSpace(diskName) ? "Архив" : diskName;
            }

            var baseNameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in roots)
            {
                var baseTitle = ResolveRootBaseTitle(r, gtaRootNode, rootArchivePaths);
                baseNameCounts[baseTitle] = baseNameCounts.TryGetValue(baseTitle, out var c) ? c + 1 : 1;
            }

            foreach (var root in roots)
            {
                var isSearch = ReferenceEquals(root, globalSearchRoot?.Node);
                var isActive = showingGlobalSearch ? isSearch : ReferenceEquals(root, rootNode);
                var isGta = ReferenceEquals(root, gtaRootNode);
                var baseTitle = ResolveRootBaseTitle(root, gtaRootNode, rootArchivePaths);
                var diskPath = rootArchivePaths.TryGetValue(root, out var arch) && !string.IsNullOrEmpty(arch) ? arch : root.SourcePath;
                var parentFolder = !string.IsNullOrWhiteSpace(diskPath) ? Path.GetFileName(Path.GetDirectoryName(diskPath.TrimEnd('\\', '/'))) : null;
                var title = !isGta && baseNameCounts.TryGetValue(baseTitle, out var count) && count > 1 && !string.IsNullOrWhiteSpace(parentFolder)
                    ? $"{baseTitle} · {parentFolder}"
                    : baseTitle;
                var tooltipPath = string.IsNullOrWhiteSpace(diskPath) ? title : diskPath;
                var tabBorder = new Border
                {
                    Tag = root,
                    BorderThickness = isActive ? new Thickness(1, 1, 1, 0) : new Thickness(1, 1, 1, 1),
                    CornerRadius = new CornerRadius(5, 5, 0, 0),
                    Margin = new Thickness(0, 0, 4, 0),
                    Padding = new Thickness(8, 3, 6, 4),
                    Cursor = Cursors.Hand,
                    RenderTransform = new TranslateTransform(0, 0),
                    ToolTip = isSearch ? globalSearchQuery : tooltipPath + "\n(перетащите влево/вправо, как в браузере)"
                };
                tabBorder.SetResourceReference(Border.BackgroundProperty, isActive ? "Panel" : "ControlFill");
                tabBorder.SetResourceReference(Border.BorderBrushProperty, isActive ? "Accent" : "BorderSoft");
                Panel.SetZIndex(tabBorder, isActive ? 1 : 0);

                var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var label = new TextBlock
                {
                    Text = title,
                    FontSize = 11,
                    FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal,
                    VerticalAlignment = VerticalAlignment.Center,
                    MaxWidth = 180,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                label.SetResourceReference(TextBlock.ForegroundProperty, isActive ? "Text" : "TextSecondary");
                if (isSearch) row.Children.Add(new Image { Source = globalSearchRoot.Icon, Width = 12, Height = 12, Margin = new Thickness(0, 0, 5, 0) });
                row.Children.Add(label);

                if (!isGta)
                {
                    var closeBtn = new Button
                    {
                        Style = (Style)FindResource("ChromeButton"),
                        Content = "✕",
                        FontSize = 9,
                        Width = 16,
                        Height = 16,
                        Padding = new Thickness(0),
                        Margin = new Thickness(6, 0, 0, 0),
                        ToolTip = "Закрыть корень"
                    };
                    closeBtn.Click += (s, ev) =>
                    {
                        ev.Handled = true;
                        CloseSpecificRoot(root);
                    };
                    row.Children.Add(closeBtn);
                }
                if (isActive && UiAnimations.ShouldAnimateNavigation)
                {
                    UiAnimations.AnimateFadeIn(tabBorder, baseMs: 115.0, startOpacity: 0.6);
                }

                tabBorder.Child = row;
                tabBorder.PreviewMouseLeftButtonDown += (_, ev) =>
                {
                    if (ev.OriginalSource is DependencyObject src)
                    {
                        for (var cur = src; cur != null && !ReferenceEquals(cur, tabBorder); cur = WpfTreeHelper.GetParent(cur))
                        {
                            if (cur is Button) return;
                        }
                    }
                    if (tabBorder.RenderTransform is TranslateTransform t0)
                    {
                        t0.BeginAnimation(TranslateTransform.XProperty, null);
                        t0.X = 0;
                    }
                    draggingTabBorder = tabBorder;
                    draggingTabRoot = root;
                    tabDragging = false;
                    tabDragStartMouseX = ev.GetPosition(RootTabsPanel).X;
                    tabDragAnchorLeft = tabBorder.TranslatePoint(new Point(0, 0), RootTabsPanel).X;
                    tabBorder.CaptureMouse();
                    ev.Handled = true;
                };

                tabBorder.MouseMove += (_, ev) =>
                {
                    if (!ReferenceEquals(draggingTabBorder, tabBorder) || ev.LeftButton != MouseButtonState.Pressed) return;
                    var curMouseX = ev.GetPosition(RootTabsPanel).X;
                    var rawDeltaX = curMouseX - tabDragStartMouseX;
                    if (!tabDragging)
                    {
                        if (Math.Abs(rawDeltaX) < 4.0) return;
                        tabDragging = true;
                        Panel.SetZIndex(tabBorder, 100);
                        tabBorder.SetResourceReference(Border.BorderBrushProperty, "Accent");
                    }

                    if (!(tabBorder.RenderTransform is TranslateTransform tt))
                    {
                        tt = new TranslateTransform();
                        tabBorder.RenderTransform = tt;
                    }

                    double ClampTx(double delta)
                    {
                        var minTx = -tabDragAnchorLeft;
                        var maxTx = Math.Max(0.0, RootTabsPanel.ActualWidth - (tabDragAnchorLeft + tabBorder.ActualWidth));
                        return Math.Clamp(delta, minTx, maxTx);
                    }

                    var tx = ClampTx(rawDeltaX);
                    tt.BeginAnimation(TranslateTransform.XProperty, null);
                    tt.X = tx;

                    var curIdx = RootTabsPanel.Children.IndexOf(tabBorder);
                    if (curIdx < 0) return;
                    var dragCenterX = tabDragAnchorLeft + tx + tabBorder.ActualWidth * 0.5;

                    // Slide right over neighbor when center crosses right neighbor's midpoint
                    if (curIdx + 1 < RootTabsPanel.Children.Count && RootTabsPanel.Children[curIdx + 1] is Border rightTab)
                    {
                        var rightShift = rightTab.ActualWidth + rightTab.Margin.Left + rightTab.Margin.Right;
                        var rightMid = tabDragAnchorLeft + tabBorder.ActualWidth + tabBorder.Margin.Right + rightTab.Margin.Left + rightTab.ActualWidth * 0.5;
                        if (dragCenterX > rightMid)
                        {
                            SwapRootTabVisualAndModel(curIdx, curIdx + 1);
                            tabDragAnchorLeft += rightShift;
                            tabDragStartMouseX += rightShift;
                            tx = ClampTx(curMouseX - tabDragStartMouseX);
                            tt.X = tx;
                            AnimateTabSlideFrom(rightTab, +rightShift, 135.0);
                            return;
                        }
                    }

                    // Slide left over neighbor when center crosses left neighbor's midpoint
                    if (curIdx - 1 >= 0 && RootTabsPanel.Children[curIdx - 1] is Border leftTab)
                    {
                        var leftShift = leftTab.ActualWidth + leftTab.Margin.Left + leftTab.Margin.Right;
                        var leftMid = (tabDragAnchorLeft - leftShift) + leftTab.Margin.Left + leftTab.ActualWidth * 0.5;
                        if (dragCenterX < leftMid)
                        {
                            SwapRootTabVisualAndModel(curIdx, curIdx - 1);
                            tabDragAnchorLeft -= leftShift;
                            tabDragStartMouseX -= leftShift;
                            tx = ClampTx(curMouseX - tabDragStartMouseX);
                            tt.X = tx;
                            AnimateTabSlideFrom(leftTab, -leftShift, 135.0);
                        }
                    }
                };

                void FinishTabInteraction(bool isClickRelease)
                {
                    if (!ReferenceEquals(draggingTabBorder, tabBorder)) return;
                    var wasDragging = tabDragging;
                    draggingTabBorder = null;
                    draggingTabRoot = null;
                    tabDragging = false;
                    if (tabBorder.IsMouseCaptured) tabBorder.ReleaseMouseCapture();

                    var curOffset = tabBorder.RenderTransform is TranslateTransform tt ? tt.X : 0.0;
                    Panel.SetZIndex(tabBorder, isActive ? 1 : 0);
                    tabBorder.SetResourceReference(Border.BorderBrushProperty, isActive ? "Accent" : "BorderSoft");

                    if (wasDragging)
                    {
                        AnimateTabSlideFrom(tabBorder, curOffset, 110.0);
                        PersistOpenRootsOrder();
                    }
                    else if (isClickRelease)
                    {
                        if (tabBorder.RenderTransform is TranslateTransform tt0) tt0.X = 0;
                        _ = Dispatcher.InvokeAsync(async () =>
                        {
                            await NavigateToNodeAsync(root, false);
                        });
                    }
                }

                tabBorder.MouseLeftButtonUp += (_, ev) =>
                {
                    FinishTabInteraction(isClickRelease: true);
                    ev.Handled = true;
                };
                tabBorder.LostMouseCapture += (_, __) => FinishTabInteraction(isClickRelease: false);

                RootTabsPanel.Children.Add(tabBorder);
            }
        }

        private void CloseSpecificRoot(RpfNode root)
        {
            if (root == null || ReferenceEquals(root, gtaRootNode)) return;
            if (ReferenceEquals(root, globalSearchRoot?.Node))
            {
                CloseGlobalSearchRoot();
                return;
            }
            var rootItem = treeRoots.FirstOrDefault(item => ReferenceEquals(item.Node, root));
            if (rootItem != null)
            {
                suppressTreeSelection = true;
                try
                {
                    rootItem.SetExpandedSilently(false);
                    UnregisterTreeNodeSubtree(rootItem);
                    treeRoots.Remove(rootItem);
                }
                finally { suppressTreeSelection = false; }
            }
            rootArchivePaths.Remove(root);
            navigationStates.Remove(root);
            RebuildRootTabs();
            if (ReferenceEquals(rootNode, root) && gtaRootNode != null)
            {
                _ = NavigateToNodeAsync(gtaRootNode, false);
            }
        }

        private void RebuildPinnedPanel()
        {
            if (PinnedPanel == null) return;
            PinnedPanel.Children.Clear();

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entries = new List<(string Label, string DefaultName, string Path, bool HasAlias, bool Removable)>();
            foreach (var fav in (settings.Favorites ?? new List<string>()))
            {
                if (string.IsNullOrWhiteSpace(fav)) continue;
                if (!File.Exists(fav) && !Directory.Exists(fav)) continue;
                if (!seen.Add(fav)) continue;
                var defaultName = Path.GetFileName(fav.TrimEnd('\\', '/'));
                if (string.IsNullOrWhiteSpace(defaultName)) defaultName = fav;
                var label = GetFavoriteDisplayName(fav);
                var hasAlias = settings.FavoriteAliases != null &&
                    settings.FavoriteAliases.TryGetValue(fav, out var aliasVal) &&
                    !string.IsNullOrWhiteSpace(aliasVal);
                entries.Add((label, defaultName, fav, hasAlias, true));
            }

            if (entries.Count == 0)
            {
                var emptyLabel = new TextBlock
                {
                    Text = "Нет закреплённых",
                    FontSize = 10,
                    Margin = new Thickness(6, 4, 6, 4)
                };
                emptyLabel.SetResourceReference(TextBlock.ForegroundProperty, "Dim");
                PinnedPanel.Children.Add(emptyLabel);
                return;
            }

            foreach (var entry in entries)
            {
                var isActive = string.Equals(currentArchivePath, entry.Path, StringComparison.OrdinalIgnoreCase) ||
                    (string.IsNullOrEmpty(currentArchivePath) && string.Equals(currentNode?.SourcePath, entry.Path, StringComparison.OrdinalIgnoreCase));
                var isRpf = entry.Path.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) ||
                    entry.Path.EndsWith(".rpf.template", StringComparison.OrdinalIgnoreCase);
                var isDir = !isRpf && Directory.Exists(entry.Path);

                var row = new Grid { Margin = new Thickness(0, 1, 0, 1) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                if (entry.Removable)
                {
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                }

                var btn = new Button
                {
                    Style = (Style)FindResource("ChromeButton"),
                    Padding = new Thickness(6, 4, 6, 4),
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    ToolTip = entry.HasAlias ? $"{entry.Label}\n{entry.Path}" : entry.Path
                };
                if (isActive)
                {
                    btn.SetResourceReference(Button.BackgroundProperty, "AccentSelection");
                    btn.SetResourceReference(Button.ForegroundProperty, "Text");
                }
                var labelStack = new StackPanel { Orientation = Orientation.Horizontal };
                if (isRpf)
                {
                    var rpfBadge = new Border
                    {
                        CornerRadius = new CornerRadius(3),
                        Padding = new Thickness(3, 1, 3, 1),
                        Margin = new Thickness(0, 0, 6, 0),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    rpfBadge.SetResourceReference(Border.BackgroundProperty, "Accent");
                    var badgeText = new TextBlock
                    {
                        Text = "RPF",
                        FontSize = 7.2,
                        FontWeight = FontWeights.Bold
                    };
                    badgeText.SetResourceReference(TextBlock.ForegroundProperty, "AccentForeground");
                    rpfBadge.Child = badgeText;
                    labelStack.Children.Add(rpfBadge);
                }
                else
                {
                    labelStack.Children.Add(new System.Windows.Controls.Image
                    {
                        Source = ExplorerIconCache.Get(isDir ? "folder" : "file"),
                        Width = 14,
                        Height = 14,
                        Stretch = Stretch.Uniform,
                        Margin = new Thickness(0, 0, 6, 0),
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }
                labelStack.Children.Add(new TextBlock
                {
                    Text = entry.Label,
                    FontSize = 11,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                });
                btn.Content = labelStack;
                var targetPath = entry.Path;
                btn.Click += async (_, __) =>
                {
                    if (GlobalSearchToggle != null && GlobalSearchToggle.IsChecked == true) GlobalSearchToggle.IsChecked = false;
                    await OpenPathAsync(targetPath);
                };

                var pinMenu = new ContextMenu();
                pinMenu.Items.Add(MakeContextMenuItem("Открыть", async (_, __) =>
                {
                    if (GlobalSearchToggle != null && GlobalSearchToggle.IsChecked == true) GlobalSearchToggle.IsChecked = false;
                    await OpenPathAsync(targetPath);
                }, BuildContextPathIcon(CtxIconOpen, "AccentHover")));
                pinMenu.Items.Add(MakeContextMenuItem("Переименовать (локально)…", (_, __) => RenameFavoriteAlias(targetPath), BuildContextPathIcon(CtxIconRename)));
                if (entry.HasAlias)
                {
                    pinMenu.Items.Add(MakeContextMenuItem("Сбросить имя", (_, __) =>
                    {
                        settings.FavoriteAliases?.Remove(targetPath);
                        try { settings.Save(); } catch { }
                        RebuildPinnedPanel();
                    }));
                }
                pinMenu.Items.Add(MakeContextMenuItem("Открыть в проводнике Windows", (_, __) =>
                {
                    try
                    {
                        var arg = File.Exists(targetPath) ? $"/select,\"{targetPath}\"" : $"\"{targetPath}\"";
                        Process.Start(new ProcessStartInfo("explorer.exe", arg) { UseShellExecute = true });
                    }
                    catch { }
                }, BuildContextPathIcon(CtxIconExplorer)));
                pinMenu.Items.Add(new Separator());
                pinMenu.Items.Add(MakeContextMenuItem("Убрать из закреплённых", (_, __) => RemoveFavoriteEntry(targetPath), BuildContextPathIcon(CtxIconDelete, "Danger")));
                btn.ContextMenu = pinMenu;

                Grid.SetColumn(btn, 0);
                row.Children.Add(btn);

                if (entry.Removable)
                {
                    var renameBtn = new Button
                    {
                        Style = (Style)FindResource("ChromeButton"),
                        Content = "✎",
                        FontSize = 9.5,
                        Width = 19,
                        Height = 22,
                        Padding = new Thickness(0),
                        ToolTip = "Переименовать локально"
                    };
                    renameBtn.Click += (_, __) => RenameFavoriteAlias(targetPath);
                    Grid.SetColumn(renameBtn, 1);
                    row.Children.Add(renameBtn);

                    var rem = new Button
                    {
                        Style = (Style)FindResource("ChromeButton"),
                        Content = "✕",
                        FontSize = 9,
                        Width = 19,
                        Height = 22,
                        Padding = new Thickness(0),
                        ToolTip = "Убрать из закреплённых"
                    };
                    rem.Click += (_, __) => RemoveFavoriteEntry(targetPath);
                    Grid.SetColumn(rem, 2);
                    row.Children.Add(rem);
                }

                PinnedPanel.Children.Add(row);
            }
        }

        private void CloseRoot_Click(object sender, RoutedEventArgs e)
        {
            var selected = GetSelectedTreeNode();
            if (selected?.Node == null) return;
            var root = GetRoot(selected.Node);
            if (ReferenceEquals(root, gtaRootNode)) { StatusText.Text = "Корень GTA V закреплён и не закрывается"; return; }
            CloseSpecificRoot(root);
        }

        private async void ChooseGtaFolder_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFolderDialog { Title = "Выберите каталог GTA V", InitialDirectory = gtaRootPath, Multiselect = false };
            if (dialog.ShowDialog(this) != true) return;
            if (!File.Exists(Path.Combine(dialog.FolderName, "GTA5.exe")) && !File.Exists(Path.Combine(dialog.FolderName, "GTA5_Enhanced.exe")) && !File.Exists(Path.Combine(dialog.FolderName, "PlayGTAV.exe")))
            { MessageBox.Show(this, "В выбранной папке не найден исполняемый файл GTA V.", "Каталог GTA V", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            settings.GtaPath = dialog.FolderName;
            settings.GtaGen9 = File.Exists(Path.Combine(dialog.FolderName, "GTA5_Enhanced.exe")) &&
                !File.Exists(Path.Combine(dialog.FolderName, "GTA5.exe"));
            settings.AddDefaultDlcPacksFavorite(dialog.FolderName);
            settings.Save();
            var root = await Task.Run(() => RpfNode.FromPhysicalDirectory(dialog.FolderName, "GTA V"));
            suppressTreeSelection = true;
            try
            {
                var oldItem = treeRoots.FirstOrDefault(item => ReferenceEquals(item.Node, gtaRootNode));
                if (oldItem != null)
                {
                    UnregisterTreeNodeSubtree(oldItem);
                    treeRoots.Remove(oldItem);
                }
                gtaRootPath = dialog.FolderName; gtaRootNode = root; rootArchivePaths[root] = null;
                var item = CreateTreeNode(root, "GTA V");
                treeRoots.Insert(0, item);
                RegisterTreeNodeSubtree(item);
                item.IsExpanded = true;
            }
            finally { suppressTreeSelection = false; }
            await NavigateToNodeAsync(root, false);
        }

        private async Task RestorePathAsync(string path)
        {
            var target = NormalizeRpfPath(path);
            var node = rootNode;
            while (node != null && !string.Equals(NormalizeRpfPath(node.Path), target, StringComparison.OrdinalIgnoreCase))
            {
                await EnsureNodeLoadedAsync(node);
                node = node.Directories.Concat(node.Files.Where(file => file.IsContainer))
                    .Where(child => string.Equals(target, NormalizeRpfPath(child.Path), StringComparison.OrdinalIgnoreCase) || target.StartsWith(NormalizeRpfPath(child.Path) + "\\", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(child => child.Path.Length).FirstOrDefault();
            }
            if (node != null)
            {
                await EnsureNodeLoadedAsync(node);
                await NavigateToNodeAsync(node, false);
            }
        }

        private static string NormalizeRpfPath(string path) => (path ?? "").Replace('/', '\\').TrimEnd('\\');

        private void CommitNavigationAtomic(
            RpfNode node,
            string archivePath,
            PreparedFileView prepared,
            bool addHistory,
            bool selectTree,
            bool resetRootHistory = false,
            IReadOnlyList<KeyValuePair<ExplorerTreeNode, List<ExplorerTreeNode>>> prebuiltAncestors = null)
        {
            CancelInlineRename();
            CancelAndDisposeAsync(ref localFilterCancellation);
            var selectedRoot = GetRoot(node);
            var rootChanged = !ReferenceEquals(selectedRoot, rootNode);
            if (!ReferenceEquals(currentNode, node)) RememberCurrentFolderSelection();
            ActivateRoot(selectedRoot, resetRootHistory);
            if (addHistory && !rootChanged && currentNode != null && !ReferenceEquals(currentNode, node))
            {
                backHistory.Push(new HistoryEntry(currentNode, currentArchivePath, (FileList.SelectedItem as FileRow)?.Path));
                forwardHistory.Clear();
            }

            currentArchivePath = archivePath;
            currentNode = node;
            if (showingGlobalSearch)
            {
                currentRows = prepared.AllRows;
                return;
            }
            ApplyPreparedFileView(prepared);

            FolderTitle.Text = DisplayName(node);
            BreadcrumbText.Text = string.IsNullOrWhiteSpace(node.Path) ? currentArchivePath : node.Path;
            RebuildBreadcrumb(node);
            RebuildRootTabs();
            RebuildPinnedPanel();
            StatusText.Text = prepared.AllRows.Count + " объектов · " + node.Path;

            if (selectTree)
            {
                if (settings.HighlightActiveTreePath)
                {
                    SelectTreeNodeVisual(node, prebuiltAncestors);
                }
                else
                {
                    ClearTreeVisualSelection();
                }
            }
            UpdateNavigationButtons();
            UpdateAutoWatcher();

            if (UiAnimations.ShouldAnimateNavigation)
            {
                UiAnimations.AnimateContentReveal(FileList, offsetY: 6.0, offsetX: 0.0, baseMs: 135.0, startOpacity: 0.45);
                UiAnimations.AnimateContentReveal(BreadcrumbPanel, offsetY: 0.0, offsetX: -8.0, baseMs: 125.0, startOpacity: 0.4);
            }
        }

        private PreparedFileView PrepareFileView(
            RpfNode node,
            string query,
            string sortProperty,
            ListSortDirection sortDirection,
            bool showThumbnails)
        {
            if (node == null) return PreparedFileView.Empty;
            var children = node.ChildrenSnapshot;
            var allRows = new List<FileRow>(children.Directories.Count + children.Files.Count);
            foreach (var dir in children.Directories)
            {
                var row = FileRow.FromNode(dir);
                row.ShowThumbnail = showThumbnails;
                allRows.Add(row);
            }
            foreach (var file in children.Files)
            {
                var row = FileRow.FromNode(file);
                row.ShowThumbnail = showThumbnails;
                allRows.Add(row);
            }

            return BuildFilteredSortedView(allRows, query, sortProperty, sortDirection);
        }

        private static PreparedFileView BuildFilteredSortedView(
            List<FileRow> allRows,
            string query,
            string sortProperty,
            ListSortDirection sortDirection)
        {
            var filtered = string.IsNullOrEmpty(query)
                ? new List<FileRow>(allRows)
                : allRows.Where(file => file.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToList();

            filtered.Sort((left, right) => CompareFileRows(left, right, sortProperty, sortDirection));

            var folderCount = 0;
            for (var i = 0; i < allRows.Count; i++)
            {
                var node = allRows[i].Node;
                if (node?.Type == "dir" || node?.IsPhysicalDirectory == true) folderCount++;
            }

            return new PreparedFileView(allRows, filtered, folderCount, allRows.Count - folderCount);
        }

        private static int CompareFileRows(FileRow left, FileRow right, string sortProperty, ListSortDirection direction, bool group = true)
        {
            if (group)
            {
                var categoryCompare = left.CategoryOrder.CompareTo(right.CategoryOrder);
                if (categoryCompare != 0) return categoryCompare;
                var groupCompare = StringComparer.OrdinalIgnoreCase.Compare(left.Category, right.Category);
                if (groupCompare != 0) return groupCompare;
            }

            int primary;
            switch (sortProperty)
            {
                case nameof(FileRow.Type):
                    primary = StringComparer.OrdinalIgnoreCase.Compare(left.Type, right.Type);
                    break;
                case nameof(FileRow.SizeBytes):
                    primary = left.SizeBytes.CompareTo(right.SizeBytes);
                    break;
                case nameof(FileRow.Path):
                    primary = StringComparer.OrdinalIgnoreCase.Compare(left.Path, right.Path);
                    break;
                case nameof(FileRow.ExtensionLabel):
                    primary = StringComparer.OrdinalIgnoreCase.Compare(left.ExtensionLabel, right.ExtensionLabel);
                    break;
                case nameof(FileRow.Attributes):
                    primary = StringComparer.OrdinalIgnoreCase.Compare(left.Attributes, right.Attributes);
                    break;
                case nameof(FileRow.ModifiedTicks):
                    primary = left.ModifiedTicks.CompareTo(right.ModifiedTicks);
                    break;
                default:
                    primary = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
                    break;
            }

            if (direction == ListSortDirection.Descending) primary = -primary;
            if (primary != 0) return primary;

            return StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
        }

        private void ApplyPreparedFileView(PreparedFileView prepared, bool restartFolderSizes = true)
        {
            CancelAndDisposeAsync(ref thumbnailCancellation);
            thumbnailCancellation = new CancellationTokenSource();

            currentRows = prepared.AllRows;
            var rowsToShow = prepared.FilteredSortedRows;
            fileRowStream = Task.CompletedTask;
            if (settings.GroupFileCategories && rowsToShow.Count > 2500)
            {
                const int initialChunk = 250;
                var stream = new BulkObservableCollection<FileRow>();
                stream.AddRange(rowsToShow.Take(initialChunk));
                AssignFileListItemsSource(stream);

                var expectedRows = prepared.AllRows;
                var navVersion = navigationVersion;
                fileRowStream = StreamRemainingFileRowsAsync(stream, rowsToShow, initialChunk, expectedRows, navVersion, thumbnailCancellation.Token);
            }
            else
            {
                AssignFileListItemsSource(rowsToShow);
            }

            ItemCountText.Text = rowsToShow.Count + " объектов";
            FolderCountText.Text = prepared.FolderCount.ToString();
            FileCountText.Text = prepared.FileCount.ToString();
            ClearInspectorPreview();
            var activeQuery = SearchBox?.Text?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(activeQuery) && GlobalSearchToggle?.IsChecked != true && rowsToShow.Count == 0)
            {
                UpdateSearchEmptyState(
                    visible: true,
                    title: "Ничего не найдено",
                    subtitle: $"По запросу «{activeQuery}» в текущей папке совпадений нет.",
                    isGlobal: false);
                StatusText.Text = $"По запросу «{activeQuery}» ничего не найдено";
            }
            else
            {
                UpdateSearchEmptyState(visible: false);
            }
            if (restartFolderSizes)
            {
                StartFolderSizeCalculation(currentRows);
            }
        }

        private void AssignFileListItemsSource(System.Collections.IList source)
        {
            if (settings.GroupFileCategories)
            {
                var view = new ListCollectionView(source);
                view.GroupDescriptions.Add(FileRowCategoryGroupDescription.Instance);
                FileList.ItemsSource = view;
            }
            else
            {
                FileList.ItemsSource = source;
            }
            MeasureFileListColumns();
        }

        private async Task StreamRemainingFileRowsAsync(
            BulkObservableCollection<FileRow> target,
            List<FileRow> allFiltered,
            int offset,
            List<FileRow> expectedRows,
            long expectedNavVersion,
            CancellationToken viewToken)
        {
            while (offset < allFiltered.Count && !viewToken.IsCancellationRequested)
            {
                const int chunkSize = 350;
                var batchCount = Math.Min(chunkSize, allFiltered.Count - offset);
                var slice = allFiltered.GetRange(offset, batchCount);
                offset += batchCount;
                await Dispatcher.InvokeAsync(() =>
                {
                    if (viewToken.IsCancellationRequested || expectedNavVersion != navigationVersion || !ReferenceEquals(currentRows, expectedRows)) return;
                    target.AddRange(slice);
                }, DispatcherPriority.Background);
                if (expectedNavVersion != navigationVersion || !ReferenceEquals(currentRows, expectedRows)) return;
            }
        }

        private async void RefreshFileListViewAsync(string statusUpdate = null)
        {
            if (showingGlobalSearch)
            {
                BindGlobalSearchRows();
                if (!string.IsNullOrEmpty(statusUpdate)) StatusText.Text = statusUpdate;
                return;
            }
            var watch = Stopwatch.StartNew();
            var version = Interlocked.Increment(ref filterVersion);
            var rowsSnapshot = currentRows;
            var query = SearchBox == null ? string.Empty : SearchBox.Text.Trim();
            var sortProp = activeSortProperty;
            var sortDir = activeSortDirection;
            var showThumbs = settings.ShowThumbnails;
            foreach (var row in rowsSnapshot)
            {
                if (row.ShowThumbnail != showThumbs) row.ShowThumbnail = showThumbs;
            }

            var prepared = await Task.Run(() => BuildFilteredSortedView(rowsSnapshot, query, sortProp, sortDir));
            if (version != filterVersion || showingGlobalSearch || !ReferenceEquals(currentRows, rowsSnapshot)) return;

            ApplyPreparedFileView(prepared, restartFolderSizes: false);
            if (!string.IsNullOrEmpty(statusUpdate)) StatusText.Text = statusUpdate;
            if (!string.IsNullOrEmpty(query) && GlobalSearchToggle?.IsChecked != true)
            {
                CaptureSearch(query, false, prepared.FilteredSortedRows);
                StatusText.Text = $"Фильтр · {prepared.FilteredSortedRows.Count:N0} совпадений · {TimeLabel(watch.Elapsed)}";
            }
        }

        private void ArchiveTypeCell_Loaded(object sender, RoutedEventArgs e) => LoadVisibleArchiveEncryption(sender as FrameworkElement);

        private void ArchiveTypeCell_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (sender is FrameworkElement cell && cell.IsLoaded) LoadVisibleArchiveEncryption(cell);
        }

        private async void LoadVisibleArchiveEncryption(FrameworkElement cell)
        {
            var cancellation = thumbnailCancellation;
            if (cancellation == null || cell?.DataContext is not FileRow row || !row.IsArchive) return;
            var token = cancellation.Token;
            if (!row.TryBeginArchiveEncryptionLoad(token)) return;

            var result = row.GlobalSearchResult;
            var physicalPath = row.Node?.IsPhysicalFile == true ? row.Node.SourcePath :
                string.Equals(result?.Type, "physical", StringComparison.OrdinalIgnoreCase) ? result.Path : null;
            var archivePath = result?.Archive ?? GetArchivePath(row.Node) ?? currentArchivePath;
            var selector = result?.Path ?? row.Node?.Path;
            if (string.IsNullOrEmpty(physicalPath) && (string.IsNullOrEmpty(archivePath) || string.IsNullOrEmpty(selector))) return;

            try
            {
                await archiveMetadataGate.WaitAsync(token);
                try
                {
                    var encryption = !string.IsNullOrEmpty(physicalPath)
                        ? await Task.Run(() => RpfCliBackend.ReadPhysicalArchiveEncryption(physicalPath), token)
                        : (await backend.ReadInfoAsync(archivePath, selector, token)).Encryption;
                    if (!token.IsCancellationRequested) row.SetArchiveEncryption(encryption);
                }
                finally { archiveMetadataGate.Release(); }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
            {
                AppLog.Write("RPF ENCRYPTION UNAVAILABLE: " + row.Path + " · " + ex.Message);
            }
        }

        private void YtdThumbnail_Loaded(object sender, RoutedEventArgs e) => TryLoadYtdThumbnail(sender as Image);

        private void YtdThumbnail_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (sender is Image image && image.IsLoaded) TryLoadYtdThumbnail(image);
        }

        private async void TryLoadYtdThumbnail(Image image)
        {
            var cancellation = thumbnailCancellation;
            if (cancellation == null || !(image?.DataContext is FileRow row) || !row.IsYtd ||
                !row.ShowThumbnail || row.HasTextureThumbnail || !row.TryBeginThumbnailLoad(cancellation.Token)) return;
            try { await LoadYtdThumbnailAsync(row, cancellation.Token); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { AppLog.Write("YTD THUMBNAIL SKIPPED: " + row.Path + Environment.NewLine + ex); }
        }

        private async Task LoadYtdThumbnailAsync(FileRow row, CancellationToken cancellationToken)
        {
            var isGlobalPhysical = string.Equals(row.GlobalSearchResult?.Type, "physical", StringComparison.OrdinalIgnoreCase);
            var isPhysical = row.Node?.IsPhysicalFile == true || isGlobalPhysical;
            var physicalSource = row.Node?.SourcePath ?? (isGlobalPhysical ? row.GlobalSearchResult?.Path : null);
            var archivePath = isPhysical ? null : (row.GlobalSearchResult?.Archive ?? currentArchivePath);
            var sourceIdentity = isPhysical ? physicalSource : (row.GlobalSearchResult?.Path ?? row.Path);
            if (string.IsNullOrWhiteSpace(sourceIdentity)) return;

            var stampPath = isPhysical ? physicalSource : archivePath;
            var sizeBytes = row.SizeBytes;

            var cacheInfo = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var stamp = File.Exists(stampPath) ? File.GetLastWriteTimeUtc(stampPath).Ticks : 0;
                var cacheIdentity = (stampPath ?? string.Empty) + "|" + stamp + "|" + sourceIdentity + "|" + sizeBytes;
                var cacheKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cacheIdentity))).Substring(0, 24);
                var cacheRoot = Path.Combine(Path.GetTempPath(), "RpfExplorerWpf", "YtdThumbnailCache");
                var thumbnailPath = Path.Combine(cacheRoot, cacheKey + ".png");
                return (cacheKey, cacheRoot, thumbnailPath);
            }, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            if (thumbnailMemoryCache.TryGetValue(cacheInfo.cacheKey, out var memoryThumbnail))
            {
                row.SetTextureThumbnail(memoryThumbnail);
                return;
            }

            ImageSource generatedThumbnail = null;
            if (!File.Exists(cacheInfo.thumbnailPath))
            {
                await thumbnailGate.WaitAsync(cancellationToken);
                try
                {
                    if (!File.Exists(cacheInfo.thumbnailPath))
                    {
                        Directory.CreateDirectory(cacheInfo.cacheRoot);
                        var ytdPath = isPhysical ? physicalSource : null;
                        var extractionRoot = Path.Combine(cacheInfo.cacheRoot, cacheInfo.cacheKey);
                        try
                        {
                            if (string.IsNullOrWhiteSpace(ytdPath))
                            {
                                if (string.IsNullOrWhiteSpace(archivePath)) return;
                                Directory.CreateDirectory(extractionRoot);
                                ytdPath = await backend.ExtractForPreviewAsync(archivePath, row.Path, extractionRoot, cancellationToken);
                            }

                            generatedThumbnail = await Task.Run(() =>
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                return YtdTextureDecoder.TryCreateAndSaveThumbnail(ytdPath, cacheInfo.thumbnailPath, 72, out var decoded, out _)
                                    ? decoded
                                    : null;
                            }, cancellationToken);

                            if (generatedThumbnail == null && !File.Exists(cacheInfo.thumbnailPath))
                            {
                                await ModelViewerHostBridge.ExportTextureThumbnailAsync(ytdPath, cacheInfo.thumbnailPath, cancellationToken);
                            }
                        }
                        finally
                        {
                            try { if (Directory.Exists(extractionRoot)) Directory.Delete(extractionRoot, true); } catch { }
                        }
                    }
                }
                finally { thumbnailGate.Release(); }
            }

            cancellationToken.ThrowIfCancellationRequested();
            var thumbnail = generatedThumbnail ?? await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return File.Exists(cacheInfo.thumbnailPath) ? LoadThumbnailImage(cacheInfo.thumbnailPath) : null;
            }, cancellationToken);

            if (thumbnail == null || cancellationToken.IsCancellationRequested) return;
            if (thumbnailMemoryCache.TryAdd(cacheInfo.cacheKey, thumbnail))
            {
                thumbnailCacheOrder.Enqueue(cacheInfo.cacheKey);
                if (thumbnailCacheOrder.Count > ThumbnailMemoryCacheLimit)
                    thumbnailMemoryCache.Remove(thumbnailCacheOrder.Dequeue());
            }
            row.SetTextureThumbnail(thumbnail);
        }

        private static ImageSource LoadThumbnailImage(string path)
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 72;
            image.UriSource = new Uri(path, UriKind.Absolute);
            image.EndInit();
            image.Freeze();
            return image;
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (SearchHistoryPopup != null) SearchHistoryPopup.IsOpen = false;
            var hasText = !string.IsNullOrWhiteSpace(SearchBox?.Text);
            if (SearchPlaceholderText != null) SearchPlaceholderText.Visibility = string.IsNullOrEmpty(SearchBox?.Text) ? Visibility.Visible : Visibility.Collapsed;
            if (ClearSearchButton != null) ClearSearchButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
            if (FileList == null || restoringGlobalSearch) return;

            if (GlobalSearchToggle?.IsChecked == true)
            {
                CancelAndDisposeAsync(ref localFilterCancellation);
                if (hasText) _ = RunGlobalSearchDebouncedAsync(immediate: false);
                else
                {
                    ResetGlobalSearch();
                    DisplayGlobalSearch();
                }
                return;
            }

            if (currentRows.Count > 250)
            {
                _ = RunLocalFilterDebouncedAsync();
            }
            else
            {
                CancelAndDisposeAsync(ref localFilterCancellation);
                RefreshFileListViewAsync();
            }
        }

        private async Task RunLocalFilterDebouncedAsync()
        {
            CancelAndDisposeAsync(ref localFilterCancellation);
            var cts = new CancellationTokenSource();
            localFilterCancellation = cts;
            var token = cts.Token;
            try
            {
                await Task.Delay(75, token);
                if (token.IsCancellationRequested || GlobalSearchToggle?.IsChecked == true) return;
                RefreshFileListViewAsync();
            }
            catch (OperationCanceledException) { }
        }

        private void UpdateSearchEmptyState(bool visible, string title = null, string subtitle = null, bool isGlobal = false, bool isError = false)
        {
            if (SearchEmptyOverlay == null) return;
            if (!visible)
            {
                SearchEmptyOverlay.Visibility = Visibility.Collapsed;
                return;
            }

            if (SearchEmptyTitle != null)
            {
                SearchEmptyTitle.Text = title ?? (isError ? "Ошибка поиска" : "Ничего не найдено");
            }
            if (SearchEmptySubtitle != null)
            {
                SearchEmptySubtitle.Text = subtitle ?? string.Empty;
            }
            if (SearchEmptyGlobalButton != null)
            {
                SearchEmptyGlobalButton.Visibility = !isGlobal ? Visibility.Visible : Visibility.Collapsed;
            }
            if (SearchEmptyDisableGlobalButton != null)
            {
                SearchEmptyDisableGlobalButton.Visibility = isGlobal ? Visibility.Visible : Visibility.Collapsed;
            }

            var wasHidden = SearchEmptyOverlay.Visibility != Visibility.Visible;
            SearchEmptyOverlay.Visibility = Visibility.Visible;
            if (wasHidden && UiAnimations.ShouldAnimateNavigation)
            {
                UiAnimations.AnimateFadeIn(SearchEmptyOverlay, baseMs: 120.0, startOpacity: 0.25);
            }
        }

        private void ClearSearch_Click(object sender, RoutedEventArgs e)
        {
            if (SearchBox != null) SearchBox.Text = string.Empty;
            UpdateSearchEmptyState(false);
            SearchBox?.Focus();
        }

        private void SearchEmptyTryGlobal_Click(object sender, RoutedEventArgs e)
        {
            if (GlobalSearchToggle == null) return;
            GlobalSearchToggle.IsChecked = true;
        }

        private void SearchEmptyDisableGlobal_Click(object sender, RoutedEventArgs e)
        {
            if (SearchBox != null) SearchBox.Text = string.Empty;
            if (GlobalSearchToggle != null) GlobalSearchToggle.IsChecked = false;
            UpdateSearchEmptyState(false);
            SearchBox?.Focus();
        }

        private void GlobalSearchToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (FileList == null || restoringGlobalSearch) return;
            CancelAndDisposeAsync(ref localFilterCancellation);
            Interlocked.Increment(ref filterVersion);
            if (GlobalSearchToggle?.IsChecked == true)
            {
                ShowGlobalSearchRoot();
                if (string.IsNullOrWhiteSpace(SearchBox?.Text))
                {
                    if (!string.IsNullOrEmpty(globalSearchQuery)) RestoreGlobalSearch();
                    else DisplayGlobalSearch();
                    SearchBox?.Focus();
                }
                else if (string.Equals(SearchBox.Text.Trim(), globalSearchQuery, StringComparison.Ordinal))
                {
                    DisplayGlobalSearch();
                }
                else _ = RunGlobalSearchDebouncedAsync(immediate: true);
            }
            else
            {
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
        }

        private void ShowGlobalSearchRoot()
        {
            if (globalSearchRoot == null)
            {
                var node = new RpfNode { Name = "Глобальный поиск", Type = "search", IsLoaded = true };
                var drawing = new GeometryDrawing(null, new Pen(Brushes.DodgerBlue, 1.65),
                    Geometry.Parse("M 8,4.5 A 3.5,3.5 0 1 1 1,4.5 A 3.5,3.5 0 1 1 8,4.5 M 7,7 L 11,11"));
                var icon = new DrawingImage(drawing);
                icon.Freeze();
                globalSearchRoot = new ExplorerTreeNode(node, node.Name, icon, null);
            }

            if (!treeRoots.Contains(globalSearchRoot))
            {
                var gta = treeRoots.FirstOrDefault(item => ReferenceEquals(item.Node, gtaRootNode));
                treeRoots.Insert(gta != null ? treeRoots.IndexOf(gta) + 1 : 0, globalSearchRoot);
            }

            RestoreTreeVisualSelection(selectedTreeNode, globalSearchRoot);
            FolderTitle.Text = globalSearchRoot.DisplayName;
            BreadcrumbText.Text = globalSearchRoot.DisplayName;
            RebuildBreadcrumb(globalSearchRoot.Node);
        }

        private void RestoreGlobalSearch()
        {
            restoringGlobalSearch = true;
            try
            {
                GlobalSearchToggle.IsChecked = true;
                SearchBox.Text = globalSearchQuery;
            }
            finally { restoringGlobalSearch = false; }
            CancelAndDisposeAsync(ref localFilterCancellation);
            Interlocked.Increment(ref filterVersion);
            ShowGlobalSearchRoot();
            DisplayGlobalSearch();
        }

        private void LeaveGlobalSearch()
        {
            if (GlobalSearchToggle?.IsChecked == true) GlobalSearchToggle.IsChecked = false;
        }

        private void CloseGlobalSearchRoot()
        {
            LeaveGlobalSearch();
            ResetGlobalSearch();
            treeRoots.Remove(globalSearchRoot);
            globalSearchRoot = null;
            RebuildRootTabs();
        }

        private void ResetGlobalSearch()
        {
            Interlocked.Increment(ref globalSearchVersion);
            CancelAndDisposeAsync(ref globalSearchCancellation);
            globalSearchQuery = string.Empty;
            globalSearchStatus = string.Empty;
            globalSearchRunning = false;
            globalSearchRows.Clear();
        }

        private void BindGlobalSearchRows()
        {
            var direction = activeSortDirection;
            var property = activeSortProperty;
            var group = settings.GroupFileCategories && property == nameof(FileRow.Name) && !globalSearchRunning && globalSearchRows.Count <= 2000;
            var view = new ListCollectionView(globalSearchRows)
            {
                CustomSort = Comparer<FileRow>.Create((left, right) => CompareFileRows(left, right, property, direction, group))
            };
            if (group) view.GroupDescriptions.Add(FileRowCategoryGroupDescription.Instance);
            var selection = FileList.SelectedItem;
            FileList.ItemsSource = view;
            if (selection != null && view.Contains(selection)) FileList.SelectedItem = selection;
            MeasureFileListColumns();
        }

        private void UpdateGlobalSearchCounts()
        {
            var folders = globalSearchRows.Count(row => row.IsContainer && !row.IsArchive);
            FolderCountText.Text = folders.ToString();
            FileCountText.Text = (globalSearchRows.Count - folders).ToString();
            ItemCountText.Text = globalSearchRows.Count + " объектов";
        }

        private void DisplayGlobalSearch()
        {
            if (!showingGlobalSearch) return;
            BindGlobalSearchRows();
            UpdateGlobalSearchCounts();
            StatusText.Text = string.IsNullOrEmpty(globalSearchStatus) ? "Введите запрос для глобального поиска" : globalSearchStatus;
            if (NavProgressBar != null) NavProgressBar.Visibility = globalSearchRunning ? Visibility.Visible : Visibility.Collapsed;
            UpdateSearchEmptyState(!globalSearchRunning && globalSearchQuery.Length > 0 && globalSearchRows.Count == 0,
                subtitle: globalSearchStatus, isGlobal: true);
        }

        private void SearchBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && SearchHistoryPopup?.IsOpen == true)
            {
                SearchHistoryPopup.IsOpen = false;
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape && !string.IsNullOrEmpty(SearchBox?.Text))
            {
                SearchBox.Text = string.Empty;
                e.Handled = true;
                return;
            }
            if (e.Key != Key.Enter) return;
            if (SearchHistoryPopup != null) SearchHistoryPopup.IsOpen = false;
            RememberSearch();
            if (GlobalSearchToggle?.IsChecked == true) _ = RunGlobalSearchDebouncedAsync(immediate: true);
            else OpenRecursiveSearch(false);
            e.Handled = true;
        }

        private List<string> CollectGlobalSearchRoots()
        {
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(currentArchivePath)) candidates.Add(currentArchivePath);
            if (!string.IsNullOrWhiteSpace(currentNode?.SourcePath)) candidates.Add(currentNode.SourcePath);
            foreach (var item in treeRoots)
            {
                var node = item?.Node;
                if (node == null) continue;
                var rootPath = rootArchivePaths.TryGetValue(node, out var archive) && !string.IsNullOrWhiteSpace(archive)
                    ? archive
                    : node.SourcePath;
                if (!string.IsNullOrWhiteSpace(rootPath)) candidates.Add(rootPath);
            }
            if (!string.IsNullOrWhiteSpace(gtaRootPath)) candidates.Add(gtaRootPath);
            foreach (var fav in (settings.Favorites ?? new List<string>()))
            {
                if (!string.IsNullOrWhiteSpace(fav)) candidates.Add(fav);
            }
            return candidates
                .Where(p => File.Exists(p) || Directory.Exists(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private async Task RunGlobalSearchDebouncedAsync(bool immediate)
        {
            const int maxInlineGlobalResults = 5000;
            var version = Interlocked.Increment(ref globalSearchVersion);
            CancelAndDisposeAsync(ref globalSearchCancellation);
            var cts = new CancellationTokenSource();
            globalSearchCancellation = cts;
            var token = cts.Token;
            var query = (SearchBox?.Text ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(query)) return;
            globalSearchQuery = query;
            globalSearchRows.Clear();
            globalSearchRunning = true;
            globalSearchStatus = $"Глобальный поиск «{query}»…";
            DisplayGlobalSearch();
            var watch = Stopwatch.StartNew();

            try
            {
                if (!immediate) await Task.Delay(250, token);
                if (version != Volatile.Read(ref globalSearchVersion) || token.IsCancellationRequested) return;

                var roots = CollectGlobalSearchRoots();
                void SetStatus(string status)
                {
                    globalSearchStatus = status;
                    if (showingGlobalSearch) StatusText.Text = status;
                }

                globalSearchRunning = roots.Count > 0;
                SetStatus(globalSearchRunning
                    ? $"Глобальный поиск «{query}» по {roots.Count} корням…"
                    : "Откройте или закрепите папку или RPF для глобального поиска.");
                if (showingGlobalSearch) RebuildRootTabs();
                DisplayGlobalSearch();
                if (roots.Count == 0) return;

                var totalFound = 0;
                long lastStatusTick = 0;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var uiGate = new object();
                var pendingUiRows = new List<FileRow>(256);
                var uiFlushScheduled = 0;

                void FlushRows()
                {
                    List<FileRow> slice;
                    lock (uiGate)
                    {
                        if (pendingUiRows.Count == 0) return;
                        slice = new List<FileRow>(pendingUiRows);
                        pendingUiRows.Clear();
                    }
                    globalSearchRows.AddRange(slice);
                    if (showingGlobalSearch) UpdateGlobalSearchCounts();
                }

                void ScheduleUiFlush()
                {
                    if (Interlocked.CompareExchange(ref uiFlushScheduled, 1, 0) != 0) return;
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(120).ConfigureAwait(false);
                        await Dispatcher.InvokeAsync(() =>
                        {
                            Volatile.Write(ref uiFlushScheduled, 0);
                            if (version == Volatile.Read(ref globalSearchVersion) && !token.IsCancellationRequested)
                                FlushRows();
                        }, DispatcherPriority.Background);
                    });
                }

                for (var i = 0; i < roots.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var remaining = maxInlineGlobalResults - Volatile.Read(ref totalFound);
                    if (remaining <= 0) break;

                    var rootIndex = i;
                    var rootPath = roots[i];
                    await SearchWindow.SearchGlobalRootAsync(
                        backend,
                        rootPath,
                        query,
                        settings.SearchExcludedPaths,
                        progress =>
                        {
                            if (version != Volatile.Read(ref globalSearchVersion) || token.IsCancellationRequested) return;
                            var now = Environment.TickCount64;
                            var prev = Interlocked.Read(ref lastStatusTick);
                            if (now - prev < 120) return;
                            if (Interlocked.CompareExchange(ref lastStatusTick, now, prev) != prev) return;
                            Dispatcher.BeginInvoke((Action)(() =>
                            {
                                if (version != Volatile.Read(ref globalSearchVersion) || token.IsCancellationRequested) return;
                                if (showingGlobalSearch) StatusText.Text = $"Глобальный поиск «{query}»: найдено {Volatile.Read(ref totalFound)} · корень {rootIndex + 1}/{roots.Count} · {progress}";
                            }), DispatcherPriority.Background);
                        },
                        batch =>
                        {
                            if (version != Volatile.Read(ref globalSearchVersion) || token.IsCancellationRequested || batch.Count == 0) return;
                            var rows = new List<FileRow>(batch.Count);
                            lock (uiGate)
                            {
                                for (var idx = 0; idx < batch.Count; idx++)
                                {
                                    if (totalFound + rows.Count >= maxInlineGlobalResults) break;
                                    var res = batch[idx];
                                    var identity = (res.Archive ?? string.Empty) + "\0" + (res.Path ?? string.Empty);
                                    if (!seen.Add(identity)) continue;
                                    var row = FileRow.FromSearchResult(res, settings.ShowThumbnails);
                                    rows.Add(row);
                                }
                                if (rows.Count > 0)
                                {
                                    totalFound += rows.Count;
                                    pendingUiRows.AddRange(rows);
                                }
                            }
                            if (rows.Count == 0) return;
                            ScheduleUiFlush();
                        },
                        token,
                        maxResults: remaining);
                }

                await Dispatcher.InvokeAsync(() =>
                {
                    if (version != Volatile.Read(ref globalSearchVersion) || token.IsCancellationRequested) return;
                    FlushRows();
                    globalSearchRunning = false;
                    CaptureSearch(query, true, globalSearchRows);
                    SetStatus((globalSearchRows.Count == 0
                        ? $"По запросу «{query}» ничего не найдено"
                        : $"«{query}» · {globalSearchRows.Count:N0} совпадений" +
                            (globalSearchRows.Count >= maxInlineGlobalResults ? " · уточните запрос" : string.Empty)) +
                        " · " + TimeLabel(watch.Elapsed));
                    DisplayGlobalSearch();
                }, DispatcherPriority.Background);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (version != Volatile.Read(ref globalSearchVersion)) return;
                globalSearchRunning = false;
                globalSearchStatus = "Ошибка глобального поиска: " + ex.Message;
                DisplayGlobalSearch();
            }
        }

        private void OpenRecursiveSearch(bool allGta)
        {
            var roots = treeRoots.Select(item => item.Node).Where(node => node != null)
                .Select(node => rootArchivePaths.TryGetValue(node, out var archive) && !string.IsNullOrWhiteSpace(archive) ? archive : node.SourcePath)
                .Where(path => File.Exists(path) || Directory.Exists(path)).ToList();
            if (allGta)
            {
                if (string.IsNullOrWhiteSpace(gtaRootPath) || !Directory.Exists(gtaRootPath))
                {
                    StatusText.Text = "Каталог GTA V не найден. Сначала выберите его в меню дерева.";
                    return;
                }
                roots = new List<string> { gtaRootPath }.Concat(roots).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }
            var currentRoot = allGta ? gtaRootPath : (!string.IsNullOrEmpty(currentArchivePath) ? currentArchivePath : GetRoot(currentNode)?.SourcePath);
            if (roots.Count == 0 || string.IsNullOrEmpty(currentRoot)) { StatusText.Text = "Нет доступного корня для поиска"; return; }
            new SearchWindow(backend, roots, currentRoot, SearchBox.Text, settings, OpenSearchResultAsync,
                allGta, allGta ? "Вся GTA V + открытые корни" : "Все открытые корни") { Owner = this }.Show();
        }

        private async Task OpenSearchResultAsync(RpfSearchResult result)
        {
            if (result == null) return;
            if (string.Equals(result.Type, "physical", StringComparison.OrdinalIgnoreCase))
            {
                var parentPath = Directory.Exists(result.Path) ? result.Path : Path.GetDirectoryName(result.Path);
                var root = treeRoots.Select(item => item.Node)
                    .Where(node => node?.IsPhysicalDirectory == true &&
                        (string.Equals(result.Path, node.SourcePath, StringComparison.OrdinalIgnoreCase) ||
                         result.Path.StartsWith(node.SourcePath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                    .OrderByDescending(node => node.SourcePath.Length).FirstOrDefault();
                if (root == null) await OpenPhysicalFolderAsync(parentPath);
                else
                {
                    ActivateRoot(root); currentArchivePath = null; SelectTreeNodeVisual(root);
                    await NavigateToPathAsync(parentPath, true);
                }
                SelectSearchResultRow(result);
                return;
            }

            var archiveRoot = rootArchivePaths.FirstOrDefault(pair => string.Equals(pair.Value, result.Archive, StringComparison.OrdinalIgnoreCase)).Key;
            if (archiveRoot == null) await OpenArchiveAsync(result.Archive);
            else
            {
                ActivateRoot(archiveRoot); currentArchivePath = result.Archive; SelectTreeNodeVisual(archiveRoot);
            }
            var targetPath = IsSearchResultDirectory(result.Type)
                ? result.Path : result.Path.Substring(0, Math.Max(0, result.Path.LastIndexOf('\\')));
            if (!string.IsNullOrWhiteSpace(targetPath)) await NavigateToPathAsync(targetPath, true);
            SelectSearchResultRow(result);
        }

        private static bool IsSearchResultDirectory(string type) =>
            string.Equals(type, "directory", StringComparison.OrdinalIgnoreCase) || string.Equals(type, "dir", StringComparison.OrdinalIgnoreCase);

        private void SelectSearchResultRow(RpfSearchResult result)
        {
            var row = currentRows.FirstOrDefault(value => string.Equals(value.Path, result.Path, StringComparison.OrdinalIgnoreCase) ||
                value.Node?.IsPhysicalFile == true && string.Equals(value.Node.SourcePath, result.Path, StringComparison.OrdinalIgnoreCase));
            if (row != null) { FileList.SelectedItem = row; FileList.ScrollIntoView(row); FileList.Focus(); }
        }

        private void FileListHeader_Click(object sender, RoutedEventArgs e)
        {
            if (!(e.OriginalSource is GridViewColumnHeader header) || !(header.Tag is string property)) return;
            if (string.Equals(activeSortProperty, property, StringComparison.Ordinal))
                activeSortDirection = activeSortDirection == ListSortDirection.Ascending ? ListSortDirection.Descending : ListSortDirection.Ascending;
            else
            {
                activeSortProperty = property;
                activeSortDirection = property == nameof(FileRow.SizeBytes) || property == nameof(FileRow.ModifiedTicks)
                    ? ListSortDirection.Descending
                    : ListSortDirection.Ascending;
            }
            UpdateSortHeaderIndicators();
            var label = property switch
            {
                nameof(FileRow.Type) => "ТИП",
                nameof(FileRow.SizeBytes) => "РАЗМЕР",
                nameof(FileRow.Path) => "ПУТЬ",
                nameof(FileRow.ExtensionLabel) => "РАСШИРЕНИЕ",
                nameof(FileRow.Attributes) => "АТРИБУТЫ",
                nameof(FileRow.ModifiedTicks) => "ИЗМЕНЁН",
                _ => "ИМЯ"
            };
            RefreshFileListViewAsync("Сортировка: " + label + (activeSortDirection == ListSortDirection.Ascending ? " ↑" : " ↓"));
        }

        private void ColumnHeaderContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            if (FileGridView == null || !(sender is ContextMenu menu)) return;
            InitializeColumnCatalog();
            foreach (var item in menu.Items.OfType<MenuItem>())
            {
                if (!(item.Tag is string tag)) continue;
                if (string.Equals(tag, "GroupByCategory", StringComparison.Ordinal))
                {
                    item.IsChecked = settings.GroupFileCategories;
                    continue;
                }
                var match = columnCatalog.FirstOrDefault(c => string.Equals(c.Key, tag, StringComparison.OrdinalIgnoreCase));
                if (match.Column != null)
                {
                    item.IsChecked = FileGridView.Columns.Contains(match.Column);
                }
            }
        }

        private void ToggleColumnVisibility_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is MenuItem item) || !(item.Tag is string key)) return;
            if (string.Equals(key, "Name", StringComparison.OrdinalIgnoreCase)) return;

            SaveVisibleColumnsToSettings();
            var list = settings.VisibleColumns ?? new List<string>(DefaultVisibleColumnKeys);
            if (list.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                list.RemoveAll(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                list.Add(key);
            }
            settings.VisibleColumns = list;
            ApplyVisibleColumnsFromSettings();
            SaveVisibleColumnsToSettings();
            try { settings.Save(); } catch { }
            StatusText.Text = "Обновлён набор колонок";
        }

        private void AutoFitColumns_Click(object sender, RoutedEventArgs e)
        {
            MeasureFileListColumns();
            StatusText.Text = "Ширины колонок подобраны по содержимому";
        }

        private void ShowAllColumns_Click(object sender, RoutedEventArgs e)
        {
            InitializeColumnCatalog();
            settings.VisibleColumns = columnCatalog.Select(c => c.Key).ToList();
            ApplyVisibleColumnsFromSettings();
            SaveVisibleColumnsToSettings();
            try { settings.Save(); } catch { }
            StatusText.Text = "Показаны все колонки";
        }

        private void ResetColumns_Click(object sender, RoutedEventArgs e)
        {
            InitializeColumnCatalog();
            settings.VisibleColumns = new List<string>(DefaultVisibleColumnKeys);
            ApplyVisibleColumnsFromSettings();
            SaveVisibleColumnsToSettings();
            try { settings.Save(); } catch { }
            StatusText.Text = "Колонки сброшены по умолчанию";
        }

        private void ToggleGroupCategories_Click(object sender, RoutedEventArgs e)
        {
            settings.GroupFileCategories = !settings.GroupFileCategories;
            try { settings.Save(); } catch { }
            RefreshFileListViewAsync(settings.GroupFileCategories ? "Группировка включена" : "Группировка выключена");
        }

        private void SortAscending_Click(object sender, RoutedEventArgs e)
        {
            activeSortDirection = ListSortDirection.Ascending;
            UpdateSortHeaderIndicators();
            RefreshFileListViewAsync("Сортировка по возрастанию ↑");
        }

        private void SortDescending_Click(object sender, RoutedEventArgs e)
        {
            activeSortDirection = ListSortDirection.Descending;
            UpdateSortHeaderIndicators();
            RefreshFileListViewAsync("Сортировка по убыванию ↓");
        }

        private void UpdateSortHeaderIndicators()
        {
            var ascGeometry = Geometry.Parse("M 0.5,4.5 L 4.5,0.5 L 8.5,4.5");
            var descGeometry = Geometry.Parse("M 0.5,0.5 L 4.5,4.5 L 8.5,0.5");
            var targetGeometry = activeSortDirection == ListSortDirection.Ascending ? ascGeometry : descGeometry;

            void ApplyArrow(System.Windows.Shapes.Path arrow, string prop)
            {
                if (arrow == null) return;
                if (string.Equals(activeSortProperty, prop, StringComparison.Ordinal))
                {
                    arrow.Data = targetGeometry;
                    arrow.Visibility = Visibility.Visible;
                }
                else
                {
                    arrow.Visibility = Visibility.Collapsed;
                }
            }

            ApplyArrow(NameSortArrow, nameof(FileRow.Name));
            ApplyArrow(TypeSortArrow, nameof(FileRow.Type));
            ApplyArrow(SizeSortArrow, nameof(FileRow.SizeBytes));
            ApplyArrow(PathSortArrow, nameof(FileRow.Path));
            ApplyArrow(ExtensionSortArrow, nameof(FileRow.ExtensionLabel));
            ApplyArrow(AttributesSortArrow, nameof(FileRow.Attributes));
            ApplyArrow(ModifiedSortArrow, nameof(FileRow.ModifiedTicks));
        }

        private void GroupHeader_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (WpfTreeHelper.FindParent<System.Windows.Controls.Primitives.ToggleButton>(e.OriginalSource as DependencyObject) != null)
            {
                return;
            }
            if (!(sender is FrameworkElement header)) return;
            var expander = WpfTreeHelper.FindParent<Expander>(header);
            if (expander != null)
            {
                expander.IsExpanded = !expander.IsExpanded;
                e.Handled = true;
            }
        }

        private static (Border Header, Expander Expander, CollectionViewGroup Group) ResolveGroupContext(object sender)
        {
            var menu = sender as ContextMenu ?? WpfTreeHelper.FindParent<ContextMenu>(sender as DependencyObject);
            if (menu?.PlacementTarget is Border header)
            {
                var expander = WpfTreeHelper.FindParent<Expander>(header);
                var group = header.Tag as CollectionViewGroup ?? expander?.DataContext as CollectionViewGroup;
                return (header, expander, group);
            }
            return (null, null, null);
        }

        private void GroupContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            var (_, expander, _) = ResolveGroupContext(sender);
            if (sender is ContextMenu menu && menu.Items.Count > 0 && menu.Items[0] is MenuItem toggleItem && expander != null)
            {
                toggleItem.Header = expander.IsExpanded ? "Свернуть группу" : "Развернуть группу";
            }
        }

        private void GroupToggleExpand_Click(object sender, RoutedEventArgs e)
        {
            var (_, expander, _) = ResolveGroupContext(sender);
            if (expander != null) expander.IsExpanded = !expander.IsExpanded;
        }

        private void GroupExpandAll_Click(object sender, RoutedEventArgs e)
        {
            SetAllGroupsExpanded(true);
        }

        private void GroupCollapseAll_Click(object sender, RoutedEventArgs e)
        {
            SetAllGroupsExpanded(false);
        }

        private void SetAllGroupsExpanded(bool expanded)
        {
            foreach (var expander in FindVisualChildren<Expander>(FileList))
            {
                expander.IsExpanded = expanded;
            }
        }

        private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
        {
            if (root == null) yield break;
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T match) yield return match;
                foreach (var nested in FindVisualChildren<T>(child)) yield return nested;
            }
        }

        private void GroupSelectAll_Click(object sender, RoutedEventArgs e)
        {
            var (_, _, group) = ResolveGroupContext(sender);
            if (group == null) return;
            FileList.SelectedItems.Clear();
            foreach (var item in group.Items) FileList.SelectedItems.Add(item);
            FileList.Focus();
            StatusText.Text = $"{group.Name}: выбрано {group.ItemCount}";
        }

        private void GroupExtract_Click(object sender, RoutedEventArgs e)
        {
            GroupSelectAll_Click(sender, e);
            if (FileList.SelectedItems.Count > 0)
            {
                ExtractSelected_Click(sender, e);
            }
        }

        private void StartFolderSizeCalculation(IEnumerable<FileRow> rows)
        {
            CancelAndDisposeAsync(ref folderSizeCancellation);
            folderSizeCancellation = new CancellationTokenSource();
            var token = folderSizeCancellation.Token;
            var folders = rows.Where(row => row.Node?.IsPhysicalDirectory == true).ToList();
            if (folders.Count == 0) return;
            _ = Task.Run(() =>
            {
                const int batchSize = 16;
                var batch = new List<(FileRow Row, long Size, bool Truncated)>(batchSize);
                var flushWatch = Stopwatch.StartNew();

                void FlushBatch()
                {
                    if (batch.Count == 0 || token.IsCancellationRequested) return;
                    var snapshot = batch.ToArray();
                    batch.Clear();
                    flushWatch.Restart();
                    Dispatcher.BeginInvoke((Action)(() =>
                    {
                        if (token.IsCancellationRequested) return;
                        for (var i = 0; i < snapshot.Length; i++)
                        {
                            snapshot[i].Row.SetFolderSize(snapshot[i].Size, snapshot[i].Truncated);
                        }
                        FolderSizeBatchApplied?.Invoke(snapshot.Length);
                    }), DispatcherPriority.Background);
                }

                foreach (var row in folders)
                {
                    token.ThrowIfCancellationRequested();
                    var folderPath = row.Node.SourcePath;
                    var stampTicks = Directory.Exists(folderPath) ? Directory.GetLastWriteTimeUtc(folderPath).Ticks : 0L;
                    if (PhysicalFolderSizeCache.TryGetValue(folderPath, out var cached) && cached.StampTicks == stampTicks)
                    {
                        batch.Add((row, cached.Size, cached.Truncated));
                    }
                    else
                    {
                        var (size, truncated) = CalculatePhysicalDirectorySizeBudgeted(folderPath, token);
                        if (PhysicalFolderSizeCache.Count > 2048) PhysicalFolderSizeCache.Clear();
                        PhysicalFolderSizeCache[folderPath] = (size, truncated, stampTicks);
                        batch.Add((row, size, truncated));
                    }
                    if (batch.Count >= batchSize || flushWatch.ElapsedMilliseconds >= 100)
                    {
                        FlushBatch();
                    }
                }

                FlushBatch();
            }, token).ContinueWith(task =>
            {
                if (task.IsFaulted && !(task.Exception?.GetBaseException() is OperationCanceledException))
                    AppLog.Write("FOLDER SIZE FAIL: " + task.Exception?.GetBaseException());
            }, TaskScheduler.Default);
        }

        private static (long Size, bool Truncated) CalculatePhysicalDirectorySizeBudgeted(string root, CancellationToken token)
        {
            const long maxEntryBudget = 500_000;
            const long timeBudgetMs = 3500;
            if (RpfNativeBridge.TryMeasureDirectory(
                root,
                maxEntries: (ulong)maxEntryBudget,
                timeBudgetMs: (ulong)timeBudgetMs,
                skipReparse: true,
                token,
                out var nativeBytes,
                out _,
                out _,
                out _,
                out var truncated))
            {
                return (nativeBytes, truncated);
            }

            long total = 0;
            long entries = 0;
            var sw = Stopwatch.StartNew();
            var pending = new Stack<string>();
            pending.Push(root);
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };

            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                if (entries >= maxEntryBudget || sw.ElapsedMilliseconds >= timeBudgetMs)
                    return (total, true);

                var directory = pending.Pop();
                try
                {
                    var dirInfo = new DirectoryInfo(directory);
                    foreach (var entry in dirInfo.EnumerateFileSystemInfos("*", options))
                    {
                        token.ThrowIfCancellationRequested();
                        entries++;
                        if (entry is FileInfo file)
                        {
                            total += file.Length;
                        }
                        else if (entry is DirectoryInfo childDir)
                        {
                            pending.Push(childDir.FullName);
                        }
                        if (entries >= maxEntryBudget || sw.ElapsedMilliseconds >= timeBudgetMs)
                            return (total, true);
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return (total, false);
        }

        private void FileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ArchiveInfoButton != null)
                ArchiveInfoButton.ToolTip = FileList.SelectedItems.Count == 1 && FileList.SelectedItem is FileRow { IsContainer: false, IsArchive: false }
                    ? "Информация о файле" : "Информация об архиве";
            if (!(FileList.SelectedItem is FileRow file))
            {
                ClearInspectorPreview();
                return;
            }
            DetailsName.Text = file.Name;
            DetailsPath.Text = file.Path;
            DetailsType.Text = file.Type;
            DetailsSize.Text = file.Size;
            PreviewIcon.Text = file.IsContainer ? "DIR" : file.ExtensionLabel;
            StatusText.Text = file.Path;
            if (settings.ShowInspector) UpdateInspectorPreview(file);
            else ClearInspectorPreview();
        }

        private void ClearInspectorPreview()
        {
            Interlocked.Increment(ref inspectorPreviewVersion);
            CancelAndDisposeAsync(ref inspectorPreviewCancellation);
            if (InspectorPreviewImage != null) InspectorPreviewImage.Source = null;
            if (InspectorPreviewMeta != null) InspectorPreviewMeta.Text = string.Empty;
            if (InspectorPreviewCard != null) InspectorPreviewCard.Visibility = Visibility.Collapsed;
        }

        private async void UpdateInspectorPreview(FileRow file)
        {
            if (file == null || file.IsContainer || InspectorPreviewCard == null || !IsInspectorPreviewSupported(file.Name))
            {
                ClearInspectorPreview();
                return;
            }

            var version = Interlocked.Increment(ref inspectorPreviewVersion);
            CancelAndDisposeAsync(ref inspectorPreviewCancellation);
            var cts = new CancellationTokenSource();
            inspectorPreviewCancellation = cts;
            var token = cts.Token;

            InspectorPreviewCard.Visibility = Visibility.Visible;
            InspectorPreviewImage.Source = null;
            InspectorPreviewMeta.Text = "Загрузка предпросмотра…";

            var isPhysical = file.Node?.IsPhysicalFile == true;
            var physicalSource = file.Node?.SourcePath;
            var archivePath = isPhysical ? null : currentArchivePath;
            var entryPath = file.Path;
            var displayName = file.Name;

            try
            {
                var result = await LoadInspectorPreviewDataAsync(isPhysical, physicalSource, archivePath, entryPath, displayName, token);
                if (token.IsCancellationRequested || version != Interlocked.Read(ref inspectorPreviewVersion)) return;

                if (result.Image == null)
                {
                    InspectorPreviewImage.Source = null;
                    InspectorPreviewMeta.Text = string.IsNullOrWhiteSpace(result.Meta) ? "Предпросмотр недоступен" : result.Meta;
                    return;
                }

                InspectorPreviewImage.Source = result.Image;
                InspectorPreviewMeta.Text = result.Meta ?? string.Empty;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (version != Interlocked.Read(ref inspectorPreviewVersion)) return;
                InspectorPreviewImage.Source = null;
                InspectorPreviewMeta.Text = "Ошибка предпросмотра: " + ex.Message;
            }
        }

        private async Task<(ImageSource Image, string Meta)> LoadInspectorPreviewDataAsync(
            bool isPhysical,
            string physicalSource,
            string archivePath,
            string entryPath,
            string displayName,
            CancellationToken cancellationToken)
        {
            var sourcePath = isPhysical ? physicalSource : null;
            string tempDir = null;
            try
            {
                if (string.IsNullOrWhiteSpace(sourcePath))
                {
                    if (string.IsNullOrWhiteSpace(archivePath) || string.IsNullOrWhiteSpace(entryPath)) return (null, "Источник недоступен");
                    tempDir = Path.Combine(Path.GetTempPath(), "RpfExplorerWpf", "InspectorPreview", Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(tempDir);
                    sourcePath = await backend.ExtractForPreviewAsync(archivePath, entryPath, tempDir, cancellationToken);
                }

                if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath)) return (null, "Файл не найден");

                return await Task.Run(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return DecodeInspectorPreview(sourcePath, displayName);
                }, cancellationToken);
            }
            finally
            {
                if (!string.IsNullOrEmpty(tempDir))
                {
                    try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
                }
            }
        }

        private static (ImageSource Image, string Meta) DecodeInspectorPreview(string filePath, string displayName)
        {
            var ext = Path.GetExtension(displayName ?? filePath).ToLowerInvariant();
            if (ext == ".ytd")
            {
                var ytd = YtdTextureDecoder.LoadYtd(filePath);
                var textures = YtdTextureDecoder.GetTextures(ytd);
                var texture = YtdTextureDecoder.SelectBestThumbnailTexture(ytd) ?? textures.FirstOrDefault();
                if (texture == null) return (null, $"YTD пуст · {textures.Count} текстур");
                var bitmap = YtdTextureDecoder.DecodeThumbnailBitmap(texture, 192, padToSquare: false, out var usedMip);
                var countSuffix = textures.Count > 1 ? $" (+{textures.Count - 1})" : string.Empty;
                var meta = $"{texture.Name}{countSuffix} · {texture.Width}×{texture.Height} · {texture.Format} · mip {usedMip}/{Math.Max(1, (int)texture.Levels)}";
                return (bitmap, meta);
            }

            if (ext == ".dds")
            {
                var texture = CodeWalker.Utils.DDSIO.GetTexture(File.ReadAllBytes(filePath));
                if (texture == null) return (null, "Не удалось декодировать DDS");
                var bitmap = YtdTextureDecoder.DecodeThumbnailBitmap(texture, 192, padToSquare: false, out var usedMip);
                var meta = $"DDS · {texture.Width}×{texture.Height} · {texture.Format} · mip {usedMip}/{Math.Max(1, (int)texture.Levels)}";
                return (bitmap, meta);
            }

            if (ext == ".webp")
            {
                var (pixels, width, height) = CodeWalker.ModernImaging.RasterImage.ReadBgra(filePath);
                var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
                source.Freeze();
                return (source, $"WEBP · {width}×{height}");
            }

            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            var frame = decoder.Frames[0];
            var origW = frame.PixelWidth;
            var origH = frame.PixelHeight;
            stream.Position = 0;

            var preview = new BitmapImage();
            preview.BeginInit();
            preview.CacheOption = BitmapCacheOption.OnLoad;
            preview.StreamSource = stream;
            if (origW > 192) preview.DecodePixelWidth = 192;
            preview.EndInit();
            preview.Freeze();
            return (preview, $"{ext.TrimStart('.').ToUpperInvariant()} · {origW}×{origH}");
        }

        private static bool IsInspectorPreviewSupported(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            return name.EndsWith(".ytd", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)
                || IsImageExtension(name);
        }

        private async void FileList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (activeInlineRenameRow != null || WpfTreeHelper.FindParent<TextBox>(e.OriginalSource as DependencyObject) != null)
            {
                return;
            }
            fileDragArmed = false;
            await OpenSelectedRowAsync();
        }

        private async void OpenSelected_Click(object sender, RoutedEventArgs e)
        {
            await OpenSelectedRowAsync();
        }

        private async Task OpenSelectedRowAsync()
        {
            if (!(FileList.SelectedItem is FileRow row)) return;
            RememberLocation(ToRecentResult(row));
            if (row.GlobalSearchResult != null)
            {
                await OpenGlobalSearchRowAsync(row.GlobalSearchResult);
                return;
            }
            if (row.IsContainer) OpenSelectedContainer();
            else if (row.Node?.IsPhysicalFile == true) await OpenPathAsync(row.Node.SourcePath);
            else await PreviewSelectedAsync();
        }

        private async Task OpenGlobalSearchRowAsync(RpfSearchResult result)
        {
            if (result == null) return;
            if (string.Equals(result.Type, "physical", StringComparison.OrdinalIgnoreCase))
            {
                if (Directory.Exists(result.Path) || result.Path.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))
                {
                    if (GlobalSearchToggle != null) GlobalSearchToggle.IsChecked = false;
                    await OpenPathAsync(result.Path);
                }
                else if (File.Exists(result.Path))
                {
                    OpenPhysicalFile(result.Path);
                }
                return;
            }
            if (IsSearchResultDirectory(result.Type) ||
                (result.Name ?? string.Empty).EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))
            {
                if (GlobalSearchToggle != null) GlobalSearchToggle.IsChecked = false;
                await OpenSearchResultAsync(result);
                return;
            }
            if (!string.IsNullOrWhiteSpace(result.Archive) && File.Exists(result.Archive))
            {
                await PreviewArchiveEntryAsync(result.Archive, result.Path, result.Name, true);
            }
        }

        private Task PreviewSelectedAsync()
        {
            if (string.IsNullOrEmpty(currentArchivePath) || !(FileList.SelectedItem is FileRow row) || row.Node == null || row.IsContainer)
            {
                StatusText.Text = "Выберите файл для просмотра";
                return Task.CompletedTask;
            }
            return PreviewArchiveEntryAsync(currentArchivePath, row.Path, row.Name, true);
        }

        private async Task PreviewArchiveEntryAsync(string archivePath, string entryPath, string fileName, bool resolveYddCompanion)
        {
            if (string.IsNullOrEmpty(archivePath) || string.IsNullOrEmpty(entryPath) || string.IsNullOrEmpty(fileName)) return;
            var cacheStamp = File.GetLastWriteTimeUtc(archivePath).Ticks + "|" + archivePath + "|" + entryPath;
            var cacheKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cacheStamp))).Substring(0, 20);
            var previewRoot = Path.Combine(Path.GetTempPath(), "RpfExplorerWpf", "PreviewCache", cacheKey);
            Directory.CreateDirectory(previewRoot);
            var expectedPath = Path.Combine(previewRoot, entryPath.Replace('\\', Path.DirectorySeparatorChar));

            if (IsModelExtension(fileName))
            {
                if (operationRunning && operationIsWrite) { StatusText.Text = "Дождитесь завершения текущей записи"; return; }
                var normalizedEntry = (entryPath ?? string.Empty).Replace('/', '\\');
                var lastSlash = normalizedEntry.LastIndexOf('\\');
                var parentFolder = lastSlash >= 0 ? normalizedEntry.Substring(0, lastSlash) : string.Empty;
                var normalizedParent = (parentFolder ?? string.Empty).Replace('/', '\\').Trim('\\');
                var currentFolderNorm = (currentNode?.Path ?? string.Empty).Replace('/', '\\').Trim('\\');
                List<(string Name, string Path)> sameFolderYtdsSnapshot = null;
                if (resolveYddCompanion &&
                    string.Equals(currentArchivePath, archivePath, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(currentFolderNorm, normalizedParent, StringComparison.OrdinalIgnoreCase) &&
                    GlobalSearchToggle?.IsChecked != true)
                {
                    sameFolderYtdsSnapshot = currentRows
                        .Where(candidate => candidate.Name.EndsWith(".ytd", StringComparison.OrdinalIgnoreCase))
                        .Select(candidate => (candidate.Name, candidate.Path))
                        .ToList();
                }

                var modelViewer = new ModelViewerWindow(
                    expectedPath,
                    fileName,
                    entryPath,
                    null,
                    null,
                    async savedPath =>
                    {
                        if (!RequireEditMode()) return;
                        await RunMutationAsync("Сохранение " + fileName, token => backend.ReplaceAsync(archivePath, entryPath, savedPath, token));
                    },
                    archivePath,
                    async (reportStatus, token) =>
                    {
                        reportStatus?.Invoke("Извлечение " + fileName + "…");
                        var modelPath = File.Exists(expectedPath)
                            ? expectedPath
                            : await VehicleTuningService.ExtractEntryToCacheAsync(archivePath, entryPath, previewRoot, token);
                        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
                        {
                            modelPath = await backend.ExtractForPreviewAsync(archivePath, entryPath, previewRoot, token);
                        }
                        return modelPath;
                    })
                {
                    Owner = this,
                    ReadArchiveModel = token =>
                    {
                        var context = RpfCliContext.FromSettings(settings);
                        if (!RpfNativeBridge.TryExtractEntryBytes(archivePath, entryPath, rawMode: false,
                            context?.GtaPath, context?.IsGen9 == true, out var bytes, out var error, token))
                        {
                            if (!string.IsNullOrWhiteSpace(error)) AppLog.Write("[MODEL_VIEWER] Native extraction: " + error);
                            return null;
                        }

                        token.ThrowIfCancellationRequested();
                        return bytes;
                    },
                    PrepareArchiveTextures = resolveYddCompanion
                        ? token => ExtractCompanionModelTexturesAsync(archivePath, entryPath, fileName, previewRoot, expectedPath, token, sameFolderYtdsSnapshot)
                        : null
                };
                modelViewer.Show();
                StatusText.Text = "Открыт просмотр: " + fileName;
                return;
            }

            if (operationRunning) { StatusText.Text = "Дождитесь завершения текущей операции"; return; }
            CancelCurrentOperation();
            operationCancellation = new CancellationTokenSource();
            BeginOperation(false, "Подготовка просмотра " + fileName + "…");
            try
            {
                var extractedPath = File.Exists(expectedPath)
                    ? expectedPath
                    : await backend.ExtractForPreviewAsync(archivePath, entryPath, previewRoot, operationCancellation.Token);
                var unsupported = WpfFileRouting.IsExplicitlyUnsupported(fileName);
                if (IsImageExtension(fileName))
                {
                    new ImageViewerWindow(extractedPath, fileName) { Owner = this }.Show();
                }
                else if (fileName.EndsWith(".rel", StringComparison.OrdinalIgnoreCase))
                {
                    new RelViewerWindow(extractedPath, fileName, async savedPath =>
                    {
                        if (!RequireEditMode()) return;
                        await RunMutationAsync("Сохранение " + fileName, token => backend.ReplaceAsync(archivePath, entryPath, savedPath, token));
                    }) { Owner = this }.Show();
                }
                else if (fileName.EndsWith(".fxc", StringComparison.OrdinalIgnoreCase))
                {
                    new FxcViewerWindow(extractedPath, fileName, async savedPath =>
                    {
                        if (!RequireEditMode()) return;
                        await RunMutationAsync("Сохранение " + fileName, token => backend.ReplaceAsync(archivePath, entryPath, savedPath, token));
                    }) { Owner = this }.Show();
                }
                else if (fileName.EndsWith(".ywr", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith(".yvr", StringComparison.OrdinalIgnoreCase))
                {
                    new RecordingViewerWindow(extractedPath, fileName, async savedPath =>
                    {
                        if (!RequireEditMode()) return;
                        await RunMutationAsync("Сохранение " + fileName, token => backend.ReplaceAsync(archivePath, entryPath, savedPath, token));
                    }) { Owner = this }.Show();
                }
                else if (IsDistantLightsFile(fileName))
                {
                    new DistantLightsViewerWindow(extractedPath, fileName) { Owner = this }.Show();
                }
                else if (fileName.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase))
                {
                    var targetFolder = Path.GetDirectoryName(entryPath)?.Replace('/', '\\') ?? string.Empty;
                    var importRoot = Path.Combine(previewRoot, "fbx-output");
                    Directory.CreateDirectory(importRoot);
                    new FbxImportWindow(new[] { extractedPath }, async (genName, data) =>
                    {
                        if (!RequireEditMode()) return;
                        var generated = Path.Combine(importRoot, genName);
                        File.WriteAllBytes(generated, data);
                        await RunMutationAsync("Импорт YDR " + genName, token => backend.ImportAsync(archivePath, targetFolder, generated, token));
                    }) { Owner = this }.Show();
                }
                else if (fileName.EndsWith(".ymf", StringComparison.OrdinalIgnoreCase))
                {
                    new PreviewWindow(extractedPath, fileName, editMode ? async savedPath =>
                    {
                        if (!RequireEditMode()) return;
                        await RunMutationAsync("Сохранение " + fileName, token => backend.ReplaceAsync(archivePath, entryPath, savedPath, token));
                    } : null) { Owner = this }.Show();
                }
                else if (IsStructuredExtension(fileName))
                {
                    OpenStructuredViewer(extractedPath, fileName, async builtPath =>
                    {
                        if (!RequireEditMode()) return;
                        await RunMutationAsync("Сохранение " + fileName, token => backend.ReplaceAsync(archivePath, entryPath, builtPath, token));
                    }, archivePath, entryPath);
                }
                else if (unsupported)
                {
                    var rawPath = extractedPath;
                    ShowUnsupportedFormat(rawPath, fileName, () => new PreviewWindow(rawPath, fileName) { Owner = this }.Show());
                }
                else if (fileName.EndsWith(".awc", StringComparison.OrdinalIgnoreCase))
                {
                    new AudioViewerWindow(extractedPath, fileName, async savedPath =>
                    {
                        if (!RequireEditMode()) return;
                        await RunMutationAsync("Сохранение " + fileName, token => backend.ReplaceAsync(archivePath, entryPath, savedPath, token));
                    }) { Owner = this }.Show();
                }
                else if (IsModelExtension(fileName))
                {
                    if (resolveYddCompanion)
                    {
                        await ExtractCompanionModelTexturesAsync(archivePath, entryPath, fileName, previewRoot, extractedPath, operationCancellation.Token);
                    }
                    var shell = new ModelViewerWindow(extractedPath, fileName, entryPath, null, null, async savedPath =>
                    {
                        if (!RequireEditMode()) return;
                        await RunMutationAsync("Сохранение " + fileName, token => backend.ReplaceAsync(archivePath, entryPath, savedPath, token));
                    }, archivePath) { Owner = this };
                    shell.Show();
                }
                else if (fileName.EndsWith(".ytd", StringComparison.OrdinalIgnoreCase))
                {
                    new TextureViewerWindow(extractedPath, fileName, async savedPath =>
                    {
                        if (!RequireEditMode()) return;
                        await RunMutationAsync("Сохранение " + fileName, token => backend.ReplaceAsync(archivePath, entryPath, savedPath, token));
                    }) { Owner = this }.Show();
                }
                else
                {
                    var preview = new PreviewWindow(extractedPath, fileName, editMode ? async savedPath =>
                    {
                        if (!RequireEditMode()) return;
                        await RunMutationAsync("Сохранение " + fileName, token => backend.ReplaceAsync(archivePath, entryPath, savedPath, token));
                    } : null) { Owner = this };
                    preview.Show();
                }
                if (!unsupported || fileName.EndsWith(".ymf", StringComparison.OrdinalIgnoreCase) || IsStructuredExtension(fileName) || fileName.EndsWith(".rel", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith(".fxc", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith(".ywr", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith(".yvr", StringComparison.OrdinalIgnoreCase)) StatusText.Text = "Открыт просмотр: " + fileName;
            }
            catch (Exception ex) { ShowError("Не удалось открыть просмотр", ex); }
            finally { EndOperation(); }
        }

        private async Task ExtractCompanionModelTexturesAsync(
            string archivePath,
            string entryPath,
            string fileName,
            string previewRoot,
            string extractedModelPath,
            CancellationToken cancellationToken,
            List<(string Name, string Path)> precomputedSameFolderYtds = null)
        {
            var archivePrefix = Path.GetFileName(archivePath ?? string.Empty) + "\\";
            string NormalizeArchiveDir(string value)
            {
                var norm = (value ?? string.Empty).Replace('/', '\\').Trim('\\');
                if (!string.IsNullOrEmpty(archivePrefix) && archivePrefix.Length > 1 &&
                    norm.StartsWith(archivePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    norm = norm.Substring(archivePrefix.Length);
                }
                return norm;
            }

            var normalizedEntry = NormalizeArchiveDir(entryPath);
            var lastSlash = normalizedEntry.LastIndexOf('\\');
            var parentFolder = lastSlash >= 0 ? normalizedEntry.Substring(0, lastSlash) : string.Empty;

            var ytdCandidates = new List<(string Name, string Path)>();
            if (precomputedSameFolderYtds != null)
            {
                ytdCandidates.AddRange(precomputedSameFolderYtds);
            }
            else
            {
                try
                {
                    var folder = await backend.BrowseAsync(archivePath, parentFolder, null, cancellationToken);
                    ytdCandidates.AddRange(folder.Files
                        .Where(candidate => candidate.Name.EndsWith(".ytd", StringComparison.OrdinalIgnoreCase))
                        .Select(candidate => (candidate.Name, candidate.Path)));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception browseError)
                {
                    AppLog.Write("COMPANION YTD BROWSE SKIPPED: " + parentFolder + Environment.NewLine + browseError);
                }
            }

            if (ytdCandidates.Count == 0) return;

            var matched = ModelTextureMatcher.FindMatchingYtdNames(fileName, ytdCandidates, candidate => candidate.Name);
            var extractedDir = Path.GetDirectoryName(extractedModelPath) ?? previewRoot;
            foreach (var companion in matched.Take(4))
            {
                var localTexture = Path.Combine(previewRoot, companion.Path.Replace('\\', Path.DirectorySeparatorChar));
                try
                {
                    var actualTexturePath = File.Exists(localTexture)
                        ? localTexture
                        : await backend.ExtractForPreviewAsync(archivePath, companion.Path, previewRoot, cancellationToken);

                    if (!string.IsNullOrWhiteSpace(actualTexturePath) && File.Exists(actualTexturePath) && !string.IsNullOrWhiteSpace(extractedDir))
                    {
                        var siblingTarget = Path.Combine(extractedDir, Path.GetFileName(actualTexturePath));
                        if (!string.Equals(Path.GetFullPath(actualTexturePath), Path.GetFullPath(siblingTarget), StringComparison.OrdinalIgnoreCase) &&
                            !File.Exists(siblingTarget))
                        {
                            Directory.CreateDirectory(extractedDir);
                            File.Copy(actualTexturePath, siblingTarget, overwrite: false);
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception textureError)
                {
                    AppLog.Write("OPTIONAL MODEL TEXTURE SKIPPED: " + companion.Path + Environment.NewLine + textureError);
                }
            }
        }

        private async void OpenSelectedContainer()
        {
            if (!(FileList.SelectedItem is FileRow row) || !row.IsContainer || row.Node == null) return;
            await NavigateToNodeAsync(row.Node, true);
        }

        private void SelectTreeNodeVisual(
            RpfNode node,
            IReadOnlyList<KeyValuePair<ExplorerTreeNode, List<ExplorerTreeNode>>> prebuiltAncestors = null)
        {
            if (node == null || restoringTreeSelection) return;
            if (!settings.HighlightActiveTreePath)
            {
                ClearTreeVisualSelection();
                return;
            }
            EnsureTreeAncestorsVisible(node, prebuiltAncestors);
            if (!treeNodeMap.TryGetValue(node, out var treeNode)) return;
            if (ReferenceEquals(selectedTreeNode, treeNode) && treeNode.IsSelected)
            {
                ScheduleCenterTreeNode(treeNode);
                return;
            }

            restoringTreeSelection = true;
            suppressTreeSelection = true;
            try
            {
                if (selectedTreeNode != null && !ReferenceEquals(selectedTreeNode, treeNode))
                {
                    selectedTreeNode.SetSelectedSilently(false);
                }
                treeNode.SetSelectedSilently(true);
                selectedTreeNode = treeNode;
            }
            finally
            {
                suppressTreeSelection = false;
                restoringTreeSelection = false;
            }
            ScheduleCenterTreeNode(treeNode);
        }

        private void ClearTreeVisualSelection()
        {
            if (restoringTreeSelection) return;
            restoringTreeSelection = true;
            suppressTreeSelection = true;
            try
            {
                if (selectedTreeNode != null)
                {
                    selectedTreeNode.SetSelectedSilently(false);
                    selectedTreeNode = null;
                }
                if (ArchiveTree?.SelectedItem is ExplorerTreeNode activeSelected)
                {
                    activeSelected.SetSelectedSilently(false);
                }
            }
            finally
            {
                suppressTreeSelection = false;
                restoringTreeSelection = false;
            }
        }

        private void ScheduleCenterTreeNode(ExplorerTreeNode target)
        {
            if (target == null || ArchiveTree == null) return;
            var v = ++treeCenterVersion;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (v == treeCenterVersion) CenterTreeNodeInView(target);
            }));
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
            {
                if (v == treeCenterVersion) CenterTreeNodeInView(target);
            }));
        }

        private void CenterTreeNodeInView(ExplorerTreeNode target)
        {
            if (target == null || ArchiveTree == null) return;
            try
            {
                var chain = new Stack<ExplorerTreeNode>();
                chain.Push(target);
                for (var anc = target.Node?.Parent; anc != null; anc = anc.Parent)
                {
                    if (treeNodeMap.TryGetValue(anc, out var ancTree))
                    {
                        chain.Push(ancTree);
                    }
                }

                ItemsControl parent = ArchiveTree;
                TreeViewItem lastContainer = null;
                while (chain.Count > 0)
                {
                    var node = chain.Pop();
                    parent.ApplyTemplate();
                    parent.UpdateLayout();
                    var idx = parent.Items.IndexOf(node);
                    if (idx < 0) return;

                    var c = parent.ItemContainerGenerator.ContainerFromIndex(idx) as TreeViewItem;
                    if (c == null)
                    {
                        var panel = FindVisualChildren<VirtualizingStackPanel>(parent)
                            .FirstOrDefault(p => ReferenceEquals(ItemsControl.GetItemsOwner(p), parent));
                        if (panel == null) return;
                        panel.BringIndexIntoViewPublic(idx);
                        parent.UpdateLayout();
                        c = parent.ItemContainerGenerator.ContainerFromIndex(idx) as TreeViewItem;
                        if (c == null) return;
                    }
                    lastContainer = c;
                    parent = c;
                }

                if (lastContainer == null) return;
                lastContainer.ApplyTemplate();
                lastContainer.UpdateLayout();
                var row = lastContainer.Template?.FindName("Row", lastContainer) as FrameworkElement ?? lastContainer;
                var sv = FindVisualChildren<ScrollViewer>(ArchiveTree).FirstOrDefault();
                if (sv == null || sv.ViewportHeight <= 0) return;

                var top = row.TransformToAncestor(sv).Transform(new Point(0, 0)).Y;
                var h = row.ActualHeight > 0 ? row.ActualHeight : 24.0;
                if (top >= 24 && top + h <= sv.ViewportHeight - 24) return;

                sv.ScrollToVerticalOffset(Math.Max(0, sv.VerticalOffset + top + h / 2.0 - sv.ViewportHeight / 2.0));
            }
            catch (InvalidOperationException)
            {
            }
        }

        private List<ExplorerTreeNode> CollectUnmaterializedAncestorTreeNodes(RpfNode node)
        {
            var result = new List<ExplorerTreeNode>();
            for (var ancestor = node?.Parent; ancestor != null; ancestor = ancestor.Parent)
            {
                if (treeNodeMap.TryGetValue(ancestor, out var ancestorTree) &&
                    !ancestorTree.HasMaterializedChildren &&
                    ancestor.IsLoaded)
                {
                    result.Add(ancestorTree);
                }
            }
            result.Reverse();
            return result;
        }

        private void EnsureTreeAncestorsVisible(
            RpfNode node,
            IReadOnlyList<KeyValuePair<ExplorerTreeNode, List<ExplorerTreeNode>>> prebuiltAncestors = null)
        {
            Dictionary<ExplorerTreeNode, List<ExplorerTreeNode>> prebuiltMap = null;
            if (prebuiltAncestors != null && prebuiltAncestors.Count > 0)
            {
                prebuiltMap = new Dictionary<ExplorerTreeNode, List<ExplorerTreeNode>>(prebuiltAncestors.Count);
                foreach (var pair in prebuiltAncestors) prebuiltMap[pair.Key] = pair.Value;
            }

            var chain = new Stack<RpfNode>();
            for (var ancestor = node?.Parent; ancestor != null; ancestor = ancestor.Parent)
            {
                chain.Push(ancestor);
            }
            while (chain.Count > 0)
            {
                var ancestor = chain.Pop();
                if (!treeNodeMap.TryGetValue(ancestor, out var ancestorTree)) continue;
                if (!ancestorTree.HasMaterializedChildren && ancestor.IsLoaded)
                {
                    var children = prebuiltMap != null && prebuiltMap.TryGetValue(ancestorTree, out var prebuilt)
                        ? prebuilt
                        : ancestorTree.BuildDirectChildren(DisplayName, GetNodeIconKey);
                    ApplyBuiltChildrenToTreeNode(ancestorTree, children);
                }
                if (!ancestorTree.IsExpanded)
                {
                    ancestorTree.SetExpandedSilently(true);
                }
            }
        }

        internal Task NavigateToNodeForBenchmarkAsync(RpfNode node, bool addHistory) => NavigateToNodeAsync(node, addHistory);

        private async Task NavigateToNodeAsync(RpfNode node, bool addHistory)
        {
            if (node == null) return;
            if (operationRunning) { StatusText.Text = "Дождитесь завершения текущей операции"; return; }

            if (ReferenceEquals(node, globalSearchRoot?.Node))
            {
                RestoreGlobalSearch();
                return;
            }
            LeaveGlobalSearch();

            StatusText.Text = "Открытие " + DisplayName(node) + "…";
            var totalWatch = Stopwatch.StartNew();
            var version = BeginNavigationAttempt(out var token);
            ScheduleDelayedBusyOverlay(version, "Загрузка " + DisplayName(node) + "…", token);
            try
            {
                double cliMs = 0;
                if (!node.IsLoaded)
                {
                    var cliWatch = Stopwatch.StartNew();
                    var loaded = await FetchNodeChildrenAsync(node, token);
                    cliMs = cliWatch.Elapsed.TotalMilliseconds;
                    if (IsNavigationStale(version, token)) return;
                    if (loaded != null) ApplyLoadedChildrenToNode(node, loaded);
                }

                var prepWatch = Stopwatch.StartNew();
                var query = SearchBox?.Text?.Trim() ?? string.Empty;
                var sortProp = activeSortProperty;
                var sortDir = activeSortDirection;
                var showThumbs = settings.ShowThumbnails;
                var ancestorsToBuild = settings.HighlightActiveTreePath
                    ? CollectUnmaterializedAncestorTreeNodes(node)
                    : new List<ExplorerTreeNode>();
                var itemTotal = node.Directories.Count + node.Files.Count;
                PreparedFileView prepared = null;
                List<KeyValuePair<ExplorerTreeNode, List<ExplorerTreeNode>>> prebuiltAncestors = null;
                if (itemTotal <= 128 && ancestorsToBuild.Count == 0)
                {
                    prepared = PrepareFileView(node, query, sortProp, sortDir, showThumbs);
                }
                else
                {
                    await Task.Run(() =>
                    {
                        prepared = PrepareFileView(node, query, sortProp, sortDir, showThumbs);
                        if (ancestorsToBuild.Count > 0)
                        {
                            prebuiltAncestors = new List<KeyValuePair<ExplorerTreeNode, List<ExplorerTreeNode>>>(ancestorsToBuild.Count);
                            foreach (var ancestorTree in ancestorsToBuild)
                            {
                                prebuiltAncestors.Add(new KeyValuePair<ExplorerTreeNode, List<ExplorerTreeNode>>(
                                    ancestorTree,
                                    ancestorTree.BuildDirectChildren(DisplayName, GetNodeIconKey)));
                            }
                        }
                    }, token);
                }
                var prepMs = prepWatch.Elapsed.TotalMilliseconds;
                if (IsNavigationStale(version, token)) return;

                var uiWatch = Stopwatch.StartNew();
                var archivePath = ResolveArchivePathForNode(node);
                CommitNavigationAtomic(node, archivePath, prepared, addHistory, selectTree: true, prebuiltAncestors: prebuiltAncestors);
                StatusText.Text += " · " + TimeLabel(totalWatch.Elapsed);
                if (addHistory || suppressHistory) RememberLocation(RecentFolder(node, archivePath));
                var uiMs = uiWatch.Elapsed.TotalMilliseconds;
                RecordNavProfileOnRender(version, "navigate", node, totalWatch, cliMs, prepMs, uiMs, prepared.FilteredSortedRows.Count);
            }
            catch (OperationCanceledException)
            {
                if (version == navigationVersion) StatusText.Text = "Загрузка отменена";
            }
            catch (Exception ex)
            {
                if (version == navigationVersion) ShowError("Не удалось открыть папку", ex);
            }
            finally { EndNavigationBusyOverlay(version); }
        }

        private string ResolveArchivePathForNode(RpfNode node)
        {
            var root = GetRoot(node);
            if (root == null) return null;
            if (rootArchivePaths.TryGetValue(root, out var rootArchive) && !string.IsNullOrEmpty(rootArchive))
                return GetArchivePath(node);
            return GetArchivePath(node);
        }

        private async void ExtractSelected_Click(object sender, RoutedEventArgs e)
        {
            await RunExportAsync(ExportMode.Extract);
        }

        private async void ExtractAllFromSelectedArchive_Click(object sender, RoutedEventArgs e)
        {
            if (!(FileList.SelectedItem is FileRow row) || row.Node == null) return;
            var folderDialog = new OpenFolderDialog { Title = "Куда извлечь всё содержимое " + row.Name + "?" };
            if (folderDialog.ShowDialog(this) != true) return;
            if (operationRunning) { StatusText.Text = "Дождитесь завершения текущей операции"; return; }

            var targetOut = Path.Combine(folderDialog.FolderName, Path.GetFileNameWithoutExtension(row.Name));
            CancelCurrentOperation();
            operationCancellation = new CancellationTokenSource();
            BeginOperation(false, "Извлечение архива " + row.Name + "…");
            try
            {
                if (row.Node.IsPhysicalFile && File.Exists(row.Node.SourcePath))
                {
                    Directory.CreateDirectory(targetOut);
                    await backend.ExtractAsync(row.Node.SourcePath, "*", targetOut, operationCancellation.Token);
                }
                else if (!string.IsNullOrEmpty(currentArchivePath))
                {
                    var selector = row.Path.TrimEnd('\\') + "\\*";
                    await backend.ExtractAsync(currentArchivePath, selector, folderDialog.FolderName, operationCancellation.Token);
                }
                else
                {
                    StatusText.Text = "Архив недоступен для извлечения";
                    return;
                }

                StatusText.Text = "Архив извлечён → " + targetOut;
                Process.Start(new ProcessStartInfo { FileName = Directory.Exists(targetOut) ? targetOut : folderDialog.FolderName, UseShellExecute = true });
            }
            catch (OperationCanceledException) { StatusText.Text = "Извлечение отменено"; }
            catch (Exception ex) { ShowError("Не удалось извлечь архив", ex); }
            finally { EndOperation(); }
        }

        private async void ExtractAll_Click(object sender, RoutedEventArgs e)
        {
            if (currentNode == null)
            {
                StatusText.Text = "Сначала откройте папку или архив";
                return;
            }
            var rows = currentNode.Directories.Concat(currentNode.Files)
                .Select(FileRow.FromNode).Where(row => row.Node != null).ToList();
            await RunExportAsync(ExportMode.Extract, rows);
        }

        private async void FolderStats_Click(object sender, RoutedEventArgs e)
        {
            if (currentNode == null)
            {
                StatusText.Text = "Сначала откройте папку или архив";
                return;
            }
            if (operationRunning)
            {
                StatusText.Text = "Дождитесь завершения текущей операции";
                return;
            }

            try
            {
                CancelCurrentOperation();
                operationCancellation = new CancellationTokenSource();
                BeginOperation(false, "Подсчёт статистики…");
                var node = currentNode;
                var stats = await Task.Run(() => CollectFolderStats(node), operationCancellation.Token);
                var scope = string.IsNullOrWhiteSpace(currentArchivePath) ? "Физическая папка" : "Загруженное содержимое RPF";
                MessageBox.Show(this,
                    $"{node.Name}\n\nОбъём: {FormatSize(stats.Bytes)}\nФайлов: {stats.Files:N0}\nПапок: {stats.Directories:N0}\nRPF-контейнеров: {stats.RpfContainers:N0}\n\nОбласть: {scope}",
                    "Статистика папки", MessageBoxButton.OK, MessageBoxImage.Information);
                StatusText.Text = $"Статистика: {stats.Files:N0} файлов · {FormatSize(stats.Bytes)}";
            }
            catch (OperationCanceledException) { StatusText.Text = "Подсчёт отменён"; }
            catch (Exception ex) { ShowError("Не удалось подсчитать статистику", ex); }
            finally { EndOperation(); }
        }

        private static FolderStats CollectFolderStats(RpfNode node)
        {
            if (node == null) return default;
            if (node.IsPhysicalDirectory && !string.IsNullOrWhiteSpace(node.SourcePath) && Directory.Exists(node.SourcePath))
            {
                if (RpfNativeBridge.TryMeasureDirectory(
                    node.SourcePath,
                    maxEntries: 0,
                    timeBudgetMs: 0,
                    skipReparse: true,
                    CancellationToken.None,
                    out var nativeBytes,
                    out var nativeFiles,
                    out var nativeDirs,
                    out var nativeRpfs,
                    out _))
                {
                    return new FolderStats(nativeFiles, nativeDirs, nativeRpfs, nativeBytes);
                }

                var files = Directory.EnumerateFiles(node.SourcePath, "*", SearchOption.AllDirectories).ToList();
                long bytes = 0;
                foreach (var file in files) try { bytes += new FileInfo(file).Length; } catch { }
                var directories = 0;
                try { directories = Directory.EnumerateDirectories(node.SourcePath, "*", SearchOption.AllDirectories).Count(); } catch { }
                return new FolderStats(files.Count, directories, files.Count(file => Path.GetExtension(file).Equals(".rpf", StringComparison.OrdinalIgnoreCase)), bytes);
            }

            var filesCount = 0; var directoryCount = 0; var rpfCount = 0; long size = 0;
            void Visit(RpfNode current)
            {
                foreach (var directory in current.Directories) { directoryCount++; Visit(directory); }
                foreach (var file in current.Files)
                {
                    filesCount++; size += Math.Max(0, file.Size);
                    if (file.Name.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase)) rpfCount++;
                    if (file.IsContainer) Visit(file);
                }
            }
            Visit(node);
            return new FolderStats(filesCount, directoryCount, rpfCount, size);
        }

        private readonly struct FolderStats
        {
            public FolderStats(int files, int directories, int rpfContainers, long bytes)
            { Files = files; Directories = directories; RpfContainers = rpfContainers; Bytes = bytes; }
            public int Files { get; }
            public int Directories { get; }
            public int RpfContainers { get; }
            public long Bytes { get; }
        }

        /// <summary>
        /// Copies the physical RPF currently being edited to the matching path
        /// below GTA V\mods.  This mirrors the WinForms workflow but keeps the
        /// source and destination inside the selected GTA installation and
        /// never attempts to copy an embedded archive as if it were a file.
        /// </summary>
        private async void CopyToMods_Click(object sender, RoutedEventArgs e)
        {
            if (!RequireEditMode()) return;
            if (operationRunning)
            {
                StatusText.Text = "Дождитесь завершения текущей операции";
                return;
            }

            var gtaRoot = gtaRootPath;
            if (string.IsNullOrWhiteSpace(gtaRoot)) gtaRoot = settings.GtaPath;
            if (!IsGtaInstallPath(gtaRoot))
            {
                MessageBox.Show(this, "Сначала выберите действующий каталог GTA V.", "Копирование в mods", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var source = ResolveModsSourcePath();
            if (string.IsNullOrWhiteSpace(source) || !File.Exists(source) || !IsRpfArchivePath(source))
            {
                MessageBox.Show(this,
                    "Откройте физический RPF-архив GTA V. Встроенный RPF копируется вместе с родительским архивом.",
                    "Копирование в mods", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            gtaRoot = Path.GetFullPath(gtaRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            source = Path.GetFullPath(source);
            if (!IsPathWithin(source, gtaRoot))
            {
                MessageBox.Show(this, "Исходный RPF находится за пределами выбранной установки GTA V.",
                    "Копирование в mods", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var relative = Path.GetRelativePath(gtaRoot, source);
            if (string.IsNullOrWhiteSpace(relative) || relative == "." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative))
            {
                MessageBox.Show(this, "Не удалось определить путь RPF относительно GTA V.",
                    "Копирование в mods", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var modsRoot = Path.Combine(gtaRoot, "mods");
            // The source is already protected by the mods overlay.  Do not
            // produce the accidental GTA\mods\mods\... path that a naive
            // relative-path copy would create.
            if (IsPathWithin(source, modsRoot))
            {
                settings.ModsPath = modsRoot;
                SaveSettingsQuietly();
                StatusText.Text = "RPF уже находится в папке mods: " + Path.GetRelativePath(modsRoot, source);
                return;
            }
            var destination = Path.GetFullPath(Path.Combine(modsRoot, relative));
            if (!IsPathWithin(destination, modsRoot))
            {
                MessageBox.Show(this, "Безопасность пути mods не прошла проверку.",
                    "Копирование в mods", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            // Copying a file already in mods is a no-op.  Avoid prompting to
            // overwrite the source and make the potentially destructive case
            // explicit to the user.
            if (string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
            {
                settings.ModsPath = modsRoot;
                SaveSettingsQuietly();
                StatusText.Text = "RPF уже находится в папке mods: " + relative;
                return;
            }

            if (File.Exists(destination) &&
                MessageBox.Show(this,
                    "Файл уже существует в папке mods и будет заменён:\n" + Path.GetRelativePath(gtaRoot, destination) + "\n\nПродолжить?",
                    "Копирование в mods", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;

            try
            {
                CancelCurrentOperation();
                operationCancellation = new CancellationTokenSource();
                BeginOperation(true, "Копирование RPF в mods…");
                var token = operationCancellation.Token;
                await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    Directory.CreateDirectory(Path.GetDirectoryName(destination));
                    // Copy to a same-directory temporary file first.  A failed
                    // copy therefore cannot leave a truncated destination.
                    var temporary = destination + ".wpf-copy-" + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        File.Copy(source, temporary, true);
                        token.ThrowIfCancellationRequested();
                        File.Move(temporary, destination, true);
                    }
                    finally
                    {
                        try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
                    }
                }, token);
                // Keep the copy useful even when the optional CLI scanner is
                // unavailable, but validate the resulting archive whenever it
                // can be opened.  This catches a truncated/corrupt RPF before
                // the user relies on the mods overlay.
                var validationWarning = string.Empty;
                try
                {
                    StatusText.Text = "Проверка скопированного RPF…";
                    await backend.BrowseAsync(destination, null,
                        new Progress<string>(message => BusyText.Text = message), token);
                }
                catch (Exception validationException)
                {
                    validationWarning = validationException.Message;
                    AppLog.Write("MODS COPY VALIDATION: " + validationException);
                }
                settings.ModsPath = modsRoot;
                SaveSettingsQuietly();
                StatusText.Text = string.IsNullOrWhiteSpace(validationWarning)
                    ? "Скопировано и проверено в mods: " + Path.GetRelativePath(gtaRoot, destination)
                    : "Скопировано в mods, проверка не выполнена: " + Path.GetRelativePath(gtaRoot, destination);
            }
            catch (OperationCanceledException) { StatusText.Text = "Копирование в mods отменено"; }
            catch (Exception ex) { ShowError("Не удалось скопировать RPF в mods", ex); }
            finally { EndOperation(); }
        }

        private string ResolveModsSourcePath()
        {
            var selected = SelectedRows().FirstOrDefault();
            if (selected?.Node?.IsPhysicalFile == true && IsRpfArchivePath(selected.Node.SourcePath)) return selected.Node.SourcePath;
            if (currentNode?.IsPhysicalFile == true && IsRpfArchivePath(currentNode.SourcePath)) return currentNode.SourcePath;
            // For an embedded/nested RPF, currentArchivePath is deliberately the
            // physical parent archive.  Copying that parent preserves the data.
            if (IsRpfArchivePath(currentArchivePath) && File.Exists(currentArchivePath)) return currentArchivePath;
            return null;
        }

        private void SaveSettingsQuietly()
        {
            try { settings.Save(); }
            catch (Exception ex) { AppLog.Write("MODS SETTINGS SAVE FAIL: " + ex); }
        }

        private static bool IsRpfArchivePath(string path) =>
            !string.IsNullOrWhiteSpace(path) &&
            (path.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".rpf.template", StringComparison.OrdinalIgnoreCase));

        private static bool IsPathWithin(string path, string directory)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(directory)) return false;
            var fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var fullDirectory = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return fullPath.StartsWith(fullDirectory, StringComparison.OrdinalIgnoreCase);
        }

        private async void ExtractRawSelected_Click(object sender, RoutedEventArgs e) => await RunExportAsync(ExportMode.ExtractRaw);
        private async void ExportXmlSelected_Click(object sender, RoutedEventArgs e) => await RunExportAsync(ExportMode.Xml);
        private async void ExportAudioSelected_Click(object sender, RoutedEventArgs e) => await RunExportAsync(ExportMode.Audio);

        private async Task RunExportAsync(ExportMode mode, IReadOnlyList<FileRow> requestedRows = null)
        {
            var rows = requestedRows?.ToList() ?? SelectedRows();
            if (rows.Count == 0)
            {
                StatusText.Text = "Сначала выберите объект";
                return;
            }
            if ((mode == ExportMode.Xml || mode == ExportMode.Audio) && rows.Any(row => row.IsContainer))
            {
                StatusText.Text = "Для этого экспорта выберите файл";
                return;
            }
            var exportArchive = rows.Select(r => GetArchivePath(r.Node)).FirstOrDefault(p => !string.IsNullOrEmpty(p))
                ?? currentArchivePath;
            if (string.IsNullOrEmpty(exportArchive) || rows.All(r => r.Node?.IsPhysicalFile == true || r.Node?.IsPhysicalDirectory == true))
            {
                if (mode == ExportMode.Xml || mode == ExportMode.Audio)
                {
                    StatusText.Text = "Для экспорта XML/Audio откройте файл внутри RPF-архива";
                    return;
                }
                var copyDialog = new OpenFolderDialog { Title = "Куда скопировать выбранное?" };
                if (copyDialog.ShowDialog(this) != true) return;
                if (operationRunning) { StatusText.Text = "Дождитесь завершения текущей операции"; return; }
                CancelCurrentOperation();
                operationCancellation = new CancellationTokenSource();
                BeginOperation(false, "Копирование " + rows.Count + " элементов…");
                try
                {
                    await Task.Run(() =>
                    {
                        foreach (var row in rows)
                        {
                            operationCancellation.Token.ThrowIfCancellationRequested();
                            var src = row.Node?.SourcePath;
                            if (string.IsNullOrWhiteSpace(src)) continue;
                            if (Directory.Exists(src))
                            {
                                CopyPhysicalDirectory(src, Path.Combine(copyDialog.FolderName, Path.GetFileName(src)), true);
                            }
                            else if (File.Exists(src))
                            {
                                File.Copy(src, Path.Combine(copyDialog.FolderName, Path.GetFileName(src)), true);
                            }
                        }
                    }, operationCancellation.Token);
                    StatusText.Text = "Готово: " + rows.Count + " элементов → " + copyDialog.FolderName;
                    Process.Start(new ProcessStartInfo { FileName = copyDialog.FolderName, UseShellExecute = true });
                }
                catch (OperationCanceledException) { StatusText.Text = "Операция отменена"; }
                catch (Exception ex) { ShowError("Операция не выполнена", ex); }
                finally { EndOperation(); }
                return;
            }
            var folderDialog = new OpenFolderDialog { Title = "Куда сохранить результат?" };
            if (folderDialog.ShowDialog(this) != true) return;
            if (operationRunning) { StatusText.Text = "Дождитесь завершения текущей операции"; return; }
            CancelCurrentOperation();
            operationCancellation = new CancellationTokenSource();
            BeginOperation(false, "Обработка " + rows.Count + " элементов…");
            try
            {
                var completed = 0;
                foreach (var row in rows)
                {
                    var selector = row.IsContainer ? row.Path.TrimEnd('\\') + "\\*" : row.Path;
                    BusyText.Text = $"{++completed}/{rows.Count}: {row.Name}";
                    switch (mode)
                    {
                        case ExportMode.Extract: await backend.ExtractAsync(exportArchive, selector, folderDialog.FolderName, operationCancellation.Token); break;
                        case ExportMode.ExtractRaw: await backend.ExtractRawAsync(exportArchive, selector, folderDialog.FolderName, operationCancellation.Token); break;
                        case ExportMode.Xml: await backend.ExportXmlAsync(exportArchive, selector, folderDialog.FolderName, operationCancellation.Token); break;
                        case ExportMode.Audio: await backend.ExportAudioAsync(exportArchive, selector, folderDialog.FolderName, operationCancellation.Token); break;
                    }
                }
                StatusText.Text = "Готово: " + rows.Count + " элементов → " + folderDialog.FolderName;
                Process.Start(new ProcessStartInfo { FileName = folderDialog.FolderName, UseShellExecute = true });
            }
            catch (OperationCanceledException) { StatusText.Text = "Операция отменена"; }
            catch (Exception ex) { ShowError("Операция не выполнена", ex); }
            finally { EndOperation(); }
        }

        private List<FileRow> SelectedRows() => FileList.SelectedItems.Cast<FileRow>().Where(row => row.Node != null).ToList();

        private RpfNode SelectedTargetDirectory()
        {
            if (FileList.SelectedItem is FileRow selected && selected.IsContainer && selected.Node != null) return selected.Node;
            return currentNode;
        }

        private async Task RefreshPhysicalProjectionAsync(string restoreSelection = null)
        {
            if (currentNode?.IsPhysicalDirectory != true || !Directory.Exists(currentNode.SourcePath)) return;
            var expandedPaths = treeNodeMap.TryGetValue(currentNode, out var dirTree)
                ? CaptureExpandedTreePaths(dirTree)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var loaded = await Task.Run(() => RpfNode.FromPhysicalDirectory(currentNode.SourcePath, currentNode.Name));
            currentNode.ApplyChildrenFrom(loaded);
            await RefreshTreeNodeChildrenIfMaterializedAsync(currentNode);
            await RestoreExpandedTreePathsAsync(currentNode, expandedPaths, CancellationToken.None);
            var query = SearchBox?.Text?.Trim() ?? string.Empty;
            var prepared = await Task.Run(() => PrepareFileView(currentNode, query, activeSortProperty, activeSortDirection, settings.ShowThumbnails));
            CommitNavigationAtomic(currentNode, null, prepared, addHistory: false, selectTree: true);
            if (!string.IsNullOrWhiteSpace(restoreSelection))
            {
                var row = currentRows.FirstOrDefault(value => string.Equals(value.Name, restoreSelection, StringComparison.OrdinalIgnoreCase));
                if (row != null) { FileList.SelectedItem = row; FileList.ScrollIntoView(row); }
            }
        }

        private async Task<bool> RunPhysicalOperationAsync(string title, Func<Task> operation, string restoreSelection = null)
        {
            if (operationRunning) { StatusText.Text = "Дождитесь завершения текущей операции"; return false; }
            var succeeded = false;
            BeginOperation(true, title + "…");
            try
            {
                await operation();
                await RefreshPhysicalProjectionAsync(restoreSelection);
                StatusText.Text = title + " завершено";
                succeeded = true;
            }
            catch (Exception ex) { ShowError(title + " не выполнено", ex); }
            finally { EndOperation(); }
            return succeeded;
        }

        private void Back_Click(object sender, RoutedEventArgs e)
        {
            if (backHistory.Count == 0 || currentNode == null) return;
            forwardHistory.Push(new HistoryEntry(currentNode, currentArchivePath, (FileList.SelectedItem as FileRow)?.Path));
            _ = NavigateFromHistoryAsync(backHistory.Pop());
        }

        private void Forward_Click(object sender, RoutedEventArgs e)
        {
            if (forwardHistory.Count == 0 || currentNode == null) return;
            backHistory.Push(new HistoryEntry(currentNode, currentArchivePath, (FileList.SelectedItem as FileRow)?.Path));
            _ = NavigateFromHistoryAsync(forwardHistory.Pop());
        }

        private void Up_Click(object sender, RoutedEventArgs e)
        {
            if (currentNode?.Parent != null) _ = NavigateToNodeAsync(currentNode.Parent, true);
        }

        private async Task NavigateFromHistoryAsync(HistoryEntry entry)
        {
            if (entry == null) return;
            suppressHistory = true;
            try
            {
                var target = await ResolveHistoryTargetAsync(entry);
                if (target != null)
                {
                    await NavigateToNodeAsync(target, false);
                    await RestoreSelectedPathAsync(entry.SelectionPath);
                }
                else
                {
                    StatusText.Text = "Путь не найден: " + entry.NodePath;
                }
            }
            finally { suppressHistory = false; }
            UpdateNavigationButtons();
        }

        private bool IsNodeAttachedToRoot(RpfNode node)
        {
            if (node == null || rootNode == null || !ReferenceEquals(GetRoot(node), rootNode)) return false;
            for (var cur = node; cur.Parent != null; cur = cur.Parent)
            {
                if (!cur.Parent.Directories.Contains(cur) && !cur.Parent.Files.Contains(cur))
                    return false;
            }
            return true;
        }

        private async Task<RpfNode> ResolveHistoryTargetAsync(HistoryEntry entry, CancellationToken token = default)
        {
            if (entry == null || rootNode == null) return null;
            if (entry.NodeRef != null && entry.NodeRef.TryGetTarget(out var liveNode) && IsNodeAttachedToRoot(liveNode))
            {
                return liveNode;
            }

            if (!string.IsNullOrEmpty(entry.ArchivePath) && rootNode.IsPhysicalDirectory)
            {
                var archiveContainer = await FindDescendantPathAsync(rootNode, entry.ArchivePath);
                if (archiveContainer != null)
                {
                    await EnsureNodeLoadedAsync(archiveContainer, token);
                    var archiveNorm = NormalizeRpfPath(entry.ArchivePath);
                    if (string.IsNullOrEmpty(entry.NodePath) ||
                        string.Equals(entry.NodePath, archiveNorm, StringComparison.OrdinalIgnoreCase))
                    {
                        return archiveContainer;
                    }
                    var innerRel = entry.NodePath.StartsWith(archiveNorm + "\\", StringComparison.OrdinalIgnoreCase)
                        ? entry.NodePath.Substring(archiveNorm.Length + 1)
                        : entry.NodePath.TrimStart('\\');
                    var direct = await ResolveRelativeUnderAsync(archiveContainer, innerRel, token);
                    if (direct != null) return direct;
                }
            }

            return await ResolvePathAsync(entry.NodePath, token);
        }

        private async Task<RpfNode> ResolveRelativeUnderAsync(RpfNode start, string relativePath, CancellationToken token = default)
        {
            var requested = NormalizeRpfPath(relativePath).TrimStart('\\');
            if (start == null) return null;
            if (string.IsNullOrEmpty(requested)) return start;

            var startPath = NormalizeRpfPath(start.Path).TrimStart('\\');
            var fullTarget = string.IsNullOrEmpty(startPath) || start.IsPhysicalFile
                ? requested
                : startPath + "\\" + requested;

            var node = start;
            while (node != null)
            {
                token.ThrowIfCancellationRequested();
                await EnsureNodeLoadedAsync(node, token);
                var match = node.Directories.Concat(node.Files.Where(file => file.IsContainer))
                    .Where(child =>
                    {
                        var childPath = NormalizeRpfPath(child.Path).TrimStart('\\');
                        return string.Equals(requested, childPath, StringComparison.OrdinalIgnoreCase) ||
                               requested.StartsWith(childPath + "\\", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(fullTarget, childPath, StringComparison.OrdinalIgnoreCase) ||
                               fullTarget.StartsWith(childPath + "\\", StringComparison.OrdinalIgnoreCase);
                    })
                    .OrderByDescending(child => child.Path.Length)
                    .FirstOrDefault();
                if (match == null) return null;
                var matchPath = NormalizeRpfPath(match.Path).TrimStart('\\');
                if (string.Equals(matchPath, requested, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(matchPath, fullTarget, StringComparison.OrdinalIgnoreCase))
                {
                    return match;
                }
                node = match;
            }
            return null;
        }

        private void UpdateNavigationButtons()
        {
            BackButton.IsEnabled = backHistory.Count > 0;
            ForwardButton.IsEnabled = forwardHistory.Count > 0;
        }

        private async Task<RpfNode> ResolvePathAsync(string path, CancellationToken token = default)
        {
            if (rootNode == null) return null;
            var requested = NormalizeRpfPath(path);
            var rootIsArchive = rootArchivePaths.TryGetValue(rootNode, out var rootArchive) && !string.IsNullOrEmpty(rootArchive);
            if (rootIsArchive)
            {
                var archive = NormalizeRpfPath(rootArchive);
                if (requested.Equals(archive, StringComparison.OrdinalIgnoreCase)) requested = NormalizeRpfPath(rootNode.Path);
                else if (requested.StartsWith(archive + "\\", StringComparison.OrdinalIgnoreCase))
                    requested = requested.Substring(archive.Length + 1);
            }
            requested = requested.TrimStart('\\');
            var rootPath = NormalizeRpfPath(rootNode.Path).TrimStart('\\');
            if (rootIsArchive && requested.Equals(Path.GetFileName(rootArchive), StringComparison.OrdinalIgnoreCase)) requested = rootPath;
            if (requested.Length == 0 || requested.Equals(rootPath, StringComparison.OrdinalIgnoreCase)) return rootNode;

            if (!string.IsNullOrEmpty(rootPath))
            {
                if (requested.StartsWith(rootPath + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    await EnsureNodeLoadedAsync(rootNode, token);
                    var hasDirectRootPrefixedChild = rootNode.Directories.Concat(rootNode.Files.Where(f => f.IsContainer))
                        .Any(c => NormalizeRpfPath(c.Path).TrimStart('\\').StartsWith(rootPath + "\\", StringComparison.OrdinalIgnoreCase));
                    if (!hasDirectRootPrefixedChild)
                    {
                        requested = requested.Substring(rootPath.Length + 1);
                    }
                }
                else
                {
                    await EnsureNodeLoadedAsync(rootNode, token);
                    var hasRootPrefixedChild = rootNode.Directories.Concat(rootNode.Files.Where(f => f.IsContainer))
                        .Any(c => NormalizeRpfPath(c.Path).TrimStart('\\').StartsWith(rootPath + "\\", StringComparison.OrdinalIgnoreCase));
                    if (hasRootPrefixedChild)
                    {
                        requested = rootPath + "\\" + requested;
                    }
                }
            }

            var node = rootNode;
            while (node != null)
            {
                token.ThrowIfCancellationRequested();
                var nodePath = NormalizeRpfPath(node.Path).TrimStart('\\');
                if (nodePath.Equals(requested, StringComparison.OrdinalIgnoreCase)) return node;
                await EnsureNodeLoadedAsync(node, token);
                var next = node.Directories.Concat(node.Files.Where(file => file.IsContainer))
                    .Where(child =>
                    {
                        var childPath = NormalizeRpfPath(child.Path).TrimStart('\\');
                        return requested.Equals(childPath, StringComparison.OrdinalIgnoreCase) ||
                               requested.StartsWith(childPath + "\\", StringComparison.OrdinalIgnoreCase);
                    })
                    .OrderByDescending(child => child.Path.Length)
                    .FirstOrDefault();
                if (next == null) return null;
                node = next;
            }
            return null;
        }

        private async Task<bool> NavigateToPathAsync(string path, bool addHistory = true)
        {
            var node = await ResolvePathAsync(path);
            if (node == null)
            {
                StatusText.Text = "Путь не найден: " + path;
                return false;
            }
            await NavigateToNodeAsync(node, addHistory);
            return true;
        }

        private void RebuildBreadcrumb(RpfNode node)
        {
            if (BreadcrumbPanel == null) return;
            BreadcrumbPanel.Children.Clear();
            var chain = new Stack<RpfNode>();
            for (var current = node; current != null; current = current.Parent) chain.Push(current);
            while (chain.Count > 0)
            {
                var part = chain.Pop();
                var isCurrentLeaf = chain.Count == 0;
                if (BreadcrumbPanel.Children.Count > 0)
                {
                    var sep = new TextBlock { Text = "›", Margin = new Thickness(1, 0, 1, 0), VerticalAlignment = VerticalAlignment.Center };
                    sep.SetResourceReference(TextBlock.ForegroundProperty, "Dim");
                    BreadcrumbPanel.Children.Add(sep);
                }
                var label = ReferenceEquals(part, rootNode)
                    ? (ReferenceEquals(part, gtaRootNode) ? "GTA V" : DisplayName(part))
                    : DisplayName(part);
                var button = new Button
                {
                    Content = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center },
                    Tag = part,
                    Style = (Style)FindResource("ChromeButton"),
                    Padding = new Thickness(6, 1, 6, 1),
                    FontSize = 10,
                    Cursor = Cursors.Hand,
                    ToolTip = isCurrentLeaf ? "Нажмите на пустое место справа, чтобы показать и скопировать полный путь" : ResolveFullAddressPath(part)
                };
                if (isCurrentLeaf)
                {
                    button.Click += (_, __) => BeginAddressEdit();
                }
                else
                {
                    button.Click += async (_, __) => await NavigateToNodeAsync((RpfNode)button.Tag, true);
                }
                BreadcrumbPanel.Children.Add(button);
            }
            BreadcrumbScroll.ScrollToRightEnd();
        }

        private string ResolveFullAddressPath(RpfNode node)
        {
            if (node == null) return currentArchivePath ?? string.Empty;
            if ((node.IsPhysicalDirectory || node.IsPhysicalFile) && !string.IsNullOrWhiteSpace(node.SourcePath))
            {
                return node.SourcePath;
            }
            var archivePath = !string.IsNullOrWhiteSpace(currentArchivePath)
                ? currentArchivePath
                : GetArchivePath(node);
            if (!string.IsNullOrWhiteSpace(archivePath))
            {
                return BuildFullCompositePath(archivePath, node.Path);
            }
            for (var cur = node.Parent; cur != null; cur = cur.Parent)
            {
                if (!string.IsNullOrWhiteSpace(cur.SourcePath))
                {
                    return BuildFullCompositePath(cur.SourcePath, node.Path);
                }
            }
            return node.Path ?? string.Empty;
        }

        private void BeginAddressEdit()
        {
            if (showingGlobalSearch)
            {
                SearchBox.Focus();
                return;
            }
            AddressBox.Text = ResolveFullAddressPath(currentNode);
            BreadcrumbScroll.Visibility = Visibility.Collapsed;
            AddressBox.Visibility = Visibility.Visible;
            if (UiAnimations.ShouldAnimateNavigation)
            {
                UiAnimations.AnimateFadeIn(AddressBox, baseMs: 110.0, startOpacity: 0.25);
            }
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
            {
                AddressBox.Focus();
                AddressBox.SelectAll();
            }));
        }

        private void EndAddressEdit()
        {
            AddressBox.Visibility = Visibility.Collapsed;
            BreadcrumbScroll.Visibility = Visibility.Visible;
        }

        private void AddressBorder_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (AddressBox.Visibility == Visibility.Visible) return;
            var source = e.OriginalSource as DependencyObject;
            while (source != null && !ReferenceEquals(source, AddressBorder))
            {
                if (source is Button) return;
                source = WpfTreeHelper.GetParent(source);
            }
            BeginAddressEdit();
            e.Handled = true;
        }

        private async void AddressBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) { EndAddressEdit(); e.Handled = true; return; }
            if (e.Key != Key.Enter) return;
            var address = NormalizeInputPath(AddressBox.Text);
            EndAddressEdit();
            e.Handled = true;
            if (string.IsNullOrWhiteSpace(address)) return;

            if (!string.IsNullOrEmpty(ResolveExistingPhysicalPath(address)) ||
                TrySplitCompositeArchivePath(address, out _, out _))
            {
                await OpenPathAsync(address);
                return;
            }

            if (rootNode != null)
            {
                await NavigateToPathAsync(address, true);
            }
            else
            {
                StatusText.Text = "Путь не найден: " + address;
            }
        }

        private void AddressBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => EndAddressEdit();

        private async void Refresh_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrEmpty(currentArchivePath))
            {
                await RefreshArchiveProjectionAsync(currentArchivePath, currentNode?.Path);
                return;
            }
            await RefreshPhysicalProjectionAsync();
        }

        private async void TreeOpen_Click(object sender, RoutedEventArgs e)
        {
            var selected = GetSelectedTreeNode();
            if (selected?.Node == null) return;
            await NavigateToNodeAsync(selected.Node, true);
        }

        private void TreeOpenInExplorer_Click(object sender, RoutedEventArgs e)
        {
            var selected = GetSelectedTreeNode();
            if (selected?.Node == null) return;
            var path = selected.Node.SourcePath;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) && !Directory.Exists(path))
            { StatusText.Text = "Для объекта внутри RPF нет физического пути"; return; }
            var arguments = File.Exists(path) ? "/select,\"" + path + "\"" : "\"" + path + "\"";
            Process.Start(new ProcessStartInfo("explorer.exe", arguments) { UseShellExecute = true });
        }

        private void TreeCopyPath_Click(object sender, RoutedEventArgs e)
        {
            var selected = GetSelectedTreeNode();
            if (selected?.Node == null) return;
            Clipboard.SetText(string.IsNullOrWhiteSpace(selected.Node.SourcePath) ? selected.Node.Path : selected.Node.SourcePath);
            StatusText.Text = "Путь скопирован";
        }

        private async void ShowInfo_Click(object sender, RoutedEventArgs e)
        {
            if (FileList.SelectedItems.Count == 1 && FileList.SelectedItem is FileRow file)
            {
                if (file.IsArchive && file.Node != null)
                {
                    await ShowArchiveInfoForNodeAsync(file.Node);
                    return;
                }
                if (!file.IsContainer && !file.IsArchive)
                {
                    ShowFileInfo(file);
                    return;
                }
            }
            await ShowArchiveInfoForNodeAsync(currentNode);
        }

        private void ShowFileInfo(FileRow row)
        {
            var result = row.GlobalSearchResult;
            var physical = row.Node?.IsPhysicalFile == true ? row.Node.SourcePath
                : string.Equals(result?.Type, "physical", StringComparison.OrdinalIgnoreCase) ? result.Path : null;
            var archive = result?.Archive ?? currentArchivePath;
            var selector = result?.Path ?? row.Path;
            var extension = Path.GetExtension(row.Name).ToLowerInvariant();
            var fields = new List<FileMetadataField> { new("Тип", row.Type), new("Размер", $"{row.Size} · {row.SizeBytes:N0} байт") };
            if (!string.IsNullOrWhiteSpace(row.Attributes)) fields.Add(new("Атрибуты", row.Attributes));
            if (row.Node?.LastWriteTimeUtc is DateTime modified)
                fields.Add(new("Изменён", modified.ToLocalTime().ToString("G")));
            if (physical == null)
            {
                if (row.Node?.LastWriteTimeUtc == null)
                    fields.Add(new("Изменён", "Дата записи в RPF недоступна"));
                if (!string.IsNullOrWhiteSpace(archive)) fields.Add(new("Архив", archive));
            }

            var dialog = new ArchiveInfoWindow(row.Name, row.ExtensionLabel, physical ?? selector, physical, fields, async token =>
            {
                if (physical != null)
                    return await Task.Run<IReadOnlyList<FileMetadataField>>(() =>
                    {
                        var metadata = new List<FileMetadataField>();
                        if (row.Node?.LastWriteTimeUtc == null)
                            metadata.Add(new("Изменён", new FileInfo(physical).LastWriteTime.ToString("G")));
                        metadata.AddRange(FileMetadata.Read(physical, token));
                        return metadata;
                    }, token);
                if (string.IsNullOrWhiteSpace(archive) || string.IsNullOrWhiteSpace(selector) ||
                    (row.Attributes != "Resource" && row.Node?.Type != "resource" &&
                     result?.Type != "resource" && !FileMetadata.IsImage(extension))) return Array.Empty<FileMetadataField>();
                if (row.SizeBytes > FileMetadata.MaxInspectionBytes)
                    return new[] { new FileMetadataField("Подробности", "Файл превышает предел разбора 128 МиБ") };
                var temporary = Directory.CreateTempSubdirectory("rpf-walker-file-info-");
                try
                {
                    var extracted = await backend.ExtractForPreviewAsync(archive, selector, temporary.FullName, token);
                    if (string.IsNullOrWhiteSpace(extracted) || !File.Exists(extracted))
                        return new[] { new FileMetadataField("Подробности", "Не удалось прочитать запись в архиве") };
                    return await Task.Run(() => FileMetadata.Read(extracted, token), token);
                }
                finally
                {
                    try { temporary.Delete(recursive: true); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }) { Owner = this };
            dialog.ShowDialog();
        }

        private void TreeCopyName_Click(object sender, RoutedEventArgs e)
        {
            var selected = GetSelectedTreeNode();
            if (selected?.Node == null) return;
            Clipboard.SetText(DisplayName(selected.Node));
            StatusText.Text = "Имя скопировано: " + DisplayName(selected.Node);
        }

        private async void TreeShowInfo_Click(object sender, RoutedEventArgs e)
        {
            var selected = GetSelectedTreeNode();
            if (selected?.Node == null) return;
            await ShowArchiveInfoForNodeAsync(selected.Node);
        }

        private async void TreeExportNode_Click(object sender, RoutedEventArgs e)
        {
            var selected = GetSelectedTreeNode();
            if (selected?.Node == null) return;
            await RunExportAsync(ExportMode.Extract, new[] { FileRow.FromNode(selected.Node) });
        }

        private async void TreeExtractAllFromArchive_Click(object sender, RoutedEventArgs e)
        {
            var selected = GetSelectedTreeNode();
            if (selected?.Node == null) return;
            await ExtractAllFromRpfNodeAsync(selected.Node);
        }

        private async Task ExtractAllFromRpfNodeAsync(RpfNode node)
        {
            if (node == null) return;
            var name = DisplayName(node);
            var folderDialog = new OpenFolderDialog { Title = "Куда извлечь всё содержимое " + name + "?" };
            if (folderDialog.ShowDialog(this) != true) return;
            if (operationRunning) { StatusText.Text = "Дождитесь завершения текущей операции"; return; }

            var targetOut = Path.Combine(folderDialog.FolderName, Path.GetFileNameWithoutExtension(name));
            CancelCurrentOperation();
            operationCancellation = new CancellationTokenSource();
            BeginOperation(false, "Извлечение архива " + name + "…");
            try
            {
                if (node.IsPhysicalFile && File.Exists(node.SourcePath))
                {
                    Directory.CreateDirectory(targetOut);
                    await backend.ExtractAsync(node.SourcePath, "*", targetOut, operationCancellation.Token);
                }
                else
                {
                    var archivePath = GetArchivePath(node) ?? currentArchivePath;
                    if (string.IsNullOrEmpty(archivePath))
                    {
                        StatusText.Text = "Архив недоступен для извлечения";
                        return;
                    }
                    var selector = node.Path.TrimEnd('\\') + "\\*";
                    await backend.ExtractAsync(archivePath, selector, folderDialog.FolderName, operationCancellation.Token);
                }

                StatusText.Text = "Архив извлечён → " + targetOut;
                Process.Start(new ProcessStartInfo { FileName = Directory.Exists(targetOut) ? targetOut : folderDialog.FolderName, UseShellExecute = true });
            }
            catch (OperationCanceledException) { StatusText.Text = "Извлечение отменено"; }
            catch (Exception ex) { ShowError("Не удалось извлечь архив", ex); }
            finally { EndOperation(); }
        }

        private async void TreeImportFile_Click(object sender, RoutedEventArgs e)
        {
            if (!RequireEditMode()) return;
            var selected = GetSelectedTreeNode();
            if (selected?.Node == null) return;
            await ImportFileIntoTargetAsync(selected.Node);
        }

        private async void TreeCreateDirectory_Click(object sender, RoutedEventArgs e)
        {
            if (!RequireEditMode()) return;
            var selected = GetSelectedTreeNode();
            if (selected?.Node == null) return;
            await CreateDirectoryInsideTargetAsync(selected.Node);
        }

        private async void TreeRename_Click(object sender, RoutedEventArgs e)
        {
            if (!RequireEditMode()) return;
            var selected = GetSelectedTreeNode();
            var node = selected?.Node;
            if (node == null || node.Parent == null) return;
            if (!ConfirmNestedMutation(node)) return;

            var oldName = DisplayName(node);
            var prompt = new PromptWindow("Переименовать", "Новое имя:", oldName) { Owner = this };
            if (prompt.ShowDialog() != true) return;
            var newName = (prompt.Value ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(newName) || string.Equals(newName, oldName, StringComparison.Ordinal)) return;
            if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || newName == "." || newName == "..")
            {
                StatusText.Text = "Недопустимое имя: " + newName;
                return;
            }

            if (node.IsPhysicalFile || node.IsPhysicalDirectory)
            {
                var destination = Path.Combine(Path.GetDirectoryName(node.SourcePath) ?? string.Empty, newName);
                await RunPhysicalOperationAsync("Переименование " + oldName, () => Task.Run(() =>
                {
                    if (node.IsPhysicalDirectory) Directory.Move(node.SourcePath, destination);
                    else File.Move(node.SourcePath, destination);
                }), newName);
                if (node.Parent != null && !ReferenceEquals(node.Parent, currentNode))
                {
                    await RefreshPhysicalNodeSilentAsync(node.Parent);
                }
                return;
            }

            var archivePath = GetArchivePath(node) ?? currentArchivePath;
            if (string.IsNullOrEmpty(archivePath)) return;
            await RunMutationAsync("Переименование " + oldName,
                token => backend.RenameAsync(archivePath, node.Path, newName, token),
                targetArchiveOverride: archivePath);
        }

        private async void TreeDelete_Click(object sender, RoutedEventArgs e)
        {
            if (!RequireEditMode()) return;
            var selected = GetSelectedTreeNode();
            var node = selected?.Node;
            if (node == null || node.Parent == null) return;
            if (!ConfirmNestedMutation(node)) return;

            var physical = node.IsPhysicalFile || node.IsPhysicalDirectory;
            var name = DisplayName(node);
            var detail = physical
                ? $"«{name}» будет перемещён в корзину Windows."
                : node.IsContainer
                    ? $"Папка «{name}» и всё её содержимое будут удалены из архива."
                    : $"Файл «{name}» будет удалён из архива.";
            if (settings.ConfirmDelete && MessageBox.Show(this, detail, physical ? "Удаление" : "Удаление из RPF",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

            if (physical)
            {
                var parentNode = node.Parent;
                var wasInsideDeleted = currentNode != null && IsDescendantNode(currentNode, node);
                await RunPhysicalOperationAsync("Удаление " + name, () => Task.Run(() =>
                {
                    if (node.IsPhysicalDirectory) Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(node.SourcePath, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    else Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(node.SourcePath, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                }));
                if (wasInsideDeleted && parentNode != null)
                {
                    await NavigateToNodeAsync(parentNode, false);
                }
                else if (parentNode != null && !ReferenceEquals(parentNode, currentNode))
                {
                    await RefreshPhysicalNodeSilentAsync(parentNode);
                }
                return;
            }

            var archivePath = GetArchivePath(node) ?? currentArchivePath;
            if (string.IsNullOrEmpty(archivePath)) return;
            var progress = MutationProgress();
            await RunMutationAsync("Удаление " + name,
                token => backend.DeleteManyAsync(archivePath, new[] { node.Path }, progress, token),
                cancellable: true,
                targetArchiveOverride: archivePath);
        }

        private async void TreeDefragmentArchive_Click(object sender, RoutedEventArgs e)
        {
            var selected = GetSelectedTreeNode();
            await ExecuteDefragmentArchiveAsync(ResolveArchivePathForTreeNode(selected?.Node));
        }

        private async void TreeFullFix_Click(object sender, RoutedEventArgs e)
        {
            var selected = GetSelectedTreeNode();
            await ExecuteFullArchiveFixAsync("Archive Fix", ResolveArchivePathForTreeNode(selected?.Node));
        }

        private async void TreeOnyxUnlock_Click(object sender, RoutedEventArgs e)
        {
            var selected = GetSelectedTreeNode();
            await ExecuteOnyxUnlockAsync(ResolveArchivePathForTreeNode(selected?.Node));
        }

        private string ResolveArchivePathForTreeNode(RpfNode node)
        {
            if (node == null) return null;
            if (node.IsPhysicalFile && IsRpfName(node.Name) && File.Exists(node.SourcePath)) return node.SourcePath;
            var mapped = GetArchivePath(node);
            return !string.IsNullOrEmpty(mapped) && File.Exists(mapped) ? mapped : null;
        }

        private static bool IsDescendantNode(RpfNode candidate, RpfNode ancestor)
        {
            for (var cur = candidate; cur != null; cur = cur.Parent)
            {
                if (ReferenceEquals(cur, ancestor)) return true;
            }
            return false;
        }

        internal (string PhysicalArchivePath, string NestedSelector, bool IsNestedArchive) ResolveArchiveInfoTarget(RpfNode node)
        {
            if (node == null)
            {
                return !string.IsNullOrEmpty(currentArchivePath)
                    ? (currentArchivePath, null, false)
                    : (null, null, false);
            }
            if (node.IsPhysicalFile && IsRpfName(node.Name))
            {
                return (node.SourcePath, null, false);
            }

            RpfNode innermostNestedRpf = null;
            for (var cur = node; cur != null; cur = cur.Parent)
            {
                if (!cur.IsPhysicalFile && !cur.IsPhysicalDirectory && IsRpfName(cur.Name))
                {
                    innermostNestedRpf = cur;
                    break;
                }
            }

            var physicalArchive = GetArchivePath(node);
            if (string.IsNullOrWhiteSpace(physicalArchive) && !string.IsNullOrEmpty(currentArchivePath))
            {
                physicalArchive = currentArchivePath;
            }
            if (string.IsNullOrWhiteSpace(physicalArchive))
            {
                return (null, null, false);
            }

            if (innermostNestedRpf != null && innermostNestedRpf.Parent != null)
            {
                return (physicalArchive, innermostNestedRpf.Path, true);
            }

            return (physicalArchive, null, false);
        }

        private async Task ShowArchiveInfoForNodeAsync(RpfNode targetNode)
        {
            var (physicalArchive, nestedSelector, isNested) = ResolveArchiveInfoTarget(targetNode);
            if (string.IsNullOrEmpty(physicalArchive))
            {
                StatusText.Text = "Откройте .rpf архив для просмотра информации";
                return;
            }
            if (operationRunning) { StatusText.Text = "Дождитесь завершения текущей операции"; return; }
            CancelCurrentOperation();
            operationCancellation = new CancellationTokenSource();
            BeginOperation(false, "Чтение информации…");
            try
            {
                var info = await backend.ReadInfoAsync(physicalArchive, nestedSelector, operationCancellation.Token);
                EndOperation();
                StatusText.Text = "Информация прочитана: " + info.Name;
                new ArchiveInfoWindow(info, FormatSize(info.FileSize), isNested) { Owner = this }.ShowDialog();
            }
            catch (OperationCanceledException)
            {
                StatusText.Text = "Чтение информации отменено";
            }
            catch (Exception ex) { ShowError("Не удалось прочитать информацию", ex); }
            finally { EndOperation(); }
        }

        private void TelegramLink_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo("https://t.me/nightzmodz") { UseShellExecute = true });
                StatusText.Text = "Открыт Telegram: t.me/nightzmodz";
            }
            catch (Exception ex) { ShowError("Не удалось открыть ссылку Telegram", ex); }
        }

        private string ResolveSelectedArchivePath()
        {
            if (FileList.SelectedItem is FileRow row && row.Node?.IsPhysicalFile == true &&
                row.Name.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase)) return row.Node.SourcePath;
            return File.Exists(currentArchivePath) ? currentArchivePath : null;
        }

        private void StartGta_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(gtaRootPath) || !Directory.Exists(gtaRootPath))
            {
                StatusText.Text = "Каталог GTA V не найден";
                MessageBox.Show(this, "Сначала выберите корректный каталог GTA V.", "Запуск GTA V", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var targets = new[] { "PlayGTAV.exe", "GTAVLauncher.exe", "GTA5_Enhanced.exe", "GTA5.exe" }
                .Select(name => Path.Combine(gtaRootPath, name)).Where(File.Exists).ToList();
            Exception lastError = null;
            foreach (var target in targets)
            {
                try
                {
                    Process.Start(new ProcessStartInfo { FileName = target, WorkingDirectory = gtaRootPath, UseShellExecute = true });
                    StatusText.Text = "GTA V запускается через " + Path.GetFileName(target);
                    return;
                }
                catch (Exception ex) { lastError = ex; }
            }
            var message = targets.Count == 0
                ? "В каталоге GTA V не найден PlayGTAV.exe, GTAVLauncher.exe, GTA5_Enhanced.exe или GTA5.exe."
                : "Не удалось запустить GTA V: " + lastError?.Message;
            StatusText.Text = message;
            MessageBox.Show(this, message, "Запуск GTA V", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private void TextureLab_Click(object sender, RoutedEventArgs e)
        {
            var selectedFiles = SelectedRows().Where(row => row.Node?.IsPhysicalFile == true && IsTextureLabInput(row.Node.SourcePath)).Select(row => row.Node.SourcePath).ToArray();
            new TextureLabWindow(selectedFiles) { Owner = this }.Show();
        }

        private void ToolHub_Click(object sender, RoutedEventArgs e) => new ToolHubWindow { Owner = this }.Show();

        private void BinarySearch_Click(object sender, RoutedEventArgs e) => new BinarySearchWindow { Owner = this }.Show();

        private void SpriteSheet_Click(object sender, RoutedEventArgs e) => new SpriteSheetWindow { Owner = this }.Show();

        private void FbxImport_Click(object sender, RoutedEventArgs e) => new FbxImportWindow(Array.Empty<string>()) { Owner = this }.Show();
        private void DebugConsole_Click(object sender, RoutedEventArgs e) => new DebugConsoleWindow { Owner = this }.Show();
        private void AudioExplorer_Click(object sender, RoutedEventArgs e) => new AudioExplorerWindow { Owner = this }.Show();
        private void HashTools_Click(object sender, RoutedEventArgs e) => new HashToolsWindow { Owner = this }.Show();

        private void BatchRender_Click(object sender, RoutedEventArgs e)
        {
            var files = SelectedRows().Where(row => row.Node?.IsPhysicalFile == true && IsModelExtension(row.Name)).Select(row => row.Node.SourcePath).ToArray();
            new ModelBatchRenderWindow(files) { Owner = this }.Show();
        }

        private static bool IsTextureLabInput(string path)
        {
            var extension = Path.GetExtension(path ?? string.Empty).ToLowerInvariant();
            return extension == ".png" || extension == ".jpg" || extension == ".jpeg" || extension == ".bmp" || extension == ".gif" || extension == ".tga" || extension == ".dds";
        }

        private async void VerifyArchive_Click(object sender, RoutedEventArgs e)
        {
            var archive = ResolveSelectedArchivePath();
            if (archive == null) { StatusText.Text = "Выберите физический RPF"; return; }
            CancelCurrentOperation(); operationCancellation = new CancellationTokenSource(); BeginOperation(false, "Проверка RPF…");
            try
            {
                var info = await backend.ReadInfoAsync(archive, operationCancellation.Token);
                await backend.BrowseAsync(archive, null, new Progress<string>(text => BusyText.Text = text), operationCancellation.Token);
                MessageBox.Show(this, $"Архив читается корректно.\n\nФайлов: {info.GrandTotalFiles}\nПапок: {info.GrandTotalFolders}\nВложенных RPF: {info.GrandTotalRpf}",
                    "Проверка RPF", MessageBoxButton.OK, MessageBoxImage.Information);
                StatusText.Text = "Проверка завершена: " + Path.GetFileName(archive);
            }
            catch (Exception ex) { ShowError("Архив повреждён или не читается", ex); }
            finally { EndOperation(); }
        }

        private async void FullFix_Click(object sender, RoutedEventArgs e) =>
            await ExecuteFullArchiveFixAsync("Archive Fix");

        private async void ArchiveFix_Click(object sender, RoutedEventArgs e) =>
            await ExecuteFullArchiveFixAsync("ArchiveFix");

        private async Task ExecuteFullArchiveFixAsync(string title, string explicitArchive = null)
        {
            var archive = explicitArchive ?? ResolveSelectedArchivePath();
            if (archive == null) { StatusText.Text = "Выберите физический RPF"; return; }

            var sw = Stopwatch.StartNew();
            var lastResultJson = await RunPhysicalArchiveMutationAsync(title, archive, backend.FullFixAsync);

            if (!string.IsNullOrWhiteSpace(lastResultJson))
            {
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(lastResultJson);
                    var rootEl = doc.RootElement;
                    if (rootEl.TryGetProperty("scanned", out var scEl) &&
                        rootEl.TryGetProperty("fixed", out var fxEl))
                    {
                        var engine = rootEl.TryGetProperty("engine", out var engEl) ? engEl.GetString() : "cli";
                        StatusText.Text = $"{title} ({engine}): проверено {scEl.GetInt32()} RPF, исправлено {fxEl.GetInt32()} за {sw.Elapsed.TotalMilliseconds:F0} мс";
                    }
                }
                catch { }
            }
        }

        private async void OnyxUnlock_Click(object sender, RoutedEventArgs e) =>
            await ExecuteOnyxUnlockAsync();

        private async Task ExecuteOnyxUnlockAsync(string explicitArchive = null)
        {
            var archive = explicitArchive ?? ResolveSelectedArchivePath();
            if (archive == null) { StatusText.Text = "Выберите физический RPF"; return; }
            const string title = "Восстановление RPF";
            if (MessageBox.Show(this, "Explorer проверит заголовок и удалит известные служебные записи защиты из копии архива:\n" + archive + "\n\nПродолжить?", title,
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            await RunPhysicalArchiveMutationAsync(title, archive, async (staged, token) =>
                await backend.RecoverArchiveAsync(staged, token) > 0 ? "rust" : null);
        }

        private async Task<string> RunPhysicalArchiveMutationAsync(string title, string archive, Func<string, CancellationToken, Task<string>> action)
        {
            string result = null;
            await RunPhysicalArchiveOperationAsync(title, async token =>
            {
                var applied = await ApplyPhysicalArchiveMutationAsync(title, archive, action, token);
                if (applied == null)
                {
                    StatusText.Text = "Не найдено записей защиты, требующих восстановления.";
                    return;
                }

                await RefreshAfterPhysicalArchiveMutationAsync(archive);
                StatusText.Text = title + " завершён и архив повторно проверен";
                result = applied;
            });
            return result;
        }

        private async Task RunPhysicalArchiveOperationAsync(string title, Func<CancellationToken, Task> action, bool cancellable = false)
        {
            if (operationRunning) return;
            CancelCurrentOperation();
            operationCancellation = new CancellationTokenSource();
            BeginOperation(true, title + "…", cancellable);
            try
            {
                using var processLock = new Semaphore(1, 1, "RpfExplorer.ExternalArchiveMutation.Serial");
                if (!processLock.WaitOne(0))
                    throw new InvalidOperationException("Другой процесс уже изменяет RPF. Дождитесь завершения операции.");
                try { await action(operationCancellation.Token); }
                finally { processLock.Release(); }
            }
            catch (OperationCanceledException) { StatusText.Text = title + " отменён"; }
            catch (Exception ex) { ShowError(title + " завершился ошибкой", ex); }
            finally { EndOperation(); }
        }

        private async Task<string> ApplyPhysicalArchiveMutationAsync(string title, string archive,
            Func<string, CancellationToken, Task<string>> action, CancellationToken token)
        {
            var parent = Path.GetDirectoryName(archive) ?? throw new InvalidOperationException("У архива нет родительского каталога");
            var stagingDirectory = Path.Combine(parent, ".rpf-tool-" + Guid.NewGuid().ToString("N"));
            var stagedArchive = Path.Combine(stagingDirectory, Path.GetFileName(archive));
            try
            {
                await Task.Run(() =>
                {
                    var drive = new DriveInfo(Path.GetPathRoot(archive));
                    var required = new FileInfo(archive).Length + 64L * 1024 * 1024;
                    if (drive.AvailableFreeSpace < required)
                        throw new IOException("Недостаточно места для безопасной копии. Нужно минимум " + FormatSize(required) + ".");
                    Directory.CreateDirectory(stagingDirectory);
                    File.Copy(archive, stagedArchive, false);
                }, token);
                token.ThrowIfCancellationRequested();
                AppLog.Write(title + " STAGE: " + archive + " -> " + stagedArchive);
                var result = await action(stagedArchive, token);
                if (result == null) return null;

                await backend.ReadInfoAsync(stagedArchive, token);
                await backend.BrowseAsync(stagedArchive, null, null, token);
                token.ThrowIfCancellationRequested();
                File.Replace(stagedArchive, archive, null);
                await backend.InvalidateBrowseCacheAsync(archive, CancellationToken.None);
                AppLog.Write(title + " COMMIT: " + archive);
                return result;
            }
            finally
            {
                try
                {
                    if (File.Exists(stagedArchive)) File.Delete(stagedArchive);
                    if (Directory.Exists(stagingDirectory)) Directory.Delete(stagingDirectory);
                }
                catch (Exception ex) { AppLog.Write(title + " staging cleanup failed: " + ex.Message); }
            }
        }

        private Task RefreshAfterPhysicalArchiveMutationAsync(string archive) =>
            string.Equals(currentArchivePath, archive, StringComparison.OrdinalIgnoreCase)
                ? RefreshArchiveProjectionAsync(archive, currentNode?.Path, CancellationToken.None)
                : RefreshArchiveRootOnlyAsync(archive);

        private void DlcRpfMerge_Click(object sender, RoutedEventArgs e)
        {
            var selected = ResolveSelectedArchivePath();
            new DlcMergeWindow(selected) { Owner = this }.Show(); StatusText.Text = "Открыт WPF-инструмент совмещения dlc.rpf";
        }

        private async void CreateRpf_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new SaveFileDialog { Title = "Создать новый RPF", Filter = "RPF archive (*.rpf)|*.rpf", DefaultExt = ".rpf", AddExtension = true };
            if (dialog.ShowDialog(this) != true) return;
            CancelCurrentOperation(); operationCancellation = new CancellationTokenSource(); BeginOperation(true, "Создание RPF…");
            try { await backend.CreateRpfAsync(dialog.FileName, operationCancellation.Token); EndOperation(); await OpenArchiveAsync(dialog.FileName); }
            catch (Exception ex) { ShowError("Не удалось создать RPF", ex); }
            finally { EndOperation(); }
        }

        private async void ReplaceSelected_Click(object sender, RoutedEventArgs e)
        {
            if (!(FileList.SelectedItem is FileRow row) || row.IsContainer || row.Node == null) return;
            var dialog = new OpenFileDialog { Title = "Файл-замена для " + row.Name, Filter = "All files (*.*)|*.*" };
            if (dialog.ShowDialog(this) != true) return;
            if (row.Node.IsPhysicalFile)
            {
                if (MessageBox.Show(this, "Заменить физический файл?\n" + row.Node.SourcePath, "Замена файла", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                await RunPhysicalOperationAsync("Замена " + row.Name, () => Task.Run(() => File.Copy(dialog.FileName, row.Node.SourcePath, true)), row.Name);
                return;
            }
            if (string.IsNullOrEmpty(currentArchivePath)) return;
            await RunMutationAsync("Замена " + row.Name, token => backend.ReplaceAsync(currentArchivePath, row.Path, dialog.FileName, token));
        }

        private async void OpenWithSelected_Click(object sender, RoutedEventArgs e)
        {
            if (!(FileList.SelectedItem is FileRow row) || row.IsContainer || row.Node == null) return;
            if (row.Node.IsPhysicalFile)
            {
                Process.Start(new ProcessStartInfo { FileName = "rundll32.exe", Arguments = "shell32.dll,OpenAs_RunDLL \"" + row.Node.SourcePath + "\"", UseShellExecute = true });
                return;
            }
            if (string.IsNullOrEmpty(currentArchivePath)) return;
            var temp = Path.Combine(Path.GetTempPath(), "RpfExplorerWpf", "OpenWith", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            CancelCurrentOperation(); operationCancellation = new CancellationTokenSource(); BeginOperation(false, "Извлечение " + row.Name + "…");
            try
            {
                var path = await backend.ExtractForPreviewAsync(currentArchivePath, row.Path, temp, operationCancellation.Token);
                Process.Start(new ProcessStartInfo { FileName = "rundll32.exe", Arguments = "shell32.dll,OpenAs_RunDLL \"" + path + "\"", UseShellExecute = true });
                StatusText.Text = "Открыть с помощью: " + row.Name;
            }
            catch (Exception ex) { ShowError("Не удалось открыть файл", ex); }
            finally { EndOperation(); }
        }

        private List<FileRow> GetSelectedFileRows()
        {
            var selectedSet = FileList.SelectedItems.OfType<FileRow>().ToHashSet();
            if (selectedSet.Count == 0) return new List<FileRow>();
            var ordered = FileList.Items.OfType<FileRow>().Where(selectedSet.Contains).ToList();
            return ordered.Count > 0 ? ordered : selectedSet.ToList();
        }

        private string ResolveRowCopyPath(FileRow row)
        {
            if (row == null) return string.Empty;
            if (row.GlobalSearchResult != null)
            {
                return row.Path ?? string.Empty;
            }
            if (row.Node?.IsPhysicalFile == true || row.Node?.IsPhysicalDirectory == true)
            {
                return row.Node.SourcePath ?? row.Path ?? string.Empty;
            }
            if (!string.IsNullOrWhiteSpace(currentArchivePath))
            {
                return BuildFullCompositePath(currentArchivePath, row.Path);
            }
            return row.Path ?? string.Empty;
        }

        private void CopyPath_Click(object sender, RoutedEventArgs e)
        {
            var rows = GetSelectedFileRows();
            if (rows.Count == 0) return;
            var paths = rows.Select(ResolveRowCopyPath).Where(p => !string.IsNullOrEmpty(p)).ToList();
            if (paths.Count == 0) return;
            var copyText = string.Join(Environment.NewLine, paths);
            Clipboard.SetText(copyText);
            StatusText.Text = paths.Count == 1
                ? "Путь скопирован: " + copyText
                : $"Скопировано путей: {paths.Count}";
        }

        private void CopyName_Click(object sender, RoutedEventArgs e)
        {
            var rows = GetSelectedFileRows();
            if (rows.Count == 0) return;
            var names = rows.Select(r => r.Name ?? string.Empty).Where(n => !string.IsNullOrEmpty(n)).ToList();
            if (names.Count == 0) return;
            var copyText = string.Join(Environment.NewLine, names);
            Clipboard.SetText(copyText);
            StatusText.Text = names.Count == 1
                ? "Имя скопировано: " + copyText
                : $"Скопировано имён: {names.Count}";
        }

        private void CopyFileList_Click(object sender, RoutedEventArgs e)
        {
            var rows = SelectedRows();
            if (rows.Count == 0) rows = currentRows;
            if (rows.Count == 0) return;
            Clipboard.SetText(string.Join(Environment.NewLine, rows.Select(row => row.Path ?? row.Name)));
            StatusText.Text = "Скопирован список: " + rows.Count + " элементов";
        }

        private void OpenFileLocation_Click(object sender, RoutedEventArgs e)
        {
            if (!(FileList.SelectedItem is FileRow row)) return;
            string path = null;
            if (row.Node != null)
            {
                path = row.Node.IsPhysicalFile || row.Node.IsPhysicalDirectory
                    ? row.Node.SourcePath
                    : currentArchivePath;
            }
            else if (row.GlobalSearchResult != null)
            {
                path = string.Equals(row.GlobalSearchResult.Type, "physical", StringComparison.OrdinalIgnoreCase)
                    ? row.GlobalSearchResult.Path
                    : row.GlobalSearchResult.Archive;
            }
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                if (File.Exists(path))
                    Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = "/select,\"" + path + "\"", UseShellExecute = true });
                else if (Directory.Exists(path))
                    Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
                StatusText.Text = "Открыто расположение: " + path;
            }
            catch (Exception ex) { ShowError("Не удалось открыть расположение", ex); }
        }

        private void ToggleEditMode_Click(object sender, RoutedEventArgs e)
        {
            editMode = !editMode;
            settings.StartInEditMode = editMode;
            try { settings.Save(); } catch (Exception ex) { AppLog.Write("EDIT MODE SETTINGS SAVE FAIL: " + ex); }
            UpdateEditModeUi();
            StatusText.Text = editMode ? "Режим редактирования включён" : "Режим только чтения включён";
        }

        private void UpdateEditModeUi()
        {
        }

        private void ApplyDebugConsoleVisibility()
        {
            var enabled = settings.EnableDebugConsole;
            AppLog.VerboseLoggingEnabled = enabled;
            var visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            if (DebugConsoleMenuItem != null) DebugConsoleMenuItem.Visibility = visibility;
            if (DebugConsoleSeparator != null) DebugConsoleSeparator.Visibility = visibility;
        }

        private bool RequireEditMode()
        {
            if (editMode) return true;
            StatusText.Text = "Операция изменения недоступна в режиме только чтения";
            return false;
        }

        private async void ImportFile_Click(object sender, RoutedEventArgs e)
        {
            if (!RequireEditMode() || currentNode == null) return;
            await ImportFileIntoTargetAsync(SelectedTargetDirectory());
        }

        private async Task ImportFileIntoTargetAsync(RpfNode target)
        {
            if (target == null || !ConfirmNestedMutation(target)) return;
            var dialog = new OpenFileDialog { Title = "Файл для импорта", Filter = "All files (*.*)|*.*" };
            if (dialog.ShowDialog(this) != true) return;
            if (target.IsPhysicalFile && IsRpfName(target.Name) && File.Exists(target.SourcePath))
            {
                var fileName = Path.GetFileName(dialog.FileName);
                await RunPhysicalArchiveMutationAsync("Импорт " + fileName, target.SourcePath, (staged, token) =>
                    backend.ImportAsync(staged, string.Empty, dialog.FileName, token));
                return;
            }
            if (target.IsPhysicalDirectory)
            {
                var destination = Path.Combine(target.SourcePath, Path.GetFileName(dialog.FileName));
                if (File.Exists(destination) && MessageBox.Show(this, "Файл существует. Заменить?\n" + destination, "Импорт", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                await RunPhysicalOperationAsync("Копирование " + Path.GetFileName(dialog.FileName), () => Task.Run(() => File.Copy(dialog.FileName, destination, true)), Path.GetFileName(destination));
                if (!ReferenceEquals(target, currentNode))
                {
                    await RefreshPhysicalNodeSilentAsync(target);
                }
                return;
            }
            var archivePath = GetArchivePath(target) ?? currentArchivePath;
            if (string.IsNullOrEmpty(archivePath)) return;
            var existing = target.Files.FirstOrDefault(file => string.Equals(file.Name, Path.GetFileName(dialog.FileName), StringComparison.OrdinalIgnoreCase));
            if (existing != null && MessageBox.Show(this, "Файл уже существует и будет заменён:\n" + existing.Path,
                "Подтверждение замены", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            await RunMutationAsync("Импорт " + Path.GetFileName(dialog.FileName),
                token => backend.ImportAsync(archivePath, target.Path, dialog.FileName, token),
                targetArchiveOverride: archivePath);
        }

        private async void ImportDirectory_Click(object sender, RoutedEventArgs e)
        {
            if (!RequireEditMode() || currentNode == null) return;
            var target = SelectedTargetDirectory();
            if (!ConfirmNestedMutation(target)) return;
            var dialog = new OpenFolderDialog { Title = "Каталог для рекурсивного импорта" };
            if (dialog.ShowDialog(this) != true) return;
            if (target.IsPhysicalDirectory)
            {
                var destination = Path.Combine(target.SourcePath, new DirectoryInfo(dialog.FolderName).Name);
                if (Directory.Exists(destination) && MessageBox.Show(this, "Папка существует. Объединить с заменой совпадающих файлов?\n" + destination, "Импорт", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                await RunPhysicalOperationAsync("Копирование каталога", () => Task.Run(() => CopyPhysicalDirectory(dialog.FolderName, destination, true)), Path.GetFileName(destination));
                return;
            }
            if (string.IsNullOrEmpty(currentArchivePath)) return;
            await RunMutationAsync("Импорт каталога " + Path.GetFileName(dialog.FolderName), token =>
                backend.ImportDirectoryAsync(currentArchivePath, target.Path, dialog.FolderName, token));
        }

        private async void ImportXml_Click(object sender, RoutedEventArgs e)
        {
            if (!RequireEditMode() || currentNode == null) return;
            var target = SelectedTargetDirectory();
            if (!ConfirmNestedMutation(target)) return;
            var dialog = new OpenFileDialog
            {
                Title = "CodeWalker XML для импорта",
                Filter = "XML files (*.xml)|*.xml",
                Multiselect = false
            };
            if (dialog.ShowDialog(this) != true) return;
            var targetName = GetXmlImportTargetName(dialog.FileName);

            if (target.IsPhysicalDirectory)
            {
                var destination = Path.Combine(target.SourcePath, targetName);
                if (File.Exists(destination) && MessageBox.Show(this, "Файл существует и будет заменён:\n" + destination,
                    "Импорт XML", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                var temporary = Path.Combine(Path.GetTempPath(), "RpfExplorerWpf", "XmlImport", Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(temporary);
                    await RunPhysicalOperationAsync("Импорт XML " + targetName, async () =>
                    {
                        var converted = await backend.ConvertXmlAsync(dialog.FileName, temporary, CancellationToken.None);
                        File.Copy(converted, destination, true);
                    }, targetName);
                }
                finally { try { if (Directory.Exists(temporary)) Directory.Delete(temporary, true); } catch { } }
                return;
            }

            if (string.IsNullOrEmpty(currentArchivePath)) return;
            var existing = target.Files.FirstOrDefault(file => string.Equals(file.Name, targetName, StringComparison.OrdinalIgnoreCase));
            if (existing != null && MessageBox.Show(this, "Файл существует и будет заменён:\n" + existing.Path,
                "Импорт XML", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            await RunMutationAsync("Импорт XML " + targetName, token =>
                backend.ImportXmlAsync(currentArchivePath, target.Path, dialog.FileName, token));
        }

        private static string GetXmlImportTargetName(string path)
        {
            var name = Path.GetFileName(path);
            var lower = name.ToLowerInvariant();
            if (!lower.EndsWith(".xml", StringComparison.Ordinal)) return name;
            if (lower.IndexOf('.') == lower.LastIndexOf('.')) return name;
            CodeWalker.GameFiles.XmlMeta.GetXMLFormat(lower, out var trimLength);
            return name.Substring(0, name.Length - trimLength);
        }

        private async void CreateYtd_Click(object sender, RoutedEventArgs e)
        {
            if (!RequireEditMode() || currentNode == null) return;
            var target = SelectedTargetDirectory();
            if (!ConfirmNestedMutation(target)) return;
            var prompt = new PromptWindow("Создать YTD", "Имя Texture Dictionary:", "new.ytd") { Owner = this };
            if (prompt.ShowDialog() != true) return;
            var name = prompt.Value.Trim();
            if (!name.EndsWith(".ytd", StringComparison.OrdinalIgnoreCase)) name += ".ytd";
            if (string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(name)) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                MessageBox.Show(this, "Недопустимое имя YTD.", "Создать YTD", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (target.IsPhysicalDirectory)
            {
                var output = Path.Combine(target.SourcePath, name);
                if (File.Exists(output)) { MessageBox.Show(this, "Файл уже существует:\n" + output, "Создать YTD", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
                await RunPhysicalOperationAsync("Создание " + name,
                    () => backend.CreateYtdFileAsync(output, CancellationToken.None), name);
                return;
            }

            if (string.IsNullOrEmpty(currentArchivePath)) return;
            if (target.Files.Any(file => string.Equals(file.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show(this, "YTD с таким именем уже существует.", "Создать YTD", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            await RunMutationAsync("Создание " + name, token => backend.CreateYtdAsync(currentArchivePath, target.Path, name, token));
        }

        private async void DefragmentArchive_Click(object sender, RoutedEventArgs e) =>
            await ExecuteDefragmentArchiveAsync();

        private async Task ExecuteDefragmentArchiveAsync(string explicitArchive = null)
        {
            var archive = explicitArchive ?? ResolveSelectedArchivePath();
            if (archive == null) { StatusText.Text = "Выберите физический RPF или откройте архив"; return; }
            var size = new FileInfo(archive).Length;
            if (MessageBox.Show(this,
                "Архив будет рекурсивно дефрагментирован через проверенную временную копию.\n" +
                "Исходный файл заменится только после повторного открытия и проверки результата.\n\n" +
                Path.GetFileName(archive) + " · " + FormatSize(size) + "\n\nПродолжить?",
                "Дефрагментация RPF", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            var progress = new Progress<string>(message => { BusyText.Text = message; StatusText.Text = message; });
            await RunPhysicalArchiveMutationAsync("Дефрагментация", archive,
                (staged, token) => backend.DefragmentAsync(staged, progress, token));
        }

        private async void CreateDirectory_Click(object sender, RoutedEventArgs e)
        {
            if (!RequireEditMode() || currentNode == null) return;
            await CreateDirectoryInsideTargetAsync(SelectedTargetDirectory());
        }

        private async Task CreateDirectoryInsideTargetAsync(RpfNode target)
        {
            if (target == null) return;
            var prompt = new PromptWindow("Новая папка", "Имя папки:") { Owner = this };
            if (prompt.ShowDialog() != true) return;
            if (target.IsPhysicalDirectory)
            {
                var destination = Path.Combine(target.SourcePath, prompt.Value);
                await RunPhysicalOperationAsync("Создание папки", () => Task.Run(() => Directory.CreateDirectory(destination)), prompt.Value);
                if (!ReferenceEquals(target, currentNode))
                {
                    await RefreshPhysicalNodeSilentAsync(target);
                }
                return;
            }
            var archivePath = target.IsPhysicalFile && IsRpfName(target.Name) && File.Exists(target.SourcePath)
                ? target.SourcePath
                : GetArchivePath(target) ?? currentArchivePath;
            if (string.IsNullOrEmpty(archivePath)) return;
            if (target.IsPhysicalFile && IsRpfName(target.Name) && File.Exists(target.SourcePath))
            {
                await RunPhysicalArchiveMutationAsync("Создание папки", target.SourcePath, (staged, token) =>
                    backend.CreateDirectoryAsync(staged, string.Empty, prompt.Value, token));
                return;
            }
            await RunMutationAsync("Создание папки",
                token => backend.CreateDirectoryAsync(archivePath, target.Path, prompt.Value, token),
                targetArchiveOverride: archivePath);
        }

        private void RenameSelected_Click(object sender, RoutedEventArgs e)
        {
            if (!RequireEditMode() || !(FileList.SelectedItem is FileRow row) || row.Node == null) return;
            if (!ConfirmNestedMutation(row.Node)) return;
            BeginInlineRename(row);
        }

        private void BeginInlineRename(FileRow row)
        {
            if (row == null) return;
            CancelInlineRename();
            FileList.ScrollIntoView(row);
            row.EditingName = row.Name;
            activeInlineRenameRow = row;
            row.IsRenaming = true;
        }

        private void CancelInlineRename()
        {
            if (activeInlineRenameRow != null)
            {
                activeInlineRenameRow.IsRenaming = false;
                activeInlineRenameRow = null;
                TriggerPendingAutoRefresh();
            }
        }

        private void InlineRenameBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (!(sender is TextBox box) || !(e.NewValue is true)) return;
            if (!(box.DataContext is FileRow row) || !ReferenceEquals(row, activeInlineRenameRow)) return;

            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
            {
                if (!ReferenceEquals(row, activeInlineRenameRow) || !box.IsVisible) return;
                box.Focus();
                Keyboard.Focus(box);
                var text = box.Text ?? string.Empty;
                var selectStemOnly = !row.IsContainer || IsRpfName(row.Name);
                if (selectStemOnly)
                {
                    var lastDot = text.LastIndexOf('.');
                    if (lastDot > 0)
                    {
                        box.Select(0, lastDot);
                        return;
                    }
                }
                box.SelectAll();
            }));
        }

        private void InlineRenameBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter || e.Key == Key.Tab)
            {
                e.Handled = true;
                _ = CommitInlineRenameAsync(sender as TextBox);
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CancelInlineRename();
                FileList.Focus();
            }
        }

        private void InlineRenameBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            _ = CommitInlineRenameAsync(sender as TextBox);
        }

        private async Task CommitInlineRenameAsync(TextBox box)
        {
            if (inlineRenameCommitInFlight || activeInlineRenameRow == null) return;
            var row = activeInlineRenameRow;
            var newName = (box?.Text ?? row.EditingName ?? string.Empty).Trim();
            activeInlineRenameRow = null;
            row.IsRenaming = false;

            if (string.IsNullOrWhiteSpace(newName) || string.Equals(newName, row.Name, StringComparison.Ordinal))
            {
                return;
            }
            if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || newName == "." || newName == "..")
            {
                StatusText.Text = "Недопустимое имя файла: " + newName;
                return;
            }

            inlineRenameCommitInFlight = true;
            try
            {
                if (row.Node.IsPhysicalFile || row.Node.IsPhysicalDirectory)
                {
                    var destination = Path.Combine(Path.GetDirectoryName(row.Node.SourcePath) ?? string.Empty, newName);
                    await RunPhysicalOperationAsync("Переименование " + row.Name, () => Task.Run(() =>
                    {
                        if (row.Node.IsPhysicalDirectory) Directory.Move(row.Node.SourcePath, destination);
                        else File.Move(row.Node.SourcePath, destination);
                    }), newName);
                    return;
                }
                if (string.IsNullOrEmpty(currentArchivePath)) return;
                await RunMutationAsync("Переименование " + row.Name, token =>
                    backend.RenameAsync(currentArchivePath, row.Path, newName, token));
            }
            finally
            {
                inlineRenameCommitInFlight = false;
                TriggerPendingAutoRefresh();
            }
        }

        private async void DeleteSelected_Click(object sender, RoutedEventArgs e)
        {
            if (operationRunning) return;
            var rows = SelectedRows();
            if (!RequireEditMode() || rows.Count == 0) return;
            if (!ConfirmNestedMutation(rows[0].Node)) return;
            var physical = rows.All(row => row.Node.IsPhysicalFile || row.Node.IsPhysicalDirectory);
            var detail = physical ? "Выбранные элементы будут перемещены в корзину Windows." : rows.Any(row => row.IsContainer) ? "Выбранные папки и всё их содержимое будут удалены." : "Выбранные файлы будут удалены из архива.";
            if (settings.ConfirmDelete && MessageBox.Show(this, detail + "\n\nЭлементов: " + rows.Count, physical ? "Удаление" : "Удаление из RPF",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            if (physical)
            {
                var paths = rows.Select(row => row.Node.SourcePath).ToArray();
                await RunPhysicalOperationAsync("Удаление " + rows.Count + " элементов", () => Task.Run(() => RecycleSelectedPaths(paths)));
                return;
            }
            if (string.IsNullOrEmpty(currentArchivePath)) return;
            var selectedPaths = rows.Select(row => NormalizeRpfPath(row.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var roots = rows.Where(row => !HasSelectedAncestor(NormalizeRpfPath(row.Path), selectedPaths)).ToList();
            var progress = MutationProgress();
            await RunMutationAsync("Удаление " + roots.Count + " элементов", token =>
                backend.DeleteManyAsync(currentArchivePath, roots.Select(row => row.Path), progress, token), true);
        }

        private static bool HasSelectedAncestor(string path, HashSet<string> selectedPaths)
        {
            for (var separator = path.LastIndexOf('\\'); separator > 0; separator = path.LastIndexOf('\\', separator - 1))
            {
                if (selectedPaths.Contains(path.Substring(0, separator))) return true;
            }
            return false;
        }

        private static void RecycleSelectedPaths(string[] paths)
        {
            // SHFileOperation's path list accepts ordinary fully qualified Windows paths only.
            if (paths.Length <= 1 || paths.Any(path => string.IsNullOrEmpty(path) || path.Length >= 260 ||
                !Path.IsPathFullyQualified(path) || path.StartsWith("\\\\", StringComparison.Ordinal) ||
                path.IndexOfAny(new[] { '\0', '*', '?' }) >= 0))
            {
                DeletePhysicalSourcesToRecycle(paths);
                return;
            }

            const uint delete = 3;
            const ushort silent = 0x0004, noConfirmation = 0x0010, allowUndo = 0x0040,
                noErrorUi = 0x0400, warnPermanent = 0x4000;
            var sourceList = Marshal.StringToHGlobalUni(string.Join("\0", paths) + '\0');
            try
            {
                var operation = new ShellFileOperation
                {
                    Function = delete,
                    Source = sourceList,
                    Flags = silent | noConfirmation | allowUndo | noErrorUi | warnPermanent
                };
                var result = SHFileOperationW(ref operation);
                if (result != 0 || operation.Aborted)
                    throw new IOException($"Windows не завершила перемещение всех элементов в корзину (код 0x{result:X}).");
            }
            finally { Marshal.FreeHGlobal(sourceList); }
        }

        [DllImport("shell32.dll", ExactSpelling = true)]
        private static extern int SHFileOperationW(ref ShellFileOperation operation);

        [StructLayout(LayoutKind.Sequential)]
        private struct ShellFileOperation
        {
            public IntPtr Window;
            public uint Function;
            public IntPtr Source;
            public IntPtr Destination;
            public ushort Flags;
            [MarshalAs(UnmanagedType.Bool)] public bool Aborted;
            public IntPtr NameMappings;
            public IntPtr ProgressTitle;
        }

        private void CopyEntries_Click(object sender, RoutedEventArgs e)
        {
            copiedEntries.Clear(); copiedEntries.AddRange(SelectedRows());
            copiedArchivePath = currentArchivePath;
            copiedEntriesCut = false;
            if (copiedEntries.Count == 0) return;
            try
            {
                var data = new DataObject();
                var physical = copiedEntries.Where(row => row.Node.IsPhysicalFile || row.Node.IsPhysicalDirectory).Select(row => row.Node.SourcePath).ToArray();
                if (physical.Length == copiedEntries.Count) data.SetData(DataFormats.FileDrop, physical);
                data.SetData(DataFormats.Text, string.Join(Environment.NewLine, copiedEntries.Select(row => row.Node.IsPhysicalFile || row.Node.IsPhysicalDirectory ? row.Node.SourcePath : row.Path)));
                data.SetData("RPFExplorer.EntryPaths", copiedEntries.Select(row => row.Path).ToArray());
                Clipboard.SetDataObject(data, true);
            }
            catch (Exception ex) { AppLog.Write("CLIPBOARD COPY FAIL: " + ex.Message); }
            StatusText.Text = "Скопировано элементов: " + copiedEntries.Count;
        }

        private void CutEntries_Click(object sender, RoutedEventArgs e)
        {
            CopyEntries_Click(sender, e);
            if (copiedEntries.Count == 0) return;
            copiedEntriesCut = true;
            StatusText.Text = "Вырезано элементов: " + copiedEntries.Count;
        }

        private async void PasteEntries_Click(object sender, RoutedEventArgs e)
        {
            if (!RequireEditMode() || currentNode == null) return;
            var target = SelectedTargetDirectory();
            if (copiedEntries.Count == 0 && Clipboard.ContainsFileDropList())
            {
                var clipboardPaths = Clipboard.GetFileDropList().Cast<string>().Where(path => File.Exists(path) || Directory.Exists(path)).ToArray();
                if (clipboardPaths.Length > 0)
                {
                    if (target.IsPhysicalDirectory) await PastePhysicalPathsAsync(clipboardPaths, target, false);
                    else if (!string.IsNullOrEmpty(currentArchivePath))
                    {
                        var policy = ChooseConflictPolicy(target, clipboardPaths);
                        if (policy == null) return;
                        await RunMutationAsync("Импорт из буфера: " + clipboardPaths.Length, token =>
                            backend.ImportManyAsync(currentArchivePath, target.Path, clipboardPaths, policy, MutationProgress(), token), true);
                    }
                    return;
                }
            }
            if (copiedEntries.Count == 0) { StatusText.Text = "Буфер обмена пуст"; return; }
            if (!ConfirmNestedMutation(target)) return;
            var snapshot = copiedEntries.ToList();
            var sourceArchive = copiedArchivePath;
            var cut = copiedEntriesCut;
            var physicalSources = snapshot.All(row => row.Node.IsPhysicalFile || row.Node.IsPhysicalDirectory);
            if (physicalSources)
            {
                var paths = snapshot.Select(row => row.Node.SourcePath).ToArray();
                if (target.IsPhysicalDirectory)
                {
                    if (await PastePhysicalPathsAsync(paths, target, cut) && cut) ClearInternalClipboard();
                }
                else if (!string.IsNullOrEmpty(currentArchivePath))
                {
                    var policy = ChooseConflictPolicy(target, paths);
                    if (policy == null) return;
                    var imported = await RunMutationAsync("Импорт " + paths.Length + " элементов", token =>
                        backend.ImportManyAsync(currentArchivePath, target.Path, paths, policy, MutationProgress(), token), true);
                    if (imported && cut)
                    {
                        DeletePhysicalSourcesToRecycle(paths);
                        ClearInternalClipboard();
                    }
                }
                return;
            }
            if (string.IsNullOrEmpty(sourceArchive)) { StatusText.Text = "Источник RPF больше не доступен"; return; }
            if (target.IsPhysicalDirectory)
            {
                if (operationRunning) return;
                CancelCurrentOperation(); operationCancellation = new CancellationTokenSource(); BeginOperation(false, "Извлечение " + snapshot.Count + " элементов…");
                try
                {
                    foreach (var row in snapshot)
                    {
                        var selector = row.IsContainer ? row.Path.TrimEnd('\\') + "\\*" : row.Path;
                        await backend.ExtractAsync(sourceArchive, selector, target.SourcePath, operationCancellation.Token);
                    }
                    await RefreshPhysicalProjectionAsync();
                    StatusText.Text = "Вставлено из RPF: " + snapshot.Count;
                    EndOperation();
                    if (cut)
                    {
                        var deleted = await RunMutationAsync("Завершение перемещения", token =>
                            backend.DeleteManyAsync(sourceArchive, snapshot.Select(row => row.Path), MutationProgress(), token), true);
                        if (deleted) ClearInternalClipboard();
                    }
                }
                catch (Exception ex) { ShowError("Вставка из RPF не выполнена", ex); }
                finally { if (operationRunning) EndOperation(); }
                return;
            }
            if (string.IsNullOrEmpty(currentArchivePath)) return;
            if (cut && string.Equals(sourceArchive, currentArchivePath, StringComparison.OrdinalIgnoreCase) &&
                snapshot.All(row => string.Equals(row.Path.Substring(0, Math.Max(0, row.Path.LastIndexOf('\\'))), target.Path, StringComparison.OrdinalIgnoreCase)))
            { ClearInternalClipboard(); return; }
            var pastePolicy = ChooseConflictPolicy(target, snapshot.Select(row => row.Name));
            if (pastePolicy == null) return;
            var pasted = await RunMutationAsync("Вставка " + snapshot.Count + " элементов", async token =>
            {
                var temp = Path.Combine(Path.GetTempPath(), "RpfExplorerWpfPaste", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(temp);
                try
                {
                    var sources = new List<string>();
                    foreach (var row in snapshot)
                    {
                        if (row.IsContainer)
                        {
                            var extractedDirectory = Path.Combine(temp, SanitizePhysicalName(row.Name));
                            Directory.CreateDirectory(extractedDirectory);
                            await backend.ExtractAsync(sourceArchive, row.Path.TrimEnd('\\') + "\\*", extractedDirectory, token);
                            sources.Add(extractedDirectory);
                        }
                        else sources.Add(await backend.ExtractForPreviewAsync(sourceArchive, row.Path, temp, token));
                    }
                    return cut
                        ? await backend.MoveManyAsync(sourceArchive, currentArchivePath, target.Path, snapshot.Select(row => row.Path).ToArray(), sources, pastePolicy, MutationProgress(), token)
                        : await backend.ImportManyAsync(currentArchivePath, target.Path, sources, pastePolicy, MutationProgress(), token);
                }
                finally { try { Directory.Delete(temp, true); } catch { } }
            }, true);
            if (pasted && cut)
            {
                if (!string.Equals(sourceArchive, currentArchivePath, StringComparison.OrdinalIgnoreCase)) await RefreshArchiveRootOnlyAsync(sourceArchive);
                ClearInternalClipboard();
            }
        }

        private string ChooseConflictPolicy(RpfNode target, IEnumerable<string> sourcePathsOrNames)
        {
            var existing = new HashSet<string>(target.Directories.Concat(target.Files).Select(node => node.Name), StringComparer.OrdinalIgnoreCase);
            var names = sourcePathsOrNames.Select(value => Path.GetFileName((value ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))).ToArray();
            var conflicts = names.Count(existing.Contains);
            if (conflicts == 0) return "replace";
            var dialog = new ConflictResolutionWindow(conflicts, target.Path) { Owner = this };
            return dialog.ShowDialog() == true ? dialog.Policy : null;
        }

        private IProgress<string> MutationProgress() => new Progress<string>(line =>
        {
            if (line.StartsWith("[mutation-progress] ", StringComparison.Ordinal)) line = line.Substring(20);
            BusyText.Text = line;
        });

        private async Task<bool> PastePhysicalPathsAsync(IReadOnlyList<string> paths, RpfNode target, bool move)
        {
            if (target?.IsPhysicalDirectory != true || !Directory.Exists(target.SourcePath)) return false;
            var conflicts = paths.Count(path => File.Exists(Path.Combine(target.SourcePath, Path.GetFileName(path))) || Directory.Exists(Path.Combine(target.SourcePath, Path.GetFileName(path))));
            var policy = "replace";
            if (conflicts > 0)
            {
                var dialog = new ConflictResolutionWindow(conflicts, target.SourcePath) { Owner = this };
                if (dialog.ShowDialog() != true) return false;
                policy = dialog.Policy;
            }
            var overwrite = policy == "replace";
            return await RunPhysicalOperationAsync((move ? "Перемещение " : "Вставка ") + paths.Count + " элементов", () => Task.Run(() =>
            {
                foreach (var source in paths)
                {
                    var destination = Path.Combine(target.SourcePath, Path.GetFileName(source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
                    if (!overwrite && (File.Exists(destination) || Directory.Exists(destination))) continue;
                    if (Directory.Exists(source)) CopyPhysicalDirectory(source, destination, overwrite);
                    else File.Copy(source, destination, overwrite);
                }
                if (move) DeletePhysicalSourcesToRecycle(paths);
            }));
        }

        private static void DeletePhysicalSourcesToRecycle(IEnumerable<string> paths)
        {
            foreach (var path in paths)
            {
                if (Directory.Exists(path)) Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                else if (File.Exists(path)) Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            }
        }

        private void ClearInternalClipboard()
        {
            copiedEntries.Clear(); copiedArchivePath = null; copiedEntriesCut = false;
            StatusText.Text = "Перемещение завершено";
        }

        private static void CopyPhysicalDirectory(string source, string destination, bool overwrite)
        {
            source = Path.GetFullPath(source).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            destination = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (destination.StartsWith(source, StringComparison.OrdinalIgnoreCase)) throw new IOException("Нельзя копировать папку внутрь самой себя.");
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.EnumerateFiles(source)) File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite);
            foreach (var directory in Directory.EnumerateDirectories(source)) CopyPhysicalDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)), overwrite);
        }

        private bool ConfirmNestedMutation(RpfNode node)
        {
            if (!settings.ConfirmNestedRpfMutation) return true;
            for (var current = node; current != null; current = current.Parent)
            {
                if (current.Type != "rpf") continue;
                return MessageBox.Show(this,
                    "Вы изменяете вложенный RPF. Это может переместить данные и изменить размер родительского архива.\n\nПродолжить?",
                    "Вложенный RPF", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
            }
            return true;
        }

        private async Task<bool> RunMutationAsync(
            string title,
            Func<CancellationToken, Task<string>> mutation,
            bool cancellable = false,
            string targetArchiveOverride = null)
        {
            if (operationRunning) { StatusText.Text = "Дождитесь завершения текущей операции"; return false; }
            var succeeded = false;
            var restorePath = currentNode?.Path;
            var archive = targetArchiveOverride ?? currentArchivePath;
            var writeTimer = Stopwatch.StartNew();
            CancelCurrentOperation();
            operationCancellation = new CancellationTokenSource();
            BeginOperation(true, title + "…", cancellable);
            try
            {
                await mutation(operationCancellation.Token);
                writeTimer.Stop();
                StatusText.Text = title + " завершено, обновление…";
                EndOperation();
                await RefreshArchiveProjectionAsync(archive, restorePath, CancellationToken.None);
                StatusText.Text = title + " завершено · " + TimeLabel(writeTimer.Elapsed);
                succeeded = true;
            }
            catch (OperationCanceledException) { StatusText.Text = "Операция отменена"; }
            catch (Exception ex)
            {
                EndOperation();
                try { await RefreshArchiveProjectionAsync(archive, restorePath); }
                catch { }
                ShowError(title + " выполнено частично или завершилось ошибкой", ex);
            }
            finally { EndOperation(); }
            return succeeded;
        }

        private async Task RefreshArchiveProjectionAsync(string archivePath, string restorePath, CancellationToken? refreshToken = null)
        {
            if (string.IsNullOrWhiteSpace(archivePath)) return;
            await backend.InvalidateBrowseCacheAsync(archivePath, CancellationToken.None);
            try
            {
                if (File.Exists(archivePath))
                {
                    var fi = new FileInfo(archivePath);
                    watchedArchiveLength = fi.Length;
                    watchedArchiveStampTicks = fi.LastWriteTimeUtc.Ticks;
                }
            }
            catch { }

            var owner = currentNode;
            while (owner != null && (!rootArchivePaths.TryGetValue(owner, out var mapped) || !string.Equals(mapped, archivePath, StringComparison.OrdinalIgnoreCase))) owner = owner.Parent;
            if (owner == null)
            {
                owner = currentNode;
                while (owner != null && !(owner.IsPhysicalFile && string.Equals(owner.SourcePath, archivePath, StringComparison.OrdinalIgnoreCase))) owner = owner.Parent;
                if (owner != null) rootArchivePaths[owner] = archivePath;
            }
            if (owner == null) owner = rootArchivePaths.FirstOrDefault(pair => string.Equals(pair.Value, archivePath, StringComparison.OrdinalIgnoreCase)).Key;
            if (owner == null) { await OpenArchiveAsync(archivePath, restorePath, true); return; }

            var expandedPaths = settings.HighlightActiveTreePath && treeNodeMap.TryGetValue(owner, out var ownerTreeBefore)
                ? CaptureExpandedTreePaths(ownerTreeBefore)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var loaded = await backend.BrowseAsync(archivePath, null, new Progress<string>(text => BusyText.Text = text), refreshToken ?? operationCancellation?.Token ?? CancellationToken.None);
            owner.ApplyChildrenFrom(loaded);
            if (treeNodeMap.TryGetValue(owner, out var ownerTree))
            {
                if (ownerTree.HasMaterializedChildren || expandedPaths.Contains(NormalizeRpfPath(owner.Path)))
                {
                    await RefreshTreeNodeChildrenIfMaterializedAsync(owner);
                }
                else
                {
                    ownerTree.SyncPlaceholder();
                }
            }

            if (expandedPaths.Count > 0)
            {
                await RestoreExpandedTreePathsAsync(owner, expandedPaths, CancellationToken.None);
            }

            var isViewingThisArchive = currentNode != null && IsDescendantNode(currentNode, owner);
            if (!isViewingThisArchive)
            {
                UpdateAutoWatcher();
                return;
            }

            currentArchivePath = archivePath;
            var normalizedRestore = NormalizeRpfPath(restorePath);
            RpfNode target = null;
            if (!string.IsNullOrWhiteSpace(normalizedRestore))
            {
                var candidatePath = normalizedRestore;
                while (!string.IsNullOrWhiteSpace(candidatePath))
                {
                    target = await FindDescendantPathAsync(owner, candidatePath);
                    if (target != null) break;
                    var slash = candidatePath.LastIndexOf('\\');
                    if (slash <= 0) break;
                    candidatePath = candidatePath.Substring(0, slash);
                }
            }
            target ??= owner;
            if (!target.IsLoaded)
            {
                await EnsureNodeLoadedAsync(target, CancellationToken.None);
            }

            var query = SearchBox?.Text?.Trim() ?? string.Empty;
            var prepared = await Task.Run(() => PrepareFileView(target, query, activeSortProperty, activeSortDirection, settings.ShowThumbnails));
            CommitNavigationAtomic(target, archivePath, prepared, addHistory: false, selectTree: true);
        }

        private async Task RefreshArchiveRootOnlyAsync(string archivePath)
        {
            if (string.IsNullOrWhiteSpace(archivePath)) return;
            await backend.InvalidateBrowseCacheAsync(archivePath, CancellationToken.None);
            var owner = rootArchivePaths.FirstOrDefault(pair => string.Equals(pair.Value, archivePath, StringComparison.OrdinalIgnoreCase)).Key;
            if (owner == null) return;
            var expandedPaths = treeNodeMap.TryGetValue(owner, out var ownerTree)
                ? CaptureExpandedTreePaths(ownerTree)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var loaded = await backend.BrowseAsync(archivePath, null, null, CancellationToken.None);
            owner.ApplyChildrenFrom(loaded);
            await RefreshTreeNodeChildrenIfMaterializedAsync(owner);
            await RestoreExpandedTreePathsAsync(owner, expandedPaths, CancellationToken.None);
        }

        internal static HashSet<string> CaptureExpandedTreePaths(ExplorerTreeNode rootTree)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (rootTree == null) return result;
            var stack = new Stack<ExplorerTreeNode>();
            stack.Push(rootTree);
            while (stack.Count > 0)
            {
                var current = stack.Pop();
                if (current == null || current.IsPlaceholder || current.Node == null) continue;
                if (current.IsExpanded)
                {
                    result.Add(NormalizeRpfPath(current.Node.Path));
                    foreach (var child in current.Children)
                    {
                        stack.Push(child);
                    }
                }
            }
            return result;
        }

        private async Task RestoreExpandedTreePathsAsync(RpfNode rootRpf, HashSet<string> expandedPaths, CancellationToken token)
        {
            if (rootRpf == null || expandedPaths == null || expandedPaths.Count == 0) return;
            var ordered = expandedPaths
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .OrderBy(p => p.Count(c => c == '\\'))
                .ThenBy(p => p.Length)
                .ToList();

            foreach (var path in ordered)
            {
                if (token.IsCancellationRequested) return;
                var target = await FindDescendantPathAsync(rootRpf, path);
                if (target == null) continue;
                if (!target.IsLoaded)
                {
                    await EnsureNodeLoadedAsync(target, token);
                }
                if (!treeNodeMap.TryGetValue(target, out var treeNode) || treeNode.IsPlaceholder) continue;
                if (!treeNode.HasMaterializedChildren && target.IsLoaded)
                {
                    var children = await Task.Run(() => treeNode.BuildDirectChildren(DisplayName, GetNodeIconKey), token);
                    ApplyBuiltChildrenToTreeNode(treeNode, children);
                }
                if (!treeNode.IsExpanded)
                {
                    treeNode.SetExpandedSilently(true);
                }
            }
        }

        private async Task RefreshPhysicalNodeSilentAsync(RpfNode dirNode)
        {
            if (dirNode?.IsPhysicalDirectory != true || !Directory.Exists(dirNode.SourcePath)) return;
            var expandedPaths = treeNodeMap.TryGetValue(dirNode, out var tree)
                ? CaptureExpandedTreePaths(tree)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var loaded = await Task.Run(() => RpfNode.FromPhysicalDirectory(dirNode.SourcePath, dirNode.Name));
            dirNode.ApplyChildrenFrom(loaded);
            await RefreshTreeNodeChildrenIfMaterializedAsync(dirNode);
            await RestoreExpandedTreePathsAsync(dirNode, expandedPaths, CancellationToken.None);
        }

        private void UpdateAutoWatcher()
        {
            var nextTarget = (string)null;
            var nextIsArchive = false;

            if (!string.IsNullOrEmpty(currentArchivePath) && File.Exists(currentArchivePath))
            {
                nextTarget = currentArchivePath;
                nextIsArchive = true;
            }
            else if (currentNode?.IsPhysicalDirectory == true && !string.IsNullOrWhiteSpace(currentNode.SourcePath) && Directory.Exists(currentNode.SourcePath))
            {
                nextTarget = currentNode.SourcePath;
                nextIsArchive = false;
            }

            if (string.Equals(watchedTargetPath, nextTarget, StringComparison.OrdinalIgnoreCase) &&
                watchedIsArchiveFile == nextIsArchive)
            {
                if (nextIsArchive && nextTarget != null)
                {
                    try
                    {
                        var fi = new FileInfo(nextTarget);
                        watchedArchiveLength = fi.Length;
                        watchedArchiveStampTicks = fi.LastWriteTimeUtc.Ticks;
                    }
                    catch { }
                }
                return;
            }

            DisposeAutoWatcher();
            watchedTargetPath = nextTarget;
            watchedIsArchiveFile = nextIsArchive;
            if (string.IsNullOrEmpty(nextTarget)) return;

            try
            {
                if (nextIsArchive)
                {
                    var dir = Path.GetDirectoryName(nextTarget);
                    var fileName = Path.GetFileName(nextTarget);
                    if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(fileName) || !Directory.Exists(dir)) return;
                    try
                    {
                        var fi = new FileInfo(nextTarget);
                        watchedArchiveLength = fi.Length;
                        watchedArchiveStampTicks = fi.LastWriteTimeUtc.Ticks;
                    }
                    catch { }
                    activeDirWatcher = new FileSystemWatcher(dir, fileName)
                    {
                        IncludeSubdirectories = false,
                        InternalBufferSize = 65536,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite | NotifyFilters.CreationTime
                    };
                }
                else
                {
                    activeDirWatcher = new FileSystemWatcher(nextTarget)
                    {
                        IncludeSubdirectories = false,
                        InternalBufferSize = 65536,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite | NotifyFilters.CreationTime
                    };
                }

                activeDirWatcher.Created += Watcher_FsChanged;
                activeDirWatcher.Deleted += Watcher_FsChanged;
                activeDirWatcher.Changed += Watcher_FsChanged;
                activeDirWatcher.Renamed += Watcher_FsRenamed;
                activeDirWatcher.Error += Watcher_FsError;
                activeDirWatcher.EnableRaisingEvents = true;
            }
            catch (Exception ex)
            {
                AppLog.Write("AUTO WATCHER INIT SKIPPED: " + ex.Message);
                DisposeAutoWatcher();
            }

            UpdatePhysicalPollState(nextIsArchive, nextTarget);
        }

        private void UpdatePhysicalPollState(bool isArchive, string targetPath)
        {
            if (physicalPollTimer == null) return;
            var shouldPoll = !isArchive && !string.IsNullOrEmpty(targetPath) && Directory.Exists(targetPath);
            if (shouldPoll && !physicalPollTimer.IsEnabled) physicalPollTimer.Start();
            else if (!shouldPoll && physicalPollTimer.IsEnabled) physicalPollTimer.Stop();
        }

        private void DisposeAutoWatcher()
        {
            physicalPollTimer?.Stop();
            watchedTargetPath = null;
            watchedIsArchiveFile = false;
            var watcher = activeDirWatcher;
            activeDirWatcher = null;
            if (watcher == null) return;
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Created -= Watcher_FsChanged;
                watcher.Deleted -= Watcher_FsChanged;
                watcher.Changed -= Watcher_FsChanged;
                watcher.Renamed -= Watcher_FsRenamed;
                watcher.Error -= Watcher_FsError;
                watcher.Dispose();
            }
            catch { }
        }

        private static bool IsTransientWatchName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            return name.StartsWith(".rpf-tool-", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains(".wpf-copy-", StringComparison.OrdinalIgnoreCase) ||
                   name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith("~$", StringComparison.OrdinalIgnoreCase);
        }

        private void Watcher_FsChanged(object sender, FileSystemEventArgs e)
        {
            if (IsTransientWatchName(e?.Name)) return;
            ScheduleAutoRefresh();
        }

        private void Watcher_FsRenamed(object sender, RenamedEventArgs e)
        {
            if (IsTransientWatchName(e?.Name) && IsTransientWatchName(e?.OldName)) return;
            ScheduleAutoRefresh();
        }

        private void Watcher_FsError(object sender, ErrorEventArgs e) => ScheduleAutoRefresh();

        private void ScheduleAutoRefresh()
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
            Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
            {
                if (autoRefreshTimer == null) return;
                if (!autoRefreshTimer.IsEnabled)
                {
                    autoRefreshTimer.Start();
                }
            }));
        }

        private void TriggerPendingAutoRefresh()
        {
            if (!pendingAutoRefresh || autoRefreshTimer == null) return;
            pendingAutoRefresh = false;
            autoRefreshTimer.Stop();
            autoRefreshTimer.Start();
        }

        private void MainWindow_Activated(object sender, EventArgs e)
        {
            if (!operationRunning && activeInlineRenameRow == null && !inlineRenameCommitInFlight)
            {
                _ = PerformSmartAutoRefreshAsync();
            }
        }

        private void PhysicalPollTimer_Tick(object sender, EventArgs e)
        {
            if (WindowState == WindowState.Minimized || !IsVisible) return;
            if (autoRefreshInFlight || operationRunning || activeInlineRenameRow != null || inlineRenameCommitInFlight || Mouse.Captured != null) return;
            if (currentNode?.IsPhysicalDirectory == true && string.IsNullOrEmpty(currentArchivePath))
            {
                _ = PerformSmartAutoRefreshAsync();
            }
        }

        private void AutoRefreshTimer_Tick(object sender, EventArgs e)
        {
            autoRefreshTimer?.Stop();
            if (operationRunning || activeInlineRenameRow != null || inlineRenameCommitInFlight || Mouse.Captured != null)
            {
                pendingAutoRefresh = true;
                return;
            }
            _ = PerformSmartAutoRefreshAsync();
        }

        internal async Task PerformSmartAutoRefreshAsync()
        {
            if (autoRefreshInFlight || operationRunning || currentNode == null || activeInlineRenameRow != null || inlineRenameCommitInFlight)
            {
                return;
            }

            autoRefreshInFlight = true;
            try
            {
                if (!string.IsNullOrEmpty(currentArchivePath) && File.Exists(currentArchivePath))
                {
                    var archive = currentArchivePath;
                    long currentLen;
                    long currentTicks;
                    try
                    {
                        var fi = new FileInfo(archive);
                        currentLen = fi.Length;
                        currentTicks = fi.LastWriteTimeUtc.Ticks;
                    }
                    catch { return; }

                    if (watchedIsArchiveFile &&
                        string.Equals(watchedTargetPath, archive, StringComparison.OrdinalIgnoreCase) &&
                        currentLen == watchedArchiveLength &&
                        currentTicks == watchedArchiveStampTicks)
                    {
                        return;
                    }

                    watchedArchiveLength = currentLen;
                    watchedArchiveStampTicks = currentTicks;
                    await RefreshArchiveProjectionAsync(archive, currentNode?.Path);
                    return;
                }

                if (currentNode.IsPhysicalDirectory && !string.IsNullOrWhiteSpace(currentNode.SourcePath) && Directory.Exists(currentNode.SourcePath))
                {
                    var targetNode = currentNode;
                    var dirPath = targetNode.SourcePath;
                    var dirName = targetNode.Name;
                    var loaded = await Task.Run(() => RpfNode.FromPhysicalDirectory(dirPath, dirName));

                    if (SamePhysicalEntries(targetNode.Directories, loaded.Directories) &&
                        SamePhysicalEntries(targetNode.Files, loaded.Files))
                    {
                        return;
                    }
                    if (!ReferenceEquals(currentNode, targetNode) || operationRunning || activeInlineRenameRow != null || inlineRenameCommitInFlight)
                    {
                        pendingAutoRefresh = true;
                        return;
                    }

                    var selectedNames = FileList.SelectedItems.OfType<FileRow>()
                        .Select(r => r.Name)
                        .Where(n => !string.IsNullOrWhiteSpace(n))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    fileListScrollViewer ??= FindVisualChildren<ScrollViewer>(FileList).FirstOrDefault();
                    var scrollOffset = fileListScrollViewer?.VerticalOffset ?? 0.0;

                    var expandedPaths = treeNodeMap.TryGetValue(targetNode, out var dirTree)
                        ? CaptureExpandedTreePaths(dirTree)
                        : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    targetNode.ApplyChildrenFrom(loaded);
                    await RefreshTreeNodeChildrenIfMaterializedAsync(targetNode);
                    await RestoreExpandedTreePathsAsync(targetNode, expandedPaths, CancellationToken.None);

                    var query = SearchBox?.Text?.Trim() ?? string.Empty;
                    var prepared = await Task.Run(() => PrepareFileView(targetNode, query, activeSortProperty, activeSortDirection, settings.ShowThumbnails));
                    if (!ReferenceEquals(currentNode, targetNode)) return;
                    ApplyAutoRefreshedView(targetNode, prepared, selectedNames, scrollOffset);
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("AUTO REFRESH SKIPPED: " + ex.Message);
            }
            finally
            {
                autoRefreshInFlight = false;
            }
        }

        private void ApplyAutoRefreshedView(
            RpfNode node,
            PreparedFileView prepared,
            HashSet<string> selectedNames,
            double scrollOffset)
        {
            ApplyPreparedFileView(prepared);
            StatusText.Text = prepared.AllRows.Count + " объектов · " + node.Path;

            if (selectedNames != null && selectedNames.Count > 0)
            {
                foreach (var row in currentRows)
                {
                    if (selectedNames.Contains(row.Name))
                    {
                        FileList.SelectedItems.Add(row);
                    }
                }
            }

            if (scrollOffset > 0.5)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    fileListScrollViewer ??= FindVisualChildren<ScrollViewer>(FileList).FirstOrDefault();
                    fileListScrollViewer?.ScrollToVerticalOffset(scrollOffset);
                }));
            }
        }

        private static bool SamePhysicalEntries(List<RpfNode> previous, List<RpfNode> current)
        {
            if (previous.Count != current.Count) return false;
            for (var index = 0; index < previous.Count; index++)
            {
                var oldEntry = previous[index];
                var newEntry = current[index];
                if (!string.Equals(oldEntry.Name, newEntry.Name, StringComparison.Ordinal) ||
                    oldEntry.Size != newEntry.Size || oldEntry.LastWriteTimeUtc != newEntry.LastWriteTimeUtc) return false;
            }
            return true;
        }

        private async Task<RpfNode> FindDescendantPathAsync(RpfNode start, string target)
        {
            if (string.IsNullOrWhiteSpace(target)) return start;
            var normalizedTarget = NormalizeRpfPath(target);
            var queue = new Queue<RpfNode>(); queue.Enqueue(start);
            while (queue.Count > 0)
            {
                var node = queue.Dequeue();
                var nodeNorm = NormalizeRpfPath(node.Path);
                if (string.Equals(nodeNorm, normalizedTarget, StringComparison.OrdinalIgnoreCase)) return node;
                if (!node.IsLoaded && normalizedTarget.StartsWith(nodeNorm + "\\", StringComparison.OrdinalIgnoreCase))
                    await EnsureNodeLoadedAsync(node);
                foreach (var child in node.Directories.Concat(node.Files.Where(file => file.IsContainer)))
                {
                    var childNorm = NormalizeRpfPath(child.Path);
                    if (string.Equals(normalizedTarget, childNorm, StringComparison.OrdinalIgnoreCase) ||
                        normalizedTarget.StartsWith(childNorm + "\\", StringComparison.OrdinalIgnoreCase))
                    {
                        queue.Enqueue(child);
                    }
                }
            }
            return null;
        }

        private void Window_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = HasDroppedRpf(e.Data) || CanImportDrop(e.Data) || CanPhysicalDrop(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private async void Window_Drop(object sender, DragEventArgs e)
        {
            var files = (string[])e.Data.GetData(DataFormats.FileDrop);
            var dropTarget = SelectedTargetDirectory();
            if (dropTarget?.IsPhysicalDirectory == true && files != null && files.Length > 0)
            {
                await PastePhysicalPathsAsync(files, dropTarget, false);
                return;
            }
            if (HasDroppedRpf(e.Data)) { await OpenArchiveAsync(files[0]); return; }
            if (!CanImportDrop(e.Data) || !RequireEditMode() || currentNode == null) return;
            var target = FileList.SelectedItem is FileRow selected && selected.IsContainer && selected.Node != null ? selected.Node : currentNode;
            if (!ConfirmNestedMutation(target)) return;
            var policy = ChooseConflictPolicy(target, files);
            if (policy == null) return;
            await RunMutationAsync("Drag-and-drop импорт", token =>
                backend.ImportManyAsync(currentArchivePath, target.Path, files, policy, MutationProgress(), token), true);
        }

        private static bool HasDroppedRpf(IDataObject data)
        {
            if (!data.GetDataPresent(DataFormats.FileDrop)) return false;
            var files = data.GetData(DataFormats.FileDrop) as string[];
            return files != null && files.Length == 1 && File.Exists(files[0]) &&
                   (files[0].EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) || files[0].EndsWith(".rpf.template", StringComparison.OrdinalIgnoreCase));
        }

        private bool CanImportDrop(IDataObject data)
        {
            if (!editMode || string.IsNullOrEmpty(currentArchivePath) || !data.GetDataPresent(DataFormats.FileDrop)) return false;
            var paths = data.GetData(DataFormats.FileDrop) as string[];
            return paths != null && paths.Length > 0 && paths.All(path => File.Exists(path) || Directory.Exists(path));
        }

        private bool CanPhysicalDrop(IDataObject data)
        {
            if (SelectedTargetDirectory()?.IsPhysicalDirectory != true || !data.GetDataPresent(DataFormats.FileDrop)) return false;
            var paths = data.GetData(DataFormats.FileDrop) as string[];
            return paths != null && paths.Length > 0 && paths.All(path => File.Exists(path) || Directory.Exists(path));
        }

        private static bool IsNonItemViewportControl(DependencyObject source)
        {
            while (source != null)
            {
                if (source is System.Windows.Controls.Primitives.ScrollBar ||
                    source is System.Windows.Controls.Primitives.Thumb ||
                    source is System.Windows.Controls.Primitives.RepeatButton ||
                    source is System.Windows.Controls.Primitives.ToggleButton ||
                    source is GridViewColumnHeader)
                {
                    return true;
                }
                if (source is Border b && string.Equals(b.Name, "GroupHeaderBar", StringComparison.Ordinal))
                {
                    return true;
                }
                if (source is ListViewItem) return false;
                source = WpfTreeHelper.GetParent(source);
            }
            return false;
        }

        private static ListViewItem FindClickedListViewItem(DependencyObject source)
        {
            while (source != null)
            {
                if (source is ListViewItem item) return item;
                source = WpfTreeHelper.GetParent(source);
            }
            return null;
        }

        private void FileList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            fileDragArmed = false;
            marqueeArmed = false;
            pendingSingleSelectItem = null;
            if (e.ClickCount >= 2 || operationRunning) return;
            var dep = e.OriginalSource as DependencyObject;
            if (WpfTreeHelper.FindParent<TextBox>(dep) != null) return;
            if (IsNonItemViewportControl(dep)) return;

            var pos = e.GetPosition(FileList);
            var hitItem = FindClickedListViewItem(dep);
            if (hitItem == null)
            {
                // Empty space drag -> marquee selection box
                marqueeStart = pos;
                marqueeAdditive = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
                if (!marqueeAdditive && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
                {
                    FileList.SelectedItems.Clear();
                }
                marqueeInitialSelection = new HashSet<object>(FileList.SelectedItems.Cast<object>());
                marqueeArmed = true;
                e.Handled = true;
                return;
            }

            var nameColWidth = NameColumn?.ActualWidth ?? 0;
            if (!hitItem.IsSelected && nameColWidth > 40 && pos.X > nameColWidth)
            {
                // Clicking empty columns on an unselected row can either select (on click) or start marquee (on drag)
                marqueeStart = pos;
                marqueeAdditive = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
                marqueeInitialSelection = marqueeAdditive
                    ? new HashSet<object>(FileList.SelectedItems.Cast<object>())
                    : new HashSet<object>();
                marqueeArmed = true;
                return;
            }

            if (hitItem.IsSelected && FileList.SelectedItems.Count > 1 && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0)
            {
                pendingSingleSelectItem = FileList.ItemContainerGenerator.ItemFromContainer(hitItem);
                e.Handled = true;
                FileList.Focus();
            }

            dragStartPoint = pos;
            fileDragArmed = true;
        }

        private void FileList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (pendingSingleSelectItem != null && fileDragArmed && pendingSingleSelectItem != DependencyProperty.UnsetValue)
            {
                FileList.SelectedItems.Clear();
                FileList.SelectedItem = pendingSingleSelectItem;
            }
            pendingSingleSelectItem = null;
            fileDragArmed = false;
            StopMarqueeSelection();
        }

        private void FileList_LostMouseCapture(object sender, MouseEventArgs e)
        {
            pendingSingleSelectItem = null;
            fileDragArmed = false;
            StopMarqueeSelection();
        }

        private void StopMarqueeSelection()
        {
            marqueeArmed = false;
            if (marqueeActive)
            {
                marqueeActive = false;
                if (MarqueeRect != null) MarqueeRect.Visibility = Visibility.Collapsed;
                if (FileList.IsMouseCaptured) FileList.ReleaseMouseCapture();
            }
        }

        private double GetFileListHeaderHeight()
        {
            var presenter = FindVisualChildren<GridViewHeaderRowPresenter>(FileList).FirstOrDefault();
            return presenter != null && presenter.ActualHeight > 0 ? presenter.ActualHeight : 28.0;
        }

        private void UpdateMarqueeSelection(Point current)
        {
            if (MarqueeRect == null) return;
            var minY = GetFileListHeaderHeight();
            var maxX = Math.Max(0, FileList.ActualWidth);
            var maxY = Math.Max(minY, FileList.ActualHeight);

            // Auto-scroll gently if pointer moves past bottom or into header
            fileListScrollViewer ??= FindVisualChildren<ScrollViewer>(FileList).FirstOrDefault();
            if (fileListScrollViewer != null)
            {
                if (current.Y > maxY - 12 && fileListScrollViewer.VerticalOffset < fileListScrollViewer.ScrollableHeight)
                {
                    fileListScrollViewer.ScrollToVerticalOffset(fileListScrollViewer.VerticalOffset + 1);
                }
                else if (current.Y < minY + 10 && fileListScrollViewer.VerticalOffset > 0)
                {
                    fileListScrollViewer.ScrollToVerticalOffset(Math.Max(0, fileListScrollViewer.VerticalOffset - 1));
                }
            }

            var cx = Math.Clamp(current.X, 0.0, maxX);
            var cy = Math.Clamp(current.Y, minY, maxY);
            var sy = Math.Clamp(marqueeStart.Y, minY, maxY);
            var x = Math.Min(marqueeStart.X, cx);
            var y = Math.Min(sy, cy);
            var w = Math.Abs(cx - marqueeStart.X);
            var h = Math.Abs(cy - sy);

            Canvas.SetLeft(MarqueeRect, x);
            Canvas.SetTop(MarqueeRect, y);
            MarqueeRect.Width = w;
            MarqueeRect.Height = h;
            if (MarqueeRect.Visibility != Visibility.Visible) MarqueeRect.Visibility = Visibility.Visible;

            var selRect = new Rect(x, y, Math.Max(1.0, w), Math.Max(1.0, h));
            foreach (var container in FindVisualChildren<ListViewItem>(FileList))
            {
                if (!container.IsVisible || container.ActualHeight <= 0 || container.ActualWidth <= 0) continue;
                var itemData = FileList.ItemContainerGenerator.ItemFromContainer(container);
                if (itemData == null || itemData == DependencyProperty.UnsetValue) continue;

                Point topLeft;
                try { topLeft = container.TranslatePoint(new Point(0, 0), FileList); }
                catch { continue; }
                var itemRect = new Rect(topLeft, new Size(container.ActualWidth, container.ActualHeight));
                var hits = selRect.IntersectsWith(itemRect);
                var shouldSelect = marqueeAdditive
                    ? (marqueeInitialSelection.Contains(itemData) ? !hits : hits)
                    : hits;

                if (shouldSelect && !FileList.SelectedItems.Contains(itemData))
                {
                    FileList.SelectedItems.Add(itemData);
                }
                else if (!shouldSelect && FileList.SelectedItems.Contains(itemData))
                {
                    FileList.SelectedItems.Remove(itemData);
                }
            }
        }

        private async void FileList_MouseMove(object sender, MouseEventArgs e)
        {
            if (marqueeArmed && !outboundDragRunning && !operationRunning)
            {
                if (e.LeftButton != MouseButtonState.Pressed)
                {
                    StopMarqueeSelection();
                    return;
                }
                var cur = e.GetPosition(FileList);
                if (!marqueeActive)
                {
                    if (Math.Abs(cur.X - marqueeStart.X) < 6.0 && Math.Abs(cur.Y - marqueeStart.Y) < 6.0)
                    {
                        return;
                    }
                    marqueeActive = true;
                    FileList.CaptureMouse();
                }
                UpdateMarqueeSelection(cur);
                e.Handled = true;
                return;
            }

            if (!fileDragArmed || outboundDragRunning || e.LeftButton != MouseButtonState.Pressed || operationRunning) return;
            var point = e.GetPosition(FileList);
            var minDx = Math.Max(SystemParameters.MinimumHorizontalDragDistance, 12.0);
            var minDy = Math.Max(SystemParameters.MinimumVerticalDragDistance, 12.0);
            if (Math.Abs(point.X - dragStartPoint.X) < minDx &&
                Math.Abs(point.Y - dragStartPoint.Y) < minDy) return;
            fileDragArmed = false;
            pendingSingleSelectItem = null;
            var rows = SelectedRows();
            if (rows.Count == 0) return;
            outboundDragRunning = true;
            string staging = null;
            try
            {
                string[] paths;
                if (rows.All(row => row.Node.IsPhysicalFile || row.Node.IsPhysicalDirectory))
                {
                    paths = rows.Select(row => row.Node.SourcePath).ToArray();
                }
                else
                {
                    if (string.IsNullOrEmpty(currentArchivePath)) return;
                    staging = Path.Combine(Path.GetTempPath(), "RpfExplorerWpfDrag", Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(staging);
                    var materialized = new List<string>();
                    operationCancellation = new CancellationTokenSource();
                    BeginOperation(false, "Подготовка " + rows.Count + " элементов для перетаскивания…");
                    for (var i = 0; i < rows.Count; i++)
                    {
                        materialized.Add(await MaterializeDragRowAsync(rows[i], staging, i, operationCancellation.Token));
                    }
                    paths = materialized.ToArray();
                    EndOperation();
                }
                if (Mouse.LeftButton != MouseButtonState.Pressed)
                {
                    StatusText.Text = "Перетаскивание отменено";
                    return;
                }
                var data = new DataObject(DataFormats.FileDrop, paths);
                DragDrop.DoDragDrop(FileList, data, DragDropEffects.Copy);
                StatusText.Text = "Передано элементов: " + paths.Length;
            }
            catch (OperationCanceledException) { StatusText.Text = "Перетаскивание отменено"; }
            catch (Exception ex) { ShowError("Не удалось подготовить перетаскивание", ex); }
            finally
            {
                if (operationRunning) EndOperation();
                outboundDragRunning = false;
                if (!string.IsNullOrWhiteSpace(staging))
                {
                    var toDelete = staging;
                    _ = Task.Delay(TimeSpan.FromMinutes(2)).ContinueWith(_ =>
                    {
                        try { Directory.Delete(toDelete, true); } catch { }
                    });
                }
            }
        }

        private async Task<string> MaterializeDragRowAsync(FileRow row, string staging, int index, CancellationToken token)
        {
            var safeName = SanitizePhysicalName(row.Name);
            var targetPath = MakeUniqueStagingTarget(staging, safeName);
            var isNestedRpf = row.Node?.Type == "rpf" || IsRpfName(row.Name);

            if (!isNestedRpf && row.IsContainer)
            {
                var rawDir = Path.Combine(staging, "_raw_" + index);
                Directory.CreateDirectory(rawDir);
                var extractedAny = true;
                try
                {
                    await backend.ExtractAsync(currentArchivePath, row.Path.TrimEnd('\\') + "\\*", rawDir, token);
                }
                catch
                {
                    extractedAny = false;
                }

                var sourceFolder = extractedAny ? ResolveExtractedFolder(rawDir, row.Path, row.Name) : null;
                if (!string.IsNullOrEmpty(sourceFolder) && Directory.Exists(sourceFolder))
                {
                    try
                    {
                        Directory.Move(sourceFolder, targetPath);
                    }
                    catch
                    {
                        CopyDirectoryRecursive(sourceFolder, targetPath);
                    }
                }
                else
                {
                    Directory.CreateDirectory(targetPath);
                }
                try { if (Directory.Exists(rawDir)) Directory.Delete(rawDir, true); } catch { }
                return targetPath;
            }

            var rawFileDir = Path.Combine(staging, "_file_" + index);
            Directory.CreateDirectory(rawFileDir);
            var extractedFile = await backend.ExtractForPreviewAsync(currentArchivePath, row.Path, rawFileDir, token);
            try
            {
                File.Move(extractedFile, targetPath);
            }
            catch
            {
                File.Copy(extractedFile, targetPath, true);
            }
            try { if (Directory.Exists(rawFileDir)) Directory.Delete(rawFileDir, true); } catch { }
            return targetPath;
        }

        private static string MakeUniqueStagingTarget(string stagingDir, string fileOrFolderName)
        {
            var candidate = Path.Combine(stagingDir, fileOrFolderName);
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
            var stem = Path.GetFileNameWithoutExtension(fileOrFolderName);
            var ext = Path.GetExtension(fileOrFolderName);
            for (var n = 2; n < 1000; n++)
            {
                var alt = Path.Combine(stagingDir, $"{stem}_{n}{ext}");
                if (!File.Exists(alt) && !Directory.Exists(alt)) return alt;
            }
            return Path.Combine(stagingDir, Guid.NewGuid().ToString("N") + "_" + fileOrFolderName);
        }

        private static string ResolveExtractedFolder(string rawDir, string rowPath, string rowName)
        {
            var segments = NormalizeRpfPath(rowPath)
                .Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length > 0)
            {
                var exact = Path.Combine(new[] { rawDir }.Concat(segments).ToArray());
                if (Directory.Exists(exact)) return exact;
                if (segments.Length > 1)
                {
                    var withoutRoot = Path.Combine(new[] { rawDir }.Concat(segments.Skip(1)).ToArray());
                    if (Directory.Exists(withoutRoot)) return withoutRoot;
                }
            }

            var cur = rawDir;
            for (var depth = 0; depth < 16; depth++)
            {
                var subDirs = Directory.GetDirectories(cur);
                var subFiles = Directory.GetFiles(cur);
                if (subFiles.Length == 0 && subDirs.Length == 1)
                {
                    cur = subDirs[0];
                    if (string.Equals(Path.GetFileName(cur), rowName, StringComparison.OrdinalIgnoreCase))
                    {
                        return cur;
                    }
                    continue;
                }
                break;
            }
            return Directory.Exists(cur) && !string.Equals(cur, rawDir, StringComparison.OrdinalIgnoreCase)
                ? cur
                : null;
        }

        private static void CopyDirectoryRecursive(string sourceDir, string destinationDir)
        {
            Directory.CreateDirectory(destinationDir);
            foreach (var file in Directory.GetFiles(sourceDir))
            {
                File.Copy(file, Path.Combine(destinationDir, Path.GetFileName(file)), true);
            }
            foreach (var dir in Directory.GetDirectories(sourceDir))
            {
                CopyDirectoryRecursive(dir, Path.Combine(destinationDir, Path.GetFileName(dir)));
            }
        }

        private static string SanitizePhysicalName(string name)
        {
            foreach (var character in Path.GetInvalidFileNameChars()) name = name.Replace(character, '_');
            return string.IsNullOrWhiteSpace(name) ? "RPF item" : name;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            hwndSource = HwndSource.FromVisual(this) as HwndSource;
            hwndSource?.AddHook(WndProcHook);
        }

        private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_NCXBUTTONDOWN = 0x00AB;
            const int WM_NCXBUTTONUP = 0x00AC;
            const int WM_XBUTTONDOWN = 0x020B;
            const int WM_XBUTTONUP = 0x020C;
            const int WM_APPCOMMAND = 0x0319;
            const int XBUTTON1 = 1;
            const int XBUTTON2 = 2;
            const int APPCOMMAND_BROWSER_BACKWARD = 1;
            const int APPCOMMAND_BROWSER_FORWARD = 2;

            if (msg == WM_XBUTTONDOWN || msg == WM_NCXBUTTONDOWN)
            {
                var xbtn = (int)((wParam.ToInt64() >> 16) & 0xFFFF);
                if (xbtn == XBUTTON1)
                {
                    TriggerMouseBack();
                    handled = true;
                    return (IntPtr)1;
                }
                if (xbtn == XBUTTON2)
                {
                    TriggerMouseForward();
                    handled = true;
                    return (IntPtr)1;
                }
            }
            else if (msg == WM_XBUTTONUP || msg == WM_NCXBUTTONUP)
            {
                var xbtn = (int)((wParam.ToInt64() >> 16) & 0xFFFF);
                if (xbtn == XBUTTON1 || xbtn == XBUTTON2)
                {
                    handled = true;
                    return (IntPtr)1;
                }
            }
            else if (msg == WM_APPCOMMAND)
            {
                var cmd = (int)((lParam.ToInt64() >> 16) & 0x0FFF);
                if (cmd == APPCOMMAND_BROWSER_BACKWARD)
                {
                    if (Environment.TickCount64 - Volatile.Read(ref lastMouseNavTick) > 150)
                        TriggerMouseBack();
                    handled = true;
                    return (IntPtr)1;
                }
                if (cmd == APPCOMMAND_BROWSER_FORWARD)
                {
                    if (Environment.TickCount64 - Volatile.Read(ref lastMouseNavTick) > 150)
                        TriggerMouseForward();
                    handled = true;
                    return (IntPtr)1;
                }
            }

            return IntPtr.Zero;
        }

        private void TriggerMouseBack()
        {
            Volatile.Write(ref lastMouseNavTick, Environment.TickCount64);
            Back_Click(this, new RoutedEventArgs());
        }

        private void TriggerMouseForward()
        {
            Volatile.Write(ref lastMouseNavTick, Environment.TickCount64);
            Forward_Click(this, new RoutedEventArgs());
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.BrowserBack) { TriggerMouseBack(); e.Handled = true; return; }
            if (e.Key == Key.BrowserForward) { TriggerMouseForward(); e.Handled = true; return; }
            var editingText = Keyboard.FocusedElement is TextBox;
            if (editingText && Keyboard.Modifiers == ModifierKeys.Control && (e.Key == Key.C || e.Key == Key.V || e.Key == Key.X || e.Key == Key.A)) return;
            if (editingText) return;
            TryHandleShortcut(sender, e);
        }

        private bool TryHandleShortcut(object sender, KeyEventArgs e)
        {
            bool Matches(string command) => ExplorerKeyBindings.Matches(e, ExplorerKeyBindings.GetGesture(settings, command));
            if (Matches("Refresh")) { Refresh_Click(sender, e); e.Handled = true; return true; }
            if (Matches("Back") || Matches("BackspaceBack")) { Back_Click(sender, e); e.Handled = true; return true; }
            if (Matches("Forward")) { Forward_Click(sender, e); e.Handled = true; return true; }
            if (Matches("Up")) { Up_Click(sender, e); e.Handled = true; return true; }
            if (Matches("FocusAddress") ||
                (e.KeyboardDevice.Modifiers == ModifierKeys.Control && e.Key == Key.L) ||
                (e.KeyboardDevice.Modifiers == ModifierKeys.Alt && (e.SystemKey == Key.D || e.Key == Key.D)))
            { BeginAddressEdit(); e.Handled = true; return true; }
            if (Matches("SearchAll")) { OpenRecursiveSearch(true); e.Handled = true; return true; }
            if (Matches("OpenSelected")) { OpenSelected_Click(sender, e); e.Handled = true; return true; }
            if (Matches("Rename")) { RenameSelected_Click(sender, e); e.Handled = true; return true; }
            if (Matches("Delete")) { DeleteSelected_Click(sender, e); e.Handled = true; return true; }
            if (Matches("OpenArchive")) { OpenArchive_Click(sender, e); e.Handled = true; return true; }
            if (Matches("Extract")) { ExtractSelected_Click(sender, e); e.Handled = true; return true; }
            if (Matches("Copy")) { CopyEntries_Click(sender, e); e.Handled = true; return true; }
            if (Matches("Cut")) { CutEntries_Click(sender, e); e.Handled = true; return true; }
            if (Matches("Paste")) { PasteEntries_Click(sender, e); e.Handled = true; return true; }
            if (Matches("SelectAll")) { FileList.SelectAll(); e.Handled = true; return true; }
            if (Matches("CreateDirectory")) { CreateDirectory_Click(sender, e); e.Handled = true; return true; }
            if (Matches("ImportFile")) { ImportFile_Click(sender, e); e.Handled = true; return true; }
            if (Matches("ImportXml")) { ImportXml_Click(sender, e); e.Handled = true; return true; }
            if (e.KeyboardDevice.Modifiers == ModifierKeys.Control && e.Key == Key.OemComma) { Settings_Click(sender, e); e.Handled = true; return true; }
            if (Matches("Cancel") && operationRunning) { CancelCurrentOperation(); e.Handled = true; return true; }
            return false;
        }

        private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (SearchHistoryPopup.IsOpen && !SearchBox.IsMouseOver && !SearchHistoryContent.IsMouseOver)
                SearchHistoryPopup.IsOpen = false;

            if (e.ChangedButton == MouseButton.XButton1)
            {
                if (Environment.TickCount64 - Volatile.Read(ref lastMouseNavTick) > 80)
                    TriggerMouseBack();
                e.Handled = true;
            }
            else if (e.ChangedButton == MouseButton.XButton2)
            {
                if (Environment.TickCount64 - Volatile.Read(ref lastMouseNavTick) > 80)
                    TriggerMouseForward();
                e.Handled = true;
            }
        }

        private void Window_PreviewMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.XButton1 || e.ChangedButton == MouseButton.XButton2)
            {
                e.Handled = true;
            }
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2) ToggleMaximize();
            else if (e.LeftButton == MouseButtonState.Pressed) DragMove();
        }

        private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
        private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();
        private void Close_Click(object sender, RoutedEventArgs e) => Close();
        private void ToggleMaximize() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

        private void SetBusy(bool busy, string text)
        {
            StatusText.Text = text;
            BusyText.Text = text;
            UiAnimations.AnimateOverlayVisibility(BusyOverlay, busy, BusyOverlayCard);
            Mouse.OverrideCursor = busy ? Cursors.Wait : null;
        }

        private void BeginOperation(bool write, string text, bool cancellable = false)
        {
            operationStartedAt = Stopwatch.GetTimestamp();
            operationRunning = true;
            operationIsWrite = write && !cancellable;
            CancelOperationButton.Visibility = write && !cancellable ? Visibility.Collapsed : Visibility.Visible;
            SetBusy(true, text);
        }

        private void EndOperation()
        {
            if (operationRunning && operationStartedAt != 0)
                StatusText.Text += " · " + TimeLabel(Stopwatch.GetElapsedTime(operationStartedAt));
            operationStartedAt = 0;
            operationRunning = false;
            operationIsWrite = false;
            SetBusy(false, StatusText.Text);
            TriggerPendingAutoRefresh();
        }

        private void CancelOperation_Click(object sender, RoutedEventArgs e)
        {
            if (operationRunning && !operationIsWrite) operationCancellation?.Cancel();
        }

        private void CancelCurrentOperation()
        {
            operationCancellation?.Cancel();
            operationCancellation?.Dispose();
            operationCancellation = null;
        }

        private void ShowError(string title, Exception exception)
        {
            StatusText.Text = title;
            AppLog.Write(title + ": " + exception);
            MessageBox.Show(this, exception.Message + "\n\nЛог:\n" + AppLog.Path, title, MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private static string DisplayName(RpfNode node) => string.IsNullOrWhiteSpace(node.Name) ? "/" : node.Name;
        private static bool IsModelExtension(string name)
        {
            switch (Path.GetExtension(name).ToLowerInvariant())
            {
                case ".ydr": case ".ydd": case ".yft": return true;
                default: return false;
            }
        }

        private static bool IsStructuredExtension(string name)
        {
            var lowerName = (name ?? string.Empty).ToLowerInvariant();
            if (lowerName.EndsWith("heightmap.dat", StringComparison.OrdinalIgnoreCase) ||
                lowerName.EndsWith("heightmapheistisland.dat", StringComparison.OrdinalIgnoreCase) ||
                lowerName.EndsWith("cache_y.dat", StringComparison.OrdinalIgnoreCase)) return true;
            switch (Path.GetExtension(lowerName))
            {
                // These formats all have a Core MetaXml reader and a matching
                // convert-xml writer.  The structured shell supplies the shared
                // XML editor/save-back surface while retaining typed visualizers
                // for the formats that already have one.
                case ".ymap": case ".ytyp": case ".ybn": case ".ynv": case ".ypt": case ".ycd":
                case ".ymt": case ".pso": case ".cut":
                case ".ynd": case ".yed": case ".yld": case ".yfd": case ".mrf": case ".ypdb": return true;
                default: return false;
            }
        }

        private void ShowUnsupportedFormat(string path, string name, Action openRaw = null)
        {
            var window = new UnsupportedFormatWindow(path, name, openRaw) { Owner = this };
            window.Show();
            StatusText.Text = "Нет WPF viewer для " + name + " · доступен raw/hex preview";
        }

        private static bool IsImageExtension(string name)
        {
            switch (Path.GetExtension(name).ToLowerInvariant())
            {
                case ".png": case ".jpg": case ".jpeg": case ".bmp": case ".gif":
                case ".tif": case ".tiff": case ".ico": case ".dds": return true;
                default: return false;
            }
        }

        private static bool IsDistantLightsFile(string name)
        {
            var lower = (name ?? string.Empty).ToLowerInvariant();
            return lower.EndsWith("distantlights.dat") || lower.EndsWith("distantlights_hd.dat");
        }
        private static string FormatSize(long size)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            var value = (double)Math.Max(0, size);
            var unit = 0;
            while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
            return value.ToString(value >= 100 ? "0" : "0.##") + " " + units[unit];
        }

        private enum ExportMode { Extract, ExtractRaw, Xml, Audio }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            RememberSearch();
            RememberCurrentFolderSelection();
            try
            {
                var bounds = WindowState == WindowState.Normal
                    ? new Rect(Left, Top, ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : Height)
                    : RestoreBounds;
                if (double.IsFinite(bounds.Left) && double.IsFinite(bounds.Top) &&
                    double.IsFinite(bounds.Width) && double.IsFinite(bounds.Height) &&
                    bounds.Width >= MinWidth && bounds.Height >= MinHeight)
                {
                    settings.WindowLeft = bounds.Left;
                    settings.WindowTop = bounds.Top;
                    settings.WindowWidth = bounds.Width;
                    settings.WindowHeight = bounds.Height;
                }
                settings.Maximized = WindowState == WindowState.Maximized;
                if (double.IsFinite(TreeColumn.ActualWidth) && TreeColumn.ActualWidth >= 120)
                {
                    settings.TreeWidth = TreeColumn.ActualWidth;
                }
                SaveVisibleColumnsToSettings();
                var pinnedSet = new HashSet<string>(
                    (settings.Favorites ?? new List<string>()).Where(p => !string.IsNullOrWhiteSpace(p)),
                    StringComparer.OrdinalIgnoreCase);
                settings.OpenRoots = treeRoots.Select(item => item.Node)
                    .Where(root => root != null && !ReferenceEquals(root, gtaRootNode))
                    .Select(root => rootArchivePaths.TryGetValue(root, out var archive) && !string.IsNullOrEmpty(archive) ? archive : root.SourcePath)
                    .Where(path => !string.IsNullOrWhiteSpace(path) && pinnedSet.Contains(path) && (File.Exists(path) || Directory.Exists(path)))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                settings.Save();
            }
            catch (Exception ex) { AppLog.Write("SETTINGS SAVE FAIL: " + ex); }
        }

        protected override void OnClosed(EventArgs e)
        {
            Activated -= MainWindow_Activated;
            DisposeAutoWatcher();
            if (hwndSource != null)
            {
                hwndSource.RemoveHook(WndProcHook);
                hwndSource = null;
            }
            if (physicalPollTimer != null)
            {
                physicalPollTimer.Stop();
                physicalPollTimer.Tick -= PhysicalPollTimer_Tick;
                physicalPollTimer = null;
            }
            if (autoRefreshTimer != null)
            {
                autoRefreshTimer.Stop();
                autoRefreshTimer.Tick -= AutoRefreshTimer_Tick;
                autoRefreshTimer = null;
            }
            CancelAndDisposeAsync(ref startupRestoreCancellation);
            CancelAndDisposeAsync(ref navigationCancellation);
            foreach (var cts in treeExpansionCancellations.Values)
            {
                try { cts.Cancel(); cts.Dispose(); } catch { }
            }
            treeExpansionCancellations.Clear();
            CancelAndDisposeAsync(ref folderSizeCancellation);
            CancelAndDisposeAsync(ref thumbnailCancellation);
            CancelAndDisposeAsync(ref inspectorPreviewCancellation);
            CancelAndDisposeAsync(ref globalSearchCancellation);
            CancelAndDisposeAsync(ref localFilterCancellation);
            CancelCurrentOperation();
            backend.Dispose();
            base.OnClosed(e);
        }

        private sealed class FileRow : INotifyPropertyChanged
        {
            public string Name { get; private set; }
            public string Type { get; private set; }
            private string size;
            private long sizeBytes;
            public string Size { get => size; private set { size = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Size))); } }
            public long SizeBytes { get => sizeBytes; private set { sizeBytes = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SizeBytes))); } }
            public string Path { get; private set; }
            public RpfNode Node { get; private set; }
            public RpfSearchResult GlobalSearchResult { get; private set; }
            public bool IsContainer { get; private set; }
            public string Category { get; private set; }
            public int CategoryOrder { get; private set; }
            public string ExtensionLabel { get; private set; }
            public string Attributes { get; private set; }
            public string ModifiedText { get; private set; }
            public long ModifiedTicks { get; private set; }
            public ImageSource Icon { get; private set; }
            public string IconPath => GetExplorerIconPath(Node == null ? "file" : GetNodeIconKey(Node));
            public bool IsYtd { get; private set; }
            public bool IsArchive { get; private set; }
            public string ArchiveEncryption { get; private set; }
            private CancellationToken? archiveEncryptionLoadToken;
            private ImageSource textureThumbnail;
            private CancellationToken? thumbnailLoadToken;
            private bool showThumbnail = true;
            private bool isRenaming;
            private string editingName;
            public ImageSource TextureThumbnail => textureThumbnail;
            public bool HasTextureThumbnail => textureThumbnail != null;
            public bool ShowThumbnail { get => showThumbnail; set { if (showThumbnail == value) return; showThumbnail = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowThumbnail))); } }
            public bool IsRenaming { get => isRenaming; set { if (isRenaming == value) return; isRenaming = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRenaming))); } }
            public string EditingName { get => editingName; set { if (string.Equals(editingName, value, StringComparison.Ordinal)) return; editingName = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(EditingName))); } }
            public event PropertyChangedEventHandler PropertyChanged;

            public bool TryBeginArchiveEncryptionLoad(CancellationToken token)
            {
                if (ArchiveEncryption != null || token.IsCancellationRequested || archiveEncryptionLoadToken == token) return false;
                archiveEncryptionLoadToken = token;
                return true;
            }

            public void SetArchiveEncryption(string value)
            {
                if (value is not ("AES" or "OPEN" or "NG")) return;
                ArchiveEncryption = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ArchiveEncryption)));
            }

            public bool TryBeginThumbnailLoad(CancellationToken token)
            {
                if (token.IsCancellationRequested || thumbnailLoadToken == token) return false;
                thumbnailLoadToken = token;
                return true;
            }

            public void SetTextureThumbnail(ImageSource value)
            {
                textureThumbnail = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TextureThumbnail)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasTextureThumbnail)));
            }

            public static FileRow FromSearchResult(RpfSearchResult result, bool showThumbnail)
            {
                var name = string.IsNullOrWhiteSpace(result?.Name) ? System.IO.Path.GetFileName(result?.Path ?? "") : result.Name;
                var isPhysical = string.Equals(result?.Type, "physical", StringComparison.OrdinalIgnoreCase);
                var isPhysicalDir = isPhysical && (result?.Size ?? 0) <= 0 && !System.IO.Path.HasExtension(name) && Directory.Exists(result.Path);
                var isRpf = IsRpfName(name);
                var isDir = string.Equals(result?.Type, "directory", StringComparison.OrdinalIgnoreCase) || isPhysicalDir;
                var isContainer = isDir || isRpf;
                var type = GetFileTypeLabel(name, isDir, isRpf);
                var category = GetCategory(name, type, isDir, isRpf);
                var iconKey = isRpf ? "rpf" : isDir ? "folder" : (name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ? "xml" : (name.EndsWith(".ydd", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".ydr", StringComparison.OrdinalIgnoreCase) ? "drawable" : (name.EndsWith(".yft", StringComparison.OrdinalIgnoreCase) ? "fragment" : "file")));
                var displayPath = BuildFullCompositePath(result?.Archive, result?.Path);
                return new FileRow
                {
                    Name = name,
                    Path = displayPath,
                    GlobalSearchResult = result,
                    Type = type,
                    IsContainer = isContainer,
                    IsArchive = isRpf && !isDir,
                    Category = category,
                    CategoryOrder = GetCategoryOrderFromCategory(category),
                    ExtensionLabel = isDir ? "DIR" : System.IO.Path.GetExtension(name).TrimStart('.').ToUpperInvariant(),
                    Attributes = isRpf ? "RPF7 Archive" : (isDir ? "Directory" : (IsGtaResource(name) ? "Resource" : "File")),
                    ModifiedText = "—",
                    ModifiedTicks = 0,
                    IsYtd = name.EndsWith(".ytd", StringComparison.OrdinalIgnoreCase),
                    ShowThumbnail = showThumbnail,
                    Icon = ExplorerIconCache.Get(iconKey),
                    sizeBytes = result?.Size ?? 0,
                    size = isDir && (result?.Size ?? 0) <= 0 ? "<ПАПКА>" : FormatSize(result?.Size ?? 0)
                };
            }

            public static FileRow FromNode(RpfNode node)
            {
                var name = DisplayName(node);
                var isRpf = node.Type == "rpf" || IsRpfName(node.Name);
                var isContainer = node?.IsContainer == true;
                var isFolder = !isRpf && (node?.Type == "dir" || node?.IsPhysicalDirectory == true || isContainer);
                var type = GetFileTypeLabel(node.Name, isFolder, isRpf);
                var category = GetCategory(name, type, isFolder, isRpf);
                var attrs = BuildAttributesText(node, isFolder, isRpf);
                var modified = ResolveModifiedText(node.LastWriteTimeUtc, out var modTicks);
                return new FileRow
                {
                    Name = name,
                    Path = node.Path,
                    Node = node,
                    Type = type,
                    IsContainer = isContainer || isFolder,
                    IsArchive = isRpf && node.Type != "dir" && !node.IsPhysicalDirectory,
                    Category = category,
                    CategoryOrder = GetCategoryOrderFromCategory(category),
                    ExtensionLabel = isFolder ? "DIR" : System.IO.Path.GetExtension(name).TrimStart('.').ToUpperInvariant(),
                    Attributes = attrs,
                    ModifiedText = modified,
                    ModifiedTicks = modTicks,
                    IsYtd = name.EndsWith(".ytd", StringComparison.OrdinalIgnoreCase),
                    Icon = ExplorerIconCache.Get(node == null ? "file" : GetNodeIconKey(node)),
                    sizeBytes = node.Size,
                    size = node.IsPhysicalDirectory && node.Size <= 0 ? "<ПАПКА>" : FormatSize(node.Size)
                };
            }

            private static string BuildAttributesText(RpfNode node, bool isFolder, bool isRpf)
            {
                if (node == null) return "—";
                if (isRpf) return "RPF7 Archive";
                if (isFolder) return node.IsPhysicalDirectory ? "Directory" : "RPF Directory";
                if (IsGtaResource(node.Name)) return "Resource";
                return node.IsPhysicalFile ? "File" : "RPF Entry";
            }

            private static string ResolveModifiedText(DateTime? lastWriteTimeUtc, out long ticks)
            {
                ticks = 0;
                if (lastWriteTimeUtc == null) return "—";
                var localTime = lastWriteTimeUtc.Value.ToLocalTime();
                if (localTime.Year < 1980) return "—";
                ticks = lastWriteTimeUtc.Value.Ticks;
                return localTime.ToString("dd.MM.yyyy HH:mm");
            }

            private static bool IsRpfName(string name) =>
                (name ?? string.Empty).EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) ||
                (name ?? string.Empty).EndsWith(".rpf.template", StringComparison.OrdinalIgnoreCase);

            private static string GetCategory(string name, string type, bool isFolder, bool isRpf)
            {
                if (isFolder) return "Папки";
                if (isRpf) return "RPF Archive";
                if (IsGtaResource(name)) return type;
                var extension = System.IO.Path.GetExtension(name ?? string.Empty).ToLowerInvariant();
                if (IsOneOf(extension, ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff", ".dds")) return "Изображения и текстуры";
                if (IsOneOf(extension, ".mp3", ".wav", ".ogg", ".flac", ".m4a", ".mp4", ".mkv", ".avi", ".mov", ".webm")) return "Аудио и видео";
                if (IsOneOf(extension, ".txt", ".xml", ".json", ".meta", ".ini", ".cfg", ".log", ".md", ".pdf", ".doc", ".docx")) return "Документы и данные";
                if (IsOneOf(extension, ".exe", ".msi", ".dll", ".bat", ".cmd", ".ps1", ".js", ".cs", ".py")) return "Программы и скрипты";
                if (IsOneOf(extension, ".zip", ".7z", ".rar", ".tar", ".gz")) return "Архивы";
                if (extension == ".lnk" || extension == ".url") return "Ярлыки";
                return string.IsNullOrEmpty(extension) ? "Файлы без расширения" : extension.TrimStart('.').ToUpperInvariant() + "-файлы";
            }

            private static int GetCategoryOrderFromCategory(string category)
            {
                switch (category)
                {
                    case "Папки": return 0;
                    case "RPF Archive": return 1;
                    case "Drawable dictionary": return 2;
                    case "Drawable": return 3;
                    case "Fragment": return 4;
                    case "Texture dictionary": return 5;
                    case "Static bounds": return 6;
                    case "Map data": return 7;
                    case "Archetype definitions": return 8;
                    case "Metadata": return 9;
                    case "Manifest": return 10;
                    case "Clip dictionary": return 11;
                    case "Particles": return 12;
                    case "Audio container": return 13;
                    case "Изображения и текстуры": return 15;
                    case "Аудио и видео": return 16;
                    case "Документы и данные": return 17;
                    case "Программы и скрипты": return 18;
                    case "Архивы": return 19;
                    case "Ярлыки": return 20;
                    default: return IsKnownGtaResourceCategory(category) ? 14 : 21;
                }
            }

            private static bool IsKnownGtaResourceCategory(string category) =>
                category == "Navigation mesh" || category == "Path nodes" || category == "Vehicle recording" ||
                category == "Waypoint recording" || category == "Cloth dictionary" || category == "Expression dictionary" ||
                category == "Frame filter dictionary" || category == "Script" || category == "Audio metadata" ||
                category == "Compiled shader" || category == "Global text table";

            private static string GetFileTypeLabel(string name, bool isFolder, bool isRpf)
            {
                if (isRpf) return "RPF Archive";
                if (isFolder) return "Folder";
                return GetPhysicalFileType(name);
            }

            private static string GetPhysicalFileType(string name)
            {
                var extension = System.IO.Path.GetExtension(name ?? string.Empty).ToLowerInvariant();
                switch (extension)
                {
                    case ".ydd": return "Drawable dictionary";
                    case ".ydr": return "Drawable";
                    case ".yft": return "Fragment";
                    case ".ytd": return "Texture dictionary";
                    case ".ybn": return "Static bounds";
                    case ".ymap": return "Map data";
                    case ".ytyp": return "Archetype definitions";
                    case ".ymt": return "Metadata";
                    case ".ymf": return "Manifest";
                    case ".ycd": return "Clip dictionary";
                    case ".ypt": return "Particles";
                    case ".ynv": return "Navigation mesh";
                    case ".ynd": return "Path nodes";
                    case ".yvr": return "Vehicle recording";
                    case ".ywr": return "Waypoint recording";
                    case ".yld": return "Cloth dictionary";
                    case ".yed": return "Expression dictionary";
                    case ".yfd": return "Frame filter dictionary";
                    case ".ysc": return "Script";
                    case ".awc": return "Audio container";
                    case ".rel": return "Audio metadata";
                    case ".fxc": return "Compiled shader";
                    case ".gxt2": return "Global text table";
                    case ".meta": return "Metadata XML";
                    case ".png": return "PNG Image";
                    case ".jpg": case ".jpeg": return "JPEG Image";
                    case ".dds": return "DDS Texture";
                    case ".xml": return "XML Document";
                    case ".txt": return "Text Document";
                    case ".json": return "JSON Data";
                    case ".lnk": return "Windows Shortcut";
                    case ".url": return "Internet Shortcut";
                    case ".bat": case ".cmd": return "Windows Command Script";
                    case ".exe": return "Application";
                    case ".dll": return "Application Extension";
                    case ".zip": case ".7z": case ".rar": return "Archive";
                    default: return string.IsNullOrEmpty(extension) ? "File" : extension.TrimStart('.').ToUpperInvariant() + " File";
                }
            }

            private static bool IsGtaResource(string name)
            {
                var extension = System.IO.Path.GetExtension(name ?? string.Empty).ToLowerInvariant();
                return IsOneOf(extension,
                    ".ydd", ".ydr", ".yft", ".ytd", ".ybn", ".ymap", ".ytyp", ".ymt", ".ymf",
                    ".ycd", ".ypt", ".ynv", ".ynd", ".yvr", ".ywr", ".yld", ".yed", ".yfd",
                    ".ysc", ".awc", ".rel", ".fxc", ".gxt2");
            }

            private static bool IsOneOf(string value, params string[] values) => values.Contains(value, StringComparer.OrdinalIgnoreCase);

            public void SetSize(long value)
            {
                SizeBytes = value;
                Size = FormatSize(value);
            }

            public void SetFolderSize(long value, bool truncated)
            {
                SizeBytes = value;
                if (truncated)
                {
                    Size = value > 0 ? "~" + FormatSize(value) : "<ПАПКА>";
                    return;
                }
                Size = FormatSize(value);
            }

            private static string FormatSize(long size)
            {
                if (size < 0) return "—";
                string[] units = { "B", "KB", "MB", "GB" };
                var value = (double)size;
                var unit = 0;
                while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
                return value.ToString(value >= 100 ? "0" : "0.##") + " " + units[unit];
            }
        }

        private sealed class FileRowCategoryGroupDescription : GroupDescription
        {
            public static readonly FileRowCategoryGroupDescription Instance = new FileRowCategoryGroupDescription();

            public override object GroupNameFromItem(object item, int level, CultureInfo culture) =>
                (item as FileRow)?.Category ?? string.Empty;
        }

        private sealed class PreparedFileView
        {
            public static readonly PreparedFileView Empty = new PreparedFileView(new List<FileRow>(), new List<FileRow>(), 0, 0);

            public PreparedFileView(List<FileRow> allRows, List<FileRow> filteredSortedRows, int folderCount, int fileCount)
            {
                AllRows = allRows;
                FilteredSortedRows = filteredSortedRows;
                FolderCount = folderCount;
                FileCount = fileCount;
            }

            public List<FileRow> AllRows { get; }
            public List<FileRow> FilteredSortedRows { get; }
            public int FolderCount { get; }
            public int FileCount { get; }
        }

        internal sealed class NavProfileSample
        {
            public NavProfileSample(string kind, string path, double totalToRenderMs, double cliMs, double prepMs, double uiMs, int itemCount)
            {
                Kind = kind;
                Path = path;
                TotalToRenderMs = totalToRenderMs;
                CliMs = cliMs;
                PrepMs = prepMs;
                UiMs = uiMs;
                ItemCount = itemCount;
            }

            public string Kind { get; }
            public string Path { get; }
            public double TotalToRenderMs { get; }
            public double CliMs { get; }
            public double PrepMs { get; }
            public double UiMs { get; }
            public int ItemCount { get; }
        }

        private sealed class HistoryEntry
        {
            public string NodePath { get; }
            public string ArchivePath { get; }
            public WeakReference<RpfNode> NodeRef { get; }
            public string SelectionPath { get; }

            public HistoryEntry(RpfNode node, string archivePath, string selectionPath = null)
            {
                NodePath = NormalizeRpfPath(node?.Path);
                ArchivePath = NormalizeRpfPath(archivePath);
                NodeRef = node != null ? new WeakReference<RpfNode>(node) : null;
                SelectionPath = selectionPath;
            }

            public HistoryEntry(string nodePath, string archivePath = null)
            {
                NodePath = NormalizeRpfPath(nodePath);
                ArchivePath = NormalizeRpfPath(archivePath);
            }
        }

        private sealed class RootNavigationState
        {
            public Stack<HistoryEntry> Back { get; }
            public Stack<HistoryEntry> Forward { get; }
            public RootNavigationState(Stack<HistoryEntry> back, Stack<HistoryEntry> forward) { Back = back; Forward = forward; }
        }
    }
}
