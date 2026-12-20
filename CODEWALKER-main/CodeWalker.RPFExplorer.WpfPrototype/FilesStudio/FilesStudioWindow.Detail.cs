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
    private bool syncing, wireframe, playing, updatingTime;
    private Point anchor;
    private readonly Stopwatch clock = new();
    private double seconds;
    private Action<float> sample;
    private readonly List<StudioFile> sets = new();
    private StudioFile[] matching = [];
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
            Paths.Text = file.FullPath;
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
        matching = [];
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
        var selectedSet = ActionSet.SelectedItem as string;
        int selectedClip = ClipPicker.SelectedIndex;
        StopPlayback();
        ClearParts();
        Actions.Visibility = Visibility.Collapsed;
        Paths.Text = asset.File.FullPath + (asset.Texture == null ? "" : "\n\n" + asset.Texture.FullPath);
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
            Viewport.Opacity = 1;
            if (asset.IsWorld) FrameWorld();
            else if (!preserveCamera)
            {
                float? yaw = StudioPreview.CameraAngle(asset.Kind, actor > 0);
                if (yaw != null)
                {
                    float scale = result.Scene.Scene.IsVehicleFragment ? .81f : 1f;
                    renderer.SetFramingOverride(result.Scene.BoundsCenter, result.Scene.BoundsRadius * scale, yaw, .18f);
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
                sets.Clear();
                if (result.Skeleton != null)
                    sets.AddRange(entries.Where(a => a.Kind == StudioKind.Animation)
                        .OrderByDescending(a => a.File.Pack == asset.File.Pack).ThenBy(a => a.File.Name).Select(a => a.File));
                syncing = true;
                SetQuery.Visibility = sets.Count > 10 ? Visibility.Visible : Visibility.Collapsed;
                FilterSets(preserveCamera ? selectedSet : null);
                syncing = false;
                SelectSet(preserveCamera ? selectedClip : 0);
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

    private void SetQueryChanged(object sender, TextChangedEventArgs e)
    {
        if (syncing || preview == null) return;
        var selected = ActionSet.SelectedItem as string;
        syncing = true;
        FilterSets(selected);
        syncing = false;
        if (selected != (ActionSet.SelectedItem as string)) ReloadDetail(true);
    }

    private void FilterSets(string selected)
    {
        var query = SetQuery.Text.Trim();
        matching = sets.Where(f => f.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            f.Pack.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        ActionSet.ItemsSource = new[] { "Без анимации", "Встроенные движения" }
            .Concat(matching.Select(f => f.Name + "  ·  " + f.Pack)).ToArray();
        ActionSet.SelectedItem = selected;
        if (ActionSet.SelectedIndex < 0) ActionSet.SelectedIndex = 0;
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
        if (set < 1) return;
        Note.Text = "";
        clipRequest = new();
        var token = clipRequest.Token;
        try
        {
            if (set > 1)
            {
                var file = matching[set - 2];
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

    private void PlaySelection()
    {
        var controller = preview.Controller;
        int i = ClipPicker.SelectedIndex;
        Note.Text = "";
        if (custom == null)
        {
            var stance = builtIn[i];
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
        var files = target?.Paths ?? (world.Targets.Length == 1 ? world.Targets[0].Paths : null);
        Paths.Text = files == null ? detail.File.FullPath : string.Join("\n\n",
            files.Split("\n\n").Prepend(detail.File.FullPath).Distinct());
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

    private void CopyPaths(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(Paths.Text); Note.Text = "Пути скопированы"; }
        catch (Exception error) { Note.Text = error.Message; }
    }

    private async void OpenViewer(object sender, RoutedEventArgs e)
    {
        try { await openViewer(detail.File); }
        catch (Exception error) { Note.Text = error.Message; }
    }
}
