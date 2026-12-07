using Microsoft.Win32;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class AnimationViewerWindow : Window
    {
        private const double PresentationInterval = 1d / 60;
        private static readonly Geometry PlayGeometry = Geometry.Parse("M4,2 L10.5,6.5 L4,11 Z");
        private static readonly Geometry PauseGeometry = Geometry.Parse("M4.5,2.5 V10.5 M8.5,2.5 V10.5");
        private readonly string sourcePath;
        private readonly string sourceArchive;
        private readonly string sourceEntry;
        private readonly Func<string, Task> saveCallback;
        private readonly CancellationTokenSource lifetime = new();
        private readonly NativeModelRenderer renderer;
        private CancellationTokenSource selectionCancellation;
        private YcdPreviewEngine engine;
        private YcdPreviewEngine.ClipDescriptor clip;
        private YcdVehiclePreview vehicle;
        private YcdVehiclePreview clipModel;
        private WeaponPedAnimationController ped;
        private WeaponPedAnimationController.StanceClip stance;
        private NativeAnimationClip skeletonClip;
        private bool sceneReady;
        private string activePed;
        private bool playing = true;
        private bool scrubbing;
        private bool selectingClip;
        private double? previousRender;
        private double nextPose;
        private double time;
        private double speed = 1;

        public AnimationViewerWindow(string path, string name, Func<string, Task> saveCallback = null,
            string sourceArchive = null, string sourceEntry = null)
        {
            InitializeComponent();
            sourcePath = path;
            this.sourceArchive = sourceArchive;
            this.sourceEntry = sourceEntry;
            this.saveCallback = saveCallback;
            FileTitle.Text = name;
            Title = name + " — Анимация · RPF Walker";
            var workArea = SystemParameters.WorkArea;
            if (workArea.Width > 100 && workArea.Height > 100)
            {
                Width = Math.Min(Width, workArea.Width * .94);
                Height = Math.Min(Height, workArea.Height * .94);
            }

            renderer = new NativeModelRenderer(Viewport, renderOnDemand: true);
            GridToggle.IsChecked = ExplorerSettings.Current.ModelShowGrid;
            renderer.SetGrid(GridToggle.IsChecked == true);
            renderer.SetEnvironmentPreset("Studio");
            ViewAxes.AxisSelected += axis => renderer.AlignToViewAxis(axis);
            Loaded += Window_Loaded;
            Closed += Window_Closed;
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            Loaded -= Window_Loaded;
            CompositionTarget.Rendering += RenderTick;
            var token = lifetime.Token;
            try
            {
                engine = await Task.Run(() => YcdPreviewEngine.TryLoad(sourcePath, sourceEntry), token);
                token.ThrowIfCancellationRequested();
                if (engine == null || engine.Clips.Count == 0)
                {
                    LoadingText.Text = "В файле нет доступных клипов";
                    return;
                }
                if (engine.IsVehicleAnimation)
                {
                    LoadingText.Text = "Поиск модели транспорта…";
                    try { vehicle = await YcdVehiclePreview.LoadAsync(sourcePath, sourceArchive, sourceEntry, token); }
                    catch (Exception ex) when (YcdVehiclePreview.IsAssetReadError(ex))
                    {
                        AppLog.Write("YCD vehicle: " + ex.Message);
                    }
                    token.ThrowIfCancellationRequested();
                    SkeletonToggle.IsEnabled = false;
                    if (vehicle != null)
                    {
                        var prepared = await Task.Run(() => NativeModelRenderer.PrepareScene(vehicle.Scene, token), token);
                        token.ThrowIfCancellationRequested();
                        renderer.SetPreparedScene(prepared);
                    }
                }
                FilterClips();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                LoadingText.Text = "Ошибка загрузки анимации";
                StatusText.Text = ex.Message;
                AppLog.Write("Animation viewer: " + ex);
            }
        }

        private void Window_Closed(object sender, EventArgs e)
        {
            CompositionTarget.Rendering -= RenderTick;
            selectionCancellation?.Cancel();
            lifetime.Cancel();
            lifetime.Dispose();
            renderer.Dispose();
        }

        private void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (engine != null) FilterClips();
        }

        private void FilterClips()
        {
            var query = FilterBox.Text.Trim();
            var results = engine.Clips.Where(item => item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
            var selected = clip;
            selectingClip = true;
            ClipsList.ItemsSource = results;
            ClipsList.SelectedItem = results.Contains(selected) ? selected : results.FirstOrDefault();
            selectingClip = false;
            ClipCount.Text = $"{results.Count:N0} / {engine.Clips.Count:N0}";
            if (ClipsList.SelectedItem is YcdPreviewEngine.ClipDescriptor item && !ReferenceEquals(item, clip))
                _ = SelectClipAsync(item);
        }

        private void ClipsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!selectingClip && ClipsList.SelectedItem is YcdPreviewEngine.ClipDescriptor item && !ReferenceEquals(item, clip))
                _ = SelectClipAsync(item);
        }

        private async Task SelectClipAsync(YcdPreviewEngine.ClipDescriptor item)
        {
            selectionCancellation?.Cancel();
            using var selection = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            selectionCancellation = selection;
            var token = selection.Token;
            clip = item;
            stance = WeaponPedAnimationController.CreateYcdStance(item);
            sceneReady = false;
            time = 0;
            previousRender = null;
            SelectedClipName.Text = clip.Name;
            DurationText.Text = $"{clip.Duration:0.###} с";
            FramesText.Text = clip.FrameCount.ToString("N0");
            Timeline.Duration = clip.Duration;
            Timeline.Tracks = clip.AnimationLayers is { Count: > 0 }
                ? clip.AnimationLayers.Select((layer, index) => new AnimationTimelineView.Track(
                    $"{index + 1:D2}  {YcdXmlName(layer.Animation)}",
                    Math.Min(clip.Duration, Math.Max(.033, (layer.EndTime - layer.StartTime) / Math.Max(.01, layer.Rate > 0 ? layer.Rate : 1))))).ToArray()
                : new[] { new AnimationTimelineView.Track("Поза", clip.Duration) };
            LayersText.Text = Timeline.Tracks.Count.ToString("N0");
            FitTimeline();
            UpdatePlayhead();
            ModelText.Text = "Поиск модели…";
            LoadingText.Text = ModelText.Text;
            LoadingText.Visibility = Visibility.Visible;

            try
            {
                var previousModel = clipModel;
                var matchedModel = vehicle;
                if (matchedModel == null)
                {
                    try { matchedModel = await YcdVehiclePreview.FindCompanionAsync(sourcePath, sourceArchive, sourceEntry, item, token); }
                    catch (Exception ex) when (YcdVehiclePreview.IsAssetReadError(ex))
                    {
                        AppLog.Write("YCD companion: " + ex.Message);
                    }
                    token.ThrowIfCancellationRequested();
                }
                clipModel = matchedModel;
                if (matchedModel != null)
                {
                    if (!ReferenceEquals(previousModel, matchedModel) && !ReferenceEquals(vehicle, matchedModel))
                    {
                        var prepared = await Task.Run(() => NativeModelRenderer.PrepareScene(matchedModel.Scene, token), token);
                        token.ThrowIfCancellationRequested();
                        renderer.SetPreparedScene(prepared, preserveCamera: previousModel != null);
                    }
                    activePed = null;
                    ped = null;
                    skeletonClip = null;
                    renderer.SetAnimation(null);
                    SkeletonToggle.IsEnabled = matchedModel.HasSkeleton && !engine.IsVehicleAnimation;
                    renderer.SetSkeleton(SkeletonToggle.IsEnabled && SkeletonToggle.IsChecked == true);
                    ModelText.Text = matchedModel.HasAnimatedMeshes ? matchedModel.ModelName : matchedModel.ModelName + " · статическая модель";
                    LoadingText.Visibility = Visibility.Collapsed;
                    sceneReady = true;
                }
                else
                {
                    SkeletonToggle.IsEnabled = true;
                    var previousPed = activePed;
                    var preview = await Task.Run(() =>
                    {
                        try
                        {
                            var match = engine.IsVehicleAnimation ? null : engine.FindCompatiblePed(item, sourceEntry, token);
                            if (match != null && match == previousPed)
                                return (Id: match, Prepared: (NativeModelRenderer.PreparedModelScene)null,
                                    Ped: (WeaponPedAnimationController)null, Fallback: (NativeAnimationClip)null);
                            if (match != null)
                            {
                                var (model, rig) = FreemodePedService.CreateAnimationPreviewPed(match, token);
                                if (model != null)
                                    return (Id: match, Prepared: NativeModelRenderer.PrepareScene(model, token),
                                        Ped: WeaponPedAnimationController.CreateForYcd(model, rig), Fallback: (NativeAnimationClip)null);
                            }
                        }
                        catch (Exception ex) when (YcdVehiclePreview.IsAssetReadError(ex))
                        {
                            AppLog.Write("YCD ped: " + ex.Message);
                        }
                        NativeAnimationClip fallback = null;
                        try { fallback = engine.BuildAnimationClip(item.Index, token); }
                        catch (Exception ex) when (YcdVehiclePreview.IsAssetReadError(ex))
                        {
                            AppLog.Write("YCD skeleton: " + ex.Message);
                        }
                        return (Id: (string)null, Prepared: NativeModelRenderer.PrepareScene(YcdPreviewEngine.BuildSceneFromClipPose(fallback), token),
                            Ped: (WeaponPedAnimationController)null, Fallback: fallback);
                    }, token);
                    token.ThrowIfCancellationRequested();
                    if (preview.Prepared != null)
                    {
                        renderer.SetPreparedScene(preview.Prepared, preserveCamera: activePed != null);
                        ped = preview.Ped;
                    }
                    activePed = preview.Id;
                    skeletonClip = preview.Fallback;
                    renderer.SetAnimation(skeletonClip);
                    renderer.SetAnimationPlaying(false);
                    var skeletonOnly = activePed == null && skeletonClip != null;
                    renderer.SetSkeleton(skeletonOnly || SkeletonToggle.IsChecked == true);
                    if (skeletonOnly) renderer.SetStandardView("front");
                    ModelText.Text = activePed switch
                    {
                        "male" => "mp_m_freemode_01",
                        "female" => "mp_f_freemode_01",
                        "player_zero" => "Майкл · player_zero",
                        "player_one" => "Франклин · player_one",
                        "player_two" => "Тревор · player_two",
                        _ => skeletonOnly ? "Скелет · модель не найдена" : "Модель не найдена"
                    };
                    sceneReady = ped != null || skeletonOnly;
                    LoadingText.Text = "Для этого клипа не удалось найти модель или скелет";
                    LoadingText.Visibility = sceneReady ? Visibility.Collapsed : Visibility.Visible;
                }
                previousRender = null;
                StatusText.Text = $"{clip.Name} · {ModelText.Text}";
                ApplyPose();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                LoadingText.Text = "Не удалось показать клип";
                StatusText.Text = ex.Message;
                AppLog.Write("Animation clip preview: " + ex);
            }
            finally
            {
                if (ReferenceEquals(selectionCancellation, selection)) selectionCancellation = null;
            }
        }

        private static string YcdXmlName(CodeWalker.GameFiles.Animation animation)
            => animation == null ? "Поза" : CodeWalker.GameFiles.YcdXml.HashString(animation.Hash);

        private void RenderTick(object sender, EventArgs e)
        {
            ViewAxes.Update(renderer.ViewBasis, renderer.AlignedViewAxis, renderer.IsOrthographic);
            if (e is not RenderingEventArgs frame || !sceneReady || !playing || scrubbing ||
                !IsVisible || WindowState == WindowState.Minimized)
            {
                previousRender = null;
                return;
            }

            var now = frame.RenderingTime.TotalSeconds;
            if (previousRender is not double previous || now < previous)
            {
                previousRender = now;
                nextPose = now + PresentationInterval;
                return;
            }
            if (now + .0005 < nextPose || now <= previous) return;

            var delta = now - previous;
            previousRender = now;
            nextPose += PresentationInterval * Math.Max(1, Math.Floor((now - nextPose) / PresentationInterval) + 1);
            time += Math.Min(delta, .25) * speed;
            if (time >= clip.Duration)
            {
                if (LoopToggle.IsChecked == true) time %= clip.Duration;
                else
                {
                    time = clip.Duration;
                    SetPlaying(false);
                }
            }
            ApplyPose();
        }

        private void ApplyPose()
        {
            UpdatePlayhead();
            if (!sceneReady || clip == null) return;
            var sample = (float)Math.Min(time, Math.Max(0, clip.Duration - .0001));
            if (clipModel != null) clipModel.Apply(renderer, stance, sample);
            else if (ped != null) ped.ApplyYcdPose(renderer, stance, sample);
            else if (skeletonClip != null) renderer.SetAnimationTime(sample);
        }

        private void UpdatePlayhead()
        {
            var x = Timeline.PixelAt(time);
            Canvas.SetLeft(Playhead, x);
            Canvas.SetLeft(PlayheadCap, x - 4.75);
            Timecode.Text = $"{AnimationTimelineView.FormatTime(time)} / {AnimationTimelineView.FormatTime(Timeline.Duration)}";
        }

        private void SetPlaying(bool value)
        {
            playing = value;
            previousRender = null;
            PlayIcon.Data = value ? PauseGeometry : PlayGeometry;
        }

        private void Seek(double value)
        {
            time = Math.Clamp(value, 0, Timeline.Duration);
            previousRender = null;
            ApplyPose();
        }

        private void Timeline_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (clip == null) return;
            scrubbing = Timeline.CaptureMouse();
            Seek(Timeline.TimeAt(e.GetPosition(Timeline).X));
        }

        private void Timeline_MouseMove(object sender, MouseEventArgs e)
        {
            if (scrubbing && e.LeftButton == MouseButtonState.Pressed)
                Seek(Timeline.TimeAt(e.GetPosition(Timeline).X));
        }

        private void Timeline_MouseUp(object sender, MouseButtonEventArgs e) => Timeline.ReleaseMouseCapture();
        private void Timeline_LostCapture(object sender, MouseEventArgs e) { scrubbing = false; previousRender = null; }

        private void FitTimeline()
        {
            if (TimelineScroll == null || Timeline == null) return;
            Timeline.PixelsPerSecond = Math.Clamp((TimelineScroll.ViewportWidth - Timeline.PixelAt(0) - 74) / Math.Max(1, Timeline.Duration), 6, 480);
            RefreshTimelineExtent();
            TimelineScroll.ScrollToHorizontalOffset(0);
        }

        private void RefreshTimelineExtent()
        {
            Timeline.UpdateExtent(TimelineScroll.ViewportWidth);
            UpdatePlayhead();
        }

        private void ViewerLayout_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            TimelineScroll.MaxHeight = AnimationTimelineView.HeightLimit(e.NewSize.Height);
        }

        private void ZoomTimeline(double scale, double offset)
        {
            var old = Timeline.PixelsPerSecond;
            var pixel = TimelineScroll.HorizontalOffset + offset;
            Timeline.PixelsPerSecond = Math.Clamp(old * scale, 4, 2400);
            RefreshTimelineExtent();
            var anchor = Timeline.PixelAt(0) + (pixel - Timeline.PixelAt(0)) * Timeline.PixelsPerSecond / old;
            TimelineScroll.ScrollToHorizontalOffset(Math.Max(0, anchor - offset));
        }

        private void TimelineScroll_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (Timeline != null) RefreshTimelineExtent();
        }

        private void TimelineScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            Timeline?.UpdateVisibleRange(e.HorizontalOffset, e.ViewportWidth);
        }

        private void TimelineScroll_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                ZoomTimeline(e.Delta > 0 ? 1.25 : .8, e.GetPosition(TimelineScroll).X);
                e.Handled = true;
            }
            else if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 || TimelineScroll.ScrollableHeight < 1)
            {
                TimelineScroll.ScrollToHorizontalOffset(TimelineScroll.HorizontalOffset - e.Delta);
                e.Handled = true;
            }
        }

        private void Play_Click(object sender, RoutedEventArgs e)
        {
            if (!playing && clip != null && time >= clip.Duration) Seek(0);
            SetPlaying(!playing);
        }

        private void Speed_Changed(object sender, SelectionChangedEventArgs e)
        {
            if ((SpeedBox?.SelectedItem as ComboBoxItem)?.Tag is string rate)
                speed = double.Parse(rate, CultureInfo.InvariantCulture);
        }

        private void Start_Click(object sender, RoutedEventArgs e) => Seek(0);
        private void End_Click(object sender, RoutedEventArgs e) { SetPlaying(false); Seek(Timeline.Duration); }
        private void Loop_Click(object sender, RoutedEventArgs e) { if (playing && clip != null && time >= clip.Duration) Seek(0); }
        private void ZoomIn_Click(object sender, RoutedEventArgs e) => ZoomTimeline(1.25, TimelineScroll.ViewportWidth / 2);
        private void ZoomOut_Click(object sender, RoutedEventArgs e) => ZoomTimeline(.8, TimelineScroll.ViewportWidth / 2);
        private void FitTimeline_Click(object sender, RoutedEventArgs e) => FitTimeline();
        private void Grid_Click(object sender, RoutedEventArgs e) => renderer.SetGrid(GridToggle.IsChecked == true);
        private void Skeleton_Click(object sender, RoutedEventArgs e) { renderer.SetSkeleton(SkeletonToggle.IsChecked == true); ApplyPose(); }

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (Keyboard.FocusedElement is TextBox || Keyboard.FocusedElement is ComboBoxItem) return;
            switch (e.Key)
            {
                case Key.Space: Play_Click(sender, e); break;
                case Key.Home: Start_Click(sender, e); break;
                case Key.End: End_Click(sender, e); break;
                case Key.Left:
                case Key.Right:
                    if (clip == null) return;
                    SetPlaying(false);
                    var sampleStep = clip.Duration / Math.Max(1, clip.FrameCount - 1);
                    Seek(time + (e.Key == Key.Right ? sampleStep : -sampleStep));
                    break;
                default: return;
            }
            e.Handled = true;
        }

        private void AttachModel_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog { Title = "Модель для клипа", Filter = "GTA models|*.ydd;*.ydr;*.yft" };
            if (dialog.ShowDialog(this) != true) return;
            SetPlaying(false);
            new ModelViewerWindow(dialog.FileName, Path.GetFileName(dialog.FileName), dialog.FileName, sourcePath, clip?.Name) { Owner = this }.Show();
        }

        private void EditXml_Click(object sender, RoutedEventArgs e)
        {
            SetPlaying(false);
            var editor = new StructuredViewerWindow(sourcePath, FileTitle.Text, saveCallback, sourceArchive, sourceEntry) { Owner = this };
            editor.ShowXmlEditor();
            editor.Show();
        }
    }
}
