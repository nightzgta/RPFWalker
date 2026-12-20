using static CodeWalker.RpfExplorer.WpfPrototype.StudioSourceMenu;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Text.Json;

namespace CodeWalker.RpfExplorer.WpfPrototype;

public partial class FilesStudioWindow
{
    internal void RememberSources(IEnumerable<string> paths)
    {
        foreach (var path in paths.Where(IsSource).Take(12).Reverse())
        {
            var full = NormalizeSource(path);
            recentSources.RemoveAll(p => SamePath(full, p));
            recentSources.Insert(0, full);
        }
        if (recentSources.Count > 12) recentSources.RemoveRange(12, recentSources.Count - 12);
    }

    private void OpenSources(IEnumerable<string> paths)
    {
        var selected = paths.Where(IsSource).ToArray();
        if (selected.Length == 0) { Status.Text = "Выберите папку или RPF"; return; }
        RememberSources(selected);
        LoadRoot(selected[0]);
    }

    internal void SwitchSource(string path)
    {
        if (closed || !IsSource(path) || SamePath(root, NormalizeSource(path))) return;
        if (detail != null) ClosePreview(this, null);
        LoadRoot(path);
    }

    private void PickSource(object sender, RoutedEventArgs e) => CreateSourceMenu().IsOpen = true;

    private ContextMenu CreateSourceMenu() => Create(SourcePicker, settings, root,
        (Owner as MainWindow)?.StudioSources() ?? [], recentSources, SwitchSource, ChooseFolders, ChooseArchive);

    internal static IEnumerable<string> SavedSources()
    {
        try
        {
            if (File.Exists(savedPath) && JsonSerializer.Deserialize<Preferences>(File.ReadAllText(savedPath)) is { } prefs)
                return (prefs.Sources ?? []).Prepend(prefs.Root).Where(IsSource);
        }
        catch (Exception ex) { AppLog.Write("[Studio] " + ex.Message); }
        return [];
    }

    private void ChooseFolders()
    {
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "Папки с DLC, архивами или моделями", Multiselect = true };
        if (picker.ShowDialog(this) == true) OpenSources(picker.FolderNames);
    }

    private void ChooseArchive()
    {
        var picker = new Microsoft.Win32.OpenFileDialog { Filter = "Архивы GTA V|*.rpf" };
        if (picker.ShowDialog(this) == true) LoadRoot(picker.FileName);
    }
}
