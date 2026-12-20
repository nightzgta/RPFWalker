using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal sealed class ExplorerSettings
    {
        private static readonly Lazy<ExplorerSettings> Shared = new Lazy<ExplorerSettings>(LoadFromDisk, LazyThreadSafetyMode.ExecutionAndPublication);

        public string GtaPath { get; set; }
        /// <summary>
        /// Whether the configured GTA installation is the Enhanced (Gen9) build.
        /// Older settings files omit this value; the CLI context also detects the
        /// build from the executable present in <see cref="GtaPath"/>.
        /// </summary>
        public bool GtaGen9 { get; set; }
        /// <summary>Optional custom path to blender.exe for Model Workshop integration.</summary>
        public string BlenderPath { get; set; }
        public List<string> McpAllowedRoots { get; set; } = new();
        public bool McpHttpEnabled { get; set; }
        public List<string> OpenRoots { get; set; } = new List<string>();
        public List<string> Favorites { get; set; } = new List<string>();
        public bool DefaultDlcPacksFavoriteAdded { get; set; }
        public Dictionary<string, string> FavoriteAliases { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public List<string> Recent { get; set; } = new List<string>();
        public List<string> SearchHistory { get; set; } = new List<string>();
        /// <summary>
        /// Folder/file names or path fragments omitted from recursive search.
        /// Patterns are normalized on save and matched against both archive and
        /// physical paths, keeping the setting portable between roots.
        /// </summary>
        public List<string> SearchExcludedPaths { get; set; } = new List<string>();
        public List<SearchHistoryItem> RecentSearches { get; set; } = new();
        public List<SearchHistoryResult> RecentLocations { get; set; } = new();
        public string SearchExtension { get; set; }
        public string SearchPathFilter { get; set; }
        public string SearchMinSize { get; set; }
        public string SearchMaxSize { get; set; }
        public bool SearchAllRoots { get; set; } = true;
        public bool StartInEditMode { get; set; } = true;
        /// <summary>Global appearance used by the WPF shell. Values: Dark, Light, System.</summary>
        public string Theme { get; set; } = "Dark";
        /// <summary>Primary accent HEX color used across buttons, badges, and selection.</summary>
        public string AccentColorHex { get; set; } = "#004DE2";
        /// <summary>Base UI font scale in points (11..15).</summary>
        public double UiFontSize { get; set; } = 12.5;
        /// <summary>Explorer list row density: Compact, Standard, or Comfortable.</summary>
        public string ListDensity { get; set; } = "Standard";
        /// <summary>Confirm before deleting files or folders.</summary>
        public bool ConfirmDelete { get; set; } = true;
        /// <summary>Warn before mutating entries inside nested RPF archives.</summary>
        public bool ConfirmNestedRpfMutation { get; set; } = true;
        /// <summary>Default conflict policy for Explorer imports: replace, skip, or ask/error.</summary>
        public string DefaultImportConflict { get; set; } = "replace";

        // UI Animations (disabled by default)
        public bool EnableAnimations { get; set; } = false;
        public string AnimationSpeed { get; set; } = "Fast";
        public bool AnimateGroups { get; set; } = true;
        public bool AnimateNavigation { get; set; } = true;
        public bool AnimateTree { get; set; } = true;
        public bool AnimateWindows { get; set; } = true;
        public bool AnimateMenusAndPopups { get; set; } = true;
        public bool AnimateMicroInteractions { get; set; } = true;

        // 3D Model Viewer defaults
        public bool ModelShowGrid { get; set; } = true;
        public int ModelViewerDefaultsVersion { get; set; }
        public bool ModelShowSkeleton { get; set; } = false;
        public bool ModelShowBounds { get; set; } = false;
        public bool ModelWireframe { get; set; } = false;
        public string ModelLightingPreset { get; set; } = "Studio";
        public string ModelBackdrop { get; set; } = "graphite";
        public double ModelCameraSensitivity { get; set; } = 1.0;
        public double ModelZoomSpeed { get; set; } = 1.0;
        public bool ModelInvertY { get; set; } = false;

        // Texture Viewer & DDS defaults
        public string TextureDefaultFormat { get; set; } = "Preserve";
        public int TextureMaxMipLevels { get; set; } = 9;
        public bool TextureFitPowerOfTwo { get; set; } = true;
        public string TextureDefaultExportFormat { get; set; } = "PNG";
        public double TextureZoomStep { get; set; } = 1.15;
        public bool TextureShowCheckerboard { get; set; } = true;

        // Rust native engine toggles
        public bool UseRustEngine { get; set; } = true;
        public bool UseRustRpfWrite { get; set; } = true;
        public bool UseRustTextureCodec { get; set; } = true;
        public bool UseRustMeshProc { get; set; } = true;
        public bool UseRustBinarySearch { get; set; } = true;
        public string RustPerformanceProfile { get; set; } = "Balanced";

        // Binary search defaults
        public int BinarySearchDefaultLimit { get; set; } = 5000;
        public bool BinarySearchReverseDefault { get; set; } = true;

        /// <summary>Show generated YTD previews in the file list.</summary>
        public bool ShowThumbnails { get; set; } = true;
        public int YtdThumbnailSize { get; set; } = 18;
        /// <summary>Group file rows by the same category headings used by the WinForms explorer.</summary>
        public bool GroupFileCategories { get; set; } = true;
        /// <summary>Show the collapsible right-hand details inspector pane.</summary>
        public bool ShowInspector { get; set; } = false;
        /// <summary>Highlight the active folder after revealing it in the left tree.</summary>
        public bool HighlightActiveTreePath { get; set; } = true;
        /// <summary>Show the Debug console menu item and enable verbose diagnostics logging.</summary>
        public bool EnableDebugConsole { get; set; } = false;
        /// <summary>Maximum temporary preview/cache size in megabytes.</summary>
        public int CacheLimitMb { get; set; } = 2048;
        /// <summary>Number of days before an unused temporary cache item is removed.</summary>
        public int CacheMaxAgeDays { get; set; } = 14;
        /// <summary>Explorer keyboard shortcuts, keyed by the command id.</summary>
        public Dictionary<string, string> KeyBindings { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<ExplorerMenuItemSetting>> ContextMenus { get; set; } = new();
        /// <summary>Last GTA mods folder used by the Copy to mods workflow.</summary>
        public string ModsPath { get; set; }
        public double WindowLeft { get; set; } = double.NaN;
        public double WindowTop { get; set; } = double.NaN;
        public double WindowWidth { get; set; } = 1360;
        public double WindowHeight { get; set; } = 820;
        public bool Maximized { get; set; }
        public int LayoutVersion { get; set; }
        public double TreeWidth { get; set; } = 248;
        public double NameWidth { get; set; } = 360;
        public double TypeWidth { get; set; } = 150;
        public double SizeWidth { get; set; } = 105;
        public double PathWidth { get; set; } = 460;
        public double ExtensionWidth { get; set; } = 96;
        public double AttributesWidth { get; set; } = 165;
        public double ModifiedWidth { get; set; } = 135;
        public List<string> VisibleColumns { get; set; } = new List<string> { "Name", "Type", "Size", "Path" };
        public List<SettingsPreset> Presets { get; set; } = new List<SettingsPreset>();

        public static List<SettingsPreset> CreateDefaultPresets() => new List<SettingsPreset>
        {
            new SettingsPreset
            {
                Name = "Максимум скорости (Rust)",
                Description = "Включает все нативные Rust-модули (RPF7, текстуры DXT/BC7, 3D-нормали, AVX2 поиск) на максимальном профиле, миниатюры и группировку.",
                Theme = "Dark",
                AccentColorHex = "#004DE2",
                ListDensity = "Standard",
                UiFontSize = 12.5,
                ShowThumbnails = true,
                GroupFileCategories = true,
                ShowInspector = false,
                ModelShowGrid = true,
                ModelShowSkeleton = false,
                ModelLightingPreset = "Studio",
                ModelCameraSensitivity = 1.0,
                TextureDefaultFormat = "Preserve",
                UseRustEngine = true,
                RustPerformanceProfile = "Max",
                CacheLimitMb = 4096,
                CacheMaxAgeDays = 14
            },
            new SettingsPreset
            {
                Name = "Тихий / экономный ПК",
                Description = "Снижает нагрузку на CPU, диск и видеокарту: Rust Eco, кэш до 512 МБ / 7 дней, без миниатюр в списках и MSAA в 3D.",
                Theme = "Dark",
                AccentColorHex = "#10B981",
                ListDensity = "Standard",
                UiFontSize = 12.5,
                ShowThumbnails = false,
                GroupFileCategories = true,
                ShowInspector = false,
                ModelShowGrid = true,
                ModelShowSkeleton = false,
                ModelLightingPreset = "Studio",
                ModelCameraSensitivity = 1.0,
                TextureDefaultFormat = "Preserve",
                UseRustEngine = true,
                RustPerformanceProfile = "Eco",
                CacheLimitMb = 512,
                CacheMaxAgeDays = 7
            },
            new SettingsPreset
            {
                Name = "3D Студия (сетка + скелет)",
                Description = "Профиль для осмотра одежды, педов и пропов: в Model Viewer по умолчанию включены сетка Y=0 и цветной 3D-скелет, студийный свет и мягкая камера.",
                Theme = "Dark",
                AccentColorHex = "#8B5CF6",
                ListDensity = "Standard",
                UiFontSize = 12.5,
                ShowThumbnails = true,
                GroupFileCategories = true,
                ShowInspector = true,
                ModelShowGrid = true,
                ModelShowSkeleton = true,
                ModelLightingPreset = "Studio",
                ModelCameraSensitivity = 1.15,
                TextureDefaultFormat = "BC7",
                UseRustEngine = true,
                RustPerformanceProfile = "Balanced",
                CacheLimitMb = 2048,
                CacheMaxAgeDays = 14
            },
            new SettingsPreset
            {
                Name = "Компактный проводник",
                Description = "Максимальная плотность таблицы (строки 22 px, шрифт 11.5 pt), включённая правая панель инспектора и быстрый просмотр больших архивов.",
                Theme = "Dark",
                AccentColorHex = "#06B6D4",
                ListDensity = "Compact",
                UiFontSize = 11.5,
                ShowThumbnails = true,
                GroupFileCategories = false,
                ShowInspector = true,
                ModelShowGrid = true,
                ModelShowSkeleton = false,
                ModelLightingPreset = "Studio",
                ModelCameraSensitivity = 1.0,
                TextureDefaultFormat = "Preserve",
                UseRustEngine = true,
                RustPerformanceProfile = "Balanced",
                CacheLimitMb = 2048,
                CacheMaxAgeDays = 14
            }
        };

        public void EnsurePresetsPopulated()
        {
            if (Presets == null || Presets.Count == 0)
            {
                Presets = CreateDefaultPresets();
            }
        }

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = true,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
        };

        private static string SettingsDirectory
        {
            get
            {
                var overrideDir = Environment.GetEnvironmentVariable("RPF_EXPLORER_SETTINGS_DIR");
                return !string.IsNullOrWhiteSpace(overrideDir)
                    ? overrideDir
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RPF Walker");
            }
        }
        private static string SettingsPath => Path.Combine(SettingsDirectory, "settings.json");
        internal static string SettingsFilePath => SettingsPath;
        internal static string SettingsFolderPath => SettingsDirectory;
        internal static string ResolveSettingsForRead(string fileName)
        {
            var current = Path.Combine(SettingsDirectory, fileName);
            if (File.Exists(current) || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RPF_EXPLORER_SETTINGS_DIR")))
                return current;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RPF Explorer", fileName);
        }

        public void ResetToDefaults()
        {
            var fresh = new ExplorerSettings();
            StartInEditMode = fresh.StartInEditMode;
            Theme = fresh.Theme;
            AccentColorHex = fresh.AccentColorHex;
            UiFontSize = fresh.UiFontSize;
            ListDensity = fresh.ListDensity;
            ShowThumbnails = fresh.ShowThumbnails;
            YtdThumbnailSize = fresh.YtdThumbnailSize;
            GroupFileCategories = fresh.GroupFileCategories;
            ShowInspector = fresh.ShowInspector;
            HighlightActiveTreePath = fresh.HighlightActiveTreePath;
            EnableDebugConsole = fresh.EnableDebugConsole;
            ConfirmDelete = fresh.ConfirmDelete;
            ConfirmNestedRpfMutation = fresh.ConfirmNestedRpfMutation;
            DefaultImportConflict = fresh.DefaultImportConflict;
            EnableAnimations = fresh.EnableAnimations;
            AnimationSpeed = fresh.AnimationSpeed;
            AnimateGroups = fresh.AnimateGroups;
            AnimateNavigation = fresh.AnimateNavigation;
            AnimateTree = fresh.AnimateTree;
            AnimateWindows = fresh.AnimateWindows;
            AnimateMenusAndPopups = fresh.AnimateMenusAndPopups;
            AnimateMicroInteractions = fresh.AnimateMicroInteractions;
            VisibleColumns = new List<string>(fresh.VisibleColumns);
            ContextMenus = fresh.ContextMenus;

            ModelShowGrid = fresh.ModelShowGrid;
            ModelViewerDefaultsVersion = 1;
            ModelShowSkeleton = fresh.ModelShowSkeleton;
            ModelShowBounds = fresh.ModelShowBounds;
            ModelWireframe = fresh.ModelWireframe;
            ModelLightingPreset = fresh.ModelLightingPreset;
            ModelBackdrop = fresh.ModelBackdrop;
            ModelCameraSensitivity = fresh.ModelCameraSensitivity;
            ModelZoomSpeed = fresh.ModelZoomSpeed;
            ModelInvertY = fresh.ModelInvertY;

            TextureDefaultFormat = fresh.TextureDefaultFormat;
            TextureMaxMipLevels = fresh.TextureMaxMipLevels;
            TextureFitPowerOfTwo = fresh.TextureFitPowerOfTwo;
            TextureDefaultExportFormat = fresh.TextureDefaultExportFormat;
            TextureZoomStep = fresh.TextureZoomStep;
            TextureShowCheckerboard = fresh.TextureShowCheckerboard;

            UseRustEngine = fresh.UseRustEngine;
            UseRustRpfWrite = fresh.UseRustRpfWrite;
            UseRustTextureCodec = fresh.UseRustTextureCodec;
            UseRustMeshProc = fresh.UseRustMeshProc;
            UseRustBinarySearch = fresh.UseRustBinarySearch;
            RustPerformanceProfile = fresh.RustPerformanceProfile;

            SearchAllRoots = fresh.SearchAllRoots;
            BinarySearchDefaultLimit = fresh.BinarySearchDefaultLimit;
            BinarySearchReverseDefault = fresh.BinarySearchReverseDefault;
            CacheLimitMb = fresh.CacheLimitMb;
            CacheMaxAgeDays = fresh.CacheMaxAgeDays;
        }

        public static ExplorerSettings Current => Shared.Value;

        public static ExplorerSettings Load() => Current;

        internal bool AddDefaultDlcPacksFavorite(string gtaFolder)
        {
            if (DefaultDlcPacksFavoriteAdded || string.IsNullOrWhiteSpace(gtaFolder)) return false;
            var path = Path.Combine(gtaFolder, "update", "x64", "dlcpacks");
            if (!Directory.Exists(path)) return false;
            path = Path.GetFullPath(path);
            Favorites ??= new List<string>();
            if (!Favorites.Exists(value => value != null && string.Equals(value.TrimEnd('\\', '/'), path, StringComparison.OrdinalIgnoreCase)))
                Favorites.Insert(0, path);
            DefaultDlcPacksFavoriteAdded = true;
            return true;
        }

        private static ExplorerSettings LoadFromDisk()
        {
            try
            {
                var source = ResolveSettingsForRead("settings.json");
                if (!File.Exists(source))
                {
                    var defaults = new ExplorerSettings();
                    AppLog.VerboseLoggingEnabled = defaults.EnableDebugConsole;
                    return defaults;
                }
                var loaded = JsonSerializer.Deserialize<ExplorerSettings>(File.ReadAllText(source), JsonOptions) ?? new ExplorerSettings();
                loaded.Favorites ??= new List<string>();
                loaded.FavoriteAliases = loaded.FavoriteAliases == null
                    ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(loaded.FavoriteAliases, StringComparer.OrdinalIgnoreCase);
                if (loaded.ModelViewerDefaultsVersion < 1)
                {
                    loaded.ModelShowGrid = true;
                    loaded.ModelViewerDefaultsVersion = 1;
                }
                AppLog.VerboseLoggingEnabled = loaded.EnableDebugConsole;
                return loaded;
            }
            catch
            {
                var fallback = new ExplorerSettings();
                AppLog.VerboseLoggingEnabled = fallback.EnableDebugConsole;
                return fallback;
            }
        }

        public void Save()
        {
            Directory.CreateDirectory(SettingsDirectory);
            var temporary = SettingsPath + ".tmp";
            try { File.WriteAllText(temporary, JsonSerializer.Serialize(this, JsonOptions)); } catch { throw; }
            File.Move(temporary, SettingsPath, true);
        }
    }

    internal sealed class SettingsPreset
    {
        public string Name { get; set; } = "Новый пресет";
        public string Description { get; set; } = string.Empty;
        public string Theme { get; set; } = "Dark";
        public string AccentColorHex { get; set; } = "#004DE2";
        public string ListDensity { get; set; } = "Standard";
        public double UiFontSize { get; set; } = 12.5;
        public bool ShowThumbnails { get; set; } = true;
        public int YtdThumbnailSize { get; set; } = 18;
        public bool GroupFileCategories { get; set; } = true;
        public bool ShowInspector { get; set; } = false;
        public bool ModelShowGrid { get; set; } = true;
        public bool ModelShowSkeleton { get; set; } = false;
        public string ModelLightingPreset { get; set; } = "Studio";
        public double ModelCameraSensitivity { get; set; } = 1.0;
        public string TextureDefaultFormat { get; set; } = "Preserve";
        public bool UseRustEngine { get; set; } = true;
        public string RustPerformanceProfile { get; set; } = "Balanced";
        public int CacheLimitMb { get; set; } = 2048;
        public int CacheMaxAgeDays { get; set; } = 14;
        public bool EnableAnimations { get; set; } = false;
        public string AnimationSpeed { get; set; } = "Fast";
    }
}
