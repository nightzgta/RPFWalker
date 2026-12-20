using CodeWalker.GameFiles;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using Definition = CodeWalker.RpfExplorer.WpfPrototype.StudioWorldIndex.Definition;

namespace CodeWalker.RpfExplorer.WpfPrototype;

internal sealed class StudioWorldScene(StudioWorldIndex index, StudioPreview loader, bool thumbnail, CancellationToken token)
{
    internal sealed record Target(string Name, Vector3 Origin, Vector3 Center, float Radius, StudioFile[] Files)
    {
        internal string Paths => string.Join("\n\n", Files.Select(f => f.FullPath));
    }
    internal sealed record Info(Target[] Targets, string Message, bool Interior, string[] Packs);
    private sealed record Instance(Definition Type, StudioFile Model, StudioFile Texture, YmapEntityDef Entity);

    private readonly NativeModelScene scene = new() { IsWorld = true };
    private readonly Dictionary<NativeMesh, string> archives = new();
    private readonly List<Target> targets = [];
    private readonly List<Instance> instances = [];
    private readonly HashSet<string> missing = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<NativeTexturePixels, string> textureKeys = new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Texture, NativeTexturePixels> decoded = new();
    private int total, rendered, textureBytes;
    private readonly HashSet<string> usedPacks = new(StringComparer.OrdinalIgnoreCase);
    private bool limited, interior;

