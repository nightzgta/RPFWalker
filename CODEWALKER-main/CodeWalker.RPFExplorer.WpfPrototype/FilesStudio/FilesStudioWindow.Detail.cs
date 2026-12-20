using CodeWalker.RpfExplorer.WpfPrototype.Rendering;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace CodeWalker.RpfExplorer.WpfPrototype;

public partial class FilesStudioWindow
{
    private StudioAsset detail;
    private NativeModelRenderer renderer;
    private StudioPreview.Preview preview;
    private CancellationTokenSource request, clipRequest;
    private bool syncing, wireframe, playing, updatingTime, animatedFacing;
    private Point anchor;
    private readonly Stopwatch clock = new();
    private double seconds;
    private Action<float> sample;
    private readonly List<StudioFile> sets = new();
    private sealed record SourceRow(StudioFile File)
    {
        public string Name => File.Name;
        public string Pack => File.Pack;
        public string Path => File.FullPath;
        public string Folder => System.IO.Path.GetDirectoryName(Path);
    }
    private YcdPreviewEngine custom;
    private WeaponPedAnimationController.StanceClip[] builtIn;

    private void ShowDetail(StudioAsset asset)
    {
        detail = asset;
        Catalog.Effect = new BlurEffect { Radius = 10 };
        Catalog.IsEnabled = false;
        Overlay.Visibility = Visibility.Visible;
        DetailTitle.Text = asset.Title;
        DetailName.Text = asset.File.Name;
        DetailKind.Text = Navigation[(int)asset.Kind].Title + (asset.Gender == "" ? "" : "  ·  " + asset.Gender);
        SetFavoriteText();
        bool image = asset.Kind == StudioKind.Texture;
        bool ycd = asset.Kind == StudioKind.Animation;
        VariantLabel.Text = asset.IsWorld ? "Архетип" : image ? "Текстура" : ycd ? "Клип" : "Расцветка";
        Fitting.Visibility = asset.Kind is (>= StudioKind.Bag and <= StudioKind.Decal) or StudioKind.Weapon or StudioKind.Animation
            ? Visibility.Visible : Visibility.Collapsed;
        Tip.Text = image ? "Колесо — масштаб   ·   ЛКМ — сдвиг" : "ЛКМ — вращение   ·   Колесо — масштаб   ·   ПКМ — сдвиг";
        TextureImage.Visibility = image ? Visibility.Visible : Visibility.Collapsed;
        Wire.Visibility = Light.Visibility = image ? Visibility.Collapsed : Visibility.Visible;
        Zoom.ScaleX = Zoom.ScaleY = 1;
        Pan.X = Pan.Y = 0;
        BonesButton.Visibility = Visibility.Collapsed;
        wireframe = false;
        Wire.SetResourceReference(ForegroundProperty, "TextSecondary");
        syncing = true;
        Actor.ItemsSource = new[] { ycd ? "Автоподбор" : "Только модель", "Мужской   ·   mp_m_freemode_01", "Женский   ·   mp_f_freemode_01" };
        Actor.SelectedIndex = 0;
        Variant.ItemsSource = null;
        SetQuery.Clear();
        syncing = false;
        FileDetails.Visibility = OriginPanel.Visibility = asset.HasPreview ? Visibility.Collapsed : Visibility.Visible;
        VariantLabel.Visibility = Variant.Visibility = ResetCamera.Visibility = asset.HasPreview ? Visibility.Visible : Visibility.Collapsed;
        if (asset.Kind == StudioKind.Map) VariantLabel.Visibility = Variant.Visibility = Visibility.Collapsed;
        if (!asset.HasPreview)
        {
            var file = asset.File;
            DetailGlyph.Text = Navigation[(int)asset.Kind].Icon;
            DetailFormat.Text = file.Format;
            OriginPack.Text = file.Pack;
            OriginFolder.Text = System.IO.Path.GetDirectoryName(file.FullPath);
            Stats.Text = $"{file.SizeLabel}   ·   {(file.Entry.Length == 0 ? "На диске" : "Внутри RPF")}";
            ShowPaths(file);
            Tip.Text = Loading.Text = Note.Text = "";
            Wire.Visibility = Light.Visibility = Actions.Visibility = Playback.Visibility = Visibility.Collapsed;
            return;
        }
        if (!image)
        {
            NativeModelRenderer.BeginShaderWarmup();
            var surface = new DrawingSurface();
            renderer = new(surface, renderOnDemand: true);
            renderer.SetGrid(false);
            renderer.SetLightingMode("Studio");
            renderer.SetTransparentBackground(true);
            Viewport.Content = surface;
            CompositionTarget.Rendering += Tick;
        }
        ReloadDetail(false);
    }

