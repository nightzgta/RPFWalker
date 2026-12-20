using CodeWalker.AI.Mcp;
using CodeWalker.AI.Security;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using static CodeWalker.AI.Mcp.McpSchemaBuilder;

namespace CodeWalker.RpfExplorer.WpfPrototype;

public partial class MainWindow
{
    private sealed class McpWindowInfo
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public string Source { get; set; }
        public bool OpenedByMcp { get; set; }
    }

    private readonly ConditionalWeakTable<Window, McpWindowInfo> mcpWindowIds = new();
    private readonly SemaphoreSlim mcpNavigationGate = new(1, 1);

    // Explicit, non-destructive controls only. Never route mouse/keyboard events to arbitrary
    // windows, confirmation dialogs, access settings, the clipboard or file-management actions.
    private static readonly Dictionary<Type, string[]> McpControls = new()
    {
        [typeof(MainWindow)] = ["StatusText"],
        [typeof(HashToolsWindow)] = ["InputBox", "Utf8Radio", "AsciiRadio", "HexText", "SignedText", "UnsignedText", "LookupBox", "LookupResult"],
        [typeof(ModelViewerWindow)] = [
            "LightingExpander", "ResetLightingButton", "OpenAllVehiclePartsButton", "CloseAllVehiclePartsButton",
            "PaintSilverButton", "PaintGraphiteButton", "PaintBlackButton", "PaintWhiteButton", "PaintRedButton",
            "PaintBlueButton", "PaintEmeraldButton", "PaintBronzeButton",
            "LodPicker", "MaterialModePicker", "ToggleAllGeometryButton", "AnimationClipComboBox", "AnimationPlayButton",
            "AnimationTimeline", "SkeletonToggleButton", "HitboxToggleButton", "GridToggleButton", "StudioLightButton",
            "GameLightButton", "ExposureSlider", "DirectLightSlider", "AmbientSlider", "SunAzimuthSlider",
            "SunElevationSlider", "FollowCameraCheckBox", "ResetWeaponAttachmentsButton", "ClothingYtdPrevButton",
            "ClothingYtdComboBox", "ClothingYtdNextButton", "PedToggleButton", "PedMaleButton", "PedFemaleButton",
            "WeaponAnimIdleButton", "WeaponAnimAimButton", "WeaponAnimFireButton", "WeaponAnimReloadButton",
            "WeaponAnimRunButton", "WeaponAnimPlayPauseButton", "PedAnimIdleButton", "PedAnimWalkButton",
            "PedAnimCrouchButton", "PedAnimDanceButton", "PedAnimSmokeButton", "PedAnimPlayPauseButton",
            "DoorLfButton", "DoorRfButton", "DoorLrButton", "DoorRrButton", "BonnetButton", "BootButton",
            "WheelSteerSlider", "WheelSpinToggle", "ResetModsButton", "RenderZoomSlider", "RenderFovSlider",
            "RenderAspectPicker", "RenderSizePicker", "RenderFormatPicker", "RenderQualitySlider",
            "VehicleModsStatusText", "WeaponAttachmentsStatusText", "ClothingYtdStatusText",
            "BackdropGraphiteButton", "BackdropLightButton", "BackdropTransparentButton", "RenderCameraToggle", "PedStatusText"],
        [typeof(TextureViewerWindow)] = ["TextureFilterBox", "TextureList"],
        [typeof(AnimationViewerWindow)] = ["FilterBox", "ClipsList", "GridToggle", "SkeletonToggle", "PlayButton", "LoopToggle", "SpeedBox", "FitTimelineButton", "StartButton", "EndButton"],
        [typeof(StructuredViewerWindow)] = [
            "FilterBox", "MainTabs", "ItemsList", "YbnTrianglesToggle", "YbnBoxesToggle", "YbnCapsulesToggle",
            "YbnMaterialsToggle", "YbnWireframeToggle", "YmapEntitiesToggle", "YmapExtentsToggle", "YmapHeadingToggle",
            "YtypGalleryToggle", "YtypAabbToggle", "YtypSphereToggle", "YtypMloToggle", "YnvPolysToggle",
            "YnvWireframeToggle", "YcdSkeletonToggle", "Ymap3DToggle", "GridAxesToggle", "FocusSelectedButton",
            "ResetCameraButton", "ToggleListPanelButton", "ToggleInspectorPanelButton", "ParticleGridToggle",
            "ParticleVisibilityToggle", "PlayButton", "DetailsText", "YptPlayButton", "YptLoopToggle", "YptSpeedBox",
            "ParticleOverviewButton", "ParticleTreeButton", "ParticleXmlButton", "ParticleContextButton"],
        [typeof(ImageViewerWindow)] = ["ZoomInButton", "ZoomOutButton", "FitButton", "ActualSizeButton"],
        [typeof(AudioViewerWindow)] = ["StreamsGrid", "MetadataText", "ChunksGrid", "LoopCheckBox", "VolumeSlider",
            "PreviousButton", "PlayButton", "PauseButton", "StopButton", "NextButton", "NowPlayingText"],
        [typeof(RelViewerWindow)] = ["FilterBox", "SummaryText", "ItemsGrid", "NamesGrid", "IndexGrid", "HashGrid", "PackGrid"],
        [typeof(RecordingViewerWindow)] = ["FilterBox", "RecordsGrid", "DetailsText"],
        [typeof(DistantLightsViewerWindow)] = ["FilterBox", "PathsGrid"],
        [typeof(FxcViewerWindow)] = ["SummaryText", "DetailsText", "ShadersGrid", "ShaderDetailsText",
            "TechniquesGrid", "TechniqueDetailsText", "BuffersGrid", "VariablesGrid"],
        [typeof(PreviewWindow)] = ["FindToggleButton", "FindBox", "WrapToggleButton", "FindNextButton", "FindPrevButton", "ContentBox"],
        [typeof(TextureLabWindow)] = ["OperationBox", "FormatBox", "FilesList", "WidthBox", "HeightBox", "Parameter1Box", "Parameter2Box"],
        [typeof(ModelBatchRenderWindow)] = ["FilesList", "FrontCheck", "SideCheck", "TopCheck", "TransparentCheck", "FormatBox"],
        [typeof(AudioExplorerWindow)] = ["FilterBox", "FilesList"],
        [typeof(BinarySearchWindow)] = ["PatternBox", "TextMode", "HexMode", "RecursiveCheck", "ReverseCheck", "LimitBox", "ResultsList"],
        [typeof(SpriteSheetWindow)] = ["GifToSheetRadio", "SheetToGifRadio", "ColumnsBox", "RowsBox", "FpsBox", "FillEmptyCheck", "FramesList"],
        [typeof(ToolHubWindow)] = ["ToolsTabs", "WeatherList", "BatchExtractScriptsCheck", "BatchExtractTexturesCheck",
            "BatchExtractShadersCheck", "BatchExtractModelsCheck", "BatchExtractRawCheck", "ConvertSubfoldersCheck"],
        [typeof(DlcMergeWindow)] = ["GroupsGrid"],
        [typeof(ArchiveInfoWindow)] = [],
        [typeof(SearchWindow)] = ["QueryBox", "ScopeBox", "ExtensionBox", "PathBox", "MinSizeBox", "MaxSizeBox", "ResultsList"]
    };

    private static readonly string[] McpUtilities =
        ["hash", "texture_lab", "sprite_sheet", "audio", "binary_search", "batch_render", "tool_hub", "dlc_merge"];

    private void RegisterMcpWindows()
    {
        void Register(string name, string description, Dictionary<string, object> properties,
            Func<JsonElement, CancellationToken, Task<object>> handler, bool readOnly, params string[] required) =>
            aiRuntime.Mcp.RegisterTool(new McpToolDefinition
            {
                Name = name, Category = "desktop", Description = description,
                AccessLevel = readOnly ? ToolAccessLevel.ReadOnly : ToolAccessLevel.UiAction,
                InputSchema = McpSchemaBuilder.Object(properties, required),
                Handler = (args, ct) => aiBridge.EnqueueUiTaskAsync(() => handler(args, ct), ct)
            });

        aiRuntime.Mcp.RegisterTool(new McpToolDefinition
        {
            Name = "viewer_render_presets", Category = "viewer", AccessLevel = ToolAccessLevel.WriteFiles,
            Description = "Render front, side and top PNGs of an open model to a fresh folder. Changes the viewer camera.",
            InputSchema = McpSchemaBuilder.Object(new()
            {
                ["window_id"] = McpSchemaBuilder.String("ModelViewerWindow ID from app_list_windows"),
                ["output_dir"] = McpSchemaBuilder.String("Absolute parent directory"),
                ["transparent"] = Boolean("Transparent background")
            }, "window_id", "output_dir"),
            Handler = (args, ct) => aiBridge.EnqueueUiTaskAsync(() => RenderMcpAsync(args, ct), ct)
        });

        Register("app_list_windows", "List RPF Walker work windows and utility names. Use app_inspect_window with a window_id.",
            new(), (_, _) => Task.FromResult<object>(new { utilities = McpUtilities, windows = WorkWindows().Select(WindowInfo).ToArray() }), true);
        Register("app_open_tool", "Open a built-in utility. Use app_inspect_window to see available controls.",
            new() { ["tool"] = McpSchemaBuilder.String("Utility", McpUtilities) },
            (a, _) => Task.FromResult(OpenUtility(JsonArgs.RequireString(a, "tool"))), false, "tool");
        Register("app_inspect_window", "Read named controls, enabled state, ranges, selected items and paged options for a work window.",
            new()
            {
                ["window_id"] = McpSchemaBuilder.String("ID from app_list_windows"),
                ["control"] = McpSchemaBuilder.String("Optional exact control name to inspect"),
                ["offset"] = Integer("First item or character index", 0), ["limit"] = Integer("Items per selector (default 10)", 1, 100)
            }, (a, _) => Task.FromResult(InspectWindow(a)), true, "window_id");
        Register("app_control_window", "Activate a window or operate one enabled control from app_inspect_window. Supply value as text, zero-based index, number or true/false. Buttons take no value.",
            new()
            {
                ["window_id"] = McpSchemaBuilder.String("ID from app_list_windows"),
                ["control"] = McpSchemaBuilder.String("Omit to activate the window"),
                ["value"] = McpSchemaBuilder.String("Value appropriate to the control")
            }, (a, _) => Task.FromResult(ControlWindow(a)), false, "window_id");
        Register("app_list_rows", "Read a page of Explorer rows in the current folder or search tab, including selection and archive paths.",
            new() { ["offset"] = Integer("First row", 0), ["limit"] = Integer("Rows (default 50)", 1, 200) },
            (a, _) => Task.FromResult(ExplorerPage(a)), true);
        Register("app_navigate", "Show a physical folder or RPF in Explorer. Optionally select an archive entry without opening it.",
            new() { ["path"] = McpSchemaBuilder.String("Absolute folder or RPF path"),
                ["entry_path"] = McpSchemaBuilder.String("Optional relative folder or file in RPF") },
            (a, ct) => NavigateMcpAsync(a, false, ct), false, "path");
        Register("app_preview_asset", "Open the native viewer for a loose file or RPF entry (YTD, YCD, YPT, AWC, REL, FXC, images, text, models, maps, collision and other previews).",
            new() { ["path"] = McpSchemaBuilder.String("Absolute file or RPF path"),
                ["entry_path"] = McpSchemaBuilder.String("Required for an archive") },
            (a, ct) => NavigateMcpAsync(a, true, ct), false, "path");
    }

    private async Task<object> RenderMcpAsync(JsonElement args, CancellationToken ct)
    {
        if (ResolveMcpWindow(args) is not ModelViewerWindow viewer || !viewer.IsEnabled)
            throw new ArgumentException("Select an enabled model viewer.");
        var folder = aiRuntime.Security.ValidateFileSystemPath(JsonArgs.RequireString(args, "output_dir"));
        McpWorkshop.CheckAssetPath(folder);
        var dir = McpSecurityPolicy.CombineSafeOutputPath(folder, "RPF-" + Guid.NewGuid().ToString("N"));
        aiRuntime.Security.EnsureModsOnlyWriteAllowed(dir, aiRuntime.Workspace.GtaPath);
        await viewer.WaitUntilReadyAsync().WaitAsync(ct);
        await viewer.RenderPresetsAsync(dir, ["front", "side", "top"], JsonArgs.GetBool(args, "transparent"), false, null, ct);
        return new { output_dir = dir, files = Directory.GetFiles(dir, "*.png") };
    }

    private static Type ControlType(Window window) => window is ParticleViewerWindow ? typeof(StructuredViewerWindow) : window.GetType();

    private IEnumerable<Window> WorkWindows() => Application.Current.Windows.OfType<Window>()
        .Where(w => w.IsVisible && McpControls.ContainsKey(ControlType(w)));

    private bool CanInspect(Window w)
    {
        if (w == this) return true;
        if (aiRuntime.Security.AllowedRoots.Count == 0 && w is not PreviewWindow) return true;
        var info = mcpWindowIds.GetOrCreateValue(w);
        if (w is ModelViewerWindow model && info.Source == null)
        {
            var path = string.IsNullOrEmpty(model.AiSourceArchivePath) ? model.AiSourcePath : model.AiSourceArchivePath;
            if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)) return false;
            try { aiRuntime.Security.ValidateFileSystemPath(path); return true; }
            catch (UnauthorizedAccessException) { return false; }
        }
        if (!info.OpenedByMcp) return w is HashToolsWindow;
        if (info.Source == null) return true;
        try { aiRuntime.Security.ValidateFileSystemPath(info.Source); return true; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private object WindowInfo(Window w) => new
    {
        window_id = mcpWindowIds.GetOrCreateValue(w).Id, kind = w.GetType().Name,
        title = CanInspect(w) ? w.Title : null, active = w.IsActive, enabled = w.IsEnabled, inspectable = CanInspect(w)
    };

    private Window ResolveMcpWindow(JsonElement args)
    {
        var id = JsonArgs.RequireString(args, "window_id");
        var window = WorkWindows().FirstOrDefault(w => mcpWindowIds.GetOrCreateValue(w).Id == id)
            ?? throw new ArgumentException("Window closed or unknown. Refresh app_list_windows.");
        if (!CanInspect(window)) throw new UnauthorizedAccessException("Open a permitted file with app_preview_asset first.");
        return window;
    }

    private object OpenUtility(string tool)
    {
        Window window = tool switch
        {
            "hash" => new HashToolsWindow(), "texture_lab" => new TextureLabWindow(),
            "sprite_sheet" => new SpriteSheetWindow(), "audio" => new AudioExplorerWindow(),
            "binary_search" => new BinarySearchWindow(), "batch_render" => new ModelBatchRenderWindow(),
            "tool_hub" => new ToolHubWindow(), "dlc_merge" => new DlcMergeWindow(),
            _ => throw new ArgumentException("Unknown utility.")
        };
        mcpWindowIds.GetOrCreateValue(window).OpenedByMcp = true;
        window.Owner = this;
        window.Show();
        return WindowInfo(window);
    }

    private static string Label(object item)
    {
        if (item is HeaderedContentControl header) item = header.Header;
        if (item is ContentControl content) item = content.Content;
        if (item is TextBlock block) item = block.Text;
        if (item != null && item.GetType().GetProperty("Name")?.GetValue(item) is string name) item = name;
        var text = item?.ToString() ?? "";
        return text.Length <= 200 ? text : text[..200];
    }

    private IEnumerable<FrameworkElement> ControlsFor(Window w) =>
        McpControls[ControlType(w)].Append("StatusText").Distinct()
            .Select(w.FindName).OfType<FrameworkElement>()
            .Concat(w is ModelViewerWindow model ? model.AiCategoryControls : Enumerable.Empty<FrameworkElement>())
            .Where(c => c.IsVisible)
            .Where(c => aiRuntime.Security.AllowedRoots.Count == 0 ||
                c.Name is not ("ResultsList" or "FilesList" or "GroupsGrid" or "FramesList" or "StatusText"));

    private static bool Editable(FrameworkElement element) =>
        element is TextBox { IsReadOnly: false } && element.Name is not ("ContentBox" or "DetailsText" or "MetadataText");

    private static object Describe(FrameworkElement element, int index = 0, int limit = 10)
    {
        static object TextPage(string text, int offset)
        {
            int start = Math.Min(text.Length, offset);
            int length = Math.Min(text.Length - start, 2048);
            return new { text = text.Substring(start, length), offset, length = text.Length, hasMore = start + length < text.Length };
        }
        object state = element switch
        {
            Expander e => new { value = e.IsExpanded },
            Selector s => new { selected = s.SelectedIndex, count = s.Items.Count, category = s.Tag as string,
                options = Enumerable.Range(index, Math.Min(limit, Math.Max(0, s.Items.Count - index)))
                    .Select(i => new { index = i, label = Label(s.Items[i]) }).ToArray() },
            Slider s => new { value = s.Value, min = s.Minimum, max = s.Maximum },
            ToggleButton t => new { value = t.IsChecked, label = Label(t.Content) },
            Button b => new { label = Label(b.Content ?? b.ToolTip) },
            TextBox t => TextPage(t.Text, index),
            TextBlock t => TextPage(t.Text, index),
            _ => null
        };
        var action = element switch
        {
            Selector => "index", Slider => "number", ToggleButton or Expander => "boolean", Button => "click",
            _ => Editable(element) ? "text" : "read"
        };
        return new { control = element.Name, enabled = element.IsEnabled, action, state };
    }

    private object InspectWindow(JsonElement args)
    {
        var window = ResolveMcpWindow(args);
        var name = JsonArgs.GetString(args, "control");
        var offset = JsonArgs.GetInt(args, "offset");
        var limit = JsonArgs.GetInt(args, "limit", 10);
        if (offset < 0 || limit is < 1 or > 100) throw new ArgumentException("Invalid page.");
        var controls = ControlsFor(window).Where(e => name == null || e.Name == name)
            .Select(e => Describe(e, offset, limit)).ToArray();
        return new { window = WindowInfo(window), controls };
    }

    private object ControlWindow(JsonElement args)
    {
        var window = ResolveMcpWindow(args);
        if (!window.IsEnabled) throw new InvalidOperationException("Window is disabled.");
        var name = JsonArgs.GetString(args, "control");
        if (name == null)
        {
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
            return WindowInfo(window);
        }
        var element = ControlsFor(window).SingleOrDefault(e => e.Name == name && e.IsEnabled)
            ?? throw new ArgumentException("Control unavailable. Refresh app_inspect_window.");
        var value = JsonArgs.GetString(args, "value");
        switch (element)
        {
            case TextBox box when Editable(box) && value is { Length: <= 2048 }:
                box.Text = value;
                break;
            case Selector selector when int.TryParse(value, out var i) && i >= 0 && i < selector.Items.Count:
                selector.SelectedIndex = i;
                if (selector is ListBox list) list.ScrollIntoView(list.SelectedItem);
                break;
            case Slider slider when double.TryParse(value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var n) && n >= slider.Minimum && n <= slider.Maximum:
                slider.Value = n;
                break;
            case Expander expander when bool.TryParse(value, out var expanded):
                expander.IsExpanded = expanded;
                break;
            case ToggleButton toggle when bool.TryParse(value, out var flag):
                if (toggle is RadioButton && !flag) throw new ArgumentException("Select the other radio button instead.");
                if (toggle.IsChecked != flag)
                {
                    toggle.IsChecked = flag;
                    toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                }
                break;
            case Button button when value == null:
                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                break;
            default: throw new ArgumentException("Read-only control or invalid value. Check action, limits and enabled state.");
        }
        return Describe(element);
    }

    private object ExplorerPage(JsonElement args)
    {
        var offset = JsonArgs.GetInt(args, "offset");
        var limit = JsonArgs.GetInt(args, "limit", 50);
        if (offset < 0 || limit is < 1 or > 200) throw new ArgumentException("Invalid page.");
        var source = string.IsNullOrEmpty(currentArchivePath) ? currentNode?.SourcePath : currentArchivePath;
        if (aiRuntime.Security.AllowedRoots.Count > 0)
        {
            if (string.IsNullOrEmpty(source) || showingGlobalSearch) throw new UnauthorizedAccessException("Navigate to a permitted folder first.");
            aiRuntime.Security.ValidateFileSystemPath(source);
        }
        var count = FileList.Items.Count;
        var rows = Enumerable.Range(Math.Min(offset, count), Math.Min(limit, Math.Max(0, count - offset)))
            .Select(i => FileList.Items[i]).OfType<FileRow>()
            .Select(r => new { r.Name, r.Type, r.SizeBytes, r.Path, r.Category, r.IsContainer,
                archive = r.GlobalSearchResult?.Archive ?? currentArchivePath, selected = FileList.SelectedItems.Contains(r) }).ToArray();
        return new { source, count, offset, hasMore = (long)offset + limit < count, rows };
    }

    private async Task<object> NavigateMcpAsync(JsonElement args, bool preview, CancellationToken ct)
    {
        var path = aiRuntime.Security.ValidateFileSystemPath(JsonArgs.RequireString(args, "path"), mustExist: true);
        McpWorkshop.CheckAssetPath(path);
        var entry = McpSecurityPolicy.ValidateArchiveEntryPath(JsonArgs.GetString(args, "entry_path"), allowEmpty: true);
        bool archive = path.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) && File.Exists(path);
        if (entry.Length > 0 && !archive) throw new ArgumentException("entry_path requires an RPF.");
        if (preview && (Directory.Exists(path) || archive && entry.Length == 0))
            throw new ArgumentException("Supply a loose file or a specific RPF entry.");
        if (!preview && !archive && !Directory.Exists(path)) throw new ArgumentException("Use app_preview_asset for files.");
        await mcpNavigationGate.WaitAsync(ct);
        try
        {
            bridgeOperationDepth++;
            if (operationRunning) throw new InvalidOperationException("Explorer is busy.");
            ct.ThrowIfCancellationRequested();
            var opened = new List<Window>();
            lastBridgeOperationError = null;
            if (preview)
            {
                if (archive)
                {
                    var rpf = await aiRuntime.Workspace.EnsureArchiveOpenAsync(path, ct);
                    if (CodeWalker.AI.Services.RpfWorkspaceService.FindEntry(rpf, entry) is not CodeWalker.GameFiles.RpfFileEntry file ||
                        file.GetFileSize() > aiRuntime.Security.MaxInspectionFileBytes)
                        throw new InvalidDataException("Entry missing or exceeds the preview limit.");
                    entry = McpSecurityPolicy.ValidateArchiveEntryPath(file.Path);
                    await PreviewArchiveEntryAsync(path, entry, Path.GetFileName(entry), true, opened.Add);
                }
                else
                {
                    if (new FileInfo(path).Length > aiRuntime.Security.MaxInspectionFileBytes) throw new InvalidDataException("Preview too large.");
                    var before = WorkWindows().ToHashSet();
                    OpenPhysicalFile(path);
                    opened.AddRange(WorkWindows().Where(w => !before.Contains(w)));
                }
            }
            else if (!archive)
            {
                if (showingGlobalSearch) GlobalSearchToggle.IsChecked = false;
                await OpenPhysicalFolderAsync(path);
            }
            else if (!await OpenCompositeArchivePathAsync(path, entry, previewFile: false))
                throw new FileNotFoundException("Cannot navigate to this archive entry.", entry);
            if (lastBridgeOperationError != null) throw lastBridgeOperationError;
            if (preview && opened.Count == 0) throw new InvalidOperationException("No preview window opened.");
            foreach (var w in opened)
            {
                var info = mcpWindowIds.GetOrCreateValue(w);
                info.Source = path;
                info.OpenedByMcp = true;
            }
            return new { explorer = GetBridgeActiveArchiveSnapshot(), opened = opened.Select(WindowInfo).ToArray() };
        }
        finally
        {
            bridgeOperationDepth--;
            lastBridgeOperationError = null;
            mcpNavigationGate.Release();
        }
    }
}
