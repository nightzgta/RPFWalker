using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace CodeWalker.RpfExplorer.WpfPrototype;

internal static class StudioSourceMenu
{
    internal static string NormalizeSource(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    internal static bool SamePath(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    internal static bool IsSource(string path) => Directory.Exists(path) ||
        (File.Exists(path) && path.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase));

    internal static MenuItem Item(string title, Action run, bool selected = false)
    {
        var item = new MenuItem { Header = title, IsChecked = selected };
        item.Click += (_, _) => run();
        return item;
    }

    internal static string Dlc(ExplorerSettings settings) => Path.Combine(settings.GtaPath ?? "", "update", "x64", "dlcpacks");

    internal static string Label(string path, ExplorerSettings settings)
    {
        if (!string.IsNullOrEmpty(settings.GtaPath))
        {
            if (SamePath(path, NormalizeSource(settings.GtaPath))) return "Вся GTA V";
            if (SamePath(path, NormalizeSource(Dlc(settings)))) return "DLC-паки GTA V";
        }
        var name = Path.GetFileName(path);
        if (SamePath(name, "dlc.rpf")) return Path.GetFileName(Path.GetDirectoryName(path)) + "  ·  dlc.rpf";
        return string.IsNullOrEmpty(name) ? path : name;
    }

    internal static ContextMenu Create(FrameworkElement target, ExplorerSettings settings, string root,
        IEnumerable<string> open, IEnumerable<string> recentSources, Action<string> choose, Action folders, Action archive)
    {
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.Bottom, MinWidth = 340 };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddGroup(IEnumerable<string> paths)
        {
            bool first = true;
            foreach (var candidate in paths.Where(IsSource))
            {
                var path = NormalizeSource(candidate);
                if (!seen.Add(path)) continue;
                if (first && menu.Items.Count > 0) menu.Items.Add(new Separator());
                first = false;
                var entry = Item(Label(path, settings), () => choose(path), SamePath(root, path));
                entry.Tag = path;
                entry.ToolTip = path;
                var header = new StackPanel { MaxWidth = 470, Margin = new(0,2,10,2) };
                header.Children.Add(new TextBlock { Text = Label(path, settings), FontWeight = FontWeights.SemiBold });
                var subtitle = new TextBlock { Text = path, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
                subtitle.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                header.Children.Add(subtitle);
                entry.Header = header;
                menu.Items.Add(entry);
            }
        }

        if (Directory.Exists(settings.GtaPath)) AddGroup([settings.GtaPath, Dlc(settings)]);
        AddGroup(open);
        AddGroup(recentSources);
        if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        menu.Items.Add(Item("Добавить папки…", folders));
        menu.Items.Add(Item("Открыть архив RPF…", archive));
        return menu;
    }
}