    private void SetFavoriteText() => SaveFavorite.Content = Saved(detail) ? "★   В избранном" : "☆   В избранное";
    private void FavoriteClick(object sender, RoutedEventArgs e) => Favorite(detail);
    private void BackdropClick(object sender, MouseButtonEventArgs e) { if (e.OriginalSource == Overlay) ClosePreview(sender,e); }
    private void ClosePreview(object sender, RoutedEventArgs e)
    {
        var old = detail;
        StopDetail();
        Catalog.Effect = null;
        Catalog.IsEnabled = true;
        Overlay.Visibility = Visibility.Collapsed;
        foreach (var card in visible.Values.Where(c => c.Asset == old)) LoadCard(card);
    }

    private void StopDetail()
    {
        CompositionTarget.Rendering -= Tick;
        request?.Cancel();
        request?.Dispose();
        request = null;
        StopPlayback();
        ClearParts();
        renderer?.Dispose();
        renderer = null;
        Viewport.Content = null;
        WorldPanel.Visibility = Visibility.Collapsed;
        WorldTarget.ItemsSource = null;
        TextureImage.Source = null;
        detail = null;
        builtIn = null;
        preview = null;
        sets.Clear();
        Paths.ItemsSource = SetResults.ItemsSource = null;
        ResultsPanel.Visibility = Visibility.Collapsed;
        ActionSet.ItemsSource = null;
    }

    private void VariantChanged(object sender, SelectionChangedEventArgs e)
    {
        if (syncing || detail == null || Variant.SelectedIndex < 0 || detail.Selection == Variant.SelectedIndex) return;
        detail.Selection = Variant.SelectedIndex;
        ReloadDetail(!detail.IsWorld);
    }

