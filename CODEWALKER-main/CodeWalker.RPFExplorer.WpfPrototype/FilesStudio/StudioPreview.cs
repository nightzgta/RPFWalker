using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Windows.Media.Imaging;

namespace CodeWalker.RpfExplorer.WpfPrototype;

internal sealed class StudioPreview(ExplorerSettings settings)
{
    internal sealed record Preview(NativeModelRenderer.PreparedModelScene Scene, BitmapSource Image,
        string[] Choices, string Stats, WeaponPedAnimationController Controller = null,
        YcdPreviewEngine Animation = null, CodeWalker.GameFiles.Skeleton Skeleton = null);

    private byte[] Read(StudioFile file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (file.Entry.Length == 0) return File.ReadAllBytes(file.Source);
        if (RpfNativeBridge.TryExtractEntryBytes(file.Source, file.Entry, false, settings.GtaPath,
            settings.GtaGen9, out var bytes, out var error, token)) return bytes;
        throw new IOException(error ?? "Ошибка чтения RPF");
    }

    private static string Cache(StudioFile file) => CacheManager.ForSource("FilesStudio",
        Path.Combine(file.FullPath, file.Stamp.ToString("X")));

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
        => YcdPreviewEngine.TryLoad(Local(file, token), file.Entry) is { Clips.Count: > 0 } engine
            ? engine : throw new InvalidDataException("Нет доступных клипов YCD");

    internal Preview Load(StudioAsset asset, int index, int ped, bool thumbnail, CancellationToken token)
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

        var ytd = asset.Variants.ElementAtOrDefault(index);
        string preferred = ytd == null ? null : Local(ytd, token);
        string folder = Cache(file);
        // Keep the original GTA basename for shader matching, without copying the model to disk.
        var scene = InProcessModelSceneLoader.LoadOrGetCached(Path.Combine(folder, file.LocalName), folder, out _,
            token, preferred, () =>
            {
                if (file.Entry.Length > 0 && !settings.GtaGen9)
                {
                    var resource = RpfNativeBridge.TryReadPreviewResource(file.Source, file.Entry, settings.GtaPath, token);
                    if (resource != null) return resource;
                }
                return RpfPreviewResource.FromPacked(Read(file, token));
            });
        if (scene.Meshes.Count == 0) throw new InvalidDataException("Нет видимой геометрии");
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
        var prepared = NativeModelRenderer.PrepareScene(scene, token);
        if (asset.Kind == StudioKind.Vehicle) FitVehicle(prepared);
        return new(prepared, null,
            asset.Variants.Select(v => Path.GetFileNameWithoutExtension(v.LocalName)).ToArray(),
            $"Треугольники  {scene.TriangleCount:N0}  ·  Кости  {scene.Bones.Count:N0}", animation, null, rig);
    }

    // Some vehicle fragments have distant helper vertices and low-detail components.
    // Frame the visible body, leaving the original vertices and transforms intact.
    private static void FitVehicle(NativeModelRenderer.PreparedModelScene scene)
    {
        var points = scene.Scene.Meshes.Where(m => !m.IsHitboxMesh && m.Positions != null &&
            string.Equals(m.LodName, "High", StringComparison.OrdinalIgnoreCase)).SelectMany(m => m.Positions).ToArray();
        if (points.Length < 100) return;
        var radius = scene.BoundsRadius;
        var values = new float[points.Length];
        int edge = points.Length / 500;
        var min = Vector3.Zero;
        var max = Vector3.Zero;
        for (int axis = 0; axis < 3; axis++)
        {
            for (int i = 0; i < points.Length; i++) values[i] = points[i][axis];
            Array.Sort(values);
            min[axis] = values[edge];
            max[axis] = values[values.Length - 1 - edge];
        }
        float body = Vector3.Distance(min, max) * .5f;
        if (body > .15f && body < radius * .75f)
        {
            scene.BoundsCenter = (min + max) * .5f;
            scene.BoundsRadius = body * 1.05f;
        }
    }

    internal static float? CameraAngle(StudioKind kind, bool mounted) => kind switch
    {
        StudioKind.Bag => mounted ? 3.65f : .52f,
        StudioKind.Vehicle => 5.26f,
        StudioKind.Weapon when mounted => .55f,
        StudioKind.Weapon or StudioKind.Attachment => 3.32f,
        >= StudioKind.Top and <= StudioKind.PedPart => mounted ? .38f : 3.55f,
        StudioKind.Animation or StudioKind.Ped => .38f,
        _ => null
    };

    internal static BitmapSource RenderThumbnail(NativeModelRenderer renderer, StudioAsset asset, int index, Preview preview)
    {
        if (preview.Image != null) return preview.Image;
        renderer.SetPreparedScene(preview.Scene);
        if (preview.Animation != null)
        {
            var clip = preview.Animation.Clips[index];
            preview.Controller.ApplyYcdPose(renderer, WeaponPedAnimationController.CreateYcdStance(clip), clip.Duration * .25f);
        }
        var scene = preview.Scene;
        float? yaw = CameraAngle(asset.Kind, false);
        renderer.SetFramingOverride(scene.BoundsCenter, scene.BoundsRadius, yaw, .21f);
        if (asset.Kind == StudioKind.Vehicle) renderer.SetVehiclePaintColor(196, 53, 47);
        float zoom = asset.Kind switch
        {
            StudioKind.Weapon or StudioKind.Vehicle => 1.65f,
            StudioKind.Animation or StudioKind.Pants or StudioKind.Ped => 1.08f,
            _ => 1.22f
        };
        BitmapSource bitmap = null;
        var camera = new ModelRenderCamera(480, 272, zoom, ModelRenderCamera.DefaultFovRadians, "transparent");
        if (!renderer.CaptureOffscreen(null, camera, null, onBitmap: image => bitmap = image))
            throw new InvalidOperationException("Не удалось отрисовать модель");
        return bitmap;
    }
}
