using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Media.Imaging;

namespace CodeWalker.RpfExplorer.WpfPrototype;

internal sealed class StudioPreview(ExplorerSettings settings)
{
    internal sealed record Preview(NativeModelRenderer.PreparedModelScene Scene, BitmapSource Image,
        string[] Choices, string Stats, WeaponPedAnimationController Controller = null,
        YcdPreviewEngine Animation = null, CodeWalker.GameFiles.Skeleton Skeleton = null, StudioPedParts Parts = null,
        StudioWorldScene.Info World = null, StudioFile[] Dictionaries = null);

    internal byte[] Read(StudioFile file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (file.Entry.Length == 0) return File.ReadAllBytes(file.Source);
        if (RpfNativeBridge.TryExtractEntryBytes(file.Source, file.Entry, false, settings.GtaPath,
            settings.GtaGen9, out var bytes, out var error, token)) return bytes;
        throw new IOException(error ?? "Ошибка чтения RPF");
    }

    internal RpfPreviewResource Resource(StudioFile file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (file.Entry.Length > 0 && !settings.GtaGen9)
        {
            var resource = RpfNativeBridge.TryReadPreviewResource(file.Source, file.Entry, settings.GtaPath, token);
            if (resource != null) return resource;
        }
        return RpfPreviewResource.FromPacked(Read(file, token));
    }

    private static string Cache(StudioFile file) => CacheManager.ForSource("FilesStudio",
        Path.Combine(file.FullPath, file.Stamp.ToString("X")));

    // Only the default 3D card is persisted. Alternate colors use the bounded
    // memory cache. YTD/YCD cards need their full list of texture/clip names.
    private string ThumbnailPath(StudioAsset asset)
    {
        var variant = asset.Variants.FirstOrDefault();
        string identity = variant == null ? "embedded" : $"{variant.Stamp:X}-{variant.LocalName}";
        int version = asset.File.HasExtension(".yft") || asset.Kind is StudioKind.Hair or StudioKind.Ped or StudioKind.PedPart ? 3 : 2;
        return Path.Combine(Cache(asset.File), $"card-v{version}-{settings.GtaGen9}-{asset.Kind}-{identity}.png");
    }

    private BitmapSource CachedThumbnail(StudioAsset asset)
    {
        try
        {
            string path = ThumbnailPath(asset);
            if (!File.Exists(path)) return null;
            using var stream = File.OpenRead(path);
            var image = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or FormatException)
        {
            return null;
        }
    }

