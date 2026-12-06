using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CodeWalker.RpfExplorer.WpfPrototype.Rendering;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class ModelViewerWindow : Window
    {
        private string extractedPath;
        private readonly string displayName;
        private readonly string sourcePath;
        private readonly Func<string, Task> saveCallback;
        private readonly Func<Action<string>, CancellationToken, Task<string>> asyncPreparePath;
        internal Func<CancellationToken, byte[]> ReadArchiveModel { get; init; }
        internal Func<CancellationToken, Task> PrepareArchiveTextures { get; init; }
        private string sceneDirectory;
        private long fileSizeBytes;
        private readonly string detectedPedSlot;
        private readonly Stopwatch openTimer = Stopwatch.StartNew();
        private NativeModelRenderer renderer;
        private NativeModelScene baseScene;
        private NativeModelScene currentScene;
        private bool gridVisible = true;
        private bool skeletonVisible;
        private bool wireframe;
        private string animationYcdPath;
        private bool animationPlaying = true;
        private bool updatingTimeline;
        private bool updatingLightingUi;
        private string activeLightingMode = "Studio";
        private bool pedVisible;
        private string activePedGender;
        private string activeBackdropMode = "graphite";
        private int pedSwitchVersion;
        private readonly string startupYcd;
        private readonly string startupClip;
        private readonly string sourceArchivePath;
        private readonly Dictionary<string, NumericsVector3> vehiclePartPivots = new Dictionary<string, NumericsVector3>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, float> vehiclePartTargets = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, float> vehiclePartCurrent = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (VehicleModOption Option, List<NativeMesh> Meshes)> equippedVehicleMods =
            new Dictionary<string, (VehicleModOption Option, List<NativeMesh> Meshes)>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> equippedVehicleModOrder = new List<string>();
        private readonly Dictionary<string, List<NativeMesh>> cachedTuningModMeshes =
            new Dictionary<string, List<NativeMesh>>(StringComparer.OrdinalIgnoreCase);
        private readonly List<ComboBox> modCategoryComboBoxes = new List<ComboBox>();
        private DispatcherTimer vehicleAnimTimer;
        private bool resumeVehicleAnimation;
        private readonly DrawingSurface nativeViewport;
        private VehicleTuningPackage vehicleTuningPackage;
        private bool bootIsSideHinged;
        private float wheelSteerDegrees;
        private float wheelSpinRadians;
        private bool wheelSpinEnabled;
        private bool hitboxesVisible;
        private bool updatingModSelectors;
        private bool suppressGeometryCheckboxEvents;
        private readonly Dictionary<string, (WeaponAttachmentOption Option, List<NativeMesh> Meshes)> equippedWeaponAttachments =
            new Dictionary<string, (WeaponAttachmentOption Option, List<NativeMesh> Meshes)>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<NativeMesh>> cachedWeaponAttachmentMeshes =
            new Dictionary<string, List<NativeMesh>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> weaponAttachmentCategoryVersions =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> extractedCompanionWeaponYtdDirs =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool companionWeaponYtdsExtracted;
        private readonly List<ComboBox> weaponAttachmentComboBoxes = new List<ComboBox>();
        private WeaponAttachmentPackage weaponAttachmentPackage;
        private WeaponPedAnimationController weaponPedController;
        private string activeWeaponStanceKey = "aim";
        private int weaponCompositionVersion;
        private bool weaponPedAnimPlaying = true;
        private string activePedLocomotionKey = "ped_idle";
        private bool pedLocomotionPlaying = true;
        private readonly List<ClothingYtdOption> clothingYtdOptions = new List<ClothingYtdOption>();
        private string activePreferredYtdPath;
        private bool updatingClothingYtdUi;
        private int clothingYtdSwitchVersion;
        private Task clothingYtdDiscoveryTask = Task.CompletedTask;
        private readonly Stopwatch weaponRenderStopwatch = Stopwatch.StartNew();
        private Task weaponDiscoveryTask = Task.CompletedTask;
        private readonly TaskCompletionSource<bool> sceneReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<ModelViewerLoadProfile> firstFrameReady = new TaskCompletionSource<ModelViewerLoadProfile>(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenSource loadCancellation = new CancellationTokenSource();

        internal ModelViewerLoadProfile LastLoadProfile { get; private set; }
        internal WeaponAttachmentPackage CurrentWeaponPackage => weaponAttachmentPackage;
        internal Task WaitForWeaponDiscoveryAsync() => weaponDiscoveryTask ?? Task.CompletedTask;
        internal Task WaitForClothingYtdDiscoveryAsync() => clothingYtdDiscoveryTask ?? Task.CompletedTask;
        internal IReadOnlyList<ClothingYtdOption> GetClothingYtdOptionsForTest() => clothingYtdOptions;

        public ModelViewerWindow(
            string extractedPath,
            string displayName,
            string sourcePath,
            string startupYcd = null,
            string startupClip = null,
            Func<string, Task> saveCallback = null,
            string sourceArchivePath = null,
            Func<Action<string>, CancellationToken, Task<string>> asyncPreparePath = null)
        {
            InitializeComponent();
            var workArea = SystemParameters.WorkArea;
            if (workArea.Width > 100 && workArea.Height > 100)
            {
                Width = Math.Min(Width, workArea.Width * 0.94);
                Height = Math.Min(Height, workArea.Height * 0.94);
            }
            nativeViewport = new DrawingSurface();
            renderer = new NativeModelRenderer(nativeViewport, renderOnDemand: true);
            ViewAxes.AxisSelected += axis => renderer?.AlignToViewAxis(axis);
            this.extractedPath = extractedPath;
            this.displayName = string.IsNullOrWhiteSpace(displayName) ? Path.GetFileName(extractedPath ?? "Model") : displayName;
            this.sourcePath = sourcePath;
            this.saveCallback = saveCallback;
            this.asyncPreparePath = asyncPreparePath;
            this.startupYcd = startupYcd;
            this.startupClip = startupClip;
            this.sourceArchivePath = sourceArchivePath;
            sceneDirectory = Path.Combine(CacheManager.ForSource("ModelViewer", !string.IsNullOrWhiteSpace(extractedPath) ? extractedPath : (sourcePath ?? this.displayName)), "v7");
            fileSizeBytes = !string.IsNullOrWhiteSpace(extractedPath) && File.Exists(extractedPath) ? new FileInfo(extractedPath).Length : 0L;
            activePedGender = FreemodePedService.DetectGenderHint(sourcePath, this.displayName);
            detectedPedSlot = FreemodePedService.DetectComponentSlot(this.displayName);

            Title = this.displayName + " — Model Viewer";
            RootTreeItem.Header = this.displayName;
            FooterModelNameText.Text = this.displayName;
            FooterSizeText.Text = fileSizeBytes > 0 ? FormatSize(fileSizeBytes) : "—";
            FooterVerticesText.Text = "— vertices";
            FooterTrianglesText.Text = "— triangles";
            StatusText.Text = "Загрузка модели…";

            var appSettings = ExplorerSettings.Current;
            gridVisible = appSettings.ModelShowGrid;
            skeletonVisible = appSettings.ModelShowSkeleton;
            wireframe = appSettings.ModelWireframe;
            GridToggleButton.IsChecked = gridVisible;
            renderer.SetGrid(gridVisible);
            if (SkeletonToggleButton != null) SkeletonToggleButton.IsChecked = skeletonVisible;
            renderer.SetSkeleton(skeletonVisible);
            renderer.SetBounds(appSettings.ModelShowBounds);
            renderer.SetWireframe(wireframe);
            MaterialModePicker.SelectedIndex = wireframe ? 4 : 0;

            ApplyLightingPreset(string.IsNullOrWhiteSpace(appSettings.ModelLightingPreset) ? "Studio" : appSettings.ModelLightingPreset);
            UpdatePedUiState();
            RenderFovSlider.Value = NativeModelRenderer.StudioFovDegrees;
            SetBackdropSelection(string.IsNullOrWhiteSpace(appSettings.ModelBackdrop) ? "graphite" : appSettings.ModelBackdrop);
            Loaded += ModelViewerWindow_Loaded;
            StateChanged += ModelViewerWindow_StateChanged;
            System.Windows.Media.CompositionTarget.Rendering += CompositionTarget_Rendering;
            Closed += ModelViewerWindow_Closed;
        }

        private void ModelViewerWindow_Closed(object sender, EventArgs e)
        {
            vehicleAnimTimer?.Stop();
            StateChanged -= ModelViewerWindow_StateChanged;
            System.Windows.Media.CompositionTarget.Rendering -= CompositionTarget_Rendering;
            var cts = Interlocked.Exchange(ref loadCancellation, null);
            if (cts != null)
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { cts.Cancel(); } catch { }
                    try { cts.Dispose(); } catch { }
                });
            }
            firstFrameReady.TrySetCanceled();
            cachedTuningModMeshes.Clear();
            equippedVehicleModOrder.Clear();
            cachedWeaponAttachmentMeshes.Clear();
            weaponAttachmentCategoryVersions.Clear();
            extractedCompanionWeaponYtdDirs.Clear();
            renderer?.Dispose();
            renderer = null;
        }

        private void ModelViewerWindow_StateChanged(object sender, EventArgs e)
        {
            System.Windows.Media.CompositionTarget.Rendering -= CompositionTarget_Rendering;
            if (WindowState == WindowState.Minimized)
            {
                resumeVehicleAnimation = vehicleAnimTimer?.IsEnabled == true;
                vehicleAnimTimer?.Stop();
                return;
            }

            System.Windows.Media.CompositionTarget.Rendering += CompositionTarget_Rendering;
            renderer?.RequestFrame();
            if (resumeVehicleAnimation) vehicleAnimTimer?.Start();
            resumeVehicleAnimation = false;
        }

        private async void ModelViewerWindow_Loaded(object sender, RoutedEventArgs e)
        {
            Loaded -= ModelViewerWindow_Loaded;
            var token = loadCancellation?.Token ?? CancellationToken.None;
            try
            {
                var texturesWatch = Stopwatch.StartNew();
                if (PrepareArchiveTextures != null) await PrepareArchiveTextures(token);
                texturesWatch.Stop();
                if (asyncPreparePath != null && ReadArchiveModel == null) await EnsureLocalModelAsync(token);

                StatusText.Text = "Загрузка модели…";
                NativeModelRenderer.BeginShaderWarmup();
                var convertWatch = Stopwatch.StartNew();
                NativeModelScene loadedScene = null;
                var convertCacheHit = false;
                var nativeReadMs = 0d;
                NativeModelScene LoadScene(bool allowNative)
                {
                    return InProcessModelSceneLoader.LoadOrGetCached(extractedPath, sceneDirectory, out convertCacheHit, token,
                        readArchiveModel: allowNative && ReadArchiveModel != null && !File.Exists(extractedPath) ? () =>
                        {
                            var readWatch = Stopwatch.StartNew();
                            var bytes = ReadArchiveModel(token);
                            nativeReadMs += readWatch.Elapsed.TotalMilliseconds;
                            if (bytes != null) SetModelSize(bytes.LongLength);
                            return bytes;
                        } : null);
                }
                try
                {
                    try
                    {
                        loadedScene = await Task.Run(() => LoadScene(allowNative: true), token);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException && ReadArchiveModel != null && !File.Exists(extractedPath))
                    {
                        await EnsureLocalModelAsync(token);
                        loadedScene = await Task.Run(() => LoadScene(allowNative: false), token);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception inProcEx)
                {
                    AppLog.Write("[MODEL_VIEWER] in-process load failed, using fallback converter: " + inProcEx.Message);
                    await EnsureLocalModelAsync(token);
                    var scenePath = Path.Combine(sceneDirectory, "model.rpfscene");
                    var needsExport = await Task.Run(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        Directory.CreateDirectory(sceneDirectory);
                        var folder = Path.GetDirectoryName(extractedPath) ?? sceneDirectory;
                        var dependencyStamp = Directory.Exists(folder)
                            ? Directory.EnumerateFiles(folder, "*.ytd").Select(File.GetLastWriteTimeUtc).DefaultIfEmpty(File.GetLastWriteTimeUtc(extractedPath)).Max()
                            : File.GetLastWriteTimeUtc(extractedPath);
                        return !File.Exists(scenePath) || File.GetLastWriteTimeUtc(scenePath) < dependencyStamp;
                    }, token);

                    convertCacheHit = !needsExport;
                    if (needsExport)
                    {
                        StatusText.Text = "Конвертация сцены…";
                        await ExportSceneAsync(scenePath, token);
                    }
                    loadedScene = await Task.Run(() => NativeModelScene.Load(scenePath, token), token);
                }
                convertWatch.Stop();
                var convertMs = convertCacheHit ? 0d : convertWatch.Elapsed.TotalMilliseconds;

                token.ThrowIfCancellationRequested();
                StatusText.Text = "Подготовка геометрии и текстур…";

                var parseWatch = Stopwatch.StartNew();
                var parsed = await Task.Run(() => BuildParsedPackage(loadedScene, token), token);
                parseWatch.Stop();
                var sceneParseMs = parseWatch.Elapsed.TotalMilliseconds;

                if (token.IsCancellationRequested || renderer == null) return;

                baseScene = loadedScene;
                currentScene = loadedScene;

                void OnFirstFrame(NativeModelRenderer.FirstFrameMetrics frameMetrics)
                {
                    if (renderer != null) renderer.FirstFrameRendered -= OnFirstFrame;
                    openTimer.Stop();
                    var profile = new ModelViewerLoadProfile
                    {
                        ConvertMs = convertMs,
                        ConvertCacheHit = convertCacheHit,
                        SceneParseMs = sceneParseMs,
                        GpuUploadMs = frameMetrics.GpuUploadMs,
                        FirstFrameMs = frameMetrics.FirstFrameMs,
                        FirstFrameDrawMs = frameMetrics.FirstFrameDrawMs,
                        TotalToFirstFrameMs = openTimer.Elapsed.TotalMilliseconds,
                        MeshCount = loadedScene.Meshes.Count,
                        VertexCount = loadedScene.VertexCount,
                        TriangleCount = loadedScene.TriangleCount,
                        UniqueTextureCount = parsed.PreparedScene.Textures.Count
                    };
                    LastLoadProfile = profile;
                    firstFrameReady.TrySetResult(profile);
                    AppLog.Write(string.Format(CultureInfo.InvariantCulture,
                        "[MODEL_VIEWER] cacheHit={0} convertMs={1:F1} parseMs={2:F1} gpuMs={3:F1} firstFrameMs={4:F1} drawMs={5:F1} totalMs={6:F1} meshes={7} verts={8} tris={9} uniqueTex={10}",
                        profile.ConvertCacheHit, profile.ConvertMs, profile.SceneParseMs, profile.GpuUploadMs,
                        profile.FirstFrameMs, profile.FirstFrameDrawMs, profile.TotalToFirstFrameMs,
                        profile.MeshCount, profile.VertexCount, profile.TriangleCount, profile.UniqueTextureCount));
                    AppLog.Write(FormattableString.Invariant($"[MODEL_VIEWER] archiveReadMs={nativeReadMs:F1} companionTexturesMs={texturesWatch.Elapsed.TotalMilliseconds:F1}"));
                    Dispatcher.BeginInvoke((Action)(() =>
                    {
                        if (loadCancellation == null || loadCancellation.IsCancellationRequested) return;
                        UpdateFooterMetrics(baseScene);
                        StatusText.Text = string.Empty;
                    }));
                }

                renderer.FirstFrameRendered += OnFirstFrame;
                renderer.SetPreparedScene(parsed.PreparedScene);
                // Attach after PrepareScene has compiled the shaders off the dispatcher.
                NativeViewportHost.Content = nativeViewport;
                ViewAxes.Update(renderer.ViewBasis, renderer.AlignedViewAxis, renderer.IsOrthographic);
                ViewAxes.Visibility = Visibility.Visible;
                UpdateFooterMetrics(baseScene);
                PopulateSceneTree(loadedScene, parsed);
                ConfigureFragmentAndVehicleUi(loadedScene, token);
                sceneReady.TrySetResult(true);

                if (LastLoadProfile == null)
                {
                    StatusText.Text = "Отрисовка первого кадра…";
                }

                if (!string.IsNullOrWhiteSpace(startupYcd) && File.Exists(startupYcd)) await LoadYcdAsync(startupYcd, startupClip);
            }
            catch (OperationCanceledException)
            {
                sceneReady.TrySetCanceled();
                firstFrameReady.TrySetCanceled();
            }
            catch (Exception ex)
            {
                StatusText.Text = "Native D3D11 error: " + ex.Message;
                sceneReady.TrySetException(ex);
                firstFrameReady.TrySetException(ex);
            }
        }

        private static ParsedScenePackage BuildParsedPackage(NativeModelScene scene, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var preparedScene = NativeModelRenderer.PrepareScene(scene, token);
            return BuildParsedPackageMetadataOnly(scene, preparedScene);
        }

        private static ParsedScenePackage BuildParsedPackageMetadataOnly(NativeModelScene scene, NativeModelRenderer.PreparedModelScene preparedScene = null)
        {
            var assetMeshes = scene.Meshes.Where(x => !x.IsPedMesh).ToList();
            if (assetMeshes.Count == 0) assetMeshes = scene.Meshes.ToList();

            var materialGroups = assetMeshes
                .GroupBy(x => x.Material ?? "Material", StringComparer.OrdinalIgnoreCase)
                .Select(group => new MaterialSelection(group.Key, group.ToArray()))
                .ToList();
            var distinctTextures = assetMeshes
                .SelectMany(x => x.Textures)
                .GroupBy(x => x.Name ?? "Texture", StringComparer.OrdinalIgnoreCase)
                .Select(x => x.First())
                .OrderBy(x => YtdTextureDecoder.GetTextureSortPriority(x.Name))
                .ThenBy(x => x.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return new ParsedScenePackage(scene, preparedScene, materialGroups, distinctTextures);
        }

        private void PopulateSceneTree(NativeModelScene scene, ParsedScenePackage parsed)
        {
            var oldLod = (LodPicker.SelectedItem as LodOption)?.Name;
            var levels = scene.Meshes.Where(mesh => !mesh.IsHitboxMesh && !mesh.IsPedMesh)
                .GroupBy(mesh => mesh.LodName ?? "High", StringComparer.OrdinalIgnoreCase)
                .OrderBy(group => group.Key.ToUpperInvariant() switch { "HIGH" => 0, "MED" or "MEDIUM" => 1, "LOW" => 2, "VLOW" => 3, _ => 4 })
                .Select(group => new LodOption(group.Key, $"{group.Key} · {group.Sum(mesh => (long)(mesh.Indices?.Length ?? 0) / 3):N0} △"))
                .ToArray();
            LodPicker.ItemsSource = levels;
            LodPicker.SelectedItem = levels.FirstOrDefault(level => level.Name == oldLod) ?? levels.FirstOrDefault();
            LodPicker.IsEnabled = levels.Length > 0;
            if (levels.Length == 0) renderer?.SetLod("High");
            GeometryTreeItem.Items.Clear();
            if (PedTreeItem != null) PedTreeItem.Items.Clear();

            var hasVisualMeshes = scene.Meshes.Any(m => !m.IsHitboxMesh);
            var modelCount = 0;
            var pedCount = 0;
            for (var i = 0; i < scene.Meshes.Count; i++)
            {
                var mesh = scene.Meshes[i];
                if (mesh.IsHitboxMesh && hasVisualMeshes) continue;
                if (mesh.IsPedMesh && PedTreeItem != null)
                {
                    pedCount++;
                    var pedLabel = mesh.ComponentName ?? mesh.Name;
                    var pedToggle = new CheckBox { Content = pedLabel, IsChecked = true, Tag = i };
                    pedToggle.Checked += GeometryVisibility_Changed;
                    pedToggle.Unchecked += GeometryVisibility_Changed;
                    PedTreeItem.Items.Add(new TreeViewItem { Header = pedToggle, Tag = mesh });
                }
                else
                {
                    modelCount++;
                    var label = $"{mesh.Name} · {mesh.LodName}";
                    var toggle = new CheckBox { Content = label, IsChecked = true, Tag = i };
                    toggle.Checked += GeometryVisibility_Changed;
                    toggle.Unchecked += GeometryVisibility_Changed;
                    GeometryTreeItem.Items.Add(new TreeViewItem { Header = toggle, Tag = mesh });
                }
            }

            if (PedTreeItem != null)
            {
                var genderName = string.Equals(activePedGender, "female", StringComparison.OrdinalIgnoreCase)
                    ? "mp_f_freemode_01"
                    : "mp_m_freemode_01";
                PedTreeItem.Header = $"PED ({genderName}) · {pedCount} parts";
                PedTreeItem.Visibility = pedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            }

            MaterialsTreeItem.Items.Clear();
            foreach (var group in parsed.MaterialGroups)
                MaterialsTreeItem.Items.Add(new TreeViewItem { Header = group.Name + " · " + group.Meshes.Length + " meshes", Tag = group });

            TexturesTreeItem.Items.Clear();
            foreach (var texture in parsed.DistinctTextures)
                TexturesTreeItem.Items.Add(new TreeViewItem { Header = texture.Name + " · " + texture.Status, Tag = texture });

            SkeletonTreeItem.Items.Clear();
            if (!scene.IsFragment && scene.Bones.Count > 0)
            {
                for (var boneIndex = 0; boneIndex < scene.Bones.Count; boneIndex++)
                {
                    var bone = scene.Bones[boneIndex];
                    SkeletonTreeItem.Items.Add(new TreeViewItem { Header = $"{boneIndex:D3} · {bone.Name} · parent {bone.ParentIndex}", Tag = bone });
                }
                SkeletonTreeItem.Header = $"Skeleton · {scene.Bones.Count} bones";
                SkeletonTreeItem.Visibility = Visibility.Visible;
            }
            else
            {
                SkeletonTreeItem.Visibility = Visibility.Collapsed;
            }

            GeometryTreeItem.Header = $"Geometry · {modelCount} meshes";

            RootTreeItem.IsExpanded = true;
            GeometryTreeItem.IsExpanded = GeometryTreeItem.Items.Count > 0 && GeometryTreeItem.Items.Count <= 10;
            MaterialsTreeItem.IsExpanded = MaterialsTreeItem.Items.Count > 0 && MaterialsTreeItem.Items.Count <= 10;
            TexturesTreeItem.IsExpanded = TexturesTreeItem.Items.Count > 0 && TexturesTreeItem.Items.Count <= 10;
            SkeletonTreeItem.IsExpanded = !scene.IsFragment && SkeletonTreeItem.Items.Count > 0 && SkeletonTreeItem.Items.Count <= 10;

            if (ToggleAllGeometryButton != null)
            {
                ToggleAllGeometryButton.Visibility = modelCount > 15 ? Visibility.Visible : Visibility.Collapsed;
                UpdateToggleAllGeometryButtonLabel();
            }
        }

        private sealed record LodOption(string Name, string Label)
        {
            public override string ToString() => Label;
        }

        private void LodPicker_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (LodPicker.SelectedItem is LodOption level) renderer?.SetLod(level.Name);
        }

        private void MaterialModePicker_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (renderer == null || MaterialModePicker.SelectedIndex < 0) return;
            wireframe = MaterialModePicker.SelectedIndex == 4;
            renderer.SetWireframe(wireframe);
            renderer.SetMaterialDisplayMode(MaterialModePicker.SelectedIndex);
        }

        private void UpdateToggleAllGeometryButtonLabel()
        {
            if (ToggleAllGeometryButton == null || GeometryTreeItem == null) return;
            var anyChecked = false;
            foreach (TreeViewItem item in GeometryTreeItem.Items)
            {
                if (item.Header is CheckBox cb && cb.IsChecked == true)
                {
                    anyChecked = true;
                    break;
                }
            }
            ToggleAllGeometryButton.Content = anyChecked ? "Выключить все" : "Включить все";
        }

        private void ToggleAllGeometryButton_Click(object sender, RoutedEventArgs e)
        {
            if (GeometryTreeItem == null || renderer == null) return;
            var anyChecked = false;
            foreach (TreeViewItem item in GeometryTreeItem.Items)
            {
                if (item.Header is CheckBox cb && cb.IsChecked == true)
                {
                    anyChecked = true;
                    break;
                }
            }

            var targetVisible = !anyChecked;
            suppressGeometryCheckboxEvents = true;
            try
            {
                foreach (TreeViewItem item in GeometryTreeItem.Items)
                {
                    if (item.Header is CheckBox cb)
                    {
                        cb.IsChecked = targetVisible;
                        if (cb.Tag is int index) renderer.SetMeshVisible(index, targetVisible);
                    }
                }
            }
            finally
            {
                suppressGeometryCheckboxEvents = false;
            }
            UpdateToggleAllGeometryButtonLabel();
        }

        private void UpdateFooterMetrics(NativeModelScene scene)
        {
            if (scene == null) return;
            FooterModelNameText.Text = displayName;
            FooterSizeText.Text = FormatSize(fileSizeBytes);
            FooterVerticesText.Text = string.Format(CultureInfo.CurrentCulture, "{0:N0} vertices", scene.VertexCount);
            FooterTrianglesText.Text = string.Format(CultureInfo.CurrentCulture, "{0:N0} triangles", scene.TriangleCount);
        }

        private async void PedToggleButton_Click(object sender, RoutedEventArgs e)
        {
            pedVisible = PedToggleButton.IsChecked == true;
            await RefreshPedCompositionAsync();
        }

        private async void PedMaleButton_Click(object sender, RoutedEventArgs e)
        {
            activePedGender = "male";
            if (!pedVisible) pedVisible = true;
            await RefreshPedCompositionAsync();
        }

        private async void PedFemaleButton_Click(object sender, RoutedEventArgs e)
        {
            activePedGender = "female";
            if (!pedVisible) pedVisible = true;
            await RefreshPedCompositionAsync();
        }

        private void UpdatePedUiState(string overrideStatus = null)
        {
            if (PedToggleButton != null) PedToggleButton.IsChecked = pedVisible;
            var isFemale = string.Equals(activePedGender, "female", StringComparison.OrdinalIgnoreCase);
            if (PedMaleButton != null) PedMaleButton.IsChecked = !isFemale;
            if (PedFemaleButton != null) PedFemaleButton.IsChecked = isFemale;
            if (PedStatusText != null)
            {
                if (!string.IsNullOrWhiteSpace(overrideStatus))
                {
                    PedStatusText.Text = overrideStatus;
                }
                else
                {
                    var pedLabel = isFemale ? "mp_f_freemode_01" : "mp_m_freemode_01";
                    var slotLabel = string.IsNullOrEmpty(detectedPedSlot) ? "свободный слот" : "слот " + detectedPedSlot;
                    PedStatusText.Text = pedVisible ? $"{pedLabel} · {slotLabel}" : $"Готов: {pedLabel} · {slotLabel}";
                }
            }
        }

        private async Task RefreshPedCompositionAsync()
        {
            await InvokeOnUiThreadAsync(() => UpdatePedUiState());
            if (baseScene == null || renderer == null) return;

            var version = Interlocked.Increment(ref pedSwitchVersion);
            var token = loadCancellation?.Token ?? CancellationToken.None;
            var showPed = pedVisible;
            var gender = activePedGender;

            if (showPed)
            {
                await InvokeOnUiThreadAsync(() =>
                {
                    UpdatePedUiState("Загрузка freemode PED…");
                    StatusText.Text = "Сборка PED…";
                });
            }

            try
            {
                if (baseScene.IsWeapon)
                {
                    await RebuildWeaponCompositeSceneAsync(token, preserveCamera: false);
                    await InvokeOnUiThreadAsync(() => StatusText.Text = string.Empty);
                    return;
                }

                NativeModelScene nextScene = null;
                WeaponPedAnimationController nextController = null;
                await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    nextScene = showPed
                        ? FreemodePedService.ComposeWithPed(baseScene, displayName, gender, token)
                        : baseScene;
                    if (showPed)
                    {
                        nextController = WeaponPedAnimationController.TryCreateForPed(nextScene, gender);
                    }
                }, token);

                var parsed = await Task.Run(() => BuildParsedPackage(nextScene, token), token);
                if (token.IsCancellationRequested || renderer == null || version != Volatile.Read(ref pedSwitchVersion))
                {
                    return;
                }

                await InvokeOnUiThreadAsync(async () =>
                {
                    if (token.IsCancellationRequested || renderer == null || version != Volatile.Read(ref pedSwitchVersion)) return;
                    currentScene = nextScene;
                    weaponPedController = nextController;
                    renderer.SetPreparedScene(parsed.PreparedScene);
                    PopulateSceneTree(nextScene, parsed);
                    if (skeletonVisible && (nextScene.Bones == null || nextScene.Bones.Count == 0))
                    {
                        await AttachFallbackPedSkeletonAsync(token);
                    }
                    renderer.SetSkeleton(skeletonVisible);
                    if (SkeletonToggleButton != null) SkeletonToggleButton.IsChecked = skeletonVisible;

                    if (WeaponPedAnimsPanel != null) WeaponPedAnimsPanel.Visibility = Visibility.Collapsed;
                    if (PedLocomotionAnimsPanel != null)
                    {
                        PedLocomotionAnimsPanel.Visibility = showPed && weaponPedController != null ? Visibility.Visible : Visibility.Collapsed;
                    }
                    if (weaponPedController != null)
                    {
                        if (!weaponPedController.HasStance(activePedLocomotionKey)) activePedLocomotionKey = "ped_idle";
                        weaponPedController.SetStance(activePedLocomotionKey);
                        weaponPedController.SetPlaying(pedLocomotionPlaying);
                        weaponPedController.StepAndApply(renderer, weaponRenderStopwatch.Elapsed.TotalSeconds, forceApply: true);
                    }
                    UpdatePedLocomotionAnimButtons();
                    UpdateFooterMetrics(baseScene);
                    UpdatePedUiState();
                    StatusText.Text = string.Empty;
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (version != Volatile.Read(ref pedSwitchVersion)) return;
                pedVisible = false;
                await InvokeOnUiThreadAsync(() =>
                {
                    UpdatePedUiState("Ошибка PED: " + ex.Message);
                    StatusText.Text = "PED error: " + ex.Message;
                });
            }
        }

        private void BackdropGraphiteButton_Click(object sender, RoutedEventArgs e) => SetBackdropSelection("graphite");
        private void BackdropLightButton_Click(object sender, RoutedEventArgs e) => SetBackdropSelection("light");
        private void BackdropTransparentButton_Click(object sender, RoutedEventArgs e) => SetBackdropSelection("transparent");

        private void SetBackdropSelection(string mode)
        {
            activeBackdropMode = mode;
            UpdateBackdropButtons();
            if (TransparentBackdropChecker != null)
            {
                TransparentBackdropChecker.Visibility = string.Equals(mode, "transparent", StringComparison.OrdinalIgnoreCase)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
            renderer?.SetBackdropMode(mode);
            UpdateRenderCamera();
        }

        private void UpdateBackdropButtons()
        {
            if (BackdropGraphiteButton != null) BackdropGraphiteButton.IsChecked = string.Equals(activeBackdropMode, "graphite", StringComparison.OrdinalIgnoreCase);
            if (BackdropLightButton != null) BackdropLightButton.IsChecked = string.Equals(activeBackdropMode, "light", StringComparison.OrdinalIgnoreCase);
            if (BackdropTransparentButton != null) BackdropTransparentButton.IsChecked = string.Equals(activeBackdropMode, "transparent", StringComparison.OrdinalIgnoreCase);
        }

        internal Task WaitUntilReadyAsync() => sceneReady.Task;
        internal Task<ModelViewerLoadProfile> WaitForFirstFrameAsync() => firstFrameReady.Task;

        internal async Task RenderPresetsAsync(string outputFolder, IEnumerable<string> views, bool transparent, bool webp, IProgress<string> progress, CancellationToken token)
        {
            await WaitUntilReadyAsync();
            Directory.CreateDirectory(outputFolder);
            var baseName = Path.GetFileNameWithoutExtension(displayName);
            foreach (var view in views)
            {
                token.ThrowIfCancellationRequested();
                progress?.Report(baseName + " · " + view);
                renderer.SetStandardView(view);
                var finalPath = Path.Combine(outputFolder, baseName + "_" + view + (webp ? ".webp" : ".png"));
                if (!webp)
                {
                    await CaptureViewportAsync(finalPath, transparent);
                }
                else
                {
                    var png = Path.Combine(outputFolder, "." + baseName + "_" + view + "_" + Guid.NewGuid().ToString("N") + ".png");
                    try
                    {
                        await CaptureViewportAsync(png, transparent);
                        await RunModernConverterAsync("--texture-lab", png, finalPath, "copy", "1", "0", "0", "0", "png");
                    }
                    finally
                    {
                        try { if (File.Exists(png)) File.Delete(png); } catch { }
                    }
                }
            }
        }

        private async Task EnsureLocalModelAsync(CancellationToken token)
        {
            if (asyncPreparePath == null || File.Exists(extractedPath)) return;
            StatusText.Text = "Извлечение модели…";
            var preparedPath = await asyncPreparePath(null, token);
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(preparedPath) || !File.Exists(preparedPath))
                throw new FileNotFoundException("Не удалось извлечь модель.", extractedPath);

            extractedPath = preparedPath;
            sceneDirectory = Path.Combine(CacheManager.ForSource("ModelViewer", extractedPath), "v7");
            SetModelSize(new FileInfo(extractedPath).Length);
        }

        private void SetModelSize(long size)
        {
            fileSizeBytes = size;
            if (Dispatcher.CheckAccess()) FooterSizeText.Text = FormatSize(size);
            else Dispatcher.BeginInvoke(() => FooterSizeText.Text = FormatSize(size));
        }

        private async Task ExportSceneAsync(string scenePath, CancellationToken token)
        {
            var host = ConverterExecutable.Modern;
            if (!File.Exists(host)) throw new FileNotFoundException("Model scene converter не найден", host);
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = host,
                WorkingDirectory = Path.GetDirectoryName(host),
                UseShellExecute = false,
                CreateNoWindow = true,
                Arguments = "--export-scene " + Quote(extractedPath) + " " + Quote(scenePath)
            });
            if (process == null) throw new InvalidOperationException("Не удалось запустить scene converter");
            using var registration = token.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch { } });
            await process.WaitForExitAsync(token);
            if (process.ExitCode != 0 || !File.Exists(scenePath)) throw new InvalidOperationException("Scene converter завершился с кодом " + process.ExitCode);
        }

        private async void SkeletonToggleButton_Click(object sender, RoutedEventArgs e)
        {
            skeletonVisible = SkeletonToggleButton?.IsChecked == true;
            await ApplySkeletonToggleAsync();
        }

        private async Task ApplySkeletonToggleAsync()
        {
            if (SkeletonToggleButton != null) SkeletonToggleButton.IsChecked = skeletonVisible;
            if (skeletonVisible && currentScene != null && (currentScene.Bones == null || currentScene.Bones.Count == 0))
            {
                var token = loadCancellation?.Token ?? CancellationToken.None;
                await AttachFallbackPedSkeletonAsync(token);
            }
            renderer?.SetSkeleton(skeletonVisible);
        }

        private async Task AttachFallbackPedSkeletonAsync(CancellationToken token)
        {
            if (currentScene == null || renderer == null) return;
            try
            {
                StatusText.Text = "Загрузка 3D скелета PED…";
                var gender = activePedGender;
                var bones = await Task.Run(() => FreemodePedService.GetPedSkeletonBones(gender, token), token);
                if (token.IsCancellationRequested || renderer == null || currentScene == null) return;
                if (bones != null && bones.Count > 0)
                {
                    currentScene.Bones.Clear();
                    currentScene.Bones.AddRange(bones);
                    SkeletonTreeItem.Items.Clear();
                    for (var boneIndex = 0; boneIndex < bones.Count; boneIndex++)
                    {
                        var bone = bones[boneIndex];
                        SkeletonTreeItem.Items.Add(new TreeViewItem { Header = $"{boneIndex:D3} · {bone.Name} · parent {bone.ParentIndex}", Tag = bone });
                    }
                    SkeletonTreeItem.Header = $"Skeleton · {bones.Count} bones";
                    renderer.SetDynamicBones(bones);
                }
                StatusText.Text = string.Empty;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                StatusText.Text = "Skeleton error: " + ex.Message;
            }
        }

        private void GridToggleButton_Click(object sender, RoutedEventArgs e)
        {
            gridVisible = GridToggleButton.IsChecked == true;
            renderer?.SetGrid(gridVisible);
        }

        private void GeometryVisibility_Changed(object sender, RoutedEventArgs e)
        {
            if (suppressGeometryCheckboxEvents) return;
            if (sender is CheckBox box && box.Tag is int index) renderer?.SetMeshVisible(index, box.IsChecked == true);
            UpdateToggleAllGeometryButtonLabel();
        }

        private void GameLightButton_Click(object sender, RoutedEventArgs e) => ApplyLightingPreset("InGame");
        private void StudioLightButton_Click(object sender, RoutedEventArgs e) => ApplyLightingPreset("Studio");
        private void ResetLighting_Click(object sender, RoutedEventArgs e) => ApplyLightingPreset(activeLightingMode);

        private void ApplyLightingPreset(string mode)
        {
            activeLightingMode = string.Equals(mode, "Studio", StringComparison.OrdinalIgnoreCase) ? "Studio" : "InGame";
            updatingLightingUi = true;
            try
            {
                var isStudio = activeLightingMode == "Studio";
                if (GameLightButton != null) GameLightButton.IsChecked = !isStudio;
                if (StudioLightButton != null) StudioLightButton.IsChecked = isStudio;

                if (isStudio)
                {
                    if (ExposureSlider != null) ExposureSlider.Value = 1.00;
                    if (DirectLightSlider != null) DirectLightSlider.Value = 1.90;
                    if (AmbientSlider != null) AmbientSlider.Value = 0.45;
                    if (SunAzimuthSlider != null) SunAzimuthSlider.Value = 320;
                    if (SunElevationSlider != null) SunElevationSlider.Value = 40;
                    if (FollowCameraCheckBox != null) FollowCameraCheckBox.IsChecked = true;
                }
                else
                {
                    if (ExposureSlider != null) ExposureSlider.Value = 1.05;
                    if (DirectLightSlider != null) DirectLightSlider.Value = 2.60;
                    if (AmbientSlider != null) AmbientSlider.Value = 0.60;
                    if (SunAzimuthSlider != null) SunAzimuthSlider.Value = 38;
                    if (SunElevationSlider != null) SunElevationSlider.Value = 48;
                    if (FollowCameraCheckBox != null) FollowCameraCheckBox.IsChecked = false;
                }

                UpdateLightingValueLabels();
                renderer?.SetLightingMode(activeLightingMode);
            }
            finally
            {
                updatingLightingUi = false;
            }
        }

        private void LightingSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (updatingLightingUi) return;
            PushLightingAdjustments();
        }

        private void FollowCameraCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (updatingLightingUi) return;
            PushLightingAdjustments();
        }

        private void PushLightingAdjustments()
        {
            UpdateLightingValueLabels();
            if (renderer == null || ExposureSlider == null || DirectLightSlider == null || AmbientSlider == null || SunAzimuthSlider == null || SunElevationSlider == null)
                return;

            renderer.SetLightingAdjustments(
                (float)ExposureSlider.Value,
                (float)DirectLightSlider.Value,
                (float)AmbientSlider.Value,
                (float)SunAzimuthSlider.Value,
                (float)SunElevationSlider.Value,
                FollowCameraCheckBox?.IsChecked == true);
        }

        private void UpdateLightingValueLabels()
        {
            if (ExposureValueText != null && ExposureSlider != null)
                ExposureValueText.Text = ExposureSlider.Value.ToString("0.00", CultureInfo.InvariantCulture);
            if (DirectLightValueText != null && DirectLightSlider != null)
                DirectLightValueText.Text = DirectLightSlider.Value.ToString("0.00", CultureInfo.InvariantCulture);
            if (AmbientValueText != null && AmbientSlider != null)
                AmbientValueText.Text = AmbientSlider.Value.ToString("0.00", CultureInfo.InvariantCulture);
            if (SunAzimuthValueText != null && SunAzimuthSlider != null)
                SunAzimuthValueText.Text = Math.Round(SunAzimuthSlider.Value).ToString(CultureInfo.InvariantCulture) + "°";
            if (SunElevationValueText != null && SunElevationSlider != null)
                SunElevationValueText.Text = Math.Round(SunElevationSlider.Value).ToString(CultureInfo.InvariantCulture) + "°";
        }

        private async Task CaptureViewportAsync(string path, bool transparent)
        {
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
            await Task.Delay(70);
            if (renderer != null && renderer.CaptureOffscreenPng(path, 1024, 1024, transparent ? "transparent" : "graphite"))
            {
                return;
            }
            SaveViewportPng(path);
        }

        private void SaveViewportPng(string path)
        {
            var width = Math.Max(1, (int)Math.Round(ViewportHost.ActualWidth));
            var height = Math.Max(1, (int)Math.Round(ViewportHost.ActualHeight));
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(ViewportHost);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(path);
            encoder.Save(stream);
        }

        private async Task RunModernConverterAsync(params string[] args)
        {
            var host = ConverterExecutable.Modern;
            using var process = Process.Start(new ProcessStartInfo { FileName = host, UseShellExecute = false, CreateNoWindow = true, Arguments = string.Join(" ", args.Select(Quote)) });
            if (process == null) throw new InvalidOperationException("Converter не запущен");
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) throw new InvalidOperationException("Converter: " + process.ExitCode);
        }

        private async Task LoadYcdAsync(string path, string preferredClip)
        {
            animationYcdPath = path;
            try
            {
                await EnsureLocalModelAsync(loadCancellation?.Token ?? CancellationToken.None);
                var cache = Path.Combine(sceneDirectory, "animation-v2");
                Directory.CreateDirectory(cache);
                var probe = Path.Combine(cache, Path.GetFileName(animationYcdPath) + ".probe");
                await RunHostAsync("--probe-animation", extractedPath, animationYcdPath, probe);
                var clips = new List<AnimationClipChoice>();
                foreach (var line in File.ReadLines(probe).Skip(3))
                {
                    var p = line.Split('|');
                    if (p.Length < 4 || !float.TryParse(p[1], NumberStyles.Float, CultureInfo.CurrentCulture, out var duration) || !int.TryParse(p[3], out var matched) || matched <= 0) continue;
                    clips.Add(new AnimationClipChoice { Name = p[0], Duration = duration, MatchedBones = matched });
                }
                AnimationClipComboBox.ItemsSource = clips;
                AnimationClipComboBox.DisplayMemberPath = nameof(AnimationClipChoice.Display);
                var index = string.IsNullOrWhiteSpace(preferredClip) ? 0 : clips.FindIndex(x => string.Equals(x.Name, preferredClip, StringComparison.OrdinalIgnoreCase));
                UiAnimations.AnimateOverlayVisibility(AnimationBar, clips.Count > 0);
                if (clips.Count > 0) AnimationClipComboBox.SelectedIndex = Math.Max(0, index);
                StatusText.Text = $"YCD: {clips.Count} совместимых clips";
            }
            catch (Exception ex)
            {
                UiAnimations.AnimateOverlayVisibility(AnimationBar, false);
                StatusText.Text = "YCD error: " + ex.Message;
            }
        }

        private async void AnimationClipComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!(AnimationClipComboBox.SelectedItem is AnimationClipChoice clip) || string.IsNullOrWhiteSpace(animationYcdPath)) return;
            try
            {
                StatusText.Text = "Экспорт animation clip…";
                var output = Path.Combine(sceneDirectory, "animation-v2", Sanitize(clip.Name) + ".rpfanim");
                if (!File.Exists(output) || File.GetLastWriteTimeUtc(output) < File.GetLastWriteTimeUtc(animationYcdPath))
                    await RunHostAsync("--export-animation", extractedPath, animationYcdPath, clip.Name, output);
                var animation = NativeAnimationClip.Load(output);
                renderer.SetAnimation(animation);
                animationPlaying = true;
                AnimationPlayButton.Content = "❚❚  Пауза";
                skeletonVisible = true;
                if (SkeletonToggleButton != null) SkeletonToggleButton.IsChecked = true;
                renderer.SetSkeleton(true);
                AnimationTimeline.Maximum = animation.Duration;
                AnimationTimeline.Value = 0;
                StatusText.Text = $"Animation: {clip.Name}";
            }
            catch (Exception ex) { StatusText.Text = "Animation error: " + ex.Message; }
        }

        private void AnimationPlayPause_Click(object sender, RoutedEventArgs e)
        {
            animationPlaying = !animationPlaying;
            AnimationPlayButton.Content = animationPlaying ? "❚❚  Пауза" : "▶  Воспроизвести";
            renderer.SetAnimationPlaying(animationPlaying);
        }

        private void AnimationTimeline_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!updatingTimeline) renderer?.SetAnimationTime((float)e.NewValue);
        }

        private void CompositionTarget_Rendering(object sender, EventArgs e)
        {
            if (renderer == null) return;
            renderer.TickContinuousAnimations();
            if (ViewAxes.IsVisible) ViewAxes.Update(renderer.ViewBasis, renderer.AlignedViewAxis, renderer.IsOrthographic);
            if (RenderCameraPanel.IsVisible) RenderFovSlider.IsEnabled = !renderer.IsOrthographic;
            if (weaponPedController != null && pedVisible)
            {
                weaponPedController.StepAndApply(renderer, weaponRenderStopwatch.Elapsed.TotalSeconds);
            }
            if (AnimationTimeline == null || AnimationBar == null || AnimationBar.Visibility != Visibility.Visible) return;
            updatingTimeline = true;
            AnimationTimeline.Value = Math.Min(AnimationTimeline.Maximum, renderer.AnimationTime);
            updatingTimeline = false;
        }

        private async Task RunHostAsync(params string[] args)
        {
            var host = ConverterExecutable.Modern;
            using var process = Process.Start(new ProcessStartInfo { FileName = host, UseShellExecute = false, CreateNoWindow = true, Arguments = string.Join(" ", args.Select(Quote)) });
            if (process == null) throw new InvalidOperationException("Model converter не запущен");
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) throw new InvalidOperationException("Model converter: " + process.ExitCode);
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (Keyboard.FocusedElement is TextBoxBase) return;
            if (e.Key == Key.Home || e.Key == Key.R) renderer?.Focus();
            else if (e.Key == Key.D1 || e.Key == Key.NumPad1) renderer?.SetStandardView("front");
            else if (e.Key == Key.D3 || e.Key == Key.NumPad3) renderer?.SetStandardView("side");
            else if (e.Key == Key.D7 || e.Key == Key.NumPad7) renderer?.SetStandardView("top");
            else if (e.Key == Key.NumPad5) renderer?.ToggleProjection();
            else if (e.Key == Key.G)
            {
                GridToggleButton.IsChecked = gridVisible = !gridVisible;
                renderer?.SetGrid(gridVisible);
            }
            else if (e.Key == Key.B)
            {
                if (SkeletonToggleButton == null || SkeletonToggleButton.Visibility != Visibility.Visible) return;
                skeletonVisible = !skeletonVisible;
                _ = ApplySkeletonToggleAsync();
            }
            else if (e.Key == Key.F || e.Key == Key.W)
            {
                wireframe = !wireframe;
                MaterialModePicker.SelectedIndex = wireframe ? 4 : 0;
            }
            else return;
            e.Handled = true;
        }

        private void ConfigureFragmentAndVehicleUi(NativeModelScene scene, CancellationToken token)
        {
            if (scene == null) return;

            var hasSkeleton = scene.Bones != null && scene.Bones.Count > 0;
            var isWeapon = scene.IsWeapon;
            var isFreemodeWearable = !string.IsNullOrEmpty(detectedPedSlot) || FreemodePedService.HasFreemodeHint(sourcePath, displayName);

            if (scene.IsFragment)
            {
                if (PedSectionPanel != null) PedSectionPanel.Visibility = isWeapon ? Visibility.Visible : Visibility.Collapsed;
                if (SkeletonToggleButton != null)
                {
                    SkeletonToggleButton.Visibility = Visibility.Collapsed;
                    SkeletonToggleButton.IsChecked = false;
                }
                skeletonVisible = false;
                renderer?.SetSkeleton(false);

                var hasHitboxMeshes = scene.Meshes.Any(m => m.IsHitboxMesh);
                var hasVisualMeshes = scene.Meshes.Any(m => !m.IsHitboxMesh);
                if (HitboxToggleButton != null)
                {
                    HitboxToggleButton.Visibility = hasHitboxMeshes ? Visibility.Visible : Visibility.Collapsed;
                    hitboxesVisible = hasHitboxMeshes && !hasVisualMeshes;
                    HitboxToggleButton.IsChecked = hitboxesVisible;
                    renderer?.SetHitboxesVisible(hitboxesVisible);
                }
            }
            else if (!isWeapon && !hasSkeleton && !isFreemodeWearable)
            {
                if (PedSectionPanel != null) PedSectionPanel.Visibility = Visibility.Collapsed;
                if (SkeletonToggleButton != null)
                {
                    SkeletonToggleButton.Visibility = Visibility.Collapsed;
                    SkeletonToggleButton.IsChecked = false;
                }
                skeletonVisible = false;
                renderer?.SetSkeleton(false);
                if (HitboxToggleButton != null) HitboxToggleButton.Visibility = Visibility.Collapsed;
            }
            else
            {
                if (PedSectionPanel != null) PedSectionPanel.Visibility = Visibility.Visible;
                if (SkeletonToggleButton != null)
                {
                    SkeletonToggleButton.Visibility = (hasSkeleton || isFreemodeWearable) ? Visibility.Visible : Visibility.Collapsed;
                    if (!hasSkeleton && !isFreemodeWearable)
                    {
                        SkeletonToggleButton.IsChecked = false;
                        skeletonVisible = false;
                        renderer?.SetSkeleton(false);
                    }
                }
                if (HitboxToggleButton != null) HitboxToggleButton.Visibility = Visibility.Collapsed;
            }

            if (WeaponStudioPanel != null)
            {
                WeaponStudioPanel.Visibility = isWeapon ? Visibility.Visible : Visibility.Collapsed;
            }
            if (WeaponPedAnimsPanel != null)
            {
                WeaponPedAnimsPanel.Visibility = isWeapon && pedVisible ? Visibility.Visible : Visibility.Collapsed;
            }
            if (PedLocomotionAnimsPanel != null)
            {
                PedLocomotionAnimsPanel.Visibility = !isWeapon && pedVisible && weaponPedController != null ? Visibility.Visible : Visibility.Collapsed;
            }
            if (isWeapon)
            {
                if (ClothingYtdPanel != null) ClothingYtdPanel.Visibility = Visibility.Collapsed;
                weaponDiscoveryTask = DiscoverWeaponAttachmentsAsync(token);
            }
            else if (!scene.IsVehicleFragment)
            {
                clothingYtdDiscoveryTask = DiscoverClothingYtdsAsync(scene, token);
            }
            else if (ClothingYtdPanel != null)
            {
                ClothingYtdPanel.Visibility = Visibility.Collapsed;
            }

            if (!scene.IsVehicleFragment)
            {
                if (VehicleStudioPanel != null) VehicleStudioPanel.Visibility = Visibility.Collapsed;
                return;
            }

            if (VehicleStudioPanel != null) VehicleStudioPanel.Visibility = Visibility.Visible;

            vehiclePartPivots.Clear();
            foreach (var mesh in scene.Meshes)
            {
                if (!string.IsNullOrWhiteSpace(mesh.PartGroup) && !vehiclePartPivots.ContainsKey(mesh.PartGroup))
                {
                    vehiclePartPivots[mesh.PartGroup] = mesh.PartPivot;
                }
            }
            foreach (var boneName in new[] { "door_dside_f", "door_pside_f", "door_dside_r", "door_pside_r", "bonnet", "boot", "wheel_lf", "wheel_rf", "wheel_lr", "wheel_rr" })
            {
                if (!vehiclePartPivots.ContainsKey(boneName) && scene.BonePivotsYUp.TryGetValue(boneName, out var bp))
                {
                    vehiclePartPivots[boneName] = bp;
                }
            }

            // Detect side-hinged tailgate (e.g. G-Class / SUV swing gate) vs top-hinged liftgate
            bootIsSideHinged = false;
            if (vehiclePartPivots.TryGetValue("boot", out var bootPivot))
            {
                var bootMeshes = scene.Meshes.Where(m => string.Equals(m.PartGroup, "boot", StringComparison.OrdinalIgnoreCase) && m.Positions?.Length > 0).ToList();
                if (bootMeshes.Count > 0)
                {
                    var avgX = bootMeshes.SelectMany(m => m.Positions).Average(p => p.X);
                    bootIsSideHinged = MathF.Abs(avgX - bootPivot.X) > 0.25f || MathF.Abs(bootPivot.X) > 0.35f;
                }
            }

            void ConfigurePartButton(ToggleButton btn, string group)
            {
                if (btn == null) return;
                var present = scene.Meshes.Any(m => string.Equals(m.PartGroup, group, StringComparison.OrdinalIgnoreCase));
                btn.Visibility = present ? Visibility.Visible : Visibility.Collapsed;
                btn.IsChecked = false;
                vehiclePartTargets[group] = 0f;
                vehiclePartCurrent[group] = 0f;
            }

            ConfigurePartButton(DoorLfButton, "door_dside_f");
            ConfigurePartButton(DoorRfButton, "door_pside_f");
            ConfigurePartButton(DoorLrButton, "door_dside_r");
            ConfigurePartButton(DoorRrButton, "door_pside_r");
            ConfigurePartButton(BonnetButton, "bonnet");
            ConfigurePartButton(BootButton, "boot");

            if (vehicleAnimTimer == null)
            {
                vehicleAnimTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
                vehicleAnimTimer.Tick += VehicleAnimTimer_Tick;
            }

            _ = DiscoverVehicleTuningAsync(token);
        }

        private void HitboxToggleButton_Click(object sender, RoutedEventArgs e)
        {
            hitboxesVisible = HitboxToggleButton?.IsChecked == true;
            renderer?.SetHitboxesVisible(hitboxesVisible);
        }

        private void OpenAllVehicleParts_Click(object sender, RoutedEventArgs e) => SetAllVehiclePartsOpen(true);
        private void CloseAllVehicleParts_Click(object sender, RoutedEventArgs e) => SetAllVehiclePartsOpen(false);

        private void SetAllVehiclePartsOpen(bool open)
        {
            foreach (var btn in new[] { DoorLfButton, DoorRfButton, DoorLrButton, DoorRrButton, BonnetButton, BootButton })
            {
                if (btn == null || btn.Visibility != Visibility.Visible) continue;
                btn.IsChecked = open;
                if (btn.Tag is string group)
                {
                    vehiclePartTargets[group] = open ? 1f : 0f;
                }
            }
            EnsureVehicleAnimTimerRunning();
        }

        private void VehiclePartToggle_Click(object sender, RoutedEventArgs e)
        {
            if (sender is ToggleButton btn && btn.Tag is string group)
            {
                vehiclePartTargets[group] = btn.IsChecked == true ? 1f : 0f;
                EnsureVehicleAnimTimerRunning();
            }
        }

        private void WheelSteerSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            wheelSteerDegrees = (float)e.NewValue;
            if (WheelSteerValueText != null) WheelSteerValueText.Text = $"{wheelSteerDegrees:0}°";
            ApplyVehicleWheelTransforms();
        }

        private void WheelSpinToggle_Click(object sender, RoutedEventArgs e)
        {
            wheelSpinEnabled = WheelSpinToggle?.IsChecked == true;
            EnsureVehicleAnimTimerRunning();
        }

        private void PaintSwatch_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is Button btn) || !(btn.Tag is string rgbStr)) return;
            var parts = rgbStr.Split(',');
            if (parts.Length == 3 &&
                byte.TryParse(parts[0].Trim(), out var r) &&
                byte.TryParse(parts[1].Trim(), out var g) &&
                byte.TryParse(parts[2].Trim(), out var b))
            {
                renderer?.SetVehiclePaintColor(r, g, b);
            }
        }

        private void EnsureVehicleAnimTimerRunning()
        {
            if (vehicleAnimTimer != null && !vehicleAnimTimer.IsEnabled)
            {
                vehicleAnimTimer.Start();
            }
        }

        private void VehicleAnimTimer_Tick(object sender, EventArgs e)
        {
            var anyActive = wheelSpinEnabled;
            foreach (var group in vehiclePartTargets.Keys.ToList())
            {
                var target = vehiclePartTargets[group];
                var cur = vehiclePartCurrent.TryGetValue(group, out var c) ? c : 0f;
                var diff = target - cur;
                if (MathF.Abs(diff) > 0.004f)
                {
                    cur += diff * 0.18f;
                    anyActive = true;
                }
                else
                {
                    cur = target;
                }
                vehiclePartCurrent[group] = cur;
                ApplyDoorOrHoodTransform(group, cur);
            }

            if (wheelSpinEnabled)
            {
                wheelSpinRadians = (wheelSpinRadians + 0.09f) % (MathF.PI * 2f);
                ApplyVehicleWheelTransforms();
            }

            if (!anyActive && vehicleAnimTimer != null)
            {
                vehicleAnimTimer.Stop();
            }
        }

        internal void SnapVehiclePartsForTest()
        {
            foreach (var group in vehiclePartTargets.Keys.ToList())
            {
                var t = vehiclePartTargets[group];
                vehiclePartCurrent[group] = t;
                ApplyDoorOrHoodTransform(group, t);
            }
            ApplyVehicleWheelTransforms();
        }

        private void ApplyDoorOrHoodTransform(string group, float ratio)
        {
            if (renderer == null) return;
            if (ratio <= 0.0001f)
            {
                renderer.SetPartGroupTransform(group, NumericsMatrix4x4.Identity);
                return;
            }

            if (!vehiclePartPivots.TryGetValue(group, out var pivot)) return;

            NumericsMatrix4x4 rot;
            switch (group.ToLowerInvariant())
            {
                case "door_dside_f":
                case "door_dside_r":
                    rot = NumericsMatrix4x4.CreateRotationY(-1.18f * ratio);
                    break;
                case "door_pside_f":
                case "door_pside_r":
                    rot = NumericsMatrix4x4.CreateRotationY(1.18f * ratio);
                    break;
                case "bonnet":
                    rot = NumericsMatrix4x4.CreateRotationX(0.91f * ratio);
                    break;
                case "boot":
                    rot = bootIsSideHinged
                        ? NumericsMatrix4x4.CreateRotationY((pivot.X < 0f ? -1.42f : 1.42f) * ratio)
                        : NumericsMatrix4x4.CreateRotationX(-1.30f * ratio);
                    break;
                default:
                    return;
            }

            var mat = NumericsMatrix4x4.CreateTranslation(-pivot) * rot * NumericsMatrix4x4.CreateTranslation(pivot);
            renderer.SetPartGroupTransform(group, mat);
        }

        private void ApplyVehicleWheelTransforms()
        {
            if (renderer == null) return;
            var steerRad = wheelSteerDegrees * MathF.PI / 180f;
            var spinRad = -wheelSpinRadians;
            foreach (var w in new[] { "wheel_lf", "wheel_rf", "wheel_lr", "wheel_rr" })
            {
                if (!vehiclePartPivots.TryGetValue(w, out var pivot)) continue;
                var isFront = w == "wheel_lf" || w == "wheel_rf";
                var localSteer = isFront ? steerRad : 0f;
                if (MathF.Abs(localSteer) < 0.0001f && MathF.Abs(spinRad) < 0.0001f)
                {
                    renderer.SetPartGroupTransform(w, NumericsMatrix4x4.Identity);
                    continue;
                }
                var mat = NumericsMatrix4x4.CreateTranslation(-pivot) *
                          NumericsMatrix4x4.CreateRotationX(spinRad) *
                          NumericsMatrix4x4.CreateRotationY(localSteer) *
                          NumericsMatrix4x4.CreateTranslation(pivot);
                renderer.SetPartGroupTransform(w, mat);
            }
        }

        private async Task DiscoverVehicleTuningAsync(CancellationToken token)
        {
            try
            {
                var archiveToScan = sourceArchivePath;
                if (string.IsNullOrWhiteSpace(archiveToScan) || !File.Exists(archiveToScan))
                {
                    var dir = Path.GetDirectoryName(extractedPath);
                    for (var up = 0; up < 3 && !string.IsNullOrEmpty(dir); up++)
                    {
                        var modRpf = Directory.EnumerateFiles(dir, "*_mods.rpf").FirstOrDefault()
                            ?? Directory.EnumerateFiles(dir, "dlc.rpf").FirstOrDefault();
                        if (!string.IsNullOrEmpty(modRpf))
                        {
                            archiveToScan = modRpf;
                            break;
                        }
                        dir = Path.GetDirectoryName(dir);
                    }
                }

                if (string.IsNullOrWhiteSpace(archiveToScan))
                {
                    if (VehicleModsStatusText != null) VehicleModsStatusText.Text = "Архив модов не найден";
                    return;
                }

                var pkg = await VehicleTuningService.DiscoverAsync(archiveToScan, sourcePath, displayName, token);
                if (token.IsCancellationRequested) return;

                vehicleTuningPackage = pkg;
                if (OpenCompanionYcdButton != null && !string.IsNullOrWhiteSpace(pkg.CompanionYcdEntryPath))
                {
                    OpenCompanionYcdButton.Content = $"Открыть {pkg.CompanionYcdName}";
                    OpenCompanionYcdButton.Visibility = Visibility.Visible;
                }

                if (pkg.Categories.Count == 0)
                {
                    if (VehicleModsStatusText != null) VehicleModsStatusText.Text = "Детали тюнинга не найдены";
                    return;
                }

                var totalMods = pkg.Categories.Sum(c => Math.Max(0, c.Options.Count - 1));
                if (VehicleModsStatusText != null)
                {
                    VehicleModsStatusText.Text = $"{pkg.ModsRpfName}: {totalMods} деталей ({pkg.Categories.Count} категорий)";
                }

                if (VehicleModsCategoriesPanel != null)
                {
                    VehicleModsCategoriesPanel.Children.Clear();
                    modCategoryComboBoxes.Clear();
                    foreach (var cat in pkg.Categories)
                    {
                        var label = new TextBlock
                        {
                            Text = cat.Name,
                            FontSize = 10,
                            Margin = new Thickness(0, 4, 0, 2)
                        };
                        label.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                        var combo = new ComboBox
                        {
                            ItemsSource = cat.Options,
                            SelectedIndex = 0,
                            Height = 26,
                            FontSize = 10.5,
                            Tag = cat.Name,
                            Margin = new Thickness(0, 0, 0, 4)
                        };
                        combo.SelectionChanged += ModCategoryCombo_SelectionChanged;
                        VehicleModsCategoriesPanel.Children.Add(label);
                        VehicleModsCategoriesPanel.Children.Add(combo);
                        modCategoryComboBoxes.Add(combo);
                    }
                }
                if (ResetModsButton != null) ResetModsButton.Visibility = Visibility.Visible;

                await AutoEquipMissingStockBumpersAsync(pkg, token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (VehicleModsStatusText != null) VehicleModsStatusText.Text = "Ошибка тюнинга: " + ex.Message;
            }
        }

        private async Task AutoEquipMissingStockBumpersAsync(VehicleTuningPackage pkg, CancellationToken token)
        {
            if (pkg == null || baseScene == null) return;
            var frontBumperMissing = IsStockPartMissing(pkg, baseScene, "Бампер перед", "bumper_f");
            var rearBumperMissing = IsStockPartMissing(pkg, baseScene, "Бампер зад", "bumper_r");
            var grillMissing = frontBumperMissing && IsStockPartMissing(pkg, baseScene, "Решётка", "misc_c", requireZeroTurnOff: false);

            var targets = new List<string>(3);
            if (frontBumperMissing) targets.Add("Бампер перед");
            if (rearBumperMissing) targets.Add("Бампер зад");
            if (grillMissing) targets.Add("Решётка");
            if (targets.Count == 0) return;

            foreach (var catName in targets)
            {
                var cat = pkg.Categories.FirstOrDefault(c => string.Equals(c.Name, catName, StringComparison.OrdinalIgnoreCase));
                var firstMod = cat?.Options.FirstOrDefault(o => !o.IsStock && !string.IsNullOrWhiteSpace(o.EntryPath));
                if (firstMod == null) continue;

                await EquipTuningOptionAsync(firstMod, animateInstallAndCamera: false);
                var combo = modCategoryComboBoxes.FirstOrDefault(cb => string.Equals(cb.Tag as string, catName, StringComparison.OrdinalIgnoreCase));
                if (combo != null)
                {
                    updatingModSelectors = true;
                    try { combo.SelectedItem = firstMod; }
                    finally { updatingModSelectors = false; }
                }
            }
        }

        private static bool IsStockPartMissing(
            VehicleTuningPackage pkg,
            NativeModelScene scene,
            string categoryName,
            string expectedBone,
            bool requireZeroTurnOff = true)
        {
            var cat = pkg?.Categories.FirstOrDefault(c => string.Equals(c.Name, categoryName, StringComparison.OrdinalIgnoreCase));
            if (cat == null) return false;
            var nonStock = cat.Options.Where(o => !o.IsStock && !string.IsNullOrWhiteSpace(o.EntryPath)).ToList();
            if (nonStock.Count == 0) return false;

            var hasStockBone = scene.BonePivotsYUp.ContainsKey(expectedBone) ||
                               scene.Meshes.Any(m => string.Equals(m.BoneName, expectedBone, StringComparison.OrdinalIgnoreCase));
            if (hasStockBone) return false;

            if (requireZeroTurnOff && nonStock.Any(o => o.TurnOffBones != null && o.TurnOffBones.Count > 0))
            {
                return false;
            }
            return true;
        }

        private async void ModCategoryCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (updatingModSelectors || !(sender is ComboBox combo) || !(combo.SelectedItem is VehicleModOption opt)) return;
            await EquipTuningOptionAsync(opt, animateInstallAndCamera: true);
        }

        private readonly Dictionary<string, int> vehicleModCategoryVersions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        internal async Task EquipTuningOptionAsync(VehicleModOption opt, bool animateInstallAndCamera = true)
        {
            if (opt == null || baseScene == null || vehicleTuningPackage == null || renderer == null) return;
            var token = loadCancellation?.Token ?? CancellationToken.None;
            vehicleModCategoryVersions.TryGetValue(opt.Category, out var prevVer);
            var reqVer = prevVer + 1;
            vehicleModCategoryVersions[opt.Category] = reqVer;

            try
            {
                if (opt.IsStock)
                {
                    equippedVehicleMods.Remove(opt.Category);
                    equippedVehicleModOrder.RemoveAll(c => string.Equals(c, opt.Category, StringComparison.OrdinalIgnoreCase));
                    renderer.UpdateBaseMeshStockVisibility(CollectHiddenVehicleBones());
                    renderer.ApplyTuningModCategory(opt.Category, null, baseScene, animateInstallAndCamera: false);
                    RefreshCompositeVehicleUi();
                    StatusText.Text = "Тюнинг сброшен: " + opt.Category;
                    return;
                }

                var cacheKey = $"{opt.EntryPath}|{opt.AttachBone}|{opt.Category}";
                if (!cachedTuningModMeshes.TryGetValue(cacheKey, out var loadedMeshes))
                {
                    StatusText.Text = $"Загрузка тюнинга: {opt.DisplayName}…";
                    var cacheRoot = Path.Combine(sceneDirectory, "mods_cache");
                    loadedMeshes = new List<NativeMesh>();

                    var mainPath = await VehicleTuningService.ExtractEntryToCacheAsync(
                        vehicleTuningPackage.ArchivePath, opt.EntryPath, cacheRoot, token);
                    if (!string.IsNullOrEmpty(mainPath) && File.Exists(mainPath))
                    {
                        var mainMeshes = await Task.Run(() =>
                            InProcessModelSceneLoader.LoadTuningModMeshes(mainPath, baseScene, opt.AttachBone, opt.Category, token), token);
                        loadedMeshes.AddRange(mainMeshes);
                    }

                    foreach (var linked in opt.LinkedEntries)
                    {
                        var linkedPath = await VehicleTuningService.ExtractEntryToCacheAsync(
                            vehicleTuningPackage.ArchivePath, linked.EntryPath, cacheRoot, token);
                        if (!string.IsNullOrEmpty(linkedPath) && File.Exists(linkedPath))
                        {
                            var linkedMeshes = await Task.Run(() =>
                                InProcessModelSceneLoader.LoadTuningModMeshes(linkedPath, baseScene, linked.AttachBone, opt.Category, token), token);
                            loadedMeshes.AddRange(linkedMeshes);
                        }
                    }

                    cachedTuningModMeshes[cacheKey] = loadedMeshes;
                }

                if (token.IsCancellationRequested || renderer == null ||
                    !vehicleModCategoryVersions.TryGetValue(opt.Category, out var curVer) || curVer != reqVer)
                {
                    return;
                }

                equippedVehicleMods[opt.Category] = (opt, loadedMeshes);
                equippedVehicleModOrder.RemoveAll(c => string.Equals(c, opt.Category, StringComparison.OrdinalIgnoreCase));
                equippedVehicleModOrder.Add(opt.Category);

                renderer.UpdateBaseMeshStockVisibility(CollectHiddenVehicleBones());
                renderer.ApplyTuningModCategory(opt.Category, loadedMeshes, baseScene, animateInstallAndCamera: animateInstallAndCamera);
                RefreshCompositeVehicleUi();
                StatusText.Text = "Установлен мод: " + opt.DisplayName;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                StatusText.Text = "Ошибка установки мода: " + ex.Message;
            }
        }

        private void ResetMods_Click(object sender, RoutedEventArgs e)
        {
            equippedVehicleMods.Clear();
            equippedVehicleModOrder.Clear();
            updatingModSelectors = true;
            try
            {
                foreach (var cb in modCategoryComboBoxes) cb.SelectedIndex = 0;
            }
            finally
            {
                updatingModSelectors = false;
            }
            renderer?.UpdateBaseMeshStockVisibility(null);
            renderer?.ClearAllTuningModCategories();
            RefreshCompositeVehicleUi();
            StatusText.Text = "Установлен стоковый вид";
        }

        private HashSet<string> CollectHiddenVehicleBones()
        {
            var hiddenBones = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var eq in equippedVehicleMods.Values)
            {
                if (eq.Option?.TurnOffBones == null) continue;
                foreach (var b in eq.Option.TurnOffBones)
                {
                    if (!string.IsNullOrWhiteSpace(b)) hiddenBones.Add(b);
                }
            }
            return hiddenBones;
        }

        private void RefreshCompositeVehicleUi()
        {
            if (baseScene == null) return;

            var composite = new NativeModelScene
            {
                DirectoryPath = baseScene.DirectoryPath,
                IsPropOrientationCorrected = baseScene.IsPropOrientationCorrected,
                HasPedMounted = baseScene.HasPedMounted,
                IsFragment = baseScene.IsFragment,
                IsVehicleFragment = baseScene.IsVehicleFragment
            };
            foreach (var kv in baseScene.EmbeddedTextures) composite.EmbeddedTextures[kv.Key] = kv.Value;
            foreach (var kv in baseScene.BonePivotsYUp) composite.BonePivotsYUp[kv.Key] = kv.Value;
            foreach (var kv in baseScene.BoneMatricesGta) composite.BoneMatricesGta[kv.Key] = kv.Value;
            composite.Bones.AddRange(baseScene.Bones);

            foreach (var m in baseScene.Meshes)
            {
                composite.Meshes.Add(m);
                if (!m.IsHitboxMesh)
                {
                    composite.VertexCount += m.Positions?.Length ?? 0;
                    composite.TriangleCount += (m.Indices?.Length ?? 0) / 3;
                }
            }
            foreach (var category in equippedVehicleModOrder)
            {
                if (!equippedVehicleMods.TryGetValue(category, out var eq) || eq.Meshes == null) continue;
                foreach (var m in eq.Meshes)
                {
                    composite.Meshes.Add(m);
                    composite.VertexCount += m.Positions?.Length ?? 0;
                    composite.TriangleCount += (m.Indices?.Length ?? 0) / 3;
                }
            }

            currentScene = composite;
            UpdateFooterMetrics(composite);
            PopulateSceneTree(composite, BuildParsedPackageMetadataOnly(composite));
        }

        private async void OpenCompanionYcd_Click(object sender, RoutedEventArgs e)
        {
            if (vehicleTuningPackage == null || string.IsNullOrWhiteSpace(vehicleTuningPackage.CompanionYcdEntryPath)) return;
            try
            {
                var cacheRoot = Path.Combine(sceneDirectory, "ycd_cache");
                var localYcd = await VehicleTuningService.ExtractEntryToCacheAsync(
                    vehicleTuningPackage.ArchivePath,
                    vehicleTuningPackage.CompanionYcdEntryPath,
                    cacheRoot,
                    loadCancellation?.Token ?? CancellationToken.None);
                if (!string.IsNullOrEmpty(localYcd) && File.Exists(localYcd))
                {
                    new AnimationViewerWindow(localYcd, vehicleTuningPackage.CompanionYcdName, sourceArchive: vehicleTuningPackage.ArchivePath,
                        sourceEntry: vehicleTuningPackage.CompanionYcdEntryPath) { Owner = this }.Show();
                }
            }
            catch (Exception ex)
            {
                StatusText.Text = "Ошибка открытия YCD: " + ex.Message;
            }
        }

        #region Weapon Studio & Animated PED Stances

        private async Task DiscoverWeaponAttachmentsAsync(CancellationToken token)
        {
            try
            {
                var archiveToScan = sourceArchivePath;
                if (string.IsNullOrWhiteSpace(archiveToScan) || !File.Exists(archiveToScan))
                {
                    var dir = Path.GetDirectoryName(extractedPath);
                    for (var up = 0; up < 3 && !string.IsNullOrEmpty(dir); up++)
                    {
                        var rpf = Directory.EnumerateFiles(dir, "*.rpf").FirstOrDefault();
                        if (!string.IsNullOrEmpty(rpf))
                        {
                            archiveToScan = rpf;
                            break;
                        }
                        dir = Path.GetDirectoryName(dir);
                    }
                }

                var pkg = await Task.Run(() => WeaponAttachmentService.DiscoverAsync(archiveToScan, extractedPath, displayName, baseScene, token), token);
                if (token.IsCancellationRequested) return;
                weaponAttachmentPackage = pkg;

                if (pkg.Categories.Count == 0)
                {
                    if (WeaponAttachmentsStatusText != null) WeaponAttachmentsStatusText.Text = "Компоненты не найдены";
                    return;
                }

                var totalOpts = pkg.Categories.Sum(c => Math.Max(0, c.Options.Count - 1));
                if (WeaponAttachmentsStatusText != null)
                {
                    WeaponAttachmentsStatusText.Text = $"Доступно {totalOpts} компонентов ({pkg.Categories.Count} слотов)";
                }

                WeaponAttachmentOption defaultMag = null;
                if (WeaponAttachmentsCategoriesPanel != null)
                {
                    WeaponAttachmentsCategoriesPanel.Children.Clear();
                    weaponAttachmentComboBoxes.Clear();
                    updatingModSelectors = true;
                    try
                    {
                        foreach (var cat in pkg.Categories)
                        {
                            var label = new TextBlock
                            {
                                Text = cat.Name,
                                FontSize = 10,
                                Margin = new Thickness(0, 4, 0, 2)
                            };
                            label.SetResourceReference(TextBlock.ForegroundProperty, "Muted");

                            var defaultIndex = cat.Options.FindIndex(o => o.IsDefault);
                            if (defaultIndex < 0) defaultIndex = 0;
                            if (defaultIndex > 0 && string.Equals(cat.Name, "Магазин", StringComparison.OrdinalIgnoreCase))
                            {
                                defaultMag = cat.Options[defaultIndex];
                            }

                            var combo = new ComboBox
                            {
                                ItemsSource = cat.Options,
                                SelectedIndex = defaultIndex,
                                Height = 26,
                                FontSize = 10.5,
                                Tag = cat.Name,
                                Margin = new Thickness(0, 0, 0, 4)
                            };
                            combo.SelectionChanged += WeaponAttachmentCombo_SelectionChanged;
                            WeaponAttachmentsCategoriesPanel.Children.Add(label);
                            WeaponAttachmentsCategoriesPanel.Children.Add(combo);
                            weaponAttachmentComboBoxes.Add(combo);
                        }
                    }
                    finally
                    {
                        updatingModSelectors = false;
                    }
                }

                if (ResetWeaponAttachmentsButton != null) ResetWeaponAttachmentsButton.Visibility = Visibility.Visible;
                if (defaultMag != null)
                {
                    await EquipWeaponAttachmentAsync(defaultMag);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (WeaponAttachmentsStatusText != null) WeaponAttachmentsStatusText.Text = "Ошибка компонентов: " + ex.Message;
            }
        }

        private async void WeaponAttachmentCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (updatingModSelectors || !(sender is ComboBox combo) || !(combo.SelectedItem is WeaponAttachmentOption opt)) return;
            await EquipWeaponAttachmentAsync(opt);
        }

        private Task InvokeOnUiThreadAsync(Action action)
        {
            if (Dispatcher.CheckAccess())
            {
                action();
                return Task.CompletedTask;
            }
            return Dispatcher.InvokeAsync(action).Task;
        }

        internal async Task EquipWeaponAttachmentAsync(WeaponAttachmentOption opt)
        {
            if (opt == null || baseScene == null || weaponAttachmentPackage == null) return;
            var token = loadCancellation?.Token ?? CancellationToken.None;
            weaponAttachmentCategoryVersions.TryGetValue(opt.Category, out var prevVer);
            var reqVer = prevVer + 1;
            weaponAttachmentCategoryVersions[opt.Category] = reqVer;
            try
            {
                if (opt.IsNone)
                {
                    equippedWeaponAttachments.Remove(opt.Category);
                    if (renderer != null && currentScene != null)
                    {
                        await ApplyWeaponAttachmentIncrementalOnUiAsync(opt.Category, null, opt.Category, removed: true, token);
                    }
                    else
                    {
                        await RebuildWeaponCompositeSceneAsync(token, preserveCamera: true);
                    }
                    await InvokeOnUiThreadAsync(() => StatusText.Text = "Компонент снят: " + opt.Category);
                    return;
                }

                var cacheKey = $"{opt.Category}|{opt.ArchiveEntryPath}|{opt.LocalFilePath}|{opt.WeaponAttachBone}|{opt.ComponentAnchorBone}";
                List<NativeMesh> loadedMeshes;
                if (!cachedWeaponAttachmentMeshes.TryGetValue(cacheKey, out loadedMeshes))
                {
                    await InvokeOnUiThreadAsync(() => StatusText.Text = $"Установка компонента: {opt.DisplayName}…");
                    var cacheRoot = Path.Combine(sceneDirectory, "weapon_att_cache");
                    var attPath = !string.IsNullOrWhiteSpace(opt.LocalFilePath) && File.Exists(opt.LocalFilePath)
                        ? opt.LocalFilePath
                        : await VehicleTuningService.ExtractEntryToCacheAsync(weaponAttachmentPackage.ArchivePath, opt.ArchiveEntryPath, cacheRoot, token);

                    string companionYtdDir = null;
                    if (!string.IsNullOrWhiteSpace(weaponAttachmentPackage.ArchivePath))
                    {
                        if (!string.IsNullOrWhiteSpace(opt.CompanionYtdArchiveEntryPath))
                        {
                            var ytdDest = await VehicleTuningService.ExtractEntryToCacheAsync(weaponAttachmentPackage.ArchivePath, opt.CompanionYtdArchiveEntryPath, cacheRoot, token);
                            if (!string.IsNullOrWhiteSpace(ytdDest)) companionYtdDir = Path.GetDirectoryName(ytdDest);
                        }
                        if (!companionWeaponYtdsExtracted)
                        {
                            companionWeaponYtdsExtracted = true;
                            foreach (var compYtd in weaponAttachmentPackage.CompanionYtdEntryPaths.Take(4))
                            {
                                var compDest = await VehicleTuningService.ExtractEntryToCacheAsync(weaponAttachmentPackage.ArchivePath, compYtd, cacheRoot, token);
                                var dir = !string.IsNullOrWhiteSpace(compDest) ? Path.GetDirectoryName(compDest) : null;
                                if (!string.IsNullOrWhiteSpace(dir)) extractedCompanionWeaponYtdDirs.Add(dir);
                            }
                        }
                    }

                    if (token.IsCancellationRequested ||
                        !weaponAttachmentCategoryVersions.TryGetValue(opt.Category, out var curVer) || curVer != reqVer)
                    {
                        return;
                    }

                    var extraDirs = new List<string>();
                    if (!string.IsNullOrWhiteSpace(attPath)) extraDirs.Add(Path.GetDirectoryName(attPath));
                    if (!string.IsNullOrWhiteSpace(companionYtdDir)) extraDirs.Add(companionYtdDir);
                    if (!string.IsNullOrWhiteSpace(Path.GetDirectoryName(extractedPath))) extraDirs.Add(Path.GetDirectoryName(extractedPath));
                    foreach (var d in extractedCompanionWeaponYtdDirs) extraDirs.Add(d);
                    var portableAttDir = WeaponAttachmentService.LocatePortableAttachmentsDir();
                    if (!string.IsNullOrWhiteSpace(portableAttDir)) extraDirs.Add(portableAttDir);

                    loadedMeshes = (!string.IsNullOrEmpty(attPath) && File.Exists(attPath))
                        ? await Task.Run(() => InProcessModelSceneLoader.LoadWeaponAttachmentMeshes(
                            attPath,
                            baseScene,
                            opt.WeaponAttachBone,
                            opt.ComponentAnchorBone,
                            opt.Category,
                            extraDirs,
                            token), token)
                        : new List<NativeMesh>();

                    foreach (var m in loadedMeshes)
                    {
                        m.IsWeaponAttachment = true;
                        m.WeaponAttachmentCategory = opt.Category;
                    }

                    cachedWeaponAttachmentMeshes[cacheKey] = loadedMeshes;
                }

                if (token.IsCancellationRequested ||
                    !weaponAttachmentCategoryVersions.TryGetValue(opt.Category, out var curAfter) || curAfter != reqVer)
                {
                    return;
                }

                equippedWeaponAttachments[opt.Category] = (opt, loadedMeshes);
                if (renderer != null && currentScene != null)
                {
                    await ApplyWeaponAttachmentIncrementalOnUiAsync(opt.Category, loadedMeshes, opt.DisplayName, removed: false, token);
                }
                else
                {
                    await RebuildWeaponCompositeSceneAsync(token, preserveCamera: true);
                }
                await InvokeOnUiThreadAsync(() => StatusText.Text = "Установлен компонент: " + opt.DisplayName);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                await InvokeOnUiThreadAsync(() => StatusText.Text = "Ошибка установки обвеса: " + ex.Message);
            }
        }

        private Task ApplyWeaponAttachmentIncrementalOnUiAsync(
            string category,
            IReadOnlyList<NativeMesh> meshes,
            string displayLabel,
            bool removed,
            CancellationToken token)
        {
            return InvokeOnUiThreadAsync(() =>
            {
                if (token.IsCancellationRequested || renderer == null || currentScene == null) return;
                renderer.ApplyMountedWeaponAttachmentCategory(currentScene, category, removed ? null : meshes, baseScene);
                weaponPedController?.UpdateMountedWeaponMeshes(currentScene);
                weaponPedController?.StepAndApply(renderer, weaponRenderStopwatch.Elapsed.TotalSeconds, forceApply: true);
                PopulateSceneTree(currentScene, BuildParsedPackageMetadataOnly(currentScene));
                UpdateWeaponFooterMetricsFromScene();
            });
        }

        private void UpdateWeaponFooterMetricsFromScene()
        {
            if (currentScene == null) return;
            var verts = 0;
            var tris = 0;
            foreach (var m in currentScene.Meshes)
            {
                if (m.IsPedMesh) continue;
                verts += m.Positions?.Length ?? 0;
                tris += (m.Indices?.Length ?? 0) / 3;
            }
            FooterVerticesText.Text = string.Format(CultureInfo.CurrentCulture, "{0:N0} vertices", verts);
            FooterTrianglesText.Text = string.Format(CultureInfo.CurrentCulture, "{0:N0} triangles", tris);
        }

        private async void ResetWeaponAttachments_Click(object sender, RoutedEventArgs e)
        {
            equippedWeaponAttachments.Clear();
            updatingModSelectors = true;
            try
            {
                foreach (var cb in weaponAttachmentComboBoxes) cb.SelectedIndex = 0;
            }
            finally
            {
                updatingModSelectors = false;
            }
            if (renderer != null && currentScene != null)
            {
                renderer.ClearMountedWeaponAttachmentCategories(currentScene);
                weaponPedController?.UpdateMountedWeaponMeshes(currentScene);
                weaponPedController?.StepAndApply(renderer, weaponRenderStopwatch.Elapsed.TotalSeconds, forceApply: true);
                PopulateSceneTree(currentScene, BuildParsedPackageMetadataOnly(currentScene));
                UpdateWeaponFooterMetricsFromScene();
            }
            else
            {
                await RebuildWeaponCompositeSceneAsync(loadCancellation?.Token ?? CancellationToken.None, preserveCamera: true);
            }
            StatusText.Text = "Все обвесы сняты";
        }

        private async Task RebuildWeaponCompositeSceneAsync(CancellationToken token, bool preserveCamera)
        {
            if (baseScene == null || renderer == null) return;
            var version = ++weaponCompositionVersion;
            var weaponBase = baseScene;

            var weaponWithAtts = new NativeModelScene
            {
                DirectoryPath = baseScene.DirectoryPath,
                IsPropOrientationCorrected = baseScene.IsPropOrientationCorrected,
                HasPedMounted = false,
                IsFragment = baseScene.IsFragment,
                IsWeapon = true,
                NativeSkeletonTemplate = weaponBase.NativeSkeletonTemplate
            };
            foreach (var kv in baseScene.EmbeddedTextures) weaponWithAtts.EmbeddedTextures[kv.Key] = kv.Value;
            foreach (var kv in baseScene.BonePivotsYUp) weaponWithAtts.BonePivotsYUp[kv.Key] = kv.Value;
            foreach (var kv in baseScene.BoneMatricesGta) weaponWithAtts.BoneMatricesGta[kv.Key] = kv.Value;
            weaponWithAtts.Bones.AddRange(baseScene.Bones);

            foreach (var m in baseScene.Meshes)
            {
                weaponWithAtts.Meshes.Add(m);
                weaponWithAtts.VertexCount += m.Positions?.Length ?? 0;
                weaponWithAtts.TriangleCount += (m.Indices?.Length ?? 0) / 3;
            }
            foreach (var eq in equippedWeaponAttachments.Values)
            {
                foreach (var m in eq.Meshes)
                {
                    weaponWithAtts.Meshes.Add(m);
                    weaponWithAtts.VertexCount += m.Positions?.Length ?? 0;
                    weaponWithAtts.TriangleCount += (m.Indices?.Length ?? 0) / 3;
                }
            }

            NativeModelScene nextScene = weaponWithAtts;
            WeaponPedAnimationController nextController = null;
            if (pedVisible)
            {
                var gender = activePedGender;
                nextScene = await Task.Run(() => FreemodePedService.ComposeWeaponWithPed(weaponWithAtts, gender, token), token);
                if (version != weaponCompositionVersion) return;
                nextController = await Task.Run(() => WeaponPedAnimationController.TryCreate(nextScene, weaponBase, gender, displayName, token), token);
            }

            if (version != weaponCompositionVersion) return;
            var parsed = await Task.Run(() => BuildParsedPackage(nextScene, token), token);
            if (token.IsCancellationRequested || renderer == null) return;

            await InvokeOnUiThreadAsync(() =>
            {
                if (token.IsCancellationRequested || renderer == null || version != weaponCompositionVersion) return;
                currentScene = nextScene;
                weaponPedController = nextController;
                renderer.SetPreparedScene(parsed.PreparedScene, preserveCamera: preserveCamera);
                PopulateSceneTree(nextScene, parsed);
                SkeletonToggleButton.Visibility = nextScene.Bones.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                renderer.SetSkeleton(skeletonVisible);

                if (WeaponPedAnimsPanel != null)
                {
                    WeaponPedAnimsPanel.Visibility = pedVisible && weaponPedController != null ? Visibility.Visible : Visibility.Collapsed;
                }
                if (PedLocomotionAnimsPanel != null)
                {
                    PedLocomotionAnimsPanel.Visibility = Visibility.Collapsed;
                }

                if (weaponPedController != null)
                {
                    if (!weaponPedController.HasStance(activeWeaponStanceKey))
                        activeWeaponStanceKey = weaponPedController.ActiveStanceKey;
                    weaponPedController.SetStance(activeWeaponStanceKey);
                    weaponPedController.SetPlaying(weaponPedAnimPlaying);
                    weaponPedController.StepAndApply(renderer, weaponRenderStopwatch.Elapsed.TotalSeconds, forceApply: true);
                    if (!preserveCamera)
                    {
                        renderer.SetFramingOverride(
                            NumericsVector3.Zero,
                            1.08f,
                            34f * MathF.PI / 180f,
                            10f * MathF.PI / 180f,
                            snap: true);
                    }
                }

                UpdateWeaponPedAnimButtons();
                UpdatePedUiState();
                UpdateFooterMetrics(weaponWithAtts);
            });
        }

        private void WeaponPedAnimButton_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is ToggleButton btn) || !(btn.Tag is string stanceKey)) return;
            if (weaponPedController?.HasStance(stanceKey) != true) return;
            activeWeaponStanceKey = stanceKey;
            weaponPedAnimPlaying = true;
            if (weaponPedController != null)
            {
                weaponPedController.SetStance(stanceKey);
                weaponPedController.SetPlaying(true);
                weaponPedController.StepAndApply(renderer, weaponRenderStopwatch.Elapsed.TotalSeconds, forceApply: true);
            }
            UpdateWeaponPedAnimButtons();
        }

        private void WeaponPedAnimPlayPause_Click(object sender, RoutedEventArgs e)
        {
            weaponPedAnimPlaying = !weaponPedAnimPlaying;
            weaponPedController?.SetPlaying(weaponPedAnimPlaying);
            UpdateWeaponPedAnimButtons();
        }

        internal void SetWeaponPedStanceForTest(string stanceKey, float timeSeconds)
        {
            if (weaponPedController?.HasStance(stanceKey) != true || renderer == null) return;
            activeWeaponStanceKey = stanceKey;
            weaponPedController.SetStance(stanceKey);
            weaponPedController.SetPlaying(false);
            weaponPedController.SetTimeForTest(timeSeconds);
            weaponPedController.StepAndApply(renderer, weaponRenderStopwatch.Elapsed.TotalSeconds, forceApply: true);
            UpdateWeaponPedAnimButtons();
        }

        private void UpdateWeaponPedAnimButtons()
        {
            var buttons = new[] { WeaponAnimIdleButton, WeaponAnimAimButton, WeaponAnimFireButton, WeaponAnimReloadButton, WeaponAnimRunButton };
            foreach (var btn in buttons)
            {
                if (btn == null) continue;
                var key = btn.Tag as string;
                var label = weaponPedController?.GetStanceLabel(key);
                btn.Visibility = label != null ? Visibility.Visible : Visibility.Collapsed;
                if (label != null) btn.Content = label;
                btn.IsChecked = string.Equals(key, activeWeaponStanceKey, StringComparison.OrdinalIgnoreCase);
            }
            if (WeaponAnimPlayPauseButton != null)
            {
                WeaponAnimPlayPauseButton.Content = weaponPedAnimPlaying ? "❚❚ Пауза" : "▶ Старт";
            }
        }

        private void PedLocomotionAnimButton_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is ToggleButton btn) || !(btn.Tag is string stanceKey)) return;
            activePedLocomotionKey = stanceKey;
            pedLocomotionPlaying = true;
            if (weaponPedController != null && baseScene?.IsWeapon != true)
            {
                weaponPedController.SetStance(stanceKey);
                weaponPedController.SetPlaying(true);
                weaponPedController.StepAndApply(renderer, weaponRenderStopwatch.Elapsed.TotalSeconds, forceApply: true);
            }
            UpdatePedLocomotionAnimButtons();
        }

        private void PedLocomotionAnimPlayPause_Click(object sender, RoutedEventArgs e)
        {
            pedLocomotionPlaying = !pedLocomotionPlaying;
            if (weaponPedController != null && baseScene?.IsWeapon != true)
            {
                weaponPedController.SetPlaying(pedLocomotionPlaying);
            }
            UpdatePedLocomotionAnimButtons();
        }

        internal void SetPedStanceForTest(string stanceKey, float timeSeconds)
        {
            activePedLocomotionKey = stanceKey;
            if (weaponPedController == null || renderer == null) return;
            weaponPedController.SetStance(stanceKey);
            weaponPedController.SetPlaying(false);
            weaponPedController.SetTimeForTest(timeSeconds);
            weaponPedController.StepAndApply(renderer, weaponRenderStopwatch.Elapsed.TotalSeconds, forceApply: true);
            UpdatePedLocomotionAnimButtons();
        }

        internal bool HasLoadedPedLocomotionStance(string key) => weaponPedController?.HasStance(key) == true;

        private void UpdatePedLocomotionAnimButtons()
        {
            var buttons = new[] { PedAnimIdleButton, PedAnimWalkButton, PedAnimCrouchButton, PedAnimDanceButton, PedAnimSmokeButton };
            foreach (var btn in buttons)
            {
                if (btn == null) continue;
                var key = btn.Tag as string;
                var available = weaponPedController == null || weaponPedController.HasStance(key);
                btn.IsEnabled = available;
                btn.IsChecked = available && string.Equals(key, activePedLocomotionKey, StringComparison.OrdinalIgnoreCase);
            }
            if (PedAnimPlayPauseButton != null)
            {
                PedAnimPlayPauseButton.Content = pedLocomotionPlaying ? "❚❚ Пауза" : "▶ Старт";
            }
        }

        private async Task DiscoverClothingYtdsAsync(NativeModelScene scene, CancellationToken token)
        {
            if (scene == null || scene.IsWeapon || scene.IsVehicleFragment) return;
            var modelDir = !string.IsNullOrWhiteSpace(extractedPath) ? Path.GetDirectoryName(extractedPath) : null;
            var isWearableCandidate = !string.IsNullOrEmpty(detectedPedSlot) ||
                FreemodePedService.HasFreemodeHint(sourcePath, displayName) ||
                (!scene.IsFragment && scene.Bones != null && scene.Bones.Count > 0);

            var byFileName = new Dictionary<string, (string FileName, string LocalPath, string ArchivePath)>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(modelDir) && Directory.Exists(modelDir))
            {
                var diskYtds = ModelTextureMatcher.FindMatchingYtdNames(
                    displayName,
                    Directory.EnumerateFiles(modelDir, "*.ytd"),
                    Path.GetFileName);
                foreach (var p in diskYtds)
                {
                    var fn = Path.GetFileName(p);
                    if (!string.IsNullOrWhiteSpace(fn) && !byFileName.ContainsKey(fn))
                    {
                        byFileName[fn] = (fn, p, string.Empty);
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(sourceArchivePath) && File.Exists(sourceArchivePath))
            {
                try
                {
                    var allEntries = await VehicleTuningService.SearchArchiveEntriesAsync(sourceArchivePath, token);
                    var archivePrefix = Path.GetFileName(sourceArchivePath) + "\\";
                    string NormalizeDir(string p)
                    {
                        var norm = (p ?? string.Empty).Replace('/', '\\').Trim('\\');
                        if (norm.StartsWith(archivePrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            norm = norm.Substring(archivePrefix.Length);
                        }
                        return norm;
                    }
                    var normalizedSource = NormalizeDir(sourcePath);
                    var lastSlash = normalizedSource.LastIndexOf('\\');
                    var parentDir = lastSlash >= 0 ? normalizedSource.Substring(0, lastSlash) : string.Empty;
                    var sameDirEntries = allEntries
                        .Where(e => !e.IsDirectory && e.Name.EndsWith(".ytd", StringComparison.OrdinalIgnoreCase))
                        .Where(e =>
                        {
                            var ep = NormalizeDir(e.Path);
                            var idx = ep.LastIndexOf('\\');
                            var dir = idx >= 0 ? ep.Substring(0, idx) : string.Empty;
                            return string.Equals(dir, parentDir, StringComparison.OrdinalIgnoreCase);
                        })
                        .ToList();
                    var archiveYtds = ModelTextureMatcher.FindMatchingYtdNames(displayName, sameDirEntries, e => e.Name);
                    foreach (var ae in archiveYtds)
                    {
                        if (byFileName.TryGetValue(ae.Name, out var existing))
                        {
                            if (string.IsNullOrEmpty(existing.ArchivePath))
                            {
                                byFileName[ae.Name] = (existing.FileName, existing.LocalPath, ae.Path);
                            }
                        }
                        else
                        {
                            byFileName[ae.Name] = (ae.Name, string.Empty, ae.Path);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch
                {
                }
            }

            if (token.IsCancellationRequested) return;

            var orderedNames = ModelTextureMatcher.FindMatchingYtdNames(displayName, byFileName.Values, v => v.FileName);
            var options = orderedNames.Select(v => new ClothingYtdOption
            {
                FileName = v.FileName,
                LocalFilePath = v.LocalPath,
                ArchiveEntryPath = v.ArchivePath,
                DisplayLabel = FormatYtdVariantLabel(v.FileName)
            }).ToList();

            await InvokeOnUiThreadAsync(() =>
            {
                clothingYtdOptions.Clear();
                clothingYtdOptions.AddRange(options);

                var showPanel = options.Count > 1 || (isWearableCandidate && options.Count >= 1);
                if (ClothingYtdPanel != null)
                {
                    ClothingYtdPanel.Visibility = showPanel ? Visibility.Visible : Visibility.Collapsed;
                }
                if (!showPanel || ClothingYtdComboBox == null) return;

                updatingClothingYtdUi = true;
                try
                {
                    ClothingYtdComboBox.ItemsSource = null;
                    ClothingYtdComboBox.ItemsSource = clothingYtdOptions;
                    var selectedIdx = 0;
                    if (!string.IsNullOrWhiteSpace(activePreferredYtdPath))
                    {
                        var idx = clothingYtdOptions.FindIndex(o =>
                            string.Equals(o.LocalFilePath, activePreferredYtdPath, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(o.FileName, Path.GetFileName(activePreferredYtdPath), StringComparison.OrdinalIgnoreCase));
                        if (idx >= 0) selectedIdx = idx;
                    }
                    else
                    {
                        var firstLocalIdx = clothingYtdOptions.FindIndex(o => !string.IsNullOrEmpty(o.LocalFilePath) && File.Exists(o.LocalFilePath));
                        if (firstLocalIdx >= 0) selectedIdx = firstLocalIdx;
                    }
                    ClothingYtdComboBox.SelectedIndex = selectedIdx;
                    if (ClothingYtdCountText != null) ClothingYtdCountText.Text = options.Count > 1 ? $"{options.Count} шт." : "1 шт.";
                    UpdateClothingYtdNavButtons();
                }
                finally
                {
                    updatingClothingYtdUi = false;
                }
            });
        }

        private static string FormatYtdVariantLabel(string ytdFileName)
        {
            if (string.IsNullOrWhiteSpace(ytdFileName)) return string.Empty;
            var stem = Path.GetFileNameWithoutExtension(ytdFileName);
            var match = System.Text.RegularExpressions.Regex.Match(stem, @"_diff_\d{3}_([a-z0-9]+)(?:_[a-z0-9]+)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return match.Success
                ? $"{match.Groups[1].Value.ToUpperInvariant()} · {ytdFileName}"
                : ytdFileName;
        }

        private void UpdateClothingYtdNavButtons()
        {
            var count = clothingYtdOptions.Count;
            if (ClothingYtdPrevButton != null) ClothingYtdPrevButton.IsEnabled = count > 1;
            if (ClothingYtdNextButton != null) ClothingYtdNextButton.IsEnabled = count > 1;
            if (ClothingYtdStatusText != null)
            {
                var opt = ClothingYtdComboBox?.SelectedItem as ClothingYtdOption;
                ClothingYtdStatusText.Text = opt != null ? opt.FileName : string.Empty;
            }
        }

        private async void ClothingYtdComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (updatingClothingYtdUi) return;
            if (ClothingYtdComboBox?.SelectedItem is ClothingYtdOption opt)
            {
                await SelectClothingYtdAsync(opt);
            }
        }

        private void ClothingYtdPrev_Click(object sender, RoutedEventArgs e) => StepClothingYtd(-1);
        private void ClothingYtdNext_Click(object sender, RoutedEventArgs e) => StepClothingYtd(1);

        private void StepClothingYtd(int delta)
        {
            if (ClothingYtdComboBox == null || clothingYtdOptions.Count <= 1) return;
            var idx = ClothingYtdComboBox.SelectedIndex;
            if (idx < 0) idx = 0;
            var nextIdx = (idx + delta + clothingYtdOptions.Count) % clothingYtdOptions.Count;
            ClothingYtdComboBox.SelectedIndex = nextIdx;
        }

        internal Task SelectClothingYtdByIndexForTestAsync(int index)
        {
            if (index < 0 || index >= clothingYtdOptions.Count) return Task.CompletedTask;
            if (ClothingYtdComboBox != null)
            {
                updatingClothingYtdUi = true;
                try
                {
                    ClothingYtdComboBox.SelectedIndex = index;
                    UpdateClothingYtdNavButtons();
                }
                finally
                {
                    updatingClothingYtdUi = false;
                }
            }
            return SelectClothingYtdAsync(clothingYtdOptions[index]);
        }

        private async Task SelectClothingYtdAsync(ClothingYtdOption option)
        {
            if (option == null || renderer == null || string.IsNullOrWhiteSpace(extractedPath)) return;
            var version = Interlocked.Increment(ref clothingYtdSwitchVersion);
            var token = loadCancellation?.Token ?? CancellationToken.None;
            UpdateClothingYtdNavButtons();

            try
            {
                await EnsureLocalModelAsync(token);
                var localYtd = option.LocalFilePath;
                if ((string.IsNullOrWhiteSpace(localYtd) || !File.Exists(localYtd)) &&
                    !string.IsNullOrWhiteSpace(option.ArchiveEntryPath) &&
                    !string.IsNullOrWhiteSpace(sourceArchivePath) &&
                    File.Exists(sourceArchivePath))
                {
                    StatusText.Text = "Извлечение " + option.FileName + "…";
                    var variantCacheDir = Path.Combine(sceneDirectory, "ytd-variants");
                    Directory.CreateDirectory(variantCacheDir);
                    localYtd = await VehicleTuningService.ExtractEntryToCacheAsync(sourceArchivePath, option.ArchiveEntryPath, variantCacheDir, token);
                    if (!string.IsNullOrWhiteSpace(localYtd) && File.Exists(localYtd))
                    {
                        option.LocalFilePath = localYtd;
                    }
                }

                if (token.IsCancellationRequested || version != Volatile.Read(ref clothingYtdSwitchVersion)) return;
                if (string.IsNullOrWhiteSpace(localYtd) || !File.Exists(localYtd))
                {
                    if (ClothingYtdStatusText != null) ClothingYtdStatusText.Text = "Не удалось загрузить " + option.FileName;
                    return;
                }

                activePreferredYtdPath = localYtd;
                StatusText.Text = "Применение текстур " + option.FileName + "…";

                NativeModelScene nextBase = null;
                NativeModelScene nextScene = null;
                WeaponPedAnimationController nextController = null;
                ParsedScenePackage parsed = null;
                var showPed = pedVisible;
                var gender = activePedGender;

                await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    nextBase = InProcessModelSceneLoader.LoadOrGetCached(extractedPath, sceneDirectory, out _, token, activePreferredYtdPath);
                    nextScene = showPed
                        ? FreemodePedService.ComposeWithPed(nextBase, displayName, gender, token)
                        : nextBase;
                    if (showPed)
                    {
                        nextController = WeaponPedAnimationController.TryCreateForPed(nextScene, gender);
                    }
                    parsed = BuildParsedPackage(nextScene, token);
                }, token);

                if (token.IsCancellationRequested || renderer == null || version != Volatile.Read(ref clothingYtdSwitchVersion)) return;

                await InvokeOnUiThreadAsync(async () =>
                {
                    if (token.IsCancellationRequested || renderer == null || version != Volatile.Read(ref clothingYtdSwitchVersion)) return;
                    baseScene = nextBase;
                    currentScene = nextScene;
                    weaponPedController = nextController;
                    renderer.SetPreparedScene(parsed.PreparedScene, preserveCamera: true);
                    PopulateSceneTree(nextScene, parsed);
                    if (skeletonVisible && (nextScene.Bones == null || nextScene.Bones.Count == 0))
                    {
                        await AttachFallbackPedSkeletonAsync(token);
                    }
                    renderer.SetSkeleton(skeletonVisible);
                    if (weaponPedController != null)
                    {
                        if (!weaponPedController.HasStance(activePedLocomotionKey)) activePedLocomotionKey = "ped_idle";
                        weaponPedController.SetStance(activePedLocomotionKey);
                        weaponPedController.SetPlaying(pedLocomotionPlaying);
                        weaponPedController.StepAndApply(renderer, weaponRenderStopwatch.Elapsed.TotalSeconds, forceApply: true);
                    }
                    UpdatePedLocomotionAnimButtons();
                    UpdateFooterMetrics(baseScene);
                    UpdateClothingYtdNavButtons();
                    StatusText.Text = string.Empty;
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (version != Volatile.Read(ref clothingYtdSwitchVersion)) return;
                if (ClothingYtdStatusText != null) ClothingYtdStatusText.Text = "Ошибка .ytd: " + ex.Message;
                StatusText.Text = string.Empty;
            }
        }

        #endregion

        internal sealed class ClothingYtdOption
        {
            public string FileName { get; set; } = string.Empty;
            public string LocalFilePath { get; set; } = string.Empty;
            public string ArchiveEntryPath { get; set; } = string.Empty;
            public string DisplayLabel { get; set; } = string.Empty;
            public override string ToString() => DisplayLabel;
        }

        private sealed class MaterialSelection
        {
            public string Name { get; }
            public NativeMesh[] Meshes { get; }
            public MaterialSelection(string name, NativeMesh[] meshes) { Name = name; Meshes = meshes; }
        }

        private sealed class AnimationClipChoice
        {
            public string Name { get; set; }
            public float Duration { get; set; }
            public int MatchedBones { get; set; }
            public string Display => $"{Name} · {Duration:0.##}s · {MatchedBones} bones";
        }

        private static string Sanitize(string value) => string.Concat((value ?? "clip").Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
        private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";
        private static string FormatSize(long size) => size < 1024 ? size + " B" : size < 1024 * 1024 ? (size / 1024d).ToString("0.##") + " KB" : (size / 1024d / 1024d).ToString("0.##") + " MB";

        private sealed class ParsedScenePackage
        {
            public ParsedScenePackage(
                NativeModelScene scene,
                NativeModelRenderer.PreparedModelScene preparedScene,
                List<MaterialSelection> materialGroups,
                List<NativeTextureReference> distinctTextures)
            {
                Scene = scene;
                PreparedScene = preparedScene;
                MaterialGroups = materialGroups;
                DistinctTextures = distinctTextures;
            }

            public NativeModelScene Scene { get; }
            public NativeModelRenderer.PreparedModelScene PreparedScene { get; }
            public List<MaterialSelection> MaterialGroups { get; }
            public List<NativeTextureReference> DistinctTextures { get; }
        }

        internal sealed class ModelViewerLoadProfile
        {
            public double ConvertMs { get; set; }
            public bool ConvertCacheHit { get; set; }
            public double SceneParseMs { get; set; }
            public double GpuUploadMs { get; set; }
            public double FirstFrameMs { get; set; }
            public double FirstFrameDrawMs { get; set; }
            public double TotalToFirstFrameMs { get; set; }
            public int MeshCount { get; set; }
            public int VertexCount { get; set; }
            public int TriangleCount { get; set; }
            public int UniqueTextureCount { get; set; }
        }
    }
}
