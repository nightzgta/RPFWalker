using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class SettingsWindow : Window
    {
        private readonly ExplorerSettings settings;
        private readonly ToolPreferences toolPreferences = ToolPreferences.Load();
        private readonly Action applied;
        private readonly List<BindingRow> bindings = new List<BindingRow>();
        private readonly List<string> excludedPaths = new List<string>();
        private readonly List<NavCategory> categories = new List<NavCategory>();
        private readonly List<SearchableSetting> searchIndex = new List<SearchableSetting>();

        private string selectedAccentHex = "#004DE2";
        private bool isInitializing = true;
        private bool capture;

        internal SettingsWindow(ExplorerSettings settings, Action applied = null)
        {
            InitializeComponent();
            this.settings = settings ?? ExplorerSettings.Current;
            this.applied = applied;
            this.settings.EnsurePresetsPopulated();
            ExplorerKeyBindings.Normalize(this.settings);
            BuildCategories();
            BuildSearchIndex();
            LoadValues();
            SettingsPathHintText.Text = ExplorerSettings.SettingsFilePath;
            RefreshDiagnostics();
            _ = ComputeCacheSizeAsync();
        }

        private void BuildCategories()
        {
            categories.Clear();
            categories.Add(new NavCategory("general", "Общие и проводник", "Запуск, колонки, безопасность",
                "M 3,3 H 9 V 9 H 3 Z M 11,3 H 17 V 9 H 11 Z M 3,11 H 9 V 17 H 3 Z M 11,11 H 17 V 17 H 11 Z", PageGeneral));
            categories.Add(new NavCategory("appearance", "Внешний вид и тема", "Цвета RGB, плотность, шрифт",
                "M 10,2 A 8,8 0 1 0 18,10 A 2.5,2.5 0 0 1 15.5,12.5 H 14 A 2,2 0 0 0 12,14.5 A 2.5,2.5 0 0 0 14.5,17 A 8,8 0 0 0 10,2 Z", PageAppearance));
            categories.Add(new NavCategory("context-menus", "Контекстное меню", "Пункты, порядок и предпросмотр",
                "M 3,4 H 17 V 6 H 3 Z M 3,9 H 17 V 11 H 3 Z M 3,14 H 13 V 16 H 3 Z", PageContextMenus));
            categories.Add(new NavCategory("animations", "Анимации и плавность", "Группы, дерево, окна, меню",
                "M 3,12 L 7,5 L 11,14 L 14.5,7.5 L 18,12", PageAnimations));
            categories.Add(new NavCategory("presets", "Пресеты профилей", "Просмотр и редактирование",
                "M 3,4 H 17 V 7 H 3 Z M 3,9 H 17 V 12 H 3 Z M 3,14 H 17 V 17 H 3 Z", PagePresets));
            categories.Add(new NavCategory("model", "3D Model Viewer", "Сетка Y=0, скелет, камера",
                "M 10,1 L 18,5.5 V 14.5 L 10,19 L 2,14.5 V 5.5 Z", PageModelViewer));
            categories.Add(new NavCategory("texture", "Texture Viewer и DDS", "Сжатие BC7/DXT, мипы, масштаб",
                "M 2,4 H 18 V 16 H 2 Z M 5,13 L 8,9 L 11,12 L 13.5,10 L 16,13 Z", PageTextureViewer));
            categories.Add(new NavCategory("rust", "Rust-движок и скорость", "Нативное ускорение и потоки",
                "M 11,1 L 3,11 H 10 L 9,19 L 17,9 H 10 Z", PageRust));
            categories.Add(new NavCategory("paths", "Пути GTA V и утилиты", "Каталог игры, mods, Texture Lab",
                "M 2,4 H 8 L 10,6 H 18 V 16 H 2 Z", PagePaths));
            categories.Add(new NavCategory("search", "Поиск и исключения", "Binary Search, лимиты, фильтры",
                "M 8,2 A 6,6 0 1 0 12.2,12.2 L 17,17 L 18.4,15.6 L 13.6,10.8 A 6,6 0 0 0 8,2 Z", PageSearch));
            categories.Add(new NavCategory("cache", "Кэш и профиль", "Лимит диска, сброс, JSON",
                "M 3,5 C 3,3.3 6.1,2 10,2 C 13.9,2 17,3.3 17,5 V 15 C 17,16.7 13.9,18 10,18 C 6.1,18 3,16.7 3,15 Z", PageCache));
            categories.Add(new NavCategory("keys", "Горячие клавиши", "Сочетания команд проводника",
                "M 2,5 H 18 V 15 H 2 Z M 4,7 H 6 V 9 H 4 Z M 8,7 H 10 V 9 H 8 Z M 12,7 H 16 V 9 H 12 Z M 5,11 H 15 V 13 H 5 Z", PageKeyBindings));

            CategoryList.ItemsSource = categories;
            CategoryList.SelectedIndex = 0;
        }

        private void BuildSearchIndex()
        {
            searchIndex.Clear();
            void Add(string catKey, string catTitle, string title, string desc) =>
                searchIndex.Add(new SearchableSetting(catKey, catTitle, title, desc));

            Add("general", "Общие и проводник", "Режим редактирования при запуске", "EditMode, импорт и правка RPF");
            Add("general", "Общие и проводник", "Миниатюры YTD и группировка", "Превью текстур в списке, категории файлов, правый инспектор, подсветка пути в дереве");
            Add("general", "Общие и проводник", "Видимые колонки таблицы", "Имя, Тип, Размер, Путь, Расширение, Атрибуты, Дата изменения");
            Add("general", "Общие и проводник", "Подтверждения удаления и вложенных RPF", "Защита от случайного удаления и правки вложенных архивов");
            Add("appearance", "Внешний вид и тема", "Тема и палитра RGB акцента", "Dark/Light/System тема, Cobalt/Emerald/Violet/Amber/Rose/Cyan и RGB-палитра");
            Add("appearance", "Внешний вид и тема", "Плотность списка и шрифт", "Компактная, стандартная или свободная высота строк, масштаб шрифта");
            Add("context-menus", "Контекстное меню", "Порядок, названия и видимость команд", "Меню ПКМ для файлов, папок, архивов и дерева");
            Add("animations", "Анимации и плавность", "Главное включение и скорость анимаций", "Быстрые плавные анимации (по умолчанию отключены), темп UltraFast / Fast / Smooth");
            Add("animations", "Анимации и плавность", "Сворачивание категорий RPF Archive", "Плавный слайд и поворот шеврона при открытии и закрытии групп");
            Add("animations", "Анимации и плавность", "Окна, дерево, навигация, меню, кнопки", "Анимация таблицы, вкладок, дерева слева, контекстных меню и зума текстур");
            Add("presets", "Пресеты профилей", "Управление и редактирование пресетов", "Создавайте, редактируйте, применяйте и сохраняйте собственные пресеты");
            Add("model", "3D Model Viewer", "Сетка Y=0, 3D скелет, Bounds, Wireframe", "Параметры 3D сцены по умолчанию при открытии YDD/YDR/YFT");
            Add("model", "3D Model Viewer", "Освещение Studio / InGame и фон", "Свет и задник графит / светлый / прозрачная шашка");
            Add("model", "3D Model Viewer", "Чувствительность камеры и зума", "Скорость вращения, колёсика мыши и инверсия оси Y");
            Add("texture", "Texture Viewer и DDS", "Сжатие PNG в DDS (BC7 / DXT5 / DXT1)", "Формат по умолчанию, глубина mip-уровней, выравнивание POT");
            Add("texture", "Texture Viewer и DDS", "Шаг зума, экспорт и шашка фона", "Ctrl+колесо, экспорт PNG/DDS по умолчанию");
            Add("rust", "Rust-движок и скорость", "Нативное ядро rpf_native.dll", "Rust запись RPF, сжатие текстур BC7/DXT, 3D нормали, AVX2 поиск");
            Add("rust", "Rust-движок и скорость", "Профиль нагрузки на процессор", "Eco, Balanced (<=4 потока) или Max производительность");
            Add("paths", "Пути GTA V и утилиты", "Папка GTA V и Enhanced Gen9", "Автопоиск GTA5.exe / GTA5_Enhanced.exe, ключи");
            Add("paths", "Пути GTA V и утилиты", "Папка mods и Texture Lab", "Путь копирования в mods и выходная папка Texture Lab");
            Add("search", "Поиск и исключения", "Бинарный поиск и исключения", "Лимит результатов, Reverse порядок байтов, исключённые папки, история");
            Add("cache", "Кэш и профиль", "Кэш, очистка, полный сброс и JSON", "Лимит МБ, срок хранения дней, Экспорт/Импорт JSON профиля");
            Add("cache", "Кэш и профиль", "Debug консоль и журнал ошибок (%TEMP%)", "Включение меню Debug консоль, подробное логирование и просмотр rpf-wpf.log");
            Add("keys", "Горячие клавиши", "Комбинации клавиш команд", "Переназначение и сброс горячих клавиш проводника");
        }

        private void LoadValues()
        {
            isInitializing = true;
            try
            {
                LoadContextMenuEditor();
                // General & Explorer
                EditModeBox.IsChecked = settings.StartInEditMode;
                ThumbnailsBox.IsChecked = settings.ShowThumbnails;
                SelectByTag(YtdThumbnailSizeBox, settings.YtdThumbnailSize.ToString(CultureInfo.InvariantCulture), 0);
                GroupsBox.IsChecked = settings.GroupFileCategories;
                ShowInspectorBox.IsChecked = settings.ShowInspector;
                HighlightActiveTreePathBox.IsChecked = settings.HighlightActiveTreePath;
                ConfirmDeleteBox.IsChecked = settings.ConfirmDelete;
                ConfirmNestedBox.IsChecked = settings.ConfirmNestedRpfMutation;
                SelectByTag(ImportConflictBox, settings.DefaultImportConflict, 0);

                var cols = new HashSet<string>(settings.VisibleColumns ?? new List<string> { "Name", "Type", "Size", "Path" }, StringComparer.OrdinalIgnoreCase);
                ColTypeBox.IsChecked = cols.Contains("Type");
                ColSizeBox.IsChecked = cols.Contains("Size");
                ColPathBox.IsChecked = cols.Contains("Path");
                ColExtBox.IsChecked = cols.Contains("Extension");
                ColAttrBox.IsChecked = cols.Contains("Attributes");
                ColModifiedBox.IsChecked = cols.Contains("Modified");

                // Appearance
                SelectByTag(ThemeBox, ThemeManager.NormalizeMode(settings.Theme), 0);
                UpdateSelectedAccentUi(settings.AccentColorHex);
                SelectByTag(DensityBox, settings.ListDensity, 1);
                FontSizeSlider.Value = Math.Clamp(settings.UiFontSize, 11.0, 15.0);
                FontSizeValueText.Text = FontSizeSlider.Value.ToString("0.0", CultureInfo.InvariantCulture);

                // Animations
                AnimationsMasterBox.IsChecked = settings.EnableAnimations;
                SelectByTag(AnimationSpeedBox, settings.AnimationSpeed, 1);
                AnimGroupsBox.IsChecked = settings.AnimateGroups;
                AnimNavigationBox.IsChecked = settings.AnimateNavigation;
                AnimTreeBox.IsChecked = settings.AnimateTree;
                AnimWindowsBox.IsChecked = settings.AnimateWindows;
                AnimMenusBox.IsChecked = settings.AnimateMenusAndPopups;
                AnimMicroBox.IsChecked = settings.AnimateMicroInteractions;
                UpdateAnimationDemoState();

                // Presets
                RefreshPresetsList(selectIndex: 0);

                // 3D Model Viewer
                ModelGridBox.IsChecked = settings.ModelShowGrid;
                ModelSkeletonBox.IsChecked = settings.ModelShowSkeleton;
                ModelBoundsBox.IsChecked = settings.ModelShowBounds;
                ModelWireframeBox.IsChecked = settings.ModelWireframe;
                SelectByTag(ModelLightingBox, settings.ModelLightingPreset, 0);
                SelectByTag(ModelBackdropBox, settings.ModelBackdrop, 0);
                ModelSensitivitySlider.Value = Math.Clamp(settings.ModelCameraSensitivity, 0.4, 2.5);
                ModelZoomSlider.Value = Math.Clamp(settings.ModelZoomSpeed, 0.5, 2.0);
                ModelInvertYBox.IsChecked = settings.ModelInvertY;
                ModelSensitivityText.Text = ModelSensitivitySlider.Value.ToString("0.00×", CultureInfo.InvariantCulture);
                ModelZoomText.Text = ModelZoomSlider.Value.ToString("0.00×", CultureInfo.InvariantCulture);

                // Texture Viewer & DDS
                SelectByTag(TexFormatBox, settings.TextureDefaultFormat, 0);
                TexMipsSlider.Value = Math.Clamp(settings.TextureMaxMipLevels, 1, 12);
                TexMipsText.Text = ((int)TexMipsSlider.Value).ToString(CultureInfo.InvariantCulture);
                TexPotBox.IsChecked = settings.TextureFitPowerOfTwo;
                SelectByTag(TexExportBox, settings.TextureDefaultExportFormat, 0);
                TexZoomStepSlider.Value = Math.Clamp(settings.TextureZoomStep, 1.05, 1.40);
                TexZoomStepText.Text = TexZoomStepSlider.Value.ToString("0.00×", CultureInfo.InvariantCulture);
                TexCheckerBox.IsChecked = settings.TextureShowCheckerboard;

                // Rust Engine
                RustMasterBox.IsChecked = settings.UseRustEngine;
                RustWriteBox.IsChecked = settings.UseRustRpfWrite;
                RustTextureBox.IsChecked = settings.UseRustTextureCodec;
                RustMeshBox.IsChecked = settings.UseRustMeshProc;
                RustSearchBox.IsChecked = settings.UseRustBinarySearch;
                SelectByTag(RustProfileBox, settings.RustPerformanceProfile, 1);

                // Paths
                GtaPathBox.Text = settings.GtaPath ?? string.Empty;
                GtaGen9Box.IsChecked = settings.GtaGen9;
                ModsPathBox.Text = settings.ModsPath ?? string.Empty;
                TextureLabOutBox.Text = toolPreferences.TextureLabOutput ?? string.Empty;

                // Search & Excludes
                SearchAllRootsBox.IsChecked = settings.SearchAllRoots;
                BinSearchReverseBox.IsChecked = settings.BinarySearchReverseDefault;
                BinSearchLimitBox.Text = Math.Clamp(settings.BinarySearchDefaultLimit, 100, 100000).ToString(CultureInfo.InvariantCulture);
                excludedPaths.Clear();
                if (settings.SearchExcludedPaths != null) excludedPaths.AddRange(settings.SearchExcludedPaths);
                RefreshExcludesList();

                // Cache
                CacheLimitBox.Text = Math.Clamp(settings.CacheLimitMb, 64, 65536).ToString(CultureInfo.InvariantCulture);
                CacheAgeBox.Text = Math.Clamp(settings.CacheMaxAgeDays, 1, 365).ToString(CultureInfo.InvariantCulture);
                EnableDebugConsoleBox.IsChecked = settings.EnableDebugConsole;
                CacheStatusText.Text = "Папка кэша: " + CacheManager.Root;

                // Key Bindings
                LoadKeyBindingsList();

                DirtyBadge.Visibility = Visibility.Collapsed;
                UpdateLivePreview();
                StatusText.Text = "Все параметры загружены";
            }
            finally
            {
                isInitializing = false;
            }
        }

        private void UpdateSelectedAccentUi(string hex)
        {
            var c = ThemeManager.ParseAccentOrDefault(hex);
            selectedAccentHex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            var brush = new SolidColorBrush(c);
            var lum = 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;
            if (CustomRgbSwatchButton != null) CustomRgbSwatchButton.Background = brush;
            if (CustomSwatchPlusText != null) CustomSwatchPlusText.Foreground = new SolidColorBrush(lum > 175 ? Color.FromRgb(0x12, 0x14, 0x1A) : Colors.White);
            if (AccentRgbText != null) AccentRgbText.Text = $"RGB({c.R}, {c.G}, {c.B})";
        }

        private void LoadKeyBindingsList()
        {
            bindings.Clear();
            var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Refresh"] = "Обновить текущую папку", ["Back"] = "Назад (Alt+Left)", ["BackspaceBack"] = "Назад (Backspace)",
                ["Forward"] = "Вперёд", ["Up"] = "Вверх", ["FocusAddress"] = "Изменить адрес",
                ["SearchAll"] = "Поиск по всем корням", ["OpenSelected"] = "Открыть выбранное", ["Rename"] = "Переименовать",
                ["Delete"] = "Удалить", ["OpenArchive"] = "Открыть архив", ["Extract"] = "Извлечь",
                ["Copy"] = "Копировать", ["Cut"] = "Вырезать", ["Paste"] = "Вставить", ["SelectAll"] = "Выбрать всё",
                ["CreateDirectory"] = "Создать папку", ["ImportFile"] = "Импортировать файл",
                ["ImportXml"] = "Импортировать XML", ["Cancel"] = "Отменить операцию"
            };
            foreach (var command in ExplorerKeyBindings.Commands())
            {
                bindings.Add(new BindingRow(command, labels.TryGetValue(command, out var label) ? label : command,
                    ExplorerKeyBindings.GetGesture(settings, command)));
            }
            FilterKeyBindingsView();
        }

        private void FilterKeyBindingsView()
        {
            var q = BindingsFilterBox?.Text?.Trim() ?? string.Empty;
            var filtered = string.IsNullOrEmpty(q)
                ? bindings
                : bindings.Where(b => b.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) || b.Gesture.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
            BindingsList.ItemsSource = null;
            BindingsList.ItemsSource = filtered;
        }

        private static void SelectByTag(ComboBox box, string tag, int fallbackIndex)
        {
            if (box == null) return;
            for (var i = 0; i < box.Items.Count; i++)
            {
                if (box.Items[i] is ComboBoxItem item && string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
                {
                    box.SelectedIndex = i;
                    return;
                }
            }
            box.SelectedIndex = Math.Clamp(fallbackIndex, 0, Math.Max(0, box.Items.Count - 1));
        }

        private static string SelectedTag(ComboBox box, string fallback) =>
            (box?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? fallback;

        private void MarkDirty()
        {
            if (isInitializing) return;
            if (DirtyBadge != null)
            {
                var wasCollapsed = DirtyBadge.Visibility != Visibility.Visible;
                DirtyBadge.Visibility = Visibility.Visible;
                if (wasCollapsed && UiAnimations.ShouldAnimateMenus)
                {
                    UiAnimations.AnimatePopIn(DirtyBadge, baseMs: 135.0, startScale: 0.88);
                }
            }
            UpdateLivePreview();
        }

        private void UpdateLivePreview()
        {
            if (PreviewCanvas == null) return;
            var mode = SelectedTag(ThemeBox, "Dark");
            var isLight = string.Equals(mode, "Light", StringComparison.OrdinalIgnoreCase);
            var accent = ThemeManager.ParseAccentOrDefault(selectedAccentHex);
            var lum = 0.2126 * accent.R + 0.7152 * accent.G + 0.0722 * accent.B;
            var accentBrush = new SolidColorBrush(accent);
            var accentFg = new SolidColorBrush(lum > 175 ? Color.FromRgb(0x12, 0x14, 0x1A) : Colors.White);
            var accentSoft = new SolidColorBrush(Color.FromArgb(46, accent.R, accent.G, accent.B));
            var accentSel = new SolidColorBrush(Color.FromArgb(70, accent.R, accent.G, accent.B));

            PreviewCanvas.Background = new SolidColorBrush(isLight ? Color.FromRgb(0xF3, 0xF4, 0xF6) : Color.FromRgb(0x1A, 0x1A, 0x1B));
            PreviewCanvas.BorderBrush = new SolidColorBrush(isLight ? Color.FromRgb(0xC9, 0xCE, 0xD8) : Color.FromRgb(0x32, 0x32, 0x35));
            var textBrush = new SolidColorBrush(isLight ? Color.FromRgb(0x16, 0x18, 0x1D) : Color.FromRgb(0xF5, 0xF6, 0xF8));
            var mutedBrush = new SolidColorBrush(isLight ? Color.FromRgb(0x5F, 0x66, 0x75) : Color.FromRgb(0xA6, 0xAA, 0xB4));
            var groupBrush = isLight
                ? new SolidColorBrush(Color.FromRgb((byte)Math.Max(0, accent.R - 20), (byte)Math.Max(0, accent.G - 20), (byte)Math.Max(0, accent.B - 20)))
                : new SolidColorBrush(Color.FromRgb((byte)Math.Min(255, accent.R + 90), (byte)Math.Min(255, accent.G + 90), (byte)Math.Min(255, accent.B + 90)));
            PreviewAppName.Foreground = textBrush;
            PreviewRow1Text.Foreground = textBrush;
            PreviewRow2Text.Foreground = textBrush;
            PreviewGroupTitle.Foreground = groupBrush;
            PreviewRow1Size.Foreground = mutedBrush;
            PreviewAnimStatusText.Foreground = mutedBrush;

            PreviewLogoBadge.Background = accentBrush;
            PreviewLogoText.Foreground = accentFg;
            PreviewModePill.Background = accentSoft;
            PreviewModeText.Foreground = accentBrush;
            PreviewModeText.Text = EditModeBox?.IsChecked == true ? "EDIT" : "READ";

            PreviewThumbBadge.Background = accentBrush;
            PreviewThumbBadge.Visibility = ThumbnailsBox?.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PreviewGroupTitle.Visibility = GroupsBox?.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PreviewRow1.Background = accentSel;

            var font = Math.Clamp(FontSizeSlider?.Value ?? 12.5, 11.0, 15.0) - 1.0;
            PreviewRow1Text.FontSize = font;
            PreviewRow2Text.FontSize = font;

            var density = SelectedTag(DensityBox, "Standard");
            var padY = density == "Compact" ? 2.0 : density == "Comfortable" ? 7.0 : 4.0;
            PreviewRow1.Padding = new Thickness(6, padY, 6, padY);
            PreviewRow2.Padding = new Thickness(6, padY, 6, padY);

            if (PreviewAnimStatusText != null)
            {
                var enabled = AnimationsMasterBox?.IsChecked == true;
                var speedTag = SelectedTag(AnimationSpeedBox, "Fast");
                var speedLabel = speedTag == "UltraFast" ? "Молниеносная" : speedTag == "Smooth" ? "Мягкая" : "Быстрая";
                PreviewAnimStatusText.Text = enabled ? $"Анимации: Вкл · {speedLabel}" : "Анимации: Выкл";
            }
            if (!isInitializing && UiAnimations.ShouldAnimateMenus)
            {
                UiAnimations.AnimateFadeIn(PreviewCanvas, baseMs: 110.0, startOpacity: 0.72);
            }
        }

        private void CategoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!(CategoryList.SelectedItem is NavCategory cat)) return;
            foreach (var c in categories)
            {
                c.Panel.Visibility = ReferenceEquals(c, cat) ? Visibility.Visible : Visibility.Collapsed;
            }
            var showMenuPreview = cat.Key == "context-menus";
            ContextMenuPreviewPane.Visibility = showMenuPreview ? Visibility.Visible : Visibility.Collapsed;
            DefaultSettingsPreviewPane.Visibility = showMenuPreview ? Visibility.Collapsed : Visibility.Visible;
            if (string.IsNullOrWhiteSpace(SettingsSearchBox?.Text))
            {
                SearchResultsPanel.Visibility = Visibility.Collapsed;
                SectionTitleText.Text = cat.Title;
                SectionSubtitleText.Text = cat.Subtitle;
                ResetSectionButton.Visibility = string.Equals(cat.Key, "presets", StringComparison.Ordinal) ? Visibility.Collapsed : Visibility.Visible;
            }
            ContentScrollViewer?.ScrollToTop();
            if (!isInitializing && UiAnimations.ShouldAnimateMenus)
            {
                UiAnimations.AnimateContentReveal(cat.Panel, offsetY: 10.0, offsetX: 0.0, baseMs: 155.0, startOpacity: 0.0);
                UiAnimations.AnimateContentReveal(SectionTitleText, offsetY: 4.0, offsetX: 0.0, baseMs: 125.0, startOpacity: 0.35);
            }
        }

        private void SettingsSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (isInitializing) return;
            var q = SettingsSearchBox.Text?.Trim() ?? string.Empty;
            SearchPlaceholder.Visibility = string.IsNullOrEmpty(q) ? Visibility.Visible : Visibility.Collapsed;
            ClearSearchBtn.Visibility = string.IsNullOrEmpty(q) ? Visibility.Collapsed : Visibility.Visible;

            if (string.IsNullOrEmpty(q))
            {
                SearchResultsPanel.Visibility = Visibility.Collapsed;
                CategoryList_SelectionChanged(null, null);
                return;
            }

            foreach (var c in categories) c.Panel.Visibility = Visibility.Collapsed;
            var hits = searchIndex.Where(s =>
                s.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                s.Description.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                s.CategoryTitle.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

            var wasCollapsed = SearchResultsPanel.Visibility != Visibility.Visible;
            SearchResultsPanel.Visibility = Visibility.Visible;
            ResetSectionButton.Visibility = Visibility.Collapsed;
            SectionTitleText.Text = "Поиск настроек";
            SectionSubtitleText.Text = $"По запросу «{q}» найдено разделов: {hits.Count}";
            SearchSummaryText.Text = hits.Count == 0
                ? "Ничего не найдено. Попробуйте другой запрос (например: Rust, BC7, скелет, шрифт, тема)."
                : $"Найдено совпадений: {hits.Count}. Нажмите «Открыть →» для перехода:";
            SearchHitsList.ItemsSource = hits;
            if (wasCollapsed && UiAnimations.ShouldAnimateMenus)
            {
                UiAnimations.AnimateContentReveal(SearchResultsPanel, offsetY: 8.0, offsetX: 0.0, baseMs: 140.0, startOpacity: 0.2);
            }
        }

        private void ClearSearchBtn_Click(object sender, RoutedEventArgs e) => SettingsSearchBox.Text = string.Empty;

        private void JumpToCategory_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is Button btn) || !(btn.Tag is string key)) return;
            SelectCategoryByKey(key);
        }

        private void OpenPresetsPage_Click(object sender, RoutedEventArgs e) => SelectCategoryByKey("presets");

        private void SelectCategoryByKey(string key)
        {
            SettingsSearchBox.Text = string.Empty;
            var cat = categories.FirstOrDefault(c => string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase));
            if (cat != null) CategoryList.SelectedItem = cat;
        }

        private int GetYtdThumbnailSize() =>
            int.TryParse(SelectedTag(YtdThumbnailSizeBox, "18"), out var size) ? size : 18;

        private void SettingControl_Changed(object sender, RoutedEventArgs e) => MarkDirty();

        private void AnimationSetting_Changed(object sender, RoutedEventArgs e)
        {
            UpdateAnimationDemoState();
            MarkDirty();
        }

        private void AnimationSpeedBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (isInitializing) return;
            UpdateAnimationDemoState();
            MarkDirty();
        }

        private void UpdateAnimationDemoState()
        {
            var enabled = AnimationsMasterBox?.IsChecked == true;
            var speed = SelectedTag(AnimationSpeedBox, "Fast");
            if (AnimationSubOptionsPanel != null)
            {
                AnimationSubOptionsPanel.IsEnabled = enabled;
                AnimationSubOptionsPanel.Opacity = enabled ? 1.0 : 0.55;
            }
            if (AnimDemoExpander != null)
            {
                UiAnimations.SetPreviewEnabledOverride(AnimDemoExpander, enabled);
                UiAnimations.SetPreviewSpeedOverride(AnimDemoExpander, speed);
            }
        }

        private void AnimDemoHeader_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (WpfTreeHelper.FindParent<System.Windows.Controls.Primitives.ToggleButton>(e.OriginalSource as DependencyObject) != null)
            {
                return;
            }
            if (AnimDemoExpander != null)
            {
                AnimDemoExpander.IsExpanded = !AnimDemoExpander.IsExpanded;
                e.Handled = true;
            }
        }

        private void TestTransition_Click(object sender, RoutedEventArgs e)
        {
            var enabled = AnimationsMasterBox?.IsChecked == true;
            if (!enabled)
            {
                StatusText.Text = "Включите галочку «Включить плавные анимации интерфейса», чтобы протестировать эффекты";
                return;
            }
            var speed = SelectedTag(AnimationSpeedBox, "Fast");
            UiAnimations.AnimateContentReveal(AnimDemoCard, offsetY: 10.0, offsetX: 0.0, baseMs: 160.0, startOpacity: 0.0, force: true, speedOverride: speed);
            if (AnimDemoExpander != null) AnimDemoExpander.IsExpanded = !AnimDemoExpander.IsExpanded;
            StatusText.Text = "Выполнен тест перехода и сворачивания/раскрытия группы";
        }

        private void ThemeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (isInitializing) return;
            MarkDirty();
        }

        private void Swatch_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string hex)
            {
                UpdateSelectedAccentUi(hex);
                MarkDirty();
            }
        }

        private void OpenColorPicker_Click(object sender, RoutedEventArgs e)
        {
            var current = ThemeManager.ParseAccentOrDefault(selectedAccentHex);
            var picker = new ColorPickerWindow(current) { Owner = this };
            if (picker.ShowDialog() == true)
            {
                UpdateSelectedAccentUi(picker.SelectedHex);
                MarkDirty();
                StatusText.Text = $"Выбран акцент {AccentRgbText.Text} — нажмите «Применить»";
            }
        }

        private void SettingSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (FontSizeValueText != null && sender == FontSizeSlider)
                FontSizeValueText.Text = FontSizeSlider.Value.ToString("0.0", CultureInfo.InvariantCulture);
            else if (ModelSensitivityText != null && sender == ModelSensitivitySlider)
                ModelSensitivityText.Text = ModelSensitivitySlider.Value.ToString("0.00×", CultureInfo.InvariantCulture);
            else if (ModelZoomText != null && sender == ModelZoomSlider)
                ModelZoomText.Text = ModelZoomSlider.Value.ToString("0.00×", CultureInfo.InvariantCulture);
            else if (TexMipsText != null && sender == TexMipsSlider)
                TexMipsText.Text = ((int)TexMipsSlider.Value).ToString(CultureInfo.InvariantCulture);
            else if (TexZoomStepText != null && sender == TexZoomStepSlider)
                TexZoomStepText.Text = TexZoomStepSlider.Value.ToString("0.00×", CultureInfo.InvariantCulture);
            MarkDirty();
        }

        // =========================================================================
        // Editable Presets Management
        // =========================================================================

        private void RefreshPresetsList(int selectIndex = -1)
        {
            settings.EnsurePresetsPopulated();
            var rows = settings.Presets.Select(p => new PresetListItem(p)).ToList();
            PresetsList.ItemsSource = null;
            PresetsList.ItemsSource = rows;
            if (rows.Count > 0)
            {
                PresetsList.SelectedIndex = Math.Clamp(selectIndex < 0 ? 0 : selectIndex, 0, rows.Count - 1);
            }
            UpdatePresetEditorDetails();
        }

        private void PresetsList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdatePresetEditorDetails();

        private void UpdatePresetEditorDetails()
        {
            if (!(PresetsList.SelectedItem is PresetListItem row))
            {
                PresetEditorCard.IsEnabled = false;
                PresetNameBox.Text = string.Empty;
                PresetDescBox.Text = string.Empty;
                PresetSummaryDetailsText.Text = "Выберите пресет или создайте новый.";
                return;
            }
            PresetEditorCard.IsEnabled = true;
            var p = row.Preset;
            PresetNameBox.Text = p.Name;
            PresetDescBox.Text = p.Description;
            var c = ThemeManager.ParseAccentOrDefault(p.AccentColorHex);
            PresetSummaryDetailsText.Text =
                $"Тема: {p.Theme} · Акцент RGB({c.R},{c.G},{c.B}) · Плотность: {p.ListDensity} · Шрифт: {p.UiFontSize:0.0} pt\n" +
                $"Миниатюры YTD: {(p.ShowThumbnails ? "Да" : "Нет")} · Группы: {(p.GroupFileCategories ? "Да" : "Нет")} · Анимации: {(p.EnableAnimations ? "Вкл (" + p.AnimationSpeed + ")" : "Выкл")}\n" +
                $"3D Viewer: Сетка={(p.ModelShowGrid ? "Да" : "Нет")}, Скелет 3D={(p.ModelShowSkeleton ? "Да" : "Нет")}, Свет={p.ModelLightingPreset}, Камера={p.ModelCameraSensitivity:0.00}×\n" +
                $"DDS: {p.TextureDefaultFormat} · Rust={(p.UseRustEngine ? p.RustPerformanceProfile : "Выкл")} · Кэш={p.CacheLimitMb} МБ / {p.CacheMaxAgeDays} дн.";
        }

        private SettingsPreset SnapshotCurrentForm(string name, string description) => new SettingsPreset
        {
            Name = name,
            Description = description,
            Theme = SelectedTag(ThemeBox, "Dark"),
            AccentColorHex = selectedAccentHex,
            ListDensity = SelectedTag(DensityBox, "Standard"),
            UiFontSize = Math.Round(Math.Clamp(FontSizeSlider.Value, 11.0, 15.0), 1),
            ShowThumbnails = ThumbnailsBox.IsChecked == true,
            YtdThumbnailSize = GetYtdThumbnailSize(),
            GroupFileCategories = GroupsBox.IsChecked == true,
            ShowInspector = ShowInspectorBox.IsChecked == true,
            ModelShowGrid = ModelGridBox.IsChecked == true,
            ModelShowSkeleton = ModelSkeletonBox.IsChecked == true,
            ModelLightingPreset = SelectedTag(ModelLightingBox, "Studio"),
            ModelCameraSensitivity = Math.Round(ModelSensitivitySlider.Value, 2),
            TextureDefaultFormat = SelectedTag(TexFormatBox, "Preserve"),
            UseRustEngine = RustMasterBox.IsChecked == true,
            RustPerformanceProfile = SelectedTag(RustProfileBox, "Balanced"),
            CacheLimitMb = int.TryParse(CacheLimitBox.Text, out var lim) ? Math.Clamp(lim, 64, 65536) : 2048,
            CacheMaxAgeDays = int.TryParse(CacheAgeBox.Text, out var age) ? Math.Clamp(age, 1, 365) : 14,
            EnableAnimations = AnimationsMasterBox.IsChecked == true,
            AnimationSpeed = SelectedTag(AnimationSpeedBox, "Fast")
        };

        private void ApplySelectedPreset_Click(object sender, RoutedEventArgs e)
        {
            if (!(PresetsList.SelectedItem is PresetListItem row)) return;
            var p = row.Preset;
            isInitializing = true;
            try
            {
                SelectByTag(ThemeBox, ThemeManager.NormalizeMode(p.Theme), 0);
                UpdateSelectedAccentUi(p.AccentColorHex);
                SelectByTag(DensityBox, p.ListDensity, 1);
                FontSizeSlider.Value = Math.Clamp(p.UiFontSize, 11.0, 15.0);
                FontSizeValueText.Text = FontSizeSlider.Value.ToString("0.0", CultureInfo.InvariantCulture);
                ThumbnailsBox.IsChecked = p.ShowThumbnails;
                SelectByTag(YtdThumbnailSizeBox, p.YtdThumbnailSize.ToString(CultureInfo.InvariantCulture), 0);
                GroupsBox.IsChecked = p.GroupFileCategories;
                ShowInspectorBox.IsChecked = p.ShowInspector;
                ModelGridBox.IsChecked = p.ModelShowGrid;
                ModelSkeletonBox.IsChecked = p.ModelShowSkeleton;
                SelectByTag(ModelLightingBox, p.ModelLightingPreset, 0);
                ModelSensitivitySlider.Value = Math.Clamp(p.ModelCameraSensitivity, 0.4, 2.5);
                ModelSensitivityText.Text = ModelSensitivitySlider.Value.ToString("0.00×", CultureInfo.InvariantCulture);
                SelectByTag(TexFormatBox, p.TextureDefaultFormat, 0);
                RustMasterBox.IsChecked = p.UseRustEngine;
                SelectByTag(RustProfileBox, p.RustPerformanceProfile, 1);
                CacheLimitBox.Text = Math.Clamp(p.CacheLimitMb, 64, 65536).ToString(CultureInfo.InvariantCulture);
                CacheAgeBox.Text = Math.Clamp(p.CacheMaxAgeDays, 1, 365).ToString(CultureInfo.InvariantCulture);
                AnimationsMasterBox.IsChecked = p.EnableAnimations;
                SelectByTag(AnimationSpeedBox, p.AnimationSpeed, 1);
                UpdateAnimationDemoState();
            }
            finally
            {
                isInitializing = false;
            }
            MarkDirty();
            StatusText.Text = $"Пресет «{p.Name}» загружен — нажмите «Применить»";
        }

        private void AddPresetFromCurrent_Click(object sender, RoutedEventArgs e)
        {
            var baseName = "Мой пресет";
            var idx = settings.Presets.Count + 1;
            var name = $"{baseName} #{idx}";
            var preset = SnapshotCurrentForm(name, "Пользовательский профиль от " + DateTime.Now.ToString("dd.MM HH:mm"));
            settings.Presets.Add(preset);
            RefreshPresetsList(settings.Presets.Count - 1);
            MarkDirty();
            StatusText.Text = $"Создан новый пресет «{name}»";
        }

        private void UpdateSelectedPreset_Click(object sender, RoutedEventArgs e)
        {
            if (!(PresetsList.SelectedItem is PresetListItem row)) return;
            var idx = settings.Presets.IndexOf(row.Preset);
            if (idx < 0) return;
            var name = string.IsNullOrWhiteSpace(PresetNameBox.Text) ? row.Preset.Name : PresetNameBox.Text.Trim();
            var desc = PresetDescBox.Text?.Trim() ?? string.Empty;
            settings.Presets[idx] = SnapshotCurrentForm(name, desc);
            RefreshPresetsList(idx);
            MarkDirty();
            StatusText.Text = $"Пресет «{name}» обновлён текущими параметрами";
        }

        private void DeleteSelectedPreset_Click(object sender, RoutedEventArgs e)
        {
            if (!(PresetsList.SelectedItem is PresetListItem row)) return;
            if (settings.Presets.Count <= 1)
            {
                StatusText.Text = "Должен оставаться хотя бы один пресет";
                return;
            }
            var idx = settings.Presets.IndexOf(row.Preset);
            if (idx >= 0) settings.Presets.RemoveAt(idx);
            RefreshPresetsList(Math.Max(0, idx - 1));
            MarkDirty();
            StatusText.Text = "Пресет удалён — нажмите «Применить» для сохранения";
        }

        private void RestoreDefaultPresets_Click(object sender, RoutedEventArgs e)
        {
            settings.Presets = ExplorerSettings.CreateDefaultPresets();
            RefreshPresetsList(0);
            MarkDirty();
            StatusText.Text = "Стандартные пресеты восстановлены";
        }

        private void ResetSection_Click(object sender, RoutedEventArgs e)
        {
            if (!(CategoryList.SelectedItem is NavCategory cat)) return;
            var def = new ExplorerSettings();
            isInitializing = true;
            try
            {
                switch (cat.Key)
                {
                    case "general":
                        EditModeBox.IsChecked = def.StartInEditMode; ThumbnailsBox.IsChecked = def.ShowThumbnails;
                        SelectByTag(YtdThumbnailSizeBox, def.YtdThumbnailSize.ToString(CultureInfo.InvariantCulture), 0);
                        GroupsBox.IsChecked = def.GroupFileCategories; ShowInspectorBox.IsChecked = def.ShowInspector;
                        ConfirmDeleteBox.IsChecked = def.ConfirmDelete; ConfirmNestedBox.IsChecked = def.ConfirmNestedRpfMutation;
                        SelectByTag(ImportConflictBox, def.DefaultImportConflict, 0);
                        ColTypeBox.IsChecked = true; ColSizeBox.IsChecked = true; ColPathBox.IsChecked = true;
                        ColExtBox.IsChecked = false; ColAttrBox.IsChecked = false; ColModifiedBox.IsChecked = false;
                        break;
                    case "appearance":
                        SelectByTag(ThemeBox, def.Theme, 0); UpdateSelectedAccentUi(def.AccentColorHex);
                        SelectByTag(DensityBox, def.ListDensity, 1); FontSizeSlider.Value = def.UiFontSize;
                        break;
                    case "context-menus":
                        ResetContextMenuEditor();
                        break;
                    case "animations":
                        AnimationsMasterBox.IsChecked = def.EnableAnimations;
                        SelectByTag(AnimationSpeedBox, def.AnimationSpeed, 1);
                        AnimGroupsBox.IsChecked = def.AnimateGroups;
                        AnimNavigationBox.IsChecked = def.AnimateNavigation;
                        AnimTreeBox.IsChecked = def.AnimateTree;
                        AnimWindowsBox.IsChecked = def.AnimateWindows;
                        AnimMenusBox.IsChecked = def.AnimateMenusAndPopups;
                        AnimMicroBox.IsChecked = def.AnimateMicroInteractions;
                        UpdateAnimationDemoState();
                        break;
                    case "model":
                        ModelGridBox.IsChecked = def.ModelShowGrid; ModelSkeletonBox.IsChecked = def.ModelShowSkeleton;
                        ModelBoundsBox.IsChecked = def.ModelShowBounds; ModelWireframeBox.IsChecked = def.ModelWireframe;
                        SelectByTag(ModelLightingBox, def.ModelLightingPreset, 0); SelectByTag(ModelBackdropBox, def.ModelBackdrop, 0);
                        ModelSensitivitySlider.Value = def.ModelCameraSensitivity; ModelZoomSlider.Value = def.ModelZoomSpeed;
                        ModelInvertYBox.IsChecked = def.ModelInvertY;
                        break;
                    case "texture":
                        SelectByTag(TexFormatBox, def.TextureDefaultFormat, 0); TexMipsSlider.Value = def.TextureMaxMipLevels;
                        TexPotBox.IsChecked = def.TextureFitPowerOfTwo; SelectByTag(TexExportBox, def.TextureDefaultExportFormat, 0);
                        TexZoomStepSlider.Value = def.TextureZoomStep; TexCheckerBox.IsChecked = def.TextureShowCheckerboard;
                        break;
                    case "rust":
                        RustMasterBox.IsChecked = def.UseRustEngine; RustWriteBox.IsChecked = def.UseRustRpfWrite;
                        RustTextureBox.IsChecked = def.UseRustTextureCodec; RustMeshBox.IsChecked = def.UseRustMeshProc;
                        RustSearchBox.IsChecked = def.UseRustBinarySearch; SelectByTag(RustProfileBox, def.RustPerformanceProfile, 1);
                        break;
                    case "search":
                        SearchAllRootsBox.IsChecked = def.SearchAllRoots; BinSearchReverseBox.IsChecked = def.BinarySearchReverseDefault;
                        BinSearchLimitBox.Text = def.BinarySearchDefaultLimit.ToString(CultureInfo.InvariantCulture);
                        break;
                    case "cache":
                        CacheLimitBox.Text = def.CacheLimitMb.ToString(CultureInfo.InvariantCulture);
                        CacheAgeBox.Text = def.CacheMaxAgeDays.ToString(CultureInfo.InvariantCulture);
                        break;
                    case "keys":
                        ResetBindings_Click(null, null);
                        break;
                }
            }
            finally
            {
                isInitializing = false;
            }
            MarkDirty();
            StatusText.Text = $"Раздел «{cat.Title}» сброшен — нажмите «Применить»";
        }

        private void ResetAll_Click(object sender, RoutedEventArgs e)
        {
            settings.ResetToDefaults();
            ExplorerKeyBindings.Normalize(settings);
            foreach (var row in bindings) row.Gesture = ExplorerKeyBindings.GetDefaults().TryGetValue(row.Command, out var v) ? v : row.Gesture;
            settings.KeyBindings = bindings.ToDictionary(r => r.Command, r => r.Gesture, StringComparer.OrdinalIgnoreCase);
            LoadValues();
            MarkDirty();
            StatusText.Text = "Все настройки сброшены — нажмите «Применить»";
        }

        private bool TryApplyToSettings()
        {
            if (!int.TryParse(CacheLimitBox.Text, out var limit) || limit < 64 || limit > 65536 ||
                !int.TryParse(CacheAgeBox.Text, out var age) || age < 1 || age > 365)
            {
                StatusText.Text = "Ошибка: лимит кэша 64–65536 МБ, срок хранения 1–365 дней";
                return false;
            }
            if (!int.TryParse(BinSearchLimitBox.Text, out var binLimit) || binLimit < 100 || binLimit > 100000)
            {
                StatusText.Text = "Ошибка: лимит Binary Search должен быть от 100 до 100 000";
                return false;
            }
            var invalid = bindings.FirstOrDefault(row => !ExplorerKeyBindings.TryParse(row.Gesture, out _));
            if (invalid != null) { StatusText.Text = "Неверное сочетание клавиш: " + invalid.Gesture; return false; }
            var duplicates = bindings.GroupBy(row => row.Gesture, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
            if (duplicates != null) { StatusText.Text = "Сочетание назначено нескольким командам: " + duplicates.Key; return false; }

            // General & Explorer
            settings.StartInEditMode = EditModeBox.IsChecked == true;
            settings.ShowThumbnails = ThumbnailsBox.IsChecked == true;
            settings.YtdThumbnailSize = GetYtdThumbnailSize();
            settings.GroupFileCategories = GroupsBox.IsChecked == true;
            settings.ShowInspector = ShowInspectorBox.IsChecked == true;
            settings.HighlightActiveTreePath = HighlightActiveTreePathBox.IsChecked == true;
            settings.ConfirmDelete = ConfirmDeleteBox.IsChecked == true;
            settings.ConfirmNestedRpfMutation = ConfirmNestedBox.IsChecked == true;
            settings.DefaultImportConflict = SelectedTag(ImportConflictBox, "replace");

            var cols = new List<string> { "Name" };
            if (ColTypeBox.IsChecked == true) cols.Add("Type");
            if (ColSizeBox.IsChecked == true) cols.Add("Size");
            if (ColPathBox.IsChecked == true) cols.Add("Path");
            if (ColExtBox.IsChecked == true) cols.Add("Extension");
            if (ColAttrBox.IsChecked == true) cols.Add("Attributes");
            if (ColModifiedBox.IsChecked == true) cols.Add("Modified");
            settings.VisibleColumns = cols;

            // Appearance
            settings.Theme = SelectedTag(ThemeBox, "Dark");
            var parsedAccent = ThemeManager.ParseAccentOrDefault(selectedAccentHex);
            settings.AccentColorHex = $"#{parsedAccent.R:X2}{parsedAccent.G:X2}{parsedAccent.B:X2}";
            settings.ListDensity = SelectedTag(DensityBox, "Standard");
            settings.UiFontSize = Math.Round(Math.Clamp(FontSizeSlider.Value, 11.0, 15.0), 1);
            settings.ContextMenus = contextMenuDraft.ToDictionary(pair => pair.Key, pair => pair.Value.ToList());

            // Animations
            settings.EnableAnimations = AnimationsMasterBox.IsChecked == true;
            settings.AnimationSpeed = SelectedTag(AnimationSpeedBox, "Fast");
            settings.AnimateGroups = AnimGroupsBox.IsChecked == true;
            settings.AnimateNavigation = AnimNavigationBox.IsChecked == true;
            settings.AnimateTree = AnimTreeBox.IsChecked == true;
            settings.AnimateWindows = AnimWindowsBox.IsChecked == true;
            settings.AnimateMenusAndPopups = AnimMenusBox.IsChecked == true;
            settings.AnimateMicroInteractions = AnimMicroBox.IsChecked == true;

            // 3D Model Viewer
            settings.ModelShowGrid = ModelGridBox.IsChecked == true;
            settings.ModelShowSkeleton = ModelSkeletonBox.IsChecked == true;
            settings.ModelShowBounds = ModelBoundsBox.IsChecked == true;
            settings.ModelWireframe = ModelWireframeBox.IsChecked == true;
            settings.ModelLightingPreset = SelectedTag(ModelLightingBox, "Studio");
            settings.ModelBackdrop = SelectedTag(ModelBackdropBox, "graphite");
            settings.ModelCameraSensitivity = Math.Round(ModelSensitivitySlider.Value, 2);
            settings.ModelZoomSpeed = Math.Round(ModelZoomSlider.Value, 2);
            settings.ModelInvertY = ModelInvertYBox.IsChecked == true;

            // Texture Viewer & DDS
            settings.TextureDefaultFormat = SelectedTag(TexFormatBox, "Preserve");
            settings.TextureMaxMipLevels = Math.Clamp((int)TexMipsSlider.Value, 1, 12);
            settings.TextureFitPowerOfTwo = TexPotBox.IsChecked == true;
            settings.TextureDefaultExportFormat = SelectedTag(TexExportBox, "PNG");
            settings.TextureZoomStep = Math.Round(TexZoomStepSlider.Value, 2);
            settings.TextureShowCheckerboard = TexCheckerBox.IsChecked == true;

            // Rust Engine
            settings.UseRustEngine = RustMasterBox.IsChecked == true;
            settings.UseRustRpfWrite = RustWriteBox.IsChecked == true;
            settings.UseRustTextureCodec = RustTextureBox.IsChecked == true;
            settings.UseRustMeshProc = RustMeshBox.IsChecked == true;
            settings.UseRustBinarySearch = RustSearchBox.IsChecked == true;
            settings.RustPerformanceProfile = SelectedTag(RustProfileBox, "Balanced");

            // Paths & Tools
            settings.GtaPath = string.IsNullOrWhiteSpace(GtaPathBox.Text) ? null : GtaPathBox.Text.Trim();
            settings.GtaGen9 = GtaGen9Box.IsChecked == true;
            settings.ModsPath = string.IsNullOrWhiteSpace(ModsPathBox.Text) ? null : ModsPathBox.Text.Trim();
            toolPreferences.TextureLabOutput = string.IsNullOrWhiteSpace(TextureLabOutBox.Text) ? null : TextureLabOutBox.Text.Trim();
            try { toolPreferences.Save(); } catch { }

            // Search & Cache & Keys
            settings.SearchAllRoots = SearchAllRootsBox.IsChecked == true;
            settings.BinarySearchReverseDefault = BinSearchReverseBox.IsChecked == true;
            settings.BinarySearchDefaultLimit = binLimit;
            settings.SearchExcludedPaths = excludedPaths.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            settings.CacheLimitMb = limit;
            settings.CacheMaxAgeDays = age;
            settings.EnableDebugConsole = EnableDebugConsoleBox.IsChecked == true;
            AppLog.VerboseLoggingEnabled = settings.EnableDebugConsole;
            settings.KeyBindings = bindings.ToDictionary(row => row.Command, row => row.Gesture, StringComparer.OrdinalIgnoreCase);

            ThemeManager.Apply(settings.Theme, settings.AccentColorHex, settings.ListDensity, settings.UiFontSize);
            CacheManager.Configure(limit, age);
            try { settings.Save(); } catch (Exception ex) { StatusText.Text = "Ошибка сохранения: " + ex.Message; return false; }

            applied?.Invoke();
            DirtyBadge.Visibility = Visibility.Collapsed;
            return true;
        }

        private void Apply_Click(object sender, RoutedEventArgs e)
        {
            if (TryApplyToSettings()) Close();
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        // Paths, Cache & Diagnostics Actions
        private void BrowseGtaPath_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFolderDialog { Title = "Выберите папку GTA V", InitialDirectory = GtaPathBox.Text };
            if (dlg.ShowDialog(this) != true) return;
            GtaPathBox.Text = dlg.FolderName;
            GtaGen9Box.IsChecked = File.Exists(Path.Combine(dlg.FolderName, "GTA5_Enhanced.exe")) &&
                !File.Exists(Path.Combine(dlg.FolderName, "GTA5.exe"));
        }

        private void AutoDetectGta_Click(object sender, RoutedEventArgs e)
        {
            var candidates = new[]
            {
                @"C:\Program Files\Rockstar Games\Grand Theft Auto V",
                @"C:\Program Files (x86)\Steam\steamapps\common\Grand Theft Auto V",
                @"D:\SteamLibrary\steamapps\common\Grand Theft Auto V",
                @"E:\SteamLibrary\steamapps\common\Grand Theft Auto V",
                @"C:\Program Files\Epic Games\GTAV",
                @"C:\Games\Grand Theft Auto V"
            };
            var found = candidates.FirstOrDefault(p =>
                Directory.Exists(p) && (File.Exists(Path.Combine(p, "GTA5.exe")) || File.Exists(Path.Combine(p, "GTA5_Enhanced.exe"))));
            if (found != null)
            {
                GtaPathBox.Text = found;
                GtaGen9Box.IsChecked = File.Exists(Path.Combine(found, "GTA5_Enhanced.exe")) && !File.Exists(Path.Combine(found, "GTA5.exe"));
                StatusText.Text = "Найдена папка GTA V: " + found;
            }
            else
            {
                StatusText.Text = "GTA V не найдена в стандартных каталогах — выберите вручную";
            }
        }

        private void BrowseModsPath_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFolderDialog { Title = "Выберите папку mods", InitialDirectory = ModsPathBox.Text };
            if (dlg.ShowDialog(this) == true) ModsPathBox.Text = dlg.FolderName;
        }

        private void BrowseTextureLabOut_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFolderDialog { Title = "Папка вывода Texture Lab", InitialDirectory = TextureLabOutBox.Text };
            if (dlg.ShowDialog(this) == true) TextureLabOutBox.Text = dlg.FolderName;
        }

        private void AddExclude_Click(object sender, RoutedEventArgs e)
        {
            var val = NewExcludeBox.Text?.Trim();
            if (string.IsNullOrWhiteSpace(val)) return;
            if (!excludedPaths.Contains(val, StringComparer.OrdinalIgnoreCase))
            {
                excludedPaths.Add(val);
                RefreshExcludesList();
                MarkDirty();
            }
            NewExcludeBox.Text = string.Empty;
        }

        private void RemoveExclude_Click(object sender, RoutedEventArgs e)
        {
            if (ExcludesList.SelectedItem is string item)
            {
                excludedPaths.Remove(item);
                RefreshExcludesList();
                MarkDirty();
            }
        }

        private void RefreshExcludesList()
        {
            ExcludesList.ItemsSource = null;
            ExcludesList.ItemsSource = excludedPaths.ToList();
        }

        private void ClearSearchHistory_Click(object sender, RoutedEventArgs e)
        {
            settings.SearchHistory?.Clear();
            settings.Save();
            StatusText.Text = "История поисковых запросов очищена";
        }

        private async void ClearCache_Click(object sender, RoutedEventArgs e)
        {
            CacheManager.Configure(settings.CacheLimitMb, settings.CacheMaxAgeDays);
            CacheStatusText.Text = "Очистка кэша…";
            await CacheManager.CleanupAsync();
            CacheStatusText.Text = "Кэш очищен: " + CacheManager.Root;
            await ComputeCacheSizeAsync();
        }

        private void OpenCacheFolder_Click(object sender, RoutedEventArgs e)
        {
            Directory.CreateDirectory(CacheManager.Root);
            Process.Start(new ProcessStartInfo { FileName = CacheManager.Root, UseShellExecute = true });
        }

        private void OpenSettingsFolder_Click(object sender, RoutedEventArgs e)
        {
            Directory.CreateDirectory(ExplorerSettings.SettingsFolderPath);
            Process.Start(new ProcessStartInfo { FileName = ExplorerSettings.SettingsFolderPath, UseShellExecute = true });
        }

        private void OpenLogFile_Click(object sender, RoutedEventArgs e)
        {
            var logPath = AppLog.Path;
            if (File.Exists(logPath)) Process.Start(new ProcessStartInfo { FileName = logPath, UseShellExecute = true });
            else StatusText.Text = "Файл лога ошибок ещё не создан (ошибок нет)";
        }

        private void ExportSettings_Click(object sender, RoutedEventArgs e)
        {
            if (!TryApplyToSettings()) return;
            var dlg = new SaveFileDialog { Filter = "JSON Settings|*.json", FileName = "rpf-explorer-settings.json" };
            if (dlg.ShowDialog(this) != true) return;
            File.Copy(ExplorerSettings.SettingsFilePath, dlg.FileName, true);
            StatusText.Text = "Настройки экспортированы: " + Path.GetFileName(dlg.FileName);
        }

        private void ImportSettings_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog { Filter = "JSON Settings|*.json" };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                var imported = JsonSerializer.Deserialize<ExplorerSettings>(File.ReadAllText(dlg.FileName),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (imported == null) throw new InvalidDataException("Пустой файл настроек.");
                var json = JsonSerializer.Serialize(imported, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(ExplorerSettings.SettingsFilePath, json);
                var propCopy = typeof(ExplorerSettings).GetProperties().Where(p => p.CanRead && p.CanWrite);
                foreach (var p in propCopy) p.SetValue(settings, p.GetValue(imported));
                settings.EnsurePresetsPopulated();
                LoadValues();
                TryApplyToSettings();
                StatusText.Text = "Профиль импортирован и применён";
            }
            catch (Exception ex) { StatusText.Text = "Ошибка импорта: " + ex.Message; }
        }

        private void RefreshDiagnostics()
        {
            var nativeAvail = RpfNativeBridge.IsAvailable;
            DiagRustText.Text = nativeAvail ? (RustMasterBox.IsChecked == true ? "Активен" : "Отключён") : "Не найден";
            DiagRustText.Foreground = (Brush)FindResource(nativeAvail && RustMasterBox.IsChecked == true ? "AccentHover" : "Muted");
            var cores = Environment.ProcessorCount;
            var cap = Math.Clamp(cores / 2, 2, 4);
            DiagCpuText.Text = $"{cores} ядер · ≤ {cap}";
            using var proc = Process.GetCurrentProcess();
            DiagRamText.Text = $"{proc.WorkingSet64 / (1024.0 * 1024.0):F1} МБ";

            var hasCli = File.Exists(ConverterExecutable.Cli);
            var hasConv = File.Exists(ConverterExecutable.Modern);
            DiagToolsText.Text = $"{(hasCli ? "CLI ✓" : "CLI ✕")} · {(hasConv ? "Conv ✓" : "Conv ✕")}";

            var hasGta = !string.IsNullOrWhiteSpace(GtaPathBox.Text) && Directory.Exists(GtaPathBox.Text);
            DiagGtaText.Text = hasGta ? (GtaGen9Box.IsChecked == true ? "Gen9 ✓" : "Legacy ✓") : "Не задана";
        }

        private async Task ComputeCacheSizeAsync()
        {
            var bytes = await Task.Run(() =>
            {
                try
                {
                    if (!Directory.Exists(CacheManager.Root)) return 0L;
                    return Directory.EnumerateFiles(CacheManager.Root, "*", SearchOption.AllDirectories)
                        .Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });
                }
                catch { return 0L; }
            });
            DiagCacheText.Text = bytes >= 1024 * 1024
                ? $"{bytes / (1024.0 * 1024.0):F1} МБ"
                : $"{bytes / 1024.0:F0} КБ";
        }

        // Key Bindings
        private void BindingsFilterBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (isInitializing) return;
            FilterKeyBindingsView();
        }

        private void BindingsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            CaptureButton.IsEnabled = BindingsList.SelectedItem is BindingRow;
            if (BindingsList.SelectedItem is BindingRow row)
                BindingStatusText.Text = "Выбрано: " + row.DisplayName + " · нажмите «Назначить клавишу»";
            else
                BindingStatusText.Text = string.Empty;
        }

        private void Capture_Click(object sender, RoutedEventArgs e)
        {
            if (!(BindingsList.SelectedItem is BindingRow row)) return;
            capture = true;
            CaptureButton.Content = "Нажмите сочетание…";
            BindingStatusText.Text = "Ожидание клавиши для «" + row.DisplayName + "» (Esc отменяет)";
            Keyboard.Focus(CaptureButton);
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (!capture) return;
            e.Handled = true;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.Escape)
            {
                capture = false;
                CaptureButton.Content = "Назначить клавишу";
                BindingsList_SelectionChanged(null, null);
                return;
            }
            if (key == Key.LeftCtrl || key == Key.RightCtrl || key == Key.LeftAlt || key == Key.RightAlt ||
                key == Key.LeftShift || key == Key.RightShift || key == Key.LWin || key == Key.RWin)
                return;
            var gesture = ExplorerKeyBindings.Format(key, Keyboard.Modifiers);
            if (!ExplorerKeyBindings.TryParse(gesture, out _)) { BindingStatusText.Text = "Сочетание не поддерживается"; return; }
            if (BindingsList.SelectedItem is BindingRow row) row.Gesture = gesture;
            capture = false;
            CaptureButton.Content = "Назначить клавишу";
            BindingStatusText.Text = "Новое сочетание: " + gesture + " · нажмите «Применить»";
            BindingsList.Items.Refresh();
            MarkDirty();
        }

        private void ResetBindings_Click(object sender, RoutedEventArgs e)
        {
            var defaults = ExplorerKeyBindings.GetDefaults();
            foreach (var row in bindings)
            {
                if (defaults.TryGetValue(row.Command, out var value)) row.Gesture = value;
            }
            BindingsList?.Items.Refresh();
            if (BindingStatusText != null) BindingStatusText.Text = "Стандартные сочетания восстановлены";
            MarkDirty();
        }

        private sealed class NavCategory
        {
            public NavCategory(string key, string title, string subtitle, string iconGeometry, StackPanel panel)
            {
                Key = key; Title = title; Subtitle = subtitle; IconGeometry = iconGeometry; Panel = panel;
            }
            public string Key { get; }
            public string Title { get; }
            public string Subtitle { get; }
            public string IconGeometry { get; }
            public StackPanel Panel { get; }
        }

        private sealed class PresetListItem
        {
            public PresetListItem(SettingsPreset preset)
            {
                Preset = preset;
                AccentBrush = new SolidColorBrush(ThemeManager.ParseAccentOrDefault(preset.AccentColorHex));
            }
            public SettingsPreset Preset { get; }
            public string Name => Preset.Name;
            public string Description => Preset.Description;
            public Brush AccentBrush { get; }
        }

        private sealed class SearchableSetting
        {
            public SearchableSetting(string categoryKey, string categoryTitle, string title, string description)
            {
                CategoryKey = categoryKey; CategoryTitle = categoryTitle; Title = title; Description = description;
            }
            public string CategoryKey { get; }
            public string CategoryTitle { get; }
            public string Title { get; }
            public string Description { get; }
        }

        private sealed class BindingRow
        {
            public BindingRow(string command, string displayName, string gesture)
            {
                Command = command; DisplayName = displayName; Gesture = gesture;
            }
            public string Command { get; }
            public string DisplayName { get; }
            public string Gesture { get; set; }
        }
    }
}
