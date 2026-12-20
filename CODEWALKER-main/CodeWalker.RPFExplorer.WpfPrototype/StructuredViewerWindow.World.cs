using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using static CodeWalker.RpfExplorer.WpfPrototype.StudioSourceMenu;

namespace CodeWalker.RpfExplorer.WpfPrototype;

public partial class StructuredViewerWindow
{
    private readonly List<string> worldSources = [];
    private string worldRoot;
    private bool looseFolder;
    private StudioPreview worldLoader;
    private StudioWorldIndex dependencies;
    private StudioFile worldFile;
    private StudioPreview.Preview worldPreview;
    private CancellationTokenSource worldRequest;
    private int worldSelection = -1;
    private bool ShowingWorld => worldRoot != null && WorldModels.IsChecked == true && Is3DModeActive();

    private IEnumerable<string> OpenRoots() => (Owner as MainWindow)?.StudioSources().Where(IsSource) ?? [];

    private void InitializeWorld()
    {
        var settings = ExplorerSettings.Current;
        worldLoader = new(settings);
        var path = NormalizeSource(sourceArchivePath ?? sourcePath);
        var location = sourceArchivePath == null ? Path.GetDirectoryName(path) : path;
        worldSources.AddRange(FilesStudioWindow.SavedSources());
        // Prefer a known collection containing this file. Never infer a different
        // server from the last folder visited in Files Studio.
        var root = OpenRoots().Concat(worldSources).Where(Directory.Exists)
            .Where(p => StudioPackSources.Contains(p, path)).OrderByDescending(p => p.Length).FirstOrDefault();
        if (Directory.Exists(settings.GtaPath) && StudioPackSources.Contains(settings.GtaPath, path))
            root = settings.GtaPath;
        else if (SamePath(Path.GetFileName(path), "dlc.rpf"))
        {
            var parent = new FileInfo(path).Directory?.Parent;
            if (parent?.Parent != null && (root == null || !StudioPackSources.Contains(parent.FullName, root)) &&
                StudioPackSources.Siblings(path, [], streamCts.Token).Count > 0)
                root = parent.FullName;
        }
        worldSources.Add(location);
        // Opening a loose file from e.g. Downloads must not trigger a recursive
        // crawl of the entire directory. Explicitly selected sources are recursive.
        looseFolder = root == null && sourceArchivePath == null;
        worldRoot = NormalizeSource(root ?? location);
        worldSources.Insert(0, worldRoot);
        var info = new FileInfo(path);
        worldFile = new(path, sourceEntryPath ?? "", StudioCatalog.PackFor(worldRoot, path), info.Length, info.LastWriteTimeUtc.Ticks);
        WorldControls.Visibility = Visibility.Visible;
        ShowWorldSource();
    }

    private void ShowWorldSource()
    {
        WorldSourceTitle.Text = Label(worldRoot, ExplorerSettings.Current);
        WorldSource.ToolTip = "Источник моделей и текстур\n" + worldRoot;
    }

    private ContextMenu WorldMenu() => StudioSourceMenu.Create(WorldSource, ExplorerSettings.Current, worldRoot,
        OpenRoots(), worldSources.Concat(FilesStudioWindow.SavedSources()), SwitchWorldSource, () =>
        {
            var picker = new Microsoft.Win32.OpenFolderDialog { Title = "Папки с моделями и текстурами", Multiselect = true };
            if (picker.ShowDialog(this) != true) return;
            worldSources.AddRange(picker.FolderNames);
            SwitchWorldSource(picker.FolderNames.First());
        }, () =>
        {
            var picker = new Microsoft.Win32.OpenFileDialog { Filter = "Архивы GTA V|*.rpf" };
            if (picker.ShowDialog(this) == true) SwitchWorldSource(picker.FileName);
        });

    private void ChooseWorldSource(object sender, RoutedEventArgs e) => WorldMenu().IsOpen = true;

    private void SwitchWorldSource(string path)
    {
        StopWorld();
        dependencies = null;
        looseFolder = false;
        worldRoot = NormalizeSource(path);
        if (!worldSources.Contains(worldRoot, StringComparer.OrdinalIgnoreCase)) worldSources.Insert(0, worldRoot);
        ShowWorldSource();
        WorldModels.IsChecked = true;
        Ymap3DToggle.IsChecked = true;
        YmapMode_Changed(this, null);
    }

    private void StopWorld()
    {
        worldRequest?.Cancel();
        worldRequest?.Dispose();
        worldRequest = null;
        worldPreview = null;
        worldSelection = -1;
    }

    private void WorldModeChanged(object sender, RoutedEventArgs e)
    {
        if (WorldModels.IsChecked == true) Ymap3DToggle.IsChecked = true;
        YmapMode_Changed(this, null);
    }

