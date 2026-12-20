using static CodeWalker.RpfExplorer.WpfPrototype.StudioSourceMenu;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using static CodeWalker.RpfExplorer.WpfPrototype.StudioKind;

namespace CodeWalker.RpfExplorer.WpfPrototype;

public partial class FilesStudioWindow : Window
{
    private sealed record Category(StudioKind Id, string Title, string Icon, string Badge, string Group = null);
    private static readonly Category[] Navigation =
    [
        new(All,"Все файлы","\uECA5",""),
        new(Favorites,"Избранное","M4,2H16V18L10,14 4,18Z",""),
        new(Vehicle,"Транспорт","\uE804","Транспорт","МОДЕЛИ"),
        new(Weapon,"Оружие","M2,10A8,8 0 1 1 18,10A8,8 0 1 1 2,10Z M0,10H6 M14,10H20 M10,0V6 M10,14V20","Оружие"),
        new(Ped,"Персонажи","\uE716","Персонаж"),
        new(Animation,"Анимации","\uE714","Анимация"),
        new(Prop,"Предметы","\uF158","Предмет"),
        new(Bag,"Сумки и парашюты","M3,18V9C3,0 17,0 17,9V18H3Z M7,4V2H13V4 M6,18V11H14V18 M6,14H14 M7,8H13","Сумка / парашют","ГАРДЕРОБ"),
        new(StudioKind.Top,"Верх","M6,2Q10,7 14,2L20,5 18,10 15,9 15,18 5,18 5,9 2,10 0,5Z","Верх"),
        new(Under,"Поддёвки","M5,2H8Q10,10 12,2H15Q14,7 17,9V18H3V9Q6,7 5,2Z","Поддёвка"),
        new(Pants,"Низ","M3,2H17L18,18H11L10,9 9,18H2Z M3,5H17 M10,5V7","Низ"),
        new(Shoes,"Обувь","M2,6H6L10,10 17,12Q19,12 19,16H2Z M2,13H14 M9,9L7,11 M12,11L11,12","Обувь"),
        new(Hat,"Головные уборы","M2,13Q2,3 10,3Q18,3 18,13H2Z M1,13H19Q18,17 14,16L8,15 1,16Z M10,3Q6,6 7,13","Головной убор"),
        new(Mask,"Маски","M2,4Q10,1 18,4L17,13 13,18 7,18 3,13Z M5,8L8,9 M12,9L15,8 M8,14H12","Маска"),
        new(Glasses,"Очки","M1,6H8L9,11Q8,16 3,14Q1,13 1,6Z M19,6H12L11,11Q12,16 17,14Q19,13 19,6Z M8,8Q10,6 12,8","Очки"),
        new(Accessory,"Аксессуары","\uE917","Аксессуар"),
        new(Vest,"Бронежилеты","M5,2H8L10,5 12,2H15L16,7 18,9 16,18H4L2,9 4,7Z M6,10H14 M6,13H14 M6,16H14","Бронежилет"),
        new(Hair,"Причёски","\uE8C6","Волосы"),
        new(Torso,"Торсы","M6,1L3,3 1,7 5,8 6,17H14L15,8 19,7 17,3 14,1Q10,6 6,1Z","Торс"),
        new(Head,"Головы","\uE899","Голова"),
        new(Decal,"Нашивки","\uE8EC","Нашивка"),
        new(PedPart,"Части персонажей","\uE7EE","Часть PED"),
        new(Tuning,"Тюнинг","\uE90F","Тюнинг","РЕСУРСЫ"),
        new(Attachment,"Обвесы оружия","M2,7V4H6 M14,4H18V7 M18,13V16H14 M6,16H2V13 M7,10A3,3 0 1 1 13,10A3,3 0 1 1 7,10Z","Обвес"),
        new(Texture,"Текстуры","\uEB9F","Текстура"),
        new(HighDetail,"HD-модели","\uE8B9","HD"),
        new(PedFragment,"Фрагменты PED","\uE7EE","Фрагмент PED"),
        new(Map,"Карты","\uE707","Карта","МИР"),
        new(Archetype,"Архетипы","\uECA5","Архетипы"),
        new(Collision,"Коллизии","\uE7EF","Коллизии"),
        new(NavMesh,"Навигация","\uE774","Навигация"),
        new(Roads,"Дорожные узлы","\uE81D","Узлы"),
        new(Recording,"Записи движения","\uE81C","Запись движения"),
        new(Manifest,"Манифесты","\uE8FD","Манифест"),
        new(Particles,"Эффекты","\uE945","Эффекты","ГРАФИКА И ЗВУК"),
        new(Shader,"Шейдеры","\uE790","Шейдер"),
        new(Cutscene,"Кат-сцены","\uE714","Кат-сцена"),
        new(Sound,"Звуки","\uE767","Звук"),
        new(AudioData,"Аудиоданные","\uE9D9","Аудиоданные"),
        new(Video,"Видео","\uE714","Видео"),
        new(Interface,"Интерфейс","\uE7F4","Интерфейс"),
        new(Images,"Изображения","\uEB9F","Изображение"),
        new(StudioKind.Localization,"Локализация","\uE774","Локализация","ДАННЫЕ"),
        new(Script,"Скрипты","\uE943","Скрипт"),
        new(Metadata,"Метаданные","\uE8FD","Метаданные"),
        new(Config,"Текст и настройки","\uE8A5","Данные"),
        new(Archive,"Архивы RPF","\uE7B8","Архив RPF"),
        new(Other,"Прочее","\uE7C3","Прочее")
    ];
    private readonly ExplorerSettings settings;
    private readonly Func<StudioFile,Task> openViewer;
    private readonly StudioPreview loader;
    private CancellationTokenSource worldLifetime;
    private TaskCompletionSource<List<StudioAsset>> catalogReady;
    private Task<StudioWorldIndex> worldIndex;
    private Task<VehicleTextureIndex> vehicleIndex;
    private bool rebuildWorld;
    private NativeModelRenderer thumbnails;
    private readonly SemaphoreSlim pending = new(1);
    private readonly Dictionary<(StudioAsset, int), (BitmapSource Image, string[] Choices)> cache = new();
    private readonly Dictionary<int, StudioCard> visible = new();
    private readonly DispatcherTimer debounce = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly HashSet<string> favorites = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string savedPath = Path.Combine(ExplorerSettings.SettingsFolderPath, "files-studio.json");
    private sealed record Preferences(string Root, string[] Favorites, string[] Sources = null);
    private readonly List<string> recentSources = [];
    private CancellationTokenSource scan;
    private List<StudioCatalog.Source> manifest;
    private bool indexedGen9;
    private StudioKind category;
    private const string BaseGame = "basegame · GTA V";
    private string root, pack, gender, extension;
    private bool PackMatches(string name) => pack == null || (pack == BaseGame
        ? StudioCatalog.BaseArchive(name) : pack.Equals(name, StringComparison.OrdinalIgnoreCase));
    private string warnings;
    private bool withTextures, closed, scanning;
    private int density = 1;
    private List<StudioAsset> entries = [], filtered = [];
    private Dictionary<string,int> counts = new();
    private readonly int[] categoryCounts = new int[Navigation.Length];

