using CodeWalker.Forms;
using CodeWalker.GameFiles;
using CodeWalker.Localization;
using CodeWalker.ModelViewer;
using CodeWalker.Properties;
using CodeWalker.Tools;
using CodeWalker.Utils;
using CodeWalker.World;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml;
using System.Xml.Linq;
using WeifenLuo.WinFormsUI.Docking;

namespace CodeWalker
{
    public partial class ExploreForm : Form
    {
        private enum ExplorerSearchScope
        {
            CurrentFolder,
            AllArchives
        }

        private volatile bool Ready = false;

        private Dictionary<string, FileTypeInfo> FileTypes;
        private readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

        private MainTreeFolder RootFolder;
        private List<MainTreeFolder> ExtraRootFolders = new List<MainTreeFolder>();
        private MainTreeFolder CurrentFolder;
        private List<MainListItem> CurrentFiles;
        private bool FirstRefreshed = false;
        private List<MainListItem> CopiedFiles = new List<MainListItem>();
        private bool DropFolderCreated;
        private const int MainListMaterializedThreshold = 2000;
        private bool MainListMaterializedMode;
        private int MainListRetrieveLogRemaining;
        private int MainListDrawLogRemaining;
        private int MainListViewRedrawSuspendCount;
        private int ExplorerNavigationRedrawSuspendCount;
        private readonly Dictionary<Control, int> ControlRedrawSuspendCounts = new Dictionary<Control, int>();
        private readonly List<NavigationFadeOverlay> ExplorerNavigationTransitionOverlays = new List<NavigationFadeOverlay>();

        private Stack<string> BackSteps = new Stack<string>();
        private Stack<string> ForwardSteps = new Stack<string>();
        private bool HistoryNavigating = false;

        private int SortColumnIndex = 0;
        private SortOrder SortDirection = SortOrder.Ascending;
        private int PreviousPathColumnWidth = 0;
        private ToolStripMenuItem ListContextCopyNameMenu;
        private ToolStripMenuItem ListContextFixArchiveMenu;
        private ToolStripMenuItem ListContextFullArchiveFixMenu;
        private ToolStripMenuItem ListContextRpfUnlockMenu;
        private ToolStripMenuItem TreeContextCopyNameMenu;
        private ToolStripMenuItem TreeContextFixArchiveMenu;
        private ToolStripMenuItem TreeContextFullArchiveFixMenu;
        private ToolStripMenuItem TreeContextRpfUnlockMenu;
        private ToolStripMenuItem TreeContextRefreshFolderMenu;
        private ToolStripMenuItem ToolsRpfUnlockerMenu;
        private ToolStripMenuItem ToolsDebugConsoleMenu;
        private ToolStripMenuItem ConfigureGameSelectFolderMenu;
        private ToolStripSeparator ConfigureGameSeparatorMenu;
        private ToolStripMenuItem ConfigureGameOptionalCacheHeaderMenu;
        private ToolStripMenuItem ConfigureGameCacheYtypMenu;
        private ToolStripMenuItem ConfigureGameCacheYmfMenu;
        private ToolStripMenuItem FavoritesMenu;
        private ToolStripMenuItem FavoritesAddMenu;
        private DebugConsoleForm DebugConsole;
        private ToolStripStatusLabel MiniStatusLabel;
        private MainListItem ListContextItem;
        private MainTreeFolder TreeContextFolder;
        private string PendingTreeRefreshNavigatePath;
        private string SuppressNextAutoRefreshPath;
        private int CustomFolderImageIndex = 1;
        private int CustomUpdateFolderImageIndex = -1;
        private int CustomGtaFolderImageIndex = 0;
        private int CustomRpfImageIndex = 3;
        private int CustomYtdImageIndex = 16;
        private int CustomDrawableImageIndex = 11;
        private int CustomFragmentImageIndex = 11;
        private readonly object FileTypesSyncRoot = new object();
        private readonly Dictionary<string, int> ExplorerFolderIconIndexes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> ExplorerExtensionIconIndexes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private const string FavoriteMenuEmptyText = "Еще нет избранных";
        private const float DefaultLaunchScale = 1.5f;
        private const int DefaultLaunchExtraWidth = 200;

        private const double TurboCpuUtilization = 0.75D;
        private const int TurboCacheThreshold = 96;
        private const int StartupScanTopCount = 8;
        private static readonly HashSet<string> StartupExcludedRootFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Redistributables",
            "Installers",
            "Support",
            "Tools"
        };

        public volatile bool Searching = false;
        private MainTreeFolder SearchResults;
        private ExplorerSearchScope ActiveSearchScope = ExplorerSearchScope.AllArchives;

        private List<RpfFile> AllRpfs { get; set; }
        private GameFileCache FileCache { get; set; } = GameFileCacheFactory.Create();
        private object FileCacheSyncRoot = new object();
        private readonly object StartupScanProfileSyncRoot = new object();
        private readonly List<StartupScanProfileEntry> StartupScanProfileEntries = new List<StartupScanProfileEntry>();
        private Stopwatch StartupScanStopwatch;
        private bool StartupScanProfilingActive;
        private readonly object StatusUpdateSyncRoot = new object();
        private string PendingStatusText;
        private int StatusUpdateScheduled;

        public bool EditMode { get; private set; } = false;

        public ThemeBase Theme { get; private set; }

        private sealed class StartupScanProfileEntry
        {
            public string Kind { get; set; }
            public string Path { get; set; }
            public long ElapsedMs { get; set; }
            public string Notes { get; set; }
        }

        private sealed class MainListViewState
        {
            public string TopItemKey { get; set; }
            public int TopIndex { get; set; } = -1;
            public HashSet<string> SelectedItemKeys { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }


        public ExploreForm()
        {
            InitializeComponent();
            ApplyDefaultLaunchSize();
            FormPositioning.PrepareCentered(this);

            Settings.Default.ExplorerWindowTheme = "Dark";
            SetTheme("Dark", false);

            ShowMainListViewPathColumn(false);
            InitializeContextCopyNameMenus();
            InitializeListContextMenuLayout();
            InitializeDebugConsoleMenu();
            InitializeConfigureGameMenu();
            InitializeFavoritesMenu();
            InitializeSearchScopeMenu();
            RemoveThemeMenu();
            InitializeExplorerUi();
            ApplyRussianLocalization();

            LoadSettings();

            GTAFolder.UpdateEnhancedFormTitle(this);
        }

        private void InitializeSearchScopeMenu()
        {
            SearchGlobalButton.Text = UiText.T("search.allArchives", "Все архивы");
            SearchFilterButton.Text = UiText.T("search.currentFolder", "Текущая папка");
            ApplySearchScopeUi(ActiveSearchScope);
        }

        private void ApplyRussianLocalization()
        {
            Text = UiText.T("app.title", "RPF Explorer - RPFExplorer by nightz");

            FileMenu.Text = UiText.T("menu.file", "Файл");
            FileConfigureGameMenu.Text = UiText.T("menu.file.configureGame", "Настроить игру...");
            FileOpenFolderMenu.Text = UiText.T("menu.file.openFolder", "Открыть папку...");
            FileExitMenu.Text = UiText.T("menu.file.exit", "Выход");
            EditMenu.Text = UiText.T("menu.edit", "Правка");
            EditViewMenu.Text = UiText.T("context.view", "Открыть...");
            EditViewHexMenu.Text = UiText.T("context.viewHex", "Открыть в HEX...");
            EditExportXmlMenu.Text = UiText.T("context.exportXml", "Экспорт XML...");
            EditExtractRawMenu.Text = UiText.T("context.extractRaw", "Извлечь как есть...");
            EditExtractAllMenu.Text = UiText.T("context.extractAll", "Извлечь всё...");
            EditImportFbxMenu.Text = UiText.T("context.importFbx", "Импорт FBX...");
            EditImportXmlMenu.Text = UiText.T("context.importXml", "Импорт XML...");
            EditImportRawMenu.Text = UiText.T("context.importRaw", "Импорт как есть...");
            EditCopyMenu.Text = UiText.T("context.copy", "Копировать");
            EditCopyPathMenu.Text = UiText.T("context.copyPath", "Скопировать путь");
            EditCopyFileListMenu.Text = UiText.T("context.copyFileList", "Скопировать список файлов");
            EditPasteMenu.Text = UiText.T("context.paste", "Вставить");
            EditRenameMenu.Text = UiText.T("context.rename", "Переименовать");
            EditDeleteMenu.Text = UiText.T("context.delete", "Удалить");
            EditSelectAllMenu.Text = UiText.T("context.selectAll", "Выбрать всё");
            ViewMenu.Text = UiText.T("menu.view", "Вид");
            ViewLargeIconsMenu.Text = UiText.T("menu.view.largeIcons", "Крупные значки");
            ViewSmallIconsMenu.Text = UiText.T("menu.view.smallIcons", "Мелкие значки");
            ViewListMenu.Text = UiText.T("menu.view.list", "Список");
            ViewDetailsMenu.Text = UiText.T("menu.view.details", "Подробности");
            ViewThemeMenu.Text = UiText.T("menu.view.theme", "Тема");
            ViewThemeWindowsMenu.Text = UiText.T("menu.view.theme.windows", "Windows");
            ViewThemeBlueMenu.Text = UiText.T("menu.view.theme.blue", "Синяя");
            ViewThemeLightMenu.Text = UiText.T("menu.view.theme.light", "Светлая");
            ViewThemeDarkMenu.Text = UiText.T("menu.view.theme.dark", "Тёмная");
            ToolsMenu.Text = UiText.T("menu.tools", "Инструменты");
            ToolsBinSearchMenu.Text = UiText.T("menu.tools.binarySearch", "Бинарный поиск...");
            ToolsAudioExplorerMenu.Text = UiText.T("menu.tools.audioExplorer", "Аудио-обозреватель");
            ToolsRpfBrowserMenu.Text = UiText.T("menu.tools.oldRpfBrowser", "Старый RPF-браузер");
            ToolsJenkGenMenu.Text = UiText.T("menu.tools.jenkGen", "JenkGen");
            ToolsJenkIndMenu.Text = UiText.T("menu.tools.jenkInd", "JenkInd");
            ToolsAssetConverterMenu.Text = UiText.T("menu.tools.assetConverter", "Конвертер ресурсов");
            OptionsMenu.Text = UiText.T("menu.options", "Параметры");
            OptionsStartInEditModeMenu.Text = UiText.T("menu.options.startInEditMode", "Запускать в режиме редактирования");
            OptionsStartInFolderMenu.Text = UiText.T("menu.options.startInFolder", "Начальная папка");
            OptionsStartInFolderDefaultMenu.Text = UiText.T("menu.options.setDefault", "Сбросить");
            OptionsStartInFolderCurrentMenu.Text = UiText.T("menu.options.setCurrentFolder", "Использовать текущую папку");
            if (FavoritesMenu != null) FavoritesMenu.Text = UiText.T("menu.favorites", "Избранное");
            if (FavoritesAddMenu != null) FavoritesAddMenu.Text = UiText.T("menu.favorites.add", "Добавить в избранное");
            if (ToolsRpfUnlockerMenu != null) ToolsRpfUnlockerMenu.Text = UiText.T("menu.tools.rpfUnlocker", "RPF Unlocker");
            if (ToolsDebugConsoleMenu != null) ToolsDebugConsoleMenu.Text = UiText.T("menu.tools.debugConsole", "Консоль отладки");
            if (ConfigureGameSelectFolderMenu != null) ConfigureGameSelectFolderMenu.Text = UiText.T("menu.configureGame.selectFolder", "Выбрать папку GTA...");
            if (ConfigureGameOptionalCacheHeaderMenu != null) ConfigureGameOptionalCacheHeaderMenu.Text = UiText.T("menu.configureGame.optionalCache", "Опциональная прогрузка кеша");

            BackButton.Text = UiText.T("toolbar.back", "Назад");
            BackListButton.Text = UiText.T("toolbar.list", "[Список]");
            ForwardButton.Text = UiText.T("toolbar.forward", "Вперёд");
            ForwardListButton.Text = UiText.T("toolbar.list", "[Список]");
            UpButton.Text = UiText.T("toolbar.up", "Вверх");
            UpListButton.Text = UiText.T("toolbar.list", "[Список]");
            GoButton.Text = UiText.T("toolbar.go", "Перейти");
            RefreshButton.Text = UiText.T("toolbar.refresh", "Обновить всё");
            EditModeButton.Text = UiText.T("toolbar.editMode", "Режим редактирования");
            SearchButton.Text = UiText.T("search.global", "Глобальный поиск");
            SearchGlobalButton.Text = UiText.T("search.allArchives", "Все архивы");
            SearchFilterButton.Text = UiText.T("search.currentFolder", "Текущая папка");
            StatusLabel.Text = UiText.T("status.initializing", "Инициализация...");

            MainNameColumnHeader.Text = UiText.T("columns.name", "Имя");
            MainTypeColumnHeader.Text = UiText.T("columns.type", "Тип");
            MainSizeColumnHeader.Text = UiText.T("columns.size", "Размер");
            MainAttrColumnHeader.Text = UiText.T("columns.attributes", "Атрибуты");
            MainPathColumnHeader.Text = UiText.T("columns.path", "Путь");

            ListContextViewMenu.Text = UiText.T("context.view", "Открыть...");
            ListContextViewHexMenu.Text = UiText.T("context.viewHex", "Открыть в HEX...");
            ListContextExportXmlMenu.Text = UiText.T("context.exportXml", "Экспорт XML...");
            ListContextExtractRawMenu.Text = UiText.T("context.extractRaw", "Извлечь как есть...");
            ListContextExtractUncompressedMenu.Text = UiText.T("context.extractUncompressed", "Извлечь без сжатия...");
            ListContextExtractAllMenu.Text = UiText.T("context.extractAll", "Извлечь всё...");
            ListContextNewMenu.Text = UiText.T("context.new", "Создать");
            ListContextNewFolderMenu.Text = UiText.T("context.newFolder", "Папку...");
            ListContextNewRpfArchiveMenu.Text = UiText.T("context.newRpf", "RPF архив...");
            ListContextNewYtdFileMenu.Text = UiText.T("context.newYtd", "YTD файл...");
            ListContextImportFbxMenu.Text = UiText.T("context.importFbx", "Импорт FBX...");
            ListContextImportXmlMenu.Text = UiText.T("context.importXml", "Импорт XML...");
            ListContextImportRawMenu.Text = UiText.T("context.importRaw", "Импорт как есть...");
            ListContextCopyMenu.Text = UiText.T("context.copy", "Копировать");
            ListContextCopyPathMenu.Text = UiText.T("context.copyPath", "Скопировать путь");
            ListContextCopyFileListMenu.Text = UiText.T("context.copyFileList", "Скопировать список файлов");
            ListContextPasteMenu.Text = UiText.T("context.paste", "Вставить");
            ListContextOpenFileLocationMenu.Text = UiText.T("context.openFileLocation", "Открыть расположение файла");
            ListContextRenameMenu.Text = UiText.T("context.rename", "Переименовать");
            ListContextDeleteMenu.Text = UiText.T("context.delete", "Удалить");
            ListContextDefragmentMenu.Text = UiText.T("context.defragment", "Дефрагментировать архив...");
            ListContextSelectAllMenu.Text = UiText.T("context.selectAll", "Выбрать всё");
            TreeContextCopyPathMenu.Text = UiText.T("context.copyPath", "Скопировать путь");

            TreeContextWinExplorerMenu.Text = UiText.T("context.showInExplorer", "Показать в Проводнике");
            TreeContextExpandMenu.Text = UiText.T("context.expand", "Развернуть");
            TreeContextCollapseMenu.Text = UiText.T("context.collapse", "Свернуть");
            TreeContextCollapseAllMenu.Text = UiText.T("context.collapseAll", "Свернуть всё");
            TreeContextCloseFolderMenu.Text = UiText.T("context.closeFolder", "Закрыть папку");

            ApplyDynamicContextLocalization();

            if (ExplorerDetailsTitleLabel != null)
            {
                ExplorerDetailsTitleLabel.Text = UiText.T("details.noSelection", "Ничего не выбрано");
            }
            CopyToModsFolderButton.Text = UiText.T("toolbar.copyToMods", "Копировать в папку mods");
            label1.Text = UiText.T("warning.baseGameFiles", "Внимание: вы редактируете файлы основной игры напрямую");
            label2.Text = UiText.T("warning.modsFolder", "Вы редактируете файлы в папке mods");
        }

        private void ApplyDynamicContextLocalization()
        {
            if (ListContextCopyNameMenu != null) ListContextCopyNameMenu.Text = UiText.T("context.copyName", "Скопировать имя");
            if (TreeContextCopyNameMenu != null) TreeContextCopyNameMenu.Text = UiText.T("context.copyName", "Скопировать имя");
            if (TreeContextRefreshFolderMenu != null) TreeContextRefreshFolderMenu.Text = UiText.T("context.refreshFolder", "Обновить папку");
            if (TreeContextFixArchiveMenu != null) TreeContextFixArchiveMenu.Text = UiText.T("context.fixArchive", "Пофиксить архив");
            if (ListContextFixArchiveMenu != null) ListContextFixArchiveMenu.Text = UiText.T("context.fixArchive", "Пофиксить архив");
            if (TreeContextRpfUnlockMenu != null) TreeContextRpfUnlockMenu.Text = UiText.T("context.unlockArchive", "Разблокировать архив");
            if (ListContextRpfUnlockMenu != null) ListContextRpfUnlockMenu.Text = UiText.T("context.unlockArchive", "Разблокировать архив");
            if (TreeContextFullArchiveFixMenu != null) TreeContextFullArchiveFixMenu.Text = UiText.T("context.fullRpfFix", "Пофиксить полностью");
            if (ListContextFullArchiveFixMenu != null) ListContextFullArchiveFixMenu.Text = UiText.T("context.fullRpfFix", "Пофиксить полностью");
        }

        private void ApplyDefaultLaunchSize()
        {
            if (WindowState != FormWindowState.Normal)
            {
                WindowState = FormWindowState.Normal;
            }

            var baseClientSize = ClientSize;
            var targetClientWidth = (int)Math.Round(baseClientSize.Width * DefaultLaunchScale) + DefaultLaunchExtraWidth;
            var targetClientHeight = (int)Math.Round(baseClientSize.Height * DefaultLaunchScale);

            var workingArea = Screen.FromControl(this).WorkingArea;
            var maxClientWidth = Math.Max(baseClientSize.Width, workingArea.Width - 80);
            var maxClientHeight = Math.Max(baseClientSize.Height, workingArea.Height - 80);

            ClientSize = new Size(
                Math.Min(targetClientWidth, maxClientWidth),
                Math.Min(targetClientHeight, maxClientHeight));
        }

        private void RemoveThemeMenu()
        {
            ViewMenu.DropDownItems.Remove(ViewThemeMenu);
            ViewThemeMenu.Visible = false;
        }

        private void InitializeFavoritesMenu()
        {
            if (MainMenu == null) return;

            MainMenu.Items.Remove(EditMenu);
            EditMenu.Visible = false;
            ViewMenu.Visible = false;
            OptionsMenu.Visible = false;
            FileMenu.Text = UiText.T("menu.file", "Файл");
            ToolsMenu.Text = UiText.T("menu.tools", "Инструменты");

            FavoritesMenu = new ToolStripMenuItem(UiText.T("menu.favorites", "Избранное"));
            FavoritesAddMenu = new ToolStripMenuItem(UiText.T("menu.favorites.add", "Добавить в избранное"));
            FavoritesAddMenu.Click += FavoritesAddMenu_Click;
            FavoritesMenu.DropDownOpening += FavoritesMenu_DropDownOpening;
            FavoritesMenu.DropDownItems.Add(FavoritesAddMenu);

            MainMenu.Items.Remove(EditMenu);
            MainMenu.Items.Insert(Math.Min(1, MainMenu.Items.Count), FavoritesMenu);
        }

        private void SetTheme(string themestr, bool changing = true)
        {
            themestr = "Dark";
            //string configFile = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "DockPanel.temp.config");
            //MainDockPanel.SaveAsXml(configFile);
            //CloseAllContents();

            foreach (ToolStripMenuItem menu in ViewThemeMenu.DropDownItems)
            {
                menu.Checked = false;
            }

            Theme = null;
            var version = VisualStudioToolStripExtender.VsVersion.Vs2015;

            switch (themestr)
            {
                default:
                case "Windows":
                    //Theme = new VS2005Theme();
                    ViewThemeWindowsMenu.Checked = true;
                    version = VisualStudioToolStripExtender.VsVersion.Unknown;
                    if (changing)
                    {
                        MessageBox.Show(UiText.T("message.restartThemeWindows", "Перезапустите RPF Explorer, чтобы вернуться к теме Windows."));
                    }
                    break;
                case "Blue":
                    Theme = new VS2015BlueTheme();
                    ViewThemeBlueMenu.Checked = true;
                    break;
                case "Light":
                    Theme = new VS2015LightTheme();
                    ViewThemeLightMenu.Checked = true;
                    break;
                case "Dark":
                    Theme = new VS2015DarkTheme();
                    ViewThemeDarkMenu.Checked = true;
                    break;
            }

            if (changing)
            {
                Settings.Default.ExplorerWindowTheme = "Dark";
                Settings.Default.Save();
            }


            //Theme.Extender.FloatWindowFactory = new ExplorerFloatWindowFactory();
            //MainDockPanel.Theme = Theme;

            if (Theme != null)
            {
                VSExtender.SetStyle(MainMenu, version, Theme);
                VSExtender.SetStyle(MainToolbar, version, Theme);
                VSExtender.SetStyle(MainStatusBar, version, Theme);

                FormTheme.SetTheme(this, Theme);

                MainSplitContainer.BackColor = Theme.ColorPalette.MainWindowActive.Background;
            }


            //if (File.Exists(configFile)) MainDockPanel.LoadFromXml(configFile, m_deserializeDockContent);
        }

        private void LoadSettings()
        {
            var s = Settings.Default;

            OptionsStartInEditModeMenu.Checked = s.RPFExplorerStartInEditMode;
            OptionsStartInFolderValueMenu.Text = string.IsNullOrEmpty(s.RPFExplorerStartFolder) ? UiText.T("value.default", "(по умолчанию)") : s.RPFExplorerStartFolder;

            var folders = s.RPFExplorerExtraFolders?.Split('\n');
            if (folders != null)
            {
                foreach (var folder in folders)
                {
                    var folderPath = NormalizeFavoritePath(folder);
                    if (!string.IsNullOrEmpty(folderPath))
                    {
                        ExtraRootFolders.Add(CreateExtraRootFolder(folderPath));
                    }
                }
            }
        }
        private void RunOnUiThread(Action action)
        {
            if (action == null || IsDisposed) return;

            if (!IsHandleCreated || !InvokeRequired)
            {
                action();
                return;
            }

            try
            {
                BeginInvoke(action);
            }
            catch
            {
            }
        }
        private void SaveSettings()
        {
            var extrafolders = new StringBuilder();
            foreach (var folder in ExtraRootFolders)
            {
                if (extrafolders.Length > 0) extrafolders.Append("\n");
                extrafolders.Append(folder.FullPath);
            }
            Settings.Default.RPFExplorerExtraFolders = extrafolders.ToString();
            Settings.Default.RPFExplorerFavorites = string.Join("\n", GetFavoritePaths());

            Settings.Default.Save();
        }

        private List<string> GetFavoritePaths()
        {
            return (Settings.Default.RPFExplorerFavorites ?? string.Empty)
                .Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(path => path.Trim())
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.InvariantCultureIgnoreCase)
                .ToList();
        }

        private void SetFavoritePaths(IEnumerable<string> paths)
        {
            var favorites = (paths ?? Enumerable.Empty<string>())
                .Select(path => path?.Trim())
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.InvariantCultureIgnoreCase)
                .ToList();
            Settings.Default.RPFExplorerFavorites = string.Join("\n", favorites);
        }

        private string GetCurrentFavoritePath()
        {
            if (CurrentFolder == null) return null;
            if (CurrentFolder.IsSearchResults) return null;

            var currentPath = CurrentFolder.Path;
            if (Path.IsPathRooted(currentPath ?? string.Empty))
            {
                return NormalizeFavoritePath(currentPath);
            }

            return string.IsNullOrWhiteSpace(currentPath) ? null : currentPath.Replace('/', '\\').Trim();
        }

        private void FavoritesMenu_DropDownOpening(object sender, EventArgs e)
        {
            if (FavoritesMenu == null || FavoritesAddMenu == null) return;

            FavoritesMenu.DropDownItems.Clear();

            var currentFavoritePath = GetCurrentFavoritePath();
            FavoritesAddMenu.Enabled = !string.IsNullOrWhiteSpace(currentFavoritePath);
            FavoritesMenu.DropDownItems.Add(FavoritesAddMenu);
            FavoritesMenu.DropDownItems.Add(new ToolStripSeparator());

            var favorites = GetFavoritePaths();
            if (favorites.Count == 0)
            {
                var emptyItem = new ToolStripMenuItem(FavoriteMenuEmptyText)
                {
                    Enabled = false
                };
                FavoritesMenu.DropDownItems.Add(emptyItem);
                return;
            }

            foreach (var favoritePath in favorites)
            {
                var item = new ToolStripMenuItem(GetFavoriteDisplayName(favoritePath))
                {
                    Tag = favoritePath,
                    ToolTipText = favoritePath
                };
                item.Click += FavoritePathMenuItem_Click;
                FavoritesMenu.DropDownItems.Add(item);
            }
        }

        private static string GetFavoriteDisplayName(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return "(Unknown)";
            }

            var normalizedPath = path.Trim().TrimEnd('\\');
            if (string.IsNullOrWhiteSpace(normalizedPath))
            {
                return path;
            }

            var leafName = Path.GetFileName(normalizedPath);
            if (!string.IsNullOrWhiteSpace(leafName))
            {
                return leafName;
            }

            return normalizedPath;
        }

        private void FavoritesAddMenu_Click(object sender, EventArgs e)
        {
            var favoritePath = NormalizeFavoritePath(GetCurrentFavoritePath());
            if (string.IsNullOrWhiteSpace(favoritePath))
            {
                return;
            }

            var favorites = GetFavoritePaths();
            if (!favorites.Contains(favoritePath, StringComparer.InvariantCultureIgnoreCase))
            {
                favorites.Add(favoritePath);
                SetFavoritePaths(favorites);
                Settings.Default.Save();
            }
        }

        private void FavoritePathMenuItem_Click(object sender, EventArgs e)
        {
            var favoritePath = NormalizeFavoritePath((sender as ToolStripMenuItem)?.Tag as string);
            if (string.IsNullOrWhiteSpace(favoritePath))
            {
                return;
            }

            NavigateFavoritePath(favoritePath);
        }

        private static string NormalizeFavoritePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            var normalizedPath = path.Trim().Replace('/', '\\');
            if (!Path.IsPathRooted(normalizedPath))
            {
                return normalizedPath;
            }

            try
            {
                normalizedPath = Path.GetFullPath(normalizedPath);
            }
            catch
            {
            }

            var rootPath = Path.GetPathRoot(normalizedPath)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var trimmedPath = normalizedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(trimmedPath, rootPath, StringComparison.OrdinalIgnoreCase) ? normalizedPath : trimmedPath;
        }

        private void NavigateFavoritePath(string favoritePath)
        {
            favoritePath = NormalizeFavoritePath(favoritePath);
            if (string.IsNullOrWhiteSpace(favoritePath))
            {
                return;
            }

            if (!Path.IsPathRooted(favoritePath))
            {
                Navigate(favoritePath);
                return;
            }

            var gtaRoot = NormalizeFavoritePath(GTAFolder.GetCurrentGTAFolderWithTrailingSlash());
            if (!string.IsNullOrWhiteSpace(gtaRoot) && PathIsEqualOrWithin(favoritePath, gtaRoot))
            {
                if (string.Equals(favoritePath, gtaRoot, StringComparison.OrdinalIgnoreCase))
                {
                    Navigate(RootFolder);
                }
                else
                {
                    var relPath = favoritePath.Substring(gtaRoot.Length).TrimStart('\\');
                    Navigate(relPath);
                }
                return;
            }

            if (File.Exists(favoritePath))
            {
                favoritePath = NormalizeFavoritePath(Path.GetDirectoryName(favoritePath));
            }

            if (!Directory.Exists(favoritePath))
            {
                NavigateFailed(favoritePath);
                return;
            }

            var matchingRoot = FindBestExtraRootForPath(favoritePath);
            if (matchingRoot == null)
            {
                matchingRoot = CreateExtraRootFolder(favoritePath);
                ExtraRootFolders.Add(matchingRoot);
            }

            if ((matchingRoot.TreeNode != null) && (matchingRoot.TreeNode.TreeView != null))
            {
                Navigate(favoritePath);
                return;
            }

            var navigatePath = favoritePath;
            Task.Run(() =>
            {
                RefreshMainTreeViewRoot(matchingRoot, true);

                Invoke(new Action(() =>
                {
                    CurrentFolder = null;
                    Navigate(navigatePath);
                }));
            });
        }

        private MainTreeFolder FindBestExtraRootForPath(string favoritePath)
        {
            favoritePath = NormalizeFavoritePath(favoritePath);
            if (string.IsNullOrWhiteSpace(favoritePath))
            {
                return null;
            }

            return ExtraRootFolders
                .Where(folder => folder != null && PathIsEqualOrWithin(favoritePath, NormalizeFavoritePath(folder.FullPath)))
                .OrderByDescending(folder => NormalizeFavoritePath(folder.FullPath)?.Length ?? 0)
                .FirstOrDefault();
        }

        private MainTreeFolder CreateExtraRootFolder(string folderPath)
        {
            var normalizedPath = NormalizeFavoritePath(folderPath);
            var root = new MainTreeFolder();
            root.FullPath = normalizedPath;
            root.Path = normalizedPath;
            root.Name = Path.GetFileName(normalizedPath);
            if (string.IsNullOrWhiteSpace(root.Name))
            {
                root.Name = normalizedPath;
            }
            root.IsExtraFolder = true;
            return root;
        }

        private static bool PathIsEqualOrWithin(string path, string rootPath)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(rootPath))
            {
                return false;
            }

            path = NormalizeFavoritePath(path);
            rootPath = NormalizeFavoritePath(rootPath);

            if (string.Equals(path, rootPath, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return path.StartsWith(rootPath + "\\", StringComparison.OrdinalIgnoreCase);
        }

        private void Init()
        {
            //called from ExploreForm_Load

            InitializeCustomExplorerIcons();
            InitFileTypes();

            Task.Run(() =>
            {
                // Keep the first paint responsive; validating slow game folders can touch disk.
                if (!GTAFolder.UpdateGTAFolder(true))
                {
                    RunOnUiThread(Close);
                    return;
                }

                try
                {
                    GTA5Keys.LoadFromPath(GTAFolder.CurrentGTAFolder, GTAFolder.IsGen9, Settings.Default.Key);
                }
                catch
                {
            UpdateStatus(UiText.T("status.unableLoadGtaExe", "Не удалось загрузить gta5.exe!"));
                    return;
                }

                BeginStartupScanProfiling();

                try
                {
                    RefreshMainTreeView();
                }
                finally
                {
                    CompleteStartupScanProfiling();
                }

                    UpdateStatus(UiText.T("status.scanComplete", "Сканирование завершено."));

                InitFileCache();

                while (!IsDisposed) //run the file cache content thread until the form exits.
                {
                    if (FileCache.IsInited)
                    {
                        FileCache.BeginFrame();

                        bool fcItemsPending = FileCache.ContentThreadProc();

                        if (!fcItemsPending)
                        {
                            Thread.Sleep(10);
                        }
                    }
                    else
                    {
                        Thread.Sleep(20);
                    }
                }
            });
        }

        private void InitFileCache()
        {
            Task.Run(() =>
            {
                lock (FileCacheSyncRoot)
                {
                    if (!FileCache.IsInited)
                    {
                UpdateStatus(UiText.T("status.loadingModelCache", "Загрузка кеша моделей..."));
                        var allRpfs = AllRpfs;
                        FileCache.Init(
                            UpdateStatus,
                            UpdateErrorLog,
                            allRpfs,
                            loadManifests: Settings.Default.RPFExplorerCacheLoadYmf,
                            loadArchetypes: Settings.Default.RPFExplorerCacheLoadYtyp,
                            loadStrings: false,
                            loadAudio: false);
                    UpdateStatus(UiText.T("status.modelCacheLoaded", "Кеш моделей загружен."));
                    }
                }
            });
        }
        public GameFileCache GetFileCache()
        {
            lock (FileCacheSyncRoot)
            {
                if (FileCache.IsInited) return FileCache;
            }
            InitFileCache(); //if we got here, it's not inited yet - init it!
            return FileCache; //return it even though it's probably not inited yet..
        }

        private void InitFileTypes()
        {
            FileTypes = new Dictionary<string, FileTypeInfo>();
            InitFileType(".rpf", UiText.T("filetype.rpf", "RPF-архив"), CustomRpfImageIndex);
            InitFileType("", UiText.T("filetype.file", "Файл"), 4);
            InitFileType(".dat", UiText.T("filetype.dat", "Файл данных"), 4);
            InitFileType(".cab", UiText.T("filetype.cab", "CAB-архив"), 4);
            InitFileType(".txt", UiText.T("filetype.txt", "Текстовый файл"), 5, FileTypeAction.ViewText);
            InitFileType(".gxt2", UiText.T("filetype.gxt2", "Глобальная таблица текста"), 5, FileTypeAction.ViewGxt);
            InitFileType(".log", UiText.T("filetype.log", "Журнал"), 5, FileTypeAction.ViewText);
            InitFileType(".ini", UiText.T("filetype.ini", "Текст конфигурации"), 5, FileTypeAction.ViewText);
            InitFileType(".vdf", UiText.T("filetype.vdf", "Скрипт Steam"), 5, FileTypeAction.ViewText);
            InitFileType(".sps", UiText.T("filetype.sps", "Пресет шейдера"), 5, FileTypeAction.ViewText);
            InitFileType(".ugc", UiText.T("filetype.ugc", "Пользовательский контент"), 5, FileTypeAction.ViewText);
            InitFileType(".xml", UiText.T("filetype.xml", "XML-файл"), 6, FileTypeAction.ViewXml);
            InitFileType(".meta", UiText.T("filetype.meta", "Метаданные (XML)"), 6, FileTypeAction.ViewXml);
            InitFileType(".ymt", UiText.T("filetype.ymt", "Метаданные (Binary)"), 6, FileTypeAction.ViewYmt, true);
            InitFileType(".pso", UiText.T("filetype.pso", "Метаданные (PSO)"), 6, FileTypeAction.ViewJPso, true);
            InitFileType(".gfx", UiText.T("filetype.gfx", "Scaleform Flash"), 7);
            InitFileType(".ynd", UiText.T("filetype.ynd", "Путевые узлы"), 8, FileTypeAction.ViewYnd, true);
            InitFileType(".ynv", UiText.T("filetype.ynv", "Навигационная сетка"), 9, FileTypeAction.ViewModel, true);
            InitFileType(".yvr", UiText.T("filetype.yvr", "Запись транспорта"), 9, FileTypeAction.ViewYvr, true);
            InitFileType(".ywr", UiText.T("filetype.ywr", "Запись маршрута"), 9, FileTypeAction.ViewYwr, true);
            InitFileType(".fxc", UiText.T("filetype.fxc", "Скомпилированные шейдеры"), 9, FileTypeAction.ViewFxc, true);
            InitFileType(".yed", UiText.T("filetype.yed", "Словарь выражений"), 9, FileTypeAction.ViewYed, true);
            InitFileType(".yld", UiText.T("filetype.yld", "Словарь ткани"), 9, FileTypeAction.ViewYld, true);
            InitFileType(".yfd", UiText.T("filetype.yfd", "Словарь фильтров кадра"), 9, FileTypeAction.ViewYfd, true);
            InitFileType(".asi", UiText.T("filetype.asi", "ASI-плагин"), 9);
            InitFileType(".dll", UiText.T("filetype.dll", "Динамическая библиотека"), 9);
            InitFileType(".exe", UiText.T("filetype.exe", "Исполняемый файл"), 10);
            InitFileType(".yft", UiText.T("filetype.yft", "Фрагмент"), CustomFragmentImageIndex, FileTypeAction.ViewModel, true);
            InitFileType(".ydr", UiText.T("filetype.ydr", "Drawable"), CustomDrawableImageIndex, FileTypeAction.ViewModel, true);
            InitFileType(".ydd", UiText.T("filetype.ydd", "Словарь Drawable"), CustomDrawableImageIndex, FileTypeAction.ViewModel, true);
            InitFileType(".cut", UiText.T("filetype.cut", "Катсцена"), 12, FileTypeAction.ViewCut, true);
            InitFileType(".ysc", UiText.T("filetype.ysc", "Скрипт"), 13);
            InitFileType(".ymf", UiText.T("filetype.ymf", "Манифест"), 14, FileTypeAction.ViewYmf, true);
            InitFileType(".bik", UiText.T("filetype.bik", "Видео Bink"), 15);
            InitFileType(".jpg", UiText.T("filetype.jpg", "Изображение JPEG"), 16);
            InitFileType(".jpeg", UiText.T("filetype.jpeg", "Изображение JPEG"), 16);
            InitFileType(".gif", UiText.T("filetype.gif", "Изображение GIF"), 16);
            InitFileType(".png", UiText.T("filetype.png", "Изображение PNG"), 16);
            InitFileType(".dds", UiText.T("filetype.dds", "Поверхность DirectDraw"), 16);
            InitFileType(".ytd", UiText.T("filetype.ytd", "Словарь текстур"), CustomYtdImageIndex, FileTypeAction.ViewYtd, true);
            InitFileType(".mrf", UiText.T("filetype.mrf", "Файл сети движения"), 18, FileTypeAction.ViewMrf, true);
            InitFileType(".ycd", UiText.T("filetype.ycd", "Словарь клипов"), 18, FileTypeAction.ViewYcd, true);
            InitFileType(".ypt", UiText.T("filetype.ypt", "Эффект частиц"), 18, FileTypeAction.ViewModel, true);
            InitFileType(".ybn", UiText.T("filetype.ybn", "Статические коллизии"), 19, FileTypeAction.ViewModel, true);
            InitFileType(".ide", UiText.T("filetype.ide", "Определения объектов"), 20, FileTypeAction.ViewText);
            InitFileType(".ytyp", UiText.T("filetype.ytyp", "Определения архетипов"), 20, FileTypeAction.ViewYtyp, true);
            InitFileType(".ymap", UiText.T("filetype.ymap", "Данные карты"), 21, FileTypeAction.ViewYmap, true);
            InitFileType(".ipl", UiText.T("filetype.ipl", "Размещения объектов"), 21, FileTypeAction.ViewText);
            InitFileType(".awc", UiText.T("filetype.awc", "Аудиоконтейнер"), 22, FileTypeAction.ViewAwc, true);
            InitFileType(".rel", UiText.T("filetype.rel", "Аудиоданные (REL)"), 23, FileTypeAction.ViewRel, true);
            InitFileType(".nametable", UiText.T("filetype.nametable", "Таблица имён"), 5, FileTypeAction.ViewNametable);
            InitFileType(".ypdb", UiText.T("filetype.ypdb", "База Pose Matcher"), 9, FileTypeAction.ViewYpdb, true);

            InitSubFileType(".dat", "cache_y.dat", UiText.T("filetype.cache", "Файл кеша"), 6, FileTypeAction.ViewCacheDat, true);
            InitSubFileType(".dat", "heightmap.dat", UiText.T("filetype.heightmap", "Карта высот"), 6, FileTypeAction.ViewHeightmap, true);
            InitSubFileType(".dat", "heightmapheistisland.dat", UiText.T("filetype.heightmap", "Карта высот"), 6, FileTypeAction.ViewHeightmap, true);
            InitSubFileType(".dat", "distantlights.dat", UiText.T("filetype.distantLights", "Дальние источники света"), 6, FileTypeAction.ViewDistantLights);
            InitSubFileType(".dat", "distantlights_hd.dat", UiText.T("filetype.distantLights", "Дальние источники света"), 6, FileTypeAction.ViewDistantLights);

            RefreshCustomFileTypeIconIndexes();
        }
        private void InitFileType(string ext, string name, int imgidx, FileTypeAction defaultAction = FileTypeAction.ViewHex, bool xmlConvertible = false)
        {
            var ft = new FileTypeInfo(ext, name, imgidx, defaultAction, xmlConvertible);
            FileTypes[ext] = ft;
        }

        public void InitializeCustomExplorerIcons()
        {
            var iconsRoot = ResolveExplorerIconsRoot();

            var defaultFolderIconPath = Path.Combine(iconsRoot, "folders", "default.ico");
            CustomFolderImageIndex = SetOrAddExplorerIcon(CustomFolderImageIndex, defaultFolderIconPath);
            SetOrAddExplorerIcon(2, defaultFolderIconPath); // open/selected folder must stay the same yellow ICO
            CustomUpdateFolderImageIndex = AddExplorerIcon(Path.Combine(iconsRoot, "folders", "update.ico"));
            CustomGtaFolderImageIndex = SetOrAddExplorerIcon(CustomGtaFolderImageIndex, Path.Combine(iconsRoot, "folders", "game_five.ico"));
            CustomRpfImageIndex = SetOrAddExplorerIcon(CustomRpfImageIndex, Path.Combine(iconsRoot, "rpf.ico"));
            CustomYtdImageIndex = SetOrAddExplorerIcon(CustomYtdImageIndex, Path.Combine(iconsRoot, "resource.ico"));
            CustomDrawableImageIndex = SetOrAddExplorerIcon(CustomDrawableImageIndex, Path.Combine(iconsRoot, "#dr.ico"));
            CustomFragmentImageIndex = SetOrAddExplorerIcon(CustomFragmentImageIndex, Path.Combine(iconsRoot, "#ft.ico"));
            LoadExplorerIconSchema(iconsRoot);
            RefreshCustomFileTypeIconIndexes();
            RefreshCurrentFileIconIndexes();
            RefreshExistingTreeNodeIconIndexes();
            MainListView?.Refresh();
        }

        private void RefreshExistingTreeNodeIconIndexes()
        {
            if (MainTreeView == null) return;

            foreach (TreeNode node in MainTreeView.Nodes)
            {
                RefreshTreeNodeIconIndex(node);
            }
        }

        private void RefreshTreeNodeIconIndex(TreeNode node)
        {
            if (node == null) return;

            if (node.Tag is MainTreeFolder folder)
            {
                var imageIndex = GetFolderImageIndex(folder);
                node.ImageIndex = imageIndex;
                node.SelectedImageIndex = imageIndex;
            }

            foreach (TreeNode child in node.Nodes)
            {
                RefreshTreeNodeIconIndex(child);
            }
        }

        private void RefreshCustomFileTypeIconIndexes()
        {
            if (FileTypes == null) return;
            SetFileTypeIconIndex(".rpf", CustomRpfImageIndex);
            SetFileTypeIconIndex(".ytd", CustomYtdImageIndex);
            SetFileTypeIconIndex(".ydd", CustomDrawableImageIndex);
            SetFileTypeIconIndex(".ydr", CustomDrawableImageIndex);
            SetFileTypeIconIndex(".yft", CustomFragmentImageIndex);
            ApplySchemaExtensionIconMappings();
            if (FileTypes.TryGetValue(".xml", out var xmlFileType))
            {
                SetFileTypeIconIndex(".ymt", xmlFileType.ImageIndex);
            }
        }

        private void SetFileTypeIconIndex(string extension, int imageIndex)
        {
            if (FileTypes.TryGetValue(extension, out var fileType))
            {
                fileType.ImageIndex = imageIndex;
            }
        }

        private string ResolveExplorerIconsRoot()
        {
            var cursor = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (cursor != null)
            {
                var candidate = Path.Combine(cursor.FullName, "icons");
                if (Directory.Exists(candidate)) return candidate;
                cursor = cursor.Parent;
            }

            return Path.Combine(Directory.GetCurrentDirectory(), "icons");
        }

        private int SetOrAddExplorerIcon(int preferredIndex, string iconPath)
        {
            if (!File.Exists(iconPath)) return preferredIndex;

            try
            {
                using (var bitmap = LoadExplorerIconBitmap(iconPath))
                {
                    if ((preferredIndex >= 0) && (preferredIndex < FileImageList16.Images.Count))
                    {
                        FileImageList16.Images[preferredIndex] = (Bitmap)bitmap.Clone();
                        RebindExplorerImageList();
                        return preferredIndex;
                    }

                    FileImageList16.Images.Add((Bitmap)bitmap.Clone());
                }
                RebindExplorerImageList();
                return FileImageList16.Images.Count - 1;
            }
            catch
            {
                return preferredIndex;
            }
        }

        private Image LoadProjectMenuIcon(string fileName)
        {
            var candidatePaths = new[]
            {
                Path.Combine(ResolveExplorerIconsRoot(), fileName),
                Path.Combine(Directory.GetCurrentDirectory(), "icons", fileName),
                PathUtil.GetFilePath(Path.Combine("icons", fileName))
            };

            foreach (var iconPath in candidatePaths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!File.Exists(iconPath))
                {
                    continue;
                }

                try
                {
                    using (var source = Image.FromFile(iconPath))
                    {
                        return new Bitmap(source);
                    }
                }
                catch
                {
                }
            }

            return null;
        }

        private int AddExplorerIcon(string iconPath)
        {
            if (!File.Exists(iconPath)) return CustomFolderImageIndex;

            try
            {
                using (var bitmap = LoadExplorerIconBitmap(iconPath))
                {
                    FileImageList16.Images.Add((Bitmap)bitmap.Clone());
                }
                RebindExplorerImageList();
                return FileImageList16.Images.Count - 1;
            }
            catch
            {
                return CustomFolderImageIndex;
            }
        }

        private Bitmap LoadExplorerIconBitmap(string iconPath)
        {
            using (var icon = new Icon(iconPath, FileImageList16.ImageSize))
            using (var source = icon.ToBitmap())
            {
                return new Bitmap(source, FileImageList16.ImageSize);
            }
        }

        private void LoadExplorerIconSchema(string iconsRoot)
        {
            ExplorerFolderIconIndexes.Clear();
            ExplorerExtensionIconIndexes.Clear();

            var schemaPath = Path.Combine(iconsRoot, "Schema.xml");
            if (!File.Exists(schemaPath))
            {
                return;
            }

            try
            {
                var document = XDocument.Load(schemaPath, LoadOptions.None);
                var manifest = document.Root;
                if (manifest == null) return;

                var folderElement = manifest.Element("folder");
                if (folderElement != null)
                {
                    foreach (var item in folderElement.Elements())
                    {
                        var relativePath = item.Value?.Trim();
                        if (string.IsNullOrWhiteSpace(relativePath)) continue;
                        var iconIndex = AddExplorerIcon(Path.Combine(iconsRoot, relativePath));
                        ExplorerFolderIconIndexes[item.Name.LocalName] = iconIndex;
                    }
                }

                var iconsElement = manifest.Element("icons");
                if (iconsElement != null)
                {
                    foreach (var item in iconsElement.Elements("item"))
                    {
                        var relativePath = item.Attribute("file")?.Value;
                        if (string.IsNullOrWhiteSpace(relativePath)) continue;
                        var iconIndex = AddExplorerIcon(Path.Combine(iconsRoot, relativePath));

                        foreach (var extElement in item.Elements("ext"))
                        {
                            var extValue = extElement.Value?.Trim();
                            if (string.IsNullOrWhiteSpace(extValue)) continue;
                            ExplorerExtensionIconIndexes[NormalizeExtensionKey(extValue)] = iconIndex;
                        }
                    }
                }

                var extensionsElement = manifest.Element("extensions");
                if (extensionsElement != null)
                {
                    foreach (var extElement in extensionsElement.Elements("ext"))
                    {
                        var iconFile = extElement.Attribute("IconFile")?.Value;
                        var extValue = extElement.Value?.Trim();
                        if (string.IsNullOrWhiteSpace(iconFile) || string.IsNullOrWhiteSpace(extValue)) continue;

                        var iconIndex = AddExplorerIcon(Path.Combine(iconsRoot, iconFile));
                        ExplorerExtensionIconIndexes[NormalizeExtensionKey(extValue)] = iconIndex;
                    }
                }

                var fileElement = manifest.Element("file");
                if (fileElement != null)
                {
                    foreach (var ifElement in fileElement.Elements("if"))
                    {
                        var nameValue = ifElement.Attribute("name")?.Value;
                        var iconValue = ifElement.Value?.Trim();
                        if (string.IsNullOrWhiteSpace(nameValue) || string.IsNullOrWhiteSpace(iconValue)) continue;

                        var iconIndex = AddExplorerIcon(Path.Combine(iconsRoot, iconValue));
                        var extension = Path.GetExtension(nameValue);
                        if (string.IsNullOrWhiteSpace(extension)) continue;

                        var key = Path.GetFileName(nameValue).ToLowerInvariant();
                        InitSubFileType(extension.ToLowerInvariant(), key, BuildSchemaSubtypeName(extension), iconIndex, GuessDefaultActionForExtension(extension), IsXmlConvertibleExtension(extension));
                    }
                }
            }
            catch (Exception ex)
            {
                LogDebug("ICONS", "Schema load failed: " + ex.Message);
            }
        }

        private void ApplySchemaExtensionIconMappings()
        {
            foreach (var entry in ExplorerExtensionIconIndexes)
            {
                SetFileTypeIconIndex(entry.Key, entry.Value);
            }
        }

        private void RefreshCurrentFileIconIndexes()
        {
            if (CurrentFiles == null)
            {
                return;
            }

            foreach (var file in CurrentFiles)
            {
                if (file == null || file.IsGroupHeader)
                {
                    continue;
                }

                file.CacheDetails(this);
            }

            if (MainListView?.Items == null)
            {
                return;
            }

            foreach (ListViewItem item in MainListView.Items)
            {
                if (item?.Tag is MainListItem listItem)
                {
                    item.ImageIndex = listItem.ImageIndex;
                }
            }
        }

        private string NormalizeExtensionKey(string extension)
        {
            if (string.IsNullOrWhiteSpace(extension))
            {
                return string.Empty;
            }

            return extension.StartsWith(".") ? extension.ToLowerInvariant() : ("." + extension.ToLowerInvariant());
        }

        private string BuildSchemaSubtypeName(string extension)
        {
            var cleanExtension = extension.TrimStart('.').ToUpperInvariant();
            return cleanExtension + " File";
        }

        private FileTypeAction GuessDefaultActionForExtension(string extension)
        {
            switch (extension.ToLowerInvariant())
            {
                case ".xml":
                case ".meta":
                    return FileTypeAction.ViewXml;
                case ".txt":
                case ".log":
                case ".ini":
                    return FileTypeAction.ViewText;
                case ".ymt":
                    return FileTypeAction.ViewYmt;
                case ".ymf":
                    return FileTypeAction.ViewYmf;
                default:
                    return FileTypeAction.ViewHex;
            }
        }

        private bool IsXmlConvertibleExtension(string extension)
        {
            switch (extension.ToLowerInvariant())
            {
                case ".xml":
                case ".meta":
                case ".ymt":
                case ".ymf":
                case ".ytyp":
                case ".ymap":
                    return true;
                default:
                    return false;
            }
        }

        private void RebindExplorerImageList()
        {
            if ((MainTreeView == null) || (MainListView == null)) return;

            MainTreeView.ImageList = null;
            MainListView.SmallImageList = null;
            MainTreeView.ImageList = FileImageList16;
            MainListView.SmallImageList = FileImageList16;
            MainTreeView.Refresh();
            MainListView.Refresh();
        }

        public int GetFolderImageIndex(MainTreeFolder folder)
        {
            if (folder == null) return CustomFolderImageIndex;
            if (folder.RpfFile != null) return CustomRpfImageIndex;
            if (string.IsNullOrEmpty(folder.Path)) return CustomGtaFolderImageIndex;
            if (folder.Name.Equals("update", StringComparison.OrdinalIgnoreCase)) return CustomUpdateFolderImageIndex;
            if (ExplorerFolderIconIndexes.TryGetValue(folder.Name, out var schemaIconIndex)) return schemaIconIndex;
            return CustomFolderImageIndex;
        }
        private void InitSubFileType(string ext, string subext, string name, int imgidx, FileTypeAction defaultAction = FileTypeAction.ViewHex, bool xmlConvertible = false)
        {
            FileTypeInfo pti = null;
            if (FileTypes.TryGetValue(ext, out pti))
            {
                var ft = new FileTypeInfo(subext, name, imgidx, defaultAction, xmlConvertible);
                pti.AddSubType(ft);
            }
        }
        public FileTypeInfo GetFileType(string fn)
        {
            lock (FileTypesSyncRoot)
            {
                if (fn.IndexOfAny(InvalidFileNameChars) != -1)
                {
                    return FileTypes[""];
                }

                var ext = Path.GetExtension(fn).ToLowerInvariant();
                if (!string.IsNullOrEmpty(ext))
                {
                    FileTypeInfo ft;
                    if (FileTypes.TryGetValue(ext, out ft))
                    {
                        if (ft.SubTypes != null)
                        {
                            var fnl = fn.ToLowerInvariant();
                            foreach (var sft in ft.SubTypes)
                            {
                                if (fnl.EndsWith(sft.Extension))
                                {
                                    return sft;
                                }
                            }
                        }
                        return ft;
                    }
                    else
                    {
                        var imageIndex = 4;
                        if (ExplorerExtensionIconIndexes.TryGetValue(ext, out var schemaIconIndex))
                        {
                            imageIndex = schemaIconIndex;
                        }

                        ft = new FileTypeInfo(ext, ext.Substring(1).ToUpperInvariant() + " File", imageIndex, FileTypeAction.DoNothing, false);
                        FileTypes[ft.Extension] = ft; //save it for later!
                        return ft;
                    }
                }
                else
                {
                    return FileTypes[""];
                }
            }
        }



        public void ConfigureGame()
        {
            var result = GTAFolder.UpdateGTAFolder(false, false);
            if (result)
            {
                MessageBox.Show(UiText.T("message.restartCodeWalker", "Перезапусти CodeWalker, чтобы использовать новую папку."));
            }
        }

        private void InitializeConfigureGameMenu()
        {
            if (FileConfigureGameMenu == null) return;

            ConfigureGameSelectFolderMenu = new ToolStripMenuItem(UiText.T("menu.configureGame.selectFolder", "Выбрать папку GTA..."));
            ConfigureGameSelectFolderMenu.Click += (s, e) => ConfigureGame();

            ConfigureGameSeparatorMenu = new ToolStripSeparator();

            ConfigureGameOptionalCacheHeaderMenu = new ToolStripMenuItem(UiText.T("menu.configureGame.optionalCache", "Опциональная прогрузка кеша"));
            ConfigureGameOptionalCacheHeaderMenu.Enabled = false;

            ConfigureGameCacheYtypMenu = new ToolStripMenuItem(".ytyp")
            {
                CheckOnClick = true,
                Checked = Settings.Default.RPFExplorerCacheLoadYtyp
            };
            ConfigureGameCacheYtypMenu.CheckedChanged += ConfigureGameCacheMenu_CheckedChanged;

            ConfigureGameCacheYmfMenu = new ToolStripMenuItem(".ymf")
            {
                CheckOnClick = true,
                Checked = Settings.Default.RPFExplorerCacheLoadYmf
            };
            ConfigureGameCacheYmfMenu.CheckedChanged += ConfigureGameCacheMenu_CheckedChanged;

            FileConfigureGameMenu.DropDownItems.Clear();
            FileConfigureGameMenu.DropDownItems.AddRange(new ToolStripItem[]
            {
                ConfigureGameSelectFolderMenu,
                ConfigureGameSeparatorMenu,
                ConfigureGameOptionalCacheHeaderMenu,
                ConfigureGameCacheYtypMenu,
                ConfigureGameCacheYmfMenu
            });
        }

        private void ConfigureGameCacheMenu_CheckedChanged(object sender, EventArgs e)
        {
            if ((ConfigureGameCacheYtypMenu == null) || (ConfigureGameCacheYmfMenu == null))
            {
                return;
            }

            Settings.Default.RPFExplorerCacheLoadYtyp = ConfigureGameCacheYtypMenu.Checked;
            Settings.Default.RPFExplorerCacheLoadYmf = ConfigureGameCacheYmfMenu.Checked;
            Settings.Default.Save();
            LogDebug("CACHECFG", "Optional cache preload updated: .ytyp=" + Settings.Default.RPFExplorerCacheLoadYtyp + ", .ymf=" + Settings.Default.RPFExplorerCacheLoadYmf);
            UpdateStatus(UiText.T("status.cacheOptionsSaved", "Опции прогрузки кеша сохранены. Перезапусти RPF Explorer для применения."));
        }




        public void UpdateStatus(string text)
        {
            try
            {
                if (InvokeRequired)
                {
                    lock (StatusUpdateSyncRoot)
                    {
                        PendingStatusText = text;
                    }

                    if (Interlocked.Exchange(ref StatusUpdateScheduled, 1) == 0)
                    {
                        BeginInvoke(new Action(ApplyPendingStatusUpdate));
                    }
                }
                else
                {
                    ApplyStatusText(text);
                }
            }
            catch { }
        }

        private void ApplyPendingStatusUpdate()
        {
            string text;
            lock (StatusUpdateSyncRoot)
            {
                text = PendingStatusText;
                PendingStatusText = null;
            }

            Interlocked.Exchange(ref StatusUpdateScheduled, 0);

            if (!string.IsNullOrEmpty(text))
            {
                ApplyStatusText(text);
            }
        }

        private void ApplyStatusText(string text)
        {
            StatusLabel.Text = text;
            EnsureMiniStatusLabel();
        }

        private void EnsureMiniStatusLabel()
        {
            if (MiniStatusLabel != null) return;

            MiniStatusLabel = new ToolStripStatusLabel
            {
                Name = "MiniStatusLabel",
                Text = string.Empty,
                Spring = false,
                TextAlign = ContentAlignment.MiddleRight,
                BorderSides = ToolStripStatusLabelBorderSides.Left,
                BorderStyle = Border3DStyle.Etched,
                Margin = new Padding(8, 3, 0, 2)
            };
            MainStatusBar.Items.Add(MiniStatusLabel);
        }

        private void UpdateMiniStatus(int items, int selected, long selectedSize)
        {
            EnsureMiniStatusLabel();
            var sizeText = selectedSize > 0 ? TextUtil.GetBytesReadable(selectedSize) : "0 B";
            MiniStatusLabel.Text = string.Format(UiText.T("status.mini", "элементов: {0}  |  выбрано: {1}  |  размер: {2}"), items, selected, sizeText);
        }
        public void UpdateErrorLog(string text)
        {
            try
            {
                if (InvokeRequired)
                {
                    BeginInvoke(new Action(() => { UpdateErrorLog(text); }));
                }
                else
                {
                    LogDebug("ERROR", text);
                }
            }
            catch { }
        }


        private void InitializeDebugConsoleMenu()
        {
            if (ToolsDebugConsoleMenu != null) return;

            ToolsRpfUnlockerMenu = new ToolStripMenuItem(UiText.T("menu.tools.rpfUnlocker", "RPF Unlocker"));
            ToolsRpfUnlockerMenu.Click += ToolsRpfUnlockerMenu_Click;
            ToolsDebugConsoleMenu = new ToolStripMenuItem(UiText.T("menu.tools.debugConsole", "Консоль отладки"));
            ToolsDebugConsoleMenu.Click += ToolsDebugConsoleMenu_Click;
            ToolsMenu.DropDownItems.Clear();
            ToolsMenu.DropDownItems.Add(ToolsRpfUnlockerMenu);
            ToolsMenu.DropDownItems.Add(ToolsDebugConsoleMenu);
        }

        private void ToolsRpfUnlockerMenu_Click(object sender, EventArgs e)
        {
            using (var form = new RpfUnlockerForm(GetSuggestedRpfUnlockerPath()))
            {
                form.ShowDialog(this);
            }
        }

        private void ToolsDebugConsoleMenu_Click(object sender, EventArgs e)
        {
            ShowDebugConsole();
        }

        private void ShowDebugConsole()
        {
            if ((DebugConsole == null) || DebugConsole.IsDisposed)
            {
                DebugConsole = new DebugConsoleForm();
            }

            FormPositioning.ShowCentered(DebugConsole, this);
            DebugConsole.BringToFront();
        }

        private string GetSuggestedRpfUnlockerPath()
        {
            var selectedItem = GetSelectedListItem();
            var selectedArchive = ResolveArchiveFixTargetPath(selectedItem);
            if (!string.IsNullOrEmpty(selectedArchive))
            {
                return selectedArchive;
            }

            var selectedFolder = MainTreeView.SelectedNode?.Tag as MainTreeFolder;
            var selectedFolderArchive = ResolveArchiveFixTargetPath(selectedFolder);
            if (!string.IsNullOrEmpty(selectedFolderArchive))
            {
                return selectedFolderArchive;
            }

            var currentFolderArchive = ResolveArchiveFixTargetPath(CurrentFolder);
            if (!string.IsNullOrEmpty(currentFolderArchive))
            {
                return currentFolderArchive;
            }

            return string.Empty;
        }

        public void LogDebug(string category, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            var line = "[RPF Explorer] [" + category + "] " + text;
            Debug.WriteLine(line);
            CrashLogger.Log(line);
            DebugConsole?.AppendLog("[" + category + "] " + text);
        }

        private void BeginStartupScanProfiling()
        {
            lock (StartupScanProfileSyncRoot)
            {
                StartupScanProfileEntries.Clear();
                StartupScanStopwatch = Stopwatch.StartNew();
                StartupScanProfilingActive = true;
            }

            LogDebug("STARTUPSCAN", "Startup scan profiling started.");
        }

        private void RecordStartupScanProfile(string kind, string path, long elapsedMs, string notes = null)
        {
            if (!StartupScanProfilingActive) return;

            lock (StartupScanProfileSyncRoot)
            {
                if (!StartupScanProfilingActive) return;

                StartupScanProfileEntries.Add(new StartupScanProfileEntry
                {
                    Kind = kind ?? "UNKNOWN",
                    Path = path ?? string.Empty,
                    ElapsedMs = elapsedMs,
                    Notes = notes ?? string.Empty
                });
            }
        }

        private void CompleteStartupScanProfiling()
        {
            List<StartupScanProfileEntry> entries;
            long totalElapsedMs;

            lock (StartupScanProfileSyncRoot)
            {
                if (!StartupScanProfilingActive)
                {
                    return;
                }

                StartupScanProfilingActive = false;
                StartupScanStopwatch?.Stop();
                totalElapsedMs = StartupScanStopwatch?.ElapsedMilliseconds ?? 0;
                entries = StartupScanProfileEntries
                    .OrderByDescending(e => e.ElapsedMs)
                    .ToList();
            }

            var reportPath = GetStartupScanReportPath();
            var summary = new StringBuilder();
            summary.AppendLine("RPF Explorer startup scan profile");
            summary.AppendLine("Generated: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            summary.AppendLine("Total startup scan: " + totalElapsedMs + " ms");
            summary.AppendLine("Entries: " + entries.Count);
            summary.AppendLine();
            summary.AppendLine("Top " + Math.Min(StartupScanTopCount, entries.Count) + " slowest startup scan items:");

            foreach (var entry in entries.Take(StartupScanTopCount).Select((item, index) => new { item, index }))
            {
                summary.AppendLine((entry.index + 1) + ". " + entry.item.ElapsedMs + " ms | " + entry.item.Kind + " | " + entry.item.Path + FormatStartupScanNotes(entry.item.Notes));
                LogDebug("STARTUPSCAN", "TOP " + (entry.index + 1) + ": " + entry.item.ElapsedMs + " ms | " + entry.item.Kind + " | " + entry.item.Path + FormatStartupScanNotes(entry.item.Notes));
            }

            summary.AppendLine();
            summary.AppendLine("All startup scan items:");
            foreach (var entry in entries)
            {
                summary.AppendLine(entry.ElapsedMs + " ms | " + entry.Kind + " | " + entry.Path + FormatStartupScanNotes(entry.Notes));
            }

            try
            {
                var directory = Path.GetDirectoryName(reportPath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                File.WriteAllText(reportPath, summary.ToString(), Encoding.UTF8);
                LogDebug("STARTUPSCAN", "Full startup scan report saved: " + reportPath);
            }
            catch (Exception ex)
            {
                LogDebug("STARTUPSCAN", "Failed to save startup scan report: " + ex.Message);
            }
        }

        private string GetStartupScanReportPath()
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(appData, "CodeWalker", "RpfExplorer", "startup-scan-profile.log");
        }

        private string FormatStartupScanNotes(string notes)
        {
            return string.IsNullOrWhiteSpace(notes) ? string.Empty : " | " + notes;
        }

        public void Navigate(MainTreeFolder f)
        {
            if (!Ready) return;
            if (f == CurrentFolder) return; //already there!
            if (f.IsSearchResults)
            {
                AddMainTreeViewRoot(f); //add the current search result node

                TreeNode sr = FindTreeNode(f, null);
                if (sr != null)
                {
                    MainTreeView.SelectedNode = sr; //navigate to the new search results node
                }

                foreach (TreeNode tn in MainTreeView.Nodes)
                {
                    var tnf = tn.Tag as MainTreeFolder;
                    if ((tn != sr) && (tnf != null) && (tnf.IsSearchResults))
                    {
                        MainTreeView.Nodes.Remove(tn); //remove existing search result node
                        break;
                    }
                }

                return;
            }
            List<MainTreeFolder> hierarchy = new List<MainTreeFolder>();
            var pf = f;
            while (pf != null)
            {
                hierarchy.Add(pf);
                pf = pf.Parent;
            }
            TreeNode n = null;
            for (int i = hierarchy.Count - 1; i >= 0; i--)
            {
                n = FindTreeNode(hierarchy[i], n);
            }
            if (n != null)
            {
                if (MainTreeView.SelectedNode != n)
                {
                    MainTreeView.SelectedNode = n; //this will trigger everything else
                }
            }
            else
            {
                Navigate(f.Path); //try again using the path string...
                //NavigateFailed(f.Path); //unable to navigate...
            }
        }
        public void Navigate(string path)
        {
            if (!Ready) return;
            var pathl = path.ToLowerInvariant().Replace('/', '\\');
            if ((CurrentFolder != null) && (CurrentFolder.Path.ToLowerInvariant() == pathl)) return; //already there
            var root = RootFolder;
            var relpath = pathl;
            if (pathl.Contains(':'))
            {
                foreach (var extf in ExtraRootFolders)
                {
                    if (extf == null) continue;
                    if (pathl.StartsWith(extf.FullPath, StringComparison.InvariantCultureIgnoreCase))
                    {
                        root = extf;
                        relpath = pathl.Substring(extf.FullPath.Length);
                        break;
                    }
                }
            }
            
            var hierarchy = relpath.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            TreeNode n = root.TreeNode;// FindTreeNode("gta v", null);
            if (!string.IsNullOrEmpty(path))
            {
                for (int i = 0; i < hierarchy.Length; i++)
                {
                    n = FindTreeNode(hierarchy[i], n);
                }
            }
            if (n != null)
            {
                if (MainTreeView.SelectedNode != n)
                {
                    MainTreeView.SelectedNode = n; //this will trigger everything else
                }
            }
            else
            {
                NavigateFailed(path); //unable to navigate...
            }
        }
        private void NavigateFailed(string path)
        {
            MessageBox.Show(string.Format(UiText.T("message.unableNavigate", "Не удалось перейти к \"{0}\"."), path));
        }
        private void NavigateComplete(MainTreeFolder prevFolder)
        {
            //called after the CurrentFolder and CurrentFiles have changed. 

            UpdateNavigateUI();
            EnsureEditModeWarning();

            if (!HistoryNavigating) //only do this if not currently navigating forward or back
            {
                if (prevFolder != null)
                {
                    ForwardSteps.Clear();
                    PushHistoryStep(BackSteps, prevFolder.Path);
                }
                UpdateHistoryUI();
            }

            GoButton.Enabled = true;
            RefreshButton.Enabled = true;
            SearchButton.Enabled = true;
            SearchButton.Checked = false;
            SearchFilterButton.Checked = false;
            EditModeButton.Enabled = true;
            SyncHeaderState();

            RefreshOpenedPhysicalFolder(CurrentFolder);
        }

        public void GoUp(MainTreeFolder toFolder = null)
        {
            var fld = (toFolder == null) ? CurrentFolder?.Parent : toFolder;
            if (fld == null) return;
            Navigate(fld);
        }
        public void GoBack(string toPath = null)
        {
            if (BackSteps.Count == 0) return;
            var targetPath = BackSteps.Pop();
            var currentPath = CurrentFolder?.Path;

            if (!string.IsNullOrEmpty(currentPath))
            {
                PushHistoryStep(ForwardSteps, currentPath);
            }

            while (!string.IsNullOrEmpty(toPath) &&
                   !string.Equals(targetPath, toPath, StringComparison.InvariantCultureIgnoreCase) &&
                   (BackSteps.Count > 0))
            {
                PushHistoryStep(ForwardSteps, targetPath);
                targetPath = BackSteps.Pop();
            }

            HistoryNavigating = true;
            Navigate(targetPath);
            HistoryNavigating = false;
            UpdateHistoryUI();
        }
        public void GoForward(string toPath = null)
        {
            if (ForwardSteps.Count == 0) return;
            var targetPath = ForwardSteps.Pop();
            var currentPath = CurrentFolder?.Path;

            if (!string.IsNullOrEmpty(currentPath))
            {
                PushHistoryStep(BackSteps, currentPath);
            }

            while (!string.IsNullOrEmpty(toPath) &&
                   !string.Equals(targetPath, toPath, StringComparison.InvariantCultureIgnoreCase) &&
                   (ForwardSteps.Count > 0))
            {
                PushHistoryStep(BackSteps, targetPath);
                targetPath = ForwardSteps.Pop();
            }

            HistoryNavigating = true;
            Navigate(targetPath);
            HistoryNavigating = false;
            UpdateHistoryUI();
        }

        private void PushHistoryStep(Stack<string> historyStack, string path)
        {
            if (historyStack == null) return;
            if (string.IsNullOrWhiteSpace(path)) return;
            if ((historyStack.Count > 0) && string.Equals(historyStack.Peek(), path, StringComparison.InvariantCultureIgnoreCase))
            {
                return;
            }
            historyStack.Push(path);
        }

        private string GetHistoryStepText(string path)
        {
            return string.IsNullOrWhiteSpace(path) ? "(Unknown)" : path;
        }

        private void UpdateNavigateUI()
        {
            UpButton.DropDownItems.Clear();
            var pf = CurrentFolder?.Parent;
            int i = 0;
            while (pf != null)
            {
                var button = UpButton.DropDownItems.Add(pf.GetToolText());
                button.Tag = pf;
                button.Click += UpListButton_Click;
                pf = pf.Parent;
                if (i >= 10) break;
            }
            UpButton.Enabled = (UpButton.DropDownItems.Count > 0);
            SyncHeaderState();
        }
        private void UpdateHistoryUI()
        {
            if ((BackButton == null) || (ForwardButton == null)) return;
            if ((BackButton.DropDownItems == null) || (ForwardButton.DropDownItems == null)) return;

            BackButton.DropDownItems.Clear();
            ForwardButton.DropDownItems.Clear();
            int i = 0;
            foreach (var step in BackSteps)
            {
                if (string.IsNullOrWhiteSpace(step)) continue;
                var button = BackButton.DropDownItems.Add(GetHistoryStepText(step));
                button.Tag = step;
                button.Click += BackListButton_Click;
                i++;
                if (i >= 10) break;
            }
            i = 0;
            foreach (var step in ForwardSteps)
            {
                if (string.IsNullOrWhiteSpace(step)) continue;
                var button = ForwardButton.DropDownItems.Add(GetHistoryStepText(step));
                button.Tag = step;
                button.Click += ForwardListButton_Click;
                i++;
                if (i >= 10) break;
            }
            BackButton.Enabled = (BackSteps.Count > 0);
            ForwardButton.Enabled = (ForwardSteps.Count > 0);
            SyncHeaderState();
        }
        private void UpdateSelectionUI()
        {
            var ic = GetMainListDisplayCount();
            var selectedItems = GetSelectedMainListItems();
            var sc = selectedItems.Count;
            var str = string.Format(UiText.T("status.itemsShown", "показано элементов: {0}"), ic);
            bool isitem = false;
            bool isfile = false;
            bool issearch = CurrentFolder?.IsSearchResults ?? false;
            bool canview = false;
            bool canedit = false;
            bool canexportxml = false;
            bool canimport = EditMode && !issearch;// && (CurrentFolder?.RpfFolder != null);
            bool canpaste = EditMode && (CopiedFiles.Count > 0);

            long selectedBytes = 0;
            if (sc != 0)
            {
                long bc = 0;
                foreach (var file in selectedItems)
                {
                    if ((file.Folder == null) || (file.Folder.RpfFile != null))
                    {
                        bc += file.FileSize;
                    }

                    isitem = true;
                    isfile = isfile || (file.Folder == null);
                    canview = canview || CanViewFile(file);
                    canexportxml = canexportxml || CanExportXml(file);
                    canedit = EditMode && !issearch;
                }
                str += ", " + sc.ToString() + " selected";
                selectedBytes = bc;
                if (bc > 0)
                {
                    str += ", " + TextUtil.GetBytesReadable(bc);
                }
            }
            UpdateStatus(str);
            UpdateMiniStatus(ic, sc, selectedBytes);



            EditViewMenu.Enabled = canview;
            EditViewHexMenu.Enabled = isfile;

            EditExportXmlMenu.Enabled = canexportxml;
            EditExtractRawMenu.Enabled = isfile;

            EditImportRawMenu.Visible = canimport;
            EditImportFbxMenu.Visible = canimport;
            EditImportXmlMenu.Visible = canimport;
            EditImportMenuSeparator.Visible = canimport;

            EditCopyMenu.Enabled = isfile;
            EditCopyPathMenu.Enabled = isitem;
            EditPasteMenu.Enabled = canpaste;
            EditPasteMenu.Visible = EditMode;

            EditRenameMenu.Visible = canedit;
            EditDeleteMenu.Visible = canedit;
            EditEditModeMenuSeparator.Visible = canedit;

        }

        private TreeNode FindTreeNode(MainTreeFolder f, TreeNode parent)
        {
            var tnc = (parent != null) ? parent.Nodes : MainTreeView.Nodes;
            foreach (TreeNode node in tnc)
            {
                if (node.Tag == f)
                {
                    return node;
                }
            }
            return null;
        }
        private TreeNode FindTreeNode(string text, TreeNode parent)
        {
            var tnc = (parent != null) ? parent.Nodes : MainTreeView.Nodes;
            foreach (TreeNode node in tnc)
            {
                if (node.Text.ToLowerInvariant() == text)
                {
                    return node;
                }
            }
            return null;
        }



        private void RefreshMainTreeView()
        {
            Ready = false;
            AllRpfs = null;

            ClearMainTreeView();

            UpdateStatus(UiText.T("status.scanning", "Сканирование..."));

            var root = new MainTreeFolder();
            root.FullPath = GTAFolder.GetCurrentGTAFolderWithTrailingSlash();
            root.Path = "";
            root.Name = "GTA V";
            RootFolder = root;

            BuildMainTreeViewRoot(root, false);


            var remFolders = new List<MainTreeFolder>();

            foreach (var extraroot in ExtraRootFolders)
            {
                extraroot.Clear();

                if (Directory.Exists(extraroot.FullPath))
                {
                    BuildMainTreeViewRoot(extraroot, true);
                }
                else
                {
                    remFolders.Add(extraroot);
                }
            }

            foreach (var remFolder in remFolders)
            {
                ExtraRootFolders.Remove(remFolder);
            }


            RunOnUiThread(() => PopulateMainTreeViewIncremental(root, ExtraRootFolders.ToList()));
        }
        private void BuildMainTreeViewRoot(MainTreeFolder f, bool extra = false)
        {
            var rootStopwatch = StartupScanProfilingActive ? Stopwatch.StartNew() : null;
            var allRpfs = new List<RpfFile>();
            ScanFileSystemFolderOneLevel(f, allRpfs, extra, f.FullPath);
            f.IsFileSystemScanned = true;

            if (!extra && (AllRpfs == null))
            {
                AllRpfs = allRpfs;
            }

            if (rootStopwatch != null)
            {
                rootStopwatch.Stop();
                RecordStartupScanProfile(
                    extra ? "extra-root" : "root",
                    f.FullPath,
                    rootStopwatch.ElapsedMilliseconds,
                    (allRpfs?.Count ?? 0).ToString() + " rpfs");
            }
        }
        private void RefreshMainTreeViewRoot(MainTreeFolder f, bool extra = false)
        {
            var rootStopwatch = StartupScanProfilingActive ? Stopwatch.StartNew() : null;
            var allRpfs = new List<RpfFile>();
            ScanFileSystemFolderOneLevel(f, allRpfs, extra, f.FullPath);
            f.IsFileSystemScanned = true;

            AddMainTreeViewRoot(f);

            if (f.Children != null)
            {
                f.Children.Sort((n1, n2) => n1.Name.CompareTo(n2.Name));

                foreach (var node in f.Children)
                {
                    AddMainTreeViewNode(node);
                }
            }

            if (!extra && (AllRpfs == null))
            {
                AllRpfs = allRpfs;
            }

            if (rootStopwatch != null)
            {
                rootStopwatch.Stop();
                RecordStartupScanProfile(extra ? "EXTRA_ROOT" : "ROOT", f.FullPath, rootStopwatch.ElapsedMilliseconds, "children=" + (f.Children?.Count ?? 0) + ";files=" + (f.Files?.Count ?? 0));
            }

        }

        private void BuildPhysicalTreeRecursive(MainTreeFolder parent, List<RpfFile> allRpfs, bool extra, string rootFullPath)
        {
            var directoryStopwatch = StartupScanProfilingActive ? Stopwatch.StartNew() : null;
            if ((parent == null) || string.IsNullOrWhiteSpace(parent.FullPath) || !Directory.Exists(parent.FullPath))
            {
                return;
            }

            parent.Children = null;
            parent.Files = null;
            parent.ListItems = null;

            foreach (var entryPath in EnumerateFileSystemEntriesSafe(parent.FullPath))
            {
                var isFile = File.Exists(entryPath);
                var name = System.IO.Path.GetFileName(entryPath);

                if (isFile)
                {
                    if (entryPath.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))
                    {
                UpdateStatus(string.Format(UiText.T("status.scanningPath", "Сканирование {0}..."), entryPath));
                        var treePath = GetTreePathForPhysicalEntry(entryPath, rootFullPath, extra);
                        var rpf = new RpfFile(entryPath, treePath);
                        var rpfNode = CreateRpfTreeFolder(rpf, treePath, entryPath);
                        var rpfStopwatch = StartupScanProfilingActive ? Stopwatch.StartNew() : null;
                        var scanned = rpf.EnsureScanned(UpdateStatus, UpdateErrorLog);
                        if (rpfStopwatch != null)
                        {
                            rpfStopwatch.Stop();
                            RecordStartupScanProfile("RPF", entryPath, rpfStopwatch.ElapsedMilliseconds, "ok=" + scanned + ";entries=" + (rpf.AllEntries?.Count ?? 0));
                        }

                        if (scanned)
                        {
                            rpfNode.RpfFolder = rpf.Root;
                            RecurseMainTreeViewRPF(rpfNode, allRpfs, BuildArchiveDisplayRootPath(entryPath, extra, rootFullPath));
                        }
                        else
                        {
                            LogDebug("RPF", "Initial eager scan failed: " + entryPath + " | error=" + (rpf.LastError ?? "<null>"));
                            allRpfs.Add(rpf);
                        }

                        parent.AddChild(rpfNode);
                    }
                    else
                    {
                        parent.AddFile(entryPath);
                    }

                    continue;
                }

                if (!Directory.Exists(entryPath)) continue;
                if (ShouldSkipStartupPhysicalFolder(entryPath, rootFullPath, extra))
                {
                    LogDebug("SCAN", "Skipped startup folder: " + entryPath);
                    continue;
                }

                var childTreePath = GetTreePathForPhysicalEntry(entryPath, rootFullPath, extra);
                var child = CreateRootDirTreeFolder(name, childTreePath, entryPath);
                parent.AddChild(child);
                BuildPhysicalTreeRecursive(child, allRpfs, extra, rootFullPath);
            }

            if (parent.Children != null)
            {
                parent.Children.Sort((n1, n2) => n1.Name.CompareTo(n2.Name));
            }
            parent.IsFileSystemScanned = true;
            if (directoryStopwatch != null)
            {
                directoryStopwatch.Stop();
                RecordStartupScanProfile("DIR", parent.FullPath, directoryStopwatch.ElapsedMilliseconds, "children=" + (parent.Children?.Count ?? 0) + ";files=" + (parent.Files?.Count ?? 0));
            }
        }

        private bool ShouldSkipStartupPhysicalFolder(string folderPath, string rootFullPath, bool extra)
        {
            if (extra || string.IsNullOrWhiteSpace(folderPath) || string.IsNullOrWhiteSpace(rootFullPath))
            {
                return false;
            }

            var relative = GetTreePathForPhysicalEntry(folderPath, rootFullPath, false);
            if (string.IsNullOrWhiteSpace(relative))
            {
                return false;
            }

            var firstSegment = relative.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            return !string.IsNullOrWhiteSpace(firstSegment) && StartupExcludedRootFolders.Contains(firstSegment);
        }

        private string GetTreePathForPhysicalEntry(string fullPath, string rootFullPath, bool extra)
        {
            if (extra) return fullPath;
            var normalizedRoot = (rootFullPath ?? string.Empty).TrimEnd('\\');
            var normalizedPath = fullPath ?? string.Empty;
            if (string.IsNullOrEmpty(normalizedRoot)) return normalizedPath.TrimStart('\\');
            if (!normalizedPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase)) return normalizedPath.TrimStart('\\');
            return normalizedPath.Substring(normalizedRoot.Length).TrimStart('\\');
        }

        private string BuildArchiveDisplayRootPath(string archivePath, bool extra, string rootFullPath)
        {
            var basePath = extra ? archivePath : (rootFullPath ?? string.Empty).TrimEnd('\\');
            if (string.IsNullOrEmpty(basePath)) return archivePath + "\\";
            return basePath.TrimEnd('\\') + "\\";
        }
        private void RecurseMainTreeViewRPF(MainTreeFolder f, List<RpfFile> allRpfs, string rootpath = null)
        {
            var gamepath = GTAFolder.GetCurrentGTAFolderWithTrailingSlash();
            if (rootpath == null)
            {
                rootpath = string.IsNullOrEmpty(f?.FullPath) ? gamepath : f.FullPath.TrimEnd('\\') + "\\";
            }

            var fld = f.RpfFolder;
            if (fld != null)
            {
                if (fld.Directories != null)
                {
                    foreach (var dir in fld.Directories)
                    {
                        var relpath = dir.Path.Substring(fld.Path.Length);
                        var fullpath = CombineDisplayPath(f.FullPath, relpath);
                        var dirpath = dir.Path;
                        if (fullpath.StartsWith(gamepath, StringComparison.InvariantCultureIgnoreCase) == false)
                        {
                            dirpath = fullpath;
                        }
                        var dtnf = CreateRpfDirTreeFolder(dir, dirpath, fullpath);
                        f.AddChild(dtnf);
                        RecurseMainTreeViewRPF(dtnf, allRpfs, rootpath);
                    }
                }
            }

            var rpf = f.RpfFile;
            if (rpf != null)
            {
                allRpfs.Add(rpf);

                if (rpf.Children != null)
                {
                    foreach (var child in rpf.Children)
                    {
                        var cpath = Path.IsPathRooted(child.Path) ? child.Path : CombineDisplayPath(rootpath, child.Path);
                        var treePath = (rootpath != gamepath) ? cpath : child.Path;
                        var ctnf = CreateRpfTreeFolder(child, treePath, cpath);
                        LogDebug("RPF", "Add child RPF to tree: " + child.Name + " | childPath=" + child.Path + " | treePath=" + treePath + " | full=" + cpath);
                        f.AddChildToHierarchy(ctnf);
                        RecurseMainTreeViewRPF(ctnf, allRpfs, rootpath);
                    }
                }

                //JenkIndex.Ensure(rpf.Name);
                if (rpf.AllEntries != null)
                {
                    foreach (RpfEntry entry in rpf.AllEntries)
                    {
                        if (string.IsNullOrEmpty(entry.NameLower)) continue;
                        var shortnamel = entry.GetShortNameLower();
                        JenkIndex.Ensure(shortnamel);
                        entry.ShortNameHash = JenkHash.GenHash(shortnamel);
                        entry.NameHash = JenkHash.GenHash(entry.NameLower);
                    }
                }
            }
        }

        private string CombineDisplayPath(string basePath, string relativePath)
        {
            if (string.IsNullOrWhiteSpace(basePath)) return relativePath ?? string.Empty;
            if (string.IsNullOrWhiteSpace(relativePath)) return basePath;

            var normalizedBase = basePath.Replace('/', '\\');
            var normalizedRelative = relativePath.Replace('/', '\\').TrimStart('\\');
            if (normalizedBase.EndsWith("\\", StringComparison.Ordinal))
            {
                return normalizedBase + normalizedRelative;
            }
            return normalizedBase + "\\" + normalizedRelative;
        }
        private void ClearMainTreeView()
        {
            try
            {
                if (InvokeRequired)
                {
                    RunOnUiThread(ClearMainTreeView);
                }
                else
                {
                    GoButton.Enabled = false;
                    UpButton.Enabled = false;
                    BackButton.Enabled = false;
                    ForwardButton.Enabled = false;
                    RefreshButton.Enabled = false;
                    SearchButton.Enabled = false;
                    EditModeButton.Enabled = false;
                    SyncHeaderState();
                    MainTreeView.Nodes.Clear();
                    ApplyMainListVirtualSize(0); //also clear the list view...
                }
            }
            catch { }
        }
        private void AddMainTreeViewRoot(MainTreeFolder f)
        {
            try
            {
                if (InvokeRequired)
                {
                    RunOnUiThread(() => AddMainTreeViewRoot(f));
                }
                else
                {
                    int imgIndex = GetFolderImageIndex(f);
                    var rn = MainTreeView.Nodes.Add(f.Path, f.Name, imgIndex, imgIndex);
                    rn.ToolTipText = f.FullPath;
                    rn.Tag = f;
                    f.TreeNode = rn;
                }
            }
            catch { }
        }
        private void AddMainTreeViewNode(MainTreeFolder f)
        {
            try
            {
                if (InvokeRequired)
                {
                    RunOnUiThread(() => AddMainTreeViewNode(f));
                }
                else
                {
                    string n = f.Name;
                    var root = f.Parent?.TreeNode;

                    RecurseAddMainTreeViewNodes(f, root);

                    root.Expand();
                }
            }
            catch { }
        }
        private void RecurseAddMainTreeViewNodes(MainTreeFolder f, TreeNode parent)
        {
            int imgIndex = GetFolderImageIndex(f);

            var nc = (parent != null) ? parent.Nodes : MainTreeView.Nodes;

            var tn = nc.Add(f.Path, f.Name, imgIndex, imgIndex);

            tn.ToolTipText = f.Path;
            tn.Tag = f;

            f.TreeNode = tn;

            if (f.Children != null)
            {
                f.Children.Sort((n1, n2) => n1.Name.CompareTo(n2.Name));

                foreach (var child in f.Children)
                {
                    RecurseAddMainTreeViewNodes(child, tn);
                }
            }
        }
        private TreeNode AddMainTreeViewNodeShallow(MainTreeFolder f, TreeNode parent)
        {
            int imgIndex = GetFolderImageIndex(f);
            var nc = (parent != null) ? parent.Nodes : MainTreeView.Nodes;
            var tn = nc.Add(f.Path, f.Name, imgIndex, imgIndex);
            tn.ToolTipText = f.Path;
            tn.Tag = f;
            f.TreeNode = tn;
            return tn;
        }

        private void PopulateMainTreeViewIncremental(MainTreeFolder root, List<MainTreeFolder> extraRoots)
        {
            if (IsDisposed || MainTreeView == null) return;

            var queue = new Queue<MainTreeFolder>();
            MainTreeView.BeginUpdate();
            try
            {
                AddMainTreeViewRoot(root);
                AddVisibleTreeChildren(root);

                foreach (var extraRoot in extraRoots ?? Enumerable.Empty<MainTreeFolder>())
                {
                    AddMainTreeViewRoot(extraRoot);
                    AddVisibleTreeChildren(extraRoot);
                }
            }
            finally
            {
                MainTreeView.EndUpdate();
            }

            PopulateMainTreeViewChunk(queue);
        }

        private void EnqueueChildren(MainTreeFolder folder, Queue<MainTreeFolder> queue)
        {
            if ((folder?.Children == null) || (queue == null)) return;

            folder.Children.Sort((n1, n2) => n1.Name.CompareTo(n2.Name));
            foreach (var child in folder.Children)
            {
                queue.Enqueue(child);
            }
        }

        private void PopulateMainTreeViewChunk(Queue<MainTreeFolder> queue)
        {
            if (IsDisposed || MainTreeView == null || queue == null) return;

            const int TreeNodesPerChunk = 250;
            var added = 0;
            MainTreeView.BeginUpdate();
            try
            {
                while ((queue.Count > 0) && (added < TreeNodesPerChunk))
                {
                    var folder = queue.Dequeue();
                    AddMainTreeViewNodeShallow(folder, folder.Parent?.TreeNode);
                    EnqueueChildren(folder, queue);
                    added++;
                }
            }
            finally
            {
                MainTreeView.EndUpdate();
            }

            if (queue.Count > 0)
            {
                BeginInvoke(new Action(() => PopulateMainTreeViewChunk(queue)));
                return;
            }

            Ready = true;
            MainTreeViewRefreshComplete();
        }

        private void AddVisibleTreeChildren(MainTreeFolder folder)
        {
            if (folder?.Children == null) return;

            folder.Children.Sort((n1, n2) => n1.Name.CompareTo(n2.Name));
            foreach (var child in folder.Children)
            {
                var node = AddMainTreeViewNodeShallow(child, folder.TreeNode);
                AddLazyTreePlaceholderIfNeeded(node, child);
            }
        }

        private void AddLazyTreePlaceholderIfNeeded(TreeNode node, MainTreeFolder folder)
        {
            if ((node == null) || (folder == null)) return;
            var hasKnownChildren = (folder.Children != null) && (folder.Children.Count > 0);
            var canLazyScanPhysical = !folder.IsFileSystemScanned
                && (folder.RpfFile == null)
                && (folder.RpfFolder == null)
                && !string.IsNullOrEmpty(folder.FullPath)
                && Directory.Exists(folder.FullPath);
            var canLazyScanRpf = (folder.RpfFile != null)
                && ((folder.RpfFile.Root == null) || (folder.RpfFile.LastException != null));
            if (!hasKnownChildren && !canLazyScanPhysical && !canLazyScanRpf) return;
            if (node.Nodes.ContainsKey(LazyTreePlaceholderKey)) return;
            node.Nodes.Add(LazyTreePlaceholderKey, string.Empty);
        }

        private void MainTreeView_BeforeExpandLazyLoad(object sender, TreeViewCancelEventArgs e)
        {
            var node = e.Node;
            var folder = node?.Tag as MainTreeFolder;
            if ((node == null) || (folder == null)) return;
            if (!node.Nodes.ContainsKey(LazyTreePlaceholderKey)) return;

            EnsureRpfFolderScannedBeforeOpen(folder, CurrentFolder);
            EnsureFileSystemFolderScannedBeforeOpen(folder);

            node.Nodes.Clear();
            MainTreeView.BeginUpdate();
            try
            {
                if (folder.Children != null)
                {
                    folder.Children.Sort((n1, n2) => n1.Name.CompareTo(n2.Name));
                    foreach (var child in folder.Children)
                    {
                        var childNode = AddMainTreeViewNodeShallow(child, node);
                        AddLazyTreePlaceholderIfNeeded(childNode, child);
                    }
                }
            }
            finally
            {
                MainTreeView.EndUpdate();
            }
        }
        private IEnumerable<string> EnumerateFileSystemEntriesSafe(string rootPath)
        {
            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(rootPath, "*", SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex)
            {
                LogDebug("SCAN", "Skipped folder: " + rootPath + " | " + ex.Message);
                yield break;
            }

            foreach (var entry in entries)
            {
                yield return entry;
            }
        }

        private void ScanAndAttachPendingRpfs(MainTreeFolder root, List<RpfFile> allRpfs, List<Tuple<string, string, MainTreeFolder, RpfFile>> pendingRpfs, bool extra)
        {
            if ((pendingRpfs == null) || (pendingRpfs.Count == 0)) return;

            LogDebug("TURBO", "Lazy RPF attach: " + pendingRpfs.Count + " archives. Scan will run when an RPF is opened.");

            foreach (var pending in pendingRpfs)
            {
                var path = pending.Item1;
                var relpath = pending.Item2;
                var parentnode = pending.Item3;
                var rpf = pending.Item4;
                var treePath = extra ? path : relpath;
                var node = CreateRpfTreeFolder(rpf, treePath, path);

                allRpfs.Add(rpf);

                if (parentnode != null)
                {
                    parentnode.AddChild(node);
                }
                else
                {
                    root.AddChild(node);
                }
            }
        }

        private void MainTreeViewRefreshComplete()
        {
            try
            {
                if (InvokeRequired)
                {
                    RunOnUiThread(MainTreeViewRefreshComplete);
                }
                else
                {
                    if (!FirstRefreshed && !string.IsNullOrEmpty(Settings.Default.RPFExplorerStartFolder))
                    {
                        Navigate(Settings.Default.RPFExplorerStartFolder);
                    }
            else if (!string.IsNullOrEmpty(PendingTreeRefreshNavigatePath))
                    {
                        var path = PendingTreeRefreshNavigatePath;
                        PendingTreeRefreshNavigatePath = null;
                        CurrentFolder = null;
                        Navigate(path);
                    }
                    else if (CurrentFolder != null)
                    {
                        if (CurrentFolder.IsSearchResults)
                        {
                            Search(CurrentFolder.SearchTerm);
                        }
                        else
                        {
                            var path = CurrentFolder.Path;
                            CurrentFolder = null;
                            Navigate(path);
                        }
                    }
                    else
                    {
                        Navigate(RootFolder);
                    }


                    if (!FirstRefreshed && Settings.Default.RPFExplorerStartInEditMode)
                    {
                        EnableEditMode(true, false);
                    }
                    FirstRefreshed = true;
                }
            }
            catch { }
        }
        private void AddNewFolderTreeNode(MainTreeFolder f)
        {
            if (CurrentFolder == null) return;

            RecurseAddMainTreeViewNodes(f, CurrentFolder.TreeNode);

            CurrentFolder.AddChild(f);

            RefreshMainListView();
        }
        private void EnsureRpfTreeNodeHierarchy(MainTreeFolder f)
        {
            //ensure this root rpf is in the tree, with all its children.
            //also create parent nodes if necessary
            //remove any existing node at this path first

            var relpath = f.Path.ToLowerInvariant();
            var hierarchy = relpath.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            var tf = RootFolder;
            var createdroot = (MainTreeFolder)null;
            for (int i = 0; i < hierarchy.Length - 1; i++)
            {
                var name = hierarchy[i];
                var tt = tf.FindChild(name);
                if (tt == null)//not found in hierarchy - need to create this tree folder object
                {
                    var tpath = tf.Path + "\\" + name;
                    var tfull = tf.FullPath + "\\" + name;
                    tt = CreateRootDirTreeFolder(name, tpath, tfull);
                    tf.AddChild(tt);
                    if (createdroot == null) createdroot = tt;
                }
                tf = tt;
            }

            var exchild = tf.FindChild(f.Name);
            if (exchild != null)
            {
                tf.RemoveChild(exchild);
                exchild.TreeNode?.Remove();
            }

            tf.AddChild(f);

            if (createdroot != null)
            {
                RecurseAddMainTreeViewNodes(createdroot, createdroot.Parent.TreeNode);
            }
            else
            {
                RecurseAddMainTreeViewNodes(f, tf.TreeNode);
            }

        }
        private MainTreeFolder CreateRpfTreeFolder(RpfFile rpf, string relpath, string fullpath)
        {
            var node = new MainTreeFolder();
            node.RpfFile = rpf;
            node.RpfFolder = rpf.Root;
            node.Name = rpf.Name;
            node.Path = relpath;
            node.FullPath = fullpath;
            return node;
        }
        private MainTreeFolder CreateRpfDirTreeFolder(RpfDirectoryEntry dir, string relpath, string fullpath)
        {
            var node = new MainTreeFolder();
            node.RpfFolder = dir;
            node.Name = dir.Name;
            node.Path = relpath;
            node.FullPath = fullpath;
            return node;
        }
        private MainTreeFolder CreateRootDirTreeFolder(string name, string path, string fullpath)
        {
            var node = new MainTreeFolder();
            node.Name = name;
            node.Path = path;
            node.FullPath = fullpath;
            return node;
        }
        private void RenameTreeFolder(MainTreeFolder f, string newname)
        {
            if (f.Parent == null) return;
            f.Name = newname;
            f.Path = f.Parent.Path + "\\" + newname.ToLowerInvariant();
            f.FullPath = f.Parent.FullPath + "\\" + newname;
            if (f.TreeNode != null)
            {
                f.TreeNode.Text = newname;
            }
            if (f.Children != null)
            {
                foreach (var item in f.Children)
                {
                    RenameTreeFolder(item, item.Name);//just to make sure the all the paths are correct...
                }
            }
            if (f.ListItems != null)
            {
                foreach (var item in f.ListItems)
                {
                    RenameListItem(item, item.Name);
                }
            }
        }
        private void RenameListItem(MainListItem i, string newname)
        {
            if (i.Parent == null) return;
            i.Name = newname;
            i.Path = i.Parent.Path + "\\" + newname.ToLowerInvariant();
            i.FullPath = i.Parent.FullPath + "\\" + newname;

            if (i.Parent == CurrentFolder)
            {
                int idx = CurrentFiles.IndexOf(i);
                if (idx >= 0)
                {
                    MainListView.RedrawItems(idx, idx, false);
                }
            }
        }
        private void RemoveTreeFolder(MainTreeFolder f)
        {
            if (f.Parent == null) return;

            f.Parent.Children?.Remove(f);

            if (f.TreeNode != null)
            {
                f.TreeNode.Remove();
            }
        }
        private void RemoveListItem(MainListItem i)
        {
            if (i.Parent == null) return;

            ApplyMainListVirtualSize(0);

            i.Parent.ListItems?.Remove(i);

            if (i.Parent == CurrentFolder)
            {
                CurrentFiles.Remove(i);//should really be the same list as above, but just in case...
            }

            ApplyMainListVirtualSize(CurrentFiles?.Count ?? 0);
        }
        private void EnsureImportedRpf(RpfFileEntry entry, RpfDirectoryEntry parentrpffldr)
        {
            if ((entry == null) || (parentrpffldr == null)) return;
            var newrpf = parentrpffldr.File?.FindChildArchive(entry);
            if (newrpf == null) return;

            //an RPF file was imported. add its structure to the UI!
            var rootpath = GTAFolder.GetCurrentGTAFolderWithTrailingSlash();
            var tnf = CreateRpfTreeFolder(newrpf, newrpf.Path, rootpath + newrpf.Path);
            CurrentFolder.AddChildToHierarchy(tnf);
            var pfolder = tnf.Parent;
            if (pfolder.Children != null)
            {
                //make sure any existing (replaced!) one is removed first!
                foreach (var child in pfolder.Children)
                {
                    if ((child != tnf) && (child.Path == tnf.Path))
                    {
                        pfolder.Children.Remove(child);
                        child.TreeNode.Remove();
                        break;
                    }
                }
            }
            RecurseMainTreeViewRPF(tnf, AllRpfs);
            RecurseAddMainTreeViewNodes(tnf, pfolder.TreeNode);
        }
        private void EnsureImportedFolder(RpfDirectoryEntry entry, RpfDirectoryEntry parentrpffldr)
        {
            if ((entry == null) || (parentrpffldr == null)) return;

            var rootpath = GTAFolder.GetCurrentGTAFolderWithTrailingSlash();
            var tnf = CreateRpfDirTreeFolder(entry, entry.Path, rootpath + entry.Path);
            CurrentFolder.AddChildToHierarchy(tnf);

            if (tnf.Parent.TreeNode != null)
            {
                RecurseAddMainTreeViewNodes(tnf, tnf.Parent.TreeNode);
            }

            foreach (var subdir in entry.Directories)
            {
                EnsureImportedFolder(subdir, entry);
            }
            foreach (var subfile in entry.Files)
            {
                EnsureImportedRpf(subfile, entry);
            }
        }

        public void RefreshMainListViewInvoke()
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => { RefreshMainListView(); }));
            }
            else
            {
                RefreshMainListView();
            }
        }
        private void RefreshMainListView(bool preserveViewport = false)
        {
            var viewState = preserveViewport ? CaptureMainListViewState() : null;
            SuspendMainListViewRedraw();
            try
            {
                if (CurrentFolder != null)
                {
                    if (!CurrentFolder.IsSearchResults)
                    {
                        CurrentFolder.ListItems = null; //makes sure to rebuild the current files list
                    }
                    CurrentFiles = CurrentFolder.GetListItems();
                    PrimeLocalModelFolderScan(CurrentFolder, CurrentFiles);

                    CacheMainListDetailsTurbo(CurrentFiles);

                    SortMainListView(SortColumnIndex, SortDirection); //sorts CurrentItems and sets VirtualListSize

                    ShowMainListViewPathColumn(CurrentFolder.IsSearchResults);
                    RestoreMainListViewState(viewState);
                }
                else
                {
                    CurrentFiles = null;
                    ApplyMainListVirtualSize(0);
                    UpdateSelectionUI();

                    ShowMainListViewPathColumn(false);
                }
            }
            finally
            {
                ResumeMainListViewRedraw(true);
            }
        }
        private void PrimeLocalModelFolderScan(MainTreeFolder folder, List<MainListItem> files)
        {
            if (folder == null || files == null || files.Count == 0) return;

            var fullPath = folder.FullPath;
            if (string.IsNullOrWhiteSpace(fullPath)) return;
            if (!Directory.Exists(fullPath)) return;

            var hasYdd = files.Any(file =>
            {
                var name = file?.Name ?? file?.File?.Name;
                return !string.IsNullOrEmpty(name) && name.EndsWith(".ydd", StringComparison.OrdinalIgnoreCase);
            });

            if (!hasYdd) return;

            ModelViewer.ModelViewerSceneAdapter.PrimeLocalFolderTextureScan(fullPath);
        }
        private void CacheMainListDetailsTurbo(List<MainListItem> files)
        {
            if ((files == null) || (files.Count == 0)) return;

            var workers = Math.Max(1, (int)Math.Ceiling(Environment.ProcessorCount * TurboCpuUtilization));
            if ((files.Count < TurboCacheThreshold) || (workers <= 1))
            {
                foreach (var file in files)
                {
                    file.CacheDetails(this);
                }
                return;
            }

            UpdateStatus(string.Format(UiText.T("status.turboIndexing", "Турбо-индексация: {0} элементов, потоков: {1}..."), files.Count, workers));
            Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = workers }, file =>
            {
                file.CacheDetails(this);
            });
        }

        private void SortMainListView(int col, SortOrder dir)
        {
            if (dir == SortOrder.None) dir = SortOrder.Ascending; //none not supported for actual sorting!

            SortColumnIndex = col;
            SortDirection = dir;

            MainListView.SetSortIcon(col, dir);

            if (CurrentFiles == null)
            {
                ApplyMainListVirtualSize(0);
                return;
            }

            CurrentFiles = CurrentFiles.Where(i => (i != null) && !i.IsGroupHeader).ToList();
            CurrentFiles.Sort((i1, i2) => i1.SortCompare(i2, col, dir));
            ApplyMainListCategories();

            ApplyMainListVirtualSize(CurrentFiles.Count);

            UpdateListIndex();
            UpdateSelectionUI();
        }

        private void ApplyMainListVirtualSize(int size)
        {
            if (MainListView.IsDisposed) return;

            size = Math.Max(0, size);
            MainListRetrieveLogRemaining = 8;
            MainListDrawLogRemaining = 8;

            LogDebug("LISTPAINT",
                "Apply count=" + size.ToString()
                + " mode=virtual"
                + " folder=" + (CurrentFolder?.Path ?? CurrentFolder?.Name ?? "(null)")
                + " handle=" + MainListView.IsHandleCreated.ToString()
                + " view=" + MainListView.View.ToString());

            MainListView.BeginUpdate();
            try
            {
                if (!MainListView.VirtualMode)
                {
                    MainListView.Items.Clear();
                    MainListView.VirtualMode = true;
                }

                MainListMaterializedMode = false;
                MainListView.VirtualListSize = size;
            }
            finally
            {
                MainListView.EndUpdate();
            }

            if ((size > 0) && (MainListView.SelectedIndices.Count == 0))
            {
                MainListView.EnsureVisible(0);
            }
            ForceMainListViewRepaint();
            QueueMainListVisibleRowsRedraw();
        }

        private void QueueMainListVisibleRowsRedraw()
        {
            if ((MainListView == null) || MainListView.IsDisposed || !MainListView.IsHandleCreated) return;
            if (MainListViewRedrawSuspendCount > 0) return;

            BeginInvoke(new Action(() =>
            {
                if ((MainListView == null) || MainListView.IsDisposed || !MainListView.IsHandleCreated) return;
                if (MainListViewRedrawSuspendCount > 0) return;

                var count = MainListView.VirtualListSize;
                if (MainListMaterializedMode)
                {
                    ForceMainListViewRepaint();
                    return;
                }

                if (count <= 0)
                {
                    ForceMainListViewRepaint();
                    return;
                }

                var first = 0;
                try
                {
                    first = Math.Max(0, MainListView.TopItem?.Index ?? 0);
                }
                catch
                {
                    first = 0;
                }

                var visibleRows = Math.Max(1, MainListView.ClientSize.Height / Math.Max(1, MainListView.Font.Height + 8)) + 3;
                var last = Math.Min(count - 1, first + visibleRows);

                try
                {
                    MainListView.RedrawItems(first, last, true);
                }
                catch
                {
                    ForceMainListViewRepaint();
                    return;
                }

                ForceMainListViewRepaint();
            }));
        }

        private MainListViewState CaptureMainListViewState()
        {
            if ((MainListView == null) || MainListView.IsDisposed || (CurrentFiles == null))
            {
                return null;
            }

            var state = new MainListViewState();
            try
            {
                var topIndex = GetMainListNativeTopIndex();
                if (topIndex < 0)
                {
                    topIndex = MainListView.TopItem?.Index ?? -1;
                }
                if ((topIndex >= 0) && (topIndex < CurrentFiles.Count))
                {
                    state.TopItemKey = GetMainListItemStableKey(CurrentFiles[topIndex]);
                    state.TopIndex = topIndex;
                }
            }
            catch
            {
                state.TopIndex = -1;
            }

            foreach (int index in MainListView.SelectedIndices)
            {
                if ((index < 0) || (index >= CurrentFiles.Count)) continue;

                var key = GetMainListItemStableKey(CurrentFiles[index]);
                if (!string.IsNullOrEmpty(key))
                {
                    state.SelectedItemKeys.Add(key);
                }
            }

            return state;
        }

        private void RestoreMainListViewState(MainListViewState state)
        {
            if ((state == null) || (MainListView == null) || MainListView.IsDisposed || (CurrentFiles == null) || (CurrentFiles.Count == 0))
            {
                return;
            }

            var topIndex = FindMainListItemIndexByKey(state.TopItemKey);
            if (topIndex < 0)
            {
                topIndex = Math.Min(Math.Max(0, state.TopIndex), CurrentFiles.Count - 1);
            }

            try
            {
                RestoreMainListTopIndex(topIndex);
            }
            catch
            {
            }

            try
            {
                MainListView.SelectedIndices.Clear();
                foreach (var key in state.SelectedItemKeys)
                {
                    var index = FindMainListItemIndexByKey(key);
                    if (index >= 0)
                    {
                        MainListView.SelectedIndices.Add(index);
                    }
                }
            }
            catch
            {
            }
        }

        private int GetMainListVisibleRowCount()
        {
            if ((MainListView == null) || MainListView.IsDisposed)
            {
                return 1;
            }

            return Math.Max(1, MainListView.ClientSize.Height / Math.Max(1, MainListView.Font.Height + 8));
        }

        private int GetMainListNativeTopIndex()
        {
            if ((MainListView == null) || MainListView.IsDisposed || !MainListView.IsHandleCreated)
            {
                return -1;
            }

            return SendMessage(MainListView.Handle, LvmGetTopIndex, IntPtr.Zero, IntPtr.Zero).ToInt32();
        }

        private void RestoreMainListTopIndex(int topIndex)
        {
            if ((MainListView == null) || MainListView.IsDisposed || !MainListView.IsHandleCreated || (CurrentFiles == null) || (CurrentFiles.Count == 0))
            {
                return;
            }

            topIndex = Math.Min(Math.Max(0, topIndex), CurrentFiles.Count - 1);
            MainListView.EnsureVisible(Math.Min(CurrentFiles.Count - 1, topIndex + GetMainListVisibleRowCount()));
            MainListView.EnsureVisible(topIndex);

            var currentTop = GetMainListNativeTopIndex();
            if (currentTop == topIndex)
            {
                return;
            }
            if (currentTop < 0)
            {
                return;
            }

            var rowHeight = Math.Max(1, MainListView.Font.Height + 8);
            try
            {
                if ((currentTop >= 0) && (currentTop < CurrentFiles.Count))
                {
                    rowHeight = Math.Max(1, MainListView.GetItemRect(currentTop).Height);
                }
            }
            catch
            {
            }

            SendMessage(MainListView.Handle, LvmScroll, IntPtr.Zero, new IntPtr((topIndex - currentTop) * rowHeight));
        }

        private int FindMainListItemIndexByKey(string key)
        {
            if (string.IsNullOrEmpty(key) || (CurrentFiles == null))
            {
                return -1;
            }

            for (var i = 0; i < CurrentFiles.Count; i++)
            {
                if (string.Equals(GetMainListItemStableKey(CurrentFiles[i]), key, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }

            return -1;
        }

        private string GetMainListItemStableKey(MainListItem item)
        {
            if ((item == null) || item.IsGroupHeader)
            {
                return null;
            }

            return item.FullPath ?? item.Path ?? item.Name;
        }

        private void ApplyMainListCategories()
        {
            if ((CurrentFiles == null) || (CurrentFiles.Count == 0)) return;

            var groups = CurrentFiles
                .GroupBy(GetMainListCategory)
                .OrderBy(g => GetMainListCategoryOrder(g.Key))
                .ThenBy(g => g.Key, StringComparer.InvariantCultureIgnoreCase)
                .ToList();

            var grouped = new List<MainListItem>(CurrentFiles.Count + groups.Count);
            foreach (var group in groups)
            {
                var items = group.ToList();
                grouped.Add(MainListItem.CreateGroupHeader(group.Key + " (" + items.Count + ")", GetMainListCategoryOrder(group.Key)));
                grouped.AddRange(items);
            }

            CurrentFiles = grouped;
        }

        private string GetMainListCategory(MainListItem item)
        {
            if (item?.Folder != null)
            {
                return item.Folder.RpfFile != null ? UiText.T("category.ragePackageFile", "Rage Package File") : UiText.T("category.folder", "Папка");
            }

            var extension = Path.GetExtension(item?.Name ?? string.Empty).ToLowerInvariant();
            switch (extension)
            {
                case ".rpf": return UiText.T("category.ragePackageFile", "Rage Package File");
                case ".ini":
                case ".cfg":
                case ".xml":
                case ".dat": return UiText.T("category.configuration", "Параметры конфигурации");
                case ".asi": return UiText.T("category.asiPlugin", "Плагин ASI (Расширение приложения)");
                default: return string.IsNullOrEmpty(item?.FileTypeText) ? UiText.T("category.file", "Файл") : item.FileTypeText;
            }
        }

        private int GetMainListCategoryOrder(string category)
        {
            var folderCategory = UiText.T("category.folder", "Папка");
            var rpfCategory = UiText.T("category.ragePackageFile", "RPF-архив");
            var configCategory = UiText.T("category.configuration", "Параметры конфигурации");
            var asiCategory = UiText.T("category.asiPlugin", "Плагин ASI (Расширение приложения)");

            switch (category)
            {
                default:
                    if (string.Equals(category, folderCategory, StringComparison.InvariantCultureIgnoreCase)) return 0;
                    if (string.Equals(category, rpfCategory, StringComparison.InvariantCultureIgnoreCase)) return 10;
                    if (string.Equals(category, configCategory, StringComparison.InvariantCultureIgnoreCase)) return 20;
                    if (string.Equals(category, asiCategory, StringComparison.InvariantCultureIgnoreCase)) return 30;
                    return 100;
            }
        }

        private void ShowMainListViewPathColumn(bool show)
        {
            const int defaultPathColumnWidth = 225;
            if (PreviousPathColumnWidth <= 0) PreviousPathColumnWidth = defaultPathColumnWidth;
            if (MainPathColumnHeader.Width <= 0) MainPathColumnHeader.Width = PreviousPathColumnWidth;
        }


        private void Search(string text, ExplorerSearchScope scope)
        {
            if (!Ready) return;
            if (Searching) return;
            if (string.IsNullOrEmpty(text)) return;

            var term = text.ToLowerInvariant();
            var terms = term.Split(new[] { '*' }, StringSplitOptions.RemoveEmptyEntries);
            if (terms.Length == 0) return;

            var searchRoot = GetSearchRoot(scope);
            if (searchRoot == null) return;

            ActiveSearchScope = scope;
            SearchTextBox.Text = text;
            ApplySearchScopeUi(scope);
            SearchButton.Checked = false;
            SyncHeaderState();

            SearchResults = new MainTreeFolder();
            SearchResults.Name = GetSearchResultsTitle(text, scope);
            SearchResults.Path = SearchResults.Name;
            SearchResults.IsSearchResults = true;
            SearchResults.SearchTerm = text;

            Navigate(SearchResults);

            SortDirection = SortOrder.None;
            MainListView.SetSortIcon(SortColumnIndex, SortDirection);
            ApplyMainListVirtualSize(0);

            CurrentFiles.Clear();

            UpdateStatus(UiText.T("status.searching", "Поиск..."));

            Searching = true;
            Cursor = Cursors.WaitCursor;
            ExplorerPendingSearchResults = new List<MainListItem>();

            Task.Run(() =>
            {
                var resultcount = searchRoot.Search(terms, this, scope == ExplorerSearchScope.AllArchives);
                List<MainListItem> results;
                lock (ExplorerSearchResultsLock)
                {
                    results = ExplorerPendingSearchResults ?? new List<MainListItem>();
                    ExplorerPendingSearchResults = null;
                }

                BeginInvoke(new Action(() =>
                {
                    if (SearchResults != null && SearchResults.IsSearchResults)
                    {
                        SearchResults.ListItems = results;
                        CurrentFolder = SearchResults;
                        CurrentFiles = SearchResults.ListItems;
                        ShowMainListViewPathColumn(true);
                        ApplyMainListVirtualSize(CurrentFiles.Count);
                        MainListView.Invalidate(true);
                        UpdateStatsChip();
                    }

                    if (Searching)
                    {
                        Searching = false;
                        UpdateStatus(string.Format(UiText.T("status.searchComplete", "Поиск завершён. Найдено элементов: {0}."), resultcount));
                    }
                    else
                    {
                        UpdateStatus(string.Format(UiText.T("status.searchAborted", "Поиск остановлен. Найдено элементов: {0}."), resultcount));
                    }

                    Cursor = Cursors.Default;
                    SyncHeaderState();
                }));
            });

        }

        public void Search(string text)
        {
            Search(text, ActiveSearchScope);
        }

        private MainTreeFolder GetSearchRoot(ExplorerSearchScope scope)
        {
            if (scope == ExplorerSearchScope.CurrentFolder)
            {
                if (CurrentFolder == null || CurrentFolder.IsSearchResults)
                {
                    UpdateStatus(UiText.T("status.openFolderBeforeSearch", "Откройте обычную папку перед поиском в папке."));
                    return null;
                }

                return CurrentFolder;
            }

            return RootFolder;
        }

        private string GetSearchResultsTitle(string text, ExplorerSearchScope scope)
        {
            return scope == ExplorerSearchScope.CurrentFolder
                ? "Поиск в папке: " + text
                : "Поиск в архивах: " + text;
        }

        private void ApplySearchScopeUi(ExplorerSearchScope scope)
        {
            var archiveScope = scope == ExplorerSearchScope.AllArchives;
            SearchGlobalButton.Checked = archiveScope;
            SearchFilterButton.Checked = !archiveScope;
            SearchButton.Image = archiveScope ? SearchGlobalButton.Image : SearchFilterButton.Image;
            SearchButton.Text = archiveScope ? SearchGlobalButton.Text : SearchFilterButton.Text;
        }


        public void AddSearchResult(MainListItem item)
        {
            if (SearchResults == null) return;

            if (item != null)
            {
                lock (ExplorerSearchResultsLock)
                {
                    ExplorerPendingSearchResults?.Add(item);
                }
            }

            //try
            //{
            //    if (InvokeRequired)
            //    {
            //        BeginInvoke(new Action(() => { AddSearchResultInner(item); }));
            //    }
            //    else
            //    {
            //        AddSearchResultInner(item);
            //    }
            //}
            //catch { }
        }




        private byte[] GetFileData(MainListItem file)
        {
            byte[] data = null;
            if (file.Folder != null)
            {
                var entry = file.Folder.RpfFile?.ParentFileEntry;
                if (entry != null)
                {
                    data = entry.File.ExtractFile(entry);//extract an RPF from another.
                }
                else if (!string.IsNullOrEmpty(file.FullPath) && (file.Folder.RpfFile != null))
                {
                    data = File.ReadAllBytes(file.FullPath); //load RPF file from filesystem
                }
            }
            else if (file.File != null) //load file from RPF
            {
                if (file.File.File != null) //need the reference to the RPF archive
                {
                    data = file.File.File.ExtractFile(file.File);
                }
                else
                { }
            }
            else if (!string.IsNullOrEmpty(file.FullPath))
            {
                data = File.ReadAllBytes(file.FullPath); //load file from filesystem
            }
            else
            { }
            return data;
        }
        private byte[] GetFileDataCompressResources(MainListItem file)
        {
            byte[] data = GetFileData(file);
            RpfResourceFileEntry rrfe = file.File as RpfResourceFileEntry;
            if (rrfe != null) //add resource header if this is a resource file.
            {
                data = ResourceBuilder.Compress(data); //not completely ideal to recompress it...
                data = ResourceBuilder.AddResourceHeader(rrfe, data);
            }
            return data;
        }
        private string GetFileXml(MainListItem file, out string newfn, string outputFolder, Action<string> errorAction)
        {
            newfn = null;
            if (!CanExportXml(file)) return null;

            var data = GetFileData(file);
            if (data == null)
            {
                errorAction("Unable to extract file: " + file.Path);
                return null;
            }

            var fentry = file?.File;
            if (fentry == null)
            {
                //this should only happen when opening a file from filesystem...
                var name = new FileInfo(file.FullPath).Name;
                fentry = CreateFileEntry(name, file.FullPath, ref data);
            }

            var xml = MetaXml.GetXml(fentry, data, out newfn, outputFolder);
            if (string.IsNullOrEmpty(xml))
            {
                errorAction("Unable to convert file to XML: " + file.Path);
                return null;
            }
            return xml;
        }


        private bool CanViewFile(MainListItem item)
        {
            if (item == null) return false;
            if (item.FileType == null) return false;
            switch (item.FileType.DefaultAction)
            {
                case FileTypeAction.ViewText:
                case FileTypeAction.ViewXml:
                case FileTypeAction.ViewYtd:
                case FileTypeAction.ViewYmt:
                case FileTypeAction.ViewYmf:
                case FileTypeAction.ViewYmap:
                case FileTypeAction.ViewYtyp:
                case FileTypeAction.ViewJPso:
                case FileTypeAction.ViewModel:
                case FileTypeAction.ViewCut:
                case FileTypeAction.ViewAwc:
                case FileTypeAction.ViewGxt:
                case FileTypeAction.ViewRel:
                case FileTypeAction.ViewFxc:
                case FileTypeAction.ViewYwr:
                case FileTypeAction.ViewYvr:
                case FileTypeAction.ViewYcd:
                case FileTypeAction.ViewYnd:
                case FileTypeAction.ViewCacheDat:
                case FileTypeAction.ViewYed:
                case FileTypeAction.ViewYld:
                case FileTypeAction.ViewYfd:
                case FileTypeAction.ViewHeightmap:
                case FileTypeAction.ViewMrf:
                case FileTypeAction.ViewDistantLights:
                    return true;
                case FileTypeAction.ViewHex:
                default:
                    break;
            }
            return false;
        }

        private bool CanExportXml(MainListItem item)
        {
            if (item == null) return false;
            if (item.FileType == null) return false;
            return item.FileType.XmlConvertible;
        }


        private void View(MainListItem item)
        {
#if !DEBUG
            try
#endif
            {
                var exform = FindExistingForm(item?.File);
                if (exform != null)
                {
                    exform.Focus();
                    return;
                }

                var ft = item.FileType;
                if ((ft == null) || (ft.DefaultAction == FileTypeAction.DoNothing) || (ft.DefaultAction == FileTypeAction.ViewHex))
                {
            UpdateStatus(string.Format(UiText.T("status.noDefaultViewer", "Для {0} нет просмотрщика по умолчанию. При необходимости используйте HEX-просмотр вручную."), item?.Name ?? UiText.T("value.thisFile", "этого файла")));
                    return;
                }

                byte[] data = null;
                string name = "";
                string path = "";
                if (item.File != null)
                {
                    //load file from RPF
                    if (item.File.File == null) return; //no RPF file? go no further
                    data = item.File.File.ExtractFile(item.File);
                    name = item.Name;
                    path = item.FullPath;
                }
                else if (!string.IsNullOrEmpty(item.FullPath))
                {
                    //load file from filesystem
                    data = File.ReadAllBytes(item.FullPath);
                    name = new FileInfo(item.FullPath).Name;
                    path = item.FullPath;
                }

                if (data == null) return;

                var fe = item.File;
                if (fe == null)
                { 
                    //this should only happen when opening a file from filesystem...
                    fe = CreateFileEntry(name, path, ref data);
                }

                switch (ft.DefaultAction)
                {
                    case FileTypeAction.ViewText:
                        ViewText(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewXml:
                        ViewXml(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewYtd:
                        ViewYtd(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewYmt:
                        ViewYmt(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewYmf:
                        ViewYmf(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewYmap:
                        ViewYmap(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewYtyp:
                        ViewYtyp(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewJPso:
                        ViewJPso(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewCut:
                        ViewCut(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewModel:
                        ViewModel(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewAwc:
                        ViewAwc(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewGxt:
                        ViewGxt(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewRel:
                        ViewRel(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewFxc:
                        ViewFxc(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewYwr:
                        ViewYwr(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewYvr:
                        ViewYvr(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewYcd:
                        ViewYcd(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewYnd:
                        ViewYnd(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewCacheDat:
                        ViewCacheDat(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewYed:
                        ViewYed(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewYld:
                        ViewYld(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewYfd:
                        ViewYfd(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewHeightmap:
                        ViewHeightmap(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewMrf:
                        ViewMrf(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewNametable:
                        ViewNametable(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewDistantLights:
                        ViewDistantLights(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewYpdb:
                        ViewYpdb(name, path, data, fe);
                        break;
                    case FileTypeAction.ViewHex:
                        ViewHex(name, path, data);
                        break;
                    case FileTypeAction.DoNothing:
                    default:
            UpdateStatus(string.Format(UiText.T("status.noViewer", "Нет доступного просмотрщика для {0}."), name));
                        break;
                }
            }
#if !DEBUG
            catch (Exception ex)
            {
                UpdateErrorLog(ex.ToString());
                return;
            }
#endif
        }
        private void ViewHex(MainListItem item)
        {
            try
            {
                byte[] data = null;
                string name = "";
                string path = "";
                if (item.File != null)
                {
                    //load file from RPF
                    if (item.File.File == null) return; //no RPF file? go no further
                    data = item.File.File.ExtractFile(item.File);
                    name = item.Name;
                    path = item.FullPath;
                }
                else if (!string.IsNullOrEmpty(item.FullPath))
                {
                    //load file from filesystem
                    data = File.ReadAllBytes(item.FullPath);
                    name = new FileInfo(item.FullPath).Name;
                    path = item.FullPath;
                }

                if (data == null) return;

                ViewHex(name, path, data);
            }
            catch (Exception ex)
            {
                UpdateErrorLog(ex.ToString());
                return;
            }
        }
        private void ViewHex(string name, string path, byte[] data)
        {
            HexForm f = new HexForm(this);
            f.LoadData(name, path, data);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewXml(string name, string path, byte[] data, RpfFileEntry e)
        {
            string xml = Encoding.UTF8.GetString(data);
            XmlForm f = new XmlForm(this);
            f.LoadXml(name, path, xml, e);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewText(string name, string path, byte[] data, RpfFileEntry e)
        {
            string txt = Encoding.UTF8.GetString(data);
            TextForm f = new TextForm(this);
            f.LoadText(name, path, txt, e);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewYtd(string name, string path, byte[] data, RpfFileEntry e)
        {
            var ytd = RpfFile.GetFile<YtdFile>(e, data);
            YtdForm f = new YtdForm(this);
            f.LoadYtd(ytd);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewYmt(string name, string path, byte[] data, RpfFileEntry e)
        {
            var ymt = RpfFile.GetFile<YmtFile>(e, data);
            MetaForm f = new MetaForm(this);
            f.LoadMeta(ymt);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewYmf(string name, string path, byte[] data, RpfFileEntry e)
        {
            var ymf = RpfFile.GetFile<YmfFile>(e, data);
            MetaForm f = new MetaForm(this);
            f.LoadMeta(ymf);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewYmap(string name, string path, byte[] data, RpfFileEntry e)
        {
            var ymap = RpfFile.GetFile<YmapFile>(e, data);
            MetaForm f = new MetaForm(this);
            f.LoadMeta(ymap);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewYtyp(string name, string path, byte[] data, RpfFileEntry e)
        {
            var ytyp = RpfFile.GetFile<YtypFile>(e, data);
            MetaForm f = new MetaForm(this);
            f.LoadMeta(ytyp);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewJPso(string name, string path, byte[] data, RpfFileEntry e)
        {
            var pso = RpfFile.GetFile<JPsoFile>(e, data);
            MetaForm f = new MetaForm(this);
            f.LoadMeta(pso);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewModel(string name, string path, byte[] data, RpfFileEntry e)
        {
            ModelViewerLauncher.Open(this, e, data);
        }
        private void ViewCut(string name, string path, byte[] data, RpfFileEntry e)
        {
            var cut = RpfFile.GetFile<CutFile>(e, data);
            MetaForm f = new MetaForm(this);
            f.LoadMeta(cut);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewAwc(string name, string path, byte[] data, RpfFileEntry e)
        {
            var awc = RpfFile.GetFile<AwcFile>(e, data);
            AwcForm f = new AwcForm(this);
            f.LoadAwc(awc);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewGxt(string name, string path, byte[] data, RpfFileEntry e)
        {
            var gxt = RpfFile.GetFile<Gxt2File>(e, data);
            TextForm f = new TextForm(this);
            f.LoadGxt2(name, path, gxt);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewRel(string name, string path, byte[] data, RpfFileEntry e)
        {
            var rel = RpfFile.GetFile<RelFile>(e, data);
            RelForm f = new RelForm(this);
            f.LoadRel(rel);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewFxc(string name, string path, byte[] data, RpfFileEntry e)
        {
            var fxc = RpfFile.GetFile<FxcFile>(e, data);
            FxcForm f = new FxcForm(this);
            f.LoadFxc(fxc);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewYwr(string name, string path, byte[] data, RpfFileEntry e)
        {
            var ywr = RpfFile.GetFile<YwrFile>(e, data);
            YwrForm f = new YwrForm(this);
            f.LoadYwr(ywr);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewYvr(string name, string path, byte[] data, RpfFileEntry e)
        {
            var yvr = RpfFile.GetFile<YvrFile>(e, data);
            YvrForm f = new YvrForm(this);
            f.LoadYvr(yvr);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewYcd(string name, string path, byte[] data, RpfFileEntry e)
        {
            var ycd = RpfFile.GetFile<YcdFile>(e, data);
            YcdForm f = new YcdForm(this);
            f.LoadYcd(ycd);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewYnd(string name, string path, byte[] data, RpfFileEntry e)
        {
            var ynd = RpfFile.GetFile<YndFile>(e, data);
            MetaForm f = new MetaForm(this);
            f.LoadMeta(ynd);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewYed(string name, string path, byte[] data, RpfFileEntry e)
        {
            var yed = RpfFile.GetFile<YedFile>(e, data);
            MetaForm f = new MetaForm(this);
            f.LoadMeta(yed);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewYld(string name, string path, byte[] data, RpfFileEntry e)
        {
            var yld = RpfFile.GetFile<YldFile>(e, data);
            MetaForm f = new MetaForm(this);
            f.LoadMeta(yld);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewYfd(string name, string path, byte[] data, RpfFileEntry e)
        {
            var yfd = RpfFile.GetFile<YfdFile>(e, data);
            MetaForm f = new MetaForm(this);
            f.LoadMeta(yfd);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewCacheDat(string name, string path, byte[] data, RpfFileEntry e)
        {
            var cachedat = RpfFile.GetFile<CacheDatFile>(e, data);
            MetaForm f = new MetaForm(this);
            f.LoadMeta(cachedat);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewHeightmap(string name, string path, byte[] data, RpfFileEntry e)
        {
            var heightmap = RpfFile.GetFile<HeightmapFile>(e, data);
            MetaForm f = new MetaForm(this);
            f.LoadMeta(heightmap);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewMrf(string name, string path, byte[] data, RpfFileEntry e)
        {
            var mrf = RpfFile.GetFile<MrfFile>(e, data);
            MetaForm f = new MetaForm(this);
            f.LoadMeta(mrf);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewNametable(string name, string path, byte[] data, RpfFileEntry e)
        {
            TextForm f = new TextForm(this);
            f.LoadNametable(name, path, data, e);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewDistantLights(string name, string path, byte[] data, RpfFileEntry e)
        {
            var dlf = RpfFile.GetFile<DistantLightsFile>(e, data);
            GenericForm f = new GenericForm(this);
            f.LoadFile(dlf, dlf.RpfFileEntry);
            FormPositioning.ShowCentered(f, this);
        }
        private void ViewYpdb(string name, string path, byte[] data, RpfFileEntry e)
        {
            var ypdb = RpfFile.GetFile<YpdbFile>(e, data);
            MetaForm f = new MetaForm(this);
            f.LoadMeta(ypdb);
            FormPositioning.ShowCentered(f, this);
        }

        private RpfFileEntry CreateFileEntry(string name, string path, ref byte[] data)
        {
            //this should only really be used when loading a file from the filesystem.
            RpfFileEntry e = null;
            uint rsc7 = (data?.Length > 4) ? BitConverter.ToUInt32(data, 0) : 0;
            if (rsc7 == 0x37435352) //RSC7 header present! create RpfResourceFileEntry and decompress data...
            {
                e = RpfFile.CreateResourceFileEntry(ref data, 0);//"version" should be loadable from the header in the data..
                data = ResourceBuilder.Decompress(data);
            }
            else
            {
                var be = new RpfBinaryFileEntry();
                be.FileSize = (uint)data?.Length;
                be.FileUncompressedSize = be.FileSize;
                e = be;
            }
            e.Name = name;
            e.NameLower = name?.ToLowerInvariant();
            e.NameHash = JenkHash.GenHash(e.NameLower);
            e.ShortNameHash = JenkHash.GenHash(Path.GetFileNameWithoutExtension(e.NameLower));
            e.Path = path;
            return e;
        }


        private Form FindExistingForm(RpfFileEntry e)
        {
            if (e == null) return null;
            var allforms = Application.OpenForms;
            var path = e.Path.ToLowerInvariant();
            foreach (var form in allforms)
            {
                var metaform = form as MetaForm;
                if (metaform?.rpfFileEntry == e) return metaform;
                if (metaform?.rpfFileEntry?.Path?.ToLowerInvariant() == path)
                    return metaform; //need to test the path as well since the file entry may have been replaced by a new version..!

            }
            return null;
        }


        private void ShowTreeContextMenu(TreeNode n, Point p)
        {
            var f = n?.Tag as MainTreeFolder;
            TreeContextFolder = f;

            bool filesys = ((f.RpfFolder == null) && (f.RpfFile == null));
            bool expanded = ((n != null) && (n.IsExpanded));
            bool collapsed = ((n != null) && (!n.IsExpanded));
            bool extrafldr = ((n?.Parent == null) && (f?.IsExtraFolder ?? false));

            if ((f.RpfFile != null) && (f.RpfFile.Parent == null))
            {
                filesys = true; //allow viewing root RPF's in explorer
            }

            var canfixarchive = !string.IsNullOrEmpty(ResolveArchiveFixTargetPath(f))
                && File.Exists(ResolveArchiveFixExecutablePath());

            TreeContextCopyNameMenu.Enabled = f != null;
            if (TreeContextRpfUnlockMenu != null)
            {
                TreeContextRpfUnlockMenu.Enabled = canfixarchive;
                TreeContextRpfUnlockMenu.Visible = canfixarchive;
            }
            if (TreeContextFixArchiveMenu != null)
            {
                TreeContextFixArchiveMenu.Enabled = canfixarchive;
                TreeContextFixArchiveMenu.Visible = canfixarchive;
            }
            if (TreeContextFullArchiveFixMenu != null)
            {
                TreeContextFullArchiveFixMenu.Enabled = canfixarchive;
                TreeContextFullArchiveFixMenu.Visible = canfixarchive;
            }
            TreeContextRefreshFolderMenu.Text = canfixarchive
                ? UiText.T("context.refreshArchive", "Обновить архив")
                : UiText.T("context.refreshFolder", "Обновить папку");
            TreeContextRefreshFolderMenu.Enabled = f != null;
            TreeContextWinExplorerMenu.Enabled = filesys;
            TreeContextExpandMenu.Enabled = collapsed;
            TreeContextCollapseMenu.Enabled = expanded;
            TreeContextCloseFolderSeparator.Visible = extrafldr;
            TreeContextCloseFolderMenu.Visible = extrafldr;


            TreeContextMenu.Show(MainTreeView, p);

        }

        private void InitializeListContextMenuLayout()
        {
            RemoveListContextMenuItem(ListContextCopyPathMenu);
            RemoveListContextMenuItem(ListContextCopyFileListMenu);
            RemoveListContextMenuItem(ListContextExtractUncompressedMenu);
            RemoveListContextMenuItem(ListContextExtractAllMenu);
            RemoveTreeContextMenuItem(TreeContextCopyPathMenu);
            ApplyTreeContextActionOrder();
        }

        private void RemoveListContextMenuItem(ToolStripItem item)
        {
            if ((item == null) || (ListContextMenu == null))
            {
                return;
            }

            if (ListContextMenu.Items.Contains(item))
            {
                ListContextMenu.Items.Remove(item);
            }
        }

        private void RemoveTreeContextMenuItem(ToolStripItem item)
        {
            if ((item == null) || (TreeContextMenu == null))
            {
                return;
            }

            if (TreeContextMenu.Items.Contains(item))
            {
                TreeContextMenu.Items.Remove(item);
            }
        }

        private void ApplyTreeContextActionOrder()
        {
            if (TreeContextMenu == null)
            {
                return;
            }

            var orderedItems = new ToolStripItem[]
            {
                TreeContextFixArchiveMenu,
                TreeContextRefreshFolderMenu,
                TreeContextRpfUnlockMenu,
                TreeContextCopyNameMenu,
                TreeContextWinExplorerMenu
            };

            var insertIndex = 0;
            foreach (var item in orderedItems)
            {
                if (item == null)
                {
                    continue;
                }

                TreeContextMenu.Items.Remove(item);
                TreeContextMenu.Items.Insert(insertIndex, item);
                insertIndex++;
            }
        }

        private bool CanViewHexFile(MainListItem item)
        {
            if ((item == null) || item.IsGroupHeader)
            {
                return false;
            }

            if (item.Folder != null)
            {
                return false;
            }

            var extension = Path.GetExtension(item.Name ?? item.FullPath);
            if (string.IsNullOrEmpty(extension))
            {
                return item.GetRpfEntry() != null;
            }

            switch (extension.ToLowerInvariant())
            {
                case ".ydd":
                case ".ydr":
                case ".ytd":
                case ".rpf":
                    return false;
                default:
                    return true;
            }
        }

        private void ShowListContextMenu(MainListItem item)
        {
            if (item?.IsGroupHeader == true) item = null;
            ListContextItem = item;

            bool isitem = false;
            bool isfile = false;
            bool isfolder = false;
            bool isarchive = false;
            bool isfilesys = false;
            bool isrpffolder = (CurrentFolder?.RpfFolder != null);
            bool issearch = CurrentFolder?.IsSearchResults ?? false;
            bool canview = false;
            bool canexportxml = false;
            bool canextract = false;
            bool canimport = EditMode && !issearch;// && isrpffolder;
            bool cancreate = EditMode && !issearch;
            bool canedit = false;
            bool candefrag = false;
            bool canpaste = EditMode && (CopiedFiles.Count > 0);
            bool canfixarchive = false;

            if (item != null)
            {
                var entry = item.GetRpfEntry();
                isitem = true;
                isfilesys = (entry == null);
                isarchive = (item.Folder?.RpfFile != null);
                isfolder = (item.Folder != null);
                isfile = !isfolder;
                canview = CanViewFile(item);
                canexportxml = CanExportXml(item);
                canedit = EditMode && !issearch;
                canextract = isfile || (isarchive && !isfilesys);
                candefrag = isarchive && canedit;
                canfixarchive = !string.IsNullOrEmpty(ResolveArchiveFixTargetPath(item)) && File.Exists(ResolveArchiveFixExecutablePath());
            }


            if (ListContextFixArchiveMenu != null)
            {
                ListContextFixArchiveMenu.Enabled = canfixarchive;
                ListContextFixArchiveMenu.Visible = canfixarchive;
            }
            if (ListContextFullArchiveFixMenu != null)
            {
                ListContextFullArchiveFixMenu.Enabled = canfixarchive;
                ListContextFullArchiveFixMenu.Visible = canfixarchive;
            }
            if (ListContextRpfUnlockMenu != null)
            {
                ListContextRpfUnlockMenu.Enabled = canfixarchive;
                ListContextRpfUnlockMenu.Visible = canfixarchive;
            }

            ListContextViewMenu.Enabled = canview;
            ListContextViewHexMenu.Enabled = CanViewHexFile(item);
            ListContextViewHexMenu.Visible = CanViewHexFile(item);

            ListContextExportXmlMenu.Enabled = canexportxml;
            ListContextExtractRawMenu.Enabled = canextract;

            ListContextNewMenu.Visible = cancreate;
            ListContextImportRawMenu.Visible = canimport;
            ListContextImportFbxMenu.Visible = canimport;
            ListContextImportXmlMenu.Visible = canimport;
            ListContextImportSeparator.Visible = cancreate;

            ListContextCopyMenu.Enabled = isfile;
            ListContextCopyNameMenu.Enabled = isitem;
            ListContextPasteMenu.Enabled = canpaste;
            ListContextPasteMenu.Visible = EditMode;

            ListContextOpenFileLocationMenu.Visible = issearch;
            ListContextOpenFileLocationSeparator.Visible = issearch;

            ListContextRenameMenu.Visible = canedit;
            ListContextDeleteMenu.Visible = canedit;
            ListContextEditSeparator.Visible = canedit;

            ListContextDefragmentMenu.Visible = candefrag;
            ListContextDefragmentSeparator.Visible = candefrag;

            ListContextMenu.Show(Cursor.Position);

        }




        private void InitializeContextCopyNameMenus()
        {
            if (ListContextCopyNameMenu == null)
            {
                ListContextCopyNameMenu = new ToolStripMenuItem(UiText.T("context.copyName", "Скопировать имя"));
                ListContextCopyNameMenu.Click += ListContextCopyNameMenu_Click;
                ListContextCopyNameMenu.Image = LoadProjectMenuIcon("copy.png");

                var copyPathIndex = ListContextMenu.Items.IndexOf(ListContextCopyPathMenu);
                var insertIndex = copyPathIndex >= 0 ? copyPathIndex : ListContextMenu.Items.Count;
                ListContextMenu.Items.Insert(insertIndex, ListContextCopyNameMenu);
            }

            if (TreeContextCopyNameMenu == null)
            {
                TreeContextCopyNameMenu = new ToolStripMenuItem(UiText.T("context.copyName", "Скопировать имя"));
                TreeContextCopyNameMenu.Click += TreeContextCopyNameMenu_Click;
                TreeContextCopyNameMenu.Image = LoadProjectMenuIcon("copy.png");

                var copyPathIndex = TreeContextMenu.Items.IndexOf(TreeContextCopyPathMenu);
                var insertIndex = copyPathIndex >= 0 ? copyPathIndex : TreeContextMenu.Items.Count;
                TreeContextMenu.Items.Insert(insertIndex, TreeContextCopyNameMenu);
            }

            if (TreeContextRefreshFolderMenu == null)
            {
                TreeContextRefreshFolderMenu = new ToolStripMenuItem(UiText.T("context.refreshFolder", "Обновить папку"));
                TreeContextRefreshFolderMenu.Click += TreeContextRefreshFolderMenu_Click;
                TreeContextRefreshFolderMenu.Image = LoadProjectMenuIcon("reset.png");

                var insertIndex = TreeContextMenu.Items.IndexOf(TreeContextCopyNameMenu);
                if (insertIndex < 0) insertIndex = 0;
                TreeContextMenu.Items.Insert(insertIndex, TreeContextRefreshFolderMenu);
            }

            if (TreeContextFixArchiveMenu == null)
            {
                TreeContextFixArchiveMenu = new ToolStripMenuItem(UiText.T("context.fixArchive", "Пофиксить архив"));
                TreeContextFixArchiveMenu.Click += TreeContextFixArchiveMenu_Click;
                TreeContextFixArchiveMenu.Image = LoadArchiveFixMenuIcon();

                var insertIndex = TreeContextMenu.Items.IndexOf(TreeContextRefreshFolderMenu);
                if (insertIndex < 0) insertIndex = 0;
                TreeContextMenu.Items.Insert(insertIndex, TreeContextFixArchiveMenu);
            }

            if (TreeContextRpfUnlockMenu == null)
            {
                TreeContextRpfUnlockMenu = new ToolStripMenuItem(UiText.T("context.unlockArchive", "Разблокировать архив"));
                TreeContextRpfUnlockMenu.Click += TreeContextRpfUnlockMenu_Click;
                TreeContextRpfUnlockMenu.Image = LoadProjectMenuIcon("unlock.png");

                var insertIndex = TreeContextMenu.Items.IndexOf(TreeContextFixArchiveMenu);
                if (insertIndex < 0) insertIndex = 0;
                TreeContextMenu.Items.Insert(insertIndex, TreeContextRpfUnlockMenu);
            }

            if (TreeContextFullArchiveFixMenu == null)
            {
                TreeContextFullArchiveFixMenu = new ToolStripMenuItem(UiText.T("context.fullRpfFix", "Пофиксить полностью"));
                TreeContextFullArchiveFixMenu.Click += TreeContextFullArchiveFixMenu_Click;
                TreeContextFullArchiveFixMenu.Image = LoadArchiveFixMenuIcon();

                var insertIndex = TreeContextMenu.Items.IndexOf(TreeContextRpfUnlockMenu);
                if (insertIndex < 0) insertIndex = 0;
                TreeContextMenu.Items.Insert(insertIndex, TreeContextFullArchiveFixMenu);
            }

            if (ListContextFixArchiveMenu == null)
            {
                ListContextFixArchiveMenu = new ToolStripMenuItem(UiText.T("context.fixArchive", "Пофиксить архив"));
                ListContextFixArchiveMenu.Click += ListContextFixArchiveMenu_Click;
                ListContextFixArchiveMenu.Image = LoadArchiveFixMenuIcon();

                var insertIndex = ListContextMenu.Items.IndexOf(ListContextExtractRawMenu);
                if (insertIndex < 0) insertIndex = 0;
                ListContextMenu.Items.Insert(insertIndex, ListContextFixArchiveMenu);
            }

            if (ListContextRpfUnlockMenu == null)
            {
                ListContextRpfUnlockMenu = new ToolStripMenuItem(UiText.T("context.unlockArchive", "Разблокировать архив"));
                ListContextRpfUnlockMenu.Click += ListContextRpfUnlockMenu_Click;
                ListContextRpfUnlockMenu.Image = LoadProjectMenuIcon("unlock.png");

                var insertIndex = ListContextMenu.Items.IndexOf(ListContextFixArchiveMenu);
                if (insertIndex < 0) insertIndex = 0;
                ListContextMenu.Items.Insert(insertIndex, ListContextRpfUnlockMenu);
            }

            if (ListContextFullArchiveFixMenu == null)
            {
                ListContextFullArchiveFixMenu = new ToolStripMenuItem(UiText.T("context.fullRpfFix", "Пофиксить полностью"));
                ListContextFullArchiveFixMenu.Click += ListContextFullArchiveFixMenu_Click;
                ListContextFullArchiveFixMenu.Image = LoadArchiveFixMenuIcon();

                var insertIndex = ListContextMenu.Items.IndexOf(ListContextRpfUnlockMenu);
                if (insertIndex < 0) insertIndex = 0;
                ListContextMenu.Items.Insert(insertIndex, ListContextFullArchiveFixMenu);
            }

            AttachFullArchiveFixSubmenus();
        }

        private void AttachFullArchiveFixSubmenus()
        {
            AttachFullArchiveFixSubmenu(TreeContextMenu, TreeContextFixArchiveMenu, TreeContextFullArchiveFixMenu);
            AttachFullArchiveFixSubmenu(ListContextMenu, ListContextFixArchiveMenu, ListContextFullArchiveFixMenu);
        }

        private void AttachFullArchiveFixSubmenu(ContextMenuStrip ownerMenu, ToolStripMenuItem fixMenu, ToolStripMenuItem fullFixMenu)
        {
            if ((ownerMenu == null) || (fixMenu == null) || (fullFixMenu == null))
            {
                return;
            }

            ownerMenu.Items.Remove(fullFixMenu);
            fullFixMenu.Text = UiText.T("context.fullRpfFix", "Пофиксить полностью");
            fullFixMenu.Margin = Padding.Empty;
            fullFixMenu.Padding = new Padding(4, 4, 12, 4);

            fixMenu.DropDownDirection = ToolStripDropDownDirection.Right;
            fixMenu.DropDown.Margin = Padding.Empty;
            fixMenu.DropDown.Padding = Padding.Empty;
            fixMenu.DropDown.BackColor = IosPalette.Control;
            fixMenu.DropDown.ForeColor = IosPalette.Text;
            fixMenu.DropDown.Renderer = new IosToolStripRenderer(false);

            if (!fixMenu.DropDownItems.Contains(fullFixMenu))
            {
                fixMenu.DropDownItems.Add(fullFixMenu);
            }
        }

        private Image LoadArchiveFixMenuIcon()
        {
            var iconPath = ResolveArchiveFixIconPath();
            if (!File.Exists(iconPath)) return null;

            try
            {
                using (var icon = new Icon(iconPath, 16, 16))
                {
                    return icon.ToBitmap();
                }
            }
            catch (Exception ex)
            {
                LogDebug("ARCHIVEFIX", "Failed loading ArchiveFix icon: " + ex.Message);
                return null;
            }
        }

        private string ResolveArchiveFixIconPath()
        {
            return Path.Combine(ResolveArchiveFixRoot(), "Main", "app.ico");
        }

        private string ResolveArchiveFixExecutablePath()
        {
            var root = ResolveArchiveFixRoot();
            var releaseExe = Path.Combine(root, "Main", "bin", "Release", "net48", "ArchiveFix.exe");
            if (File.Exists(releaseExe)) return releaseExe;

            var objExe = Path.Combine(root, "Main", "obj", "Release", "net48", "ArchiveFix.exe");
            if (File.Exists(objExe)) return objExe;

            return releaseExe;
        }

        private string ResolveArchiveFixRoot()
        {
            var cursor = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (cursor != null)
            {
                var candidate = Path.Combine(cursor.FullName, "archive-fix");
                if (Directory.Exists(candidate)) return candidate;
                cursor = cursor.Parent;
            }

            return Path.Combine(Directory.GetCurrentDirectory(), "archive-fix");
        }

        private string ResolveArchiveFixTargetPath(MainListItem item)
        {
            if (item == null) return null;

            if (item.Folder?.RpfFile != null)
            {
                return ResolveArchiveFixTargetPath(item.Folder);
            }

            var path = item.FullPath;
            if (!string.IsNullOrEmpty(path) &&
                path.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(path))
            {
                return path;
            }

            if (item.File != null &&
                (item.Name?.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                return ResolvePhysicalRpfPath(item.File.File);
            }

            return null;
        }

        private RpfFile ResolveArchiveFixTargetRpf(MainListItem item)
        {
            if (item == null) return null;

            if (item.Folder?.RpfFile != null)
            {
                return item.Folder.RpfFile;
            }

            if (item.File != null &&
                (item.Name?.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                var parent = item.File.File;
                return parent?.FindChildArchive(item.File);
            }

            return null;
        }

        private RpfFile ResolveArchiveFixTargetRpf(MainTreeFolder folder)
        {
            return folder?.RpfFile;
        }

        private string ResolveArchiveFixTargetPath(MainTreeFolder folder)
        {
            return ResolvePhysicalRpfPath(folder?.RpfFile);
        }

        private string ResolvePhysicalRpfPath(RpfFile rpf)
        {
            if (rpf == null) return null;

            var directPath = rpf.FilePath;
            if (!string.IsNullOrEmpty(directPath) &&
                directPath.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(directPath))
            {
                return directPath;
            }

            var physicalPath = rpf.GetPhysicalFilePath();
            if (!string.IsNullOrEmpty(physicalPath) &&
                physicalPath.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(physicalPath))
            {
                return physicalPath;
            }

            return null;
        }

        private void ListContextFixArchiveMenu_Click(object sender, EventArgs e)
        {
            var archivePath = ResolveArchiveFixTargetPath(ListContextItem);
            if (string.IsNullOrEmpty(archivePath))
            {
                UpdateStatus(UiText.T("status.fixArchivePhysicalOnly", "Пофиксить архив можно только для физического .rpf файла."));
                return;
            }

            RunArchiveFix(archivePath);
        }

        private void TreeContextFixArchiveMenu_Click(object sender, EventArgs e)
        {
            var archivePath = ResolveArchiveFixTargetPath(TreeContextFolder);
            if (string.IsNullOrEmpty(archivePath))
            {
                UpdateStatus(UiText.T("status.fixArchivePhysicalOnly", "Пофиксить архив можно только для физического .rpf файла."));
                return;
            }

            RunArchiveFix(archivePath);
        }

        private void ListContextFullArchiveFixMenu_Click(object sender, EventArgs e)
        {
            var rpf = ResolveArchiveFixTargetRpf(ListContextItem);
            if (rpf == null)
            {
                UpdateStatus(UiText.T("status.fullFixRpfOnly", "Полный фикс доступен только для .rpf архивов."));
                return;
            }

            RunFullArchiveFix(rpf);
        }

        private void TreeContextFullArchiveFixMenu_Click(object sender, EventArgs e)
        {
            var rpf = ResolveArchiveFixTargetRpf(TreeContextFolder);
            if (rpf == null)
            {
                UpdateStatus(UiText.T("status.fullFixRpfOnly", "Полный фикс доступен только для .rpf архивов."));
                return;
            }

            RunFullArchiveFix(rpf);
        }

        private void ListContextRpfUnlockMenu_Click(object sender, EventArgs e)
        {
            var archivePath = ResolveArchiveFixTargetPath(ListContextItem);
            if (string.IsNullOrEmpty(archivePath))
            {
                UpdateStatus(UiText.T("status.unlockPhysicalOnly", "Разблокировка доступна только для физических .rpf файлов."));
                return;
            }

            RunRpfUnlock(archivePath);
        }

        private void TreeContextRpfUnlockMenu_Click(object sender, EventArgs e)
        {
            var archivePath = ResolveArchiveFixTargetPath(TreeContextFolder);
            if (string.IsNullOrEmpty(archivePath))
            {
                UpdateStatus(UiText.T("status.unlockPhysicalOnly", "Разблокировка доступна только для физических .rpf файлов."));
                return;
            }

            RunRpfUnlock(archivePath);
        }

        private void RunRpfUnlock(string archivePath)
        {
            if (!OnyxRpfUtilityBridge.IsAvailable(out var reason))
            {
                UpdateStatus(string.Format(UiText.T("status.rpfUnlockerUnavailable", "RPF Unlocker недоступен: {0}"), reason));
                LogDebug("RPFUNLOCK", "Unavailable: " + reason);
                return;
            }

            var confirm = MessageBox.Show(
                this,
                UiText.T("message.rpfUnlockConfirm", "RPF Unlock автоматически выполнит анализ, затем Unlock, MIRZ unlock и NG unlock.\nПродолжить?"),
                UiText.T("title.rpfUnlock", "RPF Unlock"),
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);

            if (confirm != DialogResult.Yes)
            {
                return;
            }

            UpdateStatus(string.Format(UiText.T("status.rpfUnlockProcessing", "RPF Unlock: обработка {0}..."), Path.GetFileName(archivePath)));
            LogDebug("RPFUNLOCK", "Start: " + archivePath);

            Task.Run(() =>
            {
                var errors = new List<string>();
                var anyStepSucceeded = false;

                void RunStep(string stepName, Action action)
                {
                    try
                    {
                        LogDebug("RPFUNLOCK", "Step start: " + stepName);
                        action();
                        anyStepSucceeded = true;
                        LogDebug("RPFUNLOCK", "Step success: " + stepName);
                    }
                    catch (Exception ex)
                    {
                        errors.Add(stepName + ": " + ex.Message);
                        LogDebug("RPFUNLOCK", "Step error: " + stepName + " | " + ex);
                    }
                }

                try
                {
                    var initial = OnyxRpfUtilityBridge.Analyze(archivePath);
                    LogDebug("RPFUNLOCK", "Analyze: Protected=" + initial.IsProtected + ", Type=" + initial.ProtectionTypeName);
                }
                catch (Exception ex)
                {
                        errors.Add(UiText.T("step.analyze", "Анализ") + ": " + ex.Message);
                    LogDebug("RPFUNLOCK", "Analyze error: " + ex);
                }

                RunStep(UiText.T("step.unlock", "Unlock"), () => OnyxRpfUtilityBridge.Unlock(archivePath));
                RunStep(UiText.T("step.mirzUnlock", "MIRZ Unlock"), () => OnyxRpfUtilityBridge.ForceUnlockMirz(archivePath));
                RunStep(UiText.T("step.ngUnlock", "NG Unlock"), () => OnyxRpfUtilityBridge.ForceUnlockNg(archivePath));

                try
                {
                    var final = OnyxRpfUtilityBridge.Analyze(archivePath);
                    LogDebug("RPFUNLOCK", "Final analyze: Protected=" + final.IsProtected + ", Type=" + final.ProtectionTypeName);
                    if (!final.IsProtected)
                    {
                        anyStepSucceeded = true;
                    }
                }
                catch (Exception ex)
                {
                    errors.Add(UiText.T("step.finalAnalyze", "Финальный анализ") + ": " + ex.Message);
                    LogDebug("RPFUNLOCK", "Final analyze error: " + ex);
                }

                BeginInvoke(new Action(() =>
                {
                    if (anyStepSucceeded)
                    {
                        UpdateStatus(string.Format(UiText.T("status.rpfUnlocked", "RPF разблокирован: {0}"), Path.GetFileName(archivePath)));
                        MessageBox.Show(
                            this,
                            string.Format(UiText.T("message.rpfUnlockSuccess", "{0} успешно разблокирован!"), Path.GetFileName(archivePath)),
                            UiText.T("title.rpfUnlock", "RPF Unlock"),
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Information);
                    }
                    else
                    {
                        var errorText = errors.Count > 0 ? string.Join(" | ", errors) : "Неизвестная ошибка";
                        UpdateStatus(string.Format(UiText.T("status.rpfUnlockFailed", "RPF не был разблокирован. Ошибка: {0}"), errorText));
                    }
                }));
            });
        }

        private bool EnsureArchiveFixCryptoKeys(string exePath)
        {
            var exeDirectory = Path.GetDirectoryName(exePath);
            var keysDirectory = Path.Combine(ResolveArchiveFixRoot(), "Cryptokeys");
            var requiredFiles = new[]
            {
                "gtav_aes_key.dat",
                "gtav_ng_key.dat",
                "gtav_ng_decrypt_tables.dat",
                "gtav_ng_encrypt_tables.dat",
                "gtav_ng_encrypt_luts.dat",
                "gtav_hash_lut.dat"
            };

            if (string.IsNullOrEmpty(exeDirectory)) return false;

            var allPresent = requiredFiles.All(file => File.Exists(Path.Combine(exeDirectory, file)));
            if (allPresent) return true;

            if (!Directory.Exists(keysDirectory))
            {
                LogDebug("ARCHIVEFIX", "Cryptokeys folder not found: " + keysDirectory);
                return false;
            }

            try
            {
                foreach (var file in requiredFiles)
                {
                    var source = Path.Combine(keysDirectory, file);
                    var target = Path.Combine(exeDirectory, file);
                    if (!File.Exists(source))
                    {
                        LogDebug("ARCHIVEFIX", "Missing crypto key file: " + source);
                        return false;
                    }

                    File.Copy(source, target, true);
                    LogDebug("ARCHIVEFIX", "Prepared crypto key: " + file);
                }

                return true;
            }
            catch (Exception ex)
            {
                LogDebug("ARCHIVEFIX", "Failed preparing crypto keys: " + ex.Message);
                return false;
            }
        }

        private bool EnsureCodeWalkerNgEncryptTables(string exePath)
        {
            if ((GTA5Keys.PC_NG_ENCRYPT_TABLES != null) && (GTA5Keys.PC_NG_ENCRYPT_LUTs != null))
            {
                return true;
            }

            var exeDirectory = Path.GetDirectoryName(exePath);
            if (string.IsNullOrEmpty(exeDirectory)) return false;

            var tablesPath = Path.Combine(exeDirectory, "gtav_ng_encrypt_tables.dat");
            var lutsPath = Path.Combine(exeDirectory, "gtav_ng_encrypt_luts.dat");
            if (!File.Exists(tablesPath) || !File.Exists(lutsPath))
            {
                LogDebug("ARCHIVEFIX", "Missing CodeWalker NG encrypt data: " + tablesPath + " | " + lutsPath);
                return false;
            }

            try
            {
                GTA5Keys.PC_NG_ENCRYPT_TABLES = CryptoIO.ReadNgTables(tablesPath);
                GTA5Keys.PC_NG_ENCRYPT_LUTs = CryptoIO.ReadNgLuts(lutsPath);
                LogDebug("ARCHIVEFIX", "Loaded CodeWalker NG encrypt tables from ArchiveFix keys.");
                return true;
            }
            catch (Exception ex)
            {
                LogDebug("ARCHIVEFIX", "Failed loading CodeWalker NG encrypt tables: " + ex);
                return false;
            }
        }

        private void RunArchiveFix(string archivePath)
        {
            var exePath = ResolveArchiveFixExecutablePath();
            if (!File.Exists(exePath))
            {
                UpdateStatus(UiText.T("status.archiveFixNotFound", "ArchiveFix.exe не найден."));
                LogDebug("ARCHIVEFIX", "ArchiveFix.exe not found: " + exePath);
                return;
            }

            if (!EnsureArchiveFixCryptoKeys(exePath))
            {
                UpdateStatus(UiText.T("status.archiveFixKeysNotFound", "Криптоключи ArchiveFix не найдены."));
                return;
            }

            UpdateStatus(string.Format(UiText.T("status.fixingArchive", "Фикс архива: {0}..."), Path.GetFileName(archivePath)));
            LogDebug("ARCHIVEFIX", "Starting: " + exePath + " fix \"" + archivePath + "\"");

            Task.Run(() =>
            {
                try
                {
                    var output = new StringBuilder();
                    var error = new StringBuilder();
                    var startInfo = new ProcessStartInfo
                    {
                        FileName = "cmd.exe",
                        Arguments = "/d /c \"\"" + exePath + "\" fix \"" + archivePath + "\"\"",
                        WorkingDirectory = Path.GetDirectoryName(exePath),
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                        StandardOutputEncoding = Encoding.Unicode,
                        StandardErrorEncoding = Encoding.Unicode
                    };

                    using (var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true })
                    {
                        process.OutputDataReceived += (s, args) =>
                        {
                            if (string.IsNullOrEmpty(args.Data)) return;
                            lock (output) output.AppendLine(args.Data);
                            LogDebug("ARCHIVEFIX", args.Data);
                        };
                        process.ErrorDataReceived += (s, args) =>
                        {
                            if (string.IsNullOrEmpty(args.Data)) return;
                            lock (error) error.AppendLine(args.Data);
                            LogDebug("ARCHIVEFIX", "ERROR: " + args.Data);
                        };

                        process.Start();
                        process.BeginOutputReadLine();
                        process.BeginErrorReadLine();

                        const int archiveFixTimeoutMs = 120000;
                        var exited = process.WaitForExit(archiveFixTimeoutMs);
                        if (!exited)
                        {
                            try { process.Kill(); } catch { }
                            LogDebug("ARCHIVEFIX", "Timed out after " + (archiveFixTimeoutMs / 1000) + " seconds and was killed.");
                BeginInvoke(new Action(() => UpdateStatus(string.Format(UiText.T("status.archiveFixTimedOut", "Фикс архива превысил лимит времени: {0}"), Path.GetFileName(archivePath)))));
                            return;
                        }

                        process.WaitForExit();
                        var exitCode = process.ExitCode;
                        string outputText;
                        string errorText;
                        lock (output) outputText = output.ToString();
                        lock (error) errorText = error.ToString();
                        var failedByOutput = outputText.IndexOf("Not all cryptokeys are present", StringComparison.OrdinalIgnoreCase) >= 0
                            || outputText.IndexOf("Failed performing tasks", StringComparison.OrdinalIgnoreCase) >= 0
                            || outputText.IndexOf("Error loading crypto keys", StringComparison.OrdinalIgnoreCase) >= 0
                            || errorText.Length > 0;

                        BeginInvoke(new Action(() =>
                        {
                            UpdateStatus((exitCode == 0) && !failedByOutput
                    ? string.Format(UiText.T("status.archiveFixComplete", "Фикс архива завершён: {0}"), Path.GetFileName(archivePath))
                    : string.Format(UiText.T("status.archiveFixFailedWithExit", "Фикс архива не удался: {0} (код выхода {1})"), Path.GetFileName(archivePath), exitCode));
                        }));
                    }
                }
                catch (Exception ex)
                {
                    LogDebug("ARCHIVEFIX", "Failed: " + ex);
                BeginInvoke(new Action(() => UpdateStatus(string.Format(UiText.T("status.archiveFixFailed", "Фикс архива не удался: {0}"), ex.Message))));
                }
            });
        }

        private void RunFullArchiveFix(RpfFile archive)
        {
            var exePath = ResolveArchiveFixExecutablePath();
            if (!File.Exists(exePath))
            {
                UpdateStatus(UiText.T("status.archiveFixNotFound", "ArchiveFix.exe не найден."));
                LogDebug("FULLARCHIVEFIX", "ArchiveFix.exe not found: " + exePath);
                return;
            }

            if (!EnsureArchiveFixCryptoKeys(exePath))
            {
                UpdateStatus(UiText.T("status.archiveFixKeysNotFound", "Криптоключи ArchiveFix не найдены."));
                return;
            }

            if (!EnsureCodeWalkerNgEncryptTables(exePath))
            {
                UpdateStatus(UiText.T("status.archiveFixNgTablesNotFound", "Таблицы NG-шифрования ArchiveFix не найдены."));
                return;
            }

            var confirm = MessageBox.Show(
                this,
                string.Format(UiText.T("message.fullArchiveFixConfirm", "Full Archive Fix исправит все вложенные .rpf внутри {0}, затем в конце исправит сам {0}.\nПродолжить?"), archive.Name),
                UiText.T("title.fullArchiveFix", "Полный фикс архива"),
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);

            if (confirm != DialogResult.Yes) return;

            UpdateStatus(string.Format(UiText.T("status.fullArchiveFixScanning", "Полный фикс архива: сканирование {0}..."), archive.Name));
            LogDebug("FULLARCHIVEFIX", "Start: " + archive.Path);

            Task.Run(() =>
            {
                var fixedCount = 0;
                var failed = new List<string>();
                var tempRoot = Path.Combine(Path.GetTempPath(), "CodeWalkerFullArchiveFix", Guid.NewGuid().ToString("N"));

                try
                {
                    Directory.CreateDirectory(tempRoot);

                    if (!archive.EnsureMetadataScanned(UpdateStatus, UpdateErrorLog))
                    {
                        throw new InvalidOperationException(archive.LastError ?? UiText.T("error.unableScanArchiveMetadata", "Не удалось просканировать метаданные архива."));
                    }

                    var nested = CollectNestedRpfFiles(archive)
                        .OrderByDescending(rpf => GetRpfDepth(rpf))
                        .ThenBy(rpf => rpf.Path, StringComparer.InvariantCultureIgnoreCase)
                        .ToList();

                    var totalCount = nested.Count + 1;

                    for (var i = 0; i < nested.Count; i++)
                    {
                        var rpf = nested[i];
                        try
                        {
                            BeginInvoke(new Action(() => UpdateStatus(string.Format(UiText.T("status.fullArchiveFixProgress", "Полный фикс архива: {0}/{1} {2}"), i + 1, totalCount, rpf.Name))));
                            FixNestedArchiveInPlace(rpf, exePath, tempRoot);
                            fixedCount++;
                        }
                        catch (Exception ex)
                        {
                            failed.Add(rpf.Path + ": " + ex.Message);
                            LogDebug("FULLARCHIVEFIX", "Failed " + rpf.Path + " | " + ex);
                        }
                    }

                    try
                    {
                        BeginInvoke(new Action(() => UpdateStatus(string.Format(UiText.T("status.fullArchiveFixProgress", "Полный фикс архива: {0}/{1} {2}"), totalCount, totalCount, archive.Name))));
                        FixArchiveSelfAtEnd(archive, exePath, tempRoot);
                        fixedCount++;
                    }
                    catch (Exception ex)
                    {
                        failed.Add(archive.Path + ": " + ex.Message);
                        LogDebug("FULLARCHIVEFIX", "Failed self " + archive.Path + " | " + ex);
                    }

                    BeginInvoke(new Action(() =>
                    {
                        var status = string.Format(UiText.T("status.fullArchiveFixComplete", "Полный фикс архива завершён: исправлено {0}/{1}."), fixedCount, totalCount);
                        if (failed.Count > 0)
                        {
                            status += " " + string.Format(UiText.T("status.failedCount", "Ошибок: {0}."), failed.Count);
                        }
                        UpdateStatus(status);
                        RefreshExplorerNodeForRpf(archive);

                        if (failed.Count > 0)
                        {
                            MessageBox.Show(
                                this,
                                status + "\n\n" + string.Join("\n", failed.Take(12)),
                                UiText.T("title.fullArchiveFix", "Полный фикс архива"),
                                MessageBoxButtons.OK,
                                MessageBoxIcon.Warning);
                        }
                    }));
                }
                catch (Exception ex)
                {
                    LogDebug("FULLARCHIVEFIX", "Fatal: " + ex);
                    BeginInvoke(new Action(() => UpdateStatus(string.Format(UiText.T("status.fullArchiveFixFailed", "Полный фикс архива не удался: {0}"), ex.Message))));
                }
                finally
                {
                    try
                    {
                        if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
                    }
                    catch { }
                }
            });
        }

        private void RefreshRpfArchiveGraph(RpfFile archive)
        {
            if (archive == null) return;
            archive.Root = null;
            archive.AllEntries = null;
            archive.Children = null;
            archive.LastError = null;
            archive.LastException = null;

            if (!archive.EnsureMetadataScanned(UpdateStatus, UpdateErrorLog))
            {
                        throw new InvalidOperationException(archive.LastError ?? UiText.T("error.unableRefreshArchiveMetadata", "Не удалось обновить метаданные архива."));
            }

            EnsureNestedRpfMetadataScanned(archive);
        }

        private void EnsureNestedRpfMetadataScanned(RpfFile archive)
        {
            if (archive?.AllEntries == null) return;

            foreach (var entry in archive.AllEntries.OfType<RpfFileEntry>())
            {
                if (!entry.NameLower.EndsWith(".rpf")) continue;

                var child = GetOrCreateNestedArchive(archive, entry);
                if (child == null) continue;
                child.EnsureMetadataScanned(UpdateStatus, UpdateErrorLog);
                EnsureNestedRpfMetadataScanned(child);
            }
        }

        private void RefreshExplorerNodeForRpf(RpfFile archive)
        {
            var folder = FindTreeFolderForRpf(RootFolder, archive);
            if (folder == null)
            {
                foreach (var extra in ExtraRootFolders)
                {
                    folder = FindTreeFolderForRpf(extra, archive);
                    if (folder != null) break;
                }
            }

            if (folder == null) return;

            folder.RpfFolder = archive.Root;
            folder.Children = null;
            folder.ListItems = null;
            if (folder.TreeNode != null)
            {
                folder.TreeNode.Nodes.Clear();
            }

            RecurseMainTreeViewRPF(folder, AllRpfs ?? new List<RpfFile>());
            if (folder.TreeNode != null)
            {
                RebuildTreeNodeChildren(folder);
            }

            if (CurrentFolder == folder)
            {
                RefreshMainListView();
            }
        }

        private MainTreeFolder FindTreeFolderForRpf(MainTreeFolder folder, RpfFile archive)
        {
            if ((folder == null) || (archive == null)) return null;
            if (ReferenceEquals(folder.RpfFile, archive) ||
                string.Equals(folder.RpfFile?.Path, archive.Path, StringComparison.InvariantCultureIgnoreCase))
            {
                return folder;
            }

            if (folder.Children == null) return null;
            foreach (var child in folder.Children)
            {
                var result = FindTreeFolderForRpf(child, archive);
                if (result != null) return result;
            }

            return null;
        }

        private List<RpfFile> CollectNestedRpfFiles(RpfFile archive)
        {
            var result = new List<RpfFile>();
            CollectNestedRpfFiles(archive, result);
            return result;
        }

        private void CollectNestedRpfFiles(RpfFile archive, List<RpfFile> result)
        {
            if (archive == null) return;
            if (!archive.EnsureMetadataScanned(UpdateStatus, UpdateErrorLog)) return;
            if (archive.AllEntries == null) return;

            foreach (var entry in archive.AllEntries.OfType<RpfFileEntry>())
            {
                if (!entry.NameLower.EndsWith(".rpf")) continue;

                var child = GetOrCreateNestedArchive(archive, entry);
                if (child == null) continue;

                result.Add(child);
                CollectNestedRpfFiles(child, result);
            }
        }

        private RpfFile GetOrCreateNestedArchive(RpfFile archive, RpfFileEntry entry)
        {
            var binaryEntry = entry as RpfBinaryFileEntry;
            if ((archive == null) || (binaryEntry == null)) return null;

            var child = archive.FindChildArchive(binaryEntry);
            if (child != null) return child;

            child = new RpfFile(binaryEntry.Name, binaryEntry.Path, binaryEntry.GetFileSize())
            {
                Parent = archive,
                ParentFileEntry = binaryEntry
            };

            if (archive.Children == null) archive.Children = new List<RpfFile>();
            archive.Children.Add(child);

            return child;
        }

        private int GetRpfDepth(RpfFile archive)
        {
            var depth = 0;
            var current = archive;
            while (current?.Parent != null)
            {
                depth++;
                current = current.Parent;
            }
            return depth;
        }

        private void FixArchiveSelfAtEnd(RpfFile archive, string exePath, string tempRoot)
        {
            if (archive == null) throw new InvalidOperationException("Archive is missing.");

            if (archive.ParentFileEntry != null)
            {
                FixNestedArchiveInPlace(archive, exePath, tempRoot);
            }
            else
            {
                var archivePath = ResolvePhysicalRpfPath(archive);
                if (string.IsNullOrEmpty(archivePath))
                {
                    throw new InvalidOperationException("Unable to resolve physical archive path.");
                }

                RunArchiveFixProcess(exePath, archivePath);
                archive.Root = null;
                archive.AllEntries = null;
                archive.Children = null;
                archive.LastError = null;
                archive.LastException = null;
                archive.FileSize = new FileInfo(archivePath).Length;
            }

            RefreshRpfArchiveGraph(archive);
        }

        private void FixNestedArchiveInPlace(RpfFile archive, string exePath, string tempRoot)
        {
            if (archive?.ParentFileEntry == null) throw new InvalidOperationException("Archive has no parent entry.");
            if (archive.ParentFileEntry.File == null) throw new InvalidOperationException("Archive parent entry has no file reference.");

            var parentDirectory = archive.ParentFileEntry.Parent;
            if (parentDirectory == null) throw new InvalidOperationException("Archive parent directory is missing.");

            var sourceData = archive.ParentFileEntry.File.ExtractFile(archive.ParentFileEntry);
            if ((sourceData == null) || (sourceData.Length == 0)) throw new InvalidOperationException("Unable to extract nested archive.");

            var tempArchiveDirectory = Path.Combine(tempRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempArchiveDirectory);
            var tempPath = Path.Combine(tempArchiveDirectory, archive.Name);
            File.WriteAllBytes(tempPath, sourceData);

            RunArchiveFixProcess(exePath, tempPath);

            var fixedData = File.ReadAllBytes(tempPath);
            var newEntry = RpfFile.CreateFile(parentDirectory, archive.Name, fixedData);
            var binaryEntry = newEntry as RpfBinaryFileEntry;
            if (binaryEntry != null)
            {
                archive.ParentFileEntry = binaryEntry;
                archive.FileSize = fixedData.LongLength;
                archive.StartPos = archive.Parent.StartPos + ((long)binaryEntry.FileOffset * 512);
                archive.Root = null;
                archive.AllEntries = null;
                archive.Children = null;
                archive.LastError = null;
                archive.LastException = null;
            }
        }

        private void RunArchiveFixProcess(string exePath, string archivePath)
        {
            var output = new StringBuilder();
            var error = new StringBuilder();
            var startInfo = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/d /c \"\"" + exePath + "\" fix \"" + archivePath + "\"\"",
                WorkingDirectory = Path.GetDirectoryName(exePath),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.Unicode,
                StandardErrorEncoding = Encoding.Unicode
            };

            using (var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true })
            {
                process.OutputDataReceived += (s, args) =>
                {
                    if (string.IsNullOrEmpty(args.Data)) return;
                    lock (output) output.AppendLine(args.Data);
                    LogDebug("ARCHIVEFIX", args.Data);
                };
                process.ErrorDataReceived += (s, args) =>
                {
                    if (string.IsNullOrEmpty(args.Data)) return;
                    lock (error) error.AppendLine(args.Data);
                    LogDebug("ARCHIVEFIX", "ERROR: " + args.Data);
                };

                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                const int archiveFixTimeoutMs = 120000;
                var exited = process.WaitForExit(archiveFixTimeoutMs);
                if (!exited)
                {
                    try { process.Kill(); } catch { }
                    throw new TimeoutException("ArchiveFix timed out after " + (archiveFixTimeoutMs / 1000) + " seconds.");
                }

                process.WaitForExit();
                var exitCode = process.ExitCode;
                string outputText;
                string errorText;
                lock (output) outputText = output.ToString();
                lock (error) errorText = error.ToString();
                var failedByOutput = outputText.IndexOf("Not all cryptokeys are present", StringComparison.OrdinalIgnoreCase) >= 0
                    || outputText.IndexOf("Failed performing tasks", StringComparison.OrdinalIgnoreCase) >= 0
                    || outputText.IndexOf("Error loading crypto keys", StringComparison.OrdinalIgnoreCase) >= 0
                    || errorText.Length > 0;

                if ((exitCode != 0) || failedByOutput)
                {
                    var details = FirstNonEmptyLine(errorText) ?? FirstNonEmptyLine(outputText);
                    throw new InvalidOperationException("ArchiveFix failed with exit " + exitCode + (details == null ? "." : ": " + details));
                }
            }
        }

        private string FirstNonEmptyLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            using (var reader = new StringReader(text))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (!string.IsNullOrWhiteSpace(line)) return line.Trim();
                }
            }
            return null;
        }

        private void EnableEditMode(bool enable, bool warn = true)
        {
            if (EditMode == enable)
            {
                return;
            }

            if (enable && warn)
            {
                if (MessageBox.Show(this,
                    UiText.T("message.editModeWarning", "В режиме редактирования все изменения сохраняются автоматически.\nПродолжить?"),
                    UiText.T("message.editModeWarningTitle", "Внимание - вход в режим редактирования"),
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning) != DialogResult.Yes)
                {
                    return;
                }
            }

            EditMode = enable;
            EditModeButton.Checked = enable;
            MainListView.LabelEdit = enable;

            EnsureEditModeWarning();
            UpdateSelectionUI();
            SyncHeaderState();
        }

        private int GetMainListDisplayCount()
        {
            if ((MainListView == null) || MainListView.IsDisposed) return 0;
            return MainListMaterializedMode ? MainListView.Items.Count : MainListView.VirtualListSize;
        }

        private void EnsureEditModeWarning()
        {
            EditModeBaseWarningPanel.Visible = false;
            EditModeModsWarningPanel.Visible = false;
            CopyToModsFolderButton.Visible = false;
            MainListView.Top = 0;
            LayoutExplorerContent();
        }

        private void CopyToModsFolder()
        {
            if (CurrentFolder == null) return;
            var rootpath = GTAFolder.GetCurrentGTAFolderWithTrailingSlash();
            var modspath = rootpath + "mods\\";
            var curpath = CurrentFolder.FullPath;
            var rpfpath = CurrentFolder.GetCurrentRpfFile()?.GetPhysicalFilePath();
            if (string.IsNullOrEmpty(rpfpath)) return;
            if (rpfpath.StartsWith(rootpath, StringComparison.InvariantCultureIgnoreCase) != true) return;
            var relpath = rpfpath.Substring(rootpath.Length);
            var destpath = modspath + relpath;
            var newrelpath = destpath.Substring(rootpath.Length);
            var navtarget = "mods\\" + curpath.Substring(rootpath.Length);

            if (File.Exists(destpath))
            {
                    var msg = string.Format(UiText.T("message.fileExistsInMods", "Файл {0} уже существует в папке mods!\nЗаменить его?"), relpath);
                if (MessageBox.Show(msg, UiText.T("message.fileExistsTitle", "Файл уже существует"), MessageBoxButtons.YesNo) != DialogResult.Yes)
                {
                    Navigate(navtarget);
                    return;
                }
            }

            Cursor = Cursors.WaitCursor;
            CopyToModsFolderButton.Enabled = false;
            Task.Run(() =>
            {
                try
                {
                    var destdir = Path.GetDirectoryName(destpath);
                    if (Directory.Exists(destdir) == false)
                    {
                        Directory.CreateDirectory(destdir);
                    }

                    if (File.Exists(destpath))
                    {
                        File.Delete(destpath);
                    }

                    File.Copy(rpfpath, destpath);

                }
                catch (Exception ex)
                {
                    Invoke(new Action(() => { MessageBox.Show(UiText.T("message.errorCopyingFile", "Ошибка копирования файла:\n") + ex.ToString()); }));
                    CopyToModsFolderButton.Enabled = true;
                    Cursor = Cursors.Default;
                    return;
                }

                var rpf = new RpfFile(destpath, newrelpath);

                rpf.ScanStructure(UpdateStatus, UpdateErrorLog);

                if (rpf.LastException != null) //incase of corrupted rpf (or renamed NG encrypted RPF)
                {
                    Invoke(new Action(() => { MessageBox.Show(UiText.T("message.errorScanningFile", "Ошибка сканирования файла:\n") + rpf.LastException.ToString()); }));
                    CopyToModsFolderButton.Enabled = true;
                    Cursor = Cursors.Default;
                    return;
                }

                UpdateStatus(string.Format(UiText.T("status.copiedPath", "Скопировано: {0}."), newrelpath));

                Invoke(new Action(() =>
                {
                    Cursor = Cursors.Default;

                    var node = CreateRpfTreeFolder(rpf, newrelpath, destpath);
                    var allrpfs = new List<RpfFile>();
                    RecurseMainTreeViewRPF(node, allrpfs);
                    EnsureRpfTreeNodeHierarchy(node);

                    Navigate(navtarget);

                    CopyToModsFolderButton.Enabled = true;
                }));
            });
        }



        private bool IsFilenameOk(string name)
        {
            foreach (var ic in Path.GetInvalidFileNameChars())
            {
                if (name.Contains(ic))
                {
                    return false;
                }
            }
            return true;
        }





        public bool EnsureRpfValidEncryption(RpfFile file = null, bool recursive = false)
        {
            if ((file == null) && (CurrentFolder.RpfFolder == null)) return false;

            var rpf = file ?? CurrentFolder.RpfFolder.File;

            if (rpf == null) return false;

            if (RpfFile.IsValidEncryption(rpf, recursive)) return true;//it's already valid...

            var confirm = new Func<RpfFile, bool>((f) => true);
            return RpfFile.EnsureValidEncryption(rpf, confirm, recursive);
        }


        public bool EnsureCurrentFolderEditable()
        {
            if (!EditMode) return false;

            var parentrpffldr = CurrentFolder.RpfFolder;
            var parentfullpath = CurrentFolder.FullPath;
            if ((parentrpffldr == null) && (string.IsNullOrEmpty(parentfullpath)))
            {
                MessageBox.Show(UiText.T("message.noParentFolder", "Родительская папка не выбрана. Обновите вид и попробуйте снова."));
                return false;
            }

            return true;
        }


        public string SelectFolder()
        {
            var selpath = Settings.Default.RPFExplorerSelectedFolder;
            if (!string.IsNullOrEmpty(selpath))
            {
                FolderBrowserDialog.SelectedPath = selpath;
            }

            if (FolderBrowserDialog.ShowDialogNew() != DialogResult.OK) return "";
            string folderpath = FolderBrowserDialog.SelectedPath;
            if (!folderpath.EndsWith("\\")) folderpath += "\\";

            Settings.Default.RPFExplorerSelectedFolder = folderpath;

            return folderpath;
        }




        private void ViewSelected()
        {
            var selectedItems = GetSelectedMainListItems();
            for (int i = 0; i < selectedItems.Count; i++)
            {
                var file = selectedItems[i];
                if (file.Folder == null)
                {
                    View(file);
                }
            }
        }
        private void ViewSelectedHex()
        {
            var selectedItems = GetSelectedMainListItems();
            for (int i = 0; i < selectedItems.Count; i++)
            {
                var file = selectedItems[i];
                if (file.Folder == null)
                {
                    ViewHex(file);
                }
            }
        }
        private void ExportXml()
        {
            var selectedItems = GetSelectedMainListItems();
            if (selectedItems.Count == 0) return;

            var needfolder = false;//need a folder to output ytd XML to, for the texture .dds files
            if (selectedItems.Count == 1)
            {
                var file = selectedItems[0];
                var nl = file?.File?.NameLower ?? file?.Name?.ToLowerInvariant();
                if (!string.IsNullOrEmpty(nl))
                {
                    needfolder = nl.EndsWith(".ytd") || nl.EndsWith(".ydr") || nl.EndsWith(".ydd") || nl.EndsWith(".yft") || nl.EndsWith(".ypt") || nl.EndsWith(".awc") || nl.EndsWith(".fxc");
                }
            }

            if ((selectedItems.Count == 1) && (!needfolder))
            {
                var errorAction = new Action<string>((msg) => MessageBox.Show(msg));

                var file = selectedItems[0];
                if (file.Folder == null)
                {
                    var xml = GetFileXml(file, out var newfn, null, errorAction);
                    
                    if (string.IsNullOrEmpty(xml) == false)
                    {
                        SaveFileDialog.FileName = newfn;
                        if (SaveFileDialog.ShowDialog() == DialogResult.OK)
                        {
                            var path = SaveFileDialog.FileName;
                            try
                            {
                                File.WriteAllText(path, xml);
                            }
                            catch (Exception ex)
                            {
                                MessageBox.Show(string.Format(UiText.T("message.errorSavingFile", "Ошибка сохранения файла {0}:\n{1}"), path, ex));
                            }
                        }
                    }
                }
            }
            else
            {
                var folderpath = SelectFolder();
                if (string.IsNullOrEmpty(folderpath)) return;

                StringBuilder errors = new StringBuilder();
                var errorAction = new Action<string>((msg) => errors.AppendLine(msg));

                for (int i = 0; i < selectedItems.Count; i++)
                {
                    var file = selectedItems[i];
                    if (file.Folder == null)
                    {
                        var xml = GetFileXml(file, out var newfn, folderpath, errorAction);
                        if (string.IsNullOrEmpty(xml)) continue;

                        var path = folderpath + newfn;
                        try
                        {
                            File.WriteAllText(path, xml);
                        }
                        catch (Exception ex)
                        {
                            errors.AppendLine(string.Format(UiText.T("message.errorSavingFile", "Ошибка сохранения файла {0}:\n{1}"), path, ex));
                        }
                    }
                }

                string errstr = errors.ToString();
                if (!string.IsNullOrEmpty(errstr))
                {
                    MessageBox.Show(UiText.T("message.errorsEncountered", "Обнаружены ошибки:\n") + errstr);
                }
            }
        }
        private void ExtractRaw()
        {
            var selectedItems = GetSelectedMainListItems();
            if (selectedItems.Count == 0) return;

            if (selectedItems.Count == 1)
            {
                var file = selectedItems[0];

                if ((file.Folder == null) || (file.Folder.RpfFile != null))
                {
                    byte[] data = GetFileDataCompressResources(file);
                    if (data == null)
                    {
                        MessageBox.Show(string.Format(UiText.T("message.unableExtractFile", "Не удалось извлечь файл: {0}"), file.Path));
                        return;
                    }

                    SaveFileDialog.FileName = file.Name;
                    if (SaveFileDialog.ShowDialog() == DialogResult.OK)
                    {
                        string path = SaveFileDialog.FileName;
                        try
                        {
                            File.WriteAllBytes(path, data);
                        }
                        catch (Exception ex)
                        {
                            MessageBox.Show(string.Format(UiText.T("message.errorSavingFile", "Ошибка сохранения файла {0}:\n{1}"), path, ex));
                        }
                    }
                }
            }
            else
            {
                var folderpath = SelectFolder();
                if (string.IsNullOrEmpty(folderpath)) return;

                StringBuilder errors = new StringBuilder();

                for (int i = 0; i < selectedItems.Count; i++)
                {
                    var file = selectedItems[i];
                    if ((file.Folder == null) || (file.Folder.RpfFile != null))
                    {
                        var path = folderpath + file.Name;
                        try
                        {
                            var data = GetFileDataCompressResources(file);
                            if (data == null)
                            {
                                errors.AppendLine(string.Format(UiText.T("message.unableExtractFile", "Не удалось извлечь файл: {0}"), file.Path));
                                continue;
                            }

                            File.WriteAllBytes(path, data);
                        }
                        catch (Exception ex)
                        {
                            errors.AppendLine(string.Format(UiText.T("message.errorSavingFile", "Ошибка сохранения файла {0}:\n{1}"), path, ex));
                        }
                    }
                }

                string errstr = errors.ToString();
                if (!string.IsNullOrEmpty(errstr))
                {
                    MessageBox.Show(UiText.T("message.errorsEncountered", "Обнаружены ошибки:\n") + errstr);
                }
            }
        }
        private void ExtractUncompressed()
        {
            var selectedItems = GetSelectedMainListItems();
            if (selectedItems.Count == 0) return;

            if (selectedItems.Count == 1)
            {
                var file = selectedItems[0];
                if (file.Folder == null)
                {
                    byte[] data = GetFileData(file);
                    if (data == null)
                    {
                        MessageBox.Show(string.Format(UiText.T("message.unableExtractFile", "Не удалось извлечь файл: {0}"), file.Path));
                        return;
                    }

                    SaveFileDialog.FileName = file.Name;
                    if (SaveFileDialog.ShowDialog() == DialogResult.OK)
                    {
                        string path = SaveFileDialog.FileName;
                        try
                        {
                            File.WriteAllBytes(path, data);
                        }
                        catch (Exception ex)
                        {
                            MessageBox.Show(string.Format(UiText.T("message.errorSavingFile", "Ошибка сохранения файла {0}:\n{1}"), path, ex));
                        }
                    }
                }
            }
            else
            {
                var folderpath = SelectFolder();
                if (string.IsNullOrEmpty(folderpath)) return;

                StringBuilder errors = new StringBuilder();

                for (int i = 0; i < selectedItems.Count; i++)
                {
                    var file = selectedItems[i];
                    if (file.Folder == null)
                    {
                        var path = folderpath + file.Name;
                        var data = GetFileData(file);
                        if (data == null)
                        {
                            errors.AppendLine(string.Format(UiText.T("message.unableExtractFile", "Не удалось извлечь файл: {0}"), file.Path));
                            continue;
                        }
                        try
                        {
                            File.WriteAllBytes(path, data);
                        }
                        catch (Exception ex)
                        {
                            errors.AppendLine(string.Format(UiText.T("message.errorSavingFile", "Ошибка сохранения файла {0}:\n{1}"), path, ex));
                        }
                    }
                }

                string errstr = errors.ToString();
                if (!string.IsNullOrEmpty(errstr))
                {
                    MessageBox.Show(UiText.T("message.errorsEncountered", "Обнаружены ошибки:\n") + errstr);
                }
            }
        }
        private void ExtractAll()
        {
            if (CurrentFiles == null) return;
            
            var folderpath = SelectFolder();
            if (string.IsNullOrEmpty(folderpath)) return;

            StringBuilder errors = new StringBuilder();

            foreach (var file in CurrentFiles)
            {
                if (file?.IsGroupHeader == true) continue;
                if ((file.Folder == null) || (file.Folder.RpfFile != null))
                {
                    var path = folderpath + file.Name;
                    try
                    {
                        var data = GetFileDataCompressResources(file);
                        if (data == null)
                        {
                            errors.AppendLine(string.Format(UiText.T("message.unableExtractFile", "Не удалось извлечь файл: {0}"), file.Path));
                            continue;
                        }

                        File.WriteAllBytes(path, data);
                    }
                    catch (Exception ex)
                    {
                        errors.AppendLine(string.Format(UiText.T("message.errorSavingFile", "Ошибка сохранения файла {0}:\n{1}"), path, ex));
                    }
                }
            }

            string errstr = errors.ToString();
            if (!string.IsNullOrEmpty(errstr))
            {
                MessageBox.Show(UiText.T("message.errorsEncountered", "Обнаружены ошибки:\n") + errstr);
            }
        }
        private void NewFolder()
        {
            if (CurrentFolder == null) return;//shouldn't happen
            if (CurrentFolder?.IsSearchResults ?? false) return;

            string fname = Prompt.ShowDialog(this,
                UiText.T("prompt.createFolder.text", "Введите имя новой папки:"),
                UiText.T("prompt.createFolder.title", "Создать папку"),
                "folder");
            if (string.IsNullOrEmpty(fname))
            {
                return;//no name was provided.
            }

            var fnames = fname.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);

            RpfDirectoryEntry newdir = null;
            MainTreeFolder node = null;
            MainTreeFolder cnode = null;
            string cpath = (string.IsNullOrEmpty(CurrentFolder.Path) ? "" : CurrentFolder.Path + "\\");
            var rootpath = GTAFolder.GetCurrentGTAFolderWithTrailingSlash();
            var csubpath = "";

            foreach (var name in fnames)
            {
                if (!IsFilenameOk(name)) break; //new name contains invalid char(s). don't continue

                csubpath += name;

                string relpath = cpath + csubpath.ToLowerInvariant();
                string fullpath = rootpath + relpath;

                try
                {
                    if (CurrentFolder.RpfFolder != null)
                    {
                        if (!EnsureRpfValidEncryption()) return;

                        //create new directory entry in the RPF.

                        newdir = RpfFile.CreateDirectory(newdir ?? CurrentFolder.RpfFolder, name);

                        var newnode = CreateRpfDirTreeFolder(newdir, relpath, fullpath);

                        if (node == null)
                        {
                            node = newnode;
                            cnode = newnode;
                        }
                        else
                        {
                            cnode.AddChild(newnode);
                            cnode = newnode;
                        }
                    }
                    else
                    {
                        //create a folder in the filesystem.
                        if (Directory.Exists(fullpath))
                        {
                            throw new Exception(string.Format(UiText.T("error.folderAlreadyExists", "Папка {0} уже существует!"), fullpath));
                        }
                        Directory.CreateDirectory(fullpath);

                        var newnode = CreateRootDirTreeFolder(name, relpath, fullpath);
                        if (node == null)
                        {
                            node = newnode;
                            cnode = newnode;
                        }
                        else
                        {
                            cnode.AddChild(newnode);
                            cnode = newnode;
                        }
                    }
                }
                catch (Exception ex)
                {
                    MessageBox.Show(string.Format(UiText.T("message.errorCreatingFolder", "Ошибка создания папки: {0}"), ex.Message), UiText.T("title.unableCreateFolder", "Не удалось создать папку"));
                    return;
                }

                csubpath += "\\";
            }


            if (node != null)
            {
                AddNewFolderTreeNode(node);
            }

        }
        private void NewRpfArchive()
        {
            if (CurrentFolder == null) return;//shouldn't happen
            if (CurrentFolder?.IsSearchResults ?? false) return;

            string fname = Prompt.ShowDialog(this,
                UiText.T("prompt.createArchive.text", "Введите имя нового архива:"),
                UiText.T("prompt.createArchive.title", "Создать RPF7 архив"),
                "new");
            if (string.IsNullOrEmpty(fname))
            {
                return;//no name was provided.
            }
            if (!IsFilenameOk(fname)) return; //new name contains invalid char(s). don't do anything

            if (!fname.ToLowerInvariant().EndsWith(".rpf"))
            {
                fname = fname + ".rpf";//make sure it ends with .rpf
            }
            string cpath = (string.IsNullOrEmpty(CurrentFolder.Path) ? "" : CurrentFolder.Path + "\\");
            string relpath = cpath + fname.ToLowerInvariant();


            RpfEncryption encryption = RpfEncryption.OPEN;//TODO: select encryption mode

            RpfFile newrpf = null;

            try
            {
                if (CurrentFolder.RpfFolder != null)
                {
                    if (!EnsureRpfValidEncryption()) return;

                    //adding a new RPF as a child of another
                    newrpf = RpfFile.CreateNew(CurrentFolder.RpfFolder, fname, encryption);
                }
                else
                {
                    //adding a new RPF in the filesystem
                    newrpf = RpfFile.CreateNew(GTAFolder.CurrentGTAFolder, relpath, encryption);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(string.Format(UiText.T("message.errorCreatingArchive", "Ошибка создания архива: {0}"), ex.Message), UiText.T("title.unableCreateArchive", "Не удалось создать новый архив"));
                return;
            }


            if (newrpf != null)
            {
                var node = CreateRpfTreeFolder(newrpf, newrpf.Path, GTAFolder.GetCurrentGTAFolderWithTrailingSlash() + newrpf.Path);
                RecurseMainTreeViewRPF(node, AllRpfs);
                AddNewFolderTreeNode(node);
            }

        }
        private void NewYtdFile()
        {
            if (CurrentFolder == null) return;//shouldn't happen
            if (CurrentFolder?.IsSearchResults ?? false) return;

            string fname = Prompt.ShowDialog(this,
                UiText.T("prompt.createYtd.text", "Введите имя нового YTD файла:"),
                UiText.T("prompt.createYtd.title", "Создать YTD (Texture Dictionary)"),
                "new");
            if (string.IsNullOrEmpty(fname))
            {
                return;//no name was provided.
            }
            if (!IsFilenameOk(fname)) return; //new name contains invalid char(s). don't do anything

            if (!fname.ToLowerInvariant().EndsWith(".ytd"))
            {
                fname = fname + ".ytd";//make sure it ends with .ytd
            }

            var ytd = new YtdFile();
            ytd.TextureDict = new TextureDictionary();
            ytd.TextureDict.Textures = new ResourcePointerList64<Texture>();
            ytd.TextureDict.TextureNameHashes = new ResourceSimpleList64_uint();
            var data = ytd.Save();

            if (CurrentFolder.RpfFolder != null) //create in RPF archive
            {
                RpfFile.CreateFile(CurrentFolder.RpfFolder, fname, data);
            }
            else //create in filesystem
            {
                var outfpath = Path.Combine(CurrentFolder.FullPath, fname);
                File.WriteAllBytes(outfpath, data);
                CurrentFolder.EnsureFile(outfpath);
            }

            RefreshMainListView();
        }
        private void ImportFbx()
        {
            if (!EditMode) return;
            if (CurrentFolder?.IsSearchResults ?? false) return;

            if (!EnsureCurrentFolderEditable()) return;

            if (!EnsureRpfValidEncryption() && (CurrentFolder.RpfFolder != null)) return;


            OpenFileDialog.Filter = UiText.T("dialog.filter.fbx", "Файлы FBX|*.fbx");
            if (OpenFileDialog.ShowDialog(this) != DialogResult.OK)
            {
                return;//canceled
            }

            var fpaths = OpenFileDialog.FileNames;
            var fdict = new Dictionary<string, byte[]>();

            foreach (var fpath in fpaths)
            {
#if !DEBUG
                try
#endif
                {
                    if (!File.Exists(fpath))
                    {
                        continue;//this shouldn't happen...
                    }

                    var fi = new FileInfo(fpath);
                    var fname = fi.Name;
                    var fnamel = fname.ToLowerInvariant();
                    var trimlength = 4;

                    if (!fnamel.EndsWith(".fbx"))
                    {
                        MessageBox.Show(string.Format(UiText.T("message.notFbxFile", "{0}: это не FBX-файл!"), fname), UiText.T("title.cannotImportFbx", "Невозможно импортировать FBX"));
                        continue;
                    }

                    fname = fname.Substring(0, fname.Length - trimlength);

                    var data = File.ReadAllBytes(fpath);
                    fdict[fname] = data;

                }
#if !DEBUG
                catch (Exception ex)
                {
                    MessageBox.Show(ex.Message, string.Format(UiText.T("title.unableReadFile", "Не удалось прочитать файл {0}"), fpath));
                }
#endif

            }


            var fbxForm = new ImportFbxForm();
            fbxForm.SetInputFiles(fdict);
            fbxForm.ShowDialog();

            if (fbxForm.DialogResult != DialogResult.OK)
            {
                return; //fbx import canceled
            }

            var converted = fbxForm.GetOutputFiles();
            if (converted == null)
            {
                return;
            }

            foreach (var kvp in converted)
            {
                var fname = kvp.Key;
                var data = kvp.Value;
                if (data != null)
                {
                    if (CurrentFolder.RpfFolder != null)
                    {
                        RpfFile.CreateFile(CurrentFolder.RpfFolder, fname, data);
                    }
                    else if (!string.IsNullOrEmpty(CurrentFolder.FullPath))
                    {
                        var outfpath = Path.Combine(CurrentFolder.FullPath, fname);
                        File.WriteAllBytes(outfpath, data);
                        CurrentFolder.EnsureFile(outfpath);
                    }

                }
            }


            RefreshMainListView();

        }
        private void ImportXmlDialog()
        {
            if (!EditMode) return;
            if (CurrentFolder?.IsSearchResults ?? false) return;

            if (!EnsureCurrentFolderEditable()) return;

            if (!EnsureRpfValidEncryption() && (CurrentFolder.RpfFolder != null)) return;

            OpenFileDialog.Filter = UiText.T("dialog.filter.xml", "Файлы XML|*.xml");
            if (OpenFileDialog.ShowDialog(this) != DialogResult.OK) return;
            ImportXml(OpenFileDialog.FileNames, false, null);//already checked encryption before the file dialog...
        }
        private void ImportXml(string[] fpaths, bool checkEncryption = true, Dictionary<string, RpfDirectoryEntry> dirdict = null)
        {
            if (!EditMode) return;
            if (CurrentFolder?.IsSearchResults ?? false) return;

            if (!EnsureCurrentFolderEditable()) return;

            if (checkEncryption)
            {
                if (!EnsureRpfValidEncryption() && (CurrentFolder.RpfFolder != null)) return;
            }

            foreach (var fpath in fpaths)
            {
#if !DEBUG
                try
#endif
                {
                    if (!File.Exists(fpath))
                    {
                        continue;//this shouldn't happen...
                    }

                    var fi = new FileInfo(fpath);
                    var fname = fi.Name;
                    var fnamel = fname.ToLowerInvariant();
                    var fpathin = fpath;

                    if (!fnamel.EndsWith(".xml"))
                    {
                        MessageBox.Show(string.Format(UiText.T("message.notXmlFile", "{0}: это не XML-файл!"), fname), UiText.T("title.cannotImportXml", "Невозможно импортировать XML"));
                        continue;
                    }

                    byte[] data = null;
                    var mformat = MetaFormat.XML;
                    if (fnamel.IndexOf('.') == fnamel.LastIndexOf('.'))
                    {
                        //the user has selected import XML option, but this file is just an ordinary XML file.
                        //import this file directly instead of attempting XML conversion.

                        data = File.ReadAllBytes(fpath);

                    }
                    else
                    {
                        var trimlength = 4;
                        mformat = XmlMeta.GetXMLFormat(fnamel, out trimlength);

                        fname = fname.Substring(0, fname.Length - trimlength);
                        fnamel = fnamel.Substring(0, fnamel.Length - trimlength);
                        fpathin = fpathin.Substring(0, fpathin.Length - trimlength);
                        fpathin = Path.Combine(Path.GetDirectoryName(fpathin), Path.GetFileNameWithoutExtension(fpathin));

                        var doc = new XmlDocument();
                        string text = File.ReadAllText(fpath);
                        if (!string.IsNullOrEmpty(text))
                        {
                            doc.LoadXml(text);
                        }

                        data = XmlMeta.GetData(doc, mformat, fpathin);

                    }


                    if (data != null)
                    {
                        if (CurrentFolder.RpfFolder != null)
                        {
                            var rpffldr = CurrentFolder.RpfFolder;
                            if ((dirdict != null) && dirdict.ContainsKey(fpath))
                            {
                                rpffldr = dirdict[fpath];
                            }

                            RpfFile.CreateFile(rpffldr, fname, data);
                        }
                        else if (!string.IsNullOrEmpty(CurrentFolder.FullPath))
                        {
                            var outfpath = Path.Combine(CurrentFolder.FullPath, fname);
                            File.WriteAllBytes(outfpath, data);
                            CurrentFolder.EnsureFile(outfpath);

                            //TODO: handle folders...

                        }
                    }
                    else
                    {
                        MessageBox.Show(string.Format(UiText.T("message.schemaNotSupported", "{0}: схема не поддерживается."), fname), string.Format(UiText.T("title.cannotImportFormat", "Невозможно импортировать {0}"), XmlMeta.GetXMLFormatName(mformat)));
                    }

                }
#if !DEBUG
                catch (Exception ex)
                {
                    MessageBox.Show(ex.Message, UiText.T("title.unableImportFile", "Не удалось импортировать файл"));
                }
#endif

            }

            RefreshMainListView();

        }
        private void ImportRaw()
        {
            if (!EditMode) return;
            if (CurrentFolder?.IsSearchResults ?? false) return;

            if (!EnsureRpfValidEncryption() && (CurrentFolder.RpfFolder != null)) return;

            OpenFileDialog.Filter = string.Empty;
            if (OpenFileDialog.ShowDialog(this) != DialogResult.OK)
            {
                return;//canceled
            }

            var fpaths = OpenFileDialog.FileNames;

            ImportRaw(fpaths, false, null);//already checked encryption before the file dialog...
        }
        private void ImportRaw(string[] fpaths, bool checkEncryption = true, Dictionary<string, RpfDirectoryEntry> dirdict = null)
        {
            if (!EditMode) return;
            if (CurrentFolder?.IsSearchResults ?? false) return;

            if (!EnsureCurrentFolderEditable()) return;

            if (checkEncryption)
            {
                if (!EnsureRpfValidEncryption() && (CurrentFolder.RpfFolder != null)) return;
            }

            foreach (var fpath in fpaths)
            {
                try
                {
                    if (!File.Exists(fpath))
                    {
                        continue;//this shouldn't happen...
                    }

                    var fi = new FileInfo(fpath);
                    var fname = fi.Name;

                    if (fi.Length > 0x3FFFFFFF)
                    {
                        MessageBox.Show(string.Format(UiText.T("message.fileTooBig", "Файл {0} слишком большой! Поддерживается максимум 1 ГБ."), fname), UiText.T("title.unableImportFile", "Не удалось импортировать файл"));
                        continue;
                    }

                    Cursor = Cursors.WaitCursor;

                    byte[] data = File.ReadAllBytes(fpath);

                    if (CurrentFolder.RpfFolder != null)
                    {
                        var rpffldr = CurrentFolder.RpfFolder;
                        if ((dirdict != null) && dirdict.ContainsKey(fpath))
                        {
                            rpffldr = dirdict[fpath];
                        }

                        var entry = RpfFile.CreateFile(rpffldr, fname, data);

                        EnsureImportedRpf(entry, rpffldr); //make sure structure is created if an RPF was imported
                    }
                    else
                    {

                        var outfpath = Path.Combine(CurrentFolder.FullPath, fname);
                        File.WriteAllBytes(outfpath, data);
                        CurrentFolder.EnsureFile(outfpath);

                        //TODO: handle folders...
                    }

                    Cursor = Cursors.Default;
                }
                catch (Exception ex)
                {
                    MessageBox.Show(ex.Message, UiText.T("title.unableImportFile", "Не удалось импортировать файл"));
                }
            }

            RefreshMainListView();
        }
        private void ImportFolderStructure(string[] fpaths, List<string> filelist, Dictionary<string, RpfDirectoryEntry> dirdict)
        {
            //ensure folder structure is created for given directories in fpaths.
            //paths that are files and not directories will be ignored.
            //all will be imported to the CurrentFolder.
            //filelist is an output list of all files to import.
            //dirdict is an output dictionary of any directories that were created.

            if (filelist == null) filelist = new List<string>();
            if (dirdict == null) dirdict = new Dictionary<string, RpfDirectoryEntry>();

            foreach (var fpath in fpaths)
            {
                try
                {
                    if (File.Exists(fpath))
                    {
                        filelist.Add(fpath);
                    }
                    else if (Directory.Exists(fpath))
                    {
                        if (CurrentFolder.RpfFolder != null)
                        {
                            // Merge imported directory structure into the RPF.
                            var fdi = new DirectoryInfo(fpath);
                            var rootDirectoryCreated = FindRpfDirectory(CurrentFolder.RpfFolder, fdi.Name) == null;
                            var direntry = GetOrCreateRpfDirectory(CurrentFolder.RpfFolder, fdi.Name);
                            dirdict[fpath] = direntry;
                            var dirpaths = Directory.GetFileSystemEntries(fpath, "*", SearchOption.AllDirectories);
                            var newfiles = new List<string>();
                            foreach (var dirpath in dirpaths)
                            {
                                if (File.Exists(dirpath))
                                {
                                    newfiles.Add(dirpath);
                                }
                                else if (Directory.Exists(dirpath))
                                {
                                    var cdi = new DirectoryInfo(dirpath);
                                    RpfDirectoryEntry pdirentry;
                                    if (!dirdict.TryGetValue(cdi.Parent.FullName, out pdirentry))
                                    {
                                        pdirentry = direntry;//fallback, shouldn't get here
                                    }
                                    if (pdirentry != null)
                                    {
                                        var cdirentry = GetOrCreateRpfDirectory(pdirentry, cdi.Name);
                                        dirdict[dirpath] = cdirentry;
                                    }
                                }
                            }
                            foreach (var newfile in newfiles)
                            {
                                var nfi = new FileInfo(newfile);
                                RpfDirectoryEntry ndirentry;
                                if (!dirdict.TryGetValue(nfi.DirectoryName, out ndirentry))
                                {
                                    ndirentry = direntry;//fallback, shouldn't get here
                                }
                                filelist.Add(newfile);
                                dirdict[newfile] = ndirentry;
                            }

                            if (rootDirectoryCreated)
                            {
                                EnsureImportedFolder(direntry, CurrentFolder.RpfFolder);
                            }
                        }
                        else
                        {
                            //TODO: create imported directory structure in file system...
                        }
                    }
                    else
                    { } //nothing to see here!
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"{fpath}\n{ex.Message}", UiText.T("title.unableImportFolder", "Не удалось импортировать папку"));
                }
            }

        }
        private RpfDirectoryEntry GetOrCreateRpfDirectory(RpfDirectoryEntry parentDirectory, string name)
        {
            var existingDirectory = FindRpfDirectory(parentDirectory, name);
            if (existingDirectory != null)
            {
                return existingDirectory;
            }

            return RpfFile.CreateDirectory(parentDirectory, name);
        }
        private RpfDirectoryEntry FindRpfDirectory(RpfDirectoryEntry parentDirectory, string name)
        {
            if ((parentDirectory == null) || string.IsNullOrEmpty(name) || (parentDirectory.Directories == null))
            {
                return null;
            }

            var lowerName = name.ToLowerInvariant();
            foreach (var directory in parentDirectory.Directories)
            {
                if (directory == null) continue;
                if (string.Equals(directory.NameLower, lowerName, StringComparison.InvariantCultureIgnoreCase))
                {
                    return directory;
                }
            }

            return null;
        }
        private void CopySelected()
        {
            CopiedFiles.Clear();
            var selectedItems = GetSelectedMainListItems();
            if (selectedItems.Count <= 0) return;

            var fnames = new StringBuilder();
            foreach (var f in selectedItems)
            {
                CopiedFiles.Add(f);
                if (fnames.Length > 0) fnames.AppendLine();
                fnames.Append(f.Name);
            }
            if (fnames.Length > 0)
            {
                Clipboard.SetText(fnames.ToString());
            }
            UpdateStatus(string.Format(UiText.T("status.copiedItems", "Скопировано элементов: {0}"), CopiedFiles.Count));
        }
        private void CopyName(MainListItem item)
        {
            CopyName(item?.Name);
        }

        private void CopyName(MainTreeFolder folder)
        {
            CopyName(folder?.Name);
        }

        private void CopyName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return;

            Clipboard.SetText(name);
            UpdateStatus(string.Format(UiText.T("status.nameCopied", "Имя скопировано: {0}"), name));
        }

        private void CopyPath()
        {
            var selectedItems = GetSelectedMainListItems();
            if (selectedItems.Count == 0)
            {
                Clipboard.SetText(CurrentFolder?.FullPath ?? GTAFolder.GetCurrentGTAFolderWithTrailingSlash());
            }
            else if (selectedItems.Count == 1)
            {
                var f = selectedItems[0];
                if (f.FullPath != null)
                {
                    Clipboard.SetText(f.FullPath);
                }
            }
            else
            {
                StringBuilder sb = new StringBuilder();
                foreach (var f in selectedItems)
                {
                    if (f.FullPath != null)
                    {
                        sb.AppendLine(f.FullPath);
                    }
                }
                Clipboard.SetText(sb.ToString());
            }
        }
        private void CopyPath(string path)
        {
            Clipboard.SetText(path);
        }
        private void CopyFileList()
        {
            StringBuilder sb = new StringBuilder();
            if (CurrentFiles != null)
            {
                foreach (var file in CurrentFiles)
                {
                    if (file?.IsGroupHeader == true) continue;
                    sb.AppendLine(file.Name);
                }
            }
            Clipboard.SetText(sb.ToString());
        }
        private void RenameSelected()
        {
            if (!EditMode) return;
            if (CurrentFolder?.IsSearchResults ?? false) return;
            var selectedItems = GetSelectedMainListItems();
            if (selectedItems.Count != 1) return;

            var item = selectedItems[0];
            string newname = Prompt.ShowDialog(this,
                UiText.T("prompt.rename.text", "Введите новое имя элемента:"),
                UiText.T("prompt.rename.title", "Переименовать элемент"),
                item.Name);
            if (!string.IsNullOrEmpty(newname))
            {
                RenameItem(item, newname);
            }
        }
        private void RenameItem(MainListItem item, string newname)
        {
            if (!EditMode) return;
            if (item?.IsGroupHeader == true) return;
            if (item.Name == newname) return;
            if (CurrentFolder?.IsSearchResults ?? false) return;
            if (!IsFilenameOk(newname)) return; //new name contains invalid char(s). don't do anything


            RpfFile file = item.Folder?.RpfFile;
            RpfEntry entry = item.GetRpfEntry();

            try
            {
                if (IsPhysicalRootRpfListItem(item, file, entry))
                {
                    RenamePhysicalRootRpfListItem(item, file, newname);
                    return;
                }

                if (file != null)
                {
                    //updates all items in the RPF with the new path - no actual file changes made here
                    RpfFile.RenameArchive(file, newname);
                }
                if (entry != null)
                {
                    if (!EnsureRpfValidEncryption()) return;

                    //renaming an entry in an RPF
                    RpfFile.RenameEntry(entry, newname);
                }
                else
                {
                    //renaming a filesystem item...
                    var dirinfo = new DirectoryInfo(item.FullPath);
                    var newpath = Path.Combine(dirinfo.Parent.FullName, newname);
                    if (item.FullPath.ToLowerInvariant() == newpath.ToLowerInvariant())
                    {
                        return;//filesystem tends to be case-insensitive... paths are the same
                    }
                    SuppressFolderWatcherForInternalFileOperation(dirinfo.Parent.FullName);
                    if ((item.Folder != null) && (item.Folder.RpfFile == null))
                    {
                        //renaming a filesystem folder...
                        Directory.Move(item.FullPath, newpath);
                    }
                    else
                    {
                        //renaming a filesystem file...
                        File.Move(item.FullPath, newpath);
                    }
                }

                if (item.Folder != null)
                {
                    RenameTreeFolder(item.Folder, newname);
                }

                RenameListItem(item, newname);

            }
            catch (Exception ex)
            {
                MessageBox.Show(string.Format(UiText.T("message.errorRenaming", "Ошибка переименования {0}: {1}"), item.Path, ex.Message), UiText.T("title.unableRenameItem", "Не удалось переименовать элемент"));
                return;
            }

        }

        private bool IsPhysicalRootRpfListItem(MainListItem item, RpfFile file, RpfEntry entry)
        {
            if ((item == null) || (file == null) || (entry != null)) return false;
            if (file.Parent != null) return false;

            var path = !string.IsNullOrWhiteSpace(item.FullPath) ? item.FullPath : file.FilePath;
            return !string.IsNullOrWhiteSpace(path)
                && path.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase)
                && File.Exists(path);
        }

        private void RenamePhysicalRootRpfListItem(MainListItem item, RpfFile file, string newname)
        {
            var oldPath = !string.IsNullOrWhiteSpace(item.FullPath) ? item.FullPath : file.FilePath;
            var parentPath = Path.GetDirectoryName(oldPath);
            if (string.IsNullOrWhiteSpace(parentPath))
            {
                throw new InvalidOperationException("Unable to resolve parent folder for " + oldPath);
            }

            var newPath = Path.Combine(parentPath, newname);
            if (string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            if (File.Exists(newPath))
            {
                throw new IOException("File already exists: " + newPath);
            }

            SuppressFolderWatcherForInternalFileOperation(parentPath);
            File.Move(oldPath, newPath);

            var treePath = BuildTreePathForRenamedPhysicalItem(item, newPath, newname);
            RpfFile.RenameArchive(file, newname, treePath, newPath);

            if (item.Folder != null)
            {
                item.Folder.Name = newname;
                item.Folder.Path = treePath;
                item.Folder.FullPath = newPath;
                item.Folder.ListItems = null;
                item.Folder.TreeNode?.Remove();
                item.Folder.TreeNode = null;

                var parent = item.Folder.Parent;
                if (parent?.TreeNode != null)
                {
                    parent.Children?.Sort((n1, n2) => n1.Name.CompareTo(n2.Name));
                    RebuildTreeNodeChildren(parent);
                    parent.TreeNode.Expand();
                }
            }

            RenameListItemForPhysicalPath(item, newname, newPath, treePath);
            CurrentFolder.ListItems = null;
            RefreshMainListView();
            SelectListItemByFullPath(newPath);
            UpdateStatus(string.Format(UiText.T("status.renamed", "Переименовано: {0} -> {1}."), Path.GetFileName(oldPath), newname));
        }

        private string BuildTreePathForRenamedPhysicalItem(MainListItem item, string newPath, string newname)
        {
            var parent = item?.Parent;
            if (parent == null) return newPath;

            if (parent.IsExtraFolder || Path.IsPathRooted(parent.Path ?? string.Empty))
            {
                return newPath;
            }

            return string.IsNullOrEmpty(parent.Path)
                ? newname.ToLowerInvariant()
                : parent.Path.TrimEnd('\\') + "\\" + newname.ToLowerInvariant();
        }

        private void RenameListItemForPhysicalPath(MainListItem item, string newname, string newPath, string treePath)
        {
            item.Name = newname;
            item.Path = treePath;
            item.FullPath = newPath;
            item.FileSizeText = "";
            item.Attributes = "";
            item.CacheDetails(this);
        }

        private void SelectListItemByFullPath(string fullPath)
        {
            if ((CurrentFiles == null) || string.IsNullOrWhiteSpace(fullPath)) return;

            for (var i = 0; i < CurrentFiles.Count; i++)
            {
                if (!string.Equals(CurrentFiles[i]?.FullPath, fullPath, StringComparison.OrdinalIgnoreCase)) continue;

                MainListView.SelectedIndices.Clear();
                MainListView.SelectedIndices.Add(i);
                MainListView.EnsureVisible(i);
                break;
            }
        }
        private void DeleteSelected()
        {
            if (!EditMode) return;
            if (CurrentFolder?.IsSearchResults ?? false) return;
            var delitems = GetSelectedMainListItems();
            if (delitems.Count <= 0) return;
            //if (MainListView.SelectedIndices.Count == 1) //is confirmation always really necessary?
            //{
            //    var item = CurrentFiles[MainListView.SelectedIndices[0]];
            //    if (MessageBox.Show("Are you sure you want to permantly delete " + item.Name + "?\nThis cannot be undone.", "Confirm delete", MessageBoxButtons.YesNo) != DialogResult.Yes)
            //    {
            //        return;
            //    }
            //}
            //else
            //{
            //    if (MessageBox.Show("Are you sure you want to permantly delete " + MainListView.SelectedIndices.Count.ToString() + " items?\nThis cannot be undone.", "Confirm delete", MessageBoxButtons.YesNo) != DialogResult.Yes)
            //    {
            //        return;
            //    }
            //}
            foreach (var f in delitems)
            {
                DeleteItem(f);
            }
        }
        private void DeleteItem(MainListItem item)
        {
            if (item?.IsGroupHeader == true) return;

            try
            {
                if (item.Folder?.RpfFile != null)
                {
                    //confirm deletion of RPF archives, just to be friendly.
                    if (MessageBox.Show(string.Format(UiText.T("message.confirmDeleteArchive", "Удалить этот архив?\n{0}"), item.Path), UiText.T("title.confirmDeleteArchive", "Подтверждение удаления архива"), MessageBoxButtons.YesNo) != DialogResult.Yes)
                    {
                        return;
                    }
                }

                var parent = item.Parent ?? CurrentFolder;
                if (parent?.RpfFolder != null)
                {
                    //delete an item in an RPF.
                    if (!EnsureRpfValidEncryption()) return;

                    RpfEntry entry = item.GetRpfEntry();

                    RpfFile.DeleteEntry(entry);
                }
                else
                {
                    //delete an item in the filesystem.
                    if ((item.Folder != null) && (item.Folder.RpfFile == null))
                    {
                        Directory.Delete(item.FullPath, true);
                    }
                    else if (!string.IsNullOrEmpty(item.FullPath) && File.Exists(item.FullPath))
                    {
                        File.Delete(item.FullPath);

                        parent?.RemoveFile(item.FullPath);
                    }
                }


                if (item.Folder != null)
                {
                    RemoveTreeFolder(item.Folder);
                }

                RemoveListItem(item);

            }
            catch (Exception ex)
            {
                var itemName = item?.Path ?? item?.Name ?? UiText.T("value.item", "элемент");
                MessageBox.Show(string.Format(UiText.T("message.errorDeleting", "Ошибка удаления {0}: {1}"), itemName, ex.Message), string.Format(UiText.T("title.unableDelete", "Не удалось удалить {0}"), item?.Name ?? UiText.T("value.item", "элемент")));
                return;
            }
        }
        private void DefragmentSelected()
        {
            if (!EditMode) return;
            if (CurrentFolder?.IsSearchResults ?? false) return;
            var selectedItems = GetSelectedMainListItems();
            if (selectedItems.Count != 1)
            {
                MessageBox.Show(UiText.T("message.defragOneItemOnly", "Дефрагментировать можно только один элемент за раз. Оставьте выбранным только один элемент."));
                return;
            }

            var item = selectedItems[0];
            var rpf = item.Folder?.RpfFile;
            if (rpf == null)
            {
                MessageBox.Show(UiText.T("message.defragRpfOnly", "Дефрагментировать можно только RPF-архивы!"));
                return;
            }

            Form form = new Form() {
                Width = 450,
                Height = 290,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                Text = UiText.T("title.defragmentArchive", "Дефрагментация RPF-архива - RPFExplorer by nightz"),
                StartPosition = FormStartPosition.CenterParent,
                MaximizeBox = false,
                MinimizeBox = false
            };
            Control addCtrl(Control c) { form.Controls.Add(c); return c; }
            Control addLabel(int y, string t)
            {
                return addCtrl(new Label() { Left = 30, Top = y, Width = 370, Height = 20, Text = t });
            }
            Control addCheckbox(int y, string t, bool defaultVal)
            {
                return addCtrl(new CheckBox() { Left = 33, Top = y, Width = 370, Height = 20, Text = t, Checked = defaultVal });
            }
            var rpfNameLabel = addLabel(20, string.Format(UiText.T("defrag.archive", "Архив: {0}"), rpf.Path));
            var curSizeLabel = addLabel(40, string.Empty);
            var newSizeLabel = addLabel(60, string.Empty);
            var redSizeLabel = addLabel(80, string.Empty);
            var statusLabel = addLabel(110, string.Empty);
            var recursiveCheckbox = addCheckbox(130, UiText.T("defrag.recursive", "Рекурсивно"), true) as CheckBox;
            var progressBar = addCtrl(new ProgressBar() { Left = 30, Top = 180, Width = 370, Height = 20, Minimum = 0, Maximum = 1000, MarqueeAnimationSpeed = 50 }) as ProgressBar;
            var beginButton = addCtrl(new Button() { Text = UiText.T("defrag.begin", "Начать"), Left = 30, Top = 210, Width = 120 }) as Button;
            var closeButton = addCtrl(new Button() { Text = UiText.T("defrag.close", "Закрыть"), Left = 320, Top = 210, Width = 80 }) as Button;
            var inProgress = false;
            void updateProgress(string s, float p)
            {
                form.Invoke(new Action(() => {
                    statusLabel.Text = s;
                    progressBar.Value = Math.Max(0, Math.Min((int)(p * 1000), 1000));//p in range 0..1
                }));
            }
            void updateSizeLabels(bool init)
            {
                var curSize = rpf.FileSize;
                var newSize = rpf.GetDefragmentedFileSize(recursiveCheckbox.Checked);
                var redSize = curSize - newSize;
                curSizeLabel.Text = string.Format(UiText.T("defrag.currentSize", "Текущий размер архива: {0}"), TextUtil.GetBytesReadable(curSize));
                newSizeLabel.Text = string.Format(UiText.T("defrag.newSize", "Размер после дефрагментации: {0}"), TextUtil.GetBytesReadable(newSize));
                redSizeLabel.Text = string.Format(UiText.T("defrag.sizeReduction", "Уменьшение размера: {0}"), TextUtil.GetBytesReadable(redSize));
                if (init) statusLabel.Text = (redSize <= 0) ? UiText.T("defrag.notRequired", "Дефрагментация не требуется.") : UiText.T("defrag.ready", "Готово к дефрагментации.");
            }
            void enableUi(bool enable)
            {
                form.Invoke(new Action(() => {
                    beginButton.Enabled = enable;
                    closeButton.Enabled = enable;
                }));
            }
            void defragment(bool recursive)
            {
                Task.Run(() => {
                    if (inProgress) return;
                    if (!EnsureRpfValidEncryption(rpf, recursive)) return;
                    inProgress = true;
                    enableUi(false);
                    RpfFile.Defragment(rpf, updateProgress, recursive);
                    updateProgress(UiText.T("defrag.complete", "Дефрагментация завершена."), 1.0f);
                    enableUi(true);
                    form.Invoke(new Action(() => { updateSizeLabels(false); }));
                    inProgress = false;
                });
            }
            updateSizeLabels(true);
            beginButton.Click += (sender, e) => { defragment(recursiveCheckbox.Checked); };
            closeButton.Click += (sender, e) => { form.Close(); };
            recursiveCheckbox.Click += (sender, e) => { updateSizeLabels(false); };
            form.FormClosing += (s, e) => { e.Cancel = inProgress; };
            form.ShowDialog(this);
            RefreshMainListView();
        }
        private void SelectAll()
        {
            MainListView.SelectAllItems();
            UpdateSelectionUI();
        }
        private void ShowInExplorer(string path)
        {
            try
            {
                Process.Start("explorer", "/select, \"" + path + "\"");
            }
            catch (Exception ex)
            {
                UpdateErrorLog(ex.ToString());
            }
        }
        private void OpenFileLocation()
        {
            var ind = -1;
            if (MainListView.SelectedIndices.Count == 1)
            {
                ind = MainListView.SelectedIndices[0];
            }
            if (ind < 0) return;
            if ((CurrentFiles != null) && (CurrentFiles.Count > ind))
            {
                var file = CurrentFiles[ind];
                var path = file.Path.Replace('/', '\\');
                var bsind = path.LastIndexOf('\\');
                if (bsind > 0)
                {
                    path = path.Substring(0, bsind);
                }
                Navigate(path);
                for (int i = 0; i < CurrentFiles?.Count; i++)
                {
                    if (CurrentFiles[i].Name == file.Name)
                    {
                        MainListView.BeginUpdate();
                        MainListView.SelectedIndices.Clear();
                        MainListView.SelectedIndices.Add(i);
                        MainListView.EnsureVisible(i);
                        MainListView.EndUpdate();
                        break;
                    }
                }
            }
        }
        private void OpenFolder()
        {
            var folderPath = SelectFolder();
            if (string.IsNullOrEmpty(folderPath))
            {
                LogDebug("OPEN", "Open Folder cancelled.");
                return;
            }
            folderPath = Path.GetFullPath(folderPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!Directory.Exists(folderPath))
            {
                LogDebug("OPEN", "Open Folder path does not exist: " + folderPath);
                return;
            }

            for (int i = ExtraRootFolders.Count - 1; i >= 0; i--)
            {
                var folder = ExtraRootFolders[i];
                var existingPath = string.IsNullOrEmpty(folder.FullPath) ? "" : Path.GetFullPath(folder.FullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!string.Equals(existingPath, folderPath, StringComparison.OrdinalIgnoreCase)) continue;

                if ((folder.TreeNode != null) && (folder.TreeNode.TreeView != null))
                {
                    LogDebug("OPEN", "Folder already opened, selecting existing node: " + folderPath);
                    MainTreeView.SelectedNode = folder.TreeNode;
                    folder.TreeNode.EnsureVisible();
                    return;
                }

                LogDebug("OPEN", "Removing stale opened-folder entry without visible tree node: " + folderPath);
                ExtraRootFolders.RemoveAt(i);
            }

            LogDebug("OPEN", "Opening external folder: " + folderPath);

            var root = CreateExtraRootFolder(folderPath);
            ExtraRootFolders.Add(root);

            Task.Run(() =>
            {
                RefreshMainTreeViewRoot(root, true);

                Invoke(new Action(() => 
                {
                    MainTreeView.SelectedNode = root.TreeNode;
                }));
            });
        }
        private void CloseFolder(MainTreeFolder folder)
        {
            if (folder == null) return;
            if (folder.IsExtraFolder == false) return;

            folder.TreeNode.Remove();
            ExtraRootFolders.Remove(folder);
        }
        private void Paste()
        {
            if (!EditMode) return;
            if (CopiedFiles.Count == 0) return;
            if (CurrentFolder?.IsSearchResults ?? false) return;

            if (!EnsureCurrentFolderEditable()) return;

            if (!EnsureRpfValidEncryption() && (CurrentFolder.RpfFolder != null)) return;

            foreach (var file in CopiedFiles)
            {
                if (file.Parent?.FullPath == CurrentFolder?.FullPath) continue; //don't try to paste into the same folder
                if ((file.Folder == null) || (file.Folder.RpfFile != null)) //it's a file (not a folder) [todo: copy/paste folders..]
                {
                    var data = GetFileDataCompressResources(file);
                    if (data != null)
                    {
                        var fname = file.Name;
                        if (CurrentFolder.RpfFolder != null)
                        {
                            var rpffldr = CurrentFolder.RpfFolder;
                            var entry = RpfFile.CreateFile(rpffldr, fname, data);

                            EnsureImportedRpf(entry, rpffldr); //make sure structure is created if an RPF was imported
                        }
                        else
                        {
                            var outfpath = Path.Combine(CurrentFolder.FullPath, fname);
                            File.WriteAllBytes(outfpath, data);
                            CurrentFolder.EnsureFile(outfpath);

                            //TODO: folders...
                        }

                    }
                }
            }


            RefreshMainListView();


        }


        private void SetView(View v)
        {

            MainListView.View = v;

            foreach (var item in ViewMenu.DropDownItems)
            {
                var menu = item as ToolStripMenuItem;
                if (menu != null)
                {
                    menu.Checked = false;
                }
            }

            switch (v)
            {
                case System.Windows.Forms.View.LargeIcon:
                    ViewLargeIconsMenu.Checked = true;
                    break;
                case System.Windows.Forms.View.SmallIcon:
                    ViewSmallIconsMenu.Checked = true;
                    break;
                case System.Windows.Forms.View.List:
                    ViewListMenu.Checked = true;
                    break;
                case System.Windows.Forms.View.Details:
                    ViewDetailsMenu.Checked = true;
                    break;
            }

        }





        private string GetDropFolder()
        {
            return Path.Combine(Path.GetTempPath(), "CodeWalkerDrop");
        }
        private string CreateDropFolder()
        {
            string drop = GetDropFolder();
            if (!Directory.Exists(drop))
            {
                Directory.CreateDirectory(drop);
            }
            string dir = Path.Combine(drop, Guid.NewGuid().ToString());
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            DropFolderCreated = true;
            return dir;
        }
        private void CleanupDropFolder()
        {
            if (DropFolderCreated == false) return;
            string drop = GetDropFolder();
            if (Directory.Exists(drop))
            {
                try
                {
                    Directory.Delete(drop, true); //so broken :[
                }
                catch { } //not much we can do here...
            }
        }



        protected override void WndProc(ref Message m)
        {
            //handle back/forward buttons globally for all the form
            if (m.Msg == 0x319) //WM_APPCOMMAND
            {
                var cmd = (m.LParam.ToInt64() >> 16) & 0xFFF;
                if (cmd == 1) GoBack(); //APPCOMMAND_BROWSER_BACKWARD
                if (cmd == 2) GoForward(); //APPCOMMAND_BROWSER_FORWARD
            }
            base.WndProc(ref m);
        }


        private void ExploreForm_Load(object sender, EventArgs e)
        {
            BeginInvoke(new Action(Init));
        }

        private void ExploreForm_FormClosed(object sender, FormClosedEventArgs e)
        {
            StopFolderWatcher();
            CleanupDropFolder();
            SaveSettings();
        }

        private void MainTreeView_AfterSelect(object sender, TreeViewEventArgs e)
        {
            SuspendExplorerNavigationRedraw();
            try
            {
                var prev = CurrentFolder;
                var selectedFolder = e.Node?.Tag as MainTreeFolder;
                if (!EnsureRpfFolderScannedBeforeOpen(selectedFolder, prev)) return;
                EnsureFileSystemFolderScannedBeforeOpen(selectedFolder);

                CurrentFolder = selectedFolder;
                LocationTextBox.Text = CurrentFolder?.Path ?? "";
                UpdateBreadcrumbs();
                UpdateDetailsPanel(null);
                UpdateFolderWatcher();
                if (!string.IsNullOrEmpty(CurrentFolder?.SearchTerm))
                {
                    SearchTextBox.Text = CurrentFolder.SearchTerm;
                }
                SyncHeaderState();
                RefreshOpenedPhysicalFolder(CurrentFolder);
                RefreshMainListView();
                NavigateComplete(prev);
            }
            finally
            {
                ResumeExplorerNavigationRedraw(true);
            }
        }

        private bool ShouldAutoRefreshFolder(MainTreeFolder folder)
        {
            if (folder == null) return false;
            if (folder.IsSearchResults) return false;
            if (folder.RpfFile != null || folder.RpfFolder != null) return false;
            if (string.IsNullOrWhiteSpace(folder.FullPath)) return false;
            return Directory.Exists(folder.FullPath);
        }

        private void EnsureFileSystemFolderScannedBeforeOpen(MainTreeFolder folder)
        {
            if (folder == null) return;
            if (folder.IsFileSystemScanned) return;
            if (folder.RpfFile != null || folder.RpfFolder != null) return;
            if (string.IsNullOrEmpty(folder.FullPath) || !Directory.Exists(folder.FullPath)) return;

            LogDebug("SCAN", "Lazy filesystem folder scan: " + folder.FullPath);
            UpdateStatus(string.Format(UiText.T("status.scanningFolder", "Сканирование папки: {0}..."), folder.Name));
            var root = folder;
            while (root?.Parent != null)
            {
                root = root.Parent;
            }
            var extra = root?.IsExtraFolder == true;
            ScanFileSystemFolderOneLevel(folder, AllRpfs ?? new List<RpfFile>(), extra, root?.FullPath ?? folder.FullPath);
            folder.IsFileSystemScanned = true;
            folder.ListItems = null;

            if (folder.TreeNode != null)
            {
                folder.TreeNode.Nodes.Clear();
                if (folder.Children != null)
                {
                    folder.Children.Sort((n1, n2) => n1.Name.CompareTo(n2.Name));
                    foreach (var child in folder.Children)
                    {
                        var childNode = AddMainTreeViewNodeShallow(child, folder.TreeNode);
                        AddLazyTreePlaceholderIfNeeded(childNode, child);
                    }
                }
            }
        }

        private void RefreshOpenedPhysicalFolder(MainTreeFolder folder)
        {
            if (!ShouldAutoRefreshFolder(folder)) return;

            LogDebug("SCAN", "Auto refresh physical folder: " + folder.FullPath);
            var root = folder;
            while (root?.Parent != null)
            {
                root = root.Parent;
            }

            var extra = root?.IsExtraFolder == true;
            ScanFileSystemFolderOneLevel(folder, AllRpfs ?? new List<RpfFile>(), extra, root?.FullPath ?? folder.FullPath);
            folder.IsFileSystemScanned = true;
            RebuildTreeNodeChildren(folder);
        }

        private void RebuildTreeNodeChildren(MainTreeFolder folder)
        {
            if (folder?.TreeNode == null) return;

            SuspendExplorerNavigationRedraw();
            try
            {
                folder.TreeNode.Nodes.Clear();
                if (folder.Children == null) return;

                folder.Children.Sort((n1, n2) => n1.Name.CompareTo(n2.Name));
                foreach (var child in folder.Children)
                {
                    var childNode = AddMainTreeViewNodeShallow(child, folder.TreeNode);
                    AddLazyTreePlaceholderIfNeeded(childNode, child);
                }
            }
            finally
            {
                ResumeExplorerNavigationRedraw(true);
            }
        }

        private void ScanFileSystemFolderOneLevel(MainTreeFolder folder)
        {
            ScanFileSystemFolderOneLevel(folder, new List<RpfFile>(), true, folder?.FullPath);
        }

        private void ScanFileSystemFolderOneLevel(MainTreeFolder folder, List<RpfFile> allRpfs, bool extra, string rootFullPath)
        {
            if (folder == null) return;
            folder.Children = null;
            folder.Files = null;
            folder.ListItems = null;

            var pendingRpfs = new List<Tuple<string, string, MainTreeFolder, RpfFile>>();
            foreach (var path in EnumerateFileSystemEntriesSafe(folder.FullPath))
            {
                var isFile = File.Exists(path);
                var name = System.IO.Path.GetFileName(path);
                if (isFile)
                {
                    if (path.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))
                    {
                        var treePath = GetTreePathForPhysicalEntry(path, rootFullPath, extra);
                        var rpf = new RpfFile(path, treePath);
                        pendingRpfs.Add(Tuple.Create(path, treePath, (MainTreeFolder)null, rpf));
                    }
                    else
                    {
                        folder.AddFile(path);
                    }
                }
                else if (Directory.Exists(path))
                {
                    var treePath = GetTreePathForPhysicalEntry(path, rootFullPath, extra);
                    var child = CreateRootDirTreeFolder(name, treePath, path);
                    folder.AddChild(child);
                }
            }

            ScanAndAttachPendingRpfs(folder, allRpfs ?? new List<RpfFile>(), pendingRpfs, extra);
            SortFolderEntries(folder);
            folder.IsFileSystemScanned = true;
        }

        private void SortFolderEntries(MainTreeFolder folder)
        {
            folder?.Children?.Sort((n1, n2) => string.Compare(n1?.Name, n2?.Name, StringComparison.InvariantCultureIgnoreCase));
            folder?.Files?.Sort(StringComparer.InvariantCultureIgnoreCase);
        }


        private bool EnsureRpfFolderScannedBeforeOpen(MainTreeFolder folder, MainTreeFolder previousFolder)
        {
            if (folder == null) return true;

            var rpf = folder.RpfFile;
            if (rpf != null)
            {
                if ((rpf.Root == null) || (rpf.LastException != null))
                {
                    LogDebug("RPF", "Ensure scan before open: " + rpf.Name + " | path=" + rpf.Path + " | full=" + rpf.FilePath + " | parent=" + (rpf.Parent?.Name ?? "<root>"));
            UpdateStatus(string.Format(UiText.T("status.openingRpf", "Открытие RPF: {0}..."), rpf.Name));
                    if (rpf.EnsureMetadataScanned(UpdateStatus, UpdateErrorLog))
                    {
                        folder.RpfFolder = rpf.Root;
                        folder.Children = null;
                        folder.ListItems = null;
                        folder.TreeNode?.Nodes.Clear();
                        RecurseMainTreeViewRPF(folder, new List<RpfFile>());
                        if (folder.TreeNode != null)
                        {
                            folder.TreeNode.Nodes.Clear();
                            if (folder.Children != null)
                            {
                                folder.Children.Sort((n1, n2) => n1.Name.CompareTo(n2.Name));
                                foreach (var child in folder.Children)
                                {
                                    RecurseAddMainTreeViewNodes(child, folder.TreeNode);
                                }
                            }
                            folder.TreeNode.Expand();
                        }
                        LogDebug("RPF", "Metadata loaded: " + rpf.Name + " | children=" + (folder.Children?.Count ?? 0) + " | files=" + (folder.RpfFolder?.Files?.Count ?? 0));
            UpdateStatus(string.Format(UiText.T("status.rpfOpened", "RPF открыт: {0}"), rpf.Name));
                    }
                    else
                    {
                        LogDebug("RPF", "Scan failed: " + rpf.Name + " | error=" + (rpf.LastError ?? "<null>"));
            UpdateStatus(string.Format(UiText.T("status.unableOpenRpfScanFailed", "Не удалось открыть RPF: сканирование {0} завершилось ошибкой"), rpf.Name));
                        if ((previousFolder?.TreeNode != null) && (MainTreeView.SelectedNode != previousFolder.TreeNode))
                        {
                            MainTreeView.SelectedNode = previousFolder.TreeNode;
                        }
                        return false;
                    }
                }
            }

            if (EnsureVisibleChildRpfNodes(folder))
            {
                folder.ListItems = null;
                if (folder.TreeNode != null)
                {
                    folder.TreeNode.Nodes.Clear();
                    if (folder.Children != null)
                    {
                        folder.Children.Sort((n1, n2) => n1.Name.CompareTo(n2.Name));
                        foreach (var child in folder.Children)
                        {
                            RecurseAddMainTreeViewNodes(child, folder.TreeNode);
                        }
                    }
                    folder.TreeNode.Expand();
                }
            }
            return true;
        }

        private bool EnsureVisibleChildRpfNodes(MainTreeFolder folder)
        {
            var rpfFolder = folder?.RpfFolder;
            var ownerRpf = folder?.GetCurrentRpfFile();
            if ((rpfFolder?.Files == null) || (ownerRpf == null)) return false;

            var changed = false;
            foreach (var entry in rpfFolder.Files)
            {
                var binaryEntry = entry as RpfBinaryFileEntry;
                if ((binaryEntry == null) || !(binaryEntry.NameLower?.EndsWith(".rpf") ?? false)) continue;

                var childRpf = ownerRpf.FindChildArchive(binaryEntry);
                if (childRpf == null)
                {
                    childRpf = new RpfFile(binaryEntry.Name, binaryEntry.Path, binaryEntry.GetFileSize())
                    {
                        Parent = ownerRpf,
                        ParentFileEntry = binaryEntry
                    };
                    if (ownerRpf.Children == null) ownerRpf.Children = new List<RpfFile>();
                    ownerRpf.Children.Add(childRpf);
                }

                var existingChild = folder.Children?.FirstOrDefault(child =>
                    child?.RpfFile != null &&
                    (string.Equals(child.RpfFile.Path, childRpf.Path, StringComparison.InvariantCultureIgnoreCase) ||
                     string.Equals(child.Name, childRpf.Name, StringComparison.InvariantCultureIgnoreCase)));
                if (existingChild != null) continue;

                var childFullPath = string.IsNullOrEmpty(folder.FullPath)
                    ? binaryEntry.Name
                    : folder.FullPath.TrimEnd('\\') + "\\" + binaryEntry.Name;
                var childNode = CreateRpfTreeFolder(childRpf, childRpf.Path, childFullPath);
                folder.AddChild(childNode);
                changed = true;
            }

            return changed;
        }

        private void MainTreeView_MouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right)
            {

                // Point where the mouse is clicked.
                Point p = new Point(e.X, e.Y);

                // Get the node that the user has clicked.
                TreeNode node = MainTreeView.GetNodeAt(p);
                if (node != null)
                {

                    // Select the node the user has clicked.
                    // The node appears selected until the menu is displayed on the screen.
                    //var oldNode = MainTreeView.SelectedNode;
                    MainTreeView.SelectedNode = node;

                    ShowTreeContextMenu(node, p);

                    // Highlight the selected node.
                    //MainTreeView.SelectedNode = oldNode;
                }
            }
        }

        private void MainListView_RetrieveVirtualItem(object sender, RetrieveVirtualItemEventArgs e)
        {
            if (MainListRetrieveLogRemaining > 0)
            {
                MainListRetrieveLogRemaining--;
                LogDebug("LISTPAINT", "Retrieve index=" + e.ItemIndex.ToString() + " current=" + (CurrentFiles?.Count ?? 0).ToString());
            }

            e.Item = CreateMainListViewItem(e.ItemIndex);
        }

        private ListViewItem CreateMainListViewItem(int itemIndex)
        {
            var lvi = new ListViewItem();
            if ((CurrentFiles == null) || (itemIndex < 0) || (itemIndex >= CurrentFiles.Count)) return lvi;

            var file = CurrentFiles[itemIndex];
            if (file == null) return lvi;

            if (!file.IsGroupHeader && (file.FileType == null))
            {
                file.CacheDetails(this);
            }

            lvi.Tag = file;
            lvi.Text = file.Name;
            lvi.ToolTipText = file.Path;
            lvi.ImageIndex = file.ImageIndex;
            if (file.IsGroupHeader)
            {
                lvi.SubItems.Add(string.Empty);
                lvi.SubItems.Add(string.Empty);
                lvi.SubItems.Add(string.Empty);
                lvi.SubItems.Add(string.Empty);
            }
            else
            {
                lvi.SubItems.Add(file.FileTypeText); //type column
                lvi.SubItems.Add(file.FileSizeText); //size column
                lvi.SubItems.Add(file.Attributes); //attributes column
                lvi.SubItems.Add(file.Path); //path column
            }

            return lvi;
        }

        private void MainListView_SearchForVirtualItem(object sender, SearchForVirtualItemEventArgs e)
        {
            if (CurrentFiles == null) return;
            var term = e.Text;
            if (string.IsNullOrEmpty(term)) return;
            var terml = term.ToLowerInvariant();
            var start = e.StartIndex;
            var isprefix = true;// e.IsPrefixSearch;
            var direction = e.Direction;
            var up = (direction == SearchDirectionHint.Up) || (direction == SearchDirectionHint.Left);
            var icnt = CurrentFiles.Count;
            var incr = up ? -1 : 1;
            var i = start;
            while ((i >= 0) && (i < icnt))
            {
                if (CurrentFiles[i]?.IsGroupHeader == true)
                {
                    i += incr;
                    continue;
                }

                var name = CurrentFiles[i]?.Name;
                if (string.IsNullOrEmpty(name) == false)
                {
                    if (isprefix)
                    {
                        if (name.StartsWith(terml, StringComparison.InvariantCultureIgnoreCase))
                        {
                            e.Index = i;
                            return;
                        }
                    }
                    else
                    {
                        if (name.ToLowerInvariant().Contains(terml))//they fixed this in .net8
                        {
                            e.Index = i;
                            return;
                        }
                    }
                }
                i += incr;
            }
        }

        private void MainListView_ColumnClick(object sender, ColumnClickEventArgs e)
        {
            var newdir = SortDirection;
            var idx = e.Column;
            if (idx == SortColumnIndex)
            {
                switch (SortDirection)
                {
                    case SortOrder.None: newdir = SortOrder.Ascending; break;
                    case SortOrder.Ascending: newdir = SortOrder.Descending; break;
                    case SortOrder.Descending: newdir = SortOrder.Ascending; break;
                }
            }

            SortMainListView(idx, newdir);
        }

        private void MainListView_MouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right)
            {
                MainListItem item = null;
                var hit = MainListView.HitTest(e.Location);
                if (hit.Item != null)
                {
                    item = hit.Item.Tag as MainListItem;
                    if (item?.IsGroupHeader == true)
                    {
                        item = null;
                        MainListView.SelectedIndices.Clear();
                    }
                    else
                    {
                        hit.Item.Selected = item != null;
                        hit.Item.Focused = item != null;
                    }
                }
                ShowListContextMenu(item);
            }

            UpdateSelectionUI(); //need to use this instead of SelectedIndexChanged because of shift-click bug :/
        }

        private void MainListView_KeyDown(object sender, KeyEventArgs e)
        {
            var ctrl = (e.Control && !e.Shift);
            var ctrlshft = (e.Control && e.Shift);
            var shft = (e.Shift && !e.Control);

            switch (e.KeyCode)
            {
                case Keys.P:
                    if (ctrl) ViewSelected();
                    break;
                case Keys.H:
                    if (ctrl) ViewSelectedHex();
                    break;
                case Keys.S:
                    if (ctrl) ExportXml();
                    break;
                case Keys.E:
                    if (ctrlshft) ExtractAll();
                    else if (ctrl) ExtractRaw();
                    break;
                case Keys.Insert:
                    if (shft) ImportXmlDialog();
                    else if (!ctrl) ImportRaw();
                    break;
                case Keys.C:
                    if (ctrlshft) CopyPath();
                    else if (ctrl) CopySelected();
                    break;
                case Keys.V:
                    if (ctrl) Paste();
                    break;
                case Keys.F2:
                    RenameSelected();
                    break;
                case Keys.Delete:
                    DeleteSelected();
                    break;
                case Keys.A:
                    if (ctrl) SelectAll();
                    break;
            }
        }

        private void MainListView_KeyUp(object sender, KeyEventArgs e)
        {
            if (e.Control || (e.KeyCode == Keys.ControlKey)) return;
            UpdateSelectionUI(); //need to use this instead of SelectedIndexChanged because of shift-click bug :/
        }

        private void MainListView_ItemActivate(object sender, EventArgs e)
        {
            if (MainListView.SelectedIndices.Count == 1)
            {
                var idx = MainListView.SelectedIndices[0];
                if ((idx >= 0) && (idx < CurrentFiles.Count))
                {
                    var file = CurrentFiles[idx];
                    if (file.IsGroupHeader) return;
                    if (file.Folder != null)
                    {
                        Navigate(file.Folder);
                    }
                    else if (IsRpfListFile(file))
                    {
                        OpenRpfListFileAsFolder(file);
                    }
                    else
                    {
                        //a file was activated. open it... (or, perform "default action"?)
                        View(file);
                    }
                }
            }
            else
            {
                //how to activate multiple items? open files?
            }
        }

        private bool IsRpfListFile(MainListItem item)
        {
            return item?.File != null && item.Name.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase);
        }


        private void OpenRpfListFileAsFolder(MainListItem item)
        {
            var entry = item?.File as RpfBinaryFileEntry;
            var parentRpf = item?.File?.File;
            if ((entry == null) || (parentRpf == null))
            {
            UpdateStatus(string.Format(UiText.T("status.unableOpenRpfMissingParent", "Не удалось открыть RPF: отсутствует родительский архив для {0}"), item?.Name ?? UiText.T("value.unknown", "<неизвестно>")));
                return;
            }

            var childRpf = parentRpf.FindChildArchive(entry);
            if (childRpf == null)
            {
                childRpf = new RpfFile(entry.Name, entry.Path, entry.GetFileSize())
                {
                    Parent = parentRpf,
                    ParentFileEntry = entry
                };
                if (parentRpf.Children == null) parentRpf.Children = new List<RpfFile>();
                parentRpf.Children.Add(childRpf);
                LogDebug("RPF", "Created missing child RPF node from list item: " + childRpf.Path);
            }

            var folder = CurrentFolder?.FindChild(childRpf.Name);
            if (folder == null)
            {
                folder = CreateRpfTreeFolder(childRpf, childRpf.Path, item.FullPath);
                CurrentFolder?.AddChild(folder);
                CurrentFolder.ListItems = null;

                if (CurrentFolder?.TreeNode != null)
                {
                    RecurseAddMainTreeViewNodes(folder, CurrentFolder.TreeNode);
                    CurrentFolder.TreeNode.Expand();
                }
            }

            if (!EnsureRpfFolderScannedBeforeOpen(folder, CurrentFolder)) return;
            Navigate(folder);
        }

        private void MainListView_AfterLabelEdit(object sender, LabelEditEventArgs e)
        {
            if ((CurrentFiles != null) && (CurrentFiles.Count > e.Item) && (!string.IsNullOrEmpty(e.Label)))
            {
                var item = CurrentFiles[e.Item];
                if (item?.IsGroupHeader == true) return;
                RenameItem(item, e.Label);
            }
        }

        private void MainListView_ItemDrag(object sender, ItemDragEventArgs e)
        {
            var selectedItems = GetSelectedMainListItems();
            if (selectedItems.Count <= 0) return;

            var dir = CreateDropFolder();
            var filenames = new List<string>();
            var errors = new List<string>();

            Cursor = Cursors.WaitCursor;

            var writeFile = new Action<MainListItem, string, bool>((file, outdir, addfilename) => 
            {
                try
                {
                    var data = GetFileDataCompressResources(file);
                    if ((data == null) || (data.Length == 0))
                    {
                        errors.Add(file.Name + " could not be extracted for drag-drop.");
                        return;
                    }

                    var filename = Path.Combine(outdir, file.Name);
                    File.WriteAllBytes(filename, data);
                    if (addfilename)
                    {
                        filenames.Add(filename);
                    }
                }
                catch (Exception ex)
                {
                    errors.Add(ex.ToString());
                }
            });

            for (int i = 0; i < selectedItems.Count; i++)
            {
                var file = selectedItems[i];
                if ((file.Folder == null) || (file.Folder.RpfFile != null))
                {
                    //item is a file (or RPF archive).
                    writeFile(file, dir, true);
                }
                else
                {
                    //item is a folder.
                    var parentpath = file.Parent.Path;
                    var folderstack = new Stack<MainTreeFolder>();
                    folderstack.Push(file.Folder);
                    while (folderstack.Count > 0)
                    {
                        var folder = folderstack.Pop();
                        var folderitems = folder.GetListItems();
                        var relpath = folder.Path.Replace(parentpath, "");
                        var abspath = dir + relpath;
                        if (!Directory.Exists(abspath))
                        {
                            Directory.CreateDirectory(abspath); //create the temp directory...
                        }
                        foreach (var item in folderitems)
                        {
                            if ((item.Folder == null) || (item.Folder.RpfFile != null))
                            {
                                writeFile(item, abspath, false);
                            }
                            else
                            {
                                folderstack.Push(item.Folder);
                            }
                        }
                    }
                    filenames.Add(dir + "\\" + file.Name);
                }
            }

            Cursor = Cursors.Default;

            if (filenames.Count > 0)
            {
                DataObject dataobj = new DataObject(DataFormats.FileDrop, filenames.ToArray());
                DoDragDrop(dataobj, DragDropEffects.Copy);
            }
            else
            {
                if (errors.Count > 0)
                {
                    MessageBox.Show(UiText.T("message.dragErrors", "Ошибки при перетаскивании:\n") + string.Join("\n", errors.ToArray()));
                }
            }

        }

        private void MainListView_DragEnter(object sender, DragEventArgs e)
        {
            if (!EditMode) return;
            if (CurrentFolder?.IsSearchResults ?? false) return;
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if ((files != null) && (files.Length > 0))
                {
                    if (!files[0].StartsWith(GetDropFolder(), StringComparison.InvariantCultureIgnoreCase)) //don't dry to drop on ourselves...
                    {
                        e.Effect = DragDropEffects.Copy;
                    }
                }
            }
        }

        private void MainListView_DragDrop(object sender, DragEventArgs e)
        {
            if (!EditMode) return;
            if (CurrentFolder?.IsSearchResults ?? false) return;
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if ((files == null) || (files.Length <= 0)) return;
                if (files[0].StartsWith(GetDropFolder(), StringComparison.InvariantCultureIgnoreCase)) return; //don't dry to drop on ourselves...

                if (!EnsureRpfValidEncryption() && (CurrentFolder.RpfFolder != null)) return;

                var filelist = new List<string>();
                var dirdict = new Dictionary<string, RpfDirectoryEntry>();
                ImportFolderStructure(files, filelist, dirdict);
                files = filelist.ToArray();//this will have any directories removed

                //Import as raw regardless of file type while pressing shift
                if ((e.KeyState & 4) == 4)
                {
                    ImportRaw(files, false, dirdict);
                    return;
                }

                var xml = files.Where(x => x.EndsWith(".xml") && (x.IndexOf('.') != x.LastIndexOf('.')));
                var raw = files.Except(xml);

                if (raw.Count() > 0) ImportRaw(raw.ToArray(), false, dirdict);
                if (xml.Count() > 0) ImportXml(xml.ToArray(), false, dirdict);
            }
        }

        private void BackButton_ButtonClick(object sender, EventArgs e)
        {
            GoBack();
        }

        private void BackListButton_Click(object sender, EventArgs e)
        {
            var step = (sender as ToolStripItem)?.Tag as string;
            if (string.IsNullOrWhiteSpace(step)) return;
            GoBack(step);
        }

        private void ForwardButton_ButtonClick(object sender, EventArgs e)
        {
            GoForward();
        }

        private void ForwardListButton_Click(object sender, EventArgs e)
        {
            var step = (sender as ToolStripItem)?.Tag as string;
            if (string.IsNullOrWhiteSpace(step)) return;
            GoForward(step);
        }

        private void UpButton_ButtonClick(object sender, EventArgs e)
        {
            GoUp();
        }

        private void UpListButton_Click(object sender, EventArgs e)
        {
            var step = (sender as ToolStripItem)?.Tag as MainTreeFolder;
            if (step == null) return;
            GoUp(step);
        }

        private void LocationTextBox_KeyPress(object sender, KeyPressEventArgs e)
        {
            if (e.KeyChar == 13)
            {
                Navigate(LocationTextBox.Text);
                e.Handled = true;
            }
        }

        private void LocationTextBox_Enter(object sender, EventArgs e)
        {
            BeginInvoke(new Action(() => LocationTextBox.SelectAll()));
        }

        private void GoButton_Click(object sender, EventArgs e)
        {
            Navigate(LocationTextBox.Text);
        }

        private void RefreshButton_Click(object sender, EventArgs e)
        {
            Task.Run(() =>
            {
                RefreshMainTreeView();

            UpdateStatus(UiText.T("status.scanComplete", "Сканирование завершено."));
            });
        }

        private void EditModeButton_Click(object sender, EventArgs e)
        {
            EnableEditMode(!EditMode);
        }

        private void SearchTextBox_KeyPress(object sender, KeyPressEventArgs e)
        {
            if (e.KeyChar == 13)
            {
                SearchButton_ButtonClick(sender, e);
                e.Handled = true;
            }
        }

        private void SearchTextBox_TextChanged(object sender, EventArgs e)
        {
            // Search runs explicitly on Enter/button click. Keep text changes passive.
        }

        private void SearchTextBox_Enter(object sender, EventArgs e)
        {
            BeginInvoke(new Action(() => SearchTextBox.SelectAll()));
        }

        private void SearchButton_ButtonClick(object sender, EventArgs e)
        {
            if (SearchGlobalButton.Checked)
            {
                Search(SearchTextBox.Text, ExplorerSearchScope.AllArchives);
            }
            else
            {
                Search(SearchTextBox.Text, ExplorerSearchScope.CurrentFolder);
            }
        }

        private void SearchGlobalButton_Click(object sender, EventArgs e)
        {
            ActiveSearchScope = ExplorerSearchScope.AllArchives;
            ApplySearchScopeUi(ActiveSearchScope);
            Search(SearchTextBox.Text, ActiveSearchScope);
        }

        private void SearchFilterButton_Click(object sender, EventArgs e)
        {
            ActiveSearchScope = ExplorerSearchScope.CurrentFolder;
            ApplySearchScopeUi(ActiveSearchScope);
            Search(SearchTextBox.Text, ActiveSearchScope);
        }

        private void TreeContextRefreshFolderMenu_Click(object sender, EventArgs e)
        {
            var folder = TreeContextFolder ?? MainTreeView.SelectedNode?.Tag as MainTreeFolder;
            if (folder == null) return;

            RefreshTreeFolderLocal(folder);
        }

        private void RefreshTreeFolderLocal(MainTreeFolder folder)
        {
            var currentPath = CurrentFolder?.Path;
            var folderPath = NormalizeFavoritePath(folder?.FullPath);
            UpdateStatus(string.Format(UiText.T("status.refreshingFolder", "Обновление папки: {0}..."), folder.Name));

            Task.Run(() =>
            {
                try
                {
                    MainTreeFolder snapshot;
                    MainTreeFolder applyTarget = folder;
                    if (folder.RpfFile != null)
                    {
                        snapshot = BuildLocalRpfFolderSnapshot(folder);
                    }
                    else if (folder.RpfFolder == null)
                    {
                        snapshot = BuildLocalPhysicalFolderSnapshot(folder);
                    }
                    else
                    {
                        applyTarget = FindRootRpfTreeFolder(folder) ?? folder;
                        snapshot = BuildInternalRpfFolderSnapshot(folder);
                    }

                    BeginInvoke(new Action(() =>
                    {
                        ApplyLocalFolderSnapshot(applyTarget, snapshot, currentPath);
                        UpdateStatus(string.Format(UiText.T("status.folderRefreshComplete", "Обновление папки завершено: {0}"), folder.Name));
                    }));
                }
                catch (Exception ex)
                {
                    if (!string.IsNullOrWhiteSpace(folderPath) && string.Equals(SuppressNextAutoRefreshPath, folderPath, StringComparison.OrdinalIgnoreCase))
                    {
                        SuppressNextAutoRefreshPath = null;
                    }
                    UpdateStatus(string.Format(UiText.T("status.folderRefreshFailed", "Не удалось обновить папку: {0}"), ex.Message));
                }
            });
        }

        private MainTreeFolder BuildLocalPhysicalFolderSnapshot(MainTreeFolder source)
        {
            var snapshot = CreateRootDirTreeFolder(source.Name, source.Path, source.FullPath);
            snapshot.IsExtraFolder = source.IsExtraFolder;
            BuildLocalPhysicalFolderChildren(snapshot, source.FullPath.TrimEnd('\\'), source.Path?.TrimEnd('\\') ?? string.Empty);
            return snapshot;
        }

        private void BuildLocalPhysicalFolderChildren(MainTreeFolder parent, string baseFullPath, string baseTreePath)
        {
            if (!Directory.Exists(parent.FullPath)) return;

            foreach (var directory in Directory.GetDirectories(parent.FullPath))
            {
                var name = Path.GetFileName(directory);
                var child = CreateRootDirTreeFolder(name, directory, directory);
                parent.AddChild(child);
                BuildLocalPhysicalFolderChildren(child, baseFullPath, baseTreePath);
            }

            foreach (var file in Directory.GetFiles(parent.FullPath))
            {
                if (file.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))
                {
                    var rpf = new RpfFile(file, file);
                    var rpfNode = CreateRpfTreeFolder(rpf, file, file);
                    if (rpf.EnsureScanned(UpdateStatus, UpdateErrorLog))
                    {
                        rpfNode.RpfFolder = rpf.Root;
                        RecurseMainTreeViewRPF(rpfNode, new List<RpfFile>(), BuildArchiveDisplayRootPath(file, true, baseFullPath));
                    }
                    parent.AddChild(rpfNode);
                }
                else
                {
                    parent.AddFile(file);
                }
            }

            parent.IsFileSystemScanned = true;
        }

        private MainTreeFolder FindRootRpfTreeFolder(MainTreeFolder source)
        {
            var root = source;
            while ((root?.Parent != null) && (root.RpfFile == null))
            {
                root = root.Parent;
            }
            return root?.RpfFile != null ? root : null;
        }

        private MainTreeFolder BuildInternalRpfFolderSnapshot(MainTreeFolder source)
        {
            var root = FindRootRpfTreeFolder(source);

            if (root?.RpfFile == null)
            {
                throw new InvalidOperationException("Unable to find parent RPF for folder " + source.Name);
            }

            if (!root.RpfFile.EnsureScanned(UpdateStatus, UpdateErrorLog))
            {
                throw new InvalidOperationException(root.RpfFile.LastError ?? UiText.T("error.rpfScanFailed", "Сканирование RPF завершилось ошибкой."));
            }

            var snapshot = CreateRpfTreeFolder(root.RpfFile, root.Path, root.FullPath);
            snapshot.RpfFolder = root.RpfFile.Root;
            RecurseMainTreeViewRPF(snapshot, new List<RpfFile>());
            return snapshot;
        }

        private MainTreeFolder BuildLocalRpfFolderSnapshot(MainTreeFolder source)
        {
            var rpf = new RpfFile(source.FullPath, source.Path);
            rpf.ScanStructure(UpdateStatus, UpdateErrorLog);
            if (rpf.LastException != null) throw rpf.LastException;

            var snapshot = CreateRpfTreeFolder(rpf, source.Path, source.FullPath);
            RecurseMainTreeViewRPF(snapshot, new List<RpfFile>());
            return snapshot;
        }

        private void ApplyLocalFolderSnapshot(MainTreeFolder target, MainTreeFolder snapshot, string currentPath)
        {
            target.RpfFile = snapshot.RpfFile;
            target.RpfFolder = snapshot.RpfFolder;
            target.Files = snapshot.Files;
            target.Children = snapshot.Children;
            target.ListItems = null;

            if (target.Children != null)
            {
                foreach (var child in target.Children)
                {
                    child.Parent = target;
                }
            }

            var treeNode = target.TreeNode;
            if (treeNode != null)
            {
                treeNode.Nodes.Clear();
                if (target.Children != null)
                {
                    target.Children.Sort((n1, n2) => n1.Name.CompareTo(n2.Name));
                    foreach (var child in target.Children)
                    {
                        RecurseAddMainTreeViewNodes(child, treeNode);
                    }
                }
                treeNode.Expand();
                MainTreeView.SelectedNode = treeNode;
            }

            var refreshedCurrent = string.IsNullOrEmpty(currentPath) ? target : FindFolderByPath(target, currentPath);
            if (refreshedCurrent != null)
            {
                CurrentFolder = null;
                Navigate(refreshedCurrent);
            }
            else if (CurrentFolder == target)
            {
                RefreshMainListView();
            }
        }

        private MainTreeFolder FindFolderByPath(MainTreeFolder root, string path)
        {
            if (root == null) return null;
            if (string.Equals(root.Path, path, StringComparison.InvariantCultureIgnoreCase)) return root;
            if (root.Children == null) return null;

            foreach (var child in root.Children)
            {
                var result = FindFolderByPath(child, path);
                if (result != null) return result;
            }
            return null;
        }

        private void TreeContextCopyNameMenu_Click(object sender, EventArgs e)
        {
            CopyName(TreeContextFolder ?? MainTreeView.SelectedNode?.Tag as MainTreeFolder);
        }

        private void TreeContextCopyPathMenu_Click(object sender, EventArgs e)
        {
            var f = MainTreeView.SelectedNode?.Tag as MainTreeFolder;
            if (f != null)
            {
                CopyPath(f.FullPath);
            }
        }

        private void TreeContextWinExplorerMenu_Click(object sender, EventArgs e)
        {
            var folder = MainTreeView.SelectedNode?.Tag as MainTreeFolder;
            var path = folder?.FullPath ?? GTAFolder.GetCurrentGTAFolderWithTrailingSlash();
            ShowInExplorer(path);
        }

        private void TreeContextExpandMenu_Click(object sender, EventArgs e)
        {
            if (MainTreeView.SelectedNode != null)
            {
                MainTreeView.SelectedNode.Expand();
            }
        }

        private void TreeContextCollapseMenu_Click(object sender, EventArgs e)
        {
            if (MainTreeView.SelectedNode != null)
            {
                MainTreeView.SelectedNode.Collapse();
            }
        }

        private void TreeContextCollapseAllMenu_Click(object sender, EventArgs e)
        {
            var seln = MainTreeView.SelectedNode;
            foreach (TreeNode root in MainTreeView.Nodes)
            {
                foreach (TreeNode n in root.Nodes)
                {
                    n.Collapse(false); //collapse the first level nodes (not the roots)
                }
            }
            if (MainTreeView.SelectedNode != seln)
            {
                TreeViewEventArgs tve = new TreeViewEventArgs(MainTreeView.SelectedNode);
                MainTreeView_AfterSelect(MainTreeView, tve); //for some reason, this event doesn't get raised when the selected node changes here
            }
        }

        private void TreeContextCloseFolderMenu_Click(object sender, EventArgs e)
        {
            var folder = MainTreeView.SelectedNode?.Tag as MainTreeFolder;
            CloseFolder(folder);
        }

        private void ListContextViewMenu_Click(object sender, EventArgs e)
        {
            ViewSelected();
        }

        private void ListContextViewHexMenu_Click(object sender, EventArgs e)
        {
            ViewSelectedHex();
        }

        private void ListContextExportXmlMenu_Click(object sender, EventArgs e)
        {
            ExportXml();
        }

        private void ListContextExtractRawMenu_Click(object sender, EventArgs e)
        {
            ExtractRaw();
        }

        private void ListContextExtractUncompressedMenu_Click(object sender, EventArgs e)
        {
            ExtractUncompressed();
        }

        private void ListContextExtractAllMenu_Click(object sender, EventArgs e)
        {
            ExtractAll();
        }

        private void ListContextNewFolderMenu_Click(object sender, EventArgs e)
        {
            NewFolder();
        }

        private void ListContextNewRpfArchiveMenu_Click(object sender, EventArgs e)
        {
            NewRpfArchive();
        }

        private void ListContextNewYtdFileMenu_Click(object sender, EventArgs e)
        {
            NewYtdFile();
        }

        private void ListContextImportFbxMenu_Click(object sender, EventArgs e)
        {
            ImportFbx();
        }

        private void ListContextImportXmlMenu_Click(object sender, EventArgs e)
        {
            ImportXmlDialog();
        }

        private void ListContextImportRawMenu_Click(object sender, EventArgs e)
        {
            ImportRaw();
        }

        private void ListContextCopyMenu_Click(object sender, EventArgs e)
        {
            CopySelected();
        }

        private void ListContextCopyNameMenu_Click(object sender, EventArgs e)
        {
            CopyName(ListContextItem);
        }

        private void ListContextCopyPathMenu_Click(object sender, EventArgs e)
        {
            CopyPath();
        }

        private void ListContextCopyFileListMenu_Click(object sender, EventArgs e)
        {
            CopyFileList();
        }

        private void ListContextPasteMenu_Click(object sender, EventArgs e)
        {
            Paste();
        }

        private void ListContextOpenFileLocationMenu_Click(object sender, EventArgs e)
        {
            OpenFileLocation();
        }

        private void ListContextRenameMenu_Click(object sender, EventArgs e)
        {
            RenameSelected();
        }

        private void ListContextDeleteMenu_Click(object sender, EventArgs e)
        {
            DeleteSelected();
        }

        private void ListContextDefragmentMenu_Click(object sender, EventArgs e)
        {
            DefragmentSelected();
        }

        private void ListContextSelectAllMenu_Click(object sender, EventArgs e)
        {
            SelectAll();
        }

        private void FileConfigureGameMenu_Click(object sender, EventArgs e)
        {
            ConfigureGame();
        }

        private void FileOpenFolderMenu_Click(object sender, EventArgs e)
        {
            OpenFolder();
        }

        private void FileExitMenu_Click(object sender, EventArgs e)
        {
            Close();
        }

        private void EditViewMenu_Click(object sender, EventArgs e)
        {
            ViewSelected();
        }

        private void EditViewHexMenu_Click(object sender, EventArgs e)
        {
            ViewSelectedHex();
        }

        private void EditExportXmlMenu_Click(object sender, EventArgs e)
        {
            ExportXml();
        }

        private void EditExtractRawMenu_Click(object sender, EventArgs e)
        {
            ExtractRaw();
        }

        private void EditExtractAllMenu_Click(object sender, EventArgs e)
        {
            ExtractAll();
        }

        private void EditImportFbxMenu_Click(object sender, EventArgs e)
        {
            ImportFbx();
        }

        private void EditImportXmlMenu_Click(object sender, EventArgs e)
        {
            ImportXmlDialog();
        }

        private void EditImportRawMenu_Click(object sender, EventArgs e)
        {
            ImportRaw();
        }

        private void EditCopyMenu_Click(object sender, EventArgs e)
        {
            CopySelected();
        }

        private void EditCopyPathMenu_Click(object sender, EventArgs e)
        {
            CopyPath();
        }

        private void EditCopyFileListMenu_Click(object sender, EventArgs e)
        {
            CopyFileList();
        }

        private void EditPasteMenu_Click(object sender, EventArgs e)
        {
            Paste();
        }

        private void EditRenameMenu_Click(object sender, EventArgs e)
        {
            RenameSelected();
        }

        private void EditDeleteMenu_Click(object sender, EventArgs e)
        {
            DeleteSelected();
        }

        private void EditSelectAllMenu_Click(object sender, EventArgs e)
        {
            SelectAll();
        }

        private void ViewLargeIconsMenu_Click(object sender, EventArgs e)
        {
            SetView(System.Windows.Forms.View.LargeIcon);
        }

        private void ViewSmallIconsMenu_Click(object sender, EventArgs e)
        {
            SetView(System.Windows.Forms.View.SmallIcon);
        }

        private void ViewListMenu_Click(object sender, EventArgs e)
        {
            SetView(System.Windows.Forms.View.List);
        }

        private void ViewDetailsMenu_Click(object sender, EventArgs e)
        {
            SetView(System.Windows.Forms.View.Details);
        }

        private void ViewThemeWindowsMenu_Click(object sender, EventArgs e)
        {
            SetTheme("Dark");
        }

        private void ViewThemeBlueMenu_Click(object sender, EventArgs e)
        {
            SetTheme("Dark");
        }

        private void ViewThemeLightMenu_Click(object sender, EventArgs e)
        {
            SetTheme("Dark");
        }

        private void ViewThemeDarkMenu_Click(object sender, EventArgs e)
        {
            SetTheme("Dark");
        }

        private void ToolsRpfBrowserMenu_Click(object sender, EventArgs e)
        {
            BrowseForm f = new BrowseForm();
            FormPositioning.ShowCentered(f, this);
        }

        private void ToolsBinSearchMenu_Click(object sender, EventArgs e)
        {
            BinarySearchForm f = new BinarySearchForm(GetFileCache());
            FormPositioning.ShowCentered(f, this);
        }

        private void ToolsAudioExplorerMenu_Click(object sender, EventArgs e)
        {
            AudioExplorerForm f = new AudioExplorerForm(GetFileCache());
            FormPositioning.ShowCentered(f, this);
        }

        private void ToolsJenkGenMenu_Click(object sender, EventArgs e)
        {
            JenkGenForm f = new JenkGenForm();
            FormPositioning.ShowCentered(f, this);
        }

        private void ToolsJenkIndMenu_Click(object sender, EventArgs e)
        {
            JenkIndForm f = new JenkIndForm(GetFileCache());
            FormPositioning.ShowCentered(f, this);
        }

        private void ToolsAssetConverterMenu_Click(object sender, EventArgs e)
        {
            ConvertAssetsForm f = new ConvertAssetsForm();
            FormPositioning.ShowCentered(f, this);
        }

        private void OptionsStartInEditModeMenu_Click(object sender, EventArgs e)
        {
            OptionsStartInEditModeMenu.Checked = !OptionsStartInEditModeMenu.Checked;
            Settings.Default.RPFExplorerStartInEditMode = OptionsStartInEditModeMenu.Checked;
        }

        private void OptionsStartInFolderDefaultMenu_Click(object sender, EventArgs e)
        {
            Settings.Default.RPFExplorerStartFolder = string.Empty;
            OptionsStartInFolderValueMenu.Text = UiText.T("value.default", "(по умолчанию)");
        }

        private void OptionsStartInFolderCurrentMenu_Click(object sender, EventArgs e)
        {
            if (CurrentFolder == null) return;
            Settings.Default.RPFExplorerStartFolder = CurrentFolder.Path;
            OptionsStartInFolderValueMenu.Text = string.IsNullOrEmpty(CurrentFolder.Path) ? UiText.T("value.default", "(по умолчанию)") : CurrentFolder.Path;
        }

        private void CopyToModsFolderButton_Click(object sender, EventArgs e)
        {
            CopyToModsFolder();
        }

        private const int LvmFirst = 0x1000;
        private const int LvmGetHeader = LvmFirst + 31;
        private const int LvmScroll = LvmFirst + 20;
        private const int LvmGetTopIndex = LvmFirst + 39;
        private const int WmSetRedraw = 0x000B;
        private const uint RedrawWindowInvalidate = 0x0001;
        private const uint RedrawWindowInternalPaint = 0x0002;
        private const uint RedrawWindowAllChildren = 0x0080;
        private const uint RedrawWindowUpdateNow = 0x0100;
        private const string LazyTreePlaceholderKey = "__cw_lazy_placeholder__";
        private Panel ExplorerListHostPanel;
        private Panel ExplorerHeaderPanel;
        private Panel ExplorerHeaderSearchPanel;
        private FlowLayoutPanel ExplorerBreadcrumbPanel;
        private Panel ExplorerDetailsPanel;
        private Label ExplorerDetailsTitleLabel;
        private Label ExplorerDetailsTypeLabel;
        private Panel ExplorerDetailsPreviewBodyPanel;
        private PictureBox ExplorerDetailsPreviewBox;
        private Label ExplorerDetailsPreviewPlaceholderLabel;
        private Label ExplorerDetailsPreviewCaptionLabel;
        private TextBox ExplorerDetailsTextBox;
        private Label ExplorerStatsChipLabel;
        private FileSystemWatcher ExplorerFolderWatcher;
        private System.Windows.Forms.Timer ExplorerFolderRefreshTimer;
        private System.Windows.Forms.Timer ExplorerFilterDebounceTimer;
        private readonly object ExplorerSearchResultsLock = new object();
        private List<MainListItem> ExplorerPendingSearchResults;
        private string ExplorerWatchedPath;
        private int ExplorerPreviewRequestId;
        private TextBox ExplorerHeaderSearchTextBox;
        private Button ExplorerHeaderBackButton;
        private Button ExplorerHeaderForwardButton;
        private Button ExplorerHeaderRefreshButton;
        private Button ExplorerHeaderEditButton;
        private Button ExplorerHeaderSearchRunButton;
        private Button ExplorerHeaderSearchScopeButton;
        private ContextMenuStrip ExplorerHeaderSearchScopeMenu;
        private ExplorerListIndex ExplorerCurrentListIndex = ExplorerListIndex.Empty;
        private bool ExplorerFolderStructureRefreshPending;
        private DateTime ExplorerSuppressFolderWatcherUntilUtc = DateTime.MinValue;

        private const int ExplorerFolderRefreshDelayMs = 450;
        private const int ExplorerInternalFileOperationSuppressMs = 1800;
        private const int ExplorerFilterDebounceDelayMs = 180;
        private const int ExplorerPreviewMaxDimension = 640;
        private const int ExplorerDetailsPanelWidth = 332;
        private const int ExplorerHeaderHeight = 48;
        private const int ExplorerHeaderButtonSpacing = 8;
        private const int ExplorerHeaderSectionSpacing = 10;
        private const int ExplorerHeaderSearchMinWidth = 180;
        private const int ExplorerHeaderSearchMaxWidth = 340;
        private static readonly bool UseLegacyToolbarHeader = false;
        private void InitializeExplorerUi()
        {
            if (ExplorerListHostPanel != null) return;

            var surface = MainSplitContainer.Panel2;

            ExplorerBreadcrumbPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.None,
                Height = 36,
                Padding = new Padding(12, 6, 12, 6),
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                AutoScroll = false,
                BackColor = IosPalette.Layer
            };

            ExplorerDetailsPanel = CreateDetailsPanel();
            ExplorerDetailsPanel.Dock = DockStyle.None;
            ExplorerDetailsPanel.Visible = false;

            ExplorerListHostPanel = new Panel
            {
                Dock = DockStyle.None,
                BackColor = surface.BackColor,
                Padding = new Padding(0)
            };

            surface.Controls.Remove(MainListView);
            surface.Controls.Remove(EditModeBaseWarningPanel);
            surface.Controls.Remove(EditModeModsWarningPanel);

            ExplorerListHostPanel.Controls.Add(MainListView);
            EditModeBaseWarningPanel.Visible = false;
            EditModeModsWarningPanel.Visible = false;
            CopyToModsFolderButton.Visible = false;
            surface.Controls.Add(ExplorerListHostPanel);
            surface.Controls.Add(ExplorerDetailsPanel);
            surface.Controls.Add(ExplorerBreadcrumbPanel);

            MainMenu.Dock = DockStyle.None;
            if (UseLegacyToolbarHeader)
            {
                MainToolbar.Dock = DockStyle.None;
            }
            MainStatusBar.Dock = DockStyle.None;
            MainSplitContainer.Dock = DockStyle.None;
            MainTreeView.Dock = DockStyle.Fill;
            MainTreeView.Location = Point.Empty;
            MainListView.Location = Point.Empty;
            MainListView.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;

            InitializeFilledIconSet();
            InitializeCustomExplorerIcons();
            if (!UseLegacyToolbarHeader)
            {
                InitializeHeader();
                Controls.Add(ExplorerHeaderPanel);
                ExplorerHeaderPanel.BringToFront();
                MainToolbar.Visible = false;
            }
            ApplyUnifiedTheme();

            Resize += (s, e) => LayoutExplorerShell();
            MainMenu.SizeChanged += (s, e) => LayoutExplorerShell();
            MainToolbar.SizeChanged += (s, e) => LayoutExplorerShell();
            MainStatusBar.SizeChanged += (s, e) => LayoutExplorerShell();
            surface.Resize += (s, e) => LayoutExplorerContent();
            ExplorerListHostPanel.Resize += (s, e) => LayoutExplorerContent();
            MainListView.SelectedIndexChanged += MainListView_SelectedIndexChangedPreview;
            MainTreeView.BeforeExpand -= MainTreeView_BeforeExpandLazyLoad;
            MainTreeView.BeforeExpand += MainTreeView_BeforeExpandLazyLoad;
            ExplorerFolderRefreshTimer = new System.Windows.Forms.Timer { Interval = ExplorerFolderRefreshDelayMs };
            ExplorerFolderRefreshTimer.Tick += ExplorerFolderRefreshTimer_Tick;
            ExplorerFilterDebounceTimer = new System.Windows.Forms.Timer { Interval = ExplorerFilterDebounceDelayMs };
            ExplorerFilterDebounceTimer.Tick += ExplorerFilterDebounceTimer_Tick;

            LayoutExplorerShell();
            LayoutExplorerContent();
            UpdateBreadcrumbs();
            UpdateDetailsPanel(null);
            UpdateFolderWatcher();
            SyncHeaderState();
        }

        private Panel CreateDetailsPanel()
        {
            var panel = new Panel
            {
                Dock = DockStyle.Right,
                Width = 304,
                MinimumSize = new Size(240, 0),
                Padding = new Padding(18, 18, 18, 16),
                BackColor = IosPalette.Layer
            };

            ExplorerDetailsTitleLabel = new Label
            {
                Dock = DockStyle.Top,
                Height = 56,
                Font = new Font("Segoe UI Semibold", 13F, FontStyle.Regular),
                ForeColor = IosPalette.Text,
                AutoEllipsis = true,
                Text = UiText.T("details.noSelection", "Ничего не выбрано")
            };

            ExplorerDetailsTypeLabel = new Label
            {
                Dock = DockStyle.Top,
                Height = 28,
                Font = new Font("Segoe UI", 9F),
                ForeColor = IosPalette.SecondaryText,
                AutoEllipsis = true
            };

            ExplorerDetailsPreviewCaptionLabel = new Label
            {
                Dock = DockStyle.Top,
                Height = 22,
                Font = new Font("Segoe UI", 8.5F),
                ForeColor = IosPalette.SecondaryText,
                TextAlign = ContentAlignment.MiddleLeft
            };

            ExplorerDetailsPreviewBodyPanel = new Panel
            {
                Dock = DockStyle.Top,
                Height = 190,
                Padding = new Padding(12, 18, 12, 12),
                BackColor = IosPalette.Control
            };
            ExplorerDetailsPreviewBodyPanel.Resize += (s, e) => ApplyRoundedRegion(ExplorerDetailsPreviewBodyPanel, 8);
            ExplorerDetailsPreviewBodyPanel.Disposed += (s, e) => ReplacePreviewImage(null);

            ExplorerDetailsPreviewBox = new PictureBox
            {
                Dock = DockStyle.Fill,
                BackColor = IosPalette.Control,
                SizeMode = PictureBoxSizeMode.Zoom,
                Visible = false
            };

            ExplorerDetailsPreviewPlaceholderLabel = new Label
            {
                Dock = DockStyle.Fill,
                Font = new Font("Segoe UI", 9F),
                ForeColor = IosPalette.SecondaryText,
                TextAlign = ContentAlignment.MiddleCenter,
                Padding = new Padding(16),
                Text = UiText.T("details.preview.selectYtd", "Выберите YTD файл для предпросмотра.")
            };

            ExplorerDetailsPreviewBodyPanel.Controls.Add(ExplorerDetailsPreviewBox);
            ExplorerDetailsPreviewBodyPanel.Controls.Add(ExplorerDetailsPreviewPlaceholderLabel);

            ExplorerDetailsTextBox = new TextBox
            {
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.None,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                Font = new Font("Consolas", 9F),
                BackColor = IosPalette.Layer,
                ForeColor = IosPalette.Text,
                WordWrap = false
            };

            panel.Controls.Add(ExplorerDetailsTextBox);
            panel.Controls.Add(ExplorerDetailsPreviewCaptionLabel);
            panel.Controls.Add(ExplorerDetailsPreviewBodyPanel);
            panel.Controls.Add(ExplorerDetailsTypeLabel);
            panel.Controls.Add(ExplorerDetailsTitleLabel);
            return panel;
        }

        private void InitializeHeader()
        {
            if (ExplorerHeaderPanel != null) return;

            ExplorerHeaderPanel = new Panel
            {
                Height = ExplorerHeaderHeight,
                BackColor = IosPalette.Layer,
                Padding = new Padding(12, 7, 12, 7)
            };

            ExplorerHeaderBackButton = CreateHeaderIconButton(UiText.T("toolbar.back", "Назад"), CreateToolbarIcon(g => DrawArrow(g, FilledIconPalette.Toolbar, ArrowDirection.Left)));
            ExplorerHeaderForwardButton = CreateHeaderIconButton(UiText.T("toolbar.forward", "Вперёд"), CreateToolbarIcon(g => DrawArrow(g, FilledIconPalette.Toolbar, ArrowDirection.Right)));
            ExplorerHeaderRefreshButton = CreateHeaderIconButton(UiText.T("context.refreshFolder", "Обновить"), CreateToolbarIcon(g => DrawRefresh(g, FilledIconPalette.Refresh)));
            ExplorerHeaderEditButton = CreateHeaderIconButton(UiText.T("toolbar.edit", "Правка"), CreateToolbarIcon(g => DrawEdit(g, FilledIconPalette.Edit)));

            ExplorerHeaderSearchPanel = CreateHeaderInputPanel();
            ExplorerHeaderSearchTextBox = CreateHeaderTextBox();
            ExplorerHeaderSearchTextBox.KeyDown += HeaderSearchTextBox_KeyDown;
            ExplorerHeaderSearchRunButton = CreateHeaderIconButton(UiText.T("toolbar.search", "Поиск"), CreateToolbarIcon(g => DrawSearch(g, FilledIconPalette.Search)));
            ExplorerHeaderSearchScopeButton = CreateHeaderTextButton(UiText.T("search.allArchives", "Все архивы"));
            ExplorerHeaderSearchScopeButton.Font = new Font("Segoe UI", 8.5F, FontStyle.Regular);
            ExplorerHeaderSearchScopeButton.Width = 96;
            ExplorerHeaderSearchScopeButton.Click += HeaderSearchScopeButton_Click;

            ExplorerHeaderSearchPanel.Controls.Add(ExplorerHeaderSearchTextBox);
            ExplorerHeaderSearchPanel.Controls.Add(ExplorerHeaderSearchScopeButton);
            ExplorerHeaderSearchPanel.Controls.Add(ExplorerHeaderSearchRunButton);

            ExplorerHeaderBackButton.Click += (s, e) => { if (IsHeaderControlEnabled(ExplorerHeaderBackButton)) GoBack(); };
            ExplorerHeaderForwardButton.Click += (s, e) => { if (IsHeaderControlEnabled(ExplorerHeaderForwardButton)) GoForward(); };
            ExplorerHeaderRefreshButton.Click += (s, e) => { if (IsHeaderControlEnabled(ExplorerHeaderRefreshButton)) RefreshMainTreeView(); };
            ExplorerHeaderEditButton.Click += (s, e) => { if (IsHeaderControlEnabled(ExplorerHeaderEditButton)) EditModeButton_Click(s, e); };
            ExplorerHeaderSearchRunButton.Click += HeaderSearchRunButton_Click;

            ExplorerHeaderSearchScopeMenu = new ContextMenuStrip
            {
                Renderer = new IosToolStripRenderer(false),
                BackColor = IosPalette.Control,
                ForeColor = IosPalette.Text
            };
            ApplyIosToolStripColors(ExplorerHeaderSearchScopeMenu);

            var folderScopeItem = new ToolStripMenuItem(UiText.T("search.currentFolder", "Текущая папка"));
            folderScopeItem.Click += (s, e) => SetFolderSearchScope();
            var archiveScopeItem = new ToolStripMenuItem(UiText.T("search.allArchives", "Все архивы"));
            archiveScopeItem.Click += (s, e) => SetArchiveSearchScope();
            ExplorerHeaderSearchScopeMenu.Items.Add(folderScopeItem);
            ExplorerHeaderSearchScopeMenu.Items.Add(archiveScopeItem);

            ExplorerHeaderPanel.Controls.Add(ExplorerHeaderSearchPanel);
            ExplorerHeaderPanel.Controls.Add(ExplorerHeaderBackButton);
            ExplorerHeaderPanel.Controls.Add(ExplorerHeaderForwardButton);
            ExplorerHeaderPanel.Controls.Add(ExplorerHeaderRefreshButton);
            ExplorerHeaderPanel.Controls.Add(ExplorerHeaderEditButton);
            ExplorerHeaderPanel.Resize += (s, e) => LayoutHeader();

            LayoutHeader();
            SetTextBoxCueBanner(ExplorerHeaderSearchTextBox, "Поиск файлов");
        }

        private Panel CreateHeaderInputPanel()
        {
            var panel = new Panel
            {
                Height = 34,
                BackColor = IosPalette.Control,
                Padding = new Padding(9, 0, 7, 0),
                BorderStyle = BorderStyle.None
            };
            panel.Paint += HeaderInputPanel_Paint;
            return panel;
        }

        private TextBox CreateHeaderTextBox()
        {
            var textBox = new TextBox
            {
                BorderStyle = BorderStyle.None,
                BackColor = IosPalette.Control,
                ForeColor = IosPalette.Text,
                Font = new Font("Segoe UI", 9.5F),
                Multiline = false,
                Margin = Padding.Empty
            };
            textBox.Enter += (s, e) => SyncHeaderState();
            textBox.Leave += (s, e) => SyncHeaderState();
            return textBox;
        }

        private void SetTextBoxCueBanner(TextBox textBox, string text)
        {
            if (textBox == null || string.IsNullOrEmpty(text)) return;
            if (textBox.IsHandleCreated)
            {
                SendMessage(textBox.Handle, 0x1501, (IntPtr)1, text);
                return;
            }
            textBox.HandleCreated += (s, e) => SendMessage(textBox.Handle, 0x1501, (IntPtr)1, text);
        }

        private Button CreateHeaderIconButton(string toolTipText, Image image)
        {
            var button = CreateHeaderTextButton(string.Empty, image);
            button.Width = 34;
            button.Text = string.Empty;
            button.Tag = toolTipText;
            button.ImageAlign = ContentAlignment.MiddleCenter;
            button.TextAlign = ContentAlignment.MiddleCenter;
            button.TextImageRelation = TextImageRelation.Overlay;
            button.Padding = Padding.Empty;
            return button;
        }

        private Button CreateHeaderTextButton(string text, Image image = null)
        {
            var buttonFont = new Font("Segoe UI", 9F, FontStyle.Regular);
            var textWidth = string.IsNullOrEmpty(text) ? 0 : TextRenderer.MeasureText(text, buttonFont).Width;
            var width = string.IsNullOrEmpty(text)
                ? 36
                : Math.Max(44, textWidth + (image == null ? 26 : 44));

            var button = new Button
            {
                Text = text,
                Image = image,
                TextImageRelation = string.IsNullOrEmpty(text) || image == null ? TextImageRelation.Overlay : TextImageRelation.ImageBeforeText,
                ImageAlign = string.IsNullOrEmpty(text) || image == null ? ContentAlignment.MiddleCenter : ContentAlignment.MiddleLeft,
                TextAlign = image == null ? ContentAlignment.MiddleCenter : ContentAlignment.MiddleRight,
                FlatStyle = FlatStyle.Flat,
                BackColor = IosPalette.Control,
                ForeColor = IosPalette.Text,
                Font = buttonFont,
                Height = 34,
                Width = width,
                Padding = string.IsNullOrEmpty(text) || image == null ? new Padding(0) : new Padding(9, 0, 12, 0),
                UseVisualStyleBackColor = false,
                TabStop = false
            };
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.BorderColor = IosPalette.Control;
            button.FlatAppearance.MouseDownBackColor = IosPalette.ControlPressed;
            button.FlatAppearance.MouseOverBackColor = IosPalette.ControlHover;
            return button;
        }

        private void HeaderInputPanel_Paint(object sender, PaintEventArgs e)
        {
            var control = sender as Control;
            if (control == null) return;

            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var bounds = new Rectangle(0, 0, Math.Max(0, control.Width - 1), Math.Max(0, control.Height - 1));
            var borderColor = control.ContainsFocus ? IosPalette.Accent : IosPalette.Separator;
            using (var background = new SolidBrush(control.BackColor))
            using (var border = new Pen(borderColor))
            {
                e.Graphics.FillRoundedRectangle(background, bounds, 4);
                e.Graphics.DrawRoundedRectangle(border, bounds, 4);
            }
        }

        private void LayoutHeader()
        {
            if (ExplorerHeaderPanel == null) return;

            var padding = ExplorerHeaderPanel.Padding;
            const int HeaderControlHeight = 34;
            var buttonHeight = Math.Min(HeaderControlHeight, Math.Max(24, ExplorerHeaderPanel.Height - padding.Vertical));
            var buttonY = Math.Max(0, (ExplorerHeaderPanel.ClientSize.Height - buttonHeight) / 2);
            var x = padding.Left;

            LayoutHeaderButton(ExplorerHeaderBackButton, x, buttonY, buttonHeight);
            x = ExplorerHeaderBackButton.Right + 5;
            LayoutHeaderButton(ExplorerHeaderForwardButton, x, buttonY, buttonHeight);

            var right = ExplorerHeaderPanel.ClientSize.Width - padding.Right;
            LayoutHeaderButton(ExplorerHeaderEditButton, right - ExplorerHeaderEditButton.Width, buttonY, buttonHeight);
            right = ExplorerHeaderEditButton.Left - ExplorerHeaderSectionSpacing;

            LayoutHeaderButton(ExplorerHeaderRefreshButton, right - ExplorerHeaderRefreshButton.Width, buttonY, buttonHeight);
            right = ExplorerHeaderRefreshButton.Left - ExplorerHeaderSectionSpacing;

            var availableWidth = Math.Max(0, right - x - ExplorerHeaderSectionSpacing);
            var showSearch = availableWidth >= ExplorerHeaderSearchMinWidth;
            if (ExplorerHeaderSearchPanel != null)
            {
                ExplorerHeaderSearchPanel.Visible = showSearch;
            }

            if (showSearch)
            {
                var searchWidth = Math.Min(ExplorerHeaderSearchMaxWidth, Math.Max(ExplorerHeaderSearchMinWidth, availableWidth));
                ExplorerHeaderSearchPanel.Bounds = new Rectangle(right - searchWidth, buttonY, searchWidth, buttonHeight);
                LayoutHeaderSearchPanel();
            }

            if (showSearch)
            {
                ApplyRoundedRegion(ExplorerHeaderSearchPanel, 6);
            }
            ApplyRoundedRegion(ExplorerHeaderBackButton, 4);
            ApplyRoundedRegion(ExplorerHeaderForwardButton, 4);
            ApplyRoundedRegion(ExplorerHeaderRefreshButton, 4);
            ApplyRoundedRegion(ExplorerHeaderEditButton, 4);
            ApplyRoundedRegion(ExplorerHeaderSearchRunButton, 4);
            ApplyRoundedRegion(ExplorerHeaderSearchScopeButton, 4);
        }

        private void LayoutHeaderSearchPanel()
        {
            if (ExplorerHeaderSearchPanel == null) return;

            var buttonHeight = Math.Min(28, Math.Max(20, ExplorerHeaderSearchPanel.ClientSize.Height - 8));
            var buttonY = Math.Max(0, (ExplorerHeaderSearchPanel.ClientSize.Height - buttonHeight) / 2);
            ExplorerHeaderSearchRunButton.Bounds = new Rectangle(ExplorerHeaderSearchPanel.ClientSize.Width - 36, buttonY, 28, buttonHeight);
            var scopeWidth = Math.Min(ExplorerHeaderSearchScopeButton.Width, Math.Max(72, ExplorerHeaderSearchRunButton.Left - 42));
            ExplorerHeaderSearchScopeButton.Bounds = new Rectangle(ExplorerHeaderSearchRunButton.Left - scopeWidth - 4, buttonY, scopeWidth, buttonHeight);
            LayoutHeaderTextBoxToX(ExplorerHeaderSearchPanel, ExplorerHeaderSearchTextBox, 12, ExplorerHeaderSearchScopeButton.Left - 4);
        }

        private static void LayoutHeaderTextBox(Panel host, TextBox textBox, int left, int right)
        {
            if ((host == null) || (textBox == null)) return;

            var textHeight = Math.Min(textBox.PreferredHeight, Math.Max(16, host.ClientSize.Height - 8));
            var textY = Math.Max(0, (host.ClientSize.Height - textHeight) / 2);
            textBox.Bounds = new Rectangle(left, textY, Math.Max(24, host.ClientSize.Width - left - right), textHeight);
        }

        private static void LayoutHeaderTextBoxToX(Panel host, TextBox textBox, int left, int rightX)
        {
            if ((host == null) || (textBox == null)) return;

            var textHeight = Math.Min(textBox.PreferredHeight, Math.Max(16, host.ClientSize.Height - 8));
            var textY = Math.Max(0, (host.ClientSize.Height - textHeight) / 2);
            textBox.Bounds = new Rectangle(left, textY, Math.Max(24, rightX - left), textHeight);
        }

        private static void LayoutHeaderButton(Button button, int x, int y, int height)
        {
            if (button == null) return;
            button.Bounds = new Rectangle(x, y, button.Width, height);
        }

        private void ApplyUnifiedTheme()
        {
            BackColor = IosPalette.Base;
            if (ExplorerHeaderPanel != null)
            {
                ExplorerHeaderPanel.BackColor = IosPalette.Layer;
            }
            MainMenu.BackColor = IosPalette.Base;
            MainToolbar.BackColor = IosPalette.Base;
            MainStatusBar.BackColor = IosPalette.Base;
            MainSplitContainer.BackColor = IosPalette.Separator;
            MainSplitContainer.Panel1.BackColor = IosPalette.Sidebar;
            MainSplitContainer.Panel2.BackColor = IosPalette.Layer;
            ExplorerListHostPanel.BackColor = IosPalette.Layer;

            MainMenu.Renderer = new IosToolStripRenderer(false);
            MainToolbar.Renderer = new IosToolStripRenderer(false);
            MainStatusBar.Renderer = new ToolStripProfessionalRenderer(new IosColorTable());
            ListContextMenu.Renderer = new IosToolStripRenderer(false);
            TreeContextMenu.Renderer = new IosToolStripRenderer(false);
            ApplyIosToolStripColors(MainMenu);
            ApplyIosToolStripColors(MainToolbar);
            ApplyIosToolStripColors(ListContextMenu);
            ApplyIosToolStripColors(TreeContextMenu);
            ApplyStatusStripColors(MainStatusBar);

            MainSplitContainer.SplitterWidth = 1;
            MainTreeView.BackColor = IosPalette.Sidebar;
            MainTreeView.ForeColor = IosPalette.Text;
            MainTreeView.LineColor = IosPalette.Separator;
            MainTreeView.BorderStyle = BorderStyle.None;
            MainTreeView.Font = new Font("Segoe UI", 9F);
            global::CodeWalker.FormTheme.PrepareDarkBufferedControl(MainTreeView, IosPalette.Sidebar);
            ApplyDarkNativeScrollBars(MainTreeView);
            MainListView.BackColor = IosPalette.Layer;
            MainListView.ForeColor = IosPalette.Text;
            MainListView.GridLines = false;
            MainListView.OwnerDraw = true;
            global::CodeWalker.FormTheme.PrepareDarkBufferedControl(MainListView, IosPalette.Layer);
            EnableDoubleBufferedControl(MainListView);
            MainListView.Font = new Font("Segoe UI", 9F);
            MainListView.BorderStyle = BorderStyle.None;
            MainListView.FullRowSelect = true;
            MainListView.HideSelection = false;
            ApplyDarkNativeScrollBars(MainListView);
            MainListView.DrawColumnHeader -= MainListView_DrawColumnHeaderExplorer;
            MainListView.DrawItem -= MainListView_DrawItemExplorer;
            MainListView.DrawSubItem -= MainListView_DrawSubItemExplorer;
            MainListView.DrawColumnHeader += MainListView_DrawColumnHeaderExplorer;
            MainListView.DrawItem += MainListView_DrawItemExplorer;
            MainListView.DrawSubItem += MainListView_DrawSubItemExplorer;
            MainListView.SizeChanged -= MainListView_SizeChangedExplorer;
            MainListView.SizeChanged += MainListView_SizeChangedExplorer;
            MainListView.ColumnWidthChanged -= MainListView_ColumnWidthChangedExplorer;
            MainListView.ColumnWidthChanged += MainListView_ColumnWidthChangedExplorer;
            UpdateMainListViewFillerColumn();

            LocationTextBox.BackColor = IosPalette.SearchField;
            LocationTextBox.ForeColor = IosPalette.Text;
            global::CodeWalker.FormTheme.PrepareDarkBufferedControl(LocationTextBox.Control, IosPalette.SearchField);
            ApplyDarkNativeScrollBars(LocationTextBox.Control);
            SearchTextBox.BackColor = IosPalette.SearchField;
            SearchTextBox.ForeColor = IosPalette.Text;
            global::CodeWalker.FormTheme.PrepareDarkBufferedControl(SearchTextBox.Control, IosPalette.SearchField);
            ApplyDarkNativeScrollBars(SearchTextBox.Control);
            global::CodeWalker.FormTheme.PrepareDarkBufferedControl(ExplorerDetailsTextBox, IosPalette.Layer);
            ApplyDarkNativeScrollBars(ExplorerDetailsTextBox);

            MainMenu.AutoSize = false;
            MainMenu.LayoutStyle = ToolStripLayoutStyle.HorizontalStackWithOverflow;
            MainMenu.Padding = new Padding(10, 3, 10, 3);
            MainMenu.Visible = true;
            MainMenu.Height = 30;
            MainToolbar.GripStyle = ToolStripGripStyle.Hidden;
            MainToolbar.Padding = new Padding(3, 1, 3, 1);
            MainToolbar.ImageScalingSize = new Size(16, 16);
            MainToolbar.Height = 30;
            MainToolbar.Visible = UseLegacyToolbarHeader;
            StatusLabel.ForeColor = IosPalette.SecondaryText;
            StatusLabel.BackColor = IosPalette.Base;

            EditModeBaseWarningPanel.BackColor = IosPalette.WarningBackground;
            EditModeModsWarningPanel.BackColor = IosPalette.WarningBackground;
            label1.ForeColor = IosPalette.WarningText;
            label2.ForeColor = IosPalette.WarningText;
        }

        private void ApplyIosToolStripColors(ToolStrip toolStrip)
        {
            var isDropDown = toolStrip is ContextMenuStrip || toolStrip is ToolStripDropDown;

            toolStrip.BackColor = isDropDown ? IosPalette.Control : IosPalette.Base;
            toolStrip.ForeColor = IosPalette.Text;

            foreach (ToolStripItem item in toolStrip.Items)
            {
                ApplyIosToolStripItemColors(item);
            }
        }

        private void ApplyStatusStripColors(StatusStrip statusStrip)
        {
            if (statusStrip == null) return;

            statusStrip.BackColor = IosPalette.Base;
            statusStrip.ForeColor = IosPalette.SecondaryText;
            statusStrip.Padding = new Padding(2, 2, 2, 2);
            statusStrip.Renderer = new IosToolStripRenderer(false);

            foreach (ToolStripItem item in statusStrip.Items)
            {
                item.BackColor = IosPalette.Base;
                item.ForeColor = IosPalette.SecondaryText;
                item.Margin = Padding.Empty;
            }
        }

        private void ApplyIosToolStripItemColors(ToolStripItem item)
        {
            var isMenuDropDownItem = item.Owner is ContextMenuStrip || item.Owner is ToolStripDropDown;
            var itemBackColor = isMenuDropDownItem ? IosPalette.Control : IosPalette.Base;

            item.BackColor = itemBackColor;
            item.ForeColor = IosPalette.Text;
            item.Margin = new Padding(2, 0, 2, 0);

            if (item is ToolStripMenuItem menuItem)
            {
                menuItem.AutoSize = true;
                menuItem.DisplayStyle = isMenuDropDownItem
                    ? ToolStripItemDisplayStyle.ImageAndText
                    : ToolStripItemDisplayStyle.Text;
                menuItem.BackColor = itemBackColor;
                menuItem.ForeColor = IosPalette.Text;
                menuItem.Padding = isMenuDropDownItem
                    ? new Padding(4, 4, 12, 4)
                    : new Padding(12, 4, 12, 4);
                menuItem.DropDown.BackColor = IosPalette.Control;
                menuItem.DropDown.ForeColor = IosPalette.Text;
                menuItem.DropDown.Renderer = new IosToolStripRenderer(false);

                foreach (ToolStripItem child in menuItem.DropDownItems)
                {
                    ApplyIosToolStripItemColors(child);
                }
            }
            else if (item is ToolStripSplitButton splitButton)
            {
                splitButton.BackColor = IosPalette.Base;
                splitButton.ForeColor = IosPalette.Text;
                splitButton.DropDown.BackColor = IosPalette.Control;
                splitButton.DropDown.ForeColor = IosPalette.Text;
                splitButton.DropDown.Renderer = new IosToolStripRenderer(false);

                foreach (ToolStripItem child in splitButton.DropDownItems)
                {
                    ApplyIosToolStripItemColors(child);
                }
            }
            else if (item is ToolStripButton button)
            {
                button.BackColor = IosPalette.Base;
                button.ForeColor = IosPalette.Text;
            }
        }

        private void InitializeFilledIconSet()
        {
            FileImageList16.Images.Clear();
            FileImageList16.ColorDepth = ColorDepth.Depth32Bit;
            FileImageList16.ImageSize = new Size(16, 16);

            AddFileIcon("root", DrawLogoIcon);
            AddFileIcon("folder", g => DrawFolder(g, FilledIconPalette.Folder));
            AddFileIcon("folder-open", g => DrawFolder(g, FilledIconPalette.FolderOpen));
            AddFileIcon("archive", g => DrawArchive(g, FilledIconPalette.Archive));
            AddFileIcon("file", g => DrawDocument(g, FilledIconPalette.File));
            AddFileIcon("text", g => DrawDocument(g, FilledIconPalette.Text));
            AddFileIcon("xml", g => DrawDocument(g, FilledIconPalette.Xml));
            AddFileIcon("map", g => DrawMapIcon(g, FilledIconPalette.Map));
            AddFileIcon("nodes", g => DrawNodesIcon(g, FilledIconPalette.Nodes));
            AddFileIcon("tool", g => DrawCogIcon(g, FilledIconPalette.Tool));
            AddFileIcon("exe", g => DrawWindowIcon(g, FilledIconPalette.Exe));
            AddFileIcon("cube", g => DrawCubeIcon(g, FilledIconPalette.Model));
            AddFileIcon("scene", g => DrawSceneIcon(g, FilledIconPalette.Scene));
            AddFileIcon("script", g => DrawScriptIcon(g, FilledIconPalette.Script));
            AddFileIcon("manifest", g => DrawDocument(g, FilledIconPalette.Manifest));
            AddFileIcon("video", g => DrawFilmIcon(g, FilledIconPalette.Video));
            AddFileIcon("image", g => DrawImageIcon(g, FilledIconPalette.Image));
            AddFileIcon("canvas", g => DrawImageIcon(g, FilledIconPalette.Canvas));
            AddFileIcon("animation", g => DrawAnimationIcon(g, FilledIconPalette.Animation));
            AddFileIcon("assembly", g => DrawBlocksIcon(g, FilledIconPalette.Assembly));
            AddFileIcon("library", g => DrawLibraryIcon(g, FilledIconPalette.Library));
            AddFileIcon("process", g => DrawProcessIcon(g, FilledIconPalette.Process));
            AddFileIcon("sound", g => DrawSoundIcon(g, FilledIconPalette.Sound));
            AddFileIcon("audio", g => DrawSoundIcon(g, FilledIconPalette.Audio));

            BackButton.Image = CreateToolbarIcon(g => DrawArrow(g, FilledIconPalette.Toolbar, ArrowDirection.Left));
            ForwardButton.Image = CreateToolbarIcon(g => DrawArrow(g, FilledIconPalette.Toolbar, ArrowDirection.Right));
            UpButton.Image = CreateToolbarIcon(g => DrawArrow(g, FilledIconPalette.Toolbar, ArrowDirection.Up));
            GoButton.Image = CreateToolbarIcon(g => DrawArrow(g, FilledIconPalette.Go, ArrowDirection.Right));
            RefreshButton.Image = CreateToolbarIcon(g => DrawRefresh(g, FilledIconPalette.Refresh));
            EditModeButton.Image = CreateToolbarIcon(g => DrawEdit(g, FilledIconPalette.Edit));
            SearchButton.Image = CreateToolbarIcon(g => DrawSearch(g, FilledIconPalette.Search));
            SearchGlobalButton.Image = SearchButton.Image;
            SearchFilterButton.Image = CreateToolbarIcon(g => DrawFilter(g, FilledIconPalette.Filter));

            var viewIcon = CreateToolbarIcon(g => DrawEye(g, FilledIconPalette.View));
            var hexIcon = CreateToolbarIcon(g => DrawHex(g, FilledIconPalette.Hex));
            var exportIcon = CreateToolbarIcon(g => DrawArrow(g, FilledIconPalette.Export, ArrowDirection.Down));
            var importIcon = CreateToolbarIcon(g => DrawArrow(g, FilledIconPalette.Import, ArrowDirection.Up));
            var copyIcon = CreateToolbarIcon(g => DrawCopy(g, FilledIconPalette.Copy));
            var renameIcon = CreateToolbarIcon(g => DrawEdit(g, FilledIconPalette.Rename));
            var deleteIcon = CreateToolbarIcon(g => DrawTrash(g, FilledIconPalette.Delete));

            EditViewMenu.Image = ListContextViewMenu.Image = viewIcon;
            EditViewHexMenu.Image = ListContextViewHexMenu.Image = hexIcon;
            EditExportXmlMenu.Image = ListContextExportXmlMenu.Image = exportIcon;
            EditExtractRawMenu.Image = ListContextExtractRawMenu.Image = exportIcon;
            EditImportXmlMenu.Image = ListContextImportXmlMenu.Image = importIcon;
            EditImportRawMenu.Image = ListContextImportRawMenu.Image = importIcon;
            EditCopyMenu.Image = ListContextCopyMenu.Image = copyIcon;
            EditRenameMenu.Image = ListContextRenameMenu.Image = renameIcon;
            EditDeleteMenu.Image = ListContextDeleteMenu.Image = deleteIcon;
            TreeContextWinExplorerMenu.Image = LoadProjectMenuIcon("windows.png") ?? CreateToolbarIcon(g => DrawWindowIcon(g, FilledIconPalette.Exe));
        }

        private void AddFileIcon(string key, Action<Graphics> paint)
        {
            FileImageList16.Images.Add(key, CreateIconBitmap(16, paint));
        }

        private Image CreateToolbarIcon(Action<Graphics> paint)
        {
            return CreateIconBitmap(18, paint);
        }

        private Bitmap CreateIconBitmap(int size, Action<Graphics> paint)
        {
            var bmp = new Bitmap(size, size);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                paint(g);
            }
            return bmp;
        }

        private void DrawLogoIcon(Graphics g)
        {
            using (var brush = new SolidBrush(Color.FromArgb(96, 165, 250)))
            using (var dark = new SolidBrush(Color.FromArgb(30, 64, 175)))
            {
                g.FillEllipse(brush, 1, 1, 14, 14);
                g.FillEllipse(dark, 5, 5, 6, 6);
            }
        }

        private void DrawFolder(Graphics g, Color color)
        {
            using (var brush = new SolidBrush(color))
            using (var shade = new SolidBrush(ControlPaint.Dark(color, 0.18F)))
            {
                g.FillRectangle(shade, 1, 4, 14, 10);
                g.FillRectangle(brush, 1, 6, 14, 8);
                g.FillRectangle(brush, 2, 3, 6, 3);
            }
        }

        private void DrawArchive(Graphics g, Color color)
        {
            using (var brush = new SolidBrush(color))
            using (var line = new SolidBrush(Color.FromArgb(30, 30, 30)))
            {
                g.FillRectangle(brush, 2, 2, 12, 12);
                for (int y = 4; y < 13; y += 3) g.FillRectangle(line, 5, y, 6, 1);
            }
        }

        private void DrawDocument(Graphics g, Color color)
        {
            using (var brush = new SolidBrush(color))
            using (var fold = new SolidBrush(ControlPaint.Light(color, 0.35F)))
            {
                g.FillRectangle(brush, 3, 1, 9, 14);
                g.FillPolygon(fold, new[] { new Point(9, 1), new Point(12, 4), new Point(9, 4) });
            }
        }

        private void DrawMapIcon(Graphics g, Color color)
        {
            using (var brush = new SolidBrush(color))
            {
                g.FillPolygon(brush, new[] { new Point(2, 3), new Point(6, 1), new Point(10, 3), new Point(14, 1), new Point(14, 13), new Point(10, 15), new Point(6, 13), new Point(2, 15) });
            }
        }

        private void DrawNodesIcon(Graphics g, Color color)
        {
            using (var pen = new Pen(color, 2F))
            using (var brush = new SolidBrush(color))
            {
                g.DrawLine(pen, 4, 5, 12, 4);
                g.DrawLine(pen, 4, 5, 9, 12);
                g.FillEllipse(brush, 2, 3, 4, 4);
                g.FillEllipse(brush, 10, 2, 4, 4);
                g.FillEllipse(brush, 7, 10, 4, 4);
            }
        }

        private void DrawCogIcon(Graphics g, Color color)
        {
            using (var brush = new SolidBrush(color))
            {
                g.FillEllipse(brush, 3, 3, 10, 10);
                using (var clear = new SolidBrush(Color.FromArgb(24, 24, 24)))
                {
                    g.FillEllipse(clear, 6, 6, 4, 4);
                }
            }
        }

        private void DrawWindowIcon(Graphics g, Color color)
        {
            using (var brush = new SolidBrush(color))
            {
                g.FillRectangle(brush, 2, 3, 12, 10);
                using (var clear = new SolidBrush(Color.FromArgb(24, 24, 24)))
                {
                    g.FillRectangle(clear, 3, 5, 10, 1);
                }
            }
        }

        private void DrawCubeIcon(Graphics g, Color color)
        {
            using (var brush = new SolidBrush(color))
            using (var dark = new SolidBrush(ControlPaint.Dark(color)))
            using (var light = new SolidBrush(ControlPaint.Light(color)))
            {
                g.FillPolygon(brush, new[] { new Point(8, 1), new Point(14, 4), new Point(8, 7), new Point(2, 4) });
                g.FillPolygon(dark, new[] { new Point(2, 5), new Point(8, 8), new Point(8, 15), new Point(2, 11) });
                g.FillPolygon(light, new[] { new Point(14, 5), new Point(8, 8), new Point(8, 15), new Point(14, 11) });
            }
        }

        private void DrawSceneIcon(Graphics g, Color color)
        {
            using (var brush = new SolidBrush(color))
            {
                g.FillRectangle(brush, 2, 2, 12, 12);
                using (var dark = new SolidBrush(Color.FromArgb(24, 24, 24)))
                {
                    g.FillPolygon(dark, new[] { new Point(3, 12), new Point(7, 7), new Point(10, 12) });
                    g.FillEllipse(dark, 10, 4, 2, 2);
                }
            }
        }

        private void DrawScriptIcon(Graphics g, Color color)
        {
            DrawDocument(g, color);
            using (var dark = new SolidBrush(Color.FromArgb(24, 24, 24)))
            {
                g.FillRectangle(dark, 5, 5, 5, 1);
                g.FillRectangle(dark, 5, 8, 6, 1);
                g.FillRectangle(dark, 5, 11, 4, 1);
            }
        }

        private void DrawFilmIcon(Graphics g, Color color)
        {
            using (var brush = new SolidBrush(color))
            using (var clear = new SolidBrush(Color.FromArgb(24, 24, 24)))
            {
                g.FillRectangle(brush, 2, 2, 12, 12);
                for (int y = 3; y < 13; y += 3)
                {
                    g.FillRectangle(clear, 3, y, 2, 1);
                    g.FillRectangle(clear, 11, y, 2, 1);
                }
            }
        }

        private void DrawImageIcon(Graphics g, Color color)
        {
            using (var brush = new SolidBrush(color))
            using (var clear = new SolidBrush(Color.FromArgb(24, 24, 24)))
            {
                g.FillRectangle(brush, 2, 3, 12, 10);
                g.FillEllipse(clear, 10, 5, 2, 2);
                g.FillPolygon(clear, new[] { new Point(3, 12), new Point(7, 8), new Point(10, 12) });
            }
        }

        private void DrawAnimationIcon(Graphics g, Color color)
        {
            using (var brush = new SolidBrush(color))
            {
                g.FillEllipse(brush, 2, 6, 4, 4);
                g.FillEllipse(brush, 7, 3, 4, 4);
                g.FillEllipse(brush, 11, 9, 4, 4);
            }
        }

        private void DrawBlocksIcon(Graphics g, Color color)
        {
            using (var brush = new SolidBrush(color))
            {
                g.FillRectangle(brush, 2, 2, 5, 5);
                g.FillRectangle(brush, 9, 2, 5, 5);
                g.FillRectangle(brush, 5, 9, 6, 5);
            }
        }

        private void DrawLibraryIcon(Graphics g, Color color)
        {
            using (var brush = new SolidBrush(color))
            {
                g.FillRectangle(brush, 2, 3, 3, 10);
                g.FillRectangle(brush, 6, 2, 3, 11);
                g.FillRectangle(brush, 10, 4, 4, 9);
            }
        }

        private void DrawProcessIcon(Graphics g, Color color)
        {
            using (var brush = new SolidBrush(color))
            {
                g.FillRectangle(brush, 3, 3, 4, 4);
                g.FillRectangle(brush, 9, 3, 4, 4);
                g.FillRectangle(brush, 6, 9, 4, 4);
            }
        }

        private void DrawSoundIcon(Graphics g, Color color)
        {
            using (var brush = new SolidBrush(color))
            using (var pen = new Pen(color, 2F))
            {
                g.FillPolygon(brush, new[] { new Point(2, 7), new Point(5, 7), new Point(9, 4), new Point(9, 12), new Point(5, 9), new Point(2, 9) });
                g.DrawArc(pen, 8, 5, 5, 6, -45, 90);
            }
        }

        private void DrawArrow(Graphics g, Color color, ArrowDirection direction)
        {
            Point[] points;
            switch (direction)
            {
                case ArrowDirection.Up:
                    points = new[] { new Point(9, 3), new Point(15, 11), new Point(11, 11), new Point(11, 16), new Point(7, 16), new Point(7, 11), new Point(3, 11) };
                    break;
                case ArrowDirection.Down:
                    points = new[] { new Point(9, 15), new Point(15, 7), new Point(11, 7), new Point(11, 2), new Point(7, 2), new Point(7, 7), new Point(3, 7) };
                    break;
                case ArrowDirection.Left:
                    points = new[] { new Point(3, 9), new Point(11, 3), new Point(11, 7), new Point(16, 7), new Point(16, 11), new Point(11, 11), new Point(11, 15) };
                    break;
                default:
                    points = new[] { new Point(15, 9), new Point(7, 3), new Point(7, 7), new Point(2, 7), new Point(2, 11), new Point(7, 11), new Point(7, 15) };
                    break;
            }
            using (var brush = new SolidBrush(color)) g.FillPolygon(brush, points);
        }

        private void DrawRefresh(Graphics g, Color color)
        {
            using (var pen = new Pen(color, 2.4F))
            using (var brush = new SolidBrush(color))
            {
                g.DrawArc(pen, 4, 4, 10, 10, 30, 290);
                g.FillPolygon(brush, new[] { new Point(13, 3), new Point(16, 7), new Point(11, 7) });
            }
        }

        private void DrawEdit(Graphics g, Color color)
        {
            using (var pen = new Pen(color, 3F))
            using (var brush = new SolidBrush(color))
            {
                g.DrawLine(pen, 5, 13, 13, 5);
                g.FillPolygon(brush, new[] { new Point(4, 14), new Point(7, 13), new Point(5, 11) });
            }
        }

        private void DrawSearch(Graphics g, Color color)
        {
            using (var pen = new Pen(color, 2.2F))
            {
                g.DrawEllipse(pen, 3, 3, 8, 8);
                g.DrawLine(pen, 10, 10, 15, 15);
            }
        }

        private void DrawFilter(Graphics g, Color color)
        {
            using (var brush = new SolidBrush(color))
            {
                g.FillPolygon(brush, new[] { new Point(3, 4), new Point(15, 4), new Point(10, 10), new Point(10, 15), new Point(8, 15), new Point(8, 10) });
            }
        }

        private void DrawEye(Graphics g, Color color)
        {
            using (var brush = new SolidBrush(color))
            {
                g.FillEllipse(brush, 2, 5, 14, 8);
                using (var clear = new SolidBrush(Color.FromArgb(24, 24, 24)))
                {
                    g.FillEllipse(clear, 7, 7, 4, 4);
                }
            }
        }

        private void DrawHex(Graphics g, Color color)
        {
            using (var brush = new SolidBrush(color))
            {
                g.FillPolygon(brush, new[] { new Point(6, 2), new Point(12, 2), new Point(16, 9), new Point(12, 16), new Point(6, 16), new Point(2, 9) });
            }
        }

        private void DrawCopy(Graphics g, Color color)
        {
            using (var brush = new SolidBrush(color))
            {
                g.FillRectangle(brush, 4, 2, 9, 11);
                using (var shade = new SolidBrush(ControlPaint.Dark(color, 0.25F)))
                {
                    g.FillRectangle(shade, 7, 5, 9, 11);
                }
            }
        }

        private void DrawTrash(Graphics g, Color color)
        {
            using (var brush = new SolidBrush(color))
            {
                g.FillRectangle(brush, 5, 6, 9, 10);
                g.FillRectangle(brush, 4, 4, 11, 2);
                g.FillRectangle(brush, 7, 2, 5, 2);
            }
        }

        private void LayoutExplorerShell()
        {
            if (MainSplitContainer == null) return;

            var menuHeight = MainMenu?.Height ?? 0;
            var headerHeight = ExplorerHeaderPanel?.Height ?? 0;
            var toolbarHeight = (MainToolbar != null && MainToolbar.Visible) ? MainToolbar.Height : 0;
            var statusHeight = MainStatusBar?.Height ?? 0;
            var contentTop = menuHeight + headerHeight + toolbarHeight;
            var contentHeight = Math.Max(0, ClientSize.Height - contentTop - statusHeight);

            if (MainMenu != null)
            {
                MainMenu.Dock = DockStyle.None;
                MainMenu.AutoSize = false;
                MainMenu.Location = Point.Empty;
                MainMenu.Width = ClientSize.Width;
                MainMenu.Height = menuHeight;
                MainMenu.BringToFront();
            }

            if (ExplorerHeaderPanel != null)
            {
                ExplorerHeaderPanel.Location = new Point(0, menuHeight);
                ExplorerHeaderPanel.Width = ClientSize.Width;
                LayoutHeader();
            }

            if (MainToolbar != null)
            {
                MainToolbar.Dock = DockStyle.None;
                MainToolbar.Location = new Point(0, menuHeight + headerHeight);
                MainToolbar.Width = ClientSize.Width;
            }

            if (MainStatusBar != null)
            {
                MainStatusBar.Dock = DockStyle.None;
                MainStatusBar.Location = new Point(0, Math.Max(0, ClientSize.Height - statusHeight));
                MainStatusBar.Width = ClientSize.Width;
            }

            MainSplitContainer.Bounds = new Rectangle(0, contentTop, ClientSize.Width, contentHeight);
            if (MainSplitContainer.SplitterDistance < 220)
            {
                MainSplitContainer.SplitterDistance = Math.Min(260, Math.Max(180, ClientSize.Width / 4));
            }
        }

        private void LayoutExplorerContent()
        {
            if ((ExplorerListHostPanel == null) || (ExplorerBreadcrumbPanel == null) || (ExplorerDetailsPanel == null)) return;

            var surface = MainSplitContainer.Panel2;
            var breadcrumbHeight = ExplorerBreadcrumbPanel.Height;
            var detailsWidth = 0;
            var gap = detailsWidth > 0 ? 1 : 0;
            var listWidth = Math.Max(0, surface.ClientSize.Width - detailsWidth - gap);
            var listHeight = Math.Max(0, surface.ClientSize.Height - breadcrumbHeight);

            ExplorerBreadcrumbPanel.Bounds = new Rectangle(0, 0, surface.ClientSize.Width, breadcrumbHeight);
            if (detailsWidth > 0)
            {
                ExplorerDetailsPanel.Bounds = new Rectangle(surface.ClientSize.Width - detailsWidth, breadcrumbHeight, detailsWidth, listHeight);
                ExplorerDetailsPanel.Visible = true;
            }
            else
            {
                ExplorerDetailsPanel.Bounds = Rectangle.Empty;
                ExplorerDetailsPanel.Visible = false;
            }
            ExplorerListHostPanel.Bounds = new Rectangle(0, breadcrumbHeight, listWidth, listHeight);

            var width = Math.Max(0, ExplorerListHostPanel.ClientSize.Width);
            var listTop = Math.Max(8, MainListView.Top);
            var height = Math.Max(0, ExplorerListHostPanel.ClientSize.Height - listTop);

            MainListView.Bounds = new Rectangle(12, listTop, Math.Max(0, width - 24), Math.Max(0, height - 12));
            EditModeBaseWarningPanel.Width = width;
            EditModeModsWarningPanel.Width = width;
            ApplyRoundedRegion(ExplorerDetailsPanel, 8);
            ForceMainListViewRepaint();
        }

        private void UpdateBreadcrumbs()
        {
            if (ExplorerBreadcrumbPanel == null) return;

            SuspendControlRedraw(ExplorerBreadcrumbPanel);
            ExplorerBreadcrumbPanel.SuspendLayout();
            try
            {
                ExplorerBreadcrumbPanel.Controls.Clear();

                var folders = new List<MainTreeFolder>();
                var folder = CurrentFolder;
                while (folder != null)
                {
                    folders.Add(folder);
                    folder = folder.Parent;
                }
                folders.Reverse();

                ExplorerBreadcrumbPanel.Controls.Add(CreatePathBar(folders));

                ExplorerStatsChipLabel = CreateStatsChip();
                ExplorerStatsChipLabel.Visible = false;
                UpdateStatsChip();
            }
            finally
            {
                ExplorerBreadcrumbPanel.ResumeLayout();
                ResumeControlRedraw(ExplorerBreadcrumbPanel, true);
            }
        }

        private Control CreatePathBar(List<MainTreeFolder> folders)
        {
            var pathBar = new BreadcrumbPathBar
            {
                AutoSize = false,
                Width = Math.Max(260, MainSplitContainer.Panel2.ClientSize.Width - 12),
                Height = 26,
                Font = new Font("Segoe UI", 9F),
                ForeColor = IosPalette.Text,
                BackColor = IosPalette.Control,
                Margin = new Padding(0),
                Padding = new Padding(10, 4, 10, 4),
                Segments = BuildPathSegments(folders),
                SeparatorColor = IosPalette.SecondaryText,
                BorderColor = IosPalette.Separator
            };
            pathBar.Resize += (s, e) => ApplyRoundedRegion(pathBar, 4);
            pathBar.DoubleClick += (s, e) =>
            {
                if (CurrentFolder != null)
                {
                    Navigate(CurrentFolder);
                }
            };
            return pathBar;
        }

        private List<string> BuildPathSegments(List<MainTreeFolder> folders)
        {
            var segments = new List<string>();
            if ((folders == null) || (folders.Count == 0))
            {
                segments.Add(UiText.T("value.ready", "Готово"));
                return segments;
            }

            for (var i = 0; i < folders.Count; i++)
            {
                var name = folders[i]?.Name;
                segments.Add(string.IsNullOrEmpty(name) ? UiText.T("value.root", "Корень") : name);
            }
            return segments;
        }

        private Label CreateStatsChip()
        {
            var label = new Label
            {
                AutoSize = true,
                Font = new Font("Segoe UI", 8.5F, FontStyle.Bold),
                ForeColor = IosPalette.Accent,
                BackColor = IosPalette.AccentSoft,
                Margin = new Padding(8, 1, 0, 0),
                Padding = new Padding(10, 5, 10, 5),
                Text = UiText.T("status.indexReady", "Индекс готов")
            };
            label.Resize += (s, e) => ApplyRoundedRegion(label, 4);
            return label;
        }

        private Control CreateBreadcrumbButton(MainTreeFolder folder)
        {
            var button = new Button
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                ForeColor = IosPalette.Accent,
                BackColor = IosPalette.Control,
                Text = string.IsNullOrEmpty(folder.Name) ? UiText.T("value.root", "Корень") : folder.Name,
                Tag = folder,
                Margin = new Padding(0, 0, 6, 0),
                Padding = new Padding(10, 2, 10, 2),
                Height = 28
            };
            button.FlatAppearance.BorderSize = 0;
            button.Resize += (s, e) => ApplyRoundedRegion(button, 4);
            button.Click += (s, e) =>
            {
                if (button.Tag is MainTreeFolder target)
                {
                    Navigate(target);
                }
            };
            return button;
        }

        private Control CreateBreadcrumbLabel(string text)
        {
            return new Label
            {
                AutoSize = true,
                Font = new Font("Segoe UI", 9F),
                ForeColor = IosPalette.SecondaryText,
                Text = text,
                Margin = new Padding(0, 6, 6, 0)
            };
        }

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int SetWindowTheme(IntPtr hwnd, string pszSubAppName, string pszSubIdList);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetClientRect(IntPtr hWnd, out NativeRect lpRect);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        private static void ApplyDarkNativeScrollBars(Control control)
        {
            if (control == null || control.IsDisposed) return;

            try
            {
                if (control.IsHandleCreated)
                {
                    SetWindowTheme(control.Handle, "DarkMode_Explorer", null);
                }
                else
                {
                    control.HandleCreated -= Control_HandleCreatedApplyDarkScrollBars;
                    control.HandleCreated += Control_HandleCreatedApplyDarkScrollBars;
                }
            }
            catch
            {
                // Native scrollbar theming is best-effort and OS-version dependent.
            }
        }

        private static void Control_HandleCreatedApplyDarkScrollBars(object sender, EventArgs e)
        {
            ApplyDarkNativeScrollBars(sender as Control);
        }

        private sealed class NavigationFadeOverlay : Control
        {
            private const int FadeDurationMs = 140;
            private readonly Bitmap Snapshot;
            private readonly System.Windows.Forms.Timer FadeTimer;
            private readonly Stopwatch FadeStopwatch = new Stopwatch();
            private Action Completed;
            private float Opacity = 1F;

            private NavigationFadeOverlay(Bitmap snapshot)
            {
                Snapshot = snapshot;
                FadeTimer = new System.Windows.Forms.Timer { Interval = 15 };
                FadeTimer.Tick += FadeTimer_Tick;

                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
                BackColor = Color.Transparent;
                Enabled = false;
            }

            public static NavigationFadeOverlay CaptureSurface(Control surface)
            {
                if ((surface == null) || surface.IsDisposed || !surface.IsHandleCreated)
                {
                    return null;
                }

                var size = surface.ClientSize;
                if ((size.Width <= 1) || (size.Height <= 1))
                {
                    return null;
                }

                Bitmap snapshot = null;
                try
                {
                    snapshot = new Bitmap(size.Width, size.Height);
                    surface.DrawToBitmap(snapshot, new Rectangle(Point.Empty, size));

                    var overlay = new NavigationFadeOverlay(snapshot)
                    {
                        Bounds = surface.ClientRectangle,
                        Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
                    };

                    surface.Controls.Add(overlay);
                    overlay.BringToFront();
                    return overlay;
                }
                catch
                {
                    snapshot?.Dispose();
                    return null;
                }
            }

            public void FadeAndDispose(Action completed)
            {
                if (IsDisposed)
                {
                    completed?.Invoke();
                    return;
                }

                Completed = completed;
                FadeStopwatch.Restart();
                FadeTimer.Start();
                Invalidate();
            }

            private void FadeTimer_Tick(object sender, EventArgs e)
            {
                var progress = Math.Min(1F, (float)FadeStopwatch.Elapsed.TotalMilliseconds / FadeDurationMs);
                Opacity = 1F - progress;

                if (progress >= 1F)
                {
                    Dispose();
                    Completed?.Invoke();
                    Completed = null;
                    return;
                }

                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                if ((Snapshot == null) || (Opacity <= 0F))
                {
                    return;
                }

                using (var attributes = new ImageAttributes())
                {
                    var matrix = new ColorMatrix
                    {
                        Matrix33 = Opacity
                    };
                    attributes.SetColorMatrix(matrix, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                    e.Graphics.DrawImage(
                        Snapshot,
                        ClientRectangle,
                        0,
                        0,
                        Snapshot.Width,
                        Snapshot.Height,
                        GraphicsUnit.Pixel,
                        attributes);
                }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    FadeTimer.Stop();
                    FadeTimer.Dispose();
                    Snapshot.Dispose();
                }

                base.Dispose(disposing);
            }
        }

        private static void EnableDoubleBufferedControl(Control control)
        {
            if (control == null) return;

            try
            {
                var property = typeof(Control).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                property?.SetValue(control, true, null);
            }
            catch
            {
                // Best-effort; native ListView repaint is still forced explicitly.
            }
        }

        private void BeginExplorerNavigationTransition()
        {
            ClearExplorerNavigationTransitionOverlays();

            AddExplorerNavigationTransitionOverlay(MainSplitContainer?.Panel1);
            AddExplorerNavigationTransitionOverlay(MainSplitContainer?.Panel2);
        }

        private void AddExplorerNavigationTransitionOverlay(Control surface)
        {
            var overlay = NavigationFadeOverlay.CaptureSurface(surface);
            if (overlay == null)
            {
                return;
            }

            ExplorerNavigationTransitionOverlays.Add(overlay);
        }

        private void EndExplorerNavigationTransition()
        {
            if (ExplorerNavigationTransitionOverlays.Count == 0)
            {
                return;
            }

            foreach (var overlay in ExplorerNavigationTransitionOverlays.ToArray())
            {
                overlay.FadeAndDispose(() => ExplorerNavigationTransitionOverlays.Remove(overlay));
            }
        }

        private void ClearExplorerNavigationTransitionOverlays()
        {
            foreach (var overlay in ExplorerNavigationTransitionOverlays.ToArray())
            {
                overlay.Dispose();
            }

            ExplorerNavigationTransitionOverlays.Clear();
        }

        private void SuspendControlRedraw(Control control)
        {
            if ((control == null) || control.IsDisposed)
            {
                return;
            }

            if (!ControlRedrawSuspendCounts.TryGetValue(control, out var count))
            {
                count = 0;
            }

            ControlRedrawSuspendCounts[control] = count + 1;
            if ((count == 0) && control.IsHandleCreated)
            {
                SendMessage(control.Handle, WmSetRedraw, IntPtr.Zero, IntPtr.Zero);
            }
        }

        private void ResumeControlRedraw(Control control, bool repaint)
        {
            if ((control == null) || !ControlRedrawSuspendCounts.TryGetValue(control, out var count))
            {
                return;
            }

            count--;
            if (count > 0)
            {
                ControlRedrawSuspendCounts[control] = count;
                return;
            }

            ControlRedrawSuspendCounts.Remove(control);
            if (!control.IsDisposed && control.IsHandleCreated)
            {
                SendMessage(control.Handle, WmSetRedraw, new IntPtr(1), IntPtr.Zero);
            }

            if (repaint && !control.IsDisposed)
            {
                control.Invalidate(true);
                if (control.IsHandleCreated)
                {
                    RedrawWindow(
                        control.Handle,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        RedrawWindowInvalidate | RedrawWindowInternalPaint | RedrawWindowAllChildren | RedrawWindowUpdateNow);
                }
                else
                {
                    control.Update();
                }
            }
        }

        private void SuspendExplorerNavigationRedraw()
        {
            ExplorerNavigationRedrawSuspendCount++;
            if (ExplorerNavigationRedrawSuspendCount > 1)
            {
                return;
            }

            SuspendControlRedraw(MainTreeView);
            SuspendControlRedraw(ExplorerBreadcrumbPanel);
            SuspendControlRedraw(LocationTextBox?.Control);
            SuspendControlRedraw(ExplorerHeaderPanel);
        }

        private void ResumeExplorerNavigationRedraw(bool repaint)
        {
            if (ExplorerNavigationRedrawSuspendCount <= 0)
            {
                return;
            }

            ExplorerNavigationRedrawSuspendCount--;
            if (ExplorerNavigationRedrawSuspendCount > 0)
            {
                return;
            }

            ResumeControlRedraw(ExplorerHeaderPanel, repaint);
            ResumeControlRedraw(LocationTextBox?.Control, repaint);
            ResumeControlRedraw(ExplorerBreadcrumbPanel, repaint);
            ResumeControlRedraw(MainTreeView, repaint);
        }

        private void SuspendMainListViewRedraw()
        {
            if ((MainListView == null) || MainListView.IsDisposed)
            {
                return;
            }

            MainListViewRedrawSuspendCount++;
            if ((MainListViewRedrawSuspendCount == 1) && MainListView.IsHandleCreated)
            {
                SendMessage(MainListView.Handle, WmSetRedraw, IntPtr.Zero, IntPtr.Zero);
            }
        }

        private void ResumeMainListViewRedraw(bool repaint)
        {
            if (MainListViewRedrawSuspendCount <= 0)
            {
                return;
            }

            MainListViewRedrawSuspendCount--;
            if (MainListViewRedrawSuspendCount > 0)
            {
                return;
            }

            if ((MainListView != null) && !MainListView.IsDisposed && MainListView.IsHandleCreated)
            {
                SendMessage(MainListView.Handle, WmSetRedraw, new IntPtr(1), IntPtr.Zero);
            }

            if (repaint)
            {
                ForceMainListViewRepaint();
            }
        }

        private void ForceMainListViewRepaint()
        {
            if ((MainListView == null) || MainListView.IsDisposed) return;
            if (MainListViewRedrawSuspendCount > 0) return;

            MainListView.Invalidate(true);
            if (MainListView.IsHandleCreated)
            {
                RedrawWindow(
                    MainListView.Handle,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    RedrawWindowInvalidate | RedrawWindowInternalPaint | RedrawWindowAllChildren | RedrawWindowUpdateNow);
            }
            else
            {
                MainListView.Update();
            }
        }

        private void MainListView_SizeChangedExplorer(object sender, EventArgs e)
        {
            UpdateMainListViewFillerColumn();
            ForceMainListViewRepaint();
        }

        private void MainListView_ColumnWidthChangedExplorer(object sender, ColumnWidthChangedEventArgs e)
        {
            UpdateMainListViewFillerColumn();
            ForceMainListViewRepaint();
        }

        private void UpdateMainListViewFillerColumn()
        {
            if ((MainListView == null) || MainListView.IsDisposed || (MainListView.Columns.Count == 0)) return;

            var fixedWidth = 0;
            for (var i = 0; i < MainListView.Columns.Count - 1; i++)
            {
                fixedWidth += MainListView.Columns[i].Width;
            }

            var fillerWidth = Math.Max(80, GetMainListViewHeaderClientWidth() - fixedWidth);
            var fillerColumn = MainListView.Columns[MainListView.Columns.Count - 1];
            if (fillerColumn.Width != fillerWidth)
            {
                fillerColumn.Width = fillerWidth;
            }
        }

        private int GetMainListViewHeaderClientWidth()
        {
            if ((MainListView == null) || MainListView.IsDisposed)
            {
                return 0;
            }

            if (MainListView.IsHandleCreated)
            {
                var headerHandle = SendMessage(MainListView.Handle, LvmGetHeader, IntPtr.Zero, IntPtr.Zero);
                if ((headerHandle != IntPtr.Zero) && GetClientRect(headerHandle, out var rect))
                {
                    return Math.Max(0, rect.Right - rect.Left);
                }
            }

            return Math.Max(0, MainListView.ClientSize.Width);
        }

        private void MainListView_DrawColumnHeaderExplorer(object sender, DrawListViewColumnHeaderEventArgs e)
        {
            using (var background = new SolidBrush(IosPalette.Layer))
            using (var separator = new Pen(IosPalette.Separator))
            using (var text = new SolidBrush(IosPalette.SecondaryText))
            {
                e.Graphics.FillRectangle(background, e.Bounds);
                e.Graphics.DrawLine(separator, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);

                var textBounds = new Rectangle(e.Bounds.Left + 10, e.Bounds.Top, e.Bounds.Width - 16, e.Bounds.Height);
                TextRenderer.DrawText(e.Graphics, e.Header.Text, new Font(MainListView.Font, FontStyle.Bold), textBounds, IosPalette.SecondaryText, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
        }

        private void MainListView_DrawItemExplorer(object sender, DrawListViewItemEventArgs e)
        {
            if (MainListView.View != System.Windows.Forms.View.Details)
            {
                e.DrawDefault = true;
            }
        }

        private void MainListView_DrawSubItemExplorer(object sender, DrawListViewSubItemEventArgs e)
        {
            if (MainListView.View != System.Windows.Forms.View.Details)
            {
                e.DrawDefault = true;
                return;
            }

            if ((e.ColumnIndex == 0) && (MainListDrawLogRemaining > 0))
            {
                MainListDrawLogRemaining--;
                LogDebug("LISTPAINT",
                    "Draw index=" + e.ItemIndex.ToString()
                    + " text=" + (e.Item?.Text ?? "(null)")
                    + " bounds=" + e.Bounds.ToString()
                    + " mode=" + (MainListMaterializedMode ? "materialized" : "virtual"));
            }

            var item = e.Item.Tag as MainListItem;
            if (item?.IsGroupHeader == true)
            {
                DrawMainListGroupHeader(e.Graphics, e.Bounds, item, e.ColumnIndex == 0);
                return;
            }

            var selected = e.Item.Selected;
            var rowBounds = e.Item.Bounds;
            var cellBounds = e.Bounds;
            var backgroundColor = selected ? IosPalette.Selected : IosPalette.Layer;
            var textColor = selected ? IosPalette.Text : IosPalette.Text;
            var secondaryColor = selected ? IosPalette.Text : IosPalette.SecondaryText;

            using (var background = new SolidBrush(backgroundColor))
            {
                e.Graphics.FillRectangle(background, cellBounds);
            }

            if (selected && (e.ColumnIndex == 0))
            {
                using (var accent = new SolidBrush(IosPalette.Accent))
                {
                    e.Graphics.FillRoundedRectangle(accent, new Rectangle(rowBounds.Left + 6, rowBounds.Top + 6, 3, Math.Max(4, rowBounds.Height - 12)), 2);
                }
            }

            if (e.ColumnIndex == 0)
            {
                DrawListIcon(e.Graphics, e.Item.ImageIndex, cellBounds, selected);
            }

            var leftPadding = e.ColumnIndex == 0 ? 34 : 12;
            var color = e.ColumnIndex == 0 ? textColor : secondaryColor;
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
            var textBounds = new Rectangle(cellBounds.Left + leftPadding, cellBounds.Top + 1, Math.Max(0, cellBounds.Width - leftPadding - 8), cellBounds.Height - 2);
            TextRenderer.DrawText(e.Graphics, e.SubItem.Text, MainListView.Font, textBounds, color, flags);

            using (var separator = new Pen(IosPalette.Control))
            {
                e.Graphics.DrawLine(separator, cellBounds.Left, cellBounds.Bottom - 1, cellBounds.Right, cellBounds.Bottom - 1);
            }
        }

        private void DrawMainListGroupHeader(Graphics graphics, Rectangle cellBounds, MainListItem item, bool drawText)
        {
            using (var background = new SolidBrush(IosPalette.Layer))
            {
                graphics.FillRectangle(background, cellBounds);
            }

            if (!drawText) return;

            var headerText = IosPalette.Text;
            const int CategoryTextIndent = 18;
            var textBounds = new Rectangle(cellBounds.Left + CategoryTextIndent, cellBounds.Top + 1, Math.Max(0, cellBounds.Width - CategoryTextIndent - 8), Math.Max(0, cellBounds.Height - 2));
            using (var headerFont = new Font(MainListView.Font.FontFamily, MainListView.Font.Size + 0.25f, FontStyle.Bold))
            {
                TextRenderer.DrawText(graphics, item.Name, headerFont, textBounds, headerText, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
        }

        private void DrawListIcon(Graphics graphics, int imageIndex, Rectangle bounds, bool selected)
        {
            if ((imageIndex < 0) || (imageIndex >= FileImageList16.Images.Count)) return;

            var iconBounds = new Rectangle(bounds.Left + 14, bounds.Top + Math.Max(0, (bounds.Height - 16) / 2), 16, 16);
            if (selected)
            {
                using (var glow = new SolidBrush(IosPalette.ControlHover))
                {
                    graphics.FillRoundedRectangle(glow, new Rectangle(iconBounds.Left - 3, iconBounds.Top - 3, 22, 22), 4);
                }
            }
            graphics.DrawImage(FileImageList16.Images[imageIndex], iconBounds);
        }

        private void MainListView_SelectedIndexChangedPreview(object sender, EventArgs e)
        {
            MainListItem item = null;
            if ((MainListView.SelectedIndices.Count == 1) && (CurrentFiles != null))
            {
                var index = MainListView.SelectedIndices[0];
                if ((index >= 0) && (index < CurrentFiles.Count))
                {
                    item = CurrentFiles[index];
                    if (item?.IsGroupHeader == true) item = null;
                }
            }
            UpdateDetailsPanel(item);
        }

        private void ExplorerScheduleFilterUpdate()
        {
            // Search now runs explicitly by scope; text changes stay passive.
        }

        private void ExplorerFilterDebounceTimer_Tick(object sender, EventArgs e)
        {
            ExplorerFilterDebounceTimer.Stop();
        }

        private void UpdateListIndex()
        {
            ExplorerCurrentListIndex = ExplorerListIndex.From(CurrentFiles, CanPreviewItem);
            UpdateStatsChip();
        }

        private void UpdateStatsChip()
        {
            if (ExplorerStatsChipLabel == null) return;
            ExplorerStatsChipLabel.Text = ExplorerCurrentListIndex.ToChipText(CurrentFolder);
        }

        private void UpdateFolderWatcher()
        {
            var folder = CurrentFolder;
            var watchPath = ((folder != null) &&
                             !folder.IsSearchResults &&
                             (folder.RpfFolder == null) &&
                             !string.IsNullOrEmpty(folder.FullPath) &&
                             Directory.Exists(folder.FullPath))
                ? folder.FullPath
                : null;

            if (string.Equals(ExplorerWatchedPath, watchPath, StringComparison.InvariantCultureIgnoreCase))
            {
                return;
            }

            ExplorerFolderRefreshTimer?.Stop();
            if (ExplorerFolderWatcher != null)
            {
                ExplorerFolderWatcher.EnableRaisingEvents = false;
                ExplorerFolderWatcher.Dispose();
                ExplorerFolderWatcher = null;
            }

            ExplorerWatchedPath = watchPath;
            if (watchPath == null) return;

            ExplorerFolderWatcher = new FileSystemWatcher(watchPath)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            ExplorerFolderWatcher.Created += ExplorerFolderWatcher_Changed;
            ExplorerFolderWatcher.Deleted += ExplorerFolderWatcher_Changed;
            ExplorerFolderWatcher.Renamed += ExplorerFolderWatcher_Changed;
            ExplorerFolderWatcher.Changed += ExplorerFolderWatcher_Changed;
            ExplorerFolderWatcher.EnableRaisingEvents = true;
        }

        private void StopFolderWatcher()
        {
            ExplorerFolderRefreshTimer?.Stop();
            ExplorerFilterDebounceTimer?.Stop();
            if (ExplorerFolderWatcher == null) return;

            ExplorerFolderWatcher.EnableRaisingEvents = false;
            ExplorerFolderWatcher.Dispose();
            ExplorerFolderWatcher = null;
            ExplorerWatchedPath = null;
        }

        private void ExplorerFolderWatcher_Changed(object sender, FileSystemEventArgs e)
        {
            if (IsDisposed || !IsHandleCreated) return;

            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (IsFolderWatcherSuppressed(e?.FullPath))
                    {
                        return;
                    }

                    ExplorerFolderStructureRefreshPending |= e == null || e.ChangeType != WatcherChangeTypes.Changed;
                    ExplorerFolderRefreshTimer.Stop();
                    ExplorerFolderRefreshTimer.Start();
                }));
            }
            catch
            {
            }
        }

        private void ExplorerFolderRefreshTimer_Tick(object sender, EventArgs e)
        {
            ExplorerFolderRefreshTimer.Stop();

            if (!Ready || Searching || CurrentFolder == null) return;
            if (!string.Equals(CurrentFolder.FullPath, ExplorerWatchedPath, StringComparison.InvariantCultureIgnoreCase)) return;
            if (!Directory.Exists(ExplorerWatchedPath)) return;

            var structureRefresh = ExplorerFolderStructureRefreshPending;
            ExplorerFolderStructureRefreshPending = false;
            if (structureRefresh)
            {
                RefreshOpenedPhysicalFolder(CurrentFolder);
            }
            else
            {
                CurrentFolder.ListItems = null;
            }
            RefreshMainListView(true);
            UpdateDetailsPanel(null);
            UpdateStatus(UiText.T("status.folderUpdated", "Папка обновлена."));
        }

        private void SuppressFolderWatcherForInternalFileOperation(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath)) return;
            if (!string.Equals(NormalizeFavoritePath(folderPath), NormalizeFavoritePath(ExplorerWatchedPath), StringComparison.InvariantCultureIgnoreCase)) return;

            ExplorerFolderStructureRefreshPending = false;
            ExplorerFolderRefreshTimer?.Stop();
            ExplorerSuppressFolderWatcherUntilUtc = DateTime.UtcNow.AddMilliseconds(ExplorerInternalFileOperationSuppressMs);
        }

        private bool IsFolderWatcherSuppressed(string changedPath)
        {
            if (DateTime.UtcNow > ExplorerSuppressFolderWatcherUntilUtc) return false;
            if (string.IsNullOrWhiteSpace(ExplorerWatchedPath)) return false;
            if (string.IsNullOrWhiteSpace(changedPath)) return true;

            return PathIsEqualOrWithin(NormalizeFavoritePath(changedPath), NormalizeFavoritePath(ExplorerWatchedPath));
        }

        private void UpdateDetailsPanel(MainListItem item)
        {
            if ((ExplorerDetailsTextBox == null) || (ExplorerDetailsPanel == null)) return;

            if (!IsPreviewTextureItem(item))
            {
                ClearDetailsPanel();
                return;
            }

            SetDetailsContentVisible(true);
            ExplorerDetailsTitleLabel.Text = item.Name;
            ExplorerDetailsTypeLabel.Text = item.FileTypeText ?? "";
            ExplorerDetailsTextBox.Text = BuildItemDetails(item);
            UpdatePreviewPanel(item);
        }

        private void UpdatePreviewPanel(MainListItem item)
        {
            if (ExplorerDetailsPreviewBox == null) return;

            var requestId = ++ExplorerPreviewRequestId;
            if (item == null)
            {
                ShowPreviewPlaceholder(UiText.T("details.preview.selectYtd", "Выберите YTD файл для предпросмотра."));
                return;
            }

            if (!CanPreviewItem(item))
            {
                ClearDetailsPanel();
                return;
            }

            ShowPreviewPlaceholder(UiText.T("details.preview.loading", "Загрузка предпросмотра..."));

            Task.Run(() =>
            {
                var result = BuildPreview(item);
                if (IsDisposed || !IsHandleCreated)
                {
                    result.Image?.Dispose();
                    return;
                }

                try
                {
                    BeginInvoke(new Action(() => ApplyPreviewResult(requestId, result)));
                }
                catch
                {
                    result.Image?.Dispose();
                }
            });
        }

        private bool CanPreviewItem(MainListItem item)
        {
            if (item?.IsGroupHeader == true) return false;
            return IsPreviewTextureItem(item);
        }

        private bool CanPreviewItemName(string name)
        {
            return string.Equals(Path.GetExtension(name ?? string.Empty), ".ytd", StringComparison.InvariantCultureIgnoreCase);
        }

        private ExplorerPreviewResult BuildPreview(MainListItem item)
        {
            try
            {
                var ext = Path.GetExtension(item?.Name ?? string.Empty).ToLowerInvariant();
                switch (ext)
                {
                    case ".bmp":
                    case ".gif":
                    case ".jpeg":
                    case ".jpg":
                    case ".png":
                        return BuildRasterPreview(item);
                    case ".dds":
                        return BuildDdsPreview(item);
                    case ".ytd":
                        return BuildYtdPreview(item);
                    default:
                        return ExplorerPreviewResult.Placeholder("No inline preview for this file type.");
                }
            }
            catch
            {
                return ExplorerPreviewResult.Placeholder(UiText.T("details.preview.unavailable", "Предпросмотр недоступен"));
            }
        }

        private ExplorerPreviewResult BuildRasterPreview(MainListItem item)
        {
            var data = GetFileData(item);
            if ((data == null) || (data.Length == 0))
            {
                return ExplorerPreviewResult.Placeholder("Preview data is empty.");
            }

            using (var stream = new MemoryStream(data))
            using (var image = Image.FromStream(stream, false, false))
            {
                var previewImage = CreateScaledPreviewBitmap(image, ExplorerPreviewMaxDimension);
                var caption = image.Width.ToString() + " x " + image.Height.ToString();
                return ExplorerPreviewResult.ImageResult(previewImage, caption);
            }
        }

        private ExplorerPreviewResult BuildDdsPreview(MainListItem item)
        {
            var data = GetFileData(item);
            if ((data == null) || (data.Length == 0))
            {
                return ExplorerPreviewResult.Placeholder("Preview data is empty.");
            }

            var texture = DDSIO.GetTexture(data);
            if (texture == null)
            {
                return ExplorerPreviewResult.Placeholder(UiText.T("details.preview.unavailable", "Предпросмотр недоступен"));
            }

            return BuildTexturePreview(texture, "DDS texture");
        }

        private ExplorerPreviewResult BuildYtdPreview(MainListItem item)
        {
            var data = GetFileData(item);
            if ((data == null) || (data.Length == 0))
            {
                return ExplorerPreviewResult.Placeholder("Preview data is empty.");
            }

            var ytd = RpfFile.GetFile<YtdFile>(item.File, data);
            var texture = GetPreviewTexture(ytd?.TextureDict);
            if (texture == null)
            {
                return ExplorerPreviewResult.Placeholder("Texture dictionary is empty.");
            }

            var captionPrefix = string.IsNullOrEmpty(texture.Name) ? UiText.T("details.preview.topTexture", "Главная текстура") : texture.Name;
            return BuildTexturePreview(texture, captionPrefix);
        }

        private ExplorerPreviewResult BuildTexturePreview(Texture texture, string captionPrefix)
        {
            int width;
            int height;
            var previewImage = CreateTexturePreviewBitmap(texture, out width, out height);
            if (previewImage == null)
            {
                return ExplorerPreviewResult.Placeholder(UiText.T("details.preview.unavailable", "Предпросмотр недоступен"));
            }

            var caption = string.IsNullOrEmpty(captionPrefix)
                ? width.ToString() + " x " + height.ToString()
                : captionPrefix + "  " + width.ToString() + " x " + height.ToString();
            return ExplorerPreviewResult.ImageResult(previewImage, caption);
        }

        private Texture GetPreviewTexture(TextureDictionary textureDictionary)
        {
            var textures = textureDictionary?.Textures?.data_items;
            if ((textures == null) || (textures.Length == 0)) return null;

            Texture bestTexture = null;
            long bestArea = -1;

            foreach (var texture in textures)
            {
                if (texture == null) continue;

                var width = Math.Max((int)texture.Width, 1);
                var height = Math.Max((int)texture.Height, 1);
                var area = (long)width * height;
                if (area > bestArea)
                {
                    bestArea = area;
                    bestTexture = texture;
                }
            }

            return bestTexture;
        }

        private Bitmap CreateTexturePreviewBitmap(Texture texture, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (texture == null) return null;

            var mip = GetPreviewMipLevel(texture, ExplorerPreviewMaxDimension);
            width = Math.Max(1, (int)texture.Width >> mip);
            height = Math.Max(1, (int)texture.Height >> mip);

            var pixels = DDSIO.GetPixels(texture, mip);
            if ((pixels == null) || (pixels.Length == 0)) return null;

            var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            var bounds = new Rectangle(0, 0, width, height);
            var bitmapData = bitmap.LockBits(bounds, ImageLockMode.WriteOnly, bitmap.PixelFormat);
            try
            {
                var bytes = Math.Min(pixels.Length, Math.Abs(bitmapData.Stride) * height);
                Marshal.Copy(pixels, 0, bitmapData.Scan0, bytes);
            }
            finally
            {
                bitmap.UnlockBits(bitmapData);
            }

            return bitmap;
        }

        private int GetPreviewMipLevel(Texture texture, int maxDimension)
        {
            if (texture == null) return 0;

            var mip = 0;
            var width = Math.Max((int)texture.Width, 1);
            var height = Math.Max((int)texture.Height, 1);

            while ((mip < (texture.Levels - 1)) && ((width > maxDimension) || (height > maxDimension)))
            {
                mip++;
                width = Math.Max(1, (int)texture.Width >> mip);
                height = Math.Max(1, (int)texture.Height >> mip);
            }

            return mip;
        }

        private Bitmap CreateScaledPreviewBitmap(Image image, int maxDimension)
        {
            if (image == null) return null;

            var width = Math.Max(1, image.Width);
            var height = Math.Max(1, image.Height);
            var scale = Math.Min(1F, Math.Min((float)maxDimension / width, (float)maxDimension / height));
            var previewWidth = Math.Max(1, (int)Math.Round(width * scale));
            var previewHeight = Math.Max(1, (int)Math.Round(height * scale));

            var bitmap = new Bitmap(previewWidth, previewHeight);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.Transparent);
                graphics.SmoothingMode = SmoothingMode.HighQuality;
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                graphics.DrawImage(image, new Rectangle(0, 0, previewWidth, previewHeight));
            }

            return bitmap;
        }

        private void ApplyPreviewResult(int requestId, ExplorerPreviewResult result)
        {
            if (requestId != ExplorerPreviewRequestId)
            {
                result.Image?.Dispose();
                return;
            }

            if (result.Image != null)
            {
                ExplorerDetailsPreviewPlaceholderLabel.Visible = false;
                ExplorerDetailsPreviewBox.Visible = true;
                ExplorerDetailsPreviewCaptionLabel.Text = result.Caption ?? string.Empty;
                ReplacePreviewImage(result.Image);
            }
            else
            {
                ShowPreviewPlaceholder(result.PlaceholderText ?? UiText.T("details.preview.unavailable", "Предпросмотр недоступен"));
            }
        }

        private void ShowPreviewPlaceholder(string text)
        {
            SetDetailsContentVisible(true);
            ExplorerDetailsPreviewCaptionLabel.Text = string.Empty;
            ExplorerDetailsPreviewPlaceholderLabel.Text = text;
            ExplorerDetailsPreviewPlaceholderLabel.Visible = true;
            ExplorerDetailsPreviewBox.Visible = false;
            ReplacePreviewImage(null);
        }

        private void ReplacePreviewImage(Image image)
        {
            if (ExplorerDetailsPreviewBox == null)
            {
                image?.Dispose();
                return;
            }

            var previousImage = ExplorerDetailsPreviewBox.Image;
            ExplorerDetailsPreviewBox.Image = image;
            previousImage?.Dispose();
        }

        private void SyncHeaderState()
        {
            if (ExplorerHeaderPanel == null) return;

            if (ExplorerHeaderEditButton != null) ExplorerHeaderEditButton.Text = string.Empty;
            if (ExplorerHeaderSearchScopeButton != null && ExplorerHeaderSearchScopeButton.Text == "▾") ExplorerHeaderSearchScopeButton.Text = "\u25BE";

            var searchText = SearchTextBox?.Text ?? string.Empty;
            if (ExplorerHeaderSearchTextBox != null && !ExplorerHeaderSearchTextBox.Focused && ExplorerHeaderSearchTextBox.Text != searchText)
            {
                ExplorerHeaderSearchTextBox.Text = searchText;
                ExplorerHeaderSearchTextBox.SelectionStart = ExplorerHeaderSearchTextBox.TextLength;
            }

            ApplyHeaderButtonState(ExplorerHeaderBackButton, BackButton?.Enabled ?? false, false);
            ApplyHeaderButtonState(ExplorerHeaderForwardButton, ForwardButton?.Enabled ?? false, false);
            ApplyHeaderButtonState(ExplorerHeaderRefreshButton, RefreshButton?.Enabled ?? false, false);
            ApplyHeaderButtonState(ExplorerHeaderEditButton, EditModeButton?.Enabled ?? false, EditMode);
            ApplyHeaderButtonState(ExplorerHeaderSearchRunButton, SearchButton?.Enabled ?? false, false);
            ApplyHeaderButtonState(ExplorerHeaderSearchScopeButton, SearchButton?.Enabled ?? false, false);

            if (ExplorerHeaderSearchTextBox != null)
            {
                var searchEnabled = SearchButton?.Enabled ?? false;
                ExplorerHeaderSearchTextBox.Enabled = true;
                ExplorerHeaderSearchTextBox.ReadOnly = !searchEnabled;
                ExplorerHeaderSearchPanel.BackColor = ExplorerHeaderSearchTextBox.Focused ? IosPalette.ControlHover : IosPalette.Control;
                ExplorerHeaderSearchTextBox.BackColor = ExplorerHeaderSearchPanel.BackColor;
                ExplorerHeaderSearchTextBox.ForeColor = searchEnabled ? IosPalette.Text : IosPalette.SecondaryText;
                ExplorerHeaderSearchPanel.Invalidate();
            }

            UpdateHeaderSearchScopeUi();
        }

        private void ApplyHeaderButtonState(Button button, bool enabled, bool active)
        {
            if (button == null) return;

            button.Enabled = true;
            button.AccessibleDescription = enabled ? "enabled" : "disabled";
            button.ForeColor = enabled ? IosPalette.Text : Color.FromArgb(120, IosPalette.Text);
            button.BackColor = active ? IosPalette.Selected : IosPalette.Control;
            button.FlatAppearance.BorderColor = active ? IosPalette.Accent : IosPalette.Separator;
        }

        private static bool IsHeaderControlEnabled(Control control)
        {
            return !string.Equals(control?.AccessibleDescription, "disabled", StringComparison.Ordinal);
        }

        private void UpdateHeaderSearchScopeUi()
        {
            if (ExplorerHeaderSearchScopeButton == null) return;

            var folderScope = ActiveSearchScope == ExplorerSearchScope.CurrentFolder;
            ExplorerHeaderSearchScopeButton.Text = folderScope
                ? UiText.T("search.folderShort", "Папка")
                : UiText.T("search.allArchives", "Все архивы");
            ExplorerHeaderSearchScopeButton.Tag = folderScope
                ? UiText.T("search.currentFolder", "Текущая папка")
                : UiText.T("search.allArchives", "Все архивы");

            if (ExplorerHeaderSearchScopeMenu?.Items.Count >= 2)
            {
                if (ExplorerHeaderSearchScopeMenu.Items[0] is ToolStripMenuItem folderItem)
                {
                    folderItem.Checked = folderScope;
                }
                if (ExplorerHeaderSearchScopeMenu.Items[1] is ToolStripMenuItem archiveItem)
                {
                    archiveItem.Checked = !folderScope;
                }
            }
        }

        private void SetFolderSearchScope()
        {
            ActiveSearchScope = ExplorerSearchScope.CurrentFolder;
            SearchGlobalButton.Checked = false;
            SearchFilterButton.Checked = true;
            ApplySearchScopeUi(ActiveSearchScope);
            UpdateHeaderSearchScopeUi();
        }

        private void SetArchiveSearchScope()
        {
            ActiveSearchScope = ExplorerSearchScope.AllArchives;
            SearchGlobalButton.Checked = true;
            SearchFilterButton.Checked = false;
            ApplySearchScopeUi(ActiveSearchScope);
            UpdateHeaderSearchScopeUi();
        }

        private void HeaderSearchTextBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter) return;
            if (ExplorerHeaderSearchTextBox?.ReadOnly == true)
            {
                e.SuppressKeyPress = true;
                e.Handled = true;
                return;
            }

            RunHeaderSearch();
            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void HeaderSearchRunButton_Click(object sender, EventArgs e)
        {
            if (!IsHeaderControlEnabled(ExplorerHeaderSearchRunButton)) return;
            RunHeaderSearch();
        }

        private void RunHeaderSearch()
        {
            if (SearchTextBox != null)
            {
                SearchTextBox.Text = ExplorerHeaderSearchTextBox.Text;
            }
            BeginInvoke(new Action(() => Search(ExplorerHeaderSearchTextBox.Text, ActiveSearchScope)));
            SyncHeaderState();
        }

        private void HeaderSearchScopeButton_Click(object sender, EventArgs e)
        {
            if (!IsHeaderControlEnabled(ExplorerHeaderSearchScopeButton)) return;
            if ((ExplorerHeaderSearchScopeMenu == null) || (ExplorerHeaderSearchScopeButton == null)) return;
            ExplorerHeaderSearchScopeMenu.Show(ExplorerHeaderSearchScopeButton, new Point(0, ExplorerHeaderSearchScopeButton.Height));
        }

        private MainListItem GetSelectedListItem()
        {
            if ((MainListView == null) || (CurrentFiles == null) || (MainListView.SelectedIndices.Count != 1)) return null;

            var index = MainListView.SelectedIndices[0];
            var item = ((index >= 0) && (index < CurrentFiles.Count)) ? CurrentFiles[index] : null;
            return item?.IsGroupHeader == true ? null : item;
        }

        private List<MainListItem> GetSelectedMainListItems()
        {
            var items = new List<MainListItem>();
            if ((MainListView == null) || (CurrentFiles == null)) return items;

            foreach (int index in MainListView.SelectedIndices)
            {
                if ((index < 0) || (index >= CurrentFiles.Count)) continue;
                var item = CurrentFiles[index];
                if ((item == null) || item.IsGroupHeader) continue;
                items.Add(item);
            }

            return items;
        }

        private bool IsPreviewTextureItem(MainListItem item)
        {
            return string.Equals(Path.GetExtension(item?.Name ?? string.Empty), ".ytd", StringComparison.InvariantCultureIgnoreCase);
        }

        private void SetDetailsContentVisible(bool visible)
        {
            if (ExplorerDetailsTitleLabel != null) ExplorerDetailsTitleLabel.Visible = visible;
            if (ExplorerDetailsTypeLabel != null) ExplorerDetailsTypeLabel.Visible = visible;
            if (ExplorerDetailsPreviewBodyPanel != null) ExplorerDetailsPreviewBodyPanel.Visible = visible;
            if (ExplorerDetailsPreviewCaptionLabel != null) ExplorerDetailsPreviewCaptionLabel.Visible = visible;
            if (ExplorerDetailsTextBox != null) ExplorerDetailsTextBox.Visible = visible;
        }

        private void ClearDetailsPanel()
        {
            SetDetailsContentVisible(false);
            if (ExplorerDetailsTitleLabel != null) ExplorerDetailsTitleLabel.Text = string.Empty;
            if (ExplorerDetailsTypeLabel != null) ExplorerDetailsTypeLabel.Text = string.Empty;
            if (ExplorerDetailsPreviewCaptionLabel != null) ExplorerDetailsPreviewCaptionLabel.Text = string.Empty;
            if (ExplorerDetailsPreviewPlaceholderLabel != null)
            {
                ExplorerDetailsPreviewPlaceholderLabel.Text = string.Empty;
                ExplorerDetailsPreviewPlaceholderLabel.Visible = false;
            }
            if (ExplorerDetailsTextBox != null) ExplorerDetailsTextBox.Text = string.Empty;
            if (ExplorerDetailsPreviewBox != null) ExplorerDetailsPreviewBox.Visible = false;
            ReplacePreviewImage(null);
        }

        private string BuildFolderDetails(MainTreeFolder folder)
        {
            if (folder == null) return "";

            var sb = new StringBuilder();
            AppendDetail(sb, UiText.T("details.path", "Путь"), folder.Path);
            AppendDetail(sb, UiText.T("details.fullPath", "Полный путь"), folder.FullPath);
            AppendDetail(sb, UiText.T("details.items", "Элементы"), folder.GetItemCount().ToString());
            AppendDetail(sb, UiText.T("details.visible", "Видимые"), ExplorerCurrentListIndex.Count.ToString());
            AppendDetail(sb, UiText.T("details.previewable", "С предпросмотром"), ExplorerCurrentListIndex.PreviewableCount.ToString());
            AppendDetail(sb, UiText.T("details.topTypes", "Основные типы"), ExplorerCurrentListIndex.TopExtensionsText);

            var rpf = folder.GetCurrentRpfFile();
            if (rpf != null)
            {
                AppendDetail(sb, UiText.T("details.archive", "Архив"), rpf.Name);
                AppendDetail(sb, UiText.T("details.archivePath", "Путь архива"), rpf.GetPhysicalFilePath());
                AppendDetail(sb, UiText.T("details.encryption", "Шифрование"), rpf.Encryption.ToString());
                AppendDetail(sb, UiText.T("details.entries", "Записи"), rpf.EntryCount.ToString());
                AppendDetail(sb, UiText.T("details.nestedRpfs", "Вложенные RPF"), rpf.GrandTotalRpfCount.ToString());
                AppendDetail(sb, UiText.T("details.files", "Файлы"), rpf.GrandTotalFileCount.ToString());
                AppendDetail(sb, UiText.T("details.folders", "Папки"), rpf.GrandTotalFolderCount.ToString());
            }

            return sb.ToString();
        }

        private string BuildItemDetails(MainListItem item)
        {
            var sb = new StringBuilder();
            AppendDetail(sb, UiText.T("details.name", "Имя"), item.Name);
            AppendDetail(sb, UiText.T("details.type", "Тип"), item.FileTypeText);
            AppendDetail(sb, UiText.T("details.path", "Путь"), item.Path);
            AppendDetail(sb, UiText.T("details.fullPath", "Полный путь"), item.FullPath);
            AppendDetail(sb, UiText.T("details.size", "Размер"), item.FileSizeText);
            AppendDetail(sb, UiText.T("details.attributes", "Атрибуты"), item.Attributes);

            if (item.File != null)
            {
                AppendDetail(sb, UiText.T("details.rpfOffset", "Смещение RPF"), "0x" + item.File.FileOffset.ToString("X"));
                AppendDetail(sb, UiText.T("details.compressedSize", "Размер со сжатием"), TextUtil.GetBytesReadable(item.File.FileSize));
                AppendDetail(sb, UiText.T("details.uncompressedSize", "Размер без сжатия"), TextUtil.GetBytesReadable(item.File.GetFileSize()));
                AppendDetail(sb, UiText.T("details.encrypted", "Зашифрован"), item.File.IsEncrypted ? UiText.T("value.yes", "Да") : UiText.T("value.no", "Нет"));

                if (item.File is RpfResourceFileEntry resource)
                {
                    AppendDetail(sb, UiText.T("details.resourceVersion", "Версия ресурса"), resource.Version.ToString());
                    AppendDetail(sb, UiText.T("details.systemFlags", "Системные флаги"), "0x" + resource.SystemFlags.Value.ToString("X"));
                    AppendDetail(sb, UiText.T("details.graphicsFlags", "Графические флаги"), "0x" + resource.GraphicsFlags.Value.ToString("X"));
                }
            }

            if (item.Folder?.RpfFile != null)
            {
                var rpf = item.Folder.RpfFile;
                AppendDetail(sb, UiText.T("details.archiveEncryption", "Шифрование архива"), rpf.Encryption.ToString());
                AppendDetail(sb, UiText.T("details.entries", "Записи"), rpf.EntryCount.ToString());
                AppendDetail(sb, UiText.T("details.nestedRpfs", "Вложенные RPF"), rpf.GrandTotalRpfCount.ToString());
            }
            else if ((item.File == null) && !string.IsNullOrEmpty(item.FullPath) && File.Exists(item.FullPath))
            {
                var info = new FileInfo(item.FullPath);
                AppendDetail(sb, UiText.T("details.modified", "Изменён"), info.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"));
            }

            return sb.ToString();
        }

        private void AppendDetail(StringBuilder sb, string name, string value)
        {
            if (string.IsNullOrEmpty(value)) return;
            sb.Append(name);
            sb.Append(": ");
            sb.AppendLine(value);
        }

        private void ApplyRoundedRegion(Control control, int radius)
        {
            if ((control.Width <= 0) || (control.Height <= 0)) return;

            var path = new GraphicsPath();
            var diameter = Math.Max(1, Math.Min(radius * 2, Math.Min(control.Width, control.Height)));
            var rect = new Rectangle(0, 0, control.Width, control.Height);
            path.AddArc(rect.Left, rect.Top, diameter, diameter, 180, 90);
            path.AddArc(rect.Right - diameter, rect.Top, diameter, diameter, 270, 90);
            path.AddArc(rect.Right - diameter, rect.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(rect.Left, rect.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();

            var oldRegion = control.Region;
            control.Region = new Region(path);
            oldRegion?.Dispose();
            path.Dispose();
        }

        private enum ArrowDirection
        {
            Left,
            Right,
            Up,
            Down
        }

        private sealed class ExplorerListIndex
        {
            public static readonly ExplorerListIndex Empty = new ExplorerListIndex();

            public int Count { get; private set; }
            public int DirectoryCount { get; private set; }
            public int ResourceCount { get; private set; }
            public int ArchiveCount { get; private set; }
            public int PreviewableCount { get; private set; }
            public string TopExtensionsText { get; private set; } = "-";

            public static ExplorerListIndex From(List<MainListItem> files, Func<MainListItem, bool> canPreview)
            {
                if ((files == null) || (files.Count == 0)) return Empty;

                var index = new ExplorerListIndex { Count = files.Count };
                var extensions = new Dictionary<string, int>(StringComparer.InvariantCultureIgnoreCase);

                foreach (var file in files)
                {
                    if (file == null) continue;

                    if ((file.File == null) && (file.Folder != null)) index.DirectoryCount++;
                    if (file.File is RpfResourceFileEntry) index.ResourceCount++;
                    if (string.Equals(Path.GetExtension(file.Name), ".rpf", StringComparison.InvariantCultureIgnoreCase)) index.ArchiveCount++;
                    if ((canPreview != null) && canPreview(file)) index.PreviewableCount++;

                    var ext = Path.GetExtension(file.Name);
                    if (string.IsNullOrEmpty(ext)) ext = UiText.T("value.none", "[нет]");
                    extensions.TryGetValue(ext, out var count);
                    extensions[ext] = count + 1;
                }

                index.TopExtensionsText = BuildTopExtensionsText(extensions);
                return index;
            }

            public string ToChipText(MainTreeFolder folder)
            {
                if (folder == null) return UiText.T("value.ready", "Готово");
                var mode = folder.IsSearchResults ? UiText.T("status.mode.search", "поиск") : UiText.T("status.mode.index", "индекс");
                return string.Format(UiText.T("status.statsChip", "элементов: {0} · предпросмотров: {1} · {2}"), Count, PreviewableCount, mode);
            }

            private static string BuildTopExtensionsText(Dictionary<string, int> extensions)
            {
                if ((extensions == null) || (extensions.Count == 0)) return "-";

                var top = new List<KeyValuePair<string, int>>(extensions);
                top.Sort((left, right) =>
                {
                    var countCompare = right.Value.CompareTo(left.Value);
                    return countCompare != 0 ? countCompare : string.Compare(left.Key, right.Key, StringComparison.InvariantCultureIgnoreCase);
                });

                var sb = new StringBuilder();
                var limit = Math.Min(4, top.Count);
                for (var i = 0; i < limit; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append(top[i].Key);
                    sb.Append(" ");
                    sb.Append(top[i].Value);
                }
                return sb.ToString();
            }
        }

        private sealed class ExplorerPreviewResult
        {
            public string Caption { get; private set; }
            public Image Image { get; private set; }
            public string PlaceholderText { get; private set; }

            public static ExplorerPreviewResult ImageResult(Image image, string caption)
            {
                return new ExplorerPreviewResult
                {
                    Caption = caption,
                    Image = image
                };
            }

            public static ExplorerPreviewResult Placeholder(string text)
            {
                return new ExplorerPreviewResult
                {
                    PlaceholderText = text
                };
            }
        }

        private sealed class BreadcrumbPathBar : Control
        {
            public List<string> Segments { get; set; } = new List<string>();
            public Color SeparatorColor { get; set; } = Color.FromArgb(255, 160, 160, 160);
            public Color BorderColor { get; set; } = Color.FromArgb(255, 63, 63, 63);

            public BreadcrumbPathBar()
            {
                DoubleBuffered = true;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);

                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var background = new SolidBrush(BackColor))
                using (var border = new Pen(BorderColor))
                {
                    e.Graphics.FillRoundedRectangle(background, new Rectangle(0, 0, Width - 1, Height - 1), 4);
                    e.Graphics.DrawRoundedRectangle(border, new Rectangle(0, 0, Width - 1, Height - 1), 4);
                }

                var segments = (Segments == null || Segments.Count == 0) ? new List<string> { UiText.T("value.ready", "Готово") } : Segments;
                var x = Padding.Left;
                var y = Padding.Top;
                var textHeight = Math.Max(0, Height - Padding.Vertical);
                var textFlags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;

                for (var i = 0; i < segments.Count; i++)
                {
                    var segment = segments[i] ?? string.Empty;
                    var available = Math.Max(0, Width - Padding.Right - x);
                    if (available <= 0) break;

                    var size = TextRenderer.MeasureText(e.Graphics, segment, Font, new Size(available, textHeight), textFlags);
                    var segmentWidth = Math.Min(available, Math.Max(1, size.Width));
                    TextRenderer.DrawText(e.Graphics, segment, Font, new Rectangle(x, y, segmentWidth, textHeight), ForeColor, textFlags);
                    x += segmentWidth;

                    if (i >= segments.Count - 1) continue;

                    const string SeparatorText = ">";
                    var separatorWidth = TextRenderer.MeasureText(e.Graphics, SeparatorText, Font).Width + 14;
                    if ((x + separatorWidth) > (Width - Padding.Right)) break;
                    TextRenderer.DrawText(e.Graphics, SeparatorText, Font, new Rectangle(x + 7, y, separatorWidth - 14, textHeight), SeparatorColor, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                    x += separatorWidth;
                }
            }
        }

        private static class FilledIconPalette
        {
            public static readonly Color Folder = Color.FromArgb(245, 184, 76);
            public static readonly Color FolderOpen = Color.FromArgb(255, 203, 97);
            public static readonly Color Archive = Color.FromArgb(96, 165, 250);
            public static readonly Color File = Color.FromArgb(148, 163, 184);
            public static readonly Color Text = Color.FromArgb(203, 213, 225);
            public static readonly Color Xml = Color.FromArgb(52, 211, 153);
            public static readonly Color Map = Color.FromArgb(45, 212, 191);
            public static readonly Color Nodes = Color.FromArgb(125, 211, 252);
            public static readonly Color Tool = Color.FromArgb(192, 132, 252);
            public static readonly Color Exe = Color.FromArgb(129, 140, 248);
            public static readonly Color Model = Color.FromArgb(251, 146, 60);
            public static readonly Color Scene = Color.FromArgb(74, 222, 128);
            public static readonly Color Script = Color.FromArgb(250, 204, 21);
            public static readonly Color Manifest = Color.FromArgb(167, 139, 250);
            public static readonly Color Video = Color.FromArgb(244, 114, 182);
            public static readonly Color Image = Color.FromArgb(56, 189, 248);
            public static readonly Color Canvas = Color.FromArgb(103, 232, 249);
            public static readonly Color Animation = Color.FromArgb(251, 113, 133);
            public static readonly Color Assembly = Color.FromArgb(163, 230, 53);
            public static readonly Color Library = Color.FromArgb(190, 242, 100);
            public static readonly Color Process = Color.FromArgb(94, 234, 212);
            public static readonly Color Sound = Color.FromArgb(34, 197, 94);
            public static readonly Color Audio = Color.FromArgb(16, 185, 129);

            public static readonly Color Toolbar = Color.FromArgb(203, 213, 225);
            public static readonly Color Go = Color.FromArgb(96, 205, 255);
            public static readonly Color Refresh = Color.FromArgb(96, 205, 255);
            public static readonly Color Edit = Color.FromArgb(250, 204, 21);
            public static readonly Color Search = Color.FromArgb(125, 211, 252);
            public static readonly Color Filter = Color.FromArgb(45, 212, 191);
            public static readonly Color View = Color.FromArgb(129, 140, 248);
            public static readonly Color Hex = Color.FromArgb(192, 132, 252);
            public static readonly Color Export = Color.FromArgb(56, 189, 248);
            public static readonly Color Import = Color.FromArgb(52, 211, 153);
            public static readonly Color Copy = Color.FromArgb(148, 163, 184);
            public static readonly Color Rename = Color.FromArgb(250, 204, 21);
            public static readonly Color Delete = Color.FromArgb(248, 113, 113);
        }

        private static class IosPalette
        {
            public static readonly Color Base = Color.FromArgb(255, 24, 24, 24);
            public static readonly Color Canvas = Base;
            public static readonly Color Layer = Color.FromArgb(255, 31, 31, 31);
            public static readonly Color Blur = Base;
            public static readonly Color Sidebar = Color.FromArgb(255, 27, 27, 27);
            public static readonly Color Control = Color.FromArgb(255, 38, 38, 38);
            public static readonly Color Card = Control;
            public static readonly Color SearchField = Control;
            public static readonly Color ControlHover = Color.FromArgb(255, 48, 48, 48);
            public static readonly Color ControlPressed = Color.FromArgb(255, 30, 30, 30);
            public static readonly Color Separator = Color.FromArgb(255, 55, 55, 55);
            public static readonly Color Text = Color.FromArgb(255, 242, 242, 242);
            public static readonly Color SecondaryText = Color.FromArgb(255, 166, 166, 166);
            public static readonly Color Accent = Color.FromArgb(255, 96, 205, 255);
            public static readonly Color AccentSoft = Color.FromArgb(40, 96, 205, 255);
            public static readonly Color Selected = Color.FromArgb(52, 96, 205, 255);
            public static readonly Color WarningBackground = Color.FromArgb(255, 79, 61, 25);
            public static readonly Color WarningText = Color.FromArgb(255, 255, 241, 205);
        }

        private class IosColorTable : ProfessionalColorTable
        {
            public override Color ToolStripGradientBegin => IosPalette.Base;
            public override Color ToolStripGradientMiddle => IosPalette.Base;
            public override Color ToolStripGradientEnd => IosPalette.Base;
            public override Color MenuStripGradientBegin => IosPalette.Base;
            public override Color MenuStripGradientEnd => IosPalette.Base;
            public override Color ImageMarginGradientBegin => IosPalette.Control;
            public override Color ImageMarginGradientMiddle => IosPalette.Control;
            public override Color ImageMarginGradientEnd => IosPalette.Control;
            public override Color MenuItemSelected => IosPalette.ControlHover;
            public override Color MenuItemSelectedGradientBegin => IosPalette.ControlHover;
            public override Color MenuItemSelectedGradientEnd => IosPalette.ControlHover;
            public override Color MenuItemBorder => IosPalette.Accent;
            public override Color ButtonSelectedGradientBegin => IosPalette.ControlHover;
            public override Color ButtonSelectedGradientMiddle => IosPalette.ControlHover;
            public override Color ButtonSelectedGradientEnd => IosPalette.ControlHover;
            public override Color ButtonPressedGradientBegin => IosPalette.ControlPressed;
            public override Color ButtonPressedGradientMiddle => IosPalette.ControlPressed;
            public override Color ButtonPressedGradientEnd => IosPalette.ControlPressed;
            public override Color ToolStripBorder => IosPalette.Separator;
        }

        private class IosToolStripRenderer : ToolStripProfessionalRenderer
        {
            private readonly bool RoundedSelection;

            public IosToolStripRenderer(bool roundedSelection = true) : base(new IosColorTable())
            {
                RoundedSelection = roundedSelection;
                RoundedEdges = roundedSelection;
            }

            protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
            {
                using (var pen = new Pen(IosPalette.Separator))
                {
                    if (e.ToolStrip is ContextMenuStrip || e.ToolStrip is ToolStripDropDown)
                    {
                        e.Graphics.DrawRectangle(pen, new Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1));
                        return;
                    }

                    var y = e.ToolStrip.Height - 1;
                    e.Graphics.DrawLine(pen, 0, y, e.ToolStrip.Width, y);
                }
            }

            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                e.TextColor = e.Item.Enabled
                    ? (e.Item.Selected ? IosPalette.Text : IosPalette.Text)
                    : Color.FromArgb(120, IosPalette.Text);
                base.OnRenderItemText(e);
            }

            protected override void OnRenderButtonBackground(ToolStripItemRenderEventArgs e)
            {
                var background = (e.ToolStrip is ContextMenuStrip || e.ToolStrip is ToolStripDropDown)
                    ? IosPalette.Control
                    : IosPalette.Base;
                using (var clearBrush = new SolidBrush(background))
                {
                    e.Graphics.FillRectangle(clearBrush, new Rectangle(Point.Empty, e.Item.Size));
                }

                if (e.Item.Selected ||
                    (e.Item is ToolStripButton button && button.Checked) ||
                    (e.Item is ToolStripSplitButton splitButton && splitButton.Pressed))
                {
                    var pressed = (e.Item is ToolStripButton pressedButton && pressedButton.Pressed) ||
                                  (e.Item is ToolStripSplitButton pressedSplitButton && pressedSplitButton.Pressed);
                    using (var brush = new SolidBrush(pressed ? IosPalette.ControlPressed : IosPalette.ControlHover))
                    {
                        var rect = new Rectangle(2, 3, e.Item.Width - 4, e.Item.Height - 6);
                        if (RoundedSelection)
                        {
                            e.Graphics.FillRoundedRectangle(brush, rect, 4);
                        }
                        else
                        {
                            e.Graphics.FillRectangle(brush, rect);
                        }
                    }
                    return;
                }
            }

            protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
            {
                var selected = e.Item.Selected || (e.Item is ToolStripMenuItem item && item.DropDown.Visible);
                if (!selected)
                {
                    using (var brush = new SolidBrush(e.ToolStrip is MenuStrip ? IosPalette.Base : IosPalette.Control))
                    {
                        e.Graphics.FillRectangle(brush, new Rectangle(Point.Empty, e.Item.Size));
                    }
                    return;
                }

                using (var brush = new SolidBrush(IosPalette.ControlHover))
                {
                    var rect = new Rectangle(0, 0, e.Item.Width, e.Item.Height);
                    if (RoundedSelection)
                    {
                        rect = new Rectangle(2, 2, e.Item.Width - 4, e.Item.Height - 4);
                        e.Graphics.FillRoundedRectangle(brush, rect, 4);
                    }
                    else
                    {
                        e.Graphics.FillRectangle(brush, rect);
                    }
                }
            }

            protected override void OnRenderDropDownButtonBackground(ToolStripItemRenderEventArgs e)
            {
                OnRenderButtonBackground(e);
            }

            protected override void OnRenderSplitButtonBackground(ToolStripItemRenderEventArgs e)
            {
                OnRenderButtonBackground(e);
            }

            protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
            {
                using (var brush = new SolidBrush(e.ToolStrip is ContextMenuStrip || e.ToolStrip is ToolStripDropDown ? IosPalette.Control : IosPalette.Base))
                {
                    e.Graphics.FillRectangle(brush, e.AffectedBounds);
                }
            }

            protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
            {
                using (var pen = new Pen(IosPalette.Separator))
                {
                    var y = e.Item.Height / 2;
                    e.Graphics.DrawLine(pen, 8, y, e.Item.Width - 8, y);
                }
            }
        }
    }

    public class MainTreeFolder
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public string FullPath { get; set; }
        public RpfFile RpfFile { get; set; }
        public RpfDirectoryEntry RpfFolder { get; set; }
        public List<string> Files { get; set; }
        public MainTreeFolder Parent { get; set; }
        public List<MainTreeFolder> Children { get; set; }
        public List<MainListItem> ListItems { get; set; }
        public TreeNode TreeNode { get; set; }
        public bool IsSearchResults { get; set; }
        public string SearchTerm { get; set; }
        public bool IsExtraFolder { get; set; }
        public bool IsFileSystemScanned { get; set; }


        public void AddFile(string file)
        {
            if (Files == null) Files = new List<string>();
            Files.Add(file);
        }
        public void AddChild(MainTreeFolder child)
        {
            if (Children == null) Children = new List<MainTreeFolder>();
            Children.Add(child);
            child.Parent = this;
        }
        public void AddChildToHierarchy(MainTreeFolder child)
        {
            var relpath = child.Path.Replace(Path + "\\", "");
            var idx = relpath.IndexOf('\\');
            var lidx = 0;
            var parent = this;
            while (idx > 0)
            {
                var pname = relpath.Substring(lidx, idx - lidx);
                if (parent.Children == null) break;
                foreach (var tc in parent.Children)
                {
                    if (tc.Name.Equals(pname, StringComparison.InvariantCultureIgnoreCase))
                    {
                        parent = tc;
                        break;
                    }
                }
                lidx = idx + 1;
                if (lidx >= relpath.Length) break;
                idx = relpath.IndexOf('\\', lidx);
            }
            parent.AddChild(child);
        }
        public void RemoveChild(MainTreeFolder child)
        {
            if (Children == null) return;
            Children.Remove(child);
        }

        public void EnsureFile(string file)
        {
            if (Files != null)
            {
                if (Files.Contains(file)) return;
            }
            AddFile(file);
        }
        public void RemoveFile(string file)
        {
            if (Files != null)
            {
                Files.Remove(file);
            }
        }

        public List<MainListItem> GetListItems()
        {
            if (ListItems == null)
            {
                ListItems = new List<MainListItem>();
                var rootpath = GTAFolder.GetCurrentGTAFolderWithTrailingSlash();

                if (Children != null)
                {
                    foreach (var child in Children)
                    {
                        ListItems.Add(new MainListItem(child));
                    }
                }
                if (Files != null)
                {
                    foreach (var file in Files)
                    {
                        ListItems.Add(new MainListItem(file, rootpath, this));
                    }
                }

                if ((RpfFolder != null) && (RpfFolder.Files != null))
                {
                    foreach (var file in RpfFolder.Files)
                    {
                        if (IsRpfFileAlreadyListedAsChild(file)) continue;
                        ListItems.Add(new MainListItem(file, rootpath, this));
                    }
                }
            }
            return ListItems;
        }
        private bool IsRpfFileAlreadyListedAsChild(RpfFileEntry file)
        {
            if ((file == null) || !file.NameLower.EndsWith(".rpf")) return false;
            if (Children == null) return false;

            foreach (var child in Children)
            {
                if (child?.RpfFile == null) continue;
                if (string.Equals(child.RpfFile.Path, file.Path, StringComparison.InvariantCultureIgnoreCase)) return true;
                if (string.Equals(child.Name, file.Name, StringComparison.InvariantCultureIgnoreCase)) return true;
            }
            return false;
        }

        public int GetItemCount()
        {
            int ic = 0;
            if (Children != null) ic += Children.Count;
            if (Files != null) ic += Files.Count;

            if ((RpfFolder != null) && (RpfFolder.Files != null))
            {
                foreach (var file in RpfFolder.Files)
                {
                    if (IsRpfFileAlreadyListedAsChild(file)) continue;
                    ic++;
                }
            }
            return ic;
        }

        public string GetToolText()
        {
            if (string.IsNullOrEmpty(Path)) return Name;
            return Path;
        }

        public int Search(string[] terms, ExploreForm form, bool archiveOnly = false)
        {
            int resultcount = 0;
            //if (!form.Searching) return resultcount;

            // Avoid per-folder status spam; large archive searches otherwise keep the UI busy.

            var inArchiveContext = (RpfFile != null) || (RpfFolder != null) || (GetCurrentRpfFile() != null);

            if ((!archiveOnly || inArchiveContext) && SearchMatch(Name.ToLowerInvariant(), terms))
            {
                form.AddSearchResult(new MainListItem(this));
                resultcount++;
            }

            var rootpath = GTAFolder.GetCurrentGTAFolderWithTrailingSlash();

            if (!archiveOnly && (Files != null))
            {
                foreach (var file in Files)
                {
                    //if (!form.Searching) return resultcount;
                    var fi = new FileInfo(file);
                    if (SearchMatch(fi.Name.ToLowerInvariant(), terms))
                    {
                        form.AddSearchResult(new MainListItem(file, rootpath, this));
                        resultcount++;
                    }
                }
            }
            if ((RpfFolder != null) && (RpfFolder.Files != null))
            {
                foreach (var file in RpfFolder.Files)
                {
                    //if (!form.Searching) return resultcount;
                    if (file.NameLower.EndsWith(".rpf")) continue; //don't search rpf files..
                    if (SearchMatch(file.NameLower, terms))
                    {
                        form.AddSearchResult(new MainListItem(file, rootpath, this));
                        resultcount++;
                    }
                }
            }

            if (Children != null)
            {
                foreach (var child in Children)
                {
                    //if (!form.Searching) return resultcount;
                    resultcount += child.Search(terms, form, archiveOnly);
                }
            }

            form.AddSearchResult(null);

            return resultcount;
        }
        public static bool SearchMatch(string test, string[] terms)
        {
            int startidx = 0;
            for (int i = 0; i < terms.Length; i++)
            {
                if (startidx >= test.Length) return false;
                var term = terms[i];
                var idx = test.IndexOf(term, startidx);
                if (idx < 0) return false;
                startidx = idx + term.Length;
            }
            return true;
        }

        public void Clear()
        {
            RpfFile = null;
            RpfFolder = null;
            Files = null;

            Parent = null;
            Children = null;
            ListItems = null;
            TreeNode = null;
        }

        public MainTreeFolder FindChild(string name)
        {
            if (Children == null) return null;
            foreach (var child in Children)
            {
                if (child == null) continue;
                if (child.Name == null) continue;
                if (child.Name.Equals(name, StringComparison.InvariantCultureIgnoreCase))
                {
                    return child;
                }
            }
            return null;
        }
        public RpfFile GetCurrentRpfFile()
        {
            if (RpfFile != null) return RpfFile;
            return Parent?.GetCurrentRpfFile();
        }

        public MainTreeFolder GetCurrentRpfFileRootFolder()
        {
            if (RpfFile != null) return this;
            return Parent?.GetCurrentRpfFileRootFolder();
        }

        public override string ToString()
        {
            return Name;
        }
    }

    public class MainListItem
    {
        public string Name { get; set; }
        public MainTreeFolder Parent { get; set; }
        public MainTreeFolder Folder { get; set; }
        public RpfFileEntry File { get; set; }

        public string Path { get; set; }
        public string FullPath { get; set; }

        public FileTypeInfo FileType { get; set; }
        public string FileTypeText { get; set; }
        public long FileSize { get; set; }
        public string FileSizeText { get; set; }
        public string Attributes { get; set; }
        public int ImageIndex { get; set; }
        public bool IsGroupHeader { get; set; }
        public int GroupOrder { get; set; }


        public static MainListItem CreateGroupHeader(string title, int order)
        {
            return new MainListItem
            {
                Name = title,
                FileTypeText = string.Empty,
                FileSizeText = string.Empty,
                Attributes = string.Empty,
                Path = string.Empty,
                FullPath = string.Empty,
                ImageIndex = -1,
                IsGroupHeader = true,
                GroupOrder = order
            };
        }

        private MainListItem()
        {
        }

        public MainListItem(MainTreeFolder f)
        {
            Parent = f?.Parent;
            Folder = f;
            Name = f.Name;
            Path = f.Path;
            FullPath = f.FullPath;
        }
        public MainListItem(string file, string rootpath, MainTreeFolder parent)
        {
            Parent = parent;
            Name = new FileInfo(file).Name;
            Path = file.Replace(rootpath, "");
            FullPath = file;
        }

        public MainListItem(RpfFileEntry file, string rootpath, MainTreeFolder parent)
        {
            Parent = parent;
            File = file;
            Name = file.Name;
            Path = file.Path;
            FullPath = rootpath + file.Path;
        }

        public override string ToString()
        {
            return Name;
        }

        public void CacheDetails(ExploreForm form)
        {
            var fld = Folder;
            FileType = form.GetFileType(Name);
            FileTypeText = FileType.Name;
            FileSizeText = "";
            Attributes = "";
            ImageIndex = FileType.ImageIndex;
            if (File != null)
            {
                FileSize = File.GetFileSize();
                FileSizeText = TextUtil.GetBytesReadable(FileSize);
                if (File is RpfResourceFileEntry)
                {
                    var resf = File as RpfResourceFileEntry;
                    Attributes += string.Format(UiText.T("attributes.resourceVersion", "Ресурс [V.{0}]"), resf.Version);
                }
                if (File.IsEncrypted)
                {
                    if (Attributes.Length > 0) Attributes += ", ";
                    Attributes += UiText.T("attributes.encrypted", "Зашифрован");
                }
            }
            else if (fld != null)
            {
                if (fld.RpfFile != null)
                {
                    FileSize = fld.RpfFile.FileSize;
                    FileSizeText = TextUtil.GetBytesReadable(FileSize);
                    Attributes += string.Format(UiText.T("attributes.encryption", "шифрование: {0}"), fld.RpfFile.Encryption);
                }
                else
                {
                    FileTypeText = UiText.T("category.folder", "Папка");
                    ImageIndex = form.GetFolderImageIndex(fld); //FOLDER imageIndex
                    var ic = fld.GetItemCount();
                    FileSize = ic;
                    FileSizeText = string.Format(UiText.T("status.itemCount", "элементов: {0}"), ic);
                }
            }
            else
            {
                var fi = new FileInfo(FullPath);
                if (fi.Exists)
                {
                    FileSize = fi.Length;
                    FileSizeText = TextUtil.GetBytesReadable(fi.Length);
                }
            }

        }

        public int SortCompare(MainListItem i, int col, SortOrder dir)
        {
            if (IsGroupHeader || (i?.IsGroupHeader ?? false))
            {
                return GroupOrder.CompareTo(i?.GroupOrder ?? 0);
            }

            var desc = (dir == SortOrder.Descending);
            if (Folder != null)
            {
                if (i.Folder == null) return desc ? 1 : -1;
            }
            else if (i.Folder != null)
            {
                return desc ? -1 : 1;
            }

            var i1 = this;
            var i2 = i;
            if (desc)
            {
                i1 = i;
                i2 = this;
            }

            switch (col)
            {
                default:
                case 0: //Name column
                    return string.Compare(i1.Name, i2.Name, StringComparison.InvariantCultureIgnoreCase);
                case 1: //Type column
                    var ftc = string.Compare(i1.FileTypeText, i2.FileTypeText, StringComparison.InvariantCultureIgnoreCase);
                    if (ftc == 0) return string.Compare(i1.Name, i2.Name, StringComparison.InvariantCultureIgnoreCase); //same type, sort by name...
                    return ftc;
                case 2: //Size column
                    return i1.FileSize.CompareTo(i2.FileSize);
                case 3: //Attributes column
                    var ac = string.Compare(i1.Attributes, i2.Attributes, StringComparison.InvariantCultureIgnoreCase);
                    if (ac == 0) return string.Compare(i1.Name, i2.Name, StringComparison.InvariantCultureIgnoreCase); //same attributes, sort by name...
                    return ac;
                case 4: //path column
                    return string.Compare(i1.Path, i2.Path, StringComparison.InvariantCultureIgnoreCase);
            }

            //return i1.Name.CompareTo(i2.Name);
        }

        public RpfEntry GetRpfEntry()
        {
            RpfFile file = Folder?.RpfFile;
            RpfDirectoryEntry fldr = Folder?.RpfFolder;
            RpfEntry entry = File;
            if (entry == null)
            {
                if (file != null)
                {
                    //for an RPF file, get its entry in the parent (if any).
                    entry = file.ParentFileEntry;
                }
                else if (fldr != null)
                {
                    //RPF folders are referenced in the item.Folder
                    entry = fldr;
                }
            }
            return entry;
        }

    }

    internal static class GraphicsExtensions
    {
        public static void FillRoundedRectangle(this Graphics graphics, Brush brush, Rectangle bounds, int radius)
        {
            using (var path = new GraphicsPath())
            {
                var diameter = Math.Max(1, Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height)));
                path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
                path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
                path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
                path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
                path.CloseFigure();
                graphics.FillPath(brush, path);
            }
        }

        public static void DrawRoundedRectangle(this Graphics graphics, Pen pen, Rectangle bounds, int radius)
        {
            using (var path = new GraphicsPath())
            {
                var diameter = Math.Max(1, Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height)));
                path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
                path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
                path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
                path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
                path.CloseFigure();
                graphics.DrawPath(pen, path);
            }
        }
    }

    public class FileTypeInfo
    {
        public string Name { get; set; }
        public string Extension { get; set; }
        public int ImageIndex { get; set; }
        public FileTypeAction DefaultAction { get; set; }
        public List<FileTypeInfo> SubTypes { get; set; }
        public bool XmlConvertible { get; set; }

        public FileTypeInfo(string extension, string name, int imageindex, FileTypeAction defaultAction, bool xmlConvertible)
        {
            Name = name;
            Extension = extension;
            ImageIndex = imageindex;
            DefaultAction = defaultAction;
            XmlConvertible = xmlConvertible;
        }

        public void AddSubType(FileTypeInfo t)
        {
            if (SubTypes == null) SubTypes = new List<FileTypeInfo>();
            SubTypes.Add(t);
        }
    }

    public enum FileTypeAction
    {
        DoNothing = -1,
        ViewHex = 0,
        ViewText = 1,
        ViewXml = 2,
        ViewYtd = 3,
        ViewYmt = 4,
        ViewYmf = 5,
        ViewYmap = 6,
        ViewYtyp = 7,
        ViewJPso = 8,
        ViewModel = 9,
        ViewCut = 10,
        ViewAwc = 11,
        ViewGxt = 12,
        ViewRel = 13,
        ViewFxc = 14,
        ViewYwr = 15,
        ViewYvr = 16,
        ViewYcd = 17,
        ViewYnd = 18,
        ViewCacheDat = 19,
        ViewYed = 20,
        ViewYld = 21,
        ViewYfd = 22,
        ViewHeightmap = 23,
        ViewMrf = 24,
        ViewNametable = 25,
        ViewDistantLights = 26,
        ViewYpdb = 27,
    }









}