    private bool UpdateWorldMode()
    {
        bool models = ShowingWorld;
        WorldOptions.Visibility = models ? Visibility.Visible : Visibility.Collapsed;
        YmapControlsPanel.Visibility = !models && extension == ".ymap" ? Visibility.Visible : Visibility.Collapsed;
        YtypControlsPanel.Visibility = !models && extension == ".ytyp" ? Visibility.Visible : Visibility.Collapsed;
        if (!models)
        {
            if (worldRequest != null)
            {
                StopWorld();
                renderer.SetSectionHeight(null);
                StatusText.Text = "Схема  ·  " + ViewerName(extension);
            }
            return false;
        }
        var selected = extension == ".ytyp" && ItemsList.SelectedItem is StructuredRow row ? Math.Max(0, allRows.IndexOf(row)) : 0;
        if (worldSelection != selected && !streamCts.IsCancellationRequested) LoadWorld(selected);
        return true;
    }

    private async void LoadWorld(int selected)
    {
        StopWorld();
        worldSelection = selected;
        worldRequest = new();
        var token = worldRequest.Token;
        string root = worldRoot;
        var settings = ExplorerSettings.Current;
        var index = dependencies;
        bool loose = looseFolder;
        ViewportHint.Text = "ЛКМ — вращение   ·   ПКМ — сдвиг   ·   Колесо — масштаб";
        WorldSummary.ToolTip = null;
        WorldObject.ItemsSource = null;
        renderer.SetScene(null);
        WorldSummary.Text = StatusText.Text = "Загрузка моделей и текстур…";
        try
        {
            var result = await Task.Run(() =>
            {
                if (index == null)
                {
                    List<string> errors = [];
                    var selection = loose ? new DirectoryInfo(root).EnumerateFiles()
                        .Where(f => !f.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        .Select(f => new StudioCatalog.Source(f.FullName, f.Length, f.LastWriteTimeUtc.Ticks)) : null;
                    var files = StudioCatalog.Scan(root, settings.GtaPath, settings.GtaGen9, null, [], errors, token, selection: selection);
                    if (errors.Count > 0) AppLog.Write("[World] " + errors[0]);
                    index = new StudioWorldIndex(worldLoader, files, root, settings, false, token);
                }
                return new StudioWorldScene(index, worldLoader, false, token).Build(worldFile, selected, sourceOrder: true);
            }, token);
            token.ThrowIfCancellationRequested();
            dependencies = index;
            var world = result.World;
            StatusText.Text = result.Stats + "   " + world.Message;
            WorldSummary.Text = result.Stats + (world.Message.Length > 0 ? "\n" + world.Message :
                world.Packs.Length > 0 ? "\n" + string.Join(" · ", world.Packs) : "");
            WorldSummary.ToolTip = StatusText.Text + "\n" + string.Join("\n", world.Packs);
            if (result.Scene == null) return;
            renderer.SetLightingMode("Studio");
            renderer.SetPreparedScene(result.Scene);
            WorldObject.ItemsSource = world.Targets.Select((t, i) => $"{i + 1:00}  ·  {t.Name}").Prepend("Вся сцена").ToArray();
            WorldObject.SelectedIndex = 0;
            WorldSection.Value = world.Interior ? 60 : 100;
            worldPreview = result;
            FrameWorld();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            WorldSummary.Text = StatusText.Text = "Ошибка загрузки сцены · " + ex.Message;
            WorldSummary.ToolTip = StatusText.Text;
        }
    }

    private void FocusWorldRow()
    {
        if (worldPreview == null || ItemsList.SelectedItem is not StructuredRow row) return;
        if (extension == ".ymap")
        {
            var targets = worldPreview.World.Targets;
            var index = Array.FindIndex(targets, t => Math.Abs(t.Origin.X - row.XValue) < .01 &&
                Math.Abs(t.Origin.Y - row.YValue) < .01 && Math.Abs(t.Origin.Z - row.ZValue) < .01);
            WorldObject.SelectedIndex = index + 1;
        }
        FrameWorld();
    }

    private void WorldObjectChanged(object sender, SelectionChangedEventArgs e) => FrameWorld();
    private void WorldTop(object sender, RoutedEventArgs e) => FrameWorld(true);
    private void WorldSectionChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (worldPreview != null) renderer.SetSectionHeight(StudioWorldScene.CutHeight(worldPreview.Scene, WorldSection.Value));
    }

    private void FrameWorld(bool top = false)
    {
        if (worldPreview == null) return;
        var target = worldPreview.World.Targets.ElementAtOrDefault(WorldObject.SelectedIndex - 1);
        WorldObject.ToolTip = target?.Paths ?? worldFile.FullPath;
        StudioWorldScene.Frame(renderer, worldPreview, target, extension == ".ymap", WorldSection.Value, top);
    }
}
