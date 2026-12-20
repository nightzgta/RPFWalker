using CodeWalker.GameFiles;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace CodeWalker.RpfExplorer.WpfPrototype;

// A YDD drawable can own several geometries, materials and LODs. Always switch
// the whole drawable, never individual meshes and never mutate the cached scene.
internal sealed class StudioPedParts
{
    internal sealed record Part(string Name, NativeMesh[] Meshes);
    internal sealed record Slot(string Title, Part[] Choices)
    {
        internal int Selected { get; set; }
    }

    private static readonly Dictionary<string, string> Labels = new()
    {
        ["head"] = "Голова", ["hair"] = "Причёска", ["berd"] = "Борода / маска",
        ["uppr"] = "Торс", ["jbib"] = "Верх", ["lowr"] = "Низ", ["feet"] = "Обувь",
        ["hand"] = "Руки / сумка", ["accs"] = "Аксессуары", ["teef"] = "Детали",
        ["task"] = "Снаряжение", ["decl"] = "Нашивки", ["p_head"] = "Головной убор",
        ["p_eyes"] = "Очки", ["p_ears"] = "Серьги", ["p_lwrist"] = "Левое запястье",
        ["p_rwrist"] = "Правое запястье"
    };
    private static readonly string[] SlotOrder = Labels.Values.ToArray();
    private static readonly Regex Component = new(@"^(?<slot>p_[a-z]+|[a-z]+)_(?:(?:diff|normal|spec)_)?(?<id>\d{3,4})(?:_|$)", RegexOptions.IgnoreCase);
    private static readonly Lazy<Dictionary<uint, string>> Names = new(() =>
    {
        var names = new Dictionary<uint, string>();
        foreach (var slot in Labels.Keys)
            for (int i = 0; i < 128; i++)
            {
                string name = $"{slot}_{i:000}";
                names[JenkHash.GenHash(name)] = name;
                names[JenkHash.GenHash(name + "_u")] = name + "_u";
                names[JenkHash.GenHash(name + "_r")] = name + "_r";
            }
        return names;
    });

    internal static bool IsProp(uint hash) => Names.Value.TryGetValue(hash, out var name) && name.StartsWith("p_", StringComparison.Ordinal);

    private readonly NativeModelScene original;
    internal Slot[] Slots { get; }

    internal StudioPedParts(NativeModelScene scene, bool props)
    {
        original = scene;
        var groups = new Dictionary<string, List<Part>>();
        foreach (var drawable in scene.Meshes.GroupBy(mesh => mesh.DrawableHash))
        {
            string name = Names.Value.GetValueOrDefault(drawable.Key) ?? drawable.First().DrawableName ?? "";
            var match = Component.Match(name);
            if (!match.Success)
            {
                foreach (var texture in drawable.SelectMany(m => m.Textures))
                {
                    match = Component.Match(texture.Name ?? "");
                    if (!match.Success) continue;
                    name = $"{match.Groups["slot"].Value.ToLowerInvariant()}_{match.Groups["id"].Value}";
                    break;
                }
            }
            if (!match.Success) name = $"0x{drawable.Key:X8}";
            var slot = match.Groups["slot"].Value.ToLowerInvariant();
            // Prop dictionaries store different accessories at a common local origin.
            string title = props ? "Часть персонажа" : Labels.GetValueOrDefault(slot, "Другие части");
            if (!groups.TryGetValue(title, out var parts)) groups[title] = parts = [];
            parts.Add(new(name, drawable.ToArray()));
        }
        Slots = groups.OrderBy(g => Array.IndexOf(SlotOrder, g.Key))
            .Select(g => new Slot(g.Key, g.Value.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToArray())).ToArray();
    }

    internal NativeModelScene Compose()
    {
        var result = new NativeModelScene { DirectoryPath = original.DirectoryPath,
            IsPropOrientationCorrected = original.IsPropOrientationCorrected };
        result.Bones.AddRange(original.Bones);
        foreach (var texture in original.EmbeddedTextures) result.EmbeddedTextures.Add(texture.Key, texture.Value);
        foreach (var slot in Slots)
        {
            if (slot.Selected < 0) continue;
            foreach (var mesh in slot.Choices[slot.Selected].Meshes)
            {
                result.Meshes.Add(mesh);
                result.VertexCount += mesh.Positions?.Length ?? 0;
                result.TriangleCount += (mesh.Indices?.Length ?? 0) / 3;
            }
        }
        return result;
    }
}