    internal StudioPreview.Preview Build(StudioFile file, int selected, bool sourceOrder = false)
    {
        string[] choices;
        string message = "";
        if (file.HasExtension(".ymap"))
        {
            var data = loader.Resource(file, token);
            var map = new YmapFile();
            map.Load(data.Data, data.CreateEntry(file.LocalName));
            interior = map.AllEntities is { Length: > 0 } && map.AllEntities.All(e => e.IsMlo);
            foreach (var e in map.AllEntities ?? [])
            {
                token.ThrowIfCancellationRequested();
                // A local LOD parent covers the same geometry as its children.
                if (e.Children?.Length > 0) continue;
                var type = Lookup(e, file);
                if (type.Interior)
                {
                    var mlo = index.ReadTypes(type.File, token).OfType<MloArchetype>()
                        .FirstOrDefault(a => a.Hash.Hash == type.Asset);
                    if (mlo != null) { AddInterior(mlo, type.File, e); continue; }
                }
                Add(type, e);
            }
            if (total == 0)
                message = (map.LODLights != null || map.DistantLODLights != null) ? "Слой освещения без размещённых моделей." :
                    map.GrassInstanceBatches?.Length > 0 ? "Слой растительности без отдельных моделей." :
                    map.BoxOccluders?.Length > 0 || map.OccludeModels?.Length > 0 ? "Слой окклюзии без размещённых моделей." :
                    "В этом YMAP нет размещённых моделей.";
            choices = [$"Объекты  {total:N0}"];
        }
        else
        {
            var types = index.ReadTypes(file, token)
                .Select(a => (Archetype: a, Def: Definition.From(file, a)))
                .ToArray();
            if (!sourceOrder)
                types = types.OrderByDescending(t => t.Def.Interior)
                    .ThenByDescending(t => index.Model(t.Def) != null).ToArray();
            if (types.Length == 0) throw new InvalidDataException("В YTYP нет архетипов.");
            choices = types.Select(t => (t.Def.Interior ? "MLO  ·  " : "") + Name(t.Def)).ToArray();
            var chosen = types[selected];
            var origin = new YmapEntityDef { Position = SharpDX.Vector3.Zero };
            if (chosen.Archetype is MloArchetype mlo)
            {
                interior = true;
                AddInterior(mlo, file, origin);
                if (total == 0) message = "В базовом наборе интерьера нет объектов.";
            }
            else Add(chosen.Def, origin);
        }

        // Load one dictionary and model at a time. Repeated props reuse the
        // source meshes, decoded mips and GPU texture keys across placements.
        foreach (var group in instances.OrderByDescending(i => i.Type.Radius).GroupBy(i => i.Texture))
        {
            token.ThrowIfCancellationRequested();
            if (AtCapacity()) { limited = true; break; }
            List<Texture> textures = [];
            foreach (var ytd in index.Dictionaries(group.Key))
            {
                try { textures.AddRange(YtdTextureDecoder.GetTextures(YtdTextureDecoder.LoadYtd(ytd.LocalName, loader.Resource(ytd, token)))); }
                catch (Exception ex) when (ex is not OperationCanceledException) { Failed(ytd, ex); }
            }
            foreach (var models in group.GroupBy(i => i.Model))
            {
                token.ThrowIfCancellationRequested();
                if (AtCapacity()) { limited = true; break; }
                var model = models.Key;
                try
                {
                    var drawables = model.HasExtension(".ydd") ? models.Select(m => m.Type.Asset).ToHashSet() : null;
                    var source = InProcessModelSceneLoader.LoadWorldModel(model.FullPath, loader.Resource(model, token),
                        textures, Decode, drawables, token);
                    foreach (var same in models.GroupBy(i => i.Type.Asset))
                    {
                        var meshes = source.Meshes.Where(m => !m.IsHitboxMesh && m.GtaPositions?.Length > 0 && m.Indices?.Length >= 3 &&
                            (!model.HasExtension(".ydd") || m.DrawableHash == same.Key)).ToArray();
                        var lod = meshes.FirstOrDefault(m => m.LodName == "High")?.LodName ?? meshes.FirstOrDefault()?.LodName;
                        meshes = meshes.Where(m => m.LodName == lod).ToArray();
                        if (meshes.Length == 0) { missing.Add(Name(same.First().Type)); continue; }
                        foreach (var item in same)
                        {
                            if (AtCapacity()) { limited = true; break; }
                            Place(item, source, meshes);
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { Failed(model, ex); }
            }
        }
        if (!thumbnail) ResolveSharedSamplers();
        if (missing.Count > 0) message += "Не удалось загрузить " + string.Join(", ", missing.Take(4)) + (missing.Count > 4 ? "…" : ".");
        if (limited) message += (message.Length > 0 ? "\n" : "") + "Достигнут лимит детализации сцены.";
        var untextured = scene.Meshes.Where(m => string.IsNullOrEmpty(m.TextureFile)
            && m.Textures.Any(t => BaseSampler(t.SamplerName))).ToArray();
        if (untextured.Length > 0)
        {
            var names = untextured.SelectMany(m => m.Textures.Where(t => BaseSampler(t.SamplerName))
                .Select(t => $"{m.ComponentName} → {t.Name}")).Distinct().Take(3);
            message += (message.Length > 0 ? "\n" : "") + $"Частей без основной текстуры — {untextured.Length:N0}.\n"
                + string.Join("\n", names);
        }
        var info = new Info(targets.ToArray(), message, interior, usedPacks.Order(StringComparer.OrdinalIgnoreCase).ToArray());
        var stats = $"Объекты  {rendered:N0} / {total:N0}   ·   Треугольники  {scene.TriangleCount:N0}";
        return new(rendered == 0 ? null : NativeModelRenderer.PrepareScene(scene, token), null, choices, stats, World: info);
    }

    private static bool BaseSampler(string name) =>
        name?.StartsWith("DiffuseSampler", StringComparison.OrdinalIgnoreCase) == true ||
        string.Equals(name, "TextureSampler_layer0", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "FoamSampler", StringComparison.OrdinalIgnoreCase);

    // Some packs split a shared dictionary across several archives. Only reuse
    // unambiguous sampler names already loaded from the same model archive.
    private void ResolveSharedSamplers()
    {
        bool SamePixels(string a, string b)
        {
            if (a == null) return false;
            if (a == b) return true;
            var first = scene.EmbeddedTextures[a];
            var other = scene.EmbeddedTextures[b];
            return first.Width == other.Width && first.Height == other.Height &&
                first.Pixels.AsSpan().SequenceEqual(other.Pixels);
        }
        var unresolved = scene.Meshes.Where(m => string.IsNullOrEmpty(m.TextureFile)).ToArray();
        if (unresolved.Length == 0) return;
        var shared = new Dictionary<(string, string), string>();
        foreach (var mesh in scene.Meshes)
        foreach (var t in mesh.Textures)
        {
            if (string.IsNullOrEmpty(t.Name) || string.IsNullOrEmpty(t.FileName)) continue;
            var key = (archives[mesh], t.Name.ToLowerInvariant());
            if (shared.TryGetValue(key, out var value) && !SamePixels(value, t.FileName)) shared[key] = null;
            else shared[key] = t.FileName;
        }
        foreach (var mesh in unresolved)
        foreach (var t in mesh.Textures)
        {
            if (string.IsNullOrEmpty(t.Name) || !string.IsNullOrEmpty(t.FileName)) continue;
            if (!shared.TryGetValue((archives[mesh], t.Name.ToLowerInvariant()), out var file) || file == null) continue;
            t.FileName = file;
            if (string.IsNullOrEmpty(mesh.TextureFile) && BaseSampler(t.SamplerName))
                mesh.TextureFile = file;
        }
    }

    internal static void Frame(NativeModelRenderer renderer, StudioPreview.Preview preview, Target target, bool map, double cut, bool top)
    {
        var scene = preview.Scene;
        var world = preview.World;
        bool wide = map || world.Interior;
        renderer.SetSectionHeight(CutHeight(scene, cut));
        renderer.SetFramingOverride(target?.Center ?? scene.BoundsCenter, target?.Radius ?? scene.BoundsRadius * (wide ? .84f : 1f),
            top ? MathF.PI : wide ? .62f : 3.76f, top ? 1.5f : wide && target == null ? (world.Interior ? 1f : .74f) : .27f);
        if (top) renderer.AlignToViewAxis(3, false);
    }

    internal static float? CutHeight(NativeModelRenderer.PreparedModelScene scene, double percent) =>
        percent >= 100 ? null : float.Lerp(scene.BoundsMin.Y, scene.BoundsMax.Y, (float)percent / 100);

    private bool AtCapacity() => scene.VertexCount >= (thumbnail ? 650_000 : 6_000_000)
        || scene.Meshes.Count >= (thumbnail ? 1200 : 8000);

    private void Failed(StudioFile file, Exception ex)
    {
        missing.Add(file.LocalName);
        AppLog.Write($"[Studio World] {file.FullPath}  {ex.Message}");
    }

    private Definition Lookup(YmapEntityDef entity, StudioFile owner)
    {
        uint hash = entity.CEntityDef.archetypeName.Hash;
        return index.Resolve(hash, owner) ?? new Definition(owner, hash, hash, 0, 0, false, false, 0);
    }

    private string Name(Definition type)
    {
        var model = index.Model(type);
        if (model != null && !model.HasExtension(".ydd")) return Path.GetFileNameWithoutExtension(model.LocalName);
        string name = new MetaHash(type.Name).ToString();
        if (type.Interior && uint.TryParse(name, out _))
        {
            var stem = Path.GetFileNameWithoutExtension(type.File.LocalName);
            int separator = stem.IndexOf("_interior_", StringComparison.OrdinalIgnoreCase);
            if (separator >= 0) return stem[(separator + "_interior_".Length)..];
        }
        return model == null ? name : $"{model.LocalName}  ·  {name}";
    }

    private void Add(Definition type, YmapEntityDef entity)
    {
        total++;
        var model = index.Model(type);
        if (model == null) { missing.Add(Name(type)); return; }
        instances.Add(new(type, model, index.Texture(type, model), entity));
    }

    private void AddInterior(MloArchetype mlo, StudioFile library, YmapEntityDef parent)
    {
        var active = parent.MloInstance?.defaultEntitySets;
        IEnumerable<MCEntityDef> children = mlo.entities ?? [];
        if (active?.Length > 0)
            children = children.Concat((mlo.entitySets ?? []).Where(set => active.Contains(set.Data.name)).SelectMany(set => set.Entities ?? []));
        int i = 0;
        foreach (var child in children)
        {
            token.ThrowIfCancellationRequested();
            var entity = new YmapEntityDef(parent, child, i++);
            Add(Lookup(entity, library), entity);
        }
    }

    private NativeTexturePixels Decode(Texture texture)
    {
        if (decoded.TryGetValue(texture, out var cached)) return cached;
        // Preserve texture coverage for large interiors, including modded
        // dictionaries that ship only mip 0. Reduce resolution before dropping maps.
        int budget = (thumbnail ? 32 : 224) * 1024 * 1024;
        if (textureBytes >= budget) { limited = true; return null; }
        int size = thumbnail ? (total > 200 ? 96 : 128) :
            total == 1 ? 2048 : total < 40 ? 1024 : total < 200 ? 512 : 256;
        if (textureBytes > budget * .75) size = Math.Min(96, size);
        else if (textureBytes > budget / 2) size = Math.Min(192, size);
        var mip = YtdTextureDecoder.SelectThumbnailMip(texture, size);
        var pixels = YtdTextureDecoder.DecodeMipPixelsWithFallback(texture, mip, out _, out int w, out int h);
        if (pixels == null) return null;
        if (Math.Max(w, h) > size)
        {
            float ratio = size / (float)Math.Max(w, h);
            int width = Math.Max(1, (int)Math.Round(w * ratio));
            int height = Math.Max(1, (int)Math.Round(h * ratio));
            pixels = YtdTextureDecoder.ResizeBgraBilinear(pixels, w, h, width, height);
            w = width;
            h = height;
        }
        textureBytes += pixels.Length;
        var result = new NativeTexturePixels(w, h, pixels);
        decoded.Add(texture, result);
        return result;
    }

    private string TextureKey(NativeModelScene source, string key)
    {
        if (string.IsNullOrEmpty(key) || !source.EmbeddedTextures.TryGetValue(key, out var pixels)) return "";
        if (textureKeys.TryGetValue(pixels, out var name)) return name;
        name = $"world_{textureKeys.Count}.png";
        scene.EmbeddedTextures.Add(name, pixels);
        return textureKeys[pixels] = name;
    }

    private void Place(Instance item, NativeModelScene source, NativeMesh[] meshes)
    {
        var e = item.Entity;
        var p = e.Position;
        var s = e.Scale;
        var q = e.Orientation;
        var origin = new Vector3(p.X, p.Y, p.Z);
        var transform = new StudioPlacement(new(s.X, s.Y, s.Z), new(q.X, q.Y, q.Z, q.W), origin);
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (var m in meshes)
        {
            token.ThrowIfCancellationRequested();
            var positions = new Vector3[m.GtaPositions.Length];
            var normals = new Vector3[positions.Length];
            for (int i = 0; i < positions.Length; i++)
            {
                var point = transform.Point(m.GtaPositions[i]);
                min = Vector3.Min(min, point);
                max = Vector3.Max(max, point);
                positions[i] = point;
                normals[i] = transform.Normal(m.GtaNormals[i]);
            }
            // GTA bucket 2 contains alpha overlays (dirt, markings and baked shadows).
            // Treating these as opaque hides the entire underlying floor or facade.
            bool decal = m.RenderBucket == 2 || m.ShaderBucket.StartsWith("Decal", StringComparison.OrdinalIgnoreCase);
            var mesh = new NativeMesh
            {
                Name = m.Name, Material = m.Material, Shader = m.Shader, ShaderFileName = m.ShaderFileName,
                ComponentName = item.Model.LocalName,
                ShaderFileHash = m.ShaderFileHash, ShaderBucket = m.ShaderBucket, RenderBucket = decal ? (byte)1 : m.RenderBucket,
                EmissiveStrength = m.EmissiveStrength, TextureFile = TextureKey(source, m.TextureFile),
                Positions = positions, Normals = normals, Uv = m.Uv, Indices = m.Indices
            };
            foreach (var t in m.Textures)
                mesh.Textures.Add(new() { Name = t.Name, SamplerName = t.SamplerName, SamplerHash = t.SamplerHash,
                    FileName = TextureKey(source, t.FileName) });
            if (!thumbnail) archives.Add(mesh, item.Model.Source);
            scene.Meshes.Add(mesh);
            scene.VertexCount += positions.Length;
            scene.TriangleCount += mesh.Indices.Length / 3;
        }
        rendered++;
        if (thumbnail) return;
        var dependencies = new[] { item.Type.File, item.Model }.Concat(index.Dictionaries(item.Texture)).Distinct().ToArray();
        foreach (var dependency in dependencies)
            if (index.IsLocal(dependency)) usedPacks.Add(dependency.Pack);
        targets.Add(new(Name(item.Type), origin, (min + max) * .5f, (max - min).Length() * .5f, dependencies));
    }
}
