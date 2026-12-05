using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal static class NativeModelObjExporter
    {
        public static void Write(string path, IEnumerable<NativeMesh> sourceMeshes)
        {
            var meshes = (sourceMeshes ?? Enumerable.Empty<NativeMesh>()).Where(mesh => mesh != null).ToArray();
            if (meshes.Length == 0) throw new InvalidOperationException("Нет geometry для экспорта.");
            foreach (var mesh in meshes)
            {
                if (mesh.Positions == null || mesh.Indices == null) throw new InvalidDataException("Mesh не содержит geometry: " + mesh.Name);
                if (mesh.Indices.Length % 3 != 0) throw new InvalidDataException("Mesh содержит незавершённый triangle: " + mesh.Name);
                if (mesh.Indices.Any(index => index >= mesh.Positions.Length)) throw new InvalidDataException("Mesh содержит неверный vertex index: " + mesh.Name);
            }

            using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
            writer.WriteLine("# RPF Walker native GTA model export");
            var vertexOffset = 1;
            var uvOffset = 1;
            var normalOffset = 1;
            foreach (var mesh in meshes)
            {
                var hasUv = mesh.Uv?.Length == mesh.Positions.Length;
                var hasNormals = mesh.Normals?.Length == mesh.Positions.Length;
                writer.WriteLine("o " + ObjName(mesh.Name));
                writer.WriteLine("usemtl " + ObjName(mesh.Material));
                foreach (var value in mesh.Positions) writer.WriteLine(FormattableString.Invariant($"v {value.X:R} {value.Y:R} {value.Z:R}"));
                if (hasUv) foreach (var value in mesh.Uv) writer.WriteLine(FormattableString.Invariant($"vt {value.X:R} {value.Y:R}"));
                if (hasNormals) foreach (var value in mesh.Normals) writer.WriteLine(FormattableString.Invariant($"vn {value.X:R} {value.Y:R} {value.Z:R}"));
                for (var index = 0; index < mesh.Indices.Length; index += 3)
                {
                    string Vertex(uint value)
                    {
                        var v = (vertexOffset + value).ToString(CultureInfo.InvariantCulture);
                        if (!hasUv && !hasNormals) return v;
                        var uv = hasUv ? (uvOffset + value).ToString(CultureInfo.InvariantCulture) : string.Empty;
                        return hasNormals ? v + "/" + uv + "/" + (normalOffset + value).ToString(CultureInfo.InvariantCulture) : v + "/" + uv;
                    }
                    writer.WriteLine("f " + Vertex(mesh.Indices[index]) + " " + Vertex(mesh.Indices[index + 1]) + " " + Vertex(mesh.Indices[index + 2]));
                }
                vertexOffset += mesh.Positions.Length;
                if (hasUv) uvOffset += mesh.Uv.Length;
                if (hasNormals) normalOffset += mesh.Normals.Length;
            }
        }

        private static string ObjName(string value) => string.IsNullOrWhiteSpace(value) ? "unnamed" : new string(value.Select(ch => char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' ? ch : '_').ToArray());
    }
}