    private void ActorChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!syncing && detail != null && Actor.SelectedIndex >= 0) ReloadDetail(false);
    }

    private async void ReloadDetail(bool preserveCamera)
    {
        request?.Cancel();
        request?.Dispose();
        request = new();
        var token = request.Token;
        var asset = detail;
        int actor = Actor.SelectedIndex, index = asset.Selection;
        int selectedSet = ActionSet.SelectedIndex;
        var selectedFile = sets.ElementAtOrDefault(selectedSet - 2);
        int selectedClip = ClipPicker.SelectedIndex;
        StopPlayback();
        ClearParts();
        Actions.Visibility = Visibility.Collapsed;
        ShowPaths(asset.File, asset.Texture);
        Note.Text = Stats.Text = "";
        WorldPanel.Visibility = Visibility.Collapsed;
        Loading.Text = asset.IsWorld ? "Загрузка моделей и текстур…" : "Загрузка…";
        TextureImage.Source = null;
        Viewport.Opacity = 0;
        preview = null;
        try
        {
            var result = await PreviewAsync(asset, index, actor, false, token);
            token.ThrowIfCancellationRequested();
            preview = result;
            Loading.Text = "";
            Stats.Text = result.Stats;
            if (result.Dictionaries is { Length: > 0 }) ShowPaths([asset.File, asset.Texture, ..result.Dictionaries]);
            if ((actor == 1 && asset.Gender == "Ж") || (actor == 2 && asset.Gender == "М"))
                Note.Text = "Другой тип персонажа. Возможны зазоры между частями одежды.";
            syncing = true;
            Variant.IsEnabled = result.Choices.Length > 1;
            Variant.ItemsSource = result.Choices.Length == 0 ? new[] { "Без внешнего YTD" } : StudioCard.Options(result.Choices);
            Variant.SelectedIndex = index;
            Variant.ToolTip = Variant.SelectedItem;
            syncing = false;
            if (result.Image != null) { TextureImage.Source = result.Image; return; }
            if (result.World is { } world)
            {
                Note.Text = world.Message;
                if (result.Scene == null) { Loading.Text = "Нет геометрии"; return; }
                WorldPanel.Visibility = Visibility.Visible;
                var others = world.Packs.Where(p => !p.Equals(asset.File.Pack, StringComparison.OrdinalIgnoreCase)).ToArray();
                Dependencies.Visibility = others.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                Dependencies.Text = "Связанные паки  ·  " + string.Join(", ", others.Take(3)) +
                    (others.Length > 3 ? $"  +{others.Length - 3}" : "");
                Dependencies.ToolTip = string.Join("\n", others);
                WorldCut.Value = world.Interior ? 60 : 100;
                ApplyCut();
                syncing = true;
                WorldTarget.ItemsSource = world.Targets.Select((t, i) => $"{i + 1:00}  ·  {t.Name}").Prepend("Вся сцена").ToArray();
                WorldTarget.SelectedIndex = 0;
                syncing = false;
            }
            ConfigureParts(result);
            renderer.SetPreparedScene(result.Scene, preserveCamera);
            renderer.SetWireframe(wireframe);
            BonesButton.Visibility = result.Scene.Scene.Bones.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            SetBones(BonesButton.IsVisible && (preserveCamera ? renderer.IsSkeletonVisible : asset.Kind == StudioKind.PedFragment));
            if (!preserveCamera) animatedFacing = false;
            else if (actor > 0 && result.Animation == null && (selectedSet == 0 || result.Controller == null))
                SetAnimatedFacing(false);
            Viewport.Opacity = 1;
            if (asset.IsWorld) FrameWorld();
            else if (!preserveCamera)
            {
                float? yaw = StudioPreview.CameraAngle(asset.Kind, actor > 0);
                if (yaw != null)
                {
                    float scale = result.Scene.Scene.IsVehicleFragment ? .81f : 1f;
                    if (actor > 0 && asset.Kind == StudioKind.Hair &&
                        result.Scene.Scene.Bones.FirstOrDefault(b => b.Tag == 31086) is { } head)
                        renderer.SetFramingOverride(head.Position, .35f, yaw, .10f);
                    else renderer.SetFramingOverride(result.Scene.BoundsCenter, result.Scene.BoundsRadius * scale, yaw, .18f);
                }
            }
            if (result.Animation != null)
            {
                var clip = result.Animation.Clips[index];
                var stance = WeaponPedAnimationController.CreateYcdStance(clip);
                StartPlayback(clip.Duration, t => result.Controller.ApplyYcdPose(renderer, stance, t));
            }
            else if (actor > 0 && result.Controller != null)
            {
                Actions.Visibility = Visibility.Visible;
                builtIn = result.Controller.Stances.ToArray();
                PopulateSets(preserveCamera ? selectedSet : -1, selectedFile);
                int initial = Array.FindIndex(builtIn, stance => stance.Key == result.Controller.ActiveStanceKey);
                SelectSet(preserveCamera ? selectedClip : Math.Max(0, initial));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            syncing = false;
            Loading.Text = "Предпросмотр недоступен";
            Note.Text = ex.Message;
            if (asset.Kind == StudioKind.Animation && Variant.Items.Count == 0)
            {
                try
                {
                    var engine = await Task.Run(() => loader.LoadAnimation(asset.File, token), token);
                    if (token.IsCancellationRequested) return;
                    syncing = true;
                    Variant.IsEnabled = engine.Clips.Count > 1;
                    Variant.ItemsSource = StudioCard.Options(engine.Clips.Select(c => c.Name).ToArray());
                    Variant.SelectedIndex = index;
                    syncing = false;
                }
                catch (Exception) when (token.IsCancellationRequested) { }
                catch (Exception error) { Note.Text = error.Message; }
            }
        }
    }

    private void PopulateSets(int choice, StudioFile selectedFile)
    {
        syncing = true;
        try
        {
            sets.Clear();
            if (preview.Skeleton != null)
                sets.AddRange(entries.Where(a => a.Kind == StudioKind.Animation)
                    .OrderByDescending(a => a.File.Pack == detail.File.Pack).ThenBy(a => a.File.Name).Select(a => a.File));
            SetQuery.Visibility = preview.Skeleton != null ? Visibility.Visible : Visibility.Collapsed;
            SetQuery.IsEnabled = sets.Count > 0;
            SetQuery.Tag = sets.Count > 0 ? "Поиск YCD по файлу или паку" : "В этом источнике нет YCD";
            ActionSet.ItemsSource = new[] { "Без анимации", "Встроенные движения" }
                .Concat(sets.Select(f => f.Name + "  ·  " + f.Pack)).ToArray();
            if (choice >= 2)
            {
                int i = sets.IndexOf(selectedFile);
                choice = i >= 0 ? i + 2 : -1;
            }
            ActionSet.SelectedIndex = choice >= 0 ? choice : builtIn.Length > 0 ? 1 : 0;
            UpdateResults();
        }
        finally { syncing = false; }
    }

    private void SetQueryChanged(object sender, TextChangedEventArgs e)
    {
        if (!syncing && preview != null) UpdateResults();
    }

    private void UpdateResults()
    {
        var words = SetQuery.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            ResultsPanel.Visibility = Visibility.Collapsed;
            SetResults.ItemsSource = null;
            return;
        }
        var results = sets.Where(f => words.All(word => f.Name.Contains(word, StringComparison.OrdinalIgnoreCase) ||
                f.Pack.Contains(word, StringComparison.OrdinalIgnoreCase)))
            .Select(f => new SourceRow(f)).ToArray();
        SetResults.ItemsSource = results;
        ResultCount.Text = results.Length == 0 ? "Совпадений в этом источнике нет" : $"Найдено YCD  ·  {results.Length:N0}";
        SetResults.Visibility = results.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ResultsPanel.Visibility = Visibility.Visible;
        if (SetQuery.IsKeyboardFocused) ResultsPanel.BringIntoView();
    }

    private void QueryKey(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Down) || SetResults.Items.Count == 0) return;
        e.Handled = true;
        SetResults.SelectedIndex = 0;
    }

    private void PickResult(object sender, SelectionChangedEventArgs e)
    {
        if (syncing || SetResults.SelectedItem is not SourceRow result) return;
        int index = sets.IndexOf(result.File);
        if (index < 0) return;
        SetQuery.Clear();
        ActionSet.SelectedIndex = index + 2;
        ActionSet.BringIntoView();
    }

    private void SetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (syncing || preview == null) return;
        if (ActionSet.SelectedIndex == 0) ReloadDetail(true);
        else SelectSet(0);
    }

    private async void SelectSet(int selection)
    {
        StopPlayback();
        ClipGroup.Visibility = Visibility.Collapsed;
        int set = ActionSet.SelectedIndex;
        ShowPaths(detail.File, detail.Texture);
        if (set < 1) { SetAnimatedFacing(false); return; }
        Note.Text = "";
        clipRequest = new();
        var token = clipRequest.Token;
        try
        {
            if (set > 1)
            {
                var file = sets[set - 2];
                ShowPaths(detail.File, detail.Texture, file);
                Note.Text = "Чтение YCD…";
                var engine = await Task.Run(() => loader.LoadAnimation(file, token), token);
                token.ThrowIfCancellationRequested();
                custom = engine;
                Note.Text = "";
            }
            var clips = custom == null ? builtIn.Select(c => c.Label).ToArray()
                : custom.Clips.Select(c => $"{c.Name}  ·  {c.Duration:0.0} с").ToArray();
            if (clips.Length == 0) { Note.Text = "Нет доступных движений"; return; }
            ClipGroup.Visibility = Visibility.Visible;
            syncing = true;
            ClipPicker.ItemsSource = clips;
            ClipPicker.SelectedIndex = Math.Clamp(selection, 0, clips.Length - 1);
            syncing = false;
            PlaySelection();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) Note.Text = ex.Message; }
    }

    private void ClipChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!syncing && preview != null && ClipPicker.SelectedIndex >= 0) PlaySelection();
    }

    private void SetAnimatedFacing(bool animated)
    {
        if (animatedFacing == animated) return;
        // Keep the user's orbit and zoom when the rig changes its forward axis.
        renderer.OffsetOrbitYaw(animated ? -MathF.PI : MathF.PI);
        animatedFacing = animated;
    }

    private void PlaySelection()
    {
        var controller = preview.Controller;
        int i = ClipPicker.SelectedIndex;
        Note.Text = (Actor.SelectedIndex == 1 && detail.Gender == "Ж") || (Actor.SelectedIndex == 2 && detail.Gender == "М")
            ? "Другой тип персонажа. Возможны зазоры между частями одежды." : "";
        if (custom == null)
        {
            var stance = builtIn[i];
            SetAnimatedFacing(true);
            controller.SetStance(stance.Key);
            StartPlayback(stance.Duration, t => controller.Seek(renderer, t));
            return;
        }
        var clip = custom.Clips[i];
        if (!YcdPreviewEngine.MatchesSkeleton(clip, preview.Skeleton))
        {
            sample = null;
            Playback.Visibility = Visibility.Collapsed;
            Note.Text = "Клип несовместим с персонажем";
            return;
        }
        SetAnimatedFacing(true);
        var action = WeaponPedAnimationController.CreateYcdStance(clip);
        StartPlayback(clip.Duration, t => controller.ApplyYcdPose(renderer, action, t));
    }

    private void StopPlayback()
    {
        clipRequest?.Cancel();
        clipRequest?.Dispose();
        clipRequest = null;
        playing = false;
        clock.Reset();
        custom = null;
        sample = null;

        Playback.Visibility = Visibility.Collapsed;
    }

    private void StartPlayback(float duration, Action<float> action)
    {
        seconds = 0;
        sample = action;
        playing = true;
        Play.Content = "Ⅱ";
        Playback.Visibility = Visibility.Visible;
        Timeline.Maximum = Math.Max(.033f, duration);
        clock.Restart();
        DrawFrame();
    }

    private void PlayClick(object sender, RoutedEventArgs e)
    {
        playing = !playing;
        Play.Content = playing ? "Ⅱ" : "▶";
        clock.Restart();
    }

    private void Tick(object sender, EventArgs e)
    {
        if (!IsVisible || WindowState == WindowState.Minimized) return;
        renderer?.TickContinuousAnimations();
        TickVehicle();
        if (sample == null || !playing) return;
        seconds = (seconds + Math.Min(.1, clock.Elapsed.TotalSeconds) * (Speed.SelectedIndex + 1) / 2) % Timeline.Maximum;
        clock.Restart();
        DrawFrame();
    }

    private void DrawFrame()
    {
        updatingTime = true;
        try
        {
            sample?.Invoke((float)seconds);
            Timeline.Value = seconds;
            Time.Text = $"{seconds:0.0} / {Timeline.Maximum:0.0} с";
        }
        catch (Exception ex) { StopPlayback(); Note.Text = ex.Message; }
        finally { updatingTime = false; }
    }

    private void Seek(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (updatingTime || sample == null) return;
        seconds = e.NewValue;
        DrawFrame();
    }

    private void Expand(object sender, RoutedEventArgs e)
    {
        bool expand = Dialog.Margin.Left != 0;
        Dialog.Margin = expand ? new Thickness(0) : new Thickness(52,58,52,58);
        Dialog.MaxWidth = expand ? double.PositiveInfinity : 1320;
        Dialog.MaxHeight = expand ? double.PositiveInfinity : 810;
    }

    private void BonesClick(object sender, RoutedEventArgs e) => SetBones(!renderer.IsSkeletonVisible);

    private void SetBones(bool visible)
    {
        renderer.SetSkeleton(visible);
        BonesButton.SetResourceReference(ForegroundProperty, visible ? "GroupHeaderText" : "TextSecondary");
    }

    private void WireClick(object sender, RoutedEventArgs e)
    {
        wireframe = !wireframe;
        Wire.SetResourceReference(ForegroundProperty, wireframe ? "GroupHeaderText" : "TextSecondary");
        renderer?.SetWireframe(wireframe);
    }

    private void LightClick(object sender, RoutedEventArgs e) => renderer?.ToggleCameraLight();
    private void Reset(object sender, RoutedEventArgs e)
    {
        if (preview?.World != null)
        {
            WorldTarget.SelectedIndex = 0;
            FrameWorld();
        }
        else if (preview?.Scene is { } scene && Actor.SelectedIndex > 0 &&
            StudioPreview.CameraAngle(detail.Kind, true) is float angle)
            renderer.SetFramingOverride(scene.BoundsCenter, scene.BoundsRadius, animatedFacing ? angle - MathF.PI : angle, .18f);
        else renderer?.Focus();
        Zoom.ScaleX = Zoom.ScaleY = 1;
        Pan.X = Pan.Y = 0;
    }

    private void CutChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => ApplyCut();

    private void ApplyCut()
    {
        if (preview?.World == null || preview.Scene == null) return;
        float? height = StudioWorldScene.CutHeight(preview.Scene, WorldCut.Value);
        CutValue.Text = height == null ? "Выкл." : $"Z  {height:0.00} м";
        renderer.SetSectionHeight(height);
    }

    private void WorldTargetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!syncing && WorldTarget.SelectedIndex >= 0) FrameWorld();
    }

    private void WorldTop(object sender, RoutedEventArgs e) => FrameWorld(true);

    private void FrameWorld(bool top = false)
    {
        if (preview?.World is not { } world || preview.Scene == null) return;
        var scene = preview.Scene;
        var target = world.Targets.ElementAtOrDefault(WorldTarget.SelectedIndex - 1);
        var p = target?.Origin ?? new System.Numerics.Vector3(scene.BoundsCenter.X, -scene.BoundsCenter.Z, scene.BoundsCenter.Y);
        WorldPosition.Text = (detail.Kind == StudioKind.Map ? "GTA" : "Локально") +
            (target == null ? "  ·  центр" : "") + $"\nX {p.X:0.00}   Y {p.Y:0.00}   Z {p.Z:0.00}";
        var files = target?.Files ?? (world.Targets.Length == 1 ? world.Targets[0].Files : []);
        ShowPaths([detail.File, ..files]);
        StudioWorldScene.Frame(renderer, preview, target, detail.Kind == StudioKind.Map, WorldCut.Value, top);
    }

    private void ImageZoom(object sender, MouseWheelEventArgs e)
    {
        Zoom.ScaleX = Zoom.ScaleY = Math.Clamp(Zoom.ScaleX * Math.Pow(1.15, e.Delta / 120.0), .25, 20);
    }
    private void ImageDown(object sender, MouseButtonEventArgs e) { anchor = e.GetPosition(this); TextureImage.CaptureMouse(); }
    private void ImageUp(object sender, MouseButtonEventArgs e) => TextureImage.ReleaseMouseCapture();
    private void ImageMove(object sender, MouseEventArgs e)
    {
        if (!TextureImage.IsMouseCaptured) return;
        var point = e.GetPosition(this);
        Pan.X += point.X - anchor.X;
        Pan.Y += point.Y - anchor.Y;
        anchor = point;
    }

    private void ShowPaths(params StudioFile[] files)
    {
        Paths.ItemsSource = files.Where(f => f != null).DistinctBy(f => f.FullPath, StringComparer.OrdinalIgnoreCase)
            .Select(f => new SourceRow(f)).ToArray();
    }

    private void CopyPath(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SourceRow row }) return;
        try { Clipboard.SetText(row.Path); }
        catch (Exception error) { Note.Text = error.Message; }
    }

    private async void RevealPath(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SourceRow row } button || Owner is not MainWindow explorer) return;
        button.IsEnabled = false;
        try
        {
            await explorer.RevealStudioFileAsync(row.File);
            if (closed) return;
            WindowState = WindowState.Minimized;
            explorer.Activate();
        }
        catch (Exception error) { Note.Text = error.Message; }
        finally { button.IsEnabled = true; }
    }

    private async void OpenViewer(object sender, RoutedEventArgs e)
    {
        try { await openViewer(detail.File); }
        catch (Exception error) { Note.Text = error.Message; }
    }
}
