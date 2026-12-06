using CodeWalker.GameFiles;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using NumericsVector3 = System.Numerics.Vector3;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>
    /// Fast in-process loader & skeleton pose evaluator for GTA V .ycd clip dictionaries.
    /// Evaluates ClipAnimation / ClipAnimationList / Animation tracks directly onto the
    /// bundled Freemode PED skeleton for real-time 3D viewport playback.
    /// </summary>
    internal sealed class YcdPreviewEngine
    {
        public sealed class ClipDescriptor
        {
            public int Index { get; init; }
            public string Name { get; init; } = string.Empty;
            public string TypeLabel { get; init; } = "Clip";
            public float StartTime { get; init; }
            public float EndTime { get; init; }
            public float Duration { get; init; }
            public int FrameCount { get; init; }
            public int TrackCount { get; init; }
            public int BoneCount { get; init; }
            public string AnimationName { get; init; } = string.Empty;
            public Animation PrimaryAnimation { get; init; }
            public IReadOnlyList<ClipAnimationsEntry> AnimationLayers { get; init; }
            public float Rate { get; init; } = 1f;
        }

        private readonly List<ClipDescriptor> clips = new List<ClipDescriptor>();
        public IReadOnlyList<ClipDescriptor> Clips => clips;
        public bool IsVehicleAnimation { get; private set; }
        public string SourcePath { get; private set; } = string.Empty;

        public static YcdPreviewEngine TryLoad(string ycdPath) => TryLoad(ycdPath, null);

        public static YcdPreviewEngine TryLoad(string ycdPath, string archiveEntry)
        {
            if (string.IsNullOrWhiteSpace(ycdPath) || !File.Exists(ycdPath)) return null;
            try
            {
                var data = File.ReadAllBytes(ycdPath);
                if (data == null || data.Length < 16) return null;

                RpfResourceFileEntry entry;
                if (BitConverter.ToUInt32(data, 0) == 0x37435352)
                {
                    entry = RpfFile.CreateResourceFileEntry(ref data, 0);
                    data = ResourceBuilder.Decompress(data);
                }
                else
                {
                    entry = new RpfResourceFileEntry();
                }

                var name = Path.GetFileName(ycdPath);
                var lower = name.ToLowerInvariant();
                entry.Name = name;
                entry.NameLower = lower;
                entry.Path = ycdPath;
                entry.NameHash = JenkHash.GenHash(lower);
                entry.ShortNameHash = JenkHash.GenHash(Path.GetFileNameWithoutExtension(lower) ?? lower);

                var ycd = new YcdFile();
                ycd.Load(data, entry);
                if (ycd.ClipDictionary == null) return null;

                var engine = new YcdPreviewEngine
                {
                    SourcePath = ycdPath
                };
                engine.IndexClips(ycd);
                engine.DetectVehicleAnimation(archiveEntry ?? ycdPath);
                return engine;
            }
            catch
            {
                return null;
            }
        }

        private void DetectVehicleAnimation(string ycdPath)
        {
            var fileName = Path.GetFileName(ycdPath ?? string.Empty);
            IsVehicleAnimation = fileName.StartsWith("va_", StringComparison.OrdinalIgnoreCase) ||
                ycdPath.Contains("vehicles.rpf", StringComparison.OrdinalIgnoreCase);
        }

        internal string FindCompatiblePed(ClipDescriptor clip, string archiveEntry, CancellationToken token)
        {
            var animations = clip.AnimationLayers is { Count: > 0 }
                ? clip.AnimationLayers.Select(layer => layer.Animation)
                : Enumerable.Repeat(clip.PrimaryAnimation, 1);
            var bones = animations.Where(anim => anim?.BoneIds?.data_items != null)
                .SelectMany(anim => anim.BoneIds.data_items)
                .Where(track => track.Track <= 2 && track.BoneId != 0)
                .Select(track => track.BoneId)
                .Distinct().ToArray();
            if (bones.Length == 0) return null;

            var clipHint = GetPedHint(clip.Name + "/" + clip.AnimationName);
            var fileHint = GetPedHint((archiveEntry ?? SourcePath) + "/" + Path.GetFileName(SourcePath));
            var hint = clipHint?.StartsWith("player_", StringComparison.Ordinal) == true
                ? clipHint
                : fileHint?.StartsWith("player_", StringComparison.Ordinal) == true ? fileHint : clipHint ?? fileHint;
            if (hint != null && Coverage(hint) >= 0.6) return hint;

            var male = Coverage("male");
            if (male == 1d) return "male";
            var female = Coverage("female");
            if (Math.Max(male, female) < 0.6) return null;
            return female > male ? "female" : "male";

            double Coverage(string ped)
            {
                token.ThrowIfCancellationRequested();
                var map = FreemodePedService.GetAnimationSkeleton(ped, token)?.BonesMap;
                return map == null ? 0d : bones.Count(map.ContainsKey) / (double)bones.Length;
            }
        }

        private static string GetPedHint(string name)
        {
            if (Regex.IsMatch(name, @"(?:^|[^a-z0-9])(?:player_zero|p_m_zero|michael)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase)) return "player_zero";
            if (Regex.IsMatch(name, @"(?:^|[^a-z0-9])(?:player_one|p_m_one|franklin)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase)) return "player_one";
            if (Regex.IsMatch(name, @"(?:^|[^a-z0-9])(?:player_two|p_m_two|trevor)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase)) return "player_two";
            if (Regex.IsMatch(name, @"(?:^|[^a-z0-9])(?:mp_f_freemode_01|female|move_f|p_f)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase)) return "female";
            if (Regex.IsMatch(name, @"(?:^|[^a-z0-9])(?:mp_m_freemode_01|male|move_m|p_m)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase)) return "male";
            return null;
        }

        public static bool EvaluateAnimationAtTime(Animation anim, Skeleton skel, float timeSeconds)
        {
            if (anim == null || skel?.Bones?.Items == null || skel.BonesMap == null || anim.BoneIds?.data_items == null) return false;
            foreach (var b in skel.Bones.Items) b.ResetAnimTransform();

            var animDur = Math.Max(0.001f, anim.Duration);
            var safeT = Math.Clamp(timeSeconds, 0f, Math.Max(0f, animDur - MathF.Min(0.0005f, animDur * 0.001f)));
            var interpolated = anim.Frames > 1;
            Animation.FramePosition fp;
            if (!interpolated)
            {
                fp = new Animation.FramePosition { Frame0 = 0, Frame1 = 0, Alpha0 = 1f, Alpha1 = 0f };
            }
            else
            {
                fp = anim.GetFramePosition(safeT);
                var maxFrameIdx = Math.Max(0, anim.Frames - 1);
                if (fp.Frame0 >= maxFrameIdx)
                {
                    fp.Frame0 = maxFrameIdx;
                    fp.Frame1 = maxFrameIdx;
                    fp.Alpha0 = 1f;
                    fp.Alpha1 = 0f;
                }
                else if (fp.Frame1 > maxFrameIdx)
                {
                    fp.Frame1 = maxFrameIdx;
                }
            }

            var boneIds = anim.BoneIds.data_items;
            for (var ti = 0; ti < boneIds.Length; ti++)
            {
                var bid = boneIds[ti];
                if (!skel.BonesMap.TryGetValue(bid.BoneId, out var bone) || bone == null) continue;
                try
                {
                    switch (bid.Track)
                    {
                        case 0:
                        {
                            var v = anim.EvaluateVector4(fp, ti, interpolated);
                            bone.AnimTranslation = new SharpDX.Vector3(v.X, v.Y, v.Z);
                            break;
                        }
                        case 1:
                        {
                            var q = anim.EvaluateQuaternion(fp, ti, interpolated);
                            if (!float.IsNaN(q.X) && q.LengthSquared() > 1e-6f)
                            {
                                q.Normalize();
                                bone.AnimRotation = q;
                            }
                            break;
                        }
                        case 2:
                        {
                            var v = anim.EvaluateVector4(fp, ti, interpolated);
                            if (v.X > 0.01f && v.Y > 0.01f && v.Z > 0.01f)
                            {
                                bone.AnimScale = new SharpDX.Vector3(v.X, v.Y, v.Z);
                            }
                            break;
                        }
                    }
                }
                catch
                {
                }
            }

            foreach (var b in skel.Bones.Items)
            {
                b.UpdateAnimTransform();
            }
            return true;
        }

        private void IndexClips(YcdFile ycd)
        {
            var clipEntries = ycd.ClipMap?.Values?.Where(c => c?.Clip != null).ToList() ?? new List<ClipMapEntry>();
            if (clipEntries.Count > 0)
            {
                foreach (var cme in clipEntries)
                {
                    var clip = cme.Clip;
                    var rawName = clip.ShortName;
                    if (string.IsNullOrWhiteSpace(rawName)) rawName = clip.Name;
                    if (string.IsNullOrWhiteSpace(rawName)) rawName = $"clip_{clips.Count}";
                    var cleanName = Path.GetFileNameWithoutExtension(rawName.Replace('/', '\\'));
                    if (string.IsNullOrWhiteSpace(cleanName)) cleanName = rawName;

                    Animation primaryAnim = null;
                    var trackCount = 0;
                    var typeLabel = "Clip";
                    float clipStartTime = 0f;
                    float clipEndTime = 0f;
                    float clipDuration = 0f;

                    if (clip is ClipAnimation singleClip)
                    {
                        primaryAnim = singleClip.Animation;
                        trackCount = primaryAnim != null ? 1 : 0;
                        clipStartTime = singleClip.StartTime;
                        clipEndTime = singleClip.EndTime;
                        clipDuration = singleClip.EndTime - singleClip.StartTime;
                        typeLabel = "Animation";
                    }
                    else if (clip is ClipAnimationList listClip)
                    {
                        var list = listClip.Animations;
                        if (list != null)
                        {
                            trackCount = list.Count;
                            for (var li = 0; li < list.Count; li++)
                            {
                                if (list[li]?.Animation != null)
                                {
                                    primaryAnim = list[li].Animation;
                                    clipStartTime = list[li].StartTime;
                                    clipEndTime = list[li].EndTime;
                                    break;
                                }
                            }
                        }
                        clipDuration = listClip.Duration;
                        if (clipEndTime <= clipStartTime && clipDuration > 0.001f)
                        {
                            clipEndTime = clipStartTime + clipDuration;
                        }
                        typeLabel = "AnimationList";
                    }

                    var duration = clipDuration > 0.001f
                        ? clipDuration
                        : (clipEndTime > clipStartTime ? (clipEndTime - clipStartTime) : (primaryAnim?.Duration ?? 1.0f));
                    var frameCount = primaryAnim != null ? Math.Max(1, (int)primaryAnim.Frames) : Math.Max(2, (int)MathF.Ceiling(duration * 30f));
                    var boneIds = primaryAnim?.BoneIds?.data_items;
                    var boneCount = boneIds != null
                        ? boneIds.Select(b => b.BoneId).Distinct().Count()
                        : 0;
                    var animName = primaryAnim != null ? YcdXml.HashString(primaryAnim.Hash) : string.Empty;

                    clips.Add(new ClipDescriptor
                    {
                        Index = clips.Count,
                        Name = cleanName,
                        TypeLabel = typeLabel,
                        StartTime = Math.Max(0f, clipStartTime),
                        EndTime = Math.Max(clipStartTime, clipEndTime),
                        Duration = Math.Clamp(duration, 0.033f, 600f),
                        FrameCount = frameCount,
                        TrackCount = trackCount > 0 ? trackCount : (boneIds?.Length ?? 0),
                        BoneCount = boneCount,
                        AnimationName = animName,
                        PrimaryAnimation = primaryAnim,
                        AnimationLayers = clip is ClipAnimationList layers
                            ? Enumerable.Range(0, layers.Animations?.Count ?? 0)
                                .Select(i => layers.Animations[i])
                                .Where(entry => entry?.Animation != null)
                                .ToArray()
                            : null,
                        Rate = clip is ClipAnimation single ? single.Rate : 1f
                    });
                }
            }
            else if (ycd.AnimMap?.Values != null)
            {
                foreach (var ame in ycd.AnimMap.Values.Where(a => a?.Animation != null))
                {
                    var anim = ame.Animation;
                    var hashName = YcdXml.HashString(anim.Hash);
                    var cleanName = !string.IsNullOrWhiteSpace(hashName) ? hashName : $"anim_{clips.Count}";
                    var boneIds = anim.BoneIds?.data_items;
                    clips.Add(new ClipDescriptor
                    {
                        Index = clips.Count,
                        Name = cleanName,
                        TypeLabel = "Animation",
                        Duration = Math.Clamp(anim.Duration, 0.033f, 600f),
                        FrameCount = Math.Max(1, (int)anim.Frames),
                        TrackCount = boneIds?.Length ?? 0,
                        BoneCount = boneIds != null ? boneIds.Select(b => b.BoneId).Distinct().Count() : 0,
                        AnimationName = cleanName,
                        PrimaryAnimation = anim
                    });
                }
            }
        }

        public NativeModelScene BuildInitialSkeletonScene()
        {
            var scene = new NativeModelScene();
            var skel = FreemodePedService.GetPedSkeletonClone("male");
            var bones = skel?.Bones?.Items;
            if (bones == null || bones.Length == 0) return scene;

            skel.ResetBoneTransforms();
            var minY = float.MaxValue;
            foreach (var b in bones)
            {
                var py = b.AnimTransform.TranslationVector.Z;
                if (py < minY) minY = py;
            }
            var yShift = float.IsFinite(minY) && minY < 0f ? -minY : 0f;

            scene.Bones.Capacity = bones.Length;
            foreach (var b in bones)
            {
                var p = b.AnimTransform.TranslationVector;
                scene.Bones.Add(new NativeBone
                {
                    Name = b.Name ?? "Bone",
                    ParentIndex = b.ParentIndex,
                    Position = new NumericsVector3(p.X, p.Z + yShift, -p.Y)
                });
            }
            return scene;
        }

        public NativeAnimationClip BuildAnimationClip(int clipIndex)
        {
            if (clipIndex < 0 || clipIndex >= clips.Count) return null;
            var desc = clips[clipIndex];
            var anim = desc.PrimaryAnimation;
            var skel = FreemodePedService.GetPedSkeletonClone("male");
            var bones = skel?.Bones?.Items;
            if (bones == null || bones.Length == 0) return null;

            skel.ResetBoneTransforms();
            var minY = float.MaxValue;
            foreach (var b in bones)
            {
                var py = b.AnimTransform.TranslationVector.Z;
                if (py < minY) minY = py;
            }
            var yShift = float.IsFinite(minY) && minY < 0f ? -minY : 0f;

            var nativeBones = new List<NativeAnimationBone>(bones.Length);
            foreach (var b in bones)
            {
                nativeBones.Add(new NativeAnimationBone
                {
                    Name = b.Name ?? "Bone",
                    Tag = b.Tag,
                    ParentIndex = b.ParentIndex
                });
            }

            if (anim == null || anim.Duration <= 0.001f || anim.SequenceFrameLimit == 0 || anim.BoneIds?.data_items == null || anim.Sequences?.data_items == null)
            {
                var restFrame = new NumericsVector3[bones.Length];
                for (var bi = 0; bi < bones.Length; bi++)
                {
                    var p = bones[bi].AnimTransform.TranslationVector;
                    restFrame[bi] = new NumericsVector3(p.X, p.Z + yShift, -p.Y);
                }
                return NativeAnimationClip.Create(desc.Name, 30f, desc.Duration, nativeBones, new[] { restFrame, restFrame });
            }

            const float TargetFps = 30f;
            var animDur = Math.Max(0.001f, anim.Duration);
            var segStart = Math.Clamp(desc.StartTime, 0f, animDur);
            var segDur = desc.EndTime > desc.StartTime + 0.001f
                ? Math.Clamp(desc.EndTime - desc.StartTime, 0.033f, Math.Max(0.033f, animDur - segStart))
                : Math.Clamp(desc.Duration, 0.033f, Math.Max(0.033f, animDur - segStart));
            var duration = Math.Max(0.033f, segDur);
            var sampleCount = Math.Clamp((int)MathF.Ceiling(duration * TargetFps) + 1, 2, 240);
            var frames = new NumericsVector3[sampleCount][];
            var boneIds = anim.BoneIds.data_items;
            var maxSafeTime = Math.Max(0f, animDur - MathF.Min(0.0005f, animDur * 0.001f));

            for (var s = 0; s < sampleCount; s++)
            {
                var u = sampleCount > 1 ? s / (float)(sampleCount - 1) : 0f;
                var t = Math.Clamp(segStart + u * segDur, 0f, maxSafeTime);

                foreach (var b in bones) b.ResetAnimTransform();

                Animation.FramePosition fp;
                if (anim.Frames <= 1)
                {
                    fp = new Animation.FramePosition { Frame0 = 0, Frame1 = 0, Alpha0 = 1f, Alpha1 = 0f };
                }
                else
                {
                    fp = anim.GetFramePosition(t);
                    var maxFrameIdx = Math.Max(0, anim.Frames - 1);
                    if (fp.Frame0 >= maxFrameIdx)
                    {
                        fp.Frame0 = maxFrameIdx;
                        fp.Frame1 = maxFrameIdx;
                        fp.Alpha0 = 1f;
                        fp.Alpha1 = 0f;
                    }
                    else if (fp.Frame1 > maxFrameIdx)
                    {
                        fp.Frame1 = maxFrameIdx;
                    }
                }

                for (var ti = 0; ti < boneIds.Length; ti++)
                {
                    var bid = boneIds[ti];
                    Bone bone = null;
                    if (skel.BonesMap == null || !skel.BonesMap.TryGetValue(bid.BoneId, out bone) || bone == null)
                    {
                        continue;
                    }

                    try
                    {
                        switch (bid.Track)
                        {
                            case 0:
                            {
                                var v = anim.EvaluateVector4(fp, ti, anim.Frames > 1);
                                bone.AnimTranslation = new SharpDX.Vector3(v.X, v.Y, v.Z);
                                break;
                            }
                            case 1:
                            {
                                var q = anim.EvaluateQuaternion(fp, ti, anim.Frames > 1);
                                if (!float.IsNaN(q.X) && q.LengthSquared() > 1e-6f)
                                {
                                    q.Normalize();
                                    bone.AnimRotation = q;
                                }
                                break;
                            }
                            case 2:
                            {
                                var v = anim.EvaluateVector4(fp, ti, anim.Frames > 1);
                                if (v.X > 0.01f && v.Y > 0.01f && v.Z > 0.01f)
                                {
                                    bone.AnimScale = new SharpDX.Vector3(v.X, v.Y, v.Z);
                                }
                                break;
                            }
                        }
                    }
                    catch
                    {
                        // Ignore malformed individual track sequence while evaluating remaining bones.
                    }
                }

                var framePositions = new NumericsVector3[bones.Length];
                for (var bi = 0; bi < bones.Length; bi++)
                {
                    bones[bi].UpdateAnimTransform();
                    var p = bones[bi].AnimTransform.TranslationVector;
                    framePositions[bi] = new NumericsVector3(p.X, p.Z, -p.Y);
                }
                frames[s] = framePositions;
            }

            // Ground frame 0 on Y = 0 so every animation (standing or seated) frames nicely on the grid.
            if (frames.Length > 0 && frames[0].Length > 0)
            {
                var minAnimY = frames[0].Min(p => p.Y);
                var groundShift = float.IsFinite(minAnimY) ? -minAnimY : yShift;
                for (var s = 0; s < frames.Length; s++)
                {
                    for (var bi = 0; bi < frames[s].Length; bi++)
                    {
                        var v = frames[s][bi];
                        frames[s][bi] = new NumericsVector3(v.X, v.Y + groundShift, v.Z);
                    }
                }
            }

            return NativeAnimationClip.Create(desc.Name, (sampleCount - 1) / duration, duration, nativeBones, frames);
        }

        public static NativeModelScene BuildSceneFromClipPose(NativeAnimationClip clip)
        {
            var scene = new NativeModelScene();
            if (clip == null || clip.Bones.Count == 0 || clip.Frames == null || clip.Frames.Length == 0) return scene;

            var firstFrame = clip.Frames[0];
            scene.Bones.Capacity = clip.Bones.Count;
            for (var i = 0; i < clip.Bones.Count; i++)
            {
                scene.Bones.Add(new NativeBone
                {
                    Name = clip.Bones[i].Name,
                    ParentIndex = clip.Bones[i].ParentIndex,
                    Position = i < firstFrame.Length ? firstFrame[i] : NumericsVector3.Zero
                });
            }
            return scene;
        }
    }
}
