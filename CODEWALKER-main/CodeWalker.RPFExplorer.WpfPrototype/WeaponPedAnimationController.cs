using CodeWalker.GameFiles;
using SharpDX;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>
    /// Evaluates portable GTA V weapon combat animations (.ycd) directly onto the skinned
    /// Freemode PED skeleton and attaches the active weapon (+ equipped components) onto PH_R_Hand
    /// every frame in Model Viewer.
    /// </summary>
    internal sealed class WeaponPedAnimationController
    {
        public sealed class AnimSegment
        {
            public Animation Animation { get; init; }
            public IReadOnlyList<ClipAnimationsEntry> Layers { get; init; }
            public float StartTime { get; init; }
            public float Duration { get; init; }
            public float Rate { get; init; } = 1f;

            private static float SampleTime(Animation animation, float start, float duration, float rate, float elapsed)
            {
                var animDuration = Math.Max(0.001f, animation.Duration);
                start = Math.Clamp(start, 0f, animDuration);
                var end = Math.Clamp(start + duration, start, animDuration);
                return Math.Clamp(start + elapsed * (rate > 0f ? rate : 1f), start, end);
            }

            public void Apply(Skeleton target, float elapsed, bool lockToStart)
            {
                elapsed = lockToStart ? 0f : elapsed % Math.Max(0.033f, Duration);
                if (Layers?.Count > 0)
                {
                    foreach (var layer in Layers)
                    {
                        if (layer?.Animation == null) continue;
                        EvaluateAnimationOntoSkeleton(target, layer.Animation,
                            SampleTime(layer.Animation, layer.StartTime, layer.EndTime - layer.StartTime, layer.Rate, elapsed));
                    }
                }
                else if (Animation != null)
                {
                    EvaluateAnimationOntoSkeleton(target, Animation, SampleTime(Animation, StartTime, Duration, Rate, elapsed));
                }
            }
        }

        public sealed class StanceClip
        {
            public string Key { get; init; } = string.Empty;
            public string Label { get; init; } = string.Empty;
            public float Duration { get; init; }
            public AnimSegment BaseIdleSegment { get; init; }
            public AnimSegment PrimarySegment { get; init; }
            public AnimSegment GripSegment { get; init; }
            public AnimSegment WeaponSegment { get; init; }
            public bool LockBaseAtStart { get; init; }
            public bool LockPrimaryAtStart { get; init; }
            public bool FreezeRootHorizontalXZ { get; init; }
            public bool FitSupportGrip { get; init; }
        }

        private static readonly object CacheSync = new object();
        private static readonly SemaphoreSlim ClipExtraction = new SemaphoreSlim(1);
        private static readonly Dictionary<string, Dictionary<string, AnimSegment>> LoadedAnimByFileAndClip =
            new Dictionary<string, Dictionary<string, AnimSegment>>(StringComparer.OrdinalIgnoreCase);

        private readonly NativeModelScene scene;
        private readonly Skeleton skeleton;
        private readonly Skeleton weaponSkeleton;
        private readonly Bone gunGripRBone;
        private readonly Bone gunGripLBone;
        private readonly bool isWeaponMode;
        private readonly Dictionary<string, StanceClip> stances;
        private readonly List<(int MeshIndex, NativeMesh Mesh, NumericsVector3[] OutPos, NumericsVector3[] OutNorm)> dynamicPedMeshes =
            new List<(int, NativeMesh, NumericsVector3[], NumericsVector3[])>();
        private readonly List<(int MeshIndex, Bone AnchorBone, Matrix BindInvGta)> propAttachmentMeshes =
            new List<(int, Bone, Matrix)>();
        private readonly List<(int MeshIndex, Bone Bone, Matrix InverseBind)> weaponMeshes = new();
        private readonly List<(int, NumericsMatrix4x4)> weaponMeshTransforms = new();
        private readonly Matrix weaponBindGripInverse;
        private readonly Matrix weaponBindSupportGrip;
        private readonly NumericsMatrix4x4 weaponMeshToGta;
        private readonly Bone leftArm;
        private readonly Bone leftForearm;
        private readonly Bone leftWrist;
        private readonly Bone leftHandSocket;
        private readonly int rootBoneIndex = -1;
        private readonly int rHandBoneIndex = -1;
        private readonly Matrix[] skinMatricesGta;
        private readonly NativeBone[] overlayBones;
        private readonly NumericsVector3 pedPlacementOffset;
        private readonly NumericsMatrix4x4 toPedOrigin;
        private readonly NumericsMatrix4x4 fromPedOrigin;

        private string activeStanceKey = "aim";
        private float currentTime;
        private bool isPlaying = true;
        private double lastRenderSeconds = -1d;

        // Change-of-basis converting GTA Z-up (x, y, z) <-> Renderer Y-up (x, z, -y) in row-vector form:
        // p_yup = p_gta * GtaToYUp, p_gta = p_yup * YUpToGta
        private static readonly NumericsMatrix4x4 YUpToGtaMatrix = new NumericsMatrix4x4(
            1f, 0f, 0f, 0f,
            0f, 0f, 1f, 0f,
            0f, -1f, 0f, 0f,
            0f, 0f, 0f, 1f);

        private static readonly NumericsMatrix4x4 GtaToYUpMatrix = new NumericsMatrix4x4(
            1f, 0f, 0f, 0f,
            0f, 0f, -1f, 0f,
            0f, 1f, 0f, 0f,
            0f, 0f, 0f, 1f);

        public string ActiveStanceKey => activeStanceKey;
        public bool IsPlaying => isPlaying;

        private WeaponPedAnimationController(
            NativeModelScene composedScene,
            Skeleton clonedSkeleton,
            Skeleton clonedWeaponSkeleton,
            Dictionary<string, StanceClip> stances,
            bool isWeaponMode,
            string defaultStanceKey,
            bool weaponUsesPropAxes = false)
        {
            scene = composedScene;
            skeleton = clonedSkeleton;
            weaponSkeleton = clonedWeaponSkeleton;
            this.stances = stances;
            this.isWeaponMode = isWeaponMode;
            pedPlacementOffset = composedScene.PedPlacementOffset;
            toPedOrigin = NumericsMatrix4x4.CreateTranslation(pedPlacementOffset);
            fromPedOrigin = NumericsMatrix4x4.CreateTranslation(-pedPlacementOffset);
            activeStanceKey = defaultStanceKey;
            weaponMeshToGta = weaponUsesPropAxes
                ? new NumericsMatrix4x4(0, 0, 1, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1)
                : YUpToGtaMatrix;

            if (weaponSkeleton?.Bones?.Items != null)
            {
                weaponSkeleton.ResetBoneTransforms();
                foreach (var wb in weaponSkeleton.Bones.Items) wb.UpdateAnimTransform();
                gunGripRBone = FindWeaponBone(weaponSkeleton, 18308u, "Gun_GripR", "WAPGripR");
                gunGripLBone = FindWeaponBone(weaponSkeleton, 18302u, "Gun_GripL", "WAPGripL");
            }
            weaponBindGripInverse = gunGripRBone != null ? InvertTransform(gunGripRBone.AnimTransform) : Matrix.Identity;
            weaponBindSupportGrip = gunGripLBone != null ? ToMatrix(gunGripLBone.AnimTransform) : Matrix.Identity;

            skeleton.ResetBoneTransforms();
            var bones = skeleton.Bones.Items;
            skinMatricesGta = new Matrix[bones.Length];
            overlayBones = Array.ConvertAll(bones, bone => new NativeBone
            {
                Name = bone.Name,
                ParentIndex = (short)bone.ParentIndex,
                Tag = bone.Tag
            });
            var boneByName = new Dictionary<string, (Bone Bone, Matrix BindInvGta)>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < bones.Length; i++)
            {
                var bone = bones[i];
                if (bone == null) continue;
                bone.UpdateAnimTransform();
                var bn = bone.Name;
                if (rootBoneIndex < 0 && (bone.Tag == 0 || string.Equals(bn, "SKEL_ROOT", StringComparison.OrdinalIgnoreCase))) rootBoneIndex = i;
                if (string.Equals(bn, "PH_R_Hand", StringComparison.OrdinalIgnoreCase)) rHandBoneIndex = i;
                else if (rHandBoneIndex < 0 && string.Equals(bn, "SKEL_R_Hand", StringComparison.OrdinalIgnoreCase)) rHandBoneIndex = i;

                if (!string.IsNullOrWhiteSpace(bn) && !boneByName.ContainsKey(bn))
                {
                    var bm = ToMatrix(bone.AnimTransform);
                    Matrix.Invert(ref bm, out var bInv);
                    bInv.Column4 = Vector4.UnitW;
                    boneByName[bn] = (bone, bInv);
                }
            }

            if (gunGripLBone != null)
            {
                leftArm = FindWeaponBone(skeleton, 45509u, "SKEL_L_UpperArm");
                leftForearm = FindWeaponBone(skeleton, 61163u, "SKEL_L_Forearm");
                leftWrist = FindWeaponBone(skeleton, 18905u, "SKEL_L_Hand");
                leftHandSocket = FindWeaponBone(skeleton, 60309u, "PH_L_Hand") ?? leftWrist;
            }

            for (var i = 0; i < composedScene.Meshes.Count; i++)
            {
                var m = composedScene.Meshes[i];
                if (m.IsDynamicSkinned && m.GtaPositions != null && m.SkinBoneIndices != null && m.SkinBoneWeights != null)
                {
                    dynamicPedMeshes.Add((
                        i,
                        m,
                        null,
                        null));
                }
                else if (!isWeaponMode && !m.IsPedMesh && !string.IsNullOrWhiteSpace(m.PedPropBoneName) &&
                         boneByName.TryGetValue(m.PedPropBoneName, out var anchorInfo))
                {
                    propAttachmentMeshes.Add((i, anchorInfo.Bone, anchorInfo.BindInvGta));
                }
            }
            UpdateMountedWeaponMeshes(composedScene);
        }

        public void UpdateMountedWeaponMeshes(NativeModelScene updatedScene)
        {
            weaponMeshes.Clear();
            if (!isWeaponMode) return;
            var targetScene = updatedScene ?? scene;
            if (targetScene == null) return;
            for (var i = 0; i < targetScene.Meshes.Count; i++)
            {
                var m = targetScene.Meshes[i];
                if (m.IsPedMesh || m.IsDynamicSkinned) continue;
                var mountBone = FindMeshMountBone(m);
                var inverseBind = mountBone == null ? Matrix.Identity : ToMatrix(mountBone.BindTransformInv);
                weaponMeshes.Add((i, mountBone, inverseBind));
            }
        }

        private Bone FindMeshMountBone(NativeMesh mesh)
        {
            if (weaponSkeleton == null) return null;
            if (!string.IsNullOrEmpty(mesh.BoneName))
                return FindWeaponBone(weaponSkeleton, 0, mesh.BoneName);

            var ids = mesh.SkinIndicesAreTags ? mesh.SkinBoneTags : mesh.SkinBoneIndices;
            if (ids == null || mesh.SkinBoneWeights?.Length != ids.Length) return null;
            int boneId = -1;
            for (var i = 0; i < ids.Length; i++)
            {
                if (mesh.SkinBoneWeights[i] <= 0f) continue;
                if (boneId >= 0 && ids[i] != boneId) return null;
                boneId = ids[i];
            }
            if (boneId < 0) return null;
            if (mesh.SkinIndicesAreTags)
                return weaponSkeleton.BonesMap.TryGetValue((ushort)boneId, out var bone) ? bone : null;
            var bones = weaponSkeleton.Bones.Items;
            return boneId < bones.Length ? bones[boneId] : null;
        }

        private static Bone FindWeaponBone(Skeleton skel, uint tag, params string[] names)
        {
            if (skel?.Bones?.Items == null) return null;
            if (tag != 0u && skel.BonesMap != null && skel.BonesMap.TryGetValue((ushort)tag, out var byTag) && byTag != null)
            {
                return byTag;
            }
            foreach (var n in names)
            {
                foreach (var b in skel.Bones.Items)
                {
                    if (b != null && string.Equals(b.Name, n, StringComparison.OrdinalIgnoreCase))
                    {
                        return b;
                    }
                }
            }
            return null;
        }

        public static WeaponPedAnimationController TryCreate(
            NativeModelScene composedScene,
            NativeModelScene baseWeaponScene,
            string gender,
            string weaponName,
            CancellationToken token)
        {
            if (composedScene == null || !composedScene.HasPedMounted || !composedScene.IsWeapon) return null;
            var skel = FreemodePedService.GetPedSkeletonClone(gender, token);
            if (skel?.Bones?.Items == null || skel.Bones.Items.Length == 0) return null;

            var stances = LoadWeaponStances(weaponName, gender, ExplorerSettings.Current?.GtaPath,
                ExplorerSettings.Current?.GtaGen9 == true, token);
            if (stances.Count == 0) return null;

            var weaponSkel = baseWeaponScene?.NativeSkeletonTemplate?.Clone()
                ?? composedScene.NativeSkeletonTemplate?.Clone();

            var defaultStance = stances.ContainsKey("aim") ? "aim" : stances.Keys.First();
            return new WeaponPedAnimationController(composedScene, skel, weaponSkel, stances,
                isWeaponMode: true, defaultStanceKey: defaultStance,
                weaponUsesPropAxes: baseWeaponScene?.IsPropOrientationCorrected == true);
        }

        public static WeaponPedAnimationController TryCreateForPed(
            NativeModelScene composedScene,
            string gender)
        {
            if (composedScene == null || !composedScene.HasPedMounted || composedScene.IsWeapon) return null;
            var skel = FreemodePedService.GetPedSkeletonClone(gender);
            if (skel?.Bones?.Items == null || skel.Bones.Items.Length == 0) return null;

            var stances = LoadPedStances(gender);
            if (stances.Count == 0) return null;

            return new WeaponPedAnimationController(composedScene, skel, null, stances, isWeaponMode: false, defaultStanceKey: "ped_idle");
        }

        internal static WeaponPedAnimationController CreateForYcd(NativeModelScene scene, Skeleton skeleton)
            => new WeaponPedAnimationController(scene, skeleton, null, new Dictionary<string, StanceClip>(),
                isWeaponMode: false, defaultStanceKey: string.Empty);

        internal static StanceClip CreateYcdStance(YcdPreviewEngine.ClipDescriptor clip)
        {
            return new StanceClip
            {
                Duration = clip.Duration,
                PrimarySegment = new AnimSegment
                {
                    Animation = clip.PrimaryAnimation,
                    Layers = clip.AnimationLayers,
                    StartTime = clip.StartTime,
                    Duration = clip.Duration,
                    Rate = clip.Rate
                }
            };
        }

        internal void ApplyYcdPose(NativeModelRenderer renderer, StanceClip clip, float elapsed)
        {
            var time = elapsed % Math.Max(0.033f, clip.Duration);
            ApplyPoseAtTime(renderer, clip, time, time);
        }

        public bool HasStance(string key) => !string.IsNullOrWhiteSpace(key) && stances.ContainsKey(key);
        public string GetStanceLabel(string key) => stances.TryGetValue(key, out var stance) ? stance.Label : null;

        public void SetStance(string key)
        {
            if (string.IsNullOrWhiteSpace(key) || !stances.ContainsKey(key)) return;
            activeStanceKey = key;
            currentTime = 0f;
            isPlaying = true;
        }

        public void SetPlaying(bool playing)
        {
            isPlaying = playing;
            if (playing) lastRenderSeconds = -1d;
        }

        internal IEnumerable<StanceClip> Stances => stances.Values;

        internal void Seek(NativeModelRenderer renderer, float seconds)
        {
            currentTime = Math.Max(0f, seconds);
            StepAndApply(renderer, 0, forceApply: true);
        }

        public void SetTimeForTest(float timeSeconds)
        {
            currentTime = Math.Max(0f, timeSeconds);
        }

        public void StepAndApply(NativeModelRenderer renderer, double totalRenderSeconds, bool forceApply = false)
        {
            if (renderer == null) return;

            if (isPlaying && !forceApply)
            {
                if (lastRenderSeconds >= 0d)
                {
                    var dt = (float)Math.Clamp(totalRenderSeconds - lastRenderSeconds, 0d, 0.05d);
                    currentTime += dt;
                }
                lastRenderSeconds = totalRenderSeconds;
            }
            else
            {
                lastRenderSeconds = totalRenderSeconds;
            }

            if (!stances.TryGetValue(activeStanceKey, out var stance))
            {
                stance = stances.Values.FirstOrDefault();
                if (stance == null) return;
            }

            var rawElapsed = Math.Max(0f, currentTime);
            var dur = Math.Max(0.1f, stance.Duration);
            var t = rawElapsed % dur;
            if (t < 0f) t = 0f;

            ApplyPoseAtTime(renderer, stance, t, rawElapsed);
        }

        private void ApplyPoseAtTime(NativeModelRenderer renderer, StanceClip stance, float t, float rawElapsed)
        {
            var bones = skeleton.Bones.Items;
            foreach (var b in bones) b.ResetAnimTransform();

            // Apply lower/full-body base stance first, then overlay upper-body weapon action
            if (stance.BaseIdleSegment != null && !ReferenceEquals(stance.BaseIdleSegment, stance.PrimarySegment))
            {
                stance.BaseIdleSegment.Apply(skeleton, rawElapsed, stance.LockBaseAtStart);
            }
            stance.PrimarySegment.Apply(skeleton, t, stance.LockPrimaryAtStart);
            stance.GripSegment?.Apply(skeleton, t, lockToStart: true);
            if (stance.FreezeRootHorizontalXZ && rootBoneIndex >= 0 && rootBoneIndex < bones.Length)
            {
                var rootBone = bones[rootBoneIndex];
                rootBone.AnimTranslation = new Vector3(0f, 0f, rootBone.AnimTranslation.Z);
            }

            SyncHelperRollBones(skeleton);

            foreach (var bone in bones) bone.UpdateAnimTransform();
            var weaponGripInverse = weaponBindGripInverse;
            if (stance.WeaponSegment != null && weaponSkeleton != null)
            {
                foreach (var bone in weaponSkeleton.Bones.Items) bone.ResetAnimTransform();
                stance.WeaponSegment.Apply(weaponSkeleton, t, lockToStart: false);
                foreach (var bone in weaponSkeleton.Bones.Items) bone.UpdateAnimTransform();
                if (gunGripRBone != null) weaponGripInverse = InvertTransform(gunGripRBone.AnimTransform);
            }
            if (gunGripLBone != null && rHandBoneIndex >= 0 && stance.FitSupportGrip)
            {
                var supportGrip = stance.WeaponSegment != null ? ToMatrix(gunGripLBone.AnimTransform) : weaponBindSupportGrip;
                var grip = supportGrip * weaponGripInverse * ToMatrix(bones[rHandBoneIndex].AnimTransform);
                FitSupportHand(grip.TranslationVector);
            }

            for (var i = 0; i < bones.Length; i++)
            {
                var bone = bones[i];
                bone.UpdateSkinTransform();
                var sm = bone.SkinTransform;
                sm.Column4 = Vector4.UnitW;
                skinMatricesGta[i] = sm;
            }

            if (renderer.IsSkeletonVisible)
            {
                for (var index = 0; index < bones.Length; index++)
                {
                    var position = bones[index].AnimTransform.TranslationVector;
                    overlayBones[index].Position = new NumericsVector3(position.X, position.Z, -position.Y) + pedPlacementOffset;
                }
                renderer.SetDynamicBones(overlayBones);
            }

            // Upload the pose once for all PED meshes. Keep CPU skinning for unsupported palettes.
            var gpuSkinning = dynamicPedMeshes.Count != 0 && renderer.SetPedSkinPalette(skinMatricesGta, pedPlacementOffset);
            for (var mi = 0; mi < dynamicPedMeshes.Count; mi++)
            {
                var (meshIndex, mesh, outPos, outNorm) = dynamicPedMeshes[mi];
                if (gpuSkinning && renderer.SetGpuSkinnedMesh(meshIndex, mesh, skinMatricesGta.Length)) continue;
                var srcPos = mesh.GtaPositions;
                var srcNorm = mesh.GtaNormals;
                var indices = mesh.SkinBoneIndices;
                var weights = mesh.SkinBoneWeights;
                var vCount = srcPos.Length;
                if (outPos == null)
                {
                    outPos = new NumericsVector3[vCount];
                    outNorm = new NumericsVector3[vCount];
                    dynamicPedMeshes[mi] = (meshIndex, mesh, outPos, outNorm);
                }

                for (var v = 0; v < vCount; v++)
                {
                    var off = v * 4;
                    var p = srcPos[v];
                    var n = (srcNorm != null && v < srcNorm.Length) ? srcNorm[v] : NumericsVector3.UnitZ;

                    float px = 0f, py = 0f, pz = 0f;
                    float nx = 0f, ny = 0f, nz = 0f;

                    for (var k = 0; k < 4; k++)
                    {
                        var w = weights[off + k];
                        if (w <= 0.0001f) continue;
                        var bIdx = indices[off + k];
                        if ((uint)bIdx >= (uint)skinMatricesGta.Length) bIdx = 0;
                        var m = skinMatricesGta[bIdx];

                        px += (p.X * m.M11 + p.Y * m.M21 + p.Z * m.M31 + m.M41) * w;
                        py += (p.X * m.M12 + p.Y * m.M22 + p.Z * m.M32 + m.M42) * w;
                        pz += (p.X * m.M13 + p.Y * m.M23 + p.Z * m.M33 + m.M43) * w;

                        nx += (n.X * m.M11 + n.Y * m.M21 + n.Z * m.M31) * w;
                        ny += (n.X * m.M12 + n.Y * m.M22 + n.Z * m.M32) * w;
                        nz += (n.X * m.M13 + n.Y * m.M23 + n.Z * m.M33) * w;
                    }

                    outPos[v] = new NumericsVector3(px, pz, -py) + pedPlacementOffset;

                    var nYUp = new NumericsVector3(nx, nz, -ny);
                    var lenSq = nYUp.LengthSquared();
                    outNorm[v] = lenSq > 1e-6f ? NumericsVector3.Normalize(nYUp) : NumericsVector3.UnitY;
                }

                renderer.UpdateMeshVertices(meshIndex, outPos, outNorm);
            }

            // 2. Transform weapon + equipped attachments onto animated PH_R_Hand
            if (rHandBoneIndex >= 0 && weaponMeshes.Count > 0)
            {
                var handGta = ToMatrix(bones[rHandBoneIndex].AnimTransform);
                var weaponGta = weaponGripInverse * handGta;
                var weaponYUp = weaponMeshToGta * ToNumericsMatrix(weaponGta) * GtaToYUpMatrix * toPedOrigin;
                weaponMeshTransforms.Clear();
                foreach (var (meshIndex, bone, inverseBind) in weaponMeshes)
                {
                    var transform = weaponYUp;
                    if (bone != null && stance.WeaponSegment != null)
                    {
                        var animatedBoneGta = inverseBind * ToMatrix(bone.AnimTransform) * weaponGta;
                        transform = weaponMeshToGta * ToNumericsMatrix(animatedBoneGta) * GtaToYUpMatrix * toPedOrigin;
                    }
                    weaponMeshTransforms.Add((meshIndex, transform));
                }
                renderer.SetMultipleMeshTransforms(weaponMeshTransforms);
            }
            else if (!isWeaponMode && propAttachmentMeshes.Count > 0)
            {
                var updates = new List<(int, NumericsMatrix4x4)>(propAttachmentMeshes.Count);
                for (var i = 0; i < propAttachmentMeshes.Count; i++)
                {
                    var (meshIdx, anchorBone, bindInvGta) = propAttachmentMeshes[i];
                    var animGta = ToMatrix(anchorBone.AnimTransform);
                    var deltaGta = bindInvGta * animGta;
                    var propYUp = fromPedOrigin * YUpToGtaMatrix * ToNumericsMatrix(deltaGta) * GtaToYUpMatrix * toPedOrigin;
                    updates.Add((meshIdx, propYUp));
                }
                renderer.SetMultipleMeshTransforms(updates);
            }
        }

        private void FitSupportHand(Vector3 gripTarget)
        {
            if (leftWrist == null || leftForearm == null || leftArm == null || leftHandSocket == null) return;
            var socketDelta = gripTarget - leftHandSocket.AnimTransform.TranslationVector;
            if (socketDelta.LengthSquared() < 0.000001f || socketDelta.LengthSquared() > 0.1225f) return;

            var shoulder = leftArm.AnimTransform.TranslationVector;
            var elbow = leftForearm.AnimTransform.TranslationVector;
            var wrist = leftWrist.AnimTransform.TranslationVector;
            var wristTransform = ToMatrix(leftWrist.AnimTransform);
            var upperLength = Vector3.Distance(shoulder, elbow);
            var lowerLength = Vector3.Distance(elbow, wrist);
            var reach = wrist + socketDelta - shoulder;
            if (upperLength < 0.001f || lowerLength < 0.001f || reach.LengthSquared() < 0.000001f) return;

            var direction = Vector3.Normalize(reach);
            var elbowDirection = elbow - shoulder;
            var bend = elbowDirection - direction * Vector3.Dot(elbowDirection, direction);
            if (bend.LengthSquared() < 0.000001f) return;

            var distance = Math.Clamp(reach.Length(), Math.Abs(upperLength - lowerLength) + 0.0001f, upperLength + lowerLength - 0.0001f);
            var along = (upperLength * upperLength - lowerLength * lowerLength + distance * distance) / (2f * distance);
            var height = MathF.Sqrt(Math.Max(0f, upperLength * upperLength - along * along));
            var newElbow = shoulder + direction * along + Vector3.Normalize(bend) * height;
            var newWrist = shoulder + direction * distance;

            RotateBoneToward(leftArm, elbow - shoulder, newElbow - shoulder);
            leftArm.UpdateAnimTransform();
            leftForearm.UpdateAnimTransform();
            leftWrist.UpdateAnimTransform();
            var actualElbow = leftForearm.AnimTransform.TranslationVector;
            RotateBoneToward(leftForearm, leftWrist.AnimTransform.TranslationVector - actualElbow, newWrist - actualElbow);
            leftForearm.UpdateAnimTransform();
            var wristLocal = wristTransform * InvertTransform(leftForearm.AnimTransform);
            leftWrist.AnimRotation = Quaternion.RotationMatrix(wristLocal);
            foreach (var bone in skeleton.Bones.Items) bone.UpdateAnimTransform();
        }

        private static void RotateBoneToward(Bone bone, Vector3 fromWorld, Vector3 toWorld)
        {
            var parentInverse = bone.Parent == null ? Matrix.Identity : InvertTransform(bone.Parent.AnimTransform);
            var from = Vector3.Normalize(Vector3.TransformNormal(fromWorld, parentInverse));
            var to = Vector3.Normalize(Vector3.TransformNormal(toWorld, parentInverse));
            var axis = Vector3.Cross(from, to);
            var sine = axis.Length();
            if (sine < 0.00001f) return;
            var delta = Matrix.RotationAxis(axis / sine, MathF.Atan2(sine, Vector3.Dot(from, to)));
            bone.AnimRotation = Quaternion.RotationMatrix(Matrix.RotationQuaternion(bone.AnimRotation) * delta);
        }

        private static void EvaluateAnimationOntoSkeleton(Skeleton skel, Animation anim, float timeSeconds)
        {
            if (skel?.BonesMap == null || anim == null || anim.SequenceFrameLimit == 0 || anim.BoneIds?.data_items == null) return;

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
                            bone.AnimTranslation = new Vector3(v.X, v.Y, v.Z);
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
                                bone.AnimScale = new Vector3(v.X, v.Y, v.Z);
                            }
                            break;
                        }
                    }
                }
                catch
                {
                }
            }
        }

        private static Dictionary<string, StanceClip> LoadWeaponStances(
            string weaponName, string gender, string gtaPath, bool isGen9, CancellationToken token)
        {
            var result = new Dictionary<string, StanceClip>(StringComparer.OrdinalIgnoreCase);
            var stem = Path.GetFileNameWithoutExtension(weaponName ?? string.Empty).ToLowerInvariant();
            var archetype = WeaponAttachmentService.DetectArchetype(stem);
            var oneHand = archetype is WeaponArchetypeKind.Pistol or WeaponArchetypeKind.MeleeOneHand or
                WeaponArchetypeKind.Throwable or WeaponArchetypeKind.Utility ||
                stem.StartsWith("w_sb_microsmg", StringComparison.Ordinal) ||
                stem.StartsWith("w_sb_minismg", StringComparison.Ordinal);
            bool Is(string prefix) => stem.StartsWith(prefix, StringComparison.Ordinal);

            AnimSegment Weapon(string file, params string[] names)
            {
                if (string.IsNullOrEmpty(file)) return null;
                var clips = GetYcdClipMap("WeaponAnims", file + ".ycd", gtaPath, isGen9, token);
                foreach (var name in names)
                {
                    if (clips.TryGetValue(name, out var clip)) return clip;
                }
                return null;
            }

            var relaxed = TryLoadSegment("PedAnims", gender == "female" ? "move_f@multiplayer.ycd" : "move_p_m_zero.ycd", "idle")
                ?? TryLoadSegment("PedAnims", "move_m@generic_idles@std.ycd", "idle");

            if (archetype is WeaponArchetypeKind.MeleeOneHand or WeaponArchetypeKind.MeleeTwoHand)
            {
                var clipSet = oneHand ? "weapons@melee_1h" : "weapons@melee_2h";
                var grip = Is("w_me_gclub") ? "weapons@melee_2h@golfclub" :
                    Is("w_me_poolcue") ? "mpbiker/anim@weapons@melee_2h@pool_cue" : clipSet;
                var blade = Is("w_me_knife") || Is("w_me_dagger") || Is("w_me_switchblade");
                var attacks = blade ? "melee@knife@streamed_core" :
                    oneHand ? "melee@small_wpn@streamed_core" : "melee@large_wpn@streamed_core";
                var special = Is("w_me_switchblade") ? "mpapartment/anim@weapons@switchblade@melee_1h" :
                    Is("w_me_knuckle") ? "mpluxe2/anim@weapons@knuckle@" :
                    Is("w_me_flashlight") ? "mphalloween/anim@weapons@flashlight@" : null;
                var idle = Weapon(special, "idle") ?? Weapon(clipSet, "idle");
                var run = Weapon(special, "run") ?? Weapon(clipSet, "run");
                var attack = Weapon(attacks, blade ? "knife_short_range_0" :
                    oneHand ? "small_melee_wpn_short_range_0" : "short_0_attack");
                var fullBodyRun = TryLoadSegment("PedAnims", "move_p_m_zero.ycd", "run");
                var baseIdle = oneHand ? relaxed : Weapon("move_action@generic@2h_melee_weapon@idles@low_energy@a", "idle") ?? relaxed;
                RegisterStance(result, "idle", "Стойка", baseIdle, idle ?? baseIdle, null,
                    false, false, true, Weapon(grip, "grip_idle") ?? Weapon(clipSet, "grip_idle"));
                RegisterStance(result, "fire", "Взмах", baseIdle, attack, null, true, false, true);
                RegisterStance(result, "run", "Бег с оружием", fullBodyRun ?? relaxed, run, null,
                    false, false, true, Weapon(grip, "grip_run") ?? Weapon(clipSet, "grip_run"));
                return result;
            }

            if (archetype == WeaponArchetypeKind.Throwable)
            {
                const string projectile = "weapons@projectile@";
                var file = Is("w_ex_molotov") ? "weapons@projectile@molotov" :
                    Is("w_ex_pe") ? "weapons@projectile@sticky_bomb" :
                    Is("w_ex_pipebomb") ? "mpbiker/anim@weapons@projectile@pipe_bomb" : projectile;
                var idle = Weapon(file, "idle") ?? Weapon(projectile, "idle") ?? relaxed;
                var run = Weapon(file, "run") ?? Weapon(projectile, "run");
                var throwClip = Weapon(projectile, "throw_m_fb_stand", "throw_h_fb_stand");
                RegisterStance(result, "idle", "Стойка", relaxed, idle, null, false, false, true, Weapon(file, "grip_idle"));
                RegisterStance(result, "fire", "Бросок", idle, throwClip, null, true, false, true);
                RegisterStance(result, "run", "Бег с оружием", TryLoadSegment("PedAnims", "move_p_m_zero.ycd", "run"),
                    run, null, false, false, true, Weapon(file, "grip_run"));
                return result;
            }

            var extinguisher = Is("w_am_fire_exting");
            var fuelCan = Is("w_am_jerrycan");
            if (archetype == WeaponArchetypeKind.Utility && !extinguisher && !fuelCan)
            {
                RegisterStance(result, "idle", "Стойка", relaxed, relaxed, null, false, false, true);
                return result;
            }

            const string pistol = "weapons@pistol@";
            const string rifle = "weapons@rifle@lo@";
            const string smg = "weapons@submg@";
            (string, string, string) Dlc(string pack, string clip, string fallbackFile) =>
                (pack + "/anim@weapons@" + clip, fallbackFile, pack + "/anim@weapons@" + clip + "_str");
            var (fileName, fallback, streamed) = archetype switch
            {
                WeaponArchetypeKind.Pistol when Is("w_pi_revolvermk") => Dlc("mpchristmas2017", "pistol@revolver_mk2", pistol),
                WeaponArchetypeKind.Pistol when Is("w_pi_revolver") => Dlc("mpapartment", "pistol@revolver", pistol),
                WeaponArchetypeKind.Pistol when Is("w_pi_ceramic") => Dlc("mpheist3", "pistol@ceramic_pistol", pistol),
                WeaponArchetypeKind.Pistol when Is("w_pi_flaregun") => Dlc("mpheist", "pistol@flare", pistol),
                WeaponArchetypeKind.Pistol when Is("w_pi_singleshoth4") => ("mpheist4/anim@weapons@pistol@gadget_pistol@", pistol, null),
                WeaponArchetypeKind.Pistol when Is("w_pi_singleshot") => Dlc("mpluxe2", "pistol@singleshot", pistol),
                WeaponArchetypeKind.Pistol when Is("w_pi_raygun") => ("mpchristmas2018/anim@weapons@pistol@space_pistol", pistol, null),
                WeaponArchetypeKind.Pistol when Is("w_pi_stungun") => (pistol, pistol, null),
                WeaponArchetypeKind.Pistol when Is("w_pi_pistolsmg") => (pistol, pistol, "mp2023_01/anim@weapons@pistol@tec_pistol_str"),
                WeaponArchetypeKind.Pistol when Is("w_pi_appistol") => ("weapons@pistol@ap_pistol", "weapons@pistol@", "weapons@pistol@ap_pistol_str"),
                WeaponArchetypeKind.Pistol when Is("w_pi_combatpistol") => ("weapons@pistol@combat_pistol", "weapons@pistol@", "weapons@pistol@combat_pistol_str"),
                WeaponArchetypeKind.Pistol when Is("w_pi_pistol50") => ("weapons@pistol@pistol_50", "weapons@pistol@", "weapons@pistol@pistol_50_str"),
                WeaponArchetypeKind.Pistol => ("weapons@pistol@", "weapons@pistol@", "weapons@pistol@pistol_str"),
                WeaponArchetypeKind.Smg when Is("w_sb_microsmg") => ("weapons@submg@micro_smg", "weapons@submg@", "weapons@submg@micro_smg_str"),
                WeaponArchetypeKind.Smg when Is("w_sb_assaultsmg") => ("weapons@submg@assault_smg", "weapons@submg@", "weapons@submg@assault_smg_str"),
                WeaponArchetypeKind.Smg when Is("w_sb_minismg") => Dlc("mpbiker", "pistol@minismg", smg),
                WeaponArchetypeKind.Smg when Is("w_sb_pdw") => ("mpluxe/anim@weapons@rifle@lo@pdw", smg, "patchday10ng/anim@weapons@rifle@lo@pdw_str"),
                WeaponArchetypeKind.Smg when Is("w_sb_gusenberg") => ("weapons@machinegun@", null, "mppatchesng/anim@weapons@machinegun@gusenberg_str"),
                WeaponArchetypeKind.Smg => ("weapons@submg@", "weapons@submg@", "weapons@submg@assault_smg_str"),
                WeaponArchetypeKind.Shotgun when Is("w_sg_sawnoff") => ("weapons@rifle@lo@sawnoff", "weapons@rifle@lo@", "weapons@rifle@lo@sawnoff_str"),
                WeaponArchetypeKind.Shotgun when Is("w_sg_bullpup") => ("weapons@rifle@lo@shotgun_bullpup", "weapons@rifle@lo@", "weapons@rifle@lo@shotgun_bullpup_str"),
                WeaponArchetypeKind.Shotgun when Is("w_sg_doublebarrel") => Dlc("mplowrider2", "rifle@lo@dbshot", rifle),
                WeaponArchetypeKind.Shotgun when Is("w_sg_sweeper") => Dlc("mpbiker", "rifle@lo@sweeper", rifle),
                WeaponArchetypeKind.Shotgun when Is("w_sg_pumpshotgunh4") => ("mpheist4/anim@weapons@rifle@lo@combat_shotgun@", rifle, null),
                WeaponArchetypeKind.Shotgun when Is("w_sg_pumpshotgunmk2") => ("weapons@rifle@lo@pump", rifle, "mpchristmas2017/anim@weapons@rifle@lo@pump_mk2_str"),
                WeaponArchetypeKind.Shotgun => ("weapons@rifle@lo@pump", "weapons@rifle@lo@", "weapons@rifle@lo@pump_str"),
                WeaponArchetypeKind.Sniper when Is("w_sr_heavysniper") => ("weapons@rifle@lo@sniper_heavy", "weapons@rifle@hi@", "weapons@rifle@lo@sniper_heavy_str"),
                WeaponArchetypeKind.Sniper => ("weapons@rifle@hi@sniper_rifle", "weapons@rifle@hi@", "weapons@rifle@hi@sniper_rifle_str"),
                WeaponArchetypeKind.Mg when Is("w_mg_sminigun") => ("mpchristmas2018/anim@weapons@heavy@space_cannon", "weapons@heavy@minigun", null),
                WeaponArchetypeKind.Mg when Is("w_mg_minigun") => ("weapons@heavy@minigun", null, null),
                WeaponArchetypeKind.Mg when Is("w_mg_combatmg") => ("weapons@machinegun@combat_mg", "weapons@machinegun@", "weapons@machinegun@combat_mg_str"),
                WeaponArchetypeKind.Mg => ("weapons@machinegun@mg", "weapons@machinegun@", "weapons@machinegun@mg_str"),
                WeaponArchetypeKind.Launcher when Is("w_lr_compactgl") || Is("w_lr_compactsl") => Dlc("mpbiker", "heavy@compactgl", "weapons@heavy@grenade_launcher"),
                WeaponArchetypeKind.Launcher when Is("w_lr_grenadelauncher") => ("weapons@heavy@grenade_launcher", null, "weapons@heavy@grenade_launcher_str"),
                WeaponArchetypeKind.Launcher => ("weapons@heavy@rpg", null, "weapons@heavy@rpg_str"),
                WeaponArchetypeKind.Utility when extinguisher => ("weapons@misc@fire_ext", null, null),
                WeaponArchetypeKind.Utility => ("weapons@misc@jerrycan@", null, null),
                _ when Is("w_ar_railgun") => ("weapons@rifle@lo@rail_gun", "weapons@rifle@lo@", "weapons@rifle@lo@rail_gun_str"),
                _ when Is("w_ar_advancedrifle") => ("weapons@submg@advanced_rifle", "weapons@rifle@lo@", "weapons@submg@advanced_rifle_str"),
                _ when Is("w_ar_assaultrifle") => ("weapons@rifle@hi@assault_rifle", "weapons@rifle@hi@", "weapons@rifle@hi@assault_rifle_str"),
                _ when Is("w_ar_musket") => Dlc("patchday4ng", "musket@musket", "weapons@rifle@hi@"),
                _ when Is("w_ar_bullpup") => Dlc("mppatchesng", "submg@bullpup_rifle", rifle),
                _ when Is("w_ar_specialcarbine") => Dlc("mppatchesng", "rifle@lo@spcarbine", rifle),
                _ when Is("w_ar_militaryrifle") || Is("w_ar_bullpuprifleh4") =>
                    ("mpheist4/anim@weapons@submg@military_rifle@", rifle, "mpheist4/anim@weapons@submg@military_rifle_str@"),
                _ => ("weapons@rifle@lo@", "weapons@rifle@lo@", "weapons@rifle@lo@carbine_str")
            };

            AnimSegment Action(params string[] names) =>
                Weapon(fileName, names) ?? (fileName == fallback ? null : Weapon(fallback, names));
            var arms = oneHand ? "1h" : "2h";
            var idleBase = Weapon("move_action@p_m_zero@armed@" + arms + "@idle@low_energy@a", "idle") ?? relaxed;
            var idleClip = Action("idle") ?? (archetype == WeaponArchetypeKind.Utility ? relaxed : idleBase);
            var aim = Action("aim_med_loop", "aim_med_static");
            var shoot = Action("fire_med", "fire");
            var reload = Weapon(streamed, "reload_aim", "reload");
            var runClip = fuelCan ? Weapon("move_weapon@jerrycan@generic", "run") : Action("run");
            var runBase = Weapon("move_action@p_m_zero@armed@core", "run");
            if (archetype is WeaponArchetypeKind.Rifle or WeaponArchetypeKind.Pistol or WeaponArchetypeKind.Shotgun or WeaponArchetypeKind.Sniper)
            {
                runClip ??= Weapon(oneHand ? "move_weapon@pistol@generic" : "move_weapon@rifle@generic", "run");
            }

            RegisterStance(result, "idle", "Стойка", idleBase, idleClip, Weapon(fileName, "w_idle"),
                false, false, true, Weapon(fileName, "grip_idle"));
            RegisterStance(result, "aim", "Целиться", idleBase, aim, Weapon(fileName, "w_aim", "w_grip_med"),
                true, true, true, Weapon(fileName, "grip_med", "grip"), fitSupportGrip: true);
            RegisterStance(result, "fire", fuelCan ? "Лить" : extinguisher ? "Распылить" : "Стрельба",
                idleBase, shoot, Weapon(fileName, "w_fire"), true, false, true, fitSupportGrip: !fuelCan);
            RegisterStance(result, "reload", "Перезарядка", idleBase, reload,
                Weapon(streamed, "w_reload_aim", "w_reload_aim_l", "w_reload"), true, false, true);
            RegisterStance(result, "run", "Бег с оружием", runBase, runClip, null, false, false, true,
                Weapon(fileName, "grip_run"));
            return result;
        }

        private static void SyncHelperRollBones(Skeleton skel)
        {
            var map = skel?.BonesMap;
            if (map == null) return;

            // Mirror CodeWalker Renderable.cs roll-bone inheritance: thigh roll bones are parented
            // to SKEL_Pelvis instead of SKEL_L/R_Thigh, so copy thigh swing directly and bend knee helpers halfway.
            if (map.TryGetValue(23639, out var lThighRoll) && map.TryGetValue(58271, out var lThigh) && lThighRoll != null && lThigh != null)
            {
                lThighRoll.AnimRotation = lThigh.AnimRotation;
            }
            if (map.TryGetValue(6442, out var rThighRoll) && map.TryGetValue(51826, out var rThigh) && rThighRoll != null && rThigh != null)
            {
                rThighRoll.AnimRotation = rThigh.AnimRotation;
            }
            if (map.TryGetValue(46078, out var lKnee) && map.TryGetValue(63931, out var lCalf) && lKnee != null && lCalf != null)
            {
                var q = Quaternion.Slerp(lKnee.Rotation, lCalf.AnimRotation, 0.5f);
                if (q.LengthSquared() > 1e-6f) { q.Normalize(); lKnee.AnimRotation = q; }
            }
            if (map.TryGetValue(16335, out var rKnee) && map.TryGetValue(36864, out var rCalf) && rKnee != null && rCalf != null)
            {
                var q = Quaternion.Slerp(rKnee.Rotation, rCalf.AnimRotation, 0.5f);
                if (q.LengthSquared() > 1e-6f) { q.Normalize(); rKnee.AnimRotation = q; }
            }
        }

        private static Dictionary<string, StanceClip> LoadPedStances(string gender)
        {
            var result = new Dictionary<string, StanceClip>(StringComparer.OrdinalIgnoreCase);
            var isFemale = string.Equals(gender, "female", StringComparison.OrdinalIgnoreCase);

            var idle = isFemale
                ? (TryLoadSegment("PedAnims", "move_f@multiplayer.ycd", "idle")
                    ?? TryLoadSegment("PedAnims", "move_f@generic_idles@std.ycd", "idle_a")
                    ?? TryLoadSegment("PedAnims", "move_m@generic_idles@std.ycd", "idle_a"))
                : (TryLoadSegment("PedAnims", "move_p_m_zero.ycd", "idle")
                    ?? TryLoadSegment("PedAnims", "move_m@generic_idles@std.ycd", "idle_a"));

            var walk = isFemale
                ? (TryLoadSegment("PedAnims", "move_f@multiplayer.ycd", "walk")
                    ?? TryLoadSegment("PedAnims", "move_f@generic.ycd", "walk")
                    ?? TryLoadSegment("PedAnims", "move_m@generic_variations@walk.ycd", "walk_a"))
                : (TryLoadSegment("PedAnims", "move_p_m_zero.ycd", "walk")
                    ?? TryLoadSegment("PedAnims", "move_m@generic_variations@walk.ycd", "walk_a"));

            var crouch = TryLoadSegment("PedAnims", "move_stealth@p_m_zero@unarmed@idle@a.ycd", "idle")
                ?? TryLoadSegment("PedAnims", "move_stealth@p_m_one@unarmed@idle@a.ycd", "idle");
            var dance = TryLoadSegment("PedAnims", "misschinese1crazydance.ycd", "crazy_dance_1")
                ?? TryLoadSegment("PedAnims", "misschinese1crazydance.ycd", "crazy_dance_base");
            var smoke = isFemale
                ? (TryLoadSegment("PedAnims", "amb@world_human_smoking@female@idle_a.ycd", "idle_c")
                    ?? TryLoadSegment("PedAnims", "amb@world_human_smoking@female@idle_a.ycd", "idle_a")
                    ?? TryLoadSegment("PedAnims", "amb@world_human_smoking@female@base.ycd", "base")
                    ?? TryLoadSegment("PedAnims", "amb@world_human_smoking@male@male_a@idle_a.ycd", "idle_c"))
                : (TryLoadSegment("PedAnims", "amb@world_human_smoking@male@male_a@idle_a.ycd", "idle_c")
                    ?? TryLoadSegment("PedAnims", "amb@world_human_smoking@male@male_a@base.ycd", "base"));

            RegisterStance(result, "ped_idle", "Стойка", idle, idle, null, false, false, true);
            RegisterStance(result, "ped_walk", "Ходьба", walk, walk, null, false, false, true);
            RegisterStance(result, "ped_crouch", "Присяд", crouch, crouch, null, false, false, true);
            RegisterStance(result, "ped_dance", "Танец", dance, dance, null, false, false, true);
            RegisterStance(result, "ped_smoke", "Курить", smoke, smoke, null, false, false, true);
            return result;
        }

        private static void RegisterStance(
            Dictionary<string, StanceClip> target,
            string key,
            string label,
            AnimSegment baseIdle,
            AnimSegment primary,
            AnimSegment weaponSeg,
            bool lockBaseAtStart,
            bool lockPrimaryAtStart,
            bool freezeRootXZ,
            AnimSegment grip = null,
            bool fitSupportGrip = false)
        {
            if (primary?.Animation == null) return;
            var duration = lockPrimaryAtStart && baseIdle != null && baseIdle.Duration > 0.1f
                ? baseIdle.Duration
                : primary.Duration;
            target[key] = new StanceClip
            {
                Key = key,
                Label = label,
                Duration = Math.Clamp(duration > 0.05f ? duration : 1.5f, 0.20f, 30f),
                BaseIdleSegment = baseIdle,
                PrimarySegment = primary,
                GripSegment = grip,
                WeaponSegment = weaponSeg,
                LockBaseAtStart = lockBaseAtStart,
                LockPrimaryAtStart = lockPrimaryAtStart,
                FreezeRootHorizontalXZ = freezeRootXZ,
                FitSupportGrip = fitSupportGrip
            };
        }

        private static AnimSegment TryLoadSegment(string folderName, string ycdFileName, string exactClipName)
        {
            var settings = ExplorerSettings.Current;
            var clips = GetYcdClipMap(folderName, ycdFileName, settings?.GtaPath, settings?.GtaGen9 == true);
            return clips.TryGetValue(exactClipName, out var clip) ? clip : null;
        }

        private static Dictionary<string, AnimSegment> GetYcdClipMap(
            string folderName, string ycdFileName, string gtaPath = null, bool isGen9 = false, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            var fullPath = TryExtractGameClip(ycdFileName, gtaPath, isGen9, token);
            if (!File.Exists(fullPath))
            {
                var dir = LocateAssetsDir(folderName);
                fullPath = !string.IsNullOrEmpty(dir) ? Path.Combine(dir, ycdFileName) : null;
            }

            var dict = new Dictionary<string, AnimSegment>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(fullPath)) return dict;
            var cacheKey = fullPath;
            lock (CacheSync)
            {
                if (LoadedAnimByFileAndClip.TryGetValue(cacheKey, out var cached)) return cached;
            }

            var engine = YcdPreviewEngine.TryLoad(fullPath);
            if (engine != null)
            {
                foreach (var clip in engine.Clips)
                {
                    if (!string.IsNullOrWhiteSpace(clip.Name) && clip.PrimaryAnimation != null)
                    {
                        dict.TryAdd(clip.Name, new AnimSegment
                        {
                            Animation = clip.PrimaryAnimation,
                            Layers = clip.AnimationLayers,
                            StartTime = clip.StartTime,
                            Duration = clip.Duration,
                            Rate = clip.Rate
                        });
                    }
                }
            }

            lock (CacheSync)
            {
                LoadedAnimByFileAndClip[cacheKey] = dict;
            }
            return dict;
        }

        private static string TryExtractGameClip(string name, string gtaPath, bool isGen9, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(gtaPath)) return null;
            ClipExtraction.Wait(token);
            try
            {
                var separator = name.IndexOf('/');
                var file = separator < 0 ? name : name[(separator + 1)..];
                var relativeArchive = separator < 0 ? "x64c.rpf" :
                    Path.Combine("update", "x64", "dlcpacks", name[..separator], "dlc.rpf");
                var subgroup = separator >= 0 ? "clip_anim@.rpf" :
                    file.StartsWith("melee@", StringComparison.Ordinal) ? "clip_melee@.rpf" :
                    file.StartsWith("amb@", StringComparison.Ordinal) ? "clip_amb@.rpf" :
                    file.StartsWith("miss", StringComparison.Ordinal) ? "clip_miss.rpf" :
                    file.StartsWith("move_", StringComparison.Ordinal) ? "clip_move_.rpf" : "clip_weapons@.rpf";
                var root = Path.GetFileName(relativeArchive);
                var selector = separator < 0 ? Path.Combine(root, "anim", "ingame", subgroup, file) :
                    Path.Combine(root, "x64", "anim", "ingame", subgroup, file);
                return GamePreviewAssets.Extract(gtaPath, isGen9, relativeArchive, selector, token);
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
            finally
            {
                ClipExtraction.Release();
            }
        }

        private static Matrix ToMatrix(Matrix m) => new Matrix(
            m.M11, m.M12, m.M13, 0f,
            m.M21, m.M22, m.M23, 0f,
            m.M31, m.M32, m.M33, 0f,
            m.M41, m.M42, m.M43, 1f);

        private static Matrix InvertTransform(Matrix m)
        {
            m = ToMatrix(m);
            Matrix.Invert(ref m, out var inverse);
            return inverse == default ? Matrix.Identity : ToMatrix(inverse);
        }

        private static string LocateAssetsDir(string subfolder)
        {
            var packaged = Path.Combine(PackagedAssets.DirectoryPath, subfolder);
            if (Directory.Exists(packaged)) return packaged;
            var rel = Path.Combine("PortableAssets", subfolder);
            var asmDir = Path.GetDirectoryName(typeof(WeaponPedAnimationController).Assembly.Location);
            foreach (var root in new[] { asmDir, AppContext.BaseDirectory, Environment.CurrentDirectory })
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                var dir = new DirectoryInfo(root);
                for (var depth = 0; depth < 6 && dir != null; depth++)
                {
                    var direct = Path.Combine(dir.FullName, subfolder);
                    if (Directory.Exists(direct)) return direct;
                    var candidate = Path.Combine(dir.FullName, rel);
                    if (Directory.Exists(candidate)) return candidate;
                    var cwCandidate = Path.Combine(dir.FullName, "CODEWALKER-main", rel);
                    if (Directory.Exists(cwCandidate)) return cwCandidate;
                    dir = dir.Parent;
                }
            }
            return null;
        }

        private static NumericsMatrix4x4 ToNumericsMatrix(Matrix m) => new NumericsMatrix4x4(
            m.M11, m.M12, m.M13, m.M14,
            m.M21, m.M22, m.M23, m.M24,
            m.M31, m.M32, m.M33, m.M34,
            m.M41, m.M42, m.M43, m.M44);
    }
}
