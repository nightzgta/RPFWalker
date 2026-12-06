using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using System.Xml.Linq;
using CodeWalker.GameFiles;
using Path = System.IO.Path;
using Vec3D = CodeWalker.RpfExplorer.WpfPrototype.StructuredSceneBuilder.Vec3D;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class StructuredViewerWindow : Window
    {
        private static readonly Color[] YbnMaterialPalette =
        {
            Color.FromRgb(183, 98, 62),
            Color.FromRgb(74, 142, 198),
            Color.FromRgb(82, 168, 122),
            Color.FromRgb(196, 152, 68),
            Color.FromRgb(148, 108, 194),
            Color.FromRgb(64, 169, 178),
            Color.FromRgb(204, 118, 134),
            Color.FromRgb(124, 156, 78),
            Color.FromRgb(112, 132, 168),
            Color.FromRgb(210, 132, 72),
            Color.FromRgb(88, 154, 152),
            Color.FromRgb(168, 118, 96)
        };

        private static readonly SolidColorBrush DefaultSwatchBrush = CreateFrozenBrush(Color.FromRgb(78, 152, 232));
        private static readonly SolidColorBrush GoldSwatchBrush = CreateFrozenBrush(Color.FromRgb(242, 196, 68));
        private static readonly SolidColorBrush NavmeshSwatchBrush = CreateFrozenBrush(Color.FromRgb(42, 158, 196));
        private static readonly SolidColorBrush AnimSwatchBrush = CreateFrozenBrush(Color.FromRgb(148, 114, 214));

        private readonly string sourcePath;
        private readonly string extension;
        private readonly string sourceArchivePath;
        private readonly string sourceEntryPath;
        private readonly Func<string, Task> saveCallback;
        private NativeModelScene attachedVehicleScene;
        private Skeleton attachedVehicleSkeleton;
        private readonly Dictionary<uint, Matrix4x4> attachedVehicleBindInvGta = new Dictionary<uint, Matrix4x4>();
        private readonly Dictionary<int, uint> attachedVehicleMeshBoneTags = new Dictionary<int, uint>();
        private bool ycdVehicleDiscoveryAttempted;
        private readonly NativeModelRenderer renderer;
        private readonly List<StructuredRow> allRows = new List<StructuredRow>();
        private readonly ObservableCollection<StructuredRow> visibleRows = new ObservableCollection<StructuredRow>();
        private readonly CancellationTokenSource streamCts = new CancellationTokenSource();
        private readonly List<StructuredSceneBuilder.MloRoomData> ytypMloRooms = new List<StructuredSceneBuilder.MloRoomData>();
        private readonly List<StructuredSceneBuilder.MloPortalData> ytypMloPortals = new List<StructuredSceneBuilder.MloPortalData>();
        private readonly HashSet<string> disabledYmapLods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<int> disabledYptEmitters = new();
        private readonly DispatcherTimer previewTimer;
        private PtfxPreviewEngine ptfxEngine;
        private YcdPreviewEngine ycdEngine;
        private string xmlPath;
        private XDocument document;
        private bool xmlLoaded;
        private Task xmlLoadTask;
        private bool ycdSceneInitialized;
        private int lastRenderedYcdClipIndex = -1;
        private bool playing;
        private double previewTime;
        private int[] yptEmitterCounts = Array.Empty<int>();
        private readonly List<TextBlock> yptStatistics = new();
        private int? yptSolo;
        private HashSet<int> yptSoloMask;
        private long lastYptUiUpdate;
        private StructuredRow typedRow;
        private string parsedXmlText;
        private bool suppressViewportRedraw;
        private bool ymapHasExtents;
        private Vec3D ymapEntitiesMin;
        private Vec3D ymapEntitiesMax;
        private string lastYptEmitterEffectName;
        private bool isGridVisible = true;
        private bool isWireframe;
        private TaskCompletionSource<bool> firstFrameTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Opens a structured file. When <paramref name="saveCallback"/> is supplied,
        /// a successful XML build is handed to the callback instead of being written
        /// to a user-selected standalone file. This is used for archive entries so
        /// edits go back through the RPF mutation pipeline.
        /// </summary>
        public StructuredViewerWindow(string sourcePath, string displayName, Func<string, Task> saveCallback = null, string sourceArchivePath = null, string sourceEntryPath = null)
        {
            InitializeComponent();
            var workArea = SystemParameters.WorkArea;
            if (workArea.Width > 100 && workArea.Height > 100)
            {
                Width = Math.Min(Width, workArea.Width * 0.94);
                Height = Math.Min(Height, workArea.Height * 0.94);
            }
            this.sourcePath = sourcePath;
            this.sourceArchivePath = sourceArchivePath;
            this.sourceEntryPath = sourceEntryPath;
            extension = Path.GetExtension(sourcePath).ToLowerInvariant();
            this.saveCallback = saveCallback;
            TitleText.Text = displayName;
            Title = displayName + " — " + ViewerName(extension);
            ModeBadge.Text = extension.ToUpperInvariant().TrimStart('.') + " · " + ViewerName(extension);

            renderer = new NativeModelRenderer(NativeViewport);
            isGridVisible = ExplorerSettings.Current.ModelShowGrid;
            GridAxesToggle.IsChecked = isGridVisible;
            renderer.SetGrid(isGridVisible);
            renderer.SetEnvironmentPreset("Studio");
            renderer.FirstFrameRendered += _ => firstFrameTcs.TrySetResult(true);

            previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            var lastPreviewTick = System.Diagnostics.Stopwatch.GetTimestamp();
            previewTimer.Tick += (_, __) =>
            {
                var now = System.Diagnostics.Stopwatch.GetTimestamp();
                var elapsed = Math.Min(0.25, System.Diagnostics.Stopwatch.GetElapsedTime(lastPreviewTick, now).TotalSeconds);
                lastPreviewTick = now;
                if (!playing) return;
                previewTime += extension == ".ypt" ? elapsed : 0.033;
                if (extension == ".ypt")
                {
                    RenderYptParticlesFrame();
                }
                else if (extension == ".ycd" && attachedVehicleScene != null)
                {
                    RenderVehicleYcdFrame();
                }
            };
            previewTimer.Start();
            Closed += (_, __) =>
            {
                streamCts.Cancel();
                streamCts.Dispose();
                previewTimer.Stop();
                renderer?.Dispose();
            };
            Loaded += async (_, __) => await LoadAsync();
        }

        internal Task WaitForFirstFrameAsync() => firstFrameTcs.Task;

        private static SolidColorBrush CreateFrozenBrush(Color color)
        {
            var b = new SolidColorBrush(color);
            b.Freeze();
            return b;
        }

        private async Task LoadAsync()
        {
            try
            {
                var cache = CacheManager.ForSource("StructuredViewer", sourcePath);
                Directory.CreateDirectory(cache);
                xmlPath = Path.Combine(cache, Path.GetFileName(sourcePath) + ".xml");
                ItemsList.ItemsSource = visibleRows;

                if (extension == ".ypt")
                {
                    ptfxEngine = await Task.Run(() => PtfxPreviewEngine.TryLoad(sourcePath));
                    if (ptfxEngine != null && ptfxEngine.OrderedEffects.Count > 0)
                    {
                        xmlLoaded = false;
                        XmlEditor.Text = "XML загружается автоматически при переходе на вкладку XML или при экспорте…";
                        allRows.Clear();
                        visibleRows.Clear();

                        var effects = ptfxEngine.OrderedEffects;
                        var initialCount = Math.Min(3, effects.Count);
                        for (var i = 0; i < initialCount; i++)
                        {
                            var row = CreateYptRowFromEngine(effects[i]);
                            allRows.Add(row);
                            visibleRows.Add(row);
                        }

                        UpdateItemsCountBadge();
                        ConfigureControls(initialLoad: true);
                        playing = true;
                        PlayButton.Content = "❚❚ Пауза";
                        PlayButton.Visibility = Visibility.Visible;
                        AttachModelButton.Visibility = Visibility.Collapsed;

                        if (visibleRows.Count > 0) ItemsList.SelectedIndex = 0;
                        DrawVisualization(preserveCamera: false);

                        if (effects.Count > initialCount)
                        {
                            StatusText.Text = $"Показаны первые {initialCount} из {effects.Count:N0} эффектов (догрузка фона…)";
                            _ = StreamRemainingPtfxRowsAsync(effects, initialCount, streamCts.Token);
                        }
                        else
                        {
                            StatusText.Text = $"{effects.Count:N0} эффектов · {ViewerName(extension)} · текстур PTFX: {ptfxEngine.LoadedTextureCount}";
                        }
                        return;
                    }
                }
                else if (extension == ".ycd")
                {
                    ycdEngine = await Task.Run(() => YcdPreviewEngine.TryLoad(sourcePath));
                    if (ycdEngine != null && ycdEngine.Clips.Count > 0)
                    {
                        xmlLoaded = false;
                        XmlEditor.Text = "XML загружается автоматически при переходе на вкладку XML или при экспорте…";
                        allRows.Clear();
                        visibleRows.Clear();

                        foreach (var clip in ycdEngine.Clips)
                        {
                            var row = CreateYcdRowFromEngine(clip);
                            allRows.Add(row);
                            visibleRows.Add(row);
                        }

                        UpdateItemsCountBadge();
                        ConfigureControls(initialLoad: true);
                        playing = true;
                        PlayButton.Content = "❚❚ Пауза";
                        PlayButton.Visibility = Visibility.Visible;
                        AttachModelButton.Visibility = Visibility.Visible;

                        if (ycdEngine.IsVehicleAnimation)
                        {
                            if (YcdSkeletonToggle != null)
                            {
                                YcdSkeletonToggle.IsChecked = false;
                                YcdSkeletonToggle.Visibility = Visibility.Collapsed;
                            }
                            await TryAutoLoadCompanionVehicleModelForYcdAsync(streamCts.Token);
                        }

                        if (visibleRows.Count > 0) ItemsList.SelectedIndex = 0;
                        DrawVisualization(preserveCamera: false);
                        StatusText.Text = attachedVehicleScene != null
                            ? $"{allRows.Count:N0} клипов · {ViewerName(extension)} (Авто 3D)"
                            : ycdEngine.IsVehicleAnimation
                                ? $"{allRows.Count:N0} клипов · {ViewerName(extension)} (Авто-анимация)"
                                : $"{allRows.Count:N0} клипов · {ViewerName(extension)} (3D Скелет)";
                        return;
                    }
                }

                await EnsureXmlLoadedAsync(rebuildTreeAndRows: true);
                ConfigureControls(initialLoad: true);

                playing = extension == ".ypt" || extension == ".ycd";
                PlayButton.Content = playing ? "❚❚ Пауза" : "▶ Превью";
                PlayButton.Visibility = extension == ".ypt" || extension == ".ycd" ? Visibility.Visible : Visibility.Collapsed;
                AttachModelButton.Visibility = extension == ".ycd" ? Visibility.Visible : Visibility.Collapsed;

                StatusText.Text = allRows.Count.ToString("N0") + " объектов · " + ViewerName(extension) +
                    (ptfxEngine != null ? $" · текстур PTFX: {ptfxEngine.LoadedTextureCount}" : string.Empty);

                if (visibleRows.Count > 0) ItemsList.SelectedIndex = 0;
                DrawVisualization(preserveCamera: false);
            }
            catch (Exception ex)
            {
                StatusText.Text = "Ошибка декодирования: " + ex.Message;
            }
        }

        private static StructuredRow CreateYptRowFromEngine(PtfxPreviewEngine.PtfxEffectDescriptor desc)
        {
            var texList = desc.Emitters
                .Select(e => e.TextureName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(2)
                .ToList();
            var texLabel = texList.Count > 0 ? string.Join(", ", texList) : "soft";
            var domain = desc.Emitters.FirstOrDefault()?.CreationDomainType.ToString() ?? "Sphere";
            var summary = $"{desc.Emitters.Count} эмит. · {desc.Duration:0.##}с · {texLabel}";
            return new StructuredRow
            {
                Name = desc.Name,
                Type = "Particle · " + domain,
                X = desc.Duration.ToString("0.###", CultureInfo.InvariantCulture),
                Y = desc.Duration.ToString("0.###", CultureInfo.InvariantCulture),
                Z = desc.Emitters.Count.ToString(),
                XValue = desc.Duration,
                YValue = desc.Duration,
                ZValue = desc.Emitters.Count,
                SpawnRate = 8,
                ParticleLife = Math.Max(0.4, desc.MaxParticleLife),
                ParticleDomain = domain,
                ParticleColour = desc.PrimaryColor,
                SwatchBrush = CreateFrozenBrush(desc.PrimaryColor),
                Metadata = summary,
                SummaryLine = summary
            };
        }

        private static StructuredRow CreateYcdRowFromEngine(YcdPreviewEngine.ClipDescriptor clip)
        {
            return new StructuredRow
            {
                ClipIndex = clip.Index,
                Name = clip.Name,
                Type = clip.TypeLabel,
                X = "0",
                Y = clip.Duration.ToString("0.###", CultureInfo.InvariantCulture),
                Z = clip.TrackCount.ToString(),
                YValue = clip.Duration,
                ZValue = clip.TrackCount,
                Metadata = $"frames={clip.FrameCount}, tracks={clip.TrackCount}, bones={clip.BoneCount}, anim={clip.AnimationName}",
                SummaryLine = $"{clip.Duration:0.##}с · {clip.FrameCount} к. · костей: {clip.BoneCount}",
                SwatchBrush = AnimSwatchBrush
            };
        }

        private async Task StreamRemainingPtfxRowsAsync(
            IReadOnlyList<PtfxPreviewEngine.PtfxEffectDescriptor> effects,
            int startIndex,
            CancellationToken cancellationToken)
        {
            const int BatchSize = 90;
            try
            {
                for (var offset = startIndex; offset < effects.Count; offset += BatchSize)
                {
                    if (cancellationToken.IsCancellationRequested) return;
                    var end = Math.Min(offset + BatchSize, effects.Count);
                    var batch = await Task.Run(() =>
                    {
                        var list = new List<StructuredRow>(end - offset);
                        for (var i = offset; i < end; i++)
                        {
                            list.Add(CreateYptRowFromEngine(effects[i]));
                        }
                        return list;
                    }, cancellationToken);

                    if (cancellationToken.IsCancellationRequested) return;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (cancellationToken.IsCancellationRequested) return;
                        var query = FilterBox?.Text?.Trim() ?? string.Empty;
                        foreach (var row in batch)
                        {
                            allRows.Add(row);
                            if (string.IsNullOrEmpty(query) || RowMatchesQuery(row, query))
                            {
                                visibleRows.Add(row);
                            }
                        }
                        UpdateItemsCountBadge();
                    }, DispatcherPriority.Background, cancellationToken);

                    await Task.Delay(12, cancellationToken);
                }

                if (!cancellationToken.IsCancellationRequested)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        StatusText.Text = $"{effects.Count:N0} эффектов · {ViewerName(extension)} · текстур PTFX: {ptfxEngine?.LoadedTextureCount ?? 0}";
                    }, DispatcherPriority.Background, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private Task EnsureXmlLoadedAsync(bool rebuildTreeAndRows = false)
        {
            if (xmlLoaded) return Task.CompletedTask;
            if (xmlLoadTask != null) return xmlLoadTask;

            xmlLoadTask = LoadXmlInternalAsync(rebuildTreeAndRows);
            return xmlLoadTask;
        }

        private async Task LoadXmlInternalAsync(bool rebuildTreeAndRows)
        {
            try
            {
                StatusText.Text = "Декодирование XML в фоне…";
                if (!File.Exists(xmlPath) || File.GetLastWriteTimeUtc(xmlPath) < File.GetLastWriteTimeUtc(sourcePath))
                {
                    await RunHostAsync("--export-file-xml", sourcePath, xmlPath);
                }

                var fileInfo = new FileInfo(xmlPath);
                const long MaxEditorBytes = 3 * 1024 * 1024;
                if (fileInfo.Length <= MaxEditorBytes)
                {
                    var loadedDoc = await Task.Run(() => XDocument.Load(xmlPath));
                    document = loadedDoc;
                    DocumentTree.Items.Clear();
                    if (document.Root != null) DocumentTree.Items.Add(BuildNode(document.Root, 0));
                    XmlEditor.Text = document.ToString();
                    parsedXmlText = XmlEditor.Text;
                    if (rebuildTreeAndRows) RebuildParsedData();
                }
                else
                {
                    var previewText = await Task.Run(() =>
                    {
                        using var fs = File.OpenRead(xmlPath);
                        using var sr = new StreamReader(fs, Encoding.UTF8, true);
                        var buffer = new char[120000];
                        var read = sr.ReadBlock(buffer, 0, buffer.Length);
                        return $"<!-- XML размер: {fileInfo.Length / (1024.0 * 1024.0):0.0} МБ — показаны первые символы. Для сохранения полного файла используйте «Экспорт XML». -->" +
                               Environment.NewLine + new string(buffer, 0, read);
                    });
                    XmlEditor.Text = previewText;
                    parsedXmlText = previewText;
                    DocumentTree.Items.Clear();
                    DocumentTree.Items.Add(new TreeViewItem { Header = $"XML файл ({fileInfo.Length / (1024.0 * 1024.0):0.0} МБ) — полный экспорт по кнопке «Экспорт XML»" });
                    if (rebuildTreeAndRows)
                    {
                        var loadedDoc = await Task.Run(() => XDocument.Load(xmlPath));
                        document = loadedDoc;
                        RebuildParsedData();
                    }
                }
                xmlLoaded = true;
                StatusText.Text = allRows.Count.ToString("N0") + " объектов · XML готов";
            }
            catch (Exception ex)
            {
                StatusText.Text = "Ошибка загрузки XML: " + ex.Message;
            }
            finally
            {
                xmlLoadTask = null;
            }
        }

        private void RebuildParsedData()
        {
            allRows.Clear();
            visibleRows.Clear();
            ytypMloRooms.Clear();
            ytypMloPortals.Clear();
            disabledYmapLods.Clear();
            disabledYptEmitters.Clear();
            lastYptEmitterEffectName = null;
            ymapHasExtents = false;

            if (document != null)
            {
                if (extension == ".ymap") ParseYmapExtents(document);
                if (extension == ".ytyp") ParseYtypMloDetails(document);
                allRows.AddRange(ParseFormat(document));
            }
            var query = FilterBox?.Text?.Trim() ?? string.Empty;
            foreach (var r in allRows)
            {
                if (string.IsNullOrEmpty(query) || RowMatchesQuery(r, query))
                {
                    visibleRows.Add(r);
                }
            }
            ItemsList.ItemsSource = visibleRows;
            UpdateItemsCountBadge();
        }

        private IEnumerable<StructuredRow> ParseFormat(XDocument value)
        {
            if (extension == ".ymap") return ParseYmap(value);
            if (extension == ".ytyp") return ParseYtyp(value);
            if (extension == ".ybn") return ParseYbn(value);
            if (extension == ".ynv") return ParseYnv(value);
            if (extension == ".ypt") return ParseYpt(value);
            if (extension == ".ycd") return ParseYcd(value);
            return ParseGeneric(value);
        }

        private static IEnumerable<StructuredRow> ParseGeneric(XDocument value)
        {
            if (value.Root == null) return Enumerable.Empty<StructuredRow>();
            var all = value.Root.DescendantsAndSelf().ToList();
            var repeated = new HashSet<XElement>();
            foreach (var parent in all.Where(element => element.HasElements))
            {
                foreach (var group in parent.Elements().GroupBy(element => element.Name.LocalName).Where(group => group.Count() > 1))
                    foreach (var element in group) repeated.Add(element);
            }
            var candidates = all.Where(element => element.HasElements &&
                (element.Name.LocalName.Equals("Item", StringComparison.OrdinalIgnoreCase) ||
                 element.Elements().Any(child => child.Name.LocalName.Equals("Name", StringComparison.OrdinalIgnoreCase)) ||
                 repeated.Contains(element))).Take(50000).ToList();
            if (candidates.Count == 0) candidates = value.Root.Elements().Take(50000).ToList();

            return candidates.Select((element, index) =>
            {
                var vector = element.Elements().FirstOrDefault(child =>
                    child.Attributes().Any(attribute => attribute.Name.LocalName.Equals("x", StringComparison.OrdinalIgnoreCase)) &&
                    child.Attributes().Any(attribute => attribute.Name.LocalName.Equals("y", StringComparison.OrdinalIgnoreCase)));
                var scalarValues = element.Elements().Where(child => !child.HasElements)
                    .Select(child => new { Name = child.Name.LocalName, Value = (child.Attribute("value")?.Value ?? child.Value).Trim() })
                    .Where(item => item.Value.Length > 0).Take(8).ToList();
                var name = Text(element, "Name", "name", "Hash", "hash", "Key", "Id", "ID") ??
                    scalarValues.FirstOrDefault()?.Value ?? element.Name.LocalName + " " + index;
                var type = element.Attribute("type")?.Value ?? element.Name.LocalName;
                var x = Attr(vector, "x") ?? scalarValues.ElementAtOrDefault(0)?.Value ?? string.Empty;
                var y = Attr(vector, "y") ?? scalarValues.ElementAtOrDefault(1)?.Value ?? string.Empty;
                var z = Attr(vector, "z") ?? scalarValues.ElementAtOrDefault(2)?.Value ?? string.Empty;
                var meta = string.Join(", ", scalarValues.Select(item => item.Name + "=" + item.Value));
                return new StructuredRow
                {
                    Name = name,
                    Type = type,
                    X = x,
                    Y = y,
                    Z = z,
                    XValue = Number(x),
                    YValue = Number(y),
                    ZValue = Number(z),
                    Element = element,
                    Metadata = meta,
                    SummaryLine = string.IsNullOrEmpty(meta) ? type : $"{type} · {meta}",
                    SwatchBrush = DefaultSwatchBrush
                };
            });
        }

        private void ParseYmapExtents(XDocument value)
        {
            var root = value.Root;
            if (root == null) return;
            var emin = Child(root, "entitiesExtentsMin") ?? Child(root, "streamingExtentsMin");
            var emax = Child(root, "entitiesExtentsMax") ?? Child(root, "streamingExtentsMax");
            if (emin != null && emax != null)
            {
                ymapEntitiesMin = Vector(emin);
                ymapEntitiesMax = Vector(emax);
                ymapHasExtents = true;
            }
        }

        private static IEnumerable<StructuredRow> ParseYmap(XDocument value) =>
            value.Descendants().Where(element => element.Name.LocalName == "entities").Elements().Select((element, index) =>
            {
                var position = Child(element, "position");
                var rotation = Child(element, "rotation");
                var lodName = Text(element, "lodLevel") ?? element.Attribute("type")?.Value ?? "Entity";
                var row = Row(element, Text(element, "archetypeName", "name", "hash") ?? "Entity " + index, lodName, position);
                row.RotX = Number(Attr(rotation, "x"));
                row.RotY = Number(Attr(rotation, "y"));
                row.RotZ = Number(Attr(rotation, "z"));
                var qwStr = Attr(rotation, "w");
                row.RotW = string.IsNullOrEmpty(qwStr) ? 1.0 : Number(qwStr);
                if (row.RotX == 0 && row.RotY == 0 && row.RotZ == 0 && row.RotW == 0) row.RotW = 1.0;
                row.Heading = 2 * Math.Atan2(row.RotZ, row.RotW);
                var sxy = Number(Text(element, "scaleXY"));
                var sz = Number(Text(element, "scaleZ"));
                row.Scale = sxy > 0.01 ? sxy : 1.0;
                row.ScaleZ = sz > 0.01 ? sz : row.Scale;
                row.LodDist = Number(Text(element, "lodDist"));
                row.Metadata = "guid=" + (Text(element, "guid") ?? "-") + ", lod=" + (Text(element, "lodDist") ?? "-");
                row.SummaryLine = $"{lodName} · ({row.XValue:0.#}, {row.YValue:0.#}, {row.ZValue:0.#}) · lod {row.LodDist:0.#}м";
                row.SwatchBrush = DefaultSwatchBrush;
                return row;
            });

        private static IEnumerable<StructuredRow> ParseYtyp(XDocument value) =>
            value.Descendants().Where(element => element.Name.LocalName == "archetypes").Elements().Select((element, index) =>
            {
                var hasBbMin = Child(element, "bbMin") != null;
                var hasBbMax = Child(element, "bbMax") != null;
                var bbMin = Vector(Child(element, "bbMin"));
                var bbMax = Vector(Child(element, "bbMax"));
                var centre = Child(element, "bsCentre") != null
                    ? Vector(Child(element, "bsCentre"))
                    : (hasBbMin && hasBbMax ? (bbMin + bbMax) * 0.5 : new Vec3D(0, 0, 0));
                if (!hasBbMin || !hasBbMax)
                {
                    var r = Math.Max(0.5, Number(Text(element, "bsRadius")));
                    bbMin = new Vec3D(centre.X - r, centre.Y - r, centre.Z - r);
                    bbMax = new Vec3D(centre.X + r, centre.Y + r, centre.Z + r);
                }
                var lod = Text(element, "lodDist") ?? "";
                var radius = Text(element, "bsRadius") ?? "";
                var flags = Text(element, "flags") ?? "";
                var rVal = Number(radius);
                if (rVal <= 0 && hasBbMin && hasBbMax)
                {
                    var d = bbMax - bbMin;
                    rVal = Math.Sqrt(d.X * d.X + d.Y * d.Y + d.Z * d.Z) * 0.5;
                }
                var texDict = Text(element, "textureDictionary") ?? "-";
                var physDict = Text(element, "physicsDictionary") ?? "-";
                var typeName = Text(element, "assetType") ?? element.Attribute("type")?.Value ?? "Archetype";
                var meta = $"size={(bbMax.X - bbMin.X):0.##}x{(bbMax.Y - bbMin.Y):0.##}x{(bbMax.Z - bbMin.Z):0.##}, txd={texDict}, ph={physDict}";
                return new StructuredRow
                {
                    Name = Text(element, "name", "assetName") ?? "Archetype " + index,
                    Type = typeName,
                    X = lod,
                    Y = radius,
                    Z = flags,
                    XValue = centre.X,
                    YValue = centre.Y,
                    ZValue = centre.Z,
                    BoxMin = bbMin,
                    BoxMax = bbMax,
                    HasBoxBounds = true,
                    Radius = Math.Max(0.25, rVal),
                    LodDist = Number(lod),
                    Scale = Math.Max(0.15, rVal),
                    Metadata = meta,
                    SummaryLine = $"{typeName} · {(bbMax.X - bbMin.X):0.#}×{(bbMax.Y - bbMin.Y):0.#}×{(bbMax.Z - bbMin.Z):0.#}м · r={rVal:0.#}м",
                    SwatchBrush = CreateFrozenBrush(Color.FromRgb(86, 186, 232)),
                    Element = element
                };
            });

        private void ParseYtypMloDetails(XDocument value)
        {
            foreach (var room in value.Descendants().Where(e => e.Name.LocalName == "rooms").Elements())
            {
                var bbMinEl = Child(room, "bbMin");
                var bbMaxEl = Child(room, "bbMax");
                if (bbMinEl == null || bbMaxEl == null) continue;
                ytypMloRooms.Add(new StructuredSceneBuilder.MloRoomData
                {
                    Name = Text(room, "name") ?? "Room",
                    Min = Vector(bbMinEl),
                    Max = Vector(bbMaxEl)
                });
            }
            foreach (var portal in value.Descendants().Where(e => e.Name.LocalName == "portals").Elements())
            {
                var cornersEl = Child(portal, "corners");
                var pts = ParseVectorBlock(cornersEl?.Value);
                if (pts.Count < 3)
                {
                    foreach (var item in (cornersEl?.Elements() ?? Enumerable.Empty<XElement>()))
                    {
                        if (item.Attribute("x") != null) pts.Add(Vector(item));
                    }
                }
                if (pts.Count >= 3)
                {
                    ytypMloPortals.Add(new StructuredSceneBuilder.MloPortalData { Corners = pts });
                }
            }
        }

        private static IEnumerable<StructuredRow> ParseYbn(XDocument value)
        {
            var rows = new List<StructuredRow>();
            var boundItems = value.Descendants()
                .Where(e => e.Name.LocalName == "Polygons")
                .Select(p => p.Parent)
                .Where(owner => owner != null)
                .Distinct()
                .ToList();

            foreach (var owner in boundItems)
            {
                var vertices = ParseVectorBlock(Child(owner, "Vertices")?.Value);
                var centreNode = Child(owner, "GeometryCenter") ?? Child(owner, "BoxCenter");
                var centre = Vector(centreNode);
                var transform = TryParseCompositeTransform(Child(owner, "CompositeTransform")?.Value);
                var materialCount = Child(owner, "Materials")?.Elements().Count() ?? 0;
                var polygons = Child(owner, "Polygons");
                if (polygons == null) continue;

                foreach (var polygon in polygons.Elements())
                {
                    var polyTag = polygon.Name.LocalName;
                    var matStr = Attr(polygon, "m") ?? Attr(polygon, "material") ?? "0";
                    var matIdx = int.TryParse(matStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mi) ? Math.Max(0, mi) : 0;

                    var vAttrs = polygon.Attributes()
                        .Where(a => a.Name.LocalName.Length >= 2 && a.Name.LocalName[0] == 'v' && int.TryParse(a.Name.LocalName.Substring(1), out _))
                        .OrderBy(a => int.Parse(a.Name.LocalName.Substring(1), CultureInfo.InvariantCulture))
                        .ToList();
                    var singleV = polygon.Attribute("v");
                    if (vAttrs.Count == 0 && singleV != null) vAttrs.Add(singleV);

                    var points = new List<Vec3D>(vAttrs.Count);
                    foreach (var attr in vAttrs)
                    {
                        if (int.TryParse(attr.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var vi) && vi >= 0 && vi < vertices.Count)
                        {
                            var pt = vertices[vi] + centre;
                            if (transform != null) pt = transform.ApplyPoint(pt);
                            points.Add(pt);
                        }
                    }

                    if (polyTag.Equals("Box", StringComparison.OrdinalIgnoreCase) && points.Count >= 4)
                    {
                        var row = PrimitiveRow(polygon, $"Box #{rows.Count}", $"Box · mat {matIdx}", points,
                            $"box, mat={matIdx}, mats={materialCount}");
                        row.PrimitiveKind = "Box";
                        row.MaterialIndex = matIdx;
                        row.SwatchBrush = CreateFrozenBrush(YbnMaterialPalette[matIdx % YbnMaterialPalette.Length]);
                        rows.Add(row);
                    }
                    else if (polyTag.Equals("Capsule", StringComparison.OrdinalIgnoreCase) && points.Count >= 2)
                    {
                        var rad = Math.Max(0.01, Number(Attr(polygon, "radius")));
                        var row = PrimitiveRow(polygon, $"Capsule #{rows.Count}", $"Capsule · r={rad:0.##}м · mat {matIdx}", points,
                            $"capsule r={rad:0.###}, mat={matIdx}");
                        row.PrimitiveKind = "Capsule";
                        row.Radius = rad;
                        row.MaterialIndex = matIdx;
                        row.SwatchBrush = CreateFrozenBrush(Color.FromRgb(74, 198, 152));
                        rows.Add(row);
                    }
                    else if (polyTag.Equals("Cylinder", StringComparison.OrdinalIgnoreCase) && points.Count >= 2)
                    {
                        var rad = Math.Max(0.01, Number(Attr(polygon, "radius")));
                        var row = PrimitiveRow(polygon, $"Cylinder #{rows.Count}", $"Cylinder · r={rad:0.##}м · mat {matIdx}", points,
                            $"cylinder r={rad:0.###}, mat={matIdx}");
                        row.PrimitiveKind = "Cylinder";
                        row.Radius = rad;
                        row.MaterialIndex = matIdx;
                        row.SwatchBrush = CreateFrozenBrush(Color.FromRgb(74, 198, 152));
                        rows.Add(row);
                    }
                    else if (polyTag.Equals("Sphere", StringComparison.OrdinalIgnoreCase) && points.Count >= 1)
                    {
                        var rad = Math.Max(0.02, Number(Attr(polygon, "radius")));
                        var row = PrimitiveRow(polygon, $"Sphere #{rows.Count}", $"Sphere · r={rad:0.##}м · mat {matIdx}", points,
                            $"sphere r={rad:0.###}, mat={matIdx}");
                        row.PrimitiveKind = "Sphere";
                        row.Radius = rad;
                        row.MaterialIndex = matIdx;
                        row.SwatchBrush = CreateFrozenBrush(Color.FromRgb(74, 198, 152));
                        rows.Add(row);
                    }
                    else if (points.Count >= 3)
                    {
                        var row = PrimitiveRow(polygon, $"Triangle #{rows.Count}", $"Triangle · mat {matIdx}", points,
                            $"verts={points.Count}, mat={matIdx}, mats={materialCount}");
                        row.PrimitiveKind = "Triangle";
                        row.MaterialIndex = matIdx;
                        row.SwatchBrush = CreateFrozenBrush(YbnMaterialPalette[matIdx % YbnMaterialPalette.Length]);
                        rows.Add(row);
                    }
                }
            }

            foreach (var bound in value.Descendants().Where(element =>
                (element.Name.LocalName == "Item" || element.Name.LocalName == "Bounds") &&
                element.Attribute("type") != null &&
                Child(element, "Polygons") == null))
            {
                var typeAttr = bound.Attribute("type")?.Value ?? string.Empty;
                if (typeAttr.Equals("Composite", StringComparison.OrdinalIgnoreCase) ||
                    typeAttr.Equals("Geometry", StringComparison.OrdinalIgnoreCase) ||
                    typeAttr.Equals("GeometryBVH", StringComparison.OrdinalIgnoreCase)) continue;
                if (bound.Descendants().Any(e => e.Name.LocalName == "Polygons")) continue;

                var transform = TryParseCompositeTransform(Child(bound, "CompositeTransform")?.Value);
                var matIdx = int.TryParse(Text(bound, "MaterialIndex"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var bmi) ? Math.Max(0, bmi) : 0;
                var minEl = Child(bound, "BoxMin");
                var maxEl = Child(bound, "BoxMax");
                var sphCenterEl = Child(bound, "SphereCenter");
                var sphRad = Number(Text(bound, "SphereRadius"));
                if (minEl == null && maxEl == null && sphCenterEl == null) continue;

                var min = minEl != null ? Vector(minEl) : new Vec3D(-sphRad, -sphRad, -sphRad);
                var max = maxEl != null ? Vector(maxEl) : new Vec3D(sphRad, sphRad, sphRad);
                var center = sphCenterEl != null ? Vector(sphCenterEl) : (min + max) * 0.5;
                if (transform != null)
                {
                    min = transform.ApplyPoint(min);
                    max = transform.ApplyPoint(max);
                    center = transform.ApplyPoint(center);
                }

                var points = new List<Vec3D> { min, max, center };
                var kind = typeAttr.IndexOf("Sphere", StringComparison.OrdinalIgnoreCase) >= 0 ? "BoundSphere"
                    : typeAttr.IndexOf("Capsule", StringComparison.OrdinalIgnoreCase) >= 0 ? "BoundCapsule"
                    : typeAttr.IndexOf("Cylinder", StringComparison.OrdinalIgnoreCase) >= 0 ? "BoundCylinder"
                    : "BoundBox";

                var row = PrimitiveRow(bound, $"{typeAttr} #{rows.Count}", $"Primitive · {typeAttr}", points, $"primitive {typeAttr}, mat={matIdx}");
                row.PrimitiveKind = kind;
                row.BoxMin = new Vec3D(Math.Min(min.X, max.X), Math.Min(min.Y, max.Y), Math.Min(min.Z, max.Z));
                row.BoxMax = new Vec3D(Math.Max(min.X, max.X), Math.Max(min.Y, max.Y), Math.Max(min.Z, max.Z));
                row.HasBoxBounds = true;
                row.Radius = Math.Max(0.05, sphRad);
                row.MaterialIndex = matIdx;
                row.SwatchBrush = kind == "BoundBox"
                    ? CreateFrozenBrush(Color.FromRgb(72, 148, 212))
                    : CreateFrozenBrush(Color.FromRgb(74, 198, 152));
                rows.Add(row);
            }
            return rows;
        }

        private static IEnumerable<StructuredRow> ParseYnv(XDocument value)
        {
            var rows = new List<StructuredRow>();
            var polygons = value.Descendants().FirstOrDefault(element => element.Name.LocalName == "Polygons");
            if (polygons == null) return rows;
            foreach (var item in polygons.Elements().Where(element => element.Name.LocalName == "Item"))
            {
                var points = ParseVectorBlock(Child(item, "Vertices")?.Value);
                if (points.Count < 3) continue;
                var flags = Child(item, "Flags")?.Value?.Trim() ?? string.Empty;
                var links = ParseLines(Child(item, "Edges")?.Value).Count;
                var row = PrimitiveRow(item, "Polygon " + rows.Count, "Navmesh · " + flags, points, "vertices=" + points.Count + ", edges=" + links);
                row.PrimitiveKind = "Triangle";
                row.SwatchBrush = NavmeshSwatchBrush;
                rows.Add(row);
            }
            return rows;
        }

        private static StructuredRow PrimitiveRow(XElement element, string name, string type, List<Vec3D> points, string metadata)
        {
            var x = points.Average(point => point.X);
            var y = points.Average(point => point.Y);
            var z = points.Average(point => point.Z);
            return new StructuredRow
            {
                Name = name,
                Type = type,
                X = x.ToString("0.###", CultureInfo.InvariantCulture),
                Y = y.ToString("0.###", CultureInfo.InvariantCulture),
                Z = z.ToString("0.###", CultureInfo.InvariantCulture),
                XValue = x,
                YValue = y,
                ZValue = z,
                Element = element,
                Points = points,
                Metadata = metadata,
                SummaryLine = $"{type} · {metadata}",
                SwatchBrush = DefaultSwatchBrush
            };
        }

        private IEnumerable<StructuredRow> ParseYpt(XDocument value)
        {
            var emitters = value.Descendants().Where(element => element.Name.LocalName == "EmitterRuleDictionary").Elements()
                .Where(element => Text(element, "Name") != null).GroupBy(element => Text(element, "Name"), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            var effects = value.Descendants().Where(element => element.Name.LocalName == "EffectRuleDictionary").Elements().ToList();
            return effects.Select((element, index) =>
            {
                var effectName = Text(element, "Name") ?? "Effect " + index;
                var emitterNames = element.Descendants().Where(child => child.Name.LocalName == "EmitterRule").Select(child => child.Value.Trim()).Where(name => name.Length > 0).ToList();
                var rules = emitterNames.Where(emitters.ContainsKey).Select(name => emitters[name]).ToList();
                var spawnRates = rules.Select(rule => KeyframeValue(rule, "spawnRateOverTime", "x")).Where(number => number > 0).ToList();
                var lifetimes = rules.Select(rule => KeyframeValue(rule, "particleLife", "x")).Where(number => number > 0).ToList();
                var domain = rules.Select(rule => Text(Child(rule, "CreationDomainObj"), "DomainType")).FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? "Sphere";
                var colourText = element.Descendants().FirstOrDefault(child => child.Name.LocalName == "ColourTintMin")?.Attribute("value")?.Value;

                var color = ParseColour(colourText);
                var summary = $"Эмиттеры: {emitterNames.Count} · {domain}";
                if (ptfxEngine != null && ptfxEngine.Effects.TryGetValue(effectName, out var desc))
                {
                    color = desc.PrimaryColor;
                    var texList = desc.Emitters.Select(e => e.TextureName).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToList();
                    var texLabel = texList.Count > 0 ? string.Join(", ", texList) : "soft";
                    summary = $"{desc.Emitters.Count} эмит. · {desc.Duration:0.##}с · {texLabel}";
                }

                return new StructuredRow
                {
                    Name = effectName,
                    Type = "Particle · " + domain,
                    X = Text(element, "DurationMin") ?? "0",
                    Y = Text(element, "DurationMax") ?? "0",
                    Z = emitterNames.Count.ToString(),
                    Element = element,
                    XValue = Number(Text(element, "DurationMin")),
                    YValue = Number(Text(element, "DurationMax")),
                    ZValue = emitterNames.Count,
                    SpawnRate = spawnRates.Count == 0 ? 8 : spawnRates.Average(),
                    ParticleLife = lifetimes.Count == 0 ? 2 : lifetimes.Average(),
                    ParticleDomain = domain,
                    ParticleColour = color,
                    SwatchBrush = CreateFrozenBrush(color),
                    Metadata = summary,
                    SummaryLine = summary
                };
            });
        }

        private static IEnumerable<StructuredRow> ParseYcd(XDocument value) => value.Descendants().Where(element => element.Name.LocalName == "Clips").Elements().Select((element, index) =>
        {
            var dur = Number(Text(element, "Duration"));
            var tracks = element.Descendants().Count(child => child.Name.LocalName == "AnimationHash");
            return new StructuredRow
            {
                Name = Text(element, "Name", "Hash") ?? "Clip " + index,
                Type = Text(element, "Type") ?? "Animation",
                X = "0",
                Y = Text(element, "Duration") ?? "0",
                Z = tracks.ToString(),
                Element = element,
                YValue = dur,
                ZValue = tracks,
                SummaryLine = $"{dur:0.##}с · треков: {tracks}",
                SwatchBrush = AnimSwatchBrush
            };
        });

        private static StructuredRow Row(XElement element, string name, string type, XElement vector, string extraA = null, string extraB = null)
        {
            string x = Attr(vector, "x"), y = Attr(vector, "y"), z = Attr(vector, "z");
            return new StructuredRow { Name = name, Type = type, X = x ?? extraA ?? "", Y = y ?? extraB ?? "", Z = z ?? "", XValue = Number(x), YValue = Number(y), ZValue = Number(z), Element = element };
        }

        private void ConfigureControls(bool initialLoad = false)
        {
            suppressViewportRedraw = true;
            try
            {
                YbnControlsPanel.Visibility = extension == ".ybn" ? Visibility.Visible : Visibility.Collapsed;
                YmapControlsPanel.Visibility = extension == ".ymap" ? Visibility.Visible : Visibility.Collapsed;
                YtypControlsPanel.Visibility = extension == ".ytyp" ? Visibility.Visible : Visibility.Collapsed;
                YptControlsPanel.Visibility = extension == ".ypt" ? Visibility.Visible : Visibility.Collapsed;
                YnvControlsPanel.Visibility = extension == ".ynv" ? Visibility.Visible : Visibility.Collapsed;
                YcdControlsPanel.Visibility = extension == ".ycd" ? Visibility.Visible : Visibility.Collapsed;
                Ymap3DToggle.Visibility = extension == ".ymap" ? Visibility.Visible : Visibility.Collapsed;

                var hasLayerPanel = extension == ".ybn" || extension == ".ymap" || extension == ".ytyp" || extension == ".ypt" || extension == ".ynv" || extension == ".ycd";
                LayersSectionBorder.Visibility = hasLayerPanel ? Visibility.Visible : Visibility.Collapsed;

                if (extension == ".ytyp")
                {
                    var hasMlo = ytypMloRooms.Count > 0 || ytypMloPortals.Count > 0;
                    YtypMloToggle.Visibility = hasMlo ? Visibility.Visible : Visibility.Collapsed;
                }

                if (extension == ".ybn")
                {
                    var triCount = allRows.Count(r => r.PrimitiveKind == "Triangle");
                    var boxCount = allRows.Count(r => r.PrimitiveKind == "Box" || r.PrimitiveKind == "BoundBox");
                    var capCount = allRows.Count(r => r.PrimitiveKind == "Capsule" || r.PrimitiveKind == "Sphere" || r.PrimitiveKind == "Cylinder" ||
                                                      r.PrimitiveKind == "BoundCapsule" || r.PrimitiveKind == "BoundSphere" || r.PrimitiveKind == "BoundCylinder");
                    YbnTrianglesToggle.Content = $"Треугольники ({triCount:N0})";
                    YbnBoxesToggle.Content = $"Боксы ({boxCount:N0})";
                    YbnCapsulesToggle.Content = $"Капсулы / Сферы ({capCount:N0})";
                    YbnTrianglesToggle.IsEnabled = triCount > 0;
                    YbnBoxesToggle.IsEnabled = boxCount > 0;
                    YbnCapsulesToggle.IsEnabled = capCount > 0;
                }

                if (extension == ".ymap")
                {
                    RebuildYmapLodPills();
                }

                if (initialLoad)
                {
                    // Always keep the Scene Outliner + Part Toggles panel visible; collapse XML inspector on .ybn by default.
                    ToggleListPanelButton.IsChecked = true;
                    ToggleInspectorPanelButton.IsChecked = extension != ".ybn";
                }

                var is3DMode = Is3DModeActive();
                Common3DControlsPanel.Visibility = is3DMode ? Visibility.Visible : Visibility.Collapsed;
                NativeViewport.Visibility = is3DMode ? Visibility.Visible : Visibility.Collapsed;
                VisualizationCanvas.Visibility = is3DMode ? Visibility.Collapsed : Visibility.Visible;

                ApplySidePanelsVisibility();
            }
            finally
            {
                suppressViewportRedraw = false;
            }
        }

        private void RebuildYmapLodPills()
        {
            YmapLodLayersPanel.Children.Clear();
            var groups = allRows.Select(r => r.Type).Where(t => !string.IsNullOrWhiteSpace(t))
                .GroupBy(t => t, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .ToList();
            if (groups.Count <= 1) return;

            var style = (Style)FindResource("TogglePillButton");
            foreach (var g in groups)
            {
                var lodKey = g.Key;
                var pill = new ToggleButton
                {
                    Style = style,
                    Content = $"{lodKey} ({g.Count():N0})",
                    IsChecked = !disabledYmapLods.Contains(lodKey),
                    Padding = new Thickness(7, 2, 7, 2),
                    FontSize = 10,
                    Margin = new Thickness(0, 0, 4, 4),
                    Tag = lodKey
                };
                pill.Click += (s, _) =>
                {
                    if (s is ToggleButton tb && tb.Tag is string key)
                    {
                        if (tb.IsChecked == true) disabledYmapLods.Remove(key);
                        else disabledYmapLods.Add(key);
                        DrawVisualization(preserveCamera: true);
                    }
                };
                YmapLodLayersPanel.Children.Add(pill);
            }
        }

        private void RebuildYptEmitterPills(StructuredRow effectRow)
        {
            var effectName = effectRow?.Name ?? string.Empty;
            if (string.Equals(lastYptEmitterEffectName, effectName, StringComparison.OrdinalIgnoreCase)) return;
            lastYptEmitterEffectName = effectName;
            previewTime = 0;
            disabledYptEmitters.Clear();
            yptSolo = null;
            yptSoloMask = null;
            yptStatistics.Clear();
            YptEmittersPanel.Children.Clear();

            if (ptfxEngine == null || string.IsNullOrWhiteSpace(effectName) || !ptfxEngine.Effects.TryGetValue(effectName, out var desc) || desc.Emitters.Count == 0)
            {
                return;
            }

            yptEmitterCounts = new int[desc.Emitters.Count];
            var style = (Style)FindResource("TogglePillButton");
            for (var index = 0; index < desc.Emitters.Count; index++)
            {
                var em = desc.Emitters[index];
                var layerIndex = index;
                var emName = em.Name;
                var pill = new ToggleButton
                {
                    Style = style,
                    Content = emName,
                    IsChecked = true,
                    Padding = new Thickness(7, 2, 7, 2),
                    FontSize = 10,
                    Margin = new Thickness(0, 0, 4, 4),
                    ToolTip = $"Включить / выключить эмиттер {emName}" + (string.IsNullOrWhiteSpace(em.TextureName) ? "" : $" ({em.TextureName})")
                };
                pill.Click += (_, _) =>
                {
                    if (pill.IsChecked == true) disabledYptEmitters.Remove(layerIndex);
                    else disabledYptEmitters.Add(layerIndex);
                    DrawVisualization(preserveCamera: true);
                };
                var solo = new ToggleButton
                {
                    Style = style, Content = "S", FontSize = 9, Padding = new Thickness(5, 2, 5, 2),
                    Margin = new Thickness(0, 0, 8, 4), ToolTip = "Solo · " + emName, Tag = layerIndex
                };
                solo.Click += (_, _) =>
                {
                    yptSolo = solo.IsChecked == true ? layerIndex : null;
                    yptSoloMask = yptSolo == null ? null : Enumerable.Range(0, desc.Emitters.Count).Where(i => i != layerIndex).ToHashSet();
                    foreach (var panel in YptEmittersPanel.Children.OfType<StackPanel>())
                        if (panel.Children[1] is ToggleButton { Tag: int otherIndex } other) other.IsChecked = otherIndex == yptSolo;
                    DrawVisualization(preserveCamera: true);
                };
                var stats = new TextBlock { FontSize = 9, Margin = new Thickness(2, 0, 0, 4), VerticalAlignment = VerticalAlignment.Center };
                stats.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                stats.ToolTip = $"Время жизни {em.LifeMin:0.##}–{em.LifeMax:0.##} с";
                yptStatistics.Add(stats);
                var line = new StackPanel { Orientation = Orientation.Horizontal };
                line.Children.Add(pill);
                line.Children.Add(solo);
                line.Children.Add(stats);
                YptEmittersPanel.Children.Add(line);
            }
        }

        private bool Is3DModeActive() =>
            extension == ".ybn" ||
            extension == ".ynv" ||
            extension == ".ytyp" ||
            extension == ".ypt" ||
            extension == ".ycd" ||
            (extension == ".ymap" && Ymap3DToggle?.IsChecked != false);

        private void ApplySidePanelsVisibility()
        {
            var showList = ToggleListPanelButton?.IsChecked != false;
            var showInsp = ToggleInspectorPanelButton?.IsChecked != false;
            LeftListColumn.Width = showList ? new GridLength(308) : new GridLength(0);
            LeftSplitterColumn.Width = showList ? new GridLength(3) : new GridLength(0);
            RightInspectorColumn.Width = showInsp ? new GridLength(290) : new GridLength(0);
            RightSplitterColumn.Width = showInsp ? new GridLength(3) : new GridLength(0);
        }

        private void SidePanelsToggle_Changed(object sender, RoutedEventArgs e) => ApplySidePanelsVisibility();

        private void ViewportOption_Changed(object sender, RoutedEventArgs e)
        {
            if (suppressViewportRedraw) return;
            DrawVisualization(preserveCamera: true);
        }

        private void GridToggle_Changed(object sender, RoutedEventArgs e)
        {
            isGridVisible = GridAxesToggle?.IsChecked != false;
            renderer?.SetGrid(isGridVisible);
        }

        private void YmapMode_Changed(object sender, RoutedEventArgs e)
        {
            if (suppressViewportRedraw) return;
            var is3D = Is3DModeActive();
            Common3DControlsPanel.Visibility = is3D ? Visibility.Visible : Visibility.Collapsed;
            NativeViewport.Visibility = is3D ? Visibility.Visible : Visibility.Collapsed;
            VisualizationCanvas.Visibility = is3D ? Visibility.Collapsed : Visibility.Visible;
            DrawVisualization(preserveCamera: false);
        }

        private void FocusSelected_Click(object sender, RoutedEventArgs e)
        {
            if (!Is3DModeActive() || !(ItemsList.SelectedItem is StructuredRow row)) return;
            renderer?.FocusPoint(row.RendererCenter, extension == ".ymap" ? 28f : null);
        }

        private void ResetCamera_Click(object sender, RoutedEventArgs e)
        {
            if (!Is3DModeActive()) return;
            renderer?.Focus();
        }

        private void ItemVisibility_Click(object sender, RoutedEventArgs e)
        {
            if (suppressViewportRedraw) return;
            UpdateItemsCountBadge();
            DrawVisualization(preserveCamera: true);
        }

        private void ShowAllItems_Click(object sender, RoutedEventArgs e)
        {
            var current = (ItemsList.ItemsSource as IEnumerable<StructuredRow> ?? allRows).ToList();
            foreach (var r in current) r.IsVisible = true;
            UpdateItemsCountBadge();
            DrawVisualization(preserveCamera: true);
        }

        private void HideAllItems_Click(object sender, RoutedEventArgs e)
        {
            var current = (ItemsList.ItemsSource as IEnumerable<StructuredRow> ?? allRows).ToList();
            foreach (var r in current) r.IsVisible = false;
            UpdateItemsCountBadge();
            DrawVisualization(preserveCamera: true);
        }

        private void UpdateItemsCountBadge()
        {
            if (ItemsCountBadge == null) return;
            var list = (ItemsList.ItemsSource as IEnumerable<StructuredRow> ?? allRows).ToList();
            var vis = list.Count(r => r.IsVisible);
            ItemsCountBadge.Text = vis == list.Count ? list.Count.ToString("N0") : $"{vis:N0}/{list.Count:N0}";
        }

        private void DrawVisualization(bool preserveCamera = true)
        {
            var rows = (ItemsList.ItemsSource as IEnumerable<StructuredRow> ?? allRows).ToList();
            if (Is3DModeActive())
            {
                if (extension == ".ybn") DrawYbn3D(rows, preserveCamera);
                else if (extension == ".ymap") DrawYmap3D(rows, preserveCamera);
                else if (extension == ".ytyp") DrawYtyp3D(rows, preserveCamera);
                else if (extension == ".ynv") DrawNavmesh3D(rows, preserveCamera);
                else if (extension == ".ypt") DrawYpt3D(rows, preserveCamera);
                else if (extension == ".ycd") DrawYcd3D(rows, preserveCamera);
                return;
            }

            if (VisualizationCanvas.ActualWidth < 10 || VisualizationCanvas.ActualHeight < 10) return;
            VisualizationCanvas.Children.Clear();
            if (extension == ".ycd") DrawTimeline(rows);
            else if (extension == ".ymap") DrawYmap2D(rows);
            else DrawGenericSummary(rows);
        }

        private static List<StructuredSceneBuilder.SceneItemInput> ToInputs(IReadOnlyList<StructuredRow> rows, StructuredRow selected)
        {
            var list = new List<StructuredSceneBuilder.SceneItemInput>(rows.Count);
            for (var i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                list.Add(new StructuredSceneBuilder.SceneItemInput
                {
                    Tag = r,
                    Name = r.Name,
                    Type = r.Type,
                    IsVisible = r.IsVisible,
                    IsSelected = ReferenceEquals(r, selected),
                    PrimitiveKind = r.PrimitiveKind,
                    MaterialIndex = r.MaterialIndex,
                    Pos = new Vec3D(r.XValue, r.YValue, r.ZValue),
                    RotX = r.RotX,
                    RotY = r.RotY,
                    RotZ = r.RotZ,
                    RotW = r.RotW,
                    Scale = r.Scale,
                    ScaleZ = r.ScaleZ,
                    Radius = r.Radius,
                    HasBoxBounds = r.HasBoxBounds,
                    BoxMin = r.BoxMin,
                    BoxMax = r.BoxMax,
                    Points = r.Points,
                    SetRendererCenter = c => r.RendererCenter = c
                });
            }
            return list;
        }

        private void DrawYbn3D(IReadOnlyList<StructuredRow> rows, bool preserveCamera)
        {
            var showTris = YbnTrianglesToggle?.IsChecked != false;
            var showBoxes = YbnBoxesToggle?.IsChecked != false;
            var showCaps = YbnCapsulesToggle?.IsChecked != false;
            var showWire = YbnWireframeToggle?.IsChecked == true;
            var byMat = YbnMaterialsToggle?.IsChecked != false;

            renderer.ClearParticleBatches();
            var scene = StructuredSceneBuilder.BuildYbnScene(
                ToInputs(rows, ItemsList.SelectedItem as StructuredRow),
                showTris, showBoxes, showCaps, showWire, byMat, YbnMaterialPalette, out var count);
            renderer.SetScene(scene, preserveCamera);
            renderer.SetWireframe(isWireframe);
            ViewportHint.Text = count > 0
                ? $"3D коллизия YBN · показано {count:N0} · ЛКМ: орбита · ПКМ/СКМ: сдвиг · Колесо: зум"
                : "Все элементы скрыты — включите слои или элементы слева";
        }

        private void DrawYmap3D(IReadOnlyList<StructuredRow> rows, bool preserveCamera)
        {
            var filtered = disabledYmapLods.Count == 0
                ? rows
                : rows.Where(r => !disabledYmapLods.Contains(r.Type ?? string.Empty)).ToList();

            var selected = ItemsList.SelectedItem as StructuredRow;
            renderer.ClearParticleBatches();
            var scene = StructuredSceneBuilder.BuildYmapScene(
                ToInputs(filtered, selected),
                ymapHasExtents, ymapEntitiesMin, ymapEntitiesMax,
                YmapEntitiesToggle?.IsChecked != false,
                YmapExtentsToggle?.IsChecked != false,
                YmapHeadingToggle?.IsChecked != false,
                out var count);
            renderer.SetScene(scene, preserveCamera);
            var selText = selected != null ? $" · {selected.Name}" : string.Empty;
            ViewportHint.Text = $"3D карта YMAP · объектов {count:N0}{selText} · ЛКМ: орбита · ПКМ/СКМ: сдвиг · Колесо: зум";
        }

        private void DrawYtyp3D(IReadOnlyList<StructuredRow> rows, bool preserveCamera)
        {
            var selected = ItemsList.SelectedItem as StructuredRow ?? rows.FirstOrDefault();
            renderer.ClearParticleBatches();
            var scene = StructuredSceneBuilder.BuildYtypScene(
                ToInputs(rows, selected),
                ytypMloRooms, ytypMloPortals,
                YtypGalleryToggle?.IsChecked != false,
                YtypAabbToggle?.IsChecked != false,
                YtypSphereToggle?.IsChecked != false,
                YtypMloToggle?.IsChecked != false,
                out var count);
            renderer.SetScene(scene, preserveCamera);
            ViewportHint.Text = selected != null
                ? $"3D YTYP · {selected.Name} · показано {count:N0} · ЛКМ: орбита · ПКМ/СКМ: сдвиг · Колесо: зум"
                : $"3D YTYP · архетипов {rows.Count:N0}";
        }

        private void DrawNavmesh3D(IReadOnlyList<StructuredRow> rows, bool preserveCamera)
        {
            renderer.ClearParticleBatches();
            var scene = StructuredSceneBuilder.BuildYnvScene(
                ToInputs(rows, ItemsList.SelectedItem as StructuredRow),
                YnvPolysToggle?.IsChecked != false,
                YnvWireframeToggle?.IsChecked == true,
                out var count);
            renderer.SetScene(scene, preserveCamera);
            ViewportHint.Text = $"3D navmesh · полигонов {count:N0} · ЛКМ: орбита · ПКМ/СКМ: сдвиг · Колесо: зум";
        }

        private void DrawYpt3D(IReadOnlyList<StructuredRow> rows, bool preserveCamera)
        {
            var selected = (ItemsList.SelectedItem as StructuredRow) ?? rows.FirstOrDefault(r => r.IsVisible) ?? rows.FirstOrDefault();
            if (selected != null) RebuildYptEmitterPills(selected);

            PtfxPreviewEngine.PtfxEffectDescriptor desc = null;
            if (selected != null && ptfxEngine != null)
            {
                ptfxEngine.Effects.TryGetValue(selected.Name, out desc);
            }

            var guidesScene = StructuredSceneBuilder.BuildYptGuidesScene(
                desc,
                yptSoloMask ?? disabledYptEmitters,
                YptDomainToggle?.IsChecked == true,
                YptOriginToggle?.IsChecked == true);
            renderer.SetScene(guidesScene, preserveCamera);
            lastYptUiUpdate = 0;
            RenderYptParticlesFrame(selected, desc);
        }

        private void RenderYptParticlesFrame(StructuredRow explicitSelected = null, PtfxPreviewEngine.PtfxEffectDescriptor explicitDesc = null)
        {
            var selected = explicitSelected ?? (ItemsList.SelectedItem as StructuredRow) ?? allRows.FirstOrDefault(r => r.IsVisible) ?? allRows.FirstOrDefault();
            if (selected == null || !selected.IsVisible)
            {
                renderer.SetParticleBatches(Array.Empty<NativeModelRenderer.ParticleRenderBatch>());
                ViewportHint.Text = "Эффект скрыт или не выбран";
                return;
            }

            var showParticles = YptParticlesToggle?.IsChecked != false;
            if (ptfxEngine != null &&
                ptfxEngine.BuildFrame(selected.Name, previewTime, yptSoloMask ?? disabledYptEmitters, showParticles, out var batches, out var activeCount, yptEmitterCounts))
            {
                renderer.SetParticleBatches(batches);
                var tick = Environment.TickCount64;
                if (!playing || tick - lastYptUiUpdate >= 125)
                {
                    lastYptUiUpdate = tick;
                    var desc = explicitDesc ?? (ptfxEngine.Effects.TryGetValue(selected.Name, out var effect) ? effect : null);
                    var activeEmitters = yptEmitterCounts.Count(count => count > 0);
                    ViewportHint.Text = $"PTFX 3D · {selected.Name} · активных эмиттеров {activeEmitters}/{desc?.Emitters.Count ?? 0} · частиц {activeCount}";
                    for (var i = 0; i < yptStatistics.Count; i++)
                        yptStatistics[i].Text = i < yptEmitterCounts.Length ? yptEmitterCounts[i].ToString() : "0";
                }
                return;
            }

            // XML-only fallback if binary YptFile payload wasn't present
            var fallback = new List<NativeModelRenderer.ParticleRenderBatch>();
            if (showParticles)
            {
                var c = selected.ParticleColour;
                var linColor = new Vector4(MathF.Pow(c.R / 255f, 2.2f), MathF.Pow(c.G / 255f, 2.2f), MathF.Pow(c.B / 255f, 2.2f), 0.85f);
                var life = Math.Max(0.4, selected.ParticleLife);
                var n = Math.Clamp((int)Math.Ceiling(selected.SpawnRate * life), 8, 90);
                var list = new List<NativeModelRenderer.ParticleBillboard>(n);
                for (var i = 0; i < n; i++)
                {
                    var u = (float)((previewTime / life + i / (double)n) % 1.0);
                    var angle = i * 2.399f + (float)previewTime * 0.4f;
                    var rad = (selected.ParticleDomain.IndexOf("Box", StringComparison.OrdinalIgnoreCase) >= 0 ? 0.45f : 0.75f) * u;
                    var pos = new Vector3(MathF.Cos(angle) * rad, 0.85f + u * 1.1f - u * u * 0.6f, MathF.Sin(angle) * rad);
                    var col = new Vector4(linColor.X, linColor.Y, linColor.Z, MathF.Sin(u * MathF.PI));
                    list.Add(new NativeModelRenderer.ParticleBillboard(pos, 0.25f, 0.25f, angle, col, new Vector4(0, 0, 1, 1)));
                }
                fallback.Add(new NativeModelRenderer.ParticleRenderBatch { TextureKey = "__soft_glow__", TexturePixels = null, Additive = false, Billboards = list });
            }
            renderer.SetParticleBatches(fallback);
            ViewportHint.Text = $"PTFX 3D · {selected.Name} · частиц {fallback.Sum(b => b.Billboards.Count)}";
        }

        private static readonly Matrix4x4 YUpToGtaMatrix = new Matrix4x4(
            1f, 0f, 0f, 0f,
            0f, 0f, 1f, 0f,
            0f, -1f, 0f, 0f,
            0f, 0f, 0f, 1f);

        private static readonly Matrix4x4 GtaToYUpMatrix = new Matrix4x4(
            1f, 0f, 0f, 0f,
            0f, 0f, -1f, 0f,
            0f, 1f, 0f, 0f,
            0f, 0f, 0f, 1f);

        private async Task TryAutoLoadCompanionVehicleModelForYcdAsync(CancellationToken token)
        {
            if (ycdVehicleDiscoveryAttempted) return;
            ycdVehicleDiscoveryAttempted = true;
            try
            {
                var ycdStem = Path.GetFileNameWithoutExtension(sourcePath ?? string.Empty);
                var carStem = ycdStem.StartsWith("va_", StringComparison.OrdinalIgnoreCase) ? ycdStem.Substring(3) : ycdStem;
                if (string.IsNullOrWhiteSpace(carStem)) return;

                string resolvedYftPath = null;
                if (!string.IsNullOrWhiteSpace(sourceArchivePath) && File.Exists(sourceArchivePath))
                {
                    var hits = await VehicleTuningService.SearchArchiveEntriesAsync(sourceArchivePath, token);
                    var yftHits = hits
                        .Where(h => !h.IsDirectory && h.Name.EndsWith(".yft", StringComparison.OrdinalIgnoreCase) &&
                                    h.Path.IndexOf("_mods.rpf", StringComparison.OrdinalIgnoreCase) < 0)
                        .OrderByDescending(h => h.Name.Equals(carStem + "_hi.yft", StringComparison.OrdinalIgnoreCase))
                        .ThenByDescending(h => h.Name.Equals(carStem + ".yft", StringComparison.OrdinalIgnoreCase))
                        .ThenByDescending(h => h.Name.IndexOf(carStem, StringComparison.OrdinalIgnoreCase) >= 0)
                        .ThenByDescending(h => h.Path.IndexOf("vehicles.rpf", StringComparison.OrdinalIgnoreCase) >= 0)
                        .ToList();

                    if (yftHits.Count > 0)
                    {
                        var chosen = yftHits[0];
                        var cacheDir = CacheManager.ForSource("YcdVehicleModel", sourcePath);
                        resolvedYftPath = await VehicleTuningService.ExtractEntryToCacheAsync(sourceArchivePath, chosen.Path, cacheDir, token);
                        if (!string.IsNullOrEmpty(resolvedYftPath))
                        {
                            var chosenDir = Path.GetDirectoryName(resolvedYftPath);
                            var chosenStem = Path.GetFileNameWithoutExtension(chosen.Name);
                            if (chosenStem.EndsWith("_hi", StringComparison.OrdinalIgnoreCase))
                            {
                                chosenStem = chosenStem.Substring(0, chosenStem.Length - 3);
                            }
                            foreach (var ytdHit in hits.Where(h => !h.IsDirectory &&
                                                                   h.Name.EndsWith(".ytd", StringComparison.OrdinalIgnoreCase) &&
                                                                   (h.Name.Equals(chosenStem + "+hi.ytd", StringComparison.OrdinalIgnoreCase) ||
                                                                    h.Name.Equals(chosenStem + ".ytd", StringComparison.OrdinalIgnoreCase) ||
                                                                    h.Name.StartsWith(carStem, StringComparison.OrdinalIgnoreCase))).Take(4))
                            {
                                var pYtd = await VehicleTuningService.ExtractEntryToCacheAsync(sourceArchivePath, ytdHit.Path, cacheDir, token);
                                if (!string.IsNullOrEmpty(pYtd) && File.Exists(pYtd) && !string.IsNullOrEmpty(chosenDir))
                                {
                                    var siblingTarget = Path.Combine(chosenDir, Path.GetFileName(pYtd));
                                    if (!string.Equals(Path.GetFullPath(pYtd), Path.GetFullPath(siblingTarget), StringComparison.OrdinalIgnoreCase) &&
                                        !File.Exists(siblingTarget))
                                    {
                                        Directory.CreateDirectory(chosenDir);
                                        File.Copy(pYtd, siblingTarget, overwrite: false);
                                    }
                                }
                            }
                        }
                    }
                }

                if (string.IsNullOrEmpty(resolvedYftPath) || !File.Exists(resolvedYftPath))
                {
                    var dir = Path.GetDirectoryName(sourcePath);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    {
                        resolvedYftPath = Directory.EnumerateFiles(dir, "*.yft")
                            .OrderByDescending(f => Path.GetFileName(f).Equals(carStem + "_hi.yft", StringComparison.OrdinalIgnoreCase))
                            .ThenByDescending(f => Path.GetFileName(f).Equals(carStem + ".yft", StringComparison.OrdinalIgnoreCase))
                            .FirstOrDefault(f => Path.GetFileName(f).IndexOf(carStem, StringComparison.OrdinalIgnoreCase) >= 0);
                    }
                }

                if (string.IsNullOrEmpty(resolvedYftPath) || !File.Exists(resolvedYftPath) || token.IsCancellationRequested) return;

                var scene = await Task.Run(() => InProcessModelSceneLoader.LoadOrGetCached(resolvedYftPath, null, out _, token), token);
                if (scene == null || scene.Meshes.Count == 0 || token.IsCancellationRequested) return;

                var yftData = await Task.Run(() => File.ReadAllBytes(resolvedYftPath), token);
                Skeleton carSkel = null;
                if (yftData.Length >= 16)
                {
                    RpfResourceFileEntry entry;
                    if (BitConverter.ToUInt32(yftData, 0) == 0x37435352)
                    {
                        entry = RpfFile.CreateResourceFileEntry(ref yftData, 0);
                        yftData = ResourceBuilder.Decompress(yftData);
                    }
                    else
                    {
                        entry = new RpfResourceFileEntry();
                    }
                    entry.Name = Path.GetFileName(resolvedYftPath);
                    entry.NameLower = entry.Name.ToLowerInvariant();
                    var yft = new YftFile();
                    yft.Load(yftData, entry);
                    carSkel = yft.Fragment?.Drawable?.Skeleton?.Clone();
                }

                attachedVehicleScene = scene;
                attachedVehicleSkeleton = carSkel;
                attachedVehicleBindInvGta.Clear();
                attachedVehicleMeshBoneTags.Clear();

                if (carSkel?.Bones?.Items != null)
                {
                    carSkel.ResetBoneTransforms();
                    var boneTagByName = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
                    foreach (var b in carSkel.Bones.Items)
                    {
                        if (b == null) continue;
                        var m = new Matrix4x4(
                            b.AnimTransform.M11, b.AnimTransform.M12, b.AnimTransform.M13, 0f,
                            b.AnimTransform.M21, b.AnimTransform.M22, b.AnimTransform.M23, 0f,
                            b.AnimTransform.M31, b.AnimTransform.M32, b.AnimTransform.M33, 0f,
                            b.AnimTransform.M41, b.AnimTransform.M42, b.AnimTransform.M43, 1f);
                        if (Matrix4x4.Invert(m, out var inv))
                        {
                            attachedVehicleBindInvGta[b.Tag] = inv;
                        }
                        if (!string.IsNullOrWhiteSpace(b.Name))
                        {
                            boneTagByName[b.Name] = b.Tag;
                        }
                    }

                    for (var mi = 0; mi < scene.Meshes.Count; mi++)
                    {
                        var bn = scene.Meshes[mi].BoneName;
                        if (string.IsNullOrWhiteSpace(bn)) continue;
                        if (boneTagByName.TryGetValue(bn, out var tag))
                        {
                            attachedVehicleMeshBoneTags[mi] = tag;
                        }
                    }
                }
            }
            catch
            {
            }
        }

        private void RenderVehicleYcdFrame()
        {
            if (ycdEngine == null || attachedVehicleScene == null || attachedVehicleSkeleton?.BonesMap == null || renderer == null) return;
            var selected = (ItemsList.SelectedItem as StructuredRow) ?? visibleRows.FirstOrDefault();
            if (selected == null || selected.ClipIndex < 0 || selected.ClipIndex >= ycdEngine.Clips.Count) return;

            var clipDesc = ycdEngine.Clips[selected.ClipIndex];
            var anim = clipDesc.PrimaryAnimation;
            if (anim == null) return;

            var dur = Math.Max(0.1f, clipDesc.Duration);
            var t = clipDesc.StartTime + (float)(previewTime % dur);
            if (!YcdPreviewEngine.EvaluateAnimationAtTime(anim, attachedVehicleSkeleton, t)) return;

            var animatedBoneTags = new HashSet<uint>();
            var boneItems = anim.BoneIds?.data_items;
            if (boneItems != null)
            {
                for (var bi = 0; bi < boneItems.Length; bi++) animatedBoneTags.Add(boneItems[bi].BoneId);
            }

            var updates = new List<(int MeshIndex, Matrix4x4 LocalTransform)>();
            foreach (var kv in attachedVehicleMeshBoneTags)
            {
                if (!animatedBoneTags.Contains(kv.Value)) continue;
                if (!attachedVehicleSkeleton.BonesMap.TryGetValue((ushort)kv.Value, out var bone) || bone == null) continue;
                if (!attachedVehicleBindInvGta.TryGetValue(kv.Value, out var bindInv)) continue;

                var animGta = new Matrix4x4(
                    bone.AnimTransform.M11, bone.AnimTransform.M12, bone.AnimTransform.M13, 0f,
                    bone.AnimTransform.M21, bone.AnimTransform.M22, bone.AnimTransform.M23, 0f,
                    bone.AnimTransform.M31, bone.AnimTransform.M32, bone.AnimTransform.M33, 0f,
                    bone.AnimTransform.M41, bone.AnimTransform.M42, bone.AnimTransform.M43, 1f);
                var deltaGta = bindInv * animGta;
                var deltaYUp = YUpToGtaMatrix * deltaGta * GtaToYUpMatrix;
                updates.Add((kv.Key, deltaYUp));
            }
            if (updates.Count > 0)
            {
                renderer.SetMultipleMeshTransforms(updates);
            }
        }

        private void DrawYcd3D(IReadOnlyList<StructuredRow> rows, bool preserveCamera)
        {
            if (ycdEngine == null) return;
            var selected = (ItemsList.SelectedItem as StructuredRow) ?? rows.FirstOrDefault();

            if (attachedVehicleScene != null)
            {
                if (!ycdSceneInitialized)
                {
                    ycdSceneInitialized = true;
                    renderer.ClearParticleBatches();
                    renderer.SetAnimation(null);
                    renderer.SetSkeleton(false);
                    renderer.SetScene(attachedVehicleScene, preserveCamera: false);
                    renderer.SetGrid(isGridVisible);
                }

                if (selected != null)
                {
                    if (selected.ClipIndex != lastRenderedYcdClipIndex)
                    {
                        lastRenderedYcdClipIndex = selected.ClipIndex;
                        previewTime = 0;
                    }
                    RenderVehicleYcdFrame();
                    DetailsText.Text = $"Clip: {selected.Name}\nType: {selected.Type}\nDuration: {selected.YValue:0.###}с\n{selected.Metadata}";
                    ViewportHint.Text = $"Авто 3D YCD · {selected.Name} · {selected.SummaryLine} · ЛКМ: орбита";
                }
                else
                {
                    ViewportHint.Text = $"Авто 3D YCD · клипов: {rows.Count:N0}";
                }
                return;
            }

            if (ycdEngine.IsVehicleAnimation)
            {
                if (!ycdSceneInitialized)
                {
                    ycdSceneInitialized = true;
                    renderer.ClearParticleBatches();
                    renderer.SetAnimation(null);
                    renderer.SetSkeleton(false);
                    renderer.SetGrid(isGridVisible);
                }
                if (selected != null)
                {
                    DetailsText.Text = $"Clip: {selected.Name}\nType: {selected.Type}\nDuration: {selected.YValue:0.###}с\n{selected.Metadata}";
                }
                ViewportHint.Text = selected != null
                    ? $"Авто-анимация YCD · {selected.Name} (нажмите «Привязать к модели», чтобы выбрать авто вручную)"
                    : $"Авто-анимация YCD · клипов: {rows.Count:N0}";
                return;
            }

            if (selected != null && selected.ClipIndex >= 0 && (!ycdSceneInitialized || selected.ClipIndex != lastRenderedYcdClipIndex))
            {
                lastRenderedYcdClipIndex = selected.ClipIndex;
                var animClip = ycdEngine.BuildAnimationClip(selected.ClipIndex);
                if (animClip != null)
                {
                    var poseScene = YcdPreviewEngine.BuildSceneFromClipPose(animClip);
                    renderer.ClearParticleBatches();
                    renderer.SetScene(poseScene, preserveCamera: ycdSceneInitialized && preserveCamera);
                    ycdSceneInitialized = true;
                    renderer.SetAnimation(animClip);
                    renderer.SetAnimationPlaying(playing);
                }
                renderer.SetSkeleton(YcdSkeletonToggle?.IsChecked != false);
                renderer.SetGrid(isGridVisible);
                DetailsText.Text = $"Clip: {selected.Name}\nType: {selected.Type}\nDuration: {selected.YValue:0.###}с\n{selected.Metadata}";
            }
            else if (!ycdSceneInitialized)
            {
                ycdSceneInitialized = true;
                renderer.ClearParticleBatches();
                renderer.SetScene(ycdEngine.BuildInitialSkeletonScene(), preserveCamera: false);
                renderer.SetSkeleton(YcdSkeletonToggle?.IsChecked != false);
                renderer.SetGrid(isGridVisible);
            }

            ViewportHint.Text = selected != null
                ? $"3D Скелет · {selected.Name} · {selected.SummaryLine} · ЛКМ: орбита"
                : $"3D Скелет YCD · клипов: {rows.Count:N0}";
        }

        private void YcdSkeletonToggle_Changed(object sender, RoutedEventArgs e)
        {
            renderer?.SetSkeleton(YcdSkeletonToggle?.IsChecked != false);
        }

        private async void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!ReferenceEquals(e.OriginalSource, MainTabs) || xmlLoaded) return;
            if (MainTabs.SelectedIndex >= 1)
            {
                await EnsureXmlLoadedAsync(rebuildTreeAndRows: false);
            }
        }

        private void DrawGenericSummary(IReadOnlyList<StructuredRow> rows)
        {
            VisualizationCanvas.Children.Clear();
            var title = new TextBlock { Text = rows.Count.ToString("N0") + " записей", FontSize = 24, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("Text") };
            Canvas.SetLeft(title, 28); Canvas.SetTop(title, 56); VisualizationCanvas.Children.Add(title);
            var y = 104d;
            foreach (var group in rows.GroupBy(row => row.Type ?? "Record").OrderByDescending(group => group.Count()).ThenBy(group => group.Key).Take(14))
            {
                var label = new TextBlock { Text = group.Key + "  ·  " + group.Count().ToString("N0"), FontSize = 13, Foreground = (Brush)FindResource("Muted") };
                Canvas.SetLeft(label, 30); Canvas.SetTop(label, y); VisualizationCanvas.Children.Add(label); y += 26;
            }
            ViewportHint.Text = "Структура документа · " + rows.Count.ToString("N0") + " элементов";
        }

        private void DrawYmap2D(IReadOnlyList<StructuredRow> rows)
        {
            var visibleRows = rows.Where(r => r.IsVisible && !disabledYmapLods.Contains(r.Type ?? string.Empty)).ToList();
            if (visibleRows.Count == 0 && !ymapHasExtents) return;
            var width = VisualizationCanvas.ActualWidth;
            var height = VisualizationCanvas.ActualHeight;
            var pts = visibleRows.Select(r => new Vec3D(r.XValue, r.YValue, r.ZValue)).ToList();
            if (ymapHasExtents) { pts.Add(ymapEntitiesMin); pts.Add(ymapEntitiesMax); }
            if (pts.Count == 0) return;

            var minX = pts.Min(p => p.X); var maxX = pts.Max(p => p.X);
            var minY = pts.Min(p => p.Y); var maxY = pts.Max(p => p.Y);
            var spanX = Math.Max(4.0, maxX - minX);
            var spanY = Math.Max(4.0, maxY - minY);
            var scale = Math.Min((width - 80) / spanX, (height - 100) / spanY);
            var cx = (minX + maxX) * 0.5;
            var cy = (minY + maxY) * 0.5;
            Point ToScreen(double wx, double wy) => new Point(width * 0.5 + (wx - cx) * scale, height * 0.5 - (wy - cy) * scale);

            var gridBrush = new SolidColorBrush(Color.FromArgb(40, 140, 160, 190));
            for (var i = 1; i < 10; i++)
            {
                var gx = width * i / 10.0;
                var gy = height * i / 10.0;
                VisualizationCanvas.Children.Add(new Line { X1 = gx, Y1 = 0, X2 = gx, Y2 = height, Stroke = gridBrush, StrokeThickness = 1 });
                VisualizationCanvas.Children.Add(new Line { X1 = 0, Y1 = gy, X2 = width, Y2 = gy, Stroke = gridBrush, StrokeThickness = 1 });
            }

            if (ymapHasExtents && YmapExtentsToggle?.IsChecked != false)
            {
                var p0 = ToScreen(ymapEntitiesMin.X, ymapEntitiesMax.Y);
                var p1 = ToScreen(ymapEntitiesMax.X, ymapEntitiesMin.Y);
                var rect = new Rectangle
                {
                    Width = Math.Max(2, p1.X - p0.X),
                    Height = Math.Max(2, p1.Y - p0.Y),
                    Stroke = new SolidColorBrush(Color.FromRgb(64, 192, 224)),
                    StrokeThickness = 1.4,
                    StrokeDashArray = new DoubleCollection { 5, 3 },
                    Fill = new SolidColorBrush(Color.FromArgb(16, 64, 192, 224))
                };
                Canvas.SetLeft(rect, p0.X); Canvas.SetTop(rect, p0.Y);
                VisualizationCanvas.Children.Add(rect);
            }

            var showLabels = visibleRows.Count <= 80;
            foreach (var row in visibleRows.Take(15000))
            {
                var p = ToScreen(row.XValue, row.YValue);
                var selected = ReferenceEquals(row, ItemsList.SelectedItem);
                if (YmapHeadingToggle?.IsChecked != false)
                {
                    var len = selected ? 18.0 : 11.0;
                    var dir = new Line
                    {
                        X1 = p.X, Y1 = p.Y,
                        X2 = p.X - Math.Sin(row.Heading) * len, Y2 = p.Y - Math.Cos(row.Heading) * len,
                        Stroke = selected ? Brushes.Gold : new SolidColorBrush(Color.FromRgb(110, 225, 165)),
                        StrokeThickness = selected ? 2.4 : 1.4
                    };
                    VisualizationCanvas.Children.Add(dir);
                }
                var sz = selected ? 10.0 : 6.0;
                var marker = new Rectangle
                {
                    Width = sz, Height = sz, RadiusX = 2, RadiusY = 2,
                    Fill = selected ? Brushes.Gold : new SolidColorBrush(Color.FromRgb(76, 175, 240)),
                    Stroke = new SolidColorBrush(Color.FromRgb(16, 20, 28)), StrokeThickness = 1,
                    ToolTip = row.Name + " · " + row.Metadata
                };
                Canvas.SetLeft(marker, p.X - sz * 0.5); Canvas.SetTop(marker, p.Y - sz * 0.5);
                VisualizationCanvas.Children.Add(marker);

                if (showLabels || selected)
                {
                    var label = new TextBlock
                    {
                        Text = row.Name,
                        FontSize = selected ? 10.5 : 9.5,
                        FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
                        Foreground = selected ? Brushes.Gold : (Brush)FindResource("TextSecondary")
                    };
                    Canvas.SetLeft(label, p.X + sz * 0.5 + 4); Canvas.SetTop(label, p.Y - 7);
                    VisualizationCanvas.Children.Add(label);
                }
            }
            ViewportHint.Text = $"2D карта YMAP · объектов: {visibleRows.Count:N0} · охват {spanX:0.#}×{spanY:0.#} м";
        }

        private void DrawTimeline(IReadOnlyList<StructuredRow> rows)
        {
            var selected = ItemsList.SelectedItem as StructuredRow ?? rows.FirstOrDefault();
            if (selected == null) return;
            var duration = Math.Max(.033, selected.YValue);
            var width = VisualizationCanvas.ActualWidth - 40;
            var tracks = Math.Max(1, (int)selected.ZValue);
            for (var index = 0; index < tracks; index++)
            {
                var rectangle = new Rectangle { Width = width * (.35 + (index % 5) * .12), Height = 12, Fill = index % 2 == 0 ? Brushes.SteelBlue : Brushes.MediumPurple, Opacity = .75 };
                Canvas.SetLeft(rectangle, 20 + (index % 3) * 7); Canvas.SetTop(rectangle, 60 + index * 17); VisualizationCanvas.Children.Add(rectangle);
            }
            var marker = new Rectangle { Width = 2, Height = Math.Max(40, tracks * 17), Fill = Brushes.Gold };
            Canvas.SetLeft(marker, 20 + width * ((previewTime % duration) / duration)); Canvas.SetTop(marker, 50); VisualizationCanvas.Children.Add(marker);
            ViewportHint.Text = $"Clip timeline · {selected.Name} · {duration:0.##}с";
        }

        private void ItemsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ItemsList.SelectedItem is StructuredRow row)
            {
                if (row.Element != null)
                {
                    DetailsText.Text = row.Element.ToString(SaveOptions.None);
                }
                else
                {
                    DetailsText.Text = $"{row.Name}\n{row.Type}\n{row.Metadata}";
                }
                PopulateTypedEditor(row);
            }
            else
            {
                typedRow = null;
                TypedEditorPanel.Visibility = Visibility.Collapsed;
                TypedHintText.Text = "Выберите объект для редактирования";
            }
            previewTime = 0;
            DrawVisualization(preserveCamera: true);
        }

        private void ItemsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (e.OriginalSource is DependencyObject d)
            {
                for (var cur = d; cur != null; cur = VisualTreeHelper.GetParent(cur))
                {
                    if (cur is ToggleButton) return;
                }
            }
            FocusSelected_Click(sender, e);
        }

        private static bool RowMatchesQuery(StructuredRow row, string query) =>
            row != null &&
            ((row.Name?.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0 ||
             (row.Type?.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0);

        private void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            var query = FilterBox.Text.Trim();
            visibleRows.Clear();
            foreach (var row in allRows)
            {
                if (string.IsNullOrEmpty(query) || RowMatchesQuery(row, query))
                {
                    visibleRows.Add(row);
                }
            }
            UpdateItemsCountBadge();
            DrawVisualization(preserveCamera: true);
        }

        private void Play_Click(object sender, RoutedEventArgs e)
        {
            playing = !playing;
            PlayButton.Content = playing ? "❚❚ Пауза" : "▶ Превью";
            if (extension == ".ycd")
            {
                renderer?.SetAnimationPlaying(playing);
            }
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (Keyboard.FocusedElement is TextBoxBase) return;
            if (!Is3DModeActive()) return;

            if (e.Key == Key.G)
            {
                isGridVisible = !isGridVisible;
                GridAxesToggle.IsChecked = isGridVisible;
                renderer?.SetGrid(isGridVisible);
                e.Handled = true;
            }
            else if (e.Key == Key.F || (e.Key == Key.W && extension == ".ybn"))
            {
                isWireframe = !isWireframe;
                if (YbnWireframeToggle != null) YbnWireframeToggle.IsChecked = isWireframe;
                if (YnvWireframeToggle != null) YnvWireframeToggle.IsChecked = isWireframe;
                renderer?.SetWireframe(isWireframe);
                e.Handled = true;
            }
            else if (e.Key == Key.R || e.Key == Key.Home)
            {
                renderer?.Focus();
                e.Handled = true;
            }
            else if (e.Key == Key.D1 || e.Key == Key.NumPad1) { renderer?.SetStandardView("front"); e.Handled = true; }
            else if (e.Key == Key.D2 || e.Key == Key.NumPad2) { renderer?.SetStandardView("side"); e.Handled = true; }
            else if (e.Key == Key.D3 || e.Key == Key.NumPad3) { renderer?.SetStandardView("top"); e.Handled = true; }
            else if (e.Key == Key.D0 || e.Key == Key.NumPad0) { renderer?.SetStandardView("iso"); e.Handled = true; }
        }

        private void AttachModel_Click(object sender, RoutedEventArgs e)
        {
            if (extension != ".ycd") return;
            var dialog = new OpenFileDialog { Title = "Выберите модель для animation clip", Filter = "GTA models|*.ydd;*.ydr;*.yft|All files|*.*" };
            if (dialog.ShowDialog(this) != true) return;
            var clip = ItemsList.SelectedItem as StructuredRow;
            new ModelViewerWindow(dialog.FileName, Path.GetFileName(dialog.FileName), dialog.FileName, sourcePath, clip?.Name) { Owner = this }.Show();
        }

        private void VisualizationCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => DrawVisualization(preserveCamera: true);
        private void DocumentTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e) { if (e.NewValue is TreeViewItem item && item.Tag is XElement element) DetailsText.Text = element.ToString(SaveOptions.None); }
        private async void ExportXml_Click(object sender, RoutedEventArgs e)
        {
            if (!xmlLoaded) await EnsureXmlLoadedAsync(rebuildTreeAndRows: false);
            if (!File.Exists(xmlPath)) return;
            var dialog = new SaveFileDialog { Filter = "XML|*.xml", FileName = Path.GetFileName(sourcePath) + ".xml" };
            if (dialog.ShowDialog(this) != true) return;
            if (document == null && new FileInfo(xmlPath).Length > 3 * 1024 * 1024)
            {
                File.Copy(xmlPath, dialog.FileName, true);
            }
            else
            {
                File.WriteAllText(dialog.FileName, XmlEditor.Text, new UTF8Encoding(false));
            }
        }

        private void PopulateTypedEditor(StructuredRow row)
        {
            typedRow = null;
            var isYmap = extension == ".ymap";
            var isYtyp = extension == ".ytyp";
            var isYnv = extension == ".ynv";
            var isYbn = extension == ".ybn";
            var isYcd = extension == ".ycd";
            var editable = isYmap || isYtyp || isYnv || isYbn || isYcd;
            if (!editable || row?.Element == null)
            {
                TypedEditorPanel.Visibility = Visibility.Collapsed;
                TypedHintText.Text = "Выберите объект для редактирования";
                return;
            }

            typedRow = row;
            TypedEditorPanel.Visibility = Visibility.Visible;
            YmapRotationPanel.Visibility = isYmap ? Visibility.Visible : Visibility.Collapsed;
            YmapScaleZPanel.Visibility = isYmap ? Visibility.Visible : Visibility.Collapsed;
            YnvEditorPanel.Visibility = isYnv ? Visibility.Visible : Visibility.Collapsed;
            YbnEditorPanel.Visibility = isYbn ? Visibility.Visible : Visibility.Collapsed;
            YcdEditorPanel.Visibility = isYcd ? Visibility.Visible : Visibility.Collapsed;
            var commonTransform = isYmap || isYtyp;
            TypedNameBox.Visibility = commonTransform ? Visibility.Visible : Visibility.Collapsed;
            TypedPosXBox.Visibility = commonTransform ? Visibility.Visible : Visibility.Collapsed;
            TypedPosYBox.Visibility = commonTransform ? Visibility.Visible : Visibility.Collapsed;
            TypedPosZBox.Visibility = commonTransform ? Visibility.Visible : Visibility.Collapsed;
            TypedLodBox.Visibility = commonTransform ? Visibility.Visible : Visibility.Collapsed;
            TypedRadiusBox.Visibility = commonTransform ? Visibility.Visible : Visibility.Collapsed;
            TypedRadiusLabel.Visibility = commonTransform ? Visibility.Visible : Visibility.Collapsed;
            TypedHintText.Text = isYmap
                ? "YMAP entity · изменения попадут в XML и доступны для сборки файла"
                : isYtyp
                    ? "YTYP archetype · изменения попадут в XML и доступны для сборки файла"
                    : isYnv
                        ? "YNV polygon · flags и вершины сохраняются через Core XML builder"
                        : isYbn
                            ? "YBN collision · material index сохраняется через Core XML builder"
                            : "YCD clip · имя и длительность сохраняются через Core XML builder";
            if (isYnv)
            {
                YnvFlagsBox.Text = Text(row.Element, "Flags") ?? string.Empty;
                YnvVerticesBox.Text = Child(row.Element, "Vertices")?.Value?.Trim() ?? string.Empty;
            }
            else if (isYbn)
            {
                YbnMaterialBox.Text = Attr(row.Element, "m") ?? Attr(row.Element, "material") ?? Text(row.Element, "MaterialIndex") ?? "0";
            }
            else if (isYcd)
            {
                YcdNameBox.Text = Text(row.Element, "Name", "Hash") ?? row.Name;
                YcdDurationBox.Text = Text(row.Element, "Duration") ?? row.Y?.ToString() ?? "0";
            }
            if (!commonTransform) return;
            TypedRadiusLabel.Text = isYmap ? "Scale XY" : "Bounding radius";
            TypedNameBox.Text = isYmap
                ? (Text(row.Element, "archetypeName", "name", "hash") ?? row.Name)
                : (Text(row.Element, "name", "assetName") ?? row.Name);
            var position = isYmap ? Child(row.Element, "position") : Child(row.Element, "bsCentre");
            TypedPosXBox.Text = Attr(position, "x") ?? row.XValue.ToString("0.###", CultureInfo.InvariantCulture);
            TypedPosYBox.Text = Attr(position, "y") ?? row.YValue.ToString("0.###", CultureInfo.InvariantCulture);
            TypedPosZBox.Text = Attr(position, "z") ?? row.ZValue.ToString("0.###", CultureInfo.InvariantCulture);
            var rotation = Child(row.Element, "rotation");
            TypedRotXBox.Text = Attr(rotation, "x") ?? "0";
            TypedRotYBox.Text = Attr(rotation, "y") ?? "0";
            TypedRotZBox.Text = Attr(rotation, "z") ?? "0";
            TypedRotWBox.Text = Attr(rotation, "w") ?? "1";
            TypedLodBox.Text = Text(row.Element, "lodDist") ?? string.Empty;
            TypedRadiusBox.Text = isYmap ? (Text(row.Element, "scaleXY") ?? "1") : (Text(row.Element, "bsRadius") ?? string.Empty);
            TypedScaleZBox.Text = Text(row.Element, "scaleZ") ?? "1";
        }

        private void ApplyTyped_Click(object sender, RoutedEventArgs e)
        {
            if (typedRow?.Element == null) return;
            if (!string.Equals(XmlEditor.Text, parsedXmlText, StringComparison.Ordinal))
            {
                TypedHintText.Text = "XML изменён. Сначала нажмите «Обновить просмотр из XML», затем выберите объект и повторите правку.";
                StatusText.Text = "Правка инспектора не применена: сначала обновите просмотр из изменённого XML.";
                return;
            }
            if (extension == ".ynv")
            {
                if (!TryParseByteArray(YnvFlagsBox.Text, 7, out var flags))
                {
                    TypedHintText.Text = "Ошибка: Flags должны содержать ровно 7 байт (0..255)"; return;
                }
                if (flags[6] > 1)
                {
                    TypedHintText.Text = "Ошибка: седьмой байт Flags может быть только 0 или 1"; return;
                }
                if (!TryParseVectorLines(YnvVerticesBox.Text, out var vertices) || vertices.Count < 3)
                {
                    TypedHintText.Text = "Ошибка: требуется минимум 3 конечные вершины формата x, y, z"; return;
                }
                SetRawTextChild(typedRow.Element, "Flags", string.Join(" ", flags));
                SetRawTextChild(typedRow.Element, "Vertices", string.Join(Environment.NewLine, vertices.Select(FormatVectorLine)));
                RefreshStructuredView(typedRow);
                TypedHintText.Text = "Изменения YNV применены к XML. Нажмите «Собрать файл…» для сохранения обратно.";
                return;
            }
            if (extension == ".ybn")
            {
                if (!uint.TryParse(YbnMaterialBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var material))
                {
                    TypedHintText.Text = "Ошибка: Material index должен быть целым числом"; return;
                }
                if (typedRow.Element.Attribute("m") != null)
                    typedRow.Element.SetAttributeValue("m", material.ToString(CultureInfo.InvariantCulture));
                else if (typedRow.Element.Attribute("material") != null)
                    typedRow.Element.SetAttributeValue("material", material.ToString(CultureInfo.InvariantCulture));
                else if (Child(typedRow.Element, "MaterialIndex") != null)
                    SetScalarChild(typedRow.Element, "MaterialIndex", material.ToString(CultureInfo.InvariantCulture));
                else
                    typedRow.Element.SetAttributeValue("m", material.ToString(CultureInfo.InvariantCulture));
                RefreshStructuredView(typedRow);
                TypedHintText.Text = "Изменения YBN применены к XML. Нажмите «Собрать файл…» для сохранения обратно.";
                return;
            }
            if (extension == ".ycd")
            {
                var clipName = YcdNameBox.Text.Trim();
                if (clipName.Length == 0) { TypedHintText.Text = "Ошибка: имя клипа не должно быть пустым"; return; }
                if (!TryNumber(YcdDurationBox.Text, out var duration) || duration < 0)
                {
                    TypedHintText.Text = "Ошибка: длительность должна быть конечным числом не меньше нуля"; return;
                }
                SetTextChild(typedRow.Element, "Name", clipName);
                SetScalarChild(typedRow.Element, "Duration", FormatNumber(duration));
                RefreshStructuredView(typedRow);
                TypedHintText.Text = "Изменения YCD применены к XML. Нажмите «Собрать файл…» для сохранения обратно.";
                return;
            }
            if (extension != ".ymap" && extension != ".ytyp") return;
            var name = TypedNameBox.Text.Trim();
            if (name.Length == 0) { TypedHintText.Text = "Ошибка: имя не должно быть пустым"; return; }
            if (!TryNumber(TypedPosXBox.Text, out var x) || !TryNumber(TypedPosYBox.Text, out var y) || !TryNumber(TypedPosZBox.Text, out var z))
            {
                TypedHintText.Text = "Ошибка: координаты должны быть конечными числами"; return;
            }
            if (!TryNumber(TypedLodBox.Text, out var lod))
            {
                TypedHintText.Text = "Ошибка: LOD distance должен быть конечным числом"; return;
            }
            if (!TryNumber(TypedRadiusBox.Text, out var radius))
            {
                TypedHintText.Text = "Ошибка: масштаб/радиус должен быть конечным числом"; return;
            }
            var rx = 0d; var ry = 0d; var rz = 0d; var rw = 1d; var scaleZ = 1d;
            if (extension == ".ymap")
            {
                if (!TryNumber(TypedRotXBox.Text, out rx) || !TryNumber(TypedRotYBox.Text, out ry) || !TryNumber(TypedRotZBox.Text, out rz) || !TryNumber(TypedRotWBox.Text, out rw))
                {
                    TypedHintText.Text = "Ошибка: все четыре компонента rotation должны быть конечными числами"; return;
                }
                if (rx == 0 && ry == 0 && rz == 0 && rw == 0)
                {
                    TypedHintText.Text = "Ошибка: нулевой quaternion не задаёт вращение"; return;
                }
                if (!TryNumber(TypedScaleZBox.Text, out scaleZ))
                {
                    TypedHintText.Text = "Ошибка: Scale Z должен быть конечным числом"; return;
                }
            }

            if (extension == ".ymap")
            {
                SetTextChild(typedRow.Element, "archetypeName", name);
                var position = EnsureChild(typedRow.Element, "position"); SetAttr(position, "x", x); SetAttr(position, "y", y); SetAttr(position, "z", z);
                var rotation = EnsureChild(typedRow.Element, "rotation");
                SetAttr(rotation, "x", rx); SetAttr(rotation, "y", ry); SetAttr(rotation, "z", rz); SetAttr(rotation, "w", rw);
                SetScalarChild(typedRow.Element, "lodDist", FormatNumber(lod)); SetScalarChild(typedRow.Element, "scaleXY", FormatNumber(radius)); SetScalarChild(typedRow.Element, "scaleZ", FormatNumber(scaleZ));
            }
            else
            {
                SetTextChild(typedRow.Element, "name", name);
                var centre = EnsureChild(typedRow.Element, "bsCentre"); SetAttr(centre, "x", x); SetAttr(centre, "y", y); SetAttr(centre, "z", z);
                SetScalarChild(typedRow.Element, "lodDist", FormatNumber(lod)); SetScalarChild(typedRow.Element, "bsRadius", FormatNumber(radius));
            }
            RefreshStructuredView(typedRow);
            TypedHintText.Text = "Изменения применены к XML. Нажмите «Собрать файл…» для сохранения обратно.";
        }

        private void RefreshStructuredView(StructuredRow previous)
        {
            var selectedIndex = Math.Max(0, allRows.IndexOf(previous));
            XmlEditor.Text = document?.ToString() ?? XmlEditor.Text;
            parsedXmlText = XmlEditor.Text;
            DocumentTree.Items.Clear();
            if (document?.Root != null) DocumentTree.Items.Add(BuildNode(document.Root, 0));
            RebuildParsedData();
            ConfigureControls(initialLoad: false);
            if (allRows.Count > 0) ItemsList.SelectedIndex = Math.Min(selectedIndex, allRows.Count - 1);
            DrawVisualization(preserveCamera: true);
        }

        private static XElement EnsureChild(XElement parent, string name)
        {
            var child = Child(parent, name); if (child != null) return child;
            child = new XElement(parent.Name.Namespace + name); parent.Add(child); return child;
        }
        private static void SetTextChild(XElement parent, string name, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var child = EnsureChild(parent, name);
            var valueAttribute = child.Attribute("value");
            if (valueAttribute != null) valueAttribute.Value = value;
            else child.Value = value;
        }
        private static void SetRawTextChild(XElement parent, string name, string value)
        {
            var child = EnsureChild(parent, name);
            child.Attribute("value")?.Remove();
            child.Value = value ?? string.Empty;
        }

        private static bool TryParseByteArray(string text, int expectedCount, out List<byte> values)
        {
            values = new List<byte>();
            var tokens = (text ?? string.Empty).Split(new[] { ' ', '\t', '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length != expectedCount) return false;
            foreach (var token in tokens)
            {
                var normalized = token.Trim();
                byte value;
                if (normalized.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                {
                    if (!byte.TryParse(normalized.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value)) return false;
                }
                else if (!byte.TryParse(normalized, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return false;
                values.Add(value);
            }
            return true;
        }

        private static bool TryParseVectorLines(string text, out List<Vec3D> vectors)
        {
            vectors = new List<Vec3D>();
            var lines = (text ?? string.Empty).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                var tokens = line.Split(new[] { ',', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length < 3 || !TryNumber(tokens[0], out var x) || !TryNumber(tokens[1], out var y) || !TryNumber(tokens[2], out var z)) return false;
                vectors.Add(new Vec3D(x, y, z));
            }
            return vectors.Count > 0;
        }

        private static string FormatVectorLine(Vec3D value) =>
            string.Format(CultureInfo.InvariantCulture, "{0}, {1}, {2}", FormatNumber(value.X), FormatNumber(value.Y), FormatNumber(value.Z));
        private static void SetScalarChild(XElement parent, string name, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var child = EnsureChild(parent, name);
            child.SetAttributeValue("value", value);
            child.Value = string.Empty;
        }
        private static void SetAttr(XElement element, string name, double value) => element.SetAttributeValue(name, FormatNumber(value));
        private static bool TryNumber(string value, out double result)
        {
            var parsed = double.TryParse(value?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out result) ||
                double.TryParse(value?.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out result);
            return parsed && !double.IsNaN(result) && !double.IsInfinity(result) && result >= -float.MaxValue && result <= float.MaxValue;
        }
        private static string FormatNumber(double value) => value.ToString("G9", CultureInfo.InvariantCulture);

        private void ReparseXml_Click(object sender, RoutedEventArgs e)
        {
            try { var previous = typedRow; document = XDocument.Parse(XmlEditor.Text); RefreshStructuredView(previous); StatusText.Text = "XML корректен · " + allRows.Count + " объектов"; }
            catch (Exception ex) { StatusText.Text = "XML error: " + ex.Message; }
        }

        private async void BuildBinary_Click(object sender, RoutedEventArgs e)
        {
            SaveFileDialog dialog = null;
            if (saveCallback == null)
            {
                dialog = new SaveFileDialog { Filter = "GTA V file|*" + extension + "|All files|*.*", FileName = Path.GetFileName(sourcePath) };
                if (dialog.ShowDialog(this) != true) return;
            }
            var outputDirectory = Path.Combine(Path.GetTempPath(), "RpfExplorerWpf", "XmlBuild", Guid.NewGuid().ToString("N"));
            try
            {
                XDocument.Parse(XmlEditor.Text); File.WriteAllText(xmlPath, XmlEditor.Text, new UTF8Encoding(false)); Directory.CreateDirectory(outputDirectory); StatusText.Text = "Сборка " + extension.ToUpperInvariant() + "…";
                var cliArguments = new List<string> { "convert-xml", xmlPath, outputDirectory, "--json" };
                RpfCliContext.FromSettings(ExplorerSettings.Current)?.AppendArguments(cliArguments);
                var start = new ProcessStartInfo { FileName = ConverterExecutable.Cli, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var value in cliArguments) start.ArgumentList.Add(value);
                using var process = Process.Start(start) ?? throw new InvalidOperationException("rpfcli не запущен"); var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync(); await process.WaitForExitAsync(); if (process.ExitCode != 0) throw new InvalidOperationException((await stderr).Trim());
                using var json = JsonDocument.Parse(await stdout); var converted = json.RootElement.GetProperty("converted").GetString(); if (string.IsNullOrWhiteSpace(converted) || !File.Exists(converted)) throw new InvalidDataException("CLI не вернул собранный файл");
                if (saveCallback != null)
                {
                    await saveCallback(converted);
                    StatusText.Text = "Файл собран и сохранён обратно в архив";
                }
                else
                {
                    File.Copy(converted, dialog.FileName, true);
                    StatusText.Text = "Файл собран: " + dialog.FileName;
                }
            }
            catch (Exception ex) { StatusText.Text = "Build error: " + ex.Message; }
            finally { try { if (Directory.Exists(outputDirectory)) Directory.Delete(outputDirectory, true); } catch { } }
        }

        private static TreeViewItem BuildNode(XElement element, int depth) { var node = new TreeViewItem { Header = element.Name.LocalName + (element.Attribute("name") != null ? " · " + element.Attribute("name")?.Value : string.Empty), Tag = element, IsExpanded = depth < 2 }; if (depth < 6) foreach (var child in element.Elements().Take(500)) node.Items.Add(BuildNode(child, depth + 1)); return node; }
        private static XElement Child(XElement element, string name) => element?.Elements().FirstOrDefault(child => string.Equals(child.Name.LocalName, name, StringComparison.OrdinalIgnoreCase));
        private static string Text(XElement element, params string[] names) { foreach (var name in names) { var child = Child(element, name); if (child != null) return child.Attribute("value")?.Value ?? child.Value; } return null; }
        private static string Attr(XElement element, string name) => element?.Attributes().FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))?.Value;
        private static double Number(string value) => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result) ? result : 0;
        private static double KeyframeValue(XElement rule, string propertyName, string component)
        {
            var property = rule.Descendants().FirstOrDefault(element => element.Name.LocalName == "Item" &&
                (Text(element, "Name") ?? string.Empty).IndexOf(propertyName, StringComparison.OrdinalIgnoreCase) >= 0);
            var value = property?.Descendants().FirstOrDefault(element => element.Name.LocalName == "KeyframeValue");
            return Number(Attr(value, component));
        }
        private static Color ParseColour(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return Color.FromRgb(220, 220, 220);
            var text = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? value.Substring(2) : value;
            if (!uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var argb)) return Color.FromRgb(220, 220, 220);
            return Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
        }
        private static Vec3D Vector(XElement element) => new Vec3D(Number(Attr(element, "x")), Number(Attr(element, "y")), Number(Attr(element, "z")));
        private static List<string> ParseLines(string text) => (text ?? string.Empty).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
        private static List<Vec3D> ParseVectorBlock(string text)
        {
            var result = new List<Vec3D>();
            foreach (var line in ParseLines(text))
            {
                var values = line.Split(new[] { ',', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (values.Length >= 3) result.Add(new Vec3D(Number(values[0]), Number(values[1]), Number(values[2])));
            }
            return result;
        }

        private static Matrix4x3Value TryParseCompositeTransform(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var tokens = text.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 16) return null;
            var m = new double[16];
            for (var i = 0; i < 16; i++)
            {
                if (!double.TryParse(tokens[i], NumberStyles.Float, CultureInfo.InvariantCulture, out m[i])) return null;
            }
            if (Math.Abs(m[0] - 1) < 1e-6 && Math.Abs(m[5] - 1) < 1e-6 && Math.Abs(m[10] - 1) < 1e-6 &&
                Math.Abs(m[1]) < 1e-6 && Math.Abs(m[2]) < 1e-6 && Math.Abs(m[4]) < 1e-6 && Math.Abs(m[6]) < 1e-6 &&
                Math.Abs(m[8]) < 1e-6 && Math.Abs(m[9]) < 1e-6 &&
                Math.Abs(m[12]) < 1e-6 && Math.Abs(m[13]) < 1e-6 && Math.Abs(m[14]) < 1e-6)
            {
                return null;
            }
            return new Matrix4x3Value(m);
        }

        private static string ViewerName(string ext) => ext == ".ymap" ? "Map Entity Viewer" : ext == ".ytyp" ? "Archetype Viewer" : ext == ".ybn" ? "Collision Viewer" : ext == ".ynv" ? "Navmesh Viewer" : ext == ".ypt" ? "Particle Viewer" : ext == ".ycd" ? "Animation Browser" :
            ext == ".ymt" ? "Metadata Viewer" : ext == ".ymf" ? "Manifest Viewer" : ext == ".pso" ? "PSO Viewer" : ext == ".cut" ? "Cutscene Viewer" : ext == ".rel" ? "Audio REL Viewer" : ext == ".fxc" ? "Shader Container Viewer" :
            ext == ".ywr" ? "Waypoint Recording Viewer" : ext == ".yvr" ? "Vehicle Recording Viewer" : ext == ".ynd" ? "Path Node Viewer" : ext == ".yed" ? "Expression Dictionary Viewer" : ext == ".yld" ? "Cloth Dictionary Viewer" :
            ext == ".yfd" ? "Frame Filter Viewer" : ext == ".mrf" ? "Motion Network Viewer" : ext == ".ypdb" ? "Pose Matcher Viewer" : ext == ".dat" ? "GTA Data Viewer" : "GTA Data Viewer";
        private static async Task RunHostAsync(params string[] args) { var exe = args.Length > 1 ? ConverterExecutable.ForStructuredFile(args[1]) : ConverterExecutable.Modern; using var process = Process.Start(new ProcessStartInfo { FileName = exe, UseShellExecute = false, CreateNoWindow = true, Arguments = string.Join(" ", args.Select(value => "\"" + value.Replace("\"", "\\\"") + "\"")) }); if (process == null) throw new InvalidOperationException("Converter не запущен"); await process.WaitForExitAsync(); if (process.ExitCode != 0) throw new InvalidOperationException("Converter: " + process.ExitCode); }

        private sealed class StructuredRow : INotifyPropertyChanged
        {
            private bool isVisible = true;

            public event PropertyChangedEventHandler PropertyChanged;

            public bool IsVisible
            {
                get => isVisible;
                set
                {
                    if (isVisible == value) return;
                    isVisible = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsVisible)));
                }
            }

            public int ClipIndex { get; set; } = -1;
            public string Name { get; set; } = string.Empty;
            public string Type { get; set; } = string.Empty;
            public string X { get; set; } = string.Empty;
            public string Y { get; set; } = string.Empty;
            public string Z { get; set; } = string.Empty;
            public double XValue { get; set; }
            public double YValue { get; set; }
            public double ZValue { get; set; }
            public XElement Element { get; set; }
            public List<Vec3D> Points { get; set; } = new List<Vec3D>();
            public string Metadata { get; set; } = string.Empty;
            public string SummaryLine { get; set; } = string.Empty;
            public Brush SwatchBrush { get; set; } = DefaultSwatchBrush;
            public Vector3 RendererCenter { get; set; }
            public double Heading { get; set; }
            public double RotX { get; set; }
            public double RotY { get; set; }
            public double RotZ { get; set; }
            public double RotW { get; set; } = 1.0;
            public double Scale { get; set; } = 1.0;
            public double ScaleZ { get; set; } = 1.0;
            public double LodDist { get; set; }
            public double Radius { get; set; } = 1.0;
            public bool HasBoxBounds { get; set; }
            public Vec3D BoxMin { get; set; }
            public Vec3D BoxMax { get; set; }
            public string PrimitiveKind { get; set; } = string.Empty;
            public int MaterialIndex { get; set; }
            public double SpawnRate { get; set; } = 8;
            public double ParticleLife { get; set; } = 2;
            public string ParticleDomain { get; set; } = "Sphere";
            public Color ParticleColour { get; set; } = Colors.White;
        }

        private sealed class Matrix4x3Value
        {
            private readonly double[] m;
            public Matrix4x3Value(double[] m) => this.m = m;
            public Vec3D ApplyPoint(Vec3D p) => new Vec3D(
                p.X * m[0] + p.Y * m[4] + p.Z * m[8] + m[12],
                p.X * m[1] + p.Y * m[5] + p.Z * m[9] + m[13],
                p.X * m[2] + p.Y * m[6] + p.Z * m[10] + m[14]);
        }
    }
}