    internal FilesStudioWindow(string initial, ExplorerSettings settings, Func<StudioFile,Task> openViewer)
    {
        InitializeComponent();
        this.settings = settings;
        this.openViewer = openViewer;
        loader = new(settings);

        Width = Math.Min(Width, SystemParameters.WorkArea.Width * .96);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height * .95);
        if (Width < 1130) PackWidth.Width = new GridLength(182);

        Preferences saved = null;
        try
        {
            if (File.Exists(savedPath)) saved = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(savedPath));
            if (saved?.Sources != null) RememberSources(saved.Sources);
            if (saved?.Root != null) RememberSources([saved.Root]);
            if (saved?.Favorites != null) favorites.UnionWith(saved.Favorites);
        }
        catch (Exception ex) { AppLog.Write("[Studio] " + ex.Message); }
        root = new[] { initial, saved?.Root, settings.GtaPath, DefaultDlc }.FirstOrDefault(IsSource);
        debounce.Tick += (_, _) => { debounce.Stop(); Apply(); };
        SourceInitialized += (_, _) => { if (root != null) LoadRoot(root); else Apply(); };
        Closed += (_, _) =>
        {
            closed = true;
            worldLifetime?.Cancel();
            worldLifetime?.Dispose();
            debounce.Stop();
            scan?.Cancel();
            scan?.Dispose();
            ClearCards();
            StopDetail();
            thumbnails?.Dispose();
        };
    }

    private string DefaultDlc => Dlc(settings);

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(ExplorerSettings.SettingsFolderPath);
            File.WriteAllText(savedPath, JsonSerializer.Serialize(new Preferences(root, favorites.ToArray(), recentSources.ToArray())));
        }
        catch (Exception ex) { Status.Text = "Не удалось сохранить избранное · " + ex.Message; }
    }

    private async void LoadRoot(string path, bool rebuild = false)
    {
        if (closed || !IsSource(path)) { Status.Text = "Выберите папку или RPF"; return; }
        path = NormalizeSource(path);
        bool refresh = SamePath(path, root);
        scan?.Cancel();
        scan?.Dispose();
        scan = new();
        var token = scan.Token;
        root = path;
        RememberSources([root]);
        Save();
        SourceTitle.Text = Label(root, settings);
        SourcePicker.ToolTip = "Переключить источник  ·  " + root;
        string current = root;
        SourceName.Text = root;
        LocationIcon.Source = ExplorerIconCache.Get(Directory.Exists(root) ? "folder" : "rpf");
        SourceName.ToolTip = root;
        scanning = true;
        bool gen9 = settings.GtaGen9;
        var previous = manifest;
        if (refresh && !rebuild && worldIndex == null && vehicleIndex == null && previous != null && gen9 == indexedGen9)
        {
            try
            {
                bool unchanged = await Task.Run(() => StudioCatalog.Sources(current, token).SequenceEqual(previous), token);
                token.ThrowIfCancellationRequested();
                if (unchanged)
                {
                    scanning = false;
                    Status.Text = $"Индекс актуален  ·  {filtered.Count:N0} из {entries.Count:N0} файлов   ·   {root}";
                    return;
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { AppLog.Write("[Studio] " + ex.Message); }
        }
        if (token.IsCancellationRequested) return;
        worldLifetime?.Cancel();
        worldLifetime?.Dispose();
        worldLifetime = new();
        catalogReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        worldIndex = null;
        vehicleIndex = null;
        rebuildWorld = rebuild;
        manifest = null;
        var sources = new List<StudioCatalog.Source>();
        entries = [];
        ClearCards();
        if (!refresh)
        {
            pack = extension = gender = null;
            withTextures = false;
            Query.Clear();
            debounce.Stop();
            PackSearch.Clear();
            IndexReport.IsOpen = false;
        }
        warnings = null;
        ResetReport();
        Apply();
        Status.Text = "Поиск файлов…";
        var errors = new List<string>();
        var progress = new Progress<StudioCatalog.Batch>(batch =>
        {
            if (token.IsCancellationRequested || !scanning) return;
            entries.AddRange(batch.Added);
            AddToReport(batch.Added);
            Status.Text = $"Индексация  ·  {entries.Count:N0} файлов  ·  {batch.Completed} источников  ·  из кэша {batch.Cached}";
            Apply(maintainScroll: true, added: batch.Added);
        });
        try
        {
            var result = await Task.Run(() => StudioCatalog.Scan(current, settings.GtaPath, gen9, progress, sources, errors, token, rebuild), token);
            token.ThrowIfCancellationRequested();
            if (errors.Count == 0) { manifest = sources; indexedGen9 = gen9; }
            // Keep the user's place if they already started browsing the partial list.
            if (Scroller.VerticalOffset > 0 && Sort.SelectedIndex == 0)
            {
                var seen = entries.ToHashSet();
                entries.AddRange(result.Where(a => !seen.Contains(a)));
            }
            else entries = result;
            if (pack != null && !entries.Any(a => PackMatches(a.File.Pack))) pack = null;
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { errors.Add(ex.Message); }
        if (token.IsCancellationRequested) return;
        scanning = false;
        catalogReady.TrySetResult(entries);
        warnings = errors.Count == 0 ? null : $"Ошибок индексации — {errors.Count}  ·  {errors[0]}";
        ResetReport();
        AddToReport(entries);
        // Fitting can already be playing while the rest of the catalog streams in.
        if (Actions.Visibility == Visibility.Visible && preview?.Skeleton != null && builtIn != null)
            PopulateSets(ActionSet.SelectedIndex, sets.ElementAtOrDefault(ActionSet.SelectedIndex - 2));
        if (category != Favorites && !present.Contains(category)) category = All;
        ReportIssues.Text = string.Join("\n", errors.Take(12));
        ReportIssues.Visibility = errors.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        Status.ToolTip = errors.Count == 0 ? root : string.Join("\n", errors.Take(12));
        Apply(maintainScroll: true);
    }

    private void ChooseSource(object sender, RoutedEventArgs e) => ChooseFolders();

    private void Minimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void CloseWindow(object sender, RoutedEventArgs e) => Close();

    private void Refresh(object sender, RoutedEventArgs e) => LoadRoot(root, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
    private void SourceDropped(object sender, DragEventArgs e)
    {
        if (detail == null && e.Data.GetData(DataFormats.FileDrop) is string[] files) OpenSources(files);
    }

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        if (IndexReport.IsOpen)
        {
            if (e.Key == Key.Escape) { IndexReport.IsOpen = false; e.Handled = true; }
            return;
        }
        if (detail != null)
        {
            if (e.Key == Key.Escape && Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true }) return;
            if (e.Key == Key.Escape && SetQuery.IsKeyboardFocused && SetQuery.Text.Length > 0) SetQuery.Clear();
            else if (e.Key == Key.Escape) ClosePreview(sender, e);
            else if (e.Key is Key.F or Key.B && Keyboard.Modifiers == ModifierKeys.None &&
                     Keyboard.FocusedElement is not System.Windows.Controls.Primitives.TextBoxBase
                     and not ComboBox { IsDropDownOpen: true } && Wire.IsVisible)
            {
                if (!e.IsRepeat && e.Key == Key.F) WireClick(sender, e);
                if (!e.IsRepeat && e.Key == Key.B && BonesButton.IsVisible) BonesClick(sender, e);
            }
            else if (e.Key == Key.Space && Playback.IsVisible && Keyboard.FocusedElement is not TextBox) PlayClick(sender, e);
            else return;
        }
        else if (e.Key == Key.F5) Refresh(sender, e);
        else if (e.Key == Key.Escape)
        {
            if (PackSearch.IsKeyboardFocused) PackSearch.Clear();
            else Query.Clear();
        }
        else if ((e.Key == Key.F && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) || (e.Key == Key.OemQuestion && Keyboard.FocusedElement is not TextBox))
        { Query.Focus(); Query.SelectAll(); }
        else return;
        e.Handled = true;
    }

    private void FilterClick(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = Filter, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        menu.Items.Add(Item("Мужские", () => { gender = gender == "М" ? null : "М"; Apply(); }, gender == "М"));
        menu.Items.Add(Item("Женские", () => { gender = gender == "Ж" ? null : "Ж"; Apply(); }, gender == "Ж"));
        menu.Items.Add(Item("Только с внешним YTD", () => { withTextures = !withTextures; Apply(); }, withTextures));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Все форматы и статистика…", ShowReport));
        if (extension != null) menu.Items.Add(Item("Снять фильтр  ·  " + ExtensionName(extension), () => { extension = null; Apply(); }));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Сбросить фильтры", () =>
        {
            extension = gender = pack = null;
            withTextures = false;
            Query.Clear();
            PackSearch.Clear();
            Apply();
        }));
        menu.IsOpen = true;
    }

    private void SearchChanged(object sender, TextChangedEventArgs e) { debounce.Stop(); debounce.Start(); }
    private void SortChanged(object sender, SelectionChangedEventArgs e) { if (IsLoaded) Apply(); }
    private void PackSearchChanged(object sender, TextChangedEventArgs e) { if (IsLoaded) ShowPacks(); }
    private void ResizeCards(object sender, RoutedEventArgs e) { density = (density + 1) % 3; LayoutCards(); }
    private void TogglePacks(object sender, RoutedEventArgs e) => PackWidth.Width = new(PackWidth.ActualWidth > 0 ? 0 : 219);

    private bool Saved(StudioAsset asset) => favorites.Count > 0 && favorites.Contains(asset.File.FullPath);
    private void Favorite(StudioAsset asset)
    {
        if (!favorites.Add(asset.File.FullPath)) favorites.Remove(asset.File.FullPath);
        Save();
        if (detail != null) SetFavoriteText();
        Apply(maintainScroll: true);
    }

    private void Apply(bool maintainScroll = false, List<StudioAsset> added = null)
    {
        if (closed) return;
        var terms = Query.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // Keep the existing results and counters during streaming. A changed filter
        // or an explicit sort must be evaluated against the whole catalog.
        bool append = added != null && Sort.SelectedIndex == 0 && !debounce.IsEnabled;
        if (!append)
        {
            counts = new(StringComparer.OrdinalIgnoreCase);
            Array.Clear(categoryCounts);
        }
        var matches = append ? filtered : new List<StudioAsset>(category == All && pack == null && terms.Length == 0 ? entries.Count : 0);
        foreach (var a in append ? added : entries)
        {
            if (gender != null && gender != a.Gender || extension != null && !a.File.HasExtension(extension)
                || withTextures && a.Variants.Length == 0) continue;
            bool match = true;
            foreach (var term in terms)
                if (!(a.Kind == Bag && term.StartsWith("рюкзак", StringComparison.OrdinalIgnoreCase))
                    && !a.Title.Contains(term, StringComparison.OrdinalIgnoreCase) && !a.File.FullPath.Contains(term, StringComparison.OrdinalIgnoreCase)
                    && !Navigation[(int)a.Kind].Title.Contains(term, StringComparison.OrdinalIgnoreCase)) { match = false; break; }
            if (!match) continue;
            bool favorite = Saved(a);
            bool categoryMatch = category == All || a.Kind == category || (category == Favorites && favorite);
            if (categoryMatch) counts[a.File.Pack] = counts.GetValueOrDefault(a.File.Pack) + 1;
            if (!PackMatches(a.File.Pack)) continue;
            categoryCounts[(int)All]++;
            categoryCounts[(int)a.Kind]++;
            if (favorite) categoryCounts[(int)Favorites]++;
            if (categoryMatch) matches.Add(a);
        }

        filtered = Sort.SelectedIndex switch
        {
            1 => matches.OrderBy(a => a.Title).ToList(),
            2 => matches.OrderByDescending(a => a.Title).ToList(),
            3 => matches.OrderByDescending(a => a.File.Size).ToList(),
            4 => matches.OrderByDescending(a => a.Variants.Length).ToList(),
            _ => matches
        };
        Heading.Text = Navigation[(int)category].Title;
        Heading.ToolTip = Heading.Text;
        Total.Text = filtered.Count.ToString("N0");
        Filter.Content = extension != null ? ExtensionName(extension) + " •" :
            gender == null && !withTextures ? "Фильтры" : "Фильтры •";
        Categories.Children.Clear();
        string group = null;
        foreach (var item in Navigation)
        {
            group = item.Group ?? group;
            if (item.Id != All && item.Id != Favorites && item.Id != category && !present.Contains(item.Id)) continue;
            if (group != null)
            {
                Categories.Children.Add(new TextBlock { Text = group, Style = (Style)FindResource("FluentSectionLabel"),
                    Margin = new(9,12,0,5) });
                group = null;
            }
            Categories.Children.Add(Row(item.Title, item.Icon, categoryCounts[(int)item.Id], category == item.Id, () => { category = item.Id; Apply(); }));
        }
        ShowPacks();
        Empty.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = scanning ? "Индексируем файлы…" : root == null ? "Перетащите папку или архив RPF" :
            entries.Count == 0 ? "Нет файлов" : "Нет совпадений. Проверьте категорию, пак и фильтры.";
        if (!scanning) Status.Text = warnings ?? $"{pack ?? "Все паки и архивы"}   ·   {filtered.Count:N0} из {entries.Count:N0} файлов   ·   {root}";
        if (!maintainScroll) Scroller.ScrollToTop();
        if (!append) foreach (var card in visible.Values) card.Favorite(Saved(card.Asset));
        LayoutCards();
    }

    private static Button Row(string text, string symbol, int count, bool active, Action click)
    {
        string foreground = active ? "SelectionForeground" : "TextSecondary";
        var row = new DockPanel();
        var number = new TextBlock { Text = count.ToString("N0"), FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center, Margin = new(5,0,0,0) };
        number.SetResourceReference(TextBlock.ForegroundProperty, active ? "GroupHeaderText" : "Muted");
        DockPanel.SetDock(number, Dock.Right);
        row.Children.Add(number);
        row.Children.Add(RowIcon(symbol, active ? "GroupHeaderText" : "Muted"));
        var name = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center };
        name.SetResourceReference(TextBlock.ForegroundProperty, foreground);
        name.SetResourceReference(TextBlock.FontSizeProperty, "ExplorerRowFontSize");
        row.Children.Add(name);
        var button = new Button { Content = row, ToolTip = text, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new(7,0,7,0), BorderThickness = new(1), Background = Brushes.Transparent, BorderBrush = Brushes.Transparent };
        button.SetResourceReference(HeightProperty, "ExplorerRowHeight");
        if (active)
        {
            button.SetResourceReference(BackgroundProperty, "AccentSelection");
            button.SetResourceReference(BorderBrushProperty, "AccentSelectionBorder");
        }
        button.Click += (_, _) => click();
        return button;
    }

    private static FrameworkElement RowIcon(string symbol, string foreground)
    {
        if (symbol == "\uE8B7")
            return new Image { Source = ExplorerIconCache.Get("folder"), Width = 16, Height = 16, Margin = new(0,0,6,0) };
        if (symbol.StartsWith("M", StringComparison.Ordinal))
        {
            var path = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(symbol), StrokeThickness = 1.2, Stretch = Stretch.Uniform,
                Width = 14, Height = 14, Margin = new(0,0,8,0), StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            };
            path.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, foreground);
            return path;
        }
        var glyph = new TextBlock { Text = symbol, FontFamily = new("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 14, Width = 22, VerticalAlignment = VerticalAlignment.Center };
        glyph.SetResourceReference(TextBlock.ForegroundProperty, foreground);
        return glyph;
    }

    private sealed record PackRow(string Name, int Count = 0, ImageSource Icon = null)
    {
        public bool IsHeader => Icon == null;
    }

    private void SelectPack(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: PackRow row })
        {
            pack = row.Name;
            Apply();
        }
    }

    private void ShowPacks()
    {
        AllPacks.Children.Clear();
        var rows = new List<PackRow>();
        bool rootFiles = counts.TryGetValue(StudioCatalog.RootFiles, out int looseCount);
        PackCount.Text = (counts.Count - (rootFiles ? 1 : 0)).ToString("N0");
        AllPacks.Children.Add(Row("Все паки и архивы", "\uE8B7", counts.Values.Sum(), pack == null, () => { pack = null; Apply(); }));
        string search = PackSearch.Text.Trim();
        int baseCount = counts.Where(p => StudioCatalog.BaseArchive(p.Key)).Sum(p => p.Value);
        if (pack != null) AllPacks.Children.Add(Row(pack, "\uE711", pack == BaseGame ? baseCount : counts.GetValueOrDefault(pack),
            true, () => { pack = null; Apply(); }));
        if (pack != BaseGame && baseCount > 0 && BaseGame.Contains(search, StringComparison.OrdinalIgnoreCase))
            AllPacks.Children.Add(Row(BaseGame, "\uE8B7", baseCount, false, () => { pack = BaseGame; Apply(); }));
        // Keep individual x64 archives accessible below the chronological pack list.
        static int Section(string name) => StudioCatalog.BaseArchive(name) ? 1 :
            name.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) ? 2 : 0;
        if (rootFiles && pack != StudioCatalog.RootFiles && StudioCatalog.RootFiles.Contains(search, StringComparison.OrdinalIgnoreCase))
            AllPacks.Children.Add(Row(StudioCatalog.RootFiles, "\uE8A5", looseCount, false, () => { pack = StudioCatalog.RootFiles; Apply(); }));
        var groups = counts.Where(p => p.Key != StudioCatalog.RootFiles && !p.Key.Equals(pack, StringComparison.OrdinalIgnoreCase) &&
            p.Key.Contains(search, StringComparison.OrdinalIgnoreCase)).GroupBy(p => Section(p.Key)).OrderBy(g => g.Key);
        foreach (var group in groups)
        {
            string label = group.Key switch { 0 => "DLC-ПАКИ И ПАПКИ", 1 => "АРХИВЫ БАЗОВОЙ ИГРЫ", _ => "АРХИВЫ RPF" };
            rows.Add(new(label));
            var icon = ExplorerIconCache.Get(group.Key == 0 ? "folder" : "rpf");
            foreach (var (name, count) in group.OrderBy(p => StudioCatalog.ReleaseOrder(p.Key)).ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
                rows.Add(new(name, count, icon));
        }
        PackRows.ItemsSource = rows;
    }

    private void CatalogResized(object sender, SizeChangedEventArgs e)
    {
        bool narrow = e.NewSize.Width < 660;
        Heading.FontSize = narrow ? 12 : 13;
        Sort.Width = narrow ? 105 : 140;
        Tools.LayoutTransform = narrow ? new ScaleTransform(.9, .9) : Transform.Identity;
    }

    private void ScrollChanged(object sender, ScrollChangedEventArgs e) { if (IsLoaded) LayoutCards(); }

    private void ClearCards()
    {
        foreach (var card in visible.Values) card.Cancel();
        visible.Clear();
        Cards.Children.Clear();
        cache.Clear();
    }

    // Only keep the visible rows and one row of lookahead alive.
    private void LayoutCards()
    {
        if (closed || Scroller.ViewportWidth < 1) return;
        int columns = Math.Max(1, (int)Scroller.ViewportWidth / (density switch { 0 => 232, 1 => 276, _ => 365 }));
        double width = Scroller.ViewportWidth / columns;
        double height = Math.Round(Math.Clamp(width * .55, 144, 233)) + 112;
        Cards.Height = Math.Ceiling((double)filtered.Count / columns) * height;
        int first = Math.Max(0, (int)(Scroller.VerticalOffset / height) * columns);
        int last = Math.Min(filtered.Count, ((int)Math.Ceiling((Scroller.VerticalOffset + Scroller.ViewportHeight) / height) + 1) * columns);
        foreach (var i in visible.Keys.Where(i => i < first || i >= last || visible[i].Asset != filtered[i]).ToArray())
        {
            visible[i].Cancel();
            Cards.Children.Remove(visible[i]);
            visible.Remove(i);
        }
        for (int i = first; i < last; i++)
        {
            if (!visible.TryGetValue(i, out var card))
            {
                var asset = filtered[i];
                card = new StudioCard(asset, Navigation[(int)asset.Kind].Badge, Navigation[(int)asset.Kind].Icon, Saved(asset), ShowDetail, Favorite, LoadCard);
                visible.Add(i, card);
                Cards.Children.Add(card);
                LoadCard(card);
            }
            card.Width = width - 8;
            card.Height = height - 8;
            Canvas.SetLeft(card, (i % columns) * width);
            Canvas.SetTop(card, (i / columns) * height);
        }
    }

    private async Task<VehicleTextureIndex> BuildVehicleIndex(string path, CancellationToken lifetime)
    {
        var complete = await catalogReady.Task.WaitAsync(lifetime);
        return await Task.Run(() => VehicleTextureLibrary.Build(settings, path, complete, lifetime), lifetime);
    }

    private async Task<StudioWorldIndex> BuildWorldIndex(string path, CancellationToken lifetime)
    {
        var complete = await catalogReady.Task.WaitAsync(lifetime);
        var rebuild = rebuildWorld;
        return await Task.Run(() => new StudioWorldIndex(loader, complete, path, settings, rebuild, lifetime), lifetime);
    }

    private async Task<StudioPreview.Preview> PreviewAsync(StudioAsset asset, int index, int actor, bool thumbnail, CancellationToken token)
    {
        if (asset.File.HasExtension(".yft") && asset.Kind is Vehicle or HighDetail or Tuning or Other)
        {
            var library = await (vehicleIndex ??= BuildVehicleIndex(root, worldLifetime.Token)).WaitAsync(token);
            return await Task.Run(() => loader.Load(asset, index, actor, thumbnail, token, library), token);
        }
        if (!asset.IsWorld) return await Task.Run(() => loader.Load(asset, index, actor, thumbnail, token), token);
        var world = await (worldIndex ??= BuildWorldIndex(root, worldLifetime.Token)).WaitAsync(token);
        return await Task.Run(() => new StudioWorldScene(world, loader, thumbnail, token).Build(asset.File, index), token);
    }

    private async void LoadCard(StudioCard card)
    {
        if (!card.Asset.HasPreview) return;
        var token = card.Start();
        var asset = card.Asset;
        int index = asset.Selection;
        var key = (asset, index);
        if (cache.TryGetValue(key, out var hit)) { card.Complete(hit.Image, hit.Choices); return; }
        try
        {
            await pending.WaitAsync(token);
            try
            {
                await Dispatcher.Yield(DispatcherPriority.Background);
                token.ThrowIfCancellationRequested();
                var preview = await PreviewAsync(asset, index, 0, true, token);
                token.ThrowIfCancellationRequested();
                if (preview.World != null && preview.Scene == null)
                {
                    card.Complete(null, preview.Choices, preview.World.Message);
                    return;
                }
                if (preview.Scene != null && thumbnails == null)
                {
                    var surface = new Rendering.DrawingSurface { Width = 4, Height = 4 };
                    thumbnails = new(surface, renderOnDemand: true);
                    thumbnails.SetGrid(false);
                    ThumbnailStage.Content = surface;
                    await Dispatcher.Yield(DispatcherPriority.Background);
                    token.ThrowIfCancellationRequested();
                }
                var image = StudioPreview.RenderThumbnail(thumbnails, asset, index, preview);
                if (cache.Count >= 48) cache.Remove(cache.Keys.First());
                cache[key] = (image, preview.Choices);
                card.Complete(image, preview.Choices);
                if (index == 0 && preview.Scene != null && !asset.IsWorld && asset.Kind != Animation)
                    await Task.Run(() => loader.RememberThumbnail(asset, image), token);
            }
            finally { pending.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                card.Complete(null, asset.Variants.Select(v => v.LocalName).ToArray(), ex.Message);
        }
    }
}
