using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace CodeWalker.RpfExplorer.WpfPrototype;

internal static class StudioPackSources
{
    internal static bool Contains(string root, string source)
    {
        var relative = Path.GetRelativePath(root, source);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    // Only the explicit <collection>/<pack>/dlc.rpf layout implies peers.
    // A selected server folder is already recursive and must remain isolated.
    internal static List<StudioCatalog.Source> Siblings(string root, List<string> errors, CancellationToken token)
    {
        var archives = new List<StudioCatalog.Source>();
        var archive = Directory.Exists(root) ? Path.Combine(root, "dlc.rpf") : root;
        if (!Path.GetFileName(archive).Equals("dlc.rpf", StringComparison.OrdinalIgnoreCase) || !File.Exists(archive)) return archives;
        var pack = new FileInfo(archive).Directory;
        if (pack?.Parent?.Parent == null) return archives;
        try
        {
            foreach (var sibling in pack.Parent.EnumerateDirectories())
            {
                token.ThrowIfCancellationRequested();
                if (sibling.FullName.Equals(pack.FullName, StringComparison.OrdinalIgnoreCase) ||
                    sibling.Name.StartsWith(".rpf-tool-", StringComparison.OrdinalIgnoreCase) ||
                    sibling.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                var file = new FileInfo(Path.Combine(sibling.FullName, "dlc.rpf"));
                if (file.Exists && !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    archives.Add(new(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { errors.Add(ex.Message); }
        return archives;
    }

    internal static int Rank(StudioFile file, StudioFile owner, bool local)
    {
        // A server override can replace a base-game model referenced by a vanilla YTYP.
        int tier = local ? 0 : 4;
        if (file.Scope.Equals(owner.Scope, StringComparison.OrdinalIgnoreCase)) return tier;
        if (file.Source.Equals(owner.Source, StringComparison.OrdinalIgnoreCase)) return tier + 1;
        if (file.Pack.Equals(owner.Pack, StringComparison.OrdinalIgnoreCase)) return tier + 2;
        if (local) return 3;
        if (file.Pack.Equals("update.rpf", StringComparison.OrdinalIgnoreCase)) return 7;
        return file.Pack.StartsWith("x64", StringComparison.OrdinalIgnoreCase) ? 8 : 9;
    }
}
