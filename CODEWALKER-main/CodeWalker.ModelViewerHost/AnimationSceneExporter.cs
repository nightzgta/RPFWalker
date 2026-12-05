using CodeWalker.GameFiles;
using CodeWalker.ModelViewer;
using CodeWalker.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SharpDX;

namespace CodeWalker.ModelViewerHost
{
    internal static class AnimationSceneExporter
    {
        public static int Probe(ModelViewerSession session, string ycdPath, string outputPath)
        {
            var ycd = LoadYcd(ycdPath);
            var skeleton = session.EnumerateDrawables().Select(x => x?.Skeleton).FirstOrDefault(x => x?.Bones?.Items != null);
            if (skeleton == null) throw new InvalidDataException("Модель не содержит skeleton");
            var boneTags = new HashSet<ushort>(skeleton.Bones.Items.Where(x => x != null).Select(x => x.Tag));
            var builder = new StringBuilder();
            builder.AppendLine("model=" + session.FileName); builder.AppendLine("ycd=" + Path.GetFileName(ycdPath)); builder.AppendLine("bones=" + boneTags.Count);
            var compatible = 0;
            foreach (var entry in ycd.ClipMapEntries ?? new ClipMapEntry[0])
            {
                var animations = EnumerateAnimations(entry).Where(x => x != null).ToList();
                var tags = animations.SelectMany(x => x.BoneIds?.data_items ?? new AnimationBoneId[0]).Where(x => x.Track <= 2).Select(x => x.BoneId).Distinct().ToList();
                var matched = tags.Count(x => boneTags.Contains(x));
                if (matched > 0) compatible++;
                builder.Append(Escape(entry.Clip?.ShortName ?? entry.Hash.ToString())).Append('|').Append(GetDuration(entry)).Append('|').Append(tags.Count).Append('|').Append(matched).AppendLine();
            }
            File.WriteAllText(outputPath, builder.ToString(), Encoding.UTF8);
            return compatible;
        }

        public static int Export(ModelViewerSession session, string ycdPath, string clipName, string outputPath)
        {
            var ycd = LoadYcd(ycdPath); var skeleton = session.EnumerateDrawables().Select(x => x?.Skeleton).FirstOrDefault(x => x?.Bones?.Items != null);
            if (skeleton == null) throw new InvalidDataException("Модель не содержит skeleton");
            var entry = (ycd.ClipMapEntries ?? new ClipMapEntry[0]).FirstOrDefault(x => string.Equals(x.Clip?.ShortName, clipName, StringComparison.OrdinalIgnoreCase) || string.Equals(x.Hash.ToString(), clipName, StringComparison.OrdinalIgnoreCase));
            if (entry == null) throw new InvalidDataException("Clip не найден: " + clipName);
            const float fps = 30f; var duration = GetDuration(entry); var frameCount = Math.Max(2, (int)Math.Ceiling(duration * fps) + 1); var bones = skeleton.BonesSorted ?? skeleton.Bones.Items;
            using (var writer = new BinaryWriter(File.Create(outputPath), Encoding.UTF8, false))
            {
                var meshes=session.Meshes.ToList();
                writer.Write(new[] { (byte)'R', (byte)'P', (byte)'F', (byte)'A' }); writer.Write(2); writer.Write(bones.Length); writer.Write(frameCount); writer.Write(fps); writer.Write(duration); writer.Write(entry.Clip?.ShortName ?? clipName);
                foreach (var bone in bones) { writer.Write(bone.Name ?? string.Empty); writer.Write(bone.Tag); writer.Write(bone.ParentIndex); }
                writer.Write(meshes.Count);foreach(var mesh in meshes)writer.Write(mesh.Geometry?.VertexData?.VertexCount??0);
                for (var frameIndex = 0; frameIndex < frameCount; frameIndex++)
                {
                    skeleton.ResetBoneTransforms(); var time = Math.Min(duration, frameIndex / fps); ApplyClip(entry, time, skeleton);
                    foreach (var bone in bones) { bone.UpdateAnimTransform(); bone.UpdateSkinTransform(); }
                    skeleton.UpdateBoneTransforms();
                    foreach (var bone in bones) { var p = bone.AnimTransform.TranslationVector; writer.Write(p.X); writer.Write(p.Z); writer.Write(-p.Y); }
                    foreach(var mesh in meshes)WriteMeshFrame(writer,mesh,skeleton);
                }
            }
            skeleton.ResetBoneTransforms(); return frameCount;
        }