    internal void RememberThumbnail(StudioAsset asset, BitmapSource bitmap)
    {
        try
        {
            string path = ThumbnailPath(asset);
            string temp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(bitmap));
                using (var stream = File.Create(temp)) png.Save(stream);
                File.Move(temp, path, true);
            }
            finally { File.Delete(temp); }
        }
        catch (Exception ex) { AppLog.Write("[Studio] " + ex.Message); }
    }

    private string Local(StudioFile file, CancellationToken token)
    {
        if (file.Entry.Length == 0 && file.LocalName == file.Name) return file.Source;
        string path = Path.Combine(Cache(file), file.LocalName);
        if (File.Exists(path)) return path;
        var bytes = Read(file, token);
        string temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
        return path;
    }

    internal YcdPreviewEngine LoadAnimation(StudioFile file, CancellationToken token)
    {
        var engine = YcdPreviewEngine.TryLoad(Local(file, token), file.Entry);
        engine?.PreparePedPreview(file.Entry, token);
        return engine is { Clips.Count: > 0 } ? engine : throw new InvalidDataException("Нет доступных клипов PED в YCD");
    }

    internal Preview Load(StudioAsset asset, int index, int ped, bool thumbnail, CancellationToken token, VehicleTextureIndex vehicles = null)
    {
        var file = asset.File;
        if (asset.Kind == StudioKind.Texture)
        {
            var textures = YtdTextureDecoder.GetTextures(YtdTextureDecoder.LoadYtd(file.Name, Read(file, token)));
            if (textures.Count == 0) throw new InvalidDataException("Пустой словарь YTD");
            var texture = textures[index];
            var bitmap = thumbnail
                ? YtdTextureDecoder.DecodeThumbnailBitmap(texture, 384, false, out _)
                : YtdTextureDecoder.DecodeMipBitmap(texture, 0, out _);
            return new(null, bitmap, textures.Select(t => t.Name).ToArray(),
                $"{texture.Width} × {texture.Height}  ·  {texture.Format}");
        }

        string gender = ped == 2 ? "female" : "male";
        if (asset.Kind == StudioKind.Animation)
        {
            var engine = LoadAnimation(file, token);
            var clip = engine.Clips[index];
            var actor = ped == 0 ? engine.FindCompatiblePed(clip, file.Entry, token) : gender;
            if (actor == null) throw new InvalidDataException("Для этого клипа нужен другой скелет");
            var (body, skeleton) = FreemodePedService.CreateAnimationPreviewPed(actor, token);
            if (skeleton == null || !YcdPreviewEngine.MatchesSkeleton(clip, skeleton))
                throw new InvalidDataException("Клип несовместим с персонажем");
            var controller = WeaponPedAnimationController.CreateForYcd(body, skeleton);
            return new(NativeModelRenderer.PrepareScene(body, token), null,
                engine.Clips.Select(c => c.Name).ToArray(), $"{actor}  ·  {clip.FrameCount} кадров  ·  {clip.Duration:0.0} с",
                controller, engine, skeleton);
        }

        var choices = asset.Variants.Select(v => Path.GetFileNameWithoutExtension(v.LocalName)).ToArray();
        if (thumbnail && index == 0 && CachedThumbnail(asset) is { } cached)
            return new(null, cached, choices, "");
        var ytd = asset.Variants.ElementAtOrDefault(index);
        string preferred = ytd == null ? null : Local(ytd, token);
        string folder = Cache(file);
        // Keep the original GTA basename for shader matching, without copying the model to disk.
        var dictionaries = vehicles?.Resolve(file, ytd);
        var scene = InProcessModelSceneLoader.LoadOrGetCached(Path.Combine(folder, file.LocalName), folder, out _,
            token, preferred, () => Resource(file, token), dictionaries);
        if (scene.Meshes.Count == 0 && scene.Bones.Count == 0) throw new InvalidDataException("Нет видимой геометрии");
        WeaponPedAnimationController animation = null;
        CodeWalker.GameFiles.Skeleton rig = null;
        if (ped > 0)
        {
            var original = scene;
            if (asset.Kind == StudioKind.Weapon)
            {
                scene = FreemodePedService.ComposeWeaponWithPed(scene, gender, token);
                animation = WeaponPedAnimationController.TryCreate(scene, original, gender, file.LocalName, token);
            }
            else
            {
                scene = FreemodePedService.ComposeWithPed(scene, file.LocalName, gender, token);
                animation = WeaponPedAnimationController.TryCreateForPed(scene, gender);
                rig = FreemodePedService.GetPedSkeletonClone(gender, token);
                if (animation == null && rig != null) animation = WeaponPedAnimationController.CreateForYcd(scene, rig);
            }
        }
        StudioPedParts parts = null;
        if (asset.Kind is (StudioKind.Ped or StudioKind.PedPart) && scene.Meshes.Any(m => m.DrawableHash != 0))
        {
            parts = new StudioPedParts(scene, asset.Kind == StudioKind.PedPart);
            scene = parts.Compose();
        }
        if (asset.Kind == StudioKind.Vehicle && scene.Meshes.Where(m => !m.IsHitboxMesh).Sum(m => m.Indices?.Length ?? 0) <= 12)
            throw new InvalidDataException("В YFT только заглушка без модели транспорта");
        var prepared = NativeModelRenderer.PrepareScene(scene, token);
        if (asset.Kind == StudioKind.PedFragment && scene.Bones.Count > 0)
        {
            var min = scene.Bones[0].Position;
            var max = min;
            foreach (var bone in scene.Bones)
            {
                min = System.Numerics.Vector3.Min(min, bone.Position);
                max = System.Numerics.Vector3.Max(max, bone.Position);
            }
            prepared.BoundsCenter = (min + max) * .5f;
            prepared.BoundsRadius = MathF.Max(.12f, (max - min).Length() * .5f);
        }
        if (scene.IsVehicleFragment || asset.Kind == StudioKind.Vehicle) NativeModelRenderer.FitVehicle(prepared);
        return new(prepared, null, choices,
            $"Треугольники  {scene.TriangleCount:N0}  ·  Кости  {scene.Bones.Count:N0}", animation, null, rig, parts,
            Dictionaries: scene.IsVehicleFragment ? dictionaries : null);
    }

    internal static float? CameraAngle(StudioKind kind, bool mounted) => kind switch
    {
        // Freemode bind pose. The animation controller uses the opposite heading.
        >= StudioKind.Bag and <= StudioKind.Decal when mounted => MathF.PI + .16f,
        StudioKind.Bag => .52f,
        StudioKind.Vehicle => 5.36f,
        StudioKind.Weapon when mounted => MathF.PI + .32f,
        StudioKind.Weapon or StudioKind.Attachment => 3.32f,
        >= StudioKind.Top and <= StudioKind.PedPart => 3.55f,
        StudioKind.Animation => .38f,
        StudioKind.Ped or StudioKind.PedFragment => 3.48f,
        _ => null
    };

    internal static void ConfigureLighting(NativeModelRenderer renderer, bool vehicle, StudioKind kind)
    {
        if (kind is StudioKind.Map or StudioKind.Archetype)
        {
            renderer.SetLightingMode("InGame");
            renderer.SetLightingAdjustments(1.13f, 2.45f, .84f, 38f, 54f, false);
            renderer.SetBackdropMode("graphite");
            return;
        }
        renderer.SetLightingMode("Studio");
        renderer.SetBackdropMode(vehicle ? "graphite" : "transparent");
        if (vehicle) renderer.SetLightingAdjustments(1.16f, 2.15f, .72f, 320f, 40f, true);
        else if (kind is StudioKind.PedPart or StudioKind.Glasses or StudioKind.Hair)
            renderer.SetLightingAdjustments(1.35f, 2.35f, 1.05f, 320f, 40f, true);
    }

    internal static BitmapSource RenderThumbnail(NativeModelRenderer renderer, StudioAsset asset, int index, Preview preview)
    {
        if (preview.Image != null) return preview.Image;
        renderer.ClearPartGroupTransforms();
        bool vehicle = preview.Scene.Scene.IsVehicleFragment || asset.Kind == StudioKind.Vehicle;
        ConfigureLighting(renderer, vehicle, asset.Kind);
        renderer.SetPreparedScene(preview.Scene);
        bool skeleton = asset.Kind == StudioKind.PedFragment && preview.Scene.Scene.Bones.Count > 0;
        renderer.SetSkeleton(skeleton);
        renderer.SetSectionHeight(preview.World?.Interior == true ? StudioWorldScene.CutHeight(preview.Scene, 60) : null);
        if (preview.Animation != null)
        {
            var clip = preview.Animation.Clips[index];
            preview.Controller.ApplyYcdPose(renderer, WeaponPedAnimationController.CreateYcdStance(clip), clip.Duration * .25f);
        }
        var scene = preview.Scene;
        float? yaw = CameraAngle(asset.Kind, false);
        bool wide = asset.Kind == StudioKind.Map || preview.World?.Interior == true;
        if (asset.IsWorld) yaw = wide ? .62f : 3.76f;
        float pitch = preview.World?.Interior == true ? 1f : wide ? .74f : .21f;
        renderer.SetFramingOverride(scene.BoundsCenter, scene.BoundsRadius, yaw, pitch);
        if (vehicle) new VehicleParts(scene.Scene).ApplyVehicleWheelTransforms(renderer, -18, 0);
        float zoom = asset.Kind switch
        {
            StudioKind.Map => 1.43f,
            StudioKind.Archetype when wide => 1.43f,
            StudioKind.Weapon => 1.65f,
            StudioKind.Vehicle => 1.76f,
            StudioKind.Animation or StudioKind.Pants or StudioKind.Ped => 1.08f,
            _ => 1.22f
        };
        BitmapSource bitmap = null;
        var camera = new ModelRenderCamera(640, 360, zoom, ModelRenderCamera.DefaultFovRadians, vehicle || asset.IsWorld ? "graphite" : "transparent");
        if (!renderer.CaptureOffscreen(null, camera, null, includeGrid: skeleton, onBitmap: image => bitmap = image))
            throw new InvalidOperationException("Не удалось отрисовать модель");
        return bitmap;
    }
}
