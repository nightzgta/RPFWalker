using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace CodeWalker.RpfExplorer.WpfPrototype;

// Per-archive metadata only. The physical source always comes from the current scan.
// Bump the format when changing classification or texture pairing.
internal static class StudioIndex
{
    private const int Version = 3;

    internal static List<StudioAsset> Read(string path, StudioCatalog.Source source, bool gen9, long stamp, CancellationToken token)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var input = new BinaryReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536));
            int version = input.ReadInt32();
            if (version is not (2 or Version) || input.ReadBoolean() != gen9 ||
                input.ReadInt64() != source.Size || input.ReadInt64() != source.Modified ||
                !StringComparer.OrdinalIgnoreCase.Equals(input.ReadString(), source.Path)) return null;

            long length = input.BaseStream.Length;
            int count = input.ReadInt32();
            if (count < 0 || count > length / 16) return null;
            var assets = new List<StudioAsset>(count);
            var variants = new List<StudioFile[]>();
            string pack = "";
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (input.ReadBoolean()) pack = input.ReadString();
                string entry = input.ReadString();
                // Re-read old lossy archive names without invalidating the entire game index.
                if (version == 2 && entry.AsSpan().IndexOfAny("�⟦|\u007f") >= 0) return null;
                if (!StudioCatalog.ValidEntry(entry)) return null;
                var file = new StudioFile(source.Path, entry, pack, input.ReadInt64(), stamp);
                var kind = (StudioKind)input.ReadByte();
                if (kind < StudioKind.Vehicle || kind > StudioKind.Other) return null;
                var title = input.ReadString();
                var gender = input.ReadString();
                int n = input.ReadInt32();
                if (n < 0 || n > count || n > 0 && n > (length - input.BaseStream.Position) / 4) return null;
                var textures = n == 0 ? Array.Empty<StudioFile>() : new StudioFile[n];
                if (n > 0) variants.Add(textures);
                assets.Add(new StudioAsset { File = file, Kind = kind, Title = title, Gender = gender, Variants = textures });
            }
            foreach (var group in variants)
                for (int i = 0; i < group.Length; i++)
                {
                    int id = input.ReadInt32();
                    if ((uint)id >= count || assets[id].Kind != StudioKind.Texture) return null;
                    group[i] = assets[id].File;
                }
            return input.BaseStream.Position == input.BaseStream.Length ? assets : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    internal static void Write(string path, StudioCatalog.Source source, bool gen9, List<StudioAsset> assets, CancellationToken token)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var writer = new BinaryWriter(new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536)))
            {
                writer.Write(Version);
                writer.Write(gen9);
                writer.Write(source.Size);
                writer.Write(source.Modified);
                writer.Write(source.Path);
                writer.Write(assets.Count);
                var ids = new Dictionary<StudioFile, int>(ReferenceEqualityComparer.Instance);
                string pack = "";
                for (int i = 0; i < assets.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var a = assets[i];
                    if (a.Kind == StudioKind.Texture) ids[a.File] = i;
                    writer.Write(pack != a.File.Pack);
                    if (pack != a.File.Pack) writer.Write(pack = a.File.Pack);
                    writer.Write(a.File.Entry);
                    writer.Write(a.File.Size);
                    writer.Write((byte)a.Kind);
                    writer.Write(a.Title);
                    writer.Write(a.Gender);
                    writer.Write(a.Variants.Length);
                }
                foreach (var a in assets)
                    foreach (var variant in a.Variants) writer.Write(ids[variant]);
            }
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}