        private static void WriteMeshFrame(BinaryWriter writer,ModelViewerMeshItem item,Skeleton skeleton)
        {
            var vertices=item.Geometry?.VertexData;var count=vertices?.VertexCount??0;var palette=skeleton.BoneTransforms;Matrix modelTransform=Matrix.Identity;
            if(item.Model!=null&&item.Model.HasSkin>0&&item.Geometry?.BoneIds!=null&&palette!=null){var ids=item.Geometry.BoneIds;var mapped=new Matrix3_s[ids.Length];for(var i=0;i<ids.Length;i++)mapped[i]=ids[i]<palette.Length?palette[ids[i]]:IdentityMatrix();palette=mapped;}
            else if(item.Model!=null&&skeleton.Bones?.Items!=null&&item.Model.BoneIndex<skeleton.Bones.Items.Length)modelTransform=skeleton.Bones.Items[item.Model.BoneIndex].AnimTransform;
            for(var i=0;i<count;i++)
            {
                var p=vertices.GetVector3(i,0);if(item.Model?.HasSkin>0&&palette!=null&&(vertices.Info.Flags&6u)==6u)p=Blend(vertices,i,p,palette);else p=Vector3.TransformCoordinate(p,modelTransform);
                writer.Write(p.X);writer.Write(p.Z);writer.Write(-p.Y);
            }
        }
        private static Vector3 Blend(VertexData vertices,int vertex,Vector3 value,Matrix3_s[] palette)
        {
            var weights=vertices.GetUByte4(vertex,1);var indices=vertices.GetUByte4(vertex,2);var total=Math.Max(1f,weights.R+weights.G+weights.B+weights.A);var result=Vector3.Zero;Add(ref result,value,indices.R,weights.R/total,palette);Add(ref result,value,indices.G,weights.G/total,palette);Add(ref result,value,indices.B,weights.B/total,palette);Add(ref result,value,indices.A,weights.A/total,palette);return result;
        }
        private static void Add(ref Vector3 result,Vector3 value,int index,float weight,Matrix3_s[] palette){if(weight<=0||index<0||index>=palette.Length)return;var m=palette[index];result.X+=(value.X*m.Row1.X+value.Y*m.Row1.Y+value.Z*m.Row1.Z+m.Row1.W)*weight;result.Y+=(value.X*m.Row2.X+value.Y*m.Row2.Y+value.Z*m.Row2.Z+m.Row2.W)*weight;result.Z+=(value.X*m.Row3.X+value.Y*m.Row3.Y+value.Z*m.Row3.Z+m.Row3.W)*weight;}
        private static Matrix3_s IdentityMatrix()=>new Matrix3_s(new[]{1f,0f,0f,0f,0f,1f,0f,0f,0f,0f,1f,0f});

        private static void ApplyClip(ClipMapEntry entry, float time, Skeleton skeleton)
        {
            if (entry?.Clip is ClipAnimation single && single.Animation != null) ApplyAnimation(single.Animation, single.GetPlaybackTime(time), skeleton);
            if (entry?.Clip is ClipAnimationList list && list.Animations?.Data != null) foreach (var item in list.Animations.Data) if (item?.Animation != null) ApplyAnimation(item.Animation, item.GetPlaybackTime(time), skeleton);
        }

        private static void ApplyAnimation(Animation animation, float time, Skeleton skeleton)
        {
            var ids = animation.BoneIds?.data_items; if (ids == null || animation.Sequences?.data_items == null) return; var frame = animation.GetFramePosition(time);
            for (var i = 0; i < ids.Length; i++)
            {
                if (skeleton.BonesMap == null || !skeleton.BonesMap.TryGetValue(ids[i].BoneId, out var bone)) continue;
                if (ids[i].Track == 0) bone.AnimTranslation = animation.EvaluateVector4(frame, i, true).XYZ();
                else if (ids[i].Track == 1) bone.AnimRotation = animation.EvaluateQuaternion(frame, i, true);
                else if (ids[i].Track == 2) bone.AnimScale = animation.EvaluateVector4(frame, i, true).XYZ();
            }
        }

        private static IEnumerable<Animation> EnumerateAnimations(ClipMapEntry entry)
        {
            if (entry?.Clip is ClipAnimation single && single.Animation != null) yield return single.Animation;
            if (entry?.Clip is ClipAnimationList list && list.Animations?.Data != null) foreach (var item in list.Animations.Data) if (item?.Animation != null) yield return item.Animation;
        }

        private static float GetDuration(ClipMapEntry entry)
        {
            if (entry?.Clip is ClipAnimation single) return Math.Max(.01f, single.EndTime - single.StartTime > 0 ? single.EndTime - single.StartTime : single.Animation?.Duration ?? 0);
            if (entry?.Clip is ClipAnimationList list) return Math.Max(.01f, list.Duration);
            return .01f;
        }

        private static YcdFile LoadYcd(string path)
        {
            var name = Path.GetFileName(path); var data = File.ReadAllBytes(path); RpfResourceFileEntry entry;
            if (data.Length >= 16 && BitConverter.ToUInt32(data, 0) == 0x37435352) { entry = RpfFile.CreateResourceFileEntry(ref data, 0); data = ResourceBuilder.Decompress(data); } else entry = new RpfResourceFileEntry();
            entry.Name = name; entry.NameLower = name.ToLowerInvariant(); entry.Path = path; entry.NameHash = JenkHash.GenHash(entry.NameLower); entry.ShortNameHash = JenkHash.GenHash(Path.GetFileNameWithoutExtension(entry.NameLower));
            return RpfFile.GetFile<YcdFile>(entry, data) ?? throw new InvalidDataException("YCD не распознан");
        }

        private static string Escape(string value) => (value ?? string.Empty).Replace("|", "_").Replace("\r", " ").Replace("\n", " ");
    }
}
