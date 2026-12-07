using CodeWalker.GameFiles;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>
    /// Evaluates real CodeWalker YptFile PTFX dictionaries (effect rules, event emitters,
    /// domains, colour/size/velocity/acceleration/dampening/rotation/sprite-animation keyframes,
    /// and embedded TextureDictionary spritesheets) into D3D11 camera-facing billboards.
    /// </summary>
    internal sealed class PtfxPreviewEngine
    {
        private readonly Dictionary<string, Texture> textureLookup = new Dictionary<string, Texture>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DecodedSpriteTexture> decodedTextures = new Dictionary<string, DecodedSpriteTexture>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, PtfxEffectDescriptor> effectsByName = new Dictionary<string, PtfxEffectDescriptor>(StringComparer.OrdinalIgnoreCase);
        private readonly List<PtfxEffectDescriptor> orderedEffects = new List<PtfxEffectDescriptor>();
        private readonly object textureLock = new object();

        public IReadOnlyDictionary<string, PtfxEffectDescriptor> Effects => effectsByName;
        public IReadOnlyList<PtfxEffectDescriptor> OrderedEffects => orderedEffects;
        public int LoadedTextureCount => textureLookup.Count;

        public static PtfxPreviewEngine TryLoad(string yptPath)
        {
            if (string.IsNullOrWhiteSpace(yptPath) || !File.Exists(yptPath)) return null;
            try
            {
                var bytes = File.ReadAllBytes(yptPath);
                if (bytes == null || bytes.Length < 16) return null;
                var ypt = new YptFile();
                ypt.Load(bytes);
                if (ypt.PtfxList == null) return null;

                var engine = new PtfxPreviewEngine();
                engine.IndexTextures(ypt.PtfxList.TextureDictionary);
                engine.IndexEffects(ypt.PtfxList);
                return engine;
            }
            catch
            {
                return null;
            }
        }

        private void IndexTextures(TextureDictionary dict)
        {
            if (dict?.Textures?.data_items == null) return;
            foreach (var tex in dict.Textures.data_items)
            {
                if (tex == null || string.IsNullOrWhiteSpace(tex.Name)) continue;
                textureLookup[tex.Name.Trim()] = tex;
            }
        }

        private void IndexEffects(ParticleEffectsList ptfx)
        {
            var rules = ptfx?.EffectRuleDictionary?.EffectRules?.data_items;
            if (rules == null) return;

            foreach (var ef in rules)
            {
                if (ef == null) continue;
                var name = ef.Name?.Value;
                if (string.IsNullOrWhiteSpace(name)) continue;

                var durMin = SanitizeFloat(ef.DurationMin, 1.0f, 0.15f, 30f);
                var durMax = SanitizeFloat(ef.DurationMax, durMin, 0.15f, 30f);
                var desc = new PtfxEffectDescriptor
                {
                    Name = name,
                    Duration = MathF.Max(0.25f, (durMin + durMax) * 0.5f)
                };

                var count = ef.EventEmitters?.data_items != null
                    ? Math.Min((int)ef.EventEmittersCount, ef.EventEmitters.data_items.Length)
                    : 0;

                for (var i = 0; i < count; i++)
                {
                    var ev = ef.EventEmitters.data_items[i];
                    if (ev == null) continue;
                    var emitter = BuildEmitterDescriptor(ev, i);
                    if (emitter != null)
                    {
                        desc.Emitters.Add(emitter);
                        desc.AnyOneShot |= emitter.IsOneShot;
                        desc.MaxParticleLife = MathF.Max(desc.MaxParticleLife, emitter.LifeMax);
                    }
                }

                desc.PrimaryColor = ResolveEffectPrimaryColor(desc);
                effectsByName[name] = desc;
                orderedEffects.Add(desc);
            }
        }

        private PtfxEmitterDescriptor BuildEmitterDescriptor(ParticleEventEmitter ev, int index)
        {
            var em = ev.EmitterRule;
            var pr = ev.ParticleRule;
            if (em == null && pr == null) return null;

            var emitterName = !string.IsNullOrWhiteSpace(em?.Name?.Value)
                ? em.Name.Value
                : (!string.IsNullOrWhiteSpace(ev.EmitterRuleName?.Value) ? ev.EmitterRuleName.Value : $"emitter_{index}");

            var startRatio = Math.Clamp(SanitizeFloat(ev.StartRatio, 0f, 0f, 1f), 0f, 1f);
            var endRatio = Math.Clamp(SanitizeFloat(ev.EndRatio, 1f, startRatio + 0.01f, 1f), startRatio, 1f);

            var spawnRateVec = GetEmitterKfpFirst(em, "spawnRateOverTime", new Vector4(6f, 10f, 0f, 0f));
            var spawnRate = Math.Clamp((Math.Abs(spawnRateVec.X) + Math.Abs(spawnRateVec.Y)) * 0.5f, 1f, 120f);
            var spawnDistVec = GetEmitterKfpFirst(em, "spawnRateOverDist", Vector4.Zero);
            if (spawnDistVec.X > 1f) spawnRate = Math.Max(spawnRate, Math.Clamp(spawnDistVec.X * 0.25f, 4f, 45f));

            var lifeVec = GetEmitterKfpFirst(em, "particleLife", new Vector4(0.8f, 1.4f, 0f, 0f));
            var lifeMin = SanitizeFloat(lifeVec.X, 0.8f, 0.12f, 8f);
            var lifeMax = SanitizeFloat(lifeVec.Y, lifeMin, lifeMin, 8f);

            var speedVec = GetEmitterKfpFirst(em, "speedScalar", new Vector4(1f, 2f, 0f, 0f));
            var speedMin = SanitizeFloat(speedVec.X, 0.8f, 0f, 25f);
            var speedMax = SanitizeFloat(speedVec.Y, Math.Max(speedMin, 1.2f), speedMin, 25f);

            var sizeScalarVec = GetEmitterKfpFirst(em, "sizeScalar", new Vector4(1f, 1f, 1f, 1f));
            var sizeScalar = SanitizeFloat(sizeScalarVec.X, 1f, 0.05f, 1000f);

            var createDom = em?.CreationDomainObj;
            var targetDom = em?.TargetDomainObj;
            var createOuter = GetKfpFirst(createDom?.SizeOuterKFP, new Vector4(0.15f, 0.15f, 0.15f, 0f));
            var createPos = GetKfpFirst(createDom?.PositionKFP, Vector4.Zero);
            var targetOuter = GetKfpFirst(targetDom?.SizeOuterKFP, new Vector4(0.5f, 0.5f, 0.8f, 0f));

            string textureName = null;
            Texture directTexture = null;
            if (pr?.ShaderVars?.data_items != null)
            {
                foreach (var sv in pr.ShaderVars.data_items)
                {
                    if (sv is ParticleShaderVarTexture texVar)
                    {
                        if (texVar.Texture != null)
                        {
                            directTexture = texVar.Texture;
                            if (!string.IsNullOrWhiteSpace(texVar.Texture.Name)) textureName = texVar.Texture.Name;
                        }
                        if (!string.IsNullOrWhiteSpace(texVar.TextureName?.Value))
                        {
                            textureName = texVar.TextureName.Value.Trim();
                        }
                    }
                }
            }
            if (directTexture != null && !string.IsNullOrWhiteSpace(textureName) && !textureLookup.ContainsKey(textureName))
            {
                textureLookup[textureName] = directTexture;
            }

            var d = new PtfxEmitterDescriptor
            {
                Name = emitterName,
                StartRatio = startRatio,
                EndRatio = endRatio,
                IsOneShot = em?.IsOneShot != 0,
                SpawnRate = spawnRate,
                LifeMin = lifeMin,
                LifeMax = lifeMax,
                SpeedMin = speedMin,
                SpeedMax = speedMax,
                SizeScalar = sizeScalar,
                EventTint = UnpackArgb(ev.ColourTintMin),
                CreationDomainType = createDom?.DomainType ?? ParticleDomainType.Sphere,
                CreationPos = new Vector3(
                    SanitizeFloat(createPos.X, 0f, -5f, 5f),
                    SanitizeFloat(createPos.Y, 0f, -5f, 5f),
                    SanitizeFloat(createPos.Z, 0f, -5f, 5f)),
                CreationSize = new Vector3(
                    Math.Clamp(Math.Abs(SanitizeFloat(createOuter.X, 0.1f, 0f, 8f)), 0.02f, 5f),
                    Math.Clamp(Math.Abs(SanitizeFloat(createOuter.Y, 0.1f, 0f, 8f)), 0.02f, 5f),
                    Math.Clamp(Math.Abs(SanitizeFloat(createOuter.Z, 0.1f, 0f, 8f)), 0.02f, 5f)),
                TargetSize = new Vector3(
                    SanitizeFloat(targetOuter.X, 0.6f, -15f, 15f),
                    SanitizeFloat(targetOuter.Y, 0.6f, -15f, 15f),
                    SanitizeFloat(targetOuter.Z, 0.6f, -15f, 15f)),
                BlendAdditive = pr != null && (pr.BlendSet == 1 || pr.BlendSet == 2),
                TexFrameMin = pr != null ? (int)pr.TexFrameIDMin : 0,
                TexFrameMax = pr != null ? (int)pr.TexFrameIDMax : 0,
                TextureName = textureName,
                DirectTexture = directTexture,
                Models = pr?.Drawables?.data_items?.Where(model => model != null).ToArray() ?? Array.Empty<ParticleDrawable>()
            };

            if (pr?.AllBehaviours?.data_items != null)
            {
                foreach (var beh in pr.AllBehaviours.data_items)
                {
                    if (beh is ParticleBehaviourColour colBeh)
                    {
                        d.ColorKeysMin = ReadKeys(colBeh.RGBAMinKFP);
                        d.ColorKeysMax = ReadKeys(colBeh.RGBAMaxKFP);
                        d.CanTint = colBeh.RGBCanTint != 0;
                    }
                    else if (beh is ParticleBehaviourSize sizeBeh)
                    {
                        d.SizeKeysMin = ReadKeys(sizeBeh.WhdMinKFP);
                        d.SizeKeysMax = ReadKeys(sizeBeh.WhdMaxKFP);
                    }
                    else if (beh is ParticleBehaviourAcceleration accBeh)
                    {
                        d.HasGravity = accBeh.EnableGravity != 0;
                        var accKeys = ReadKeys(accBeh.XYZMinKFP);
                        if (accKeys.Count > 0)
                        {
                            var v = accKeys[0].Value;
                            d.Acceleration = new Vector3(
                                SanitizeFloat(v.X, 0f, -40f, 40f),
                                SanitizeFloat(v.Y, 0f, -40f, 40f),
                                SanitizeFloat(v.Z, 0f, -120f, 40f));
                        }
                    }
                    else if (beh is ParticleBehaviourDampening dampBeh)
                    {
                        var dk = ReadKeys(dampBeh.XYZMinKFP);
                        if (dk.Count > 0)
                        {
                            d.Dampening = Math.Clamp(Math.Max(dk[0].Value.X, Math.Max(dk[0].Value.Y, dk[0].Value.Z)), 0f, 12f);
                        }
                    }
                    else if (beh is ParticleBehaviourRotation rotBeh)
                    {
                        var initK = ReadKeys(rotBeh.InitialAngleMinKFP);
                        var rateK = ReadKeys(rotBeh.AngleMinKFP);
                        if (initK.Count > 0) d.InitialRotationDeg = SanitizeFloat(initK[0].Value.X, 0f, -360f, 360f);
                        if (rateK.Count > 0) d.RotationRateDeg = SanitizeFloat(rateK[0].Value.X, 0f, -720f, 720f);
                    }
                    else if (beh is ParticleBehaviourAnimateTexture animBeh)
                    {
                        d.AnimLastFrameId = Math.Max(d.TexFrameMax, animBeh.LastFrameID);
                        d.AnimScaledOverLife = animBeh.IsScaledOverParticleLife != 0;
                        d.AnimLoop = animBeh.LoopMode != 0;
                        var rateK = ReadKeys(animBeh.AnimRateKFP);
                        if (rateK.Count > 0) d.AnimRate = SanitizeFloat(rateK[0].Value.X, 18f, 0.5f, 90f);
                    }
                }
            }

            if (d.ColorKeysMin.Count == 0)
            {
                d.ColorKeysMin.Add(new KeyPoint(0f, new Vector4(0.85f, 0.85f, 0.85f, 0.9f)));
                d.ColorKeysMin.Add(new KeyPoint(1f, new Vector4(0.85f, 0.85f, 0.85f, 0f)));
            }
            if (d.SizeKeysMin.Count == 0)
            {
                d.SizeKeysMin.Add(new KeyPoint(0f, new Vector4(0.6f, 0.6f, 0.6f, 1f)));
                d.SizeKeysMin.Add(new KeyPoint(1f, new Vector4(1.1f, 1.1f, 1.1f, 1f)));
            }
            return d;
        }

        public Color ResolveEffectPrimaryColor(PtfxEffectDescriptor desc)
        {
            if (desc == null || desc.Emitters.Count == 0) return Color.FromRgb(185, 195, 220);
            foreach (var em in desc.Emitters)
            {
                var c = SampleKeyVector(em.ColorKeysMin, 0.1f, Vector4.One);
                if (em.CanTint) c *= em.EventTint;
                var r = (byte)Math.Clamp(MathF.Pow(Math.Max(c.X, 0f), 1f / 2.2f) * 255f, 0f, 255f);
                var g = (byte)Math.Clamp(MathF.Pow(Math.Max(c.Y, 0f), 1f / 2.2f) * 255f, 0f, 255f);
                var b = (byte)Math.Clamp(MathF.Pow(Math.Max(c.Z, 0f), 1f / 2.2f) * 255f, 0f, 255f);
                if (r + g + b > 24) return Color.FromRgb(r, g, b);
            }
            return Color.FromRgb(210, 72, 72);
        }

        private PtfxEffectDescriptor seededEffect;
        private ParticleSeed[][] particleSeeds;

        private readonly record struct ParticleSeed(float SpawnTime, float Life, float PhaseOffset, float ColorMix,
            float RotationMix, float SizeMix, Vector3 Position, Vector3 Velocity);

        private ParticleSeed[][] PrepareParticleSeeds(PtfxEffectDescriptor effect)
        {
            if (ReferenceEquals(seededEffect, effect)) return particleSeeds;
            var duration = Math.Max(.4f, effect.Duration);
            var cycle = effect.PreviewDuration;
            var effectHash = effect.Name.GetHashCode(StringComparison.OrdinalIgnoreCase);
            var seeds = new ParticleSeed[effect.Emitters.Count][];
            for (var index = 0; index < seeds.Length; index++)
            {
                var emitter = effect.Emitters[index];
                var start = emitter.StartRatio * duration;
                var end = Math.Max(start + .08f, emitter.EndRatio * duration);
                var emitWindow = Math.Max(.12f, end - start);
                var count = emitter.IsOneShot
                    ? Math.Clamp((int)MathF.Ceiling(emitter.SpawnRate * 2.2f), 8, 90)
                    : Math.Clamp((int)MathF.Ceiling(emitter.SpawnRate * emitWindow), 10, 140);
                var target = new Vector3(Math.Max(.25f, Math.Abs(emitter.TargetSize.X)),
                    Math.Max(.25f, Math.Abs(emitter.TargetSize.Y)), Math.Max(.25f, Math.Abs(emitter.TargetSize.Z))) * .42f;
                var emitterSeeds = new ParticleSeed[count];
                var seedBase = unchecked(index * 7919 + effectHash);
                for (var particle = 0; particle < count; particle++)
                {
                    var h0 = Hash01(seedBase + particle * 31 + 1);
                    var h1 = Hash01(seedBase + particle * 31 + 2);
                    var h2 = Hash01(seedBase + particle * 31 + 3);
                    var h3 = Hash01(seedBase + particle * 31 + 4);
                    var h4 = Hash01(seedBase + particle * 31 + 5);
                    var life = Math.Clamp(emitter.LifeMin + (emitter.LifeMax - emitter.LifeMin) * h0, .18f, 6);
                    var spawn = emitter.IsOneShot ? start + h1 * h1 * .45f * emitWindow : (particle / (float)count + h1 * .15f) * cycle;
                    var position = emitter.CreationPos + RandomUnitVector(h2, h3) * emitter.CreationSize * MathF.Cbrt(h4);
                    var direction = RandomUnitVector(Hash01(seedBase + particle * 53 + 7), Hash01(seedBase + particle * 53 + 9));
                    var speed = emitter.SpeedMin + (emitter.SpeedMax - emitter.SpeedMin) * h2;
                    var velocity = direction * target * Math.Clamp(speed * .45f, .25f, 2.4f);
                    emitterSeeds[particle] = new ParticleSeed(spawn, life, h0, h1, h2, h3, position, velocity);
                }
                seeds[index] = emitterSeeds;
            }
            seededEffect = effect;
            return particleSeeds = seeds;
        }

        public bool BuildFrame(
            string effectName,
            double timeSec,
            HashSet<int> disabledEmitters,
            bool showParticles,
            out IReadOnlyList<NativeModelRenderer.ParticleRenderBatch> batches,
            out int activeParticles,
            int[] emitterCounts = null)
        {
            batches = Array.Empty<NativeModelRenderer.ParticleRenderBatch>();
            activeParticles = 0;
            if (emitterCounts != null) Array.Clear(emitterCounts);

            if (string.IsNullOrWhiteSpace(effectName) || !effectsByName.TryGetValue(effectName, out var desc)) return false;
            if (!showParticles || desc.Emitters.Count == 0) return true;

            var seeds = PrepareParticleSeeds(desc);
            var cycle = desc.PreviewDuration;
            var localTime = (float)(timeSec % cycle);
            if (localTime < 0) localTime += cycle;

            var byTexture = new Dictionary<string, NativeModelRenderer.ParticleRenderBatch>(StringComparer.OrdinalIgnoreCase);

            for (var eIdx = 0; eIdx < desc.Emitters.Count; eIdx++)
            {
                var em = desc.Emitters[eIdx];
                if (disabledEmitters?.Contains(eIdx) == true) continue;

                var sprite = GetOrDecodeSprite(em.TextureName, em.DirectTexture);
                var batchKey = $"{(em.TextureName ?? "__soft_glow__")}|{(em.BlendAdditive ? "add" : "alpha")}";
                if (!byTexture.TryGetValue(batchKey, out var batch))
                {
                    batch = new NativeModelRenderer.ParticleRenderBatch
                    {
                        TextureKey = batchKey,
                        TexturePixels = sprite?.Pixels,
                        Additive = em.BlendAdditive,
                        Billboards = new List<NativeModelRenderer.ParticleBillboard>(64)
                    };
                    byTexture[batchKey] = batch;
                }
                var list = (List<NativeModelRenderer.ParticleBillboard>)batch.Billboards;

                var (cols, rows) = ComputeSpriteGrid(sprite, Math.Max(em.AnimLastFrameId, em.TexFrameMax));
                var minFrame = Math.Clamp(em.TexFrameMin, 0, cols * rows - 1);
                var maxFrame = Math.Clamp(Math.Max(minFrame, Math.Max(em.TexFrameMax, em.AnimLastFrameId)), minFrame, cols * rows - 1);

                var accelGta = em.Acceleration * .18f;
                if (em.HasGravity && accelGta.Z > -2f) accelGta.Z -= 6.5f;
                accelGta.Z = Math.Clamp(accelGta.Z, -16f, 12f);
                var damp = Math.Max(.25f, em.Dampening);
                var sizeMul = em.SizeScalar > 25f ? .105f : Math.Clamp(em.SizeScalar * .095f, .08f, .30f);
                var aspect = sprite != null && sprite.Height > 0
                    ? Math.Clamp((sprite.Width / (float)cols) / Math.Max(1f, sprite.Height / (float)rows), .35f, 2.5f) : 1f;
                var invC = 1f / cols;
                var invR = 1f / rows;

                foreach (var seed in seeds[eIdx])
                {
                    var age = localTime - seed.SpawnTime;
                    if (!em.IsOneShot)
                    {
                        age %= cycle;
                        if (age < 0f) age += cycle;
                    }
                    if (age < 0f || age > seed.Life) continue;

                    var u = Math.Clamp(age / seed.Life, 0f, 1f);
                    var effT = (1f - MathF.Exp(-damp * age)) / damp;
                    var gtaPos = seed.Position + seed.Velocity * effT + accelGta * (.5f * age * age);
                    const float originLiftY = .85f;
                    var worldPos = new Vector3(gtaPos.X, Math.Max(.025f, gtaPos.Z + originLiftY), -gtaPos.Y);

                    // Size over particle life.
                    var sMin = SampleKeyVector(em.SizeKeysMin, u, new Vector4(0.8f, 0.8f, 0.8f, 1f));
                    var sMax = em.SizeKeysMax.Count > 0 ? SampleKeyVector(em.SizeKeysMax, u, sMin) : sMin;
                    var rawW = Math.Max(0.02f, sMin.X + (sMax.X - sMin.X) * seed.SizeMix);
                    var rawH = Math.Max(0.02f, (sMin.Y > 0.001f ? sMin.Y : sMin.X) + ((sMax.Y > 0.001f ? sMax.Y : sMax.X) - (sMin.Y > 0.001f ? sMin.Y : sMin.X)) * seed.SizeMix);
                    var wMeters = Math.Clamp(rawW * sizeMul, 0.06f, 1.65f);
                    var hMeters = Math.Clamp(rawH * sizeMul / MathF.Max(0.5f, aspect), 0.06f, 1.65f);

                    // Smooth fade-in and fade-out plus real RGBA curve + linear color lift so crimson reads accurately.
                    var cMin = SampleKeyVector(em.ColorKeysMin, u, Vector4.One);
                    var cMax = em.ColorKeysMax.Count > 0 ? SampleKeyVector(em.ColorKeysMax, u, cMin) : cMin;
                    var rgba = Vector4.Lerp(cMin, cMax, seed.ColorMix);
                    if (em.CanTint) rgba *= em.EventTint;
                    var alphaEnv = MathF.Sin(Math.Clamp(u, 0f, 1f) * MathF.PI);
                    rgba.W = Math.Clamp(rgba.W * (0.45f + 0.55f * alphaEnv), 0f, 1f);
                    if (rgba.W < 0.015f) continue;

                    var rotRad = (em.InitialRotationDeg * (0.5f + seed.RotationMix) + em.RotationRateDeg * age) * (MathF.PI / 180f);

                    int frameIdx;
                    if (maxFrame <= minFrame)
                    {
                        frameIdx = minFrame;
                    }
                    else if (em.AnimScaledOverLife)
                    {
                        frameIdx = minFrame + (int)MathF.Floor(u * (maxFrame - minFrame + 0.99f));
                    }
                    else
                    {
                        var span = maxFrame - minFrame + 1;
                        var step = (int)MathF.Floor((age * em.AnimRate + seed.PhaseOffset * span) % span);
                        frameIdx = minFrame + step;
                    }
                    frameIdx = Math.Clamp(frameIdx, 0, cols * rows - 1);
                    var col = frameIdx % cols;
                    var row = frameIdx / cols;
                    var uvRect = new Vector4(col * invC, row * invR, (col + 1) * invC, (row + 1) * invR);

                    list.Add(new NativeModelRenderer.ParticleBillboard(worldPos, wMeters, hMeters, rotRad, rgba, uvRect));
                    activeParticles++;
                    if (emitterCounts != null && eIdx < emitterCounts.Length) emitterCounts[eIdx]++;
                }
            }

            batches = byTexture.Values.Where(b => b.Billboards.Count > 0).ToList();
            return true;
        }

        private DecodedSpriteTexture GetOrDecodeSprite(string textureName, Texture directTex)
        {
            var key = !string.IsNullOrWhiteSpace(textureName) ? textureName.Trim() : directTex?.Name;
            if (string.IsNullOrWhiteSpace(key)) return null;

            lock (textureLock)
            {
                if (decodedTextures.TryGetValue(key, out var cached)) return cached;

                Texture tex = directTex;
                if (tex == null && !textureLookup.TryGetValue(key, out tex))
                {
                    decodedTextures[key] = null;
                    return null;
                }

                try
                {
                    var bmp = YtdTextureDecoder.DecodeMipBitmap(tex, 0, out _);
                    if (bmp == null)
                    {
                        decodedTextures[key] = null;
                        return null;
                    }

                    BitmapSource scaled = bmp;
                    if (bmp.PixelWidth > 512 || bmp.PixelHeight > 512)
                    {
                        var factor = Math.Min(512.0 / bmp.PixelWidth, 512.0 / bmp.PixelHeight);
                        scaled = new TransformedBitmap(bmp, new ScaleTransform(factor, factor));
                    }

                    var bgra = scaled.Format == PixelFormats.Bgra32
                        ? scaled
                        : new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);

                    var w = bgra.PixelWidth;
                    var h = bgra.PixelHeight;
                    var pixels = new byte[w * h * 4];
                    bgra.CopyPixels(pixels, w * 4, 0);

                    // Some DXT1 PTFX textures (e.g. *_rgb streaks) store luminance in RGB with opaque A=255.
                    byte minA = 255;
                    for (var i = 3; i < pixels.Length; i += 4)
                    {
                        if (pixels[i] < minA) minA = pixels[i];
                    }
                    if (minA >= 250)
                    {
                        for (var i = 0; i < pixels.Length; i += 4)
                        {
                            var luma = Math.Max(pixels[i], Math.Max(pixels[i + 1], pixels[i + 2]));
                            pixels[i + 3] = luma;
                        }
                    }

                    var decoded = new DecodedSpriteTexture(new NativeTexturePixels(w, h, pixels), w, h);
                    decodedTextures[key] = decoded;
                    return decoded;
                }
                catch
                {
                    decodedTextures[key] = null;
                    return null;
                }
            }
        }

        private static (int Cols, int Rows) ComputeSpriteGrid(DecodedSpriteTexture sprite, int maxFrameId)
        {
            if (sprite == null || maxFrameId <= 0) return (1, 1);
            var minTiles = maxFrameId + 1;
            var texRatio = sprite.Width / Math.Max(1f, sprite.Height);

            var bestCols = 1;
            var bestRows = 1;
            var bestScore = float.MaxValue;
            for (var c = 1; c <= 8; c++)
            {
                for (var r = 1; r <= 8; r++)
                {
                    if (c * r < minTiles) continue;
                    var tileRatio = (sprite.Width / (float)c) / Math.Max(1f, sprite.Height / (float)r);
                    var ratioErr = MathF.Abs(MathF.Log(Math.Max(0.05f, tileRatio)));
                    var waste = (c * r - minTiles) * 0.15f;
                    var score = ratioErr * 2.5f + waste;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestCols = c;
                        bestRows = r;
                    }
                }
            }
            if (bestCols == 1 && bestRows == 1 && texRatio < 0.6f && minTiles >= 2)
            {
                return (1, Math.Min(8, minTiles));
            }
            return (bestCols, bestRows);
        }

        private static Vector4 GetEmitterKfpFirst(ParticleEmitterRule em, string contains, Vector4 fallback)
        {
            if (em?.KeyframeProps == null) return fallback;
            foreach (var kp in em.KeyframeProps)
            {
                if (kp == null) continue;
                if (kp.Name.ToString().IndexOf(contains, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return GetKfpFirst(kp, fallback);
                }
            }
            return fallback;
        }

        private static Vector4 GetKfpFirst(ParticleKeyframeProp kfp, Vector4 fallback)
        {
            var items = kfp?.Values?.data_items;
            if (items == null || items.Length == 0) return fallback;
            var v = items[0].KeyframeValue;
            return new Vector4(v.X, v.Y, v.Z, v.W);
        }

        private static List<KeyPoint> ReadKeys(ParticleKeyframeProp kfp)
        {
            var result = new List<KeyPoint>();
            var items = kfp?.Values?.data_items;
            if (items == null) return result;
            foreach (var item in items)
            {
                var v = item.KeyframeValue;
                result.Add(new KeyPoint(Math.Clamp(SanitizeFloat(item.KeyframeTime.X, 0f, 0f, 1f), 0f, 1f), new Vector4(v.X, v.Y, v.Z, v.W)));
            }
            result.Sort((a, b) => a.Time.CompareTo(b.Time));
            return result;
        }

        private static Vector4 SampleKeyVector(IReadOnlyList<KeyPoint> keys, float t, Vector4 fallback)
        {
            if (keys == null || keys.Count == 0) return fallback;
            if (t <= keys[0].Time || keys.Count == 1) return keys[0].Value;
            for (var i = 1; i < keys.Count; i++)
            {
                if (t <= keys[i].Time)
                {
                    var dt = Math.Max(1e-5f, keys[i].Time - keys[i - 1].Time);
                    var f = Math.Clamp((t - keys[i - 1].Time) / dt, 0f, 1f);
                    return Vector4.Lerp(keys[i - 1].Value, keys[i].Value, f);
                }
            }
            return keys[keys.Count - 1].Value;
        }

        private static Vector4 UnpackArgb(uint argb)
        {
            if (argb == 0) return Vector4.One;
            var a = ((argb >> 24) & 0xFF) / 255f;
            var r = ((argb >> 16) & 0xFF) / 255f;
            var g = ((argb >> 8) & 0xFF) / 255f;
            var b = (argb & 0xFF) / 255f;
            return new Vector4(r, g, b, a);
        }

        private static float SanitizeFloat(float val, float fallback, float min, float max)
        {
            if (float.IsNaN(val) || float.IsInfinity(val)) return fallback;
            return Math.Clamp(val, min, max);
        }

        private static float Hash01(int seed)
        {
            unchecked
            {
                uint x = (uint)seed;
                x ^= x >> 16;
                x *= 0x7feb352dU;
                x ^= x >> 15;
                x *= 0x846ca68bU;
                x ^= x >> 16;
                return (x & 0x00FFFFFF) / 16777215f;
            }
        }

        private static Vector3 RandomUnitVector(float u0, float u1)
        {
            var theta = u0 * MathF.PI * 2f;
            var z = u1 * 2f - 1f;
            var r = MathF.Sqrt(Math.Max(0f, 1f - z * z));
            return new Vector3(r * MathF.Cos(theta), r * MathF.Sin(theta), z);
        }

        private sealed class DecodedSpriteTexture
        {
            public DecodedSpriteTexture(NativeTexturePixels pixels, int width, int height)
            {
                Pixels = pixels;
                Width = width;
                Height = height;
            }
            public NativeTexturePixels Pixels { get; }
            public int Width { get; }
            public int Height { get; }
        }

        internal readonly struct KeyPoint
        {
            public KeyPoint(float time, Vector4 value) { Time = time; Value = value; }
            public float Time { get; }
            public Vector4 Value { get; }
        }

        internal sealed class PtfxEffectDescriptor
        {
            public string Name { get; set; }
            public float Duration { get; set; } = 1f;
            public float PreviewDuration => AnyOneShot
                ? Math.Max(Math.Max(0.4f, Duration) + 0.25f, Math.Max(0.4f, Duration) + MaxParticleLife * 0.75f)
                : Math.Max(Duration, 2.5f);
            public bool AnyOneShot { get; set; }
            public float MaxParticleLife { get; set; } = 1.5f;
            public Color PrimaryColor { get; set; } = Colors.White;
            public List<PtfxEmitterDescriptor> Emitters { get; } = new List<PtfxEmitterDescriptor>();
        }

        internal sealed class PtfxEmitterDescriptor
        {
            public string Name { get; set; }
            public float StartRatio { get; set; }
            public float EndRatio { get; set; } = 1f;
            public bool IsOneShot { get; set; }
            public float SpawnRate { get; set; } = 8f;
            public float LifeMin { get; set; } = 0.8f;
            public float LifeMax { get; set; } = 1.4f;
            public float SpeedMin { get; set; } = 0.8f;
            public float SpeedMax { get; set; } = 1.6f;
            public float SizeScalar { get; set; } = 1f;
            public Vector4 EventTint { get; set; } = Vector4.One;
            public ParticleDomainType CreationDomainType { get; set; }
            public Vector3 CreationPos { get; set; }
            public Vector3 CreationSize { get; set; } = new Vector3(0.15f);
            public Vector3 TargetSize { get; set; } = new Vector3(0.5f);
            public bool BlendAdditive { get; set; }
            public int TexFrameMin { get; set; }
            public int TexFrameMax { get; set; }
            public string TextureName { get; set; }
            public Texture DirectTexture { get; set; }
            public IReadOnlyList<ParticleDrawable> Models { get; init; }
            public List<KeyPoint> ColorKeysMin { get; set; } = new List<KeyPoint>();
            public List<KeyPoint> ColorKeysMax { get; set; } = new List<KeyPoint>();
            public bool CanTint { get; set; } = true;
            public List<KeyPoint> SizeKeysMin { get; set; } = new List<KeyPoint>();
            public List<KeyPoint> SizeKeysMax { get; set; } = new List<KeyPoint>();
            public bool HasGravity { get; set; }
            public Vector3 Acceleration { get; set; }
            public float Dampening { get; set; } = 0.6f;
            public float InitialRotationDeg { get; set; }
            public float RotationRateDeg { get; set; } = 18f;
            public int AnimLastFrameId { get; set; }
            public bool AnimScaledOverLife { get; set; } = true;
            public bool AnimLoop { get; set; }
            public float AnimRate { get; set; } = 18f;
        }
    }
}
