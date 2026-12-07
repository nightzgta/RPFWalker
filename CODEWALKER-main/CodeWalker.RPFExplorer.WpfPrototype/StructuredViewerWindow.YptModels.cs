using CodeWalker.GameFiles;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Path = System.IO.Path;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class StructuredViewerWindow
    {
        private StructuredRow yptModelEffect;
        private Dictionary<uint, NativeModelScene> yptModels;
        private CancellationTokenSource yptModelRequest;

        private void UpdateYptModels(StructuredRow effect, PtfxPreviewEngine.PtfxEffectDescriptor descriptor, NativeModelScene guides)
        {
            if (!ReferenceEquals(effect, yptModelEffect))
            {
                yptModelRequest?.Cancel();
                yptModelEffect = effect;
                yptModels = null;
                var models = descriptor?.Emitters.SelectMany(emitter => emitter.Models)
                    .DistinctBy(model => (uint)model.NameHash).ToArray();
                if (models?.Length > 0) _ = LoadYptModelsAsync(models);
            }
            if (yptModels == null || descriptor == null || ParticleVisibilityToggle.IsChecked != true) return;

            var hidden = yptSoloMask ?? disabledYptEmitters;
            var visible = descriptor.Emitters.Where((_, index) => !hidden.Contains(index))
                .SelectMany(emitter => emitter.Models).Select(model => (uint)model.NameHash).Distinct();
            foreach (var id in visible)
                if (yptModels.TryGetValue(id, out var model)) AddYptModels(guides, model);
        }

        private async Task LoadYptModelsAsync(ParticleDrawable[] models)
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(streamCts.Token);
            yptModelRequest = request;
            var token = request.Token;
            try
            {
                var loaded = await Task.Run(async () =>
                {
                    var result = new Dictionary<uint, NativeModelScene>();
                    using var backend = new RpfCliBackend();
                    foreach (var model in models)
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            NativeModelScene scene;
                            if (model.Drawable?.DrawableModels != null)
                                scene = InProcessModelSceneLoader.LoadParticleDrawable(sourcePath, model, token);
                            else
                            {
                                var path = await ResolveParticleModelAsync(model, backend, token);
                                scene = File.Exists(path) ? InProcessModelSceneLoader.LoadOrGetCached(path, null, out _, token) : null;
                            }
                            if (scene?.Meshes.Count > 0) result[(uint)model.NameHash] = scene;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            AppLog.Write("YPT model: " + ex.Message);
                        }
                    }
                    return result;
                }, token);
                token.ThrowIfCancellationRequested();
                if (loaded.Count != 0)
                {
                    yptModels = loaded;
                    DrawVisualization(preserveCamera: true);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                if (ReferenceEquals(yptModelRequest, request)) yptModelRequest = null;
            }
        }

        private async Task<string> ResolveParticleModelAsync(ParticleDrawable model, RpfCliBackend backend, CancellationToken token)
        {
            var name = model.Name?.Value;
            if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
            var types = new[] { ".ydr", ".ydd", ".yft" };
            var stem = Path.GetFileNameWithoutExtension(name);
            var paths = types.Select(type => Path.Combine(Path.GetDirectoryName(sourcePath) ?? ".", stem + type));
            var local = paths.FirstOrDefault(File.Exists);
            if (local != null) return local;
            var settings = ExplorerSettings.Current;
            var roots = new List<string>();
            if (File.Exists(sourceArchivePath)) roots.Add(sourceArchivePath);
            if (Directory.Exists(settings.GtaPath)) roots.Add(settings.GtaPath);
            foreach (var root in roots)
            {
                var hits = await backend.SearchAsync(root, stem, null, null, null, null, null, token);
                var hit = hits.FirstOrDefault(entry =>
                    string.Equals(Path.GetFileNameWithoutExtension(entry.Name), stem, StringComparison.OrdinalIgnoreCase) &&
                    types.Contains(Path.GetExtension(entry.Name), StringComparer.OrdinalIgnoreCase));
                if (hit == null) continue;
                var archive = File.Exists(hit.Archive) ? hit.Archive : root;
                if (!File.Exists(archive)) continue;
                var cache = CacheManager.ForSource("YPT-models", sourcePath);
                return await backend.ExtractForPreviewAsync(archive, hit.Path, cache, token);
            }
            return null;
        }

        private static void AddYptModels(NativeModelScene scene, NativeModelScene models)
        {
            scene.Meshes.AddRange(models.Meshes);
            foreach (var texture in models.EmbeddedTextures) scene.EmbeddedTextures.TryAdd(texture.Key, texture.Value);
            scene.DirectoryPath ??= models.DirectoryPath;
            scene.VertexCount += models.VertexCount;
            scene.TriangleCount += models.TriangleCount;
        }
    }
}
