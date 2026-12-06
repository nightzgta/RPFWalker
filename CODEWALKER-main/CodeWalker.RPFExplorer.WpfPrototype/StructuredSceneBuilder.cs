using CodeWalker.GameFiles;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Windows.Media;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>
    /// Converts parsed GTA structured formats (.ybn, .ymap, .ytyp, .ynv, .ypt guides) into
    /// NativeModelScene meshes so every 3D viewer shares NativeModelRenderer's D3D11 pipeline,
    /// Blender-style infinite ground grid, MSAA, and smooth camera orbit/pan/zoom.
    /// </summary>
    internal static class StructuredSceneBuilder
    {
        internal readonly struct Vec3D
        {
            public Vec3D(double x, double y, double z) { X = x; Y = y; Z = z; }
            public double X { get; }
            public double Y { get; }
            public double Z { get; }
            public static Vec3D operator +(Vec3D a, Vec3D b) => new Vec3D(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
            public static Vec3D operator -(Vec3D a, Vec3D b) => new Vec3D(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
            public static Vec3D operator *(Vec3D a, double s) => new Vec3D(a.X * s, a.Y * s, a.Z * s);
        }

        internal sealed class MloRoomData
        {
            public string Name { get; set; } = string.Empty;
            public Vec3D Min { get; set; }
            public Vec3D Max { get; set; }
        }

        internal sealed class MloPortalData
        {
            public List<Vec3D> Corners { get; set; } = new List<Vec3D>();
        }

        internal sealed class SceneItemInput
        {
            public object Tag { get; set; }
            public string Name { get; set; }
            public string Type { get; set; }
            public bool IsVisible { get; set; } = true;
            public bool IsSelected { get; set; }
            public string PrimitiveKind { get; set; } = string.Empty;
            public int MaterialIndex { get; set; }
            public Vec3D Pos { get; set; }
            public double RotX { get; set; }
            public double RotY { get; set; }
            public double RotZ { get; set; }
            public double RotW { get; set; } = 1.0;
            public double Scale { get; set; } = 1.0;
            public double ScaleZ { get; set; } = 1.0;
            public double Radius { get; set; } = 1.0;
            public bool HasBoxBounds { get; set; }
            public Vec3D BoxMin { get; set; }
            public Vec3D BoxMax { get; set; }
            public IReadOnlyList<Vec3D> Points { get; set; } = Array.Empty<Vec3D>();
            public Action<Vector3> SetRendererCenter { get; set; }
        }

        public static Vector3 GtaToRenderer(Vec3D gta, Vec3D origin) =>
            new Vector3((float)(gta.X - origin.X), (float)(gta.Z - origin.Z), (float)-(gta.Y - origin.Y));

        private static string RegisterColor(NativeModelScene scene, byte r, byte g, byte b, byte a = 255)
        {
            var key = $"__col_{r:X2}{g:X2}{b:X2}{a:X2}";
            if (!scene.EmbeddedTextures.ContainsKey(key))
            {
                scene.EmbeddedTextures[key] = new NativeTexturePixels(1, 1, new[] { b, g, r, a });
            }
            return key;
        }

        private sealed class MeshBuilder
        {
            public string Name { get; }
            public string ShaderBucket { get; }
            public float EmissiveStrength { get; }
            public byte RenderBucket { get; }
            public string TextureKey { get; }
            public List<Vector3> Positions { get; } = new List<Vector3>();
            public List<Vector3> Normals { get; } = new List<Vector3>();
            public List<Vector2> Uvs { get; } = new List<Vector2>();
            public List<uint> Indices { get; } = new List<uint>();

            public MeshBuilder(string name, string textureKey, bool translucent = false, float emissive = 0.08f, byte renderBucket = 0)
            {
                Name = name;
                TextureKey = textureKey;
                ShaderBucket = translucent ? "Alpha" : "Basic";
                EmissiveStrength = emissive;
                RenderBucket = renderBucket;
            }

            public void AddTriangle(Vector3 a, Vector3 b, Vector3 c)
            {
                var normal = Vector3.Cross(b - a, c - a);
                var lenSq = normal.LengthSquared();
                normal = lenSq > 1e-10f ? Vector3.Normalize(normal) : Vector3.UnitY;
                var start = (uint)Positions.Count;
                Positions.Add(a); Positions.Add(b); Positions.Add(c);
                Normals.Add(normal); Normals.Add(normal); Normals.Add(normal);
                Uvs.Add(Vector2.Zero); Uvs.Add(Vector2.UnitX); Uvs.Add(Vector2.UnitY);
                Indices.Add(start); Indices.Add(start + 1); Indices.Add(start + 2);
            }

            public void AddQuad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
            {
                AddTriangle(a, b, c);
                AddTriangle(a, c, d);
            }

            public void AddBox(Vector3 min, Vector3 max)
            {
                var cen = (min + max) * 0.5f;
                var hx = new Vector3((max.X - min.X) * 0.5f, 0f, 0f);
                var hy = new Vector3(0f, (max.Y - min.Y) * 0.5f, 0f);
                var hz = new Vector3(0f, 0f, (max.Z - min.Z) * 0.5f);
                AddOrientedBox(cen, hx, hy, hz);
            }

            public void AddOrientedBox(Vector3 center, Vector3 hx, Vector3 hy, Vector3 hz)
            {
                var det = hx.X * (hy.Y * hz.Z - hy.Z * hz.Y) - hx.Y * (hy.X * hz.Z - hy.Z * hz.X) + hx.Z * (hy.X * hz.Y - hy.Y * hz.X);
                if (det < 0f) hx = -hx;

                var c000 = center - hx - hy - hz;
                var c100 = center + hx - hy - hz;
                var c110 = center + hx + hy - hz;
                var c010 = center - hx + hy - hz;
                var c001 = center - hx - hy + hz;
                var c101 = center + hx - hy + hz;
                var c111 = center + hx + hy + hz;
                var c011 = center - hx + hy + hz;

                AddQuad(c001, c101, c111, c011);
                AddQuad(c010, c110, c100, c000);
                AddQuad(c100, c110, c111, c101);
                AddQuad(c010, c000, c001, c011);
                AddQuad(c010, c011, c111, c110);
                AddQuad(c000, c100, c101, c001);
            }

            public void AddSegmentBeam(Vector3 p0, Vector3 p1, float halfThickness)
            {
                var d = p1 - p0;
                var len = d.Length();
                if (len < 1e-5f) return;
                d /= len;
                var refUp = MathF.Abs(d.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
                var side = Vector3.Normalize(Vector3.Cross(d, refUp)) * halfThickness;
                var up = Vector3.Normalize(Vector3.Cross(side, d)) * halfThickness;
                AddQuad(p0 - side, p0 + side, p1 + side, p1 - side);
                AddQuad(p0 - up, p0 + up, p1 + up, p1 - up);
                AddQuad(p0 + side, p0 - side, p1 - side, p1 + side);
                AddQuad(p0 + up, p0 - up, p1 - up, p1 + up);
            }

            public void AddWireBox(Vector3 min, Vector3 max, float halfThickness)
            {
                var cen = (min + max) * 0.5f;
                AddOrientedWireBox(cen,
                    new Vector3((max.X - min.X) * 0.5f, 0f, 0f),
                    new Vector3(0f, (max.Y - min.Y) * 0.5f, 0f),
                    new Vector3(0f, 0f, (max.Z - min.Z) * 0.5f),
                    halfThickness);
            }

            public void AddOrientedWireBox(Vector3 center, Vector3 hx, Vector3 hy, Vector3 hz, float halfThickness)
            {
                var c000 = center - hx - hy - hz;
                var c100 = center + hx - hy - hz;
                var c110 = center + hx + hy - hz;
                var c010 = center - hx + hy - hz;
                var c001 = center - hx - hy + hz;
                var c101 = center + hx - hy + hz;
                var c111 = center + hx + hy + hz;
                var c011 = center - hx + hy + hz;

                AddSegmentBeam(c000, c100, halfThickness); AddSegmentBeam(c100, c110, halfThickness);
                AddSegmentBeam(c110, c010, halfThickness); AddSegmentBeam(c010, c000, halfThickness);
                AddSegmentBeam(c001, c101, halfThickness); AddSegmentBeam(c101, c111, halfThickness);
                AddSegmentBeam(c111, c011, halfThickness); AddSegmentBeam(c011, c001, halfThickness);
                AddSegmentBeam(c000, c001, halfThickness); AddSegmentBeam(c100, c101, halfThickness);
                AddSegmentBeam(c110, c111, halfThickness); AddSegmentBeam(c010, c011, halfThickness);
            }

            public void AddWireTriangle(Vector3 a, Vector3 b, Vector3 c, float halfThickness)
            {
                AddSegmentBeam(a, b, halfThickness);
                AddSegmentBeam(b, c, halfThickness);
                AddSegmentBeam(c, a, halfThickness);
            }

            public void AddSphere(Vector3 center, float radius, int latSegs, int lonSegs)
            {
                for (var lat = 0; lat < latSegs; lat++)
                {
                    var t0 = -MathF.PI * 0.5f + MathF.PI * lat / latSegs;
                    var t1 = -MathF.PI * 0.5f + MathF.PI * (lat + 1) / latSegs;
                    var ct0 = MathF.Cos(t0); var st0 = MathF.Sin(t0);
                    var ct1 = MathF.Cos(t1); var st1 = MathF.Sin(t1);
                    for (var lon = 0; lon < lonSegs; lon++)
                    {
                        var p0 = 2f * MathF.PI * lon / lonSegs;
                        var p1 = 2f * MathF.PI * (lon + 1) / lonSegs;
                        var v00 = center + new Vector3(radius * ct0 * MathF.Cos(p0), radius * st0, radius * ct0 * MathF.Sin(p0));
                        var v10 = center + new Vector3(radius * ct0 * MathF.Cos(p1), radius * st0, radius * ct0 * MathF.Sin(p1));
                        var v11 = center + new Vector3(radius * ct1 * MathF.Cos(p1), radius * st1, radius * ct1 * MathF.Sin(p1));
                        var v01 = center + new Vector3(radius * ct1 * MathF.Cos(p0), radius * st1, radius * ct1 * MathF.Sin(p0));
                        AddQuad(v00, v10, v11, v01);
                    }
                }
            }

            public void AddSphereWireRings(Vector3 center, float radius, float halfThickness, int segs)
            {
                for (var i = 0; i < segs; i++)
                {
                    var a0 = 2f * MathF.PI * i / segs;
                    var a1 = 2f * MathF.PI * (i + 1) / segs;
                    var c0 = MathF.Cos(a0) * radius; var s0 = MathF.Sin(a0) * radius;
                    var c1 = MathF.Cos(a1) * radius; var s1 = MathF.Sin(a1) * radius;
                    AddSegmentBeam(center + new Vector3(c0, 0f, s0), center + new Vector3(c1, 0f, s1), halfThickness);
                    AddSegmentBeam(center + new Vector3(c0, s0, 0f), center + new Vector3(c1, s1, 0f), halfThickness);
                    AddSegmentBeam(center + new Vector3(0f, c0, s0), center + new Vector3(0f, c1, s1), halfThickness);
                }
            }

            public void AddCapsule(Vector3 p0, Vector3 p1, float radius, bool hemisphereCaps, int segs)
            {
                var dv = p1 - p0;
                var len = dv.Length();
                if (len < 1e-4f)
                {
                    AddSphere(p0, radius, 6, segs);
                    return;
                }
                var axis = dv / len;
                var refVec = MathF.Abs(axis.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
                var u = Vector3.Normalize(Vector3.Cross(axis, refVec));
                var v = Vector3.Cross(axis, u);

                for (var i = 0; i < segs; i++)
                {
                    var a0 = 2f * MathF.PI * i / segs;
                    var a1 = 2f * MathF.PI * (i + 1) / segs;
                    var r0 = u * (MathF.Cos(a0) * radius) + v * (MathF.Sin(a0) * radius);
                    var r1 = u * (MathF.Cos(a1) * radius) + v * (MathF.Sin(a1) * radius);
                    AddQuad(p0 + r0, p0 + r1, p1 + r1, p1 + r0);
                    if (!hemisphereCaps)
                    {
                        AddTriangle(p0, p0 + r1, p0 + r0);
                        AddTriangle(p1, p1 + r0, p1 + r1);
                    }
                }

                if (hemisphereCaps)
                {
                    const int rings = 3;
                    for (var lat = 0; lat < rings; lat++)
                    {
                        var t0 = (MathF.PI * 0.5f) * lat / rings;
                        var t1 = (MathF.PI * 0.5f) * (lat + 1) / rings;
                        var ct0 = MathF.Cos(t0) * radius; var st0 = MathF.Sin(t0) * radius;
                        var ct1 = MathF.Cos(t1) * radius; var st1 = MathF.Sin(t1) * radius;
                        for (var i = 0; i < segs; i++)
                        {
                            var a0 = 2f * MathF.PI * i / segs;
                            var a1 = 2f * MathF.PI * (i + 1) / segs;
                            var u0 = MathF.Cos(a0); var v0 = MathF.Sin(a0);
                            var u1 = MathF.Cos(a1); var v1 = MathF.Sin(a1);

                            AddQuad(
                                p1 + u * (u0 * ct0) + v * (v0 * ct0) + axis * st0,
                                p1 + u * (u1 * ct0) + v * (v1 * ct0) + axis * st0,
                                p1 + u * (u1 * ct1) + v * (v1 * ct1) + axis * st1,
                                p1 + u * (u0 * ct1) + v * (v0 * ct1) + axis * st1);

                            AddQuad(
                                p0 + u * (u1 * ct0) + v * (v1 * ct0) - axis * st0,
                                p0 + u * (u0 * ct0) + v * (v0 * ct0) - axis * st0,
                                p0 + u * (u0 * ct1) + v * (v0 * ct1) - axis * st1,
                                p0 + u * (u1 * ct1) + v * (v1 * ct1) - axis * st1);
                        }
                    }
                }
            }

            public NativeMesh Build()
            {
                if (Positions.Count == 0 || Indices.Count == 0) return null;
                return new NativeMesh
                {
                    Name = Name,
                    Material = TextureKey,
                    ShaderBucket = ShaderBucket,
                    RenderBucket = RenderBucket,
                    EmissiveStrength = EmissiveStrength,
                    TextureFile = TextureKey,
                    LodName = "High",
                    Positions = Positions.ToArray(),
                    Normals = Normals.ToArray(),
                    Uv = Uvs.ToArray(),
                    Indices = Indices.ToArray()
                };
            }
        }

        private static void Commit(NativeModelScene scene, params MeshBuilder[] builders)
        {
            foreach (var b in builders)
            {
                var mesh = b?.Build();
                if (mesh == null) continue;
                scene.Meshes.Add(mesh);
                scene.VertexCount += mesh.Positions.Length;
                scene.TriangleCount += mesh.Indices.Length / 3;
            }
        }

        public static NativeModelScene BuildYbnScene(
            IReadOnlyList<SceneItemInput> items,
            bool showTris,
            bool showBoxes,
            bool showCaps,
            bool showWire,
            bool byMaterial,
            Color[] palette,
            out int renderedCount)
        {
            var scene = new NativeModelScene();
            var visible = items.Where(r =>
                r.IsVisible &&
                ((r.PrimitiveKind == "Triangle" && showTris) ||
                 ((r.PrimitiveKind == "Box" || r.PrimitiveKind == "BoundBox") && showBoxes) ||
                 ((r.PrimitiveKind == "Capsule" || r.PrimitiveKind == "Sphere" || r.PrimitiveKind == "Cylinder" ||
                   r.PrimitiveKind == "BoundCapsule" || r.PrimitiveKind == "BoundSphere" || r.PrimitiveKind == "BoundCylinder") && showCaps)))
                .Take(45000)
                .ToList();

            renderedCount = visible.Count;
            if (visible.Count == 0) return scene;

            var minX = double.MaxValue; var maxX = double.MinValue;
            var minY = double.MaxValue; var maxY = double.MinValue;
            var minZ = double.MaxValue; var maxZ = double.MinValue;
            foreach (var r in visible)
            {
                if (r.HasBoxBounds)
                {
                    minX = Math.Min(minX, r.BoxMin.X); maxX = Math.Max(maxX, r.BoxMax.X);
                    minY = Math.Min(minY, r.BoxMin.Y); maxY = Math.Max(maxY, r.BoxMax.Y);
                    minZ = Math.Min(minZ, r.BoxMin.Z); maxZ = Math.Max(maxZ, r.BoxMax.Z);
                }
                else
                {
                    foreach (var p in r.Points)
                    {
                        minX = Math.Min(minX, p.X); maxX = Math.Max(maxX, p.X);
                        minY = Math.Min(minY, p.Y); maxY = Math.Max(maxY, p.Y);
                        minZ = Math.Min(minZ, p.Z); maxZ = Math.Max(maxZ, p.Z);
                    }
                }
            }
            if (minX == double.MaxValue) return scene;

            var origin = new Vec3D((minX + maxX) * 0.5, (minY + maxY) * 0.5, minZ);
            var span = MathF.Max(2f, MathF.Sqrt((float)(Math.Pow(maxX - minX, 2) + Math.Pow(maxY - minY, 2) + Math.Pow(maxZ - minZ, 2))));
            var wireHalfThick = Math.Clamp(span * 0.0008f, 0.005f, 0.045f);

            var triBuilders = new MeshBuilder[byMaterial ? palette.Length : 1];
            for (var i = 0; i < triBuilders.Length; i++)
            {
                var c = byMaterial ? palette[i] : Color.FromRgb(183, 98, 56);
                triBuilders[i] = new MeshBuilder($"TriMat_{i}", RegisterColor(scene, c.R, c.G, c.B), emissive: 0.14f);
            }
            var boxBuilder = new MeshBuilder("Boxes", RegisterColor(scene, 72, 148, 212), emissive: 0.16f);
            var capBuilder = new MeshBuilder("Capsules", RegisterColor(scene, 74, 198, 152), emissive: 0.16f);
            var wireBuilder = showWire ? new MeshBuilder("Wireframe", RegisterColor(scene, 215, 228, 245), emissive: 0.45f) : null;
            var selBuilder = new MeshBuilder("Selected", RegisterColor(scene, 246, 200, 68), emissive: 0.45f, renderBucket: 2);

            var wireBudget = 0;
            foreach (var r in visible)
            {
                var center3 = GtaToRenderer(r.Pos, origin);
                r.SetRendererCenter?.Invoke(center3);

                if (r.PrimitiveKind == "Triangle")
                {
                    if (r.Points.Count < 3) continue;
                    var target = r.IsSelected ? selBuilder : triBuilders[byMaterial ? (r.MaterialIndex % palette.Length) : 0];
                    var a = GtaToRenderer(r.Points[0], origin);
                    for (var t = 1; t < r.Points.Count - 1; t++)
                    {
                        var b = GtaToRenderer(r.Points[t], origin);
                        var c = GtaToRenderer(r.Points[t + 1], origin);
                        target.AddTriangle(a, b, c);
                        if (wireBuilder != null && wireBudget < 12000)
                        {
                            wireBuilder.AddWireTriangle(a, b, c, wireHalfThick);
                            wireBudget++;
                        }
                    }
                }
                else if (r.PrimitiveKind == "Box" && r.Points.Count >= 4)
                {
                    var target = r.IsSelected ? selBuilder : (byMaterial ? triBuilders[r.MaterialIndex % palette.Length] : boxBuilder);
                    var p1 = GtaToRenderer(r.Points[0], origin);
                    var p2 = GtaToRenderer(r.Points[1], origin);
                    var p3 = GtaToRenderer(r.Points[2], origin);
                    var p4 = GtaToRenderer(r.Points[3], origin);
                    var a1 = ((p3 + p4) - (p1 + p2)) * 0.5f;
                    var a2 = p3 - (p1 + a1);
                    var a3 = p4 - (p1 + a1);
                    var cen = p1 + (a1 + a2 + a3) * 0.5f;
                    r.SetRendererCenter?.Invoke(cen);
                    target.AddOrientedBox(cen, a1 * 0.5f, a2 * 0.5f, a3 * 0.5f);
                    if (wireBuilder != null && wireBudget < 15000)
                    {
                        wireBuilder.AddOrientedWireBox(cen, a1 * 0.5f, a2 * 0.5f, a3 * 0.5f, wireHalfThick);
                        wireBudget += 4;
                    }
                }
                else if (r.PrimitiveKind == "BoundBox")
                {
                    var target = r.IsSelected ? selBuilder : boxBuilder;
                    var bmin = GtaToRenderer(r.BoxMin, origin);
                    var bmax = GtaToRenderer(r.BoxMax, origin);
                    var lo = Vector3.Min(bmin, bmax);
                    var hi = Vector3.Max(bmin, bmax);
                    r.SetRendererCenter?.Invoke((lo + hi) * 0.5f);
                    target.AddBox(lo, hi);
                    wireBuilder?.AddWireBox(lo, hi, wireHalfThick);
                }
                else if ((r.PrimitiveKind == "Capsule" || r.PrimitiveKind == "Cylinder") && r.Points.Count >= 2)
                {
                    var target = r.IsSelected ? selBuilder : capBuilder;
                    var a = GtaToRenderer(r.Points[0], origin);
                    var b = GtaToRenderer(r.Points[1], origin);
                    r.SetRendererCenter?.Invoke((a + b) * 0.5f);
                    target.AddCapsule(a, b, (float)r.Radius, r.PrimitiveKind == "Capsule", 10);
                }
                else if (r.PrimitiveKind == "Sphere" && r.Points.Count >= 1)
                {
                    var target = r.IsSelected ? selBuilder : capBuilder;
                    var cen = GtaToRenderer(r.Points[0], origin);
                    r.SetRendererCenter?.Invoke(cen);
                    target.AddSphere(cen, (float)r.Radius, 8, 12);
                }
                else if (r.PrimitiveKind == "BoundCapsule" || r.PrimitiveKind == "BoundCylinder")
                {
                    var target = r.IsSelected ? selBuilder : capBuilder;
                    var bmin = GtaToRenderer(r.BoxMin, origin);
                    var bmax = GtaToRenderer(r.BoxMax, origin);
                    var cen = (bmin + bmax) * 0.5f;
                    var halfH = MathF.Max(0.05f, MathF.Abs(bmax.Y - bmin.Y) * 0.5f - (float)r.Radius);
                    r.SetRendererCenter?.Invoke(cen);
                    target.AddCapsule(cen - Vector3.UnitY * halfH, cen + Vector3.UnitY * halfH, (float)r.Radius, r.PrimitiveKind == "BoundCapsule", 10);
                }
                else if (r.PrimitiveKind == "BoundSphere")
                {
                    var target = r.IsSelected ? selBuilder : capBuilder;
                    var cen = (GtaToRenderer(r.BoxMin, origin) + GtaToRenderer(r.BoxMax, origin)) * 0.5f;
                    r.SetRendererCenter?.Invoke(cen);
                    target.AddSphere(cen, (float)r.Radius, 10, 14);
                }
            }

            Commit(scene, triBuilders);
            Commit(scene, boxBuilder, capBuilder, wireBuilder, selBuilder);
            return scene;
        }

        public static NativeModelScene BuildYmapScene(
            IReadOnlyList<SceneItemInput> items,
            bool hasExtents,
            Vec3D extentsMin,
            Vec3D extentsMax,
            bool showEntities,
            bool showExtents,
            bool showHeading,
            out int renderedCount)
        {
            var scene = new NativeModelScene();
            var visible = showEntities ? items.Where(r => r.IsVisible).Take(20000).ToList() : new List<SceneItemInput>();
            renderedCount = visible.Count;
            if (visible.Count == 0 && !(hasExtents && showExtents)) return scene;

            var minX = double.MaxValue; var maxX = double.MinValue;
            var minY = double.MaxValue; var maxY = double.MinValue;
            var minZ = double.MaxValue; var maxZ = double.MinValue;
            foreach (var r in visible)
            {
                minX = Math.Min(minX, r.Pos.X); maxX = Math.Max(maxX, r.Pos.X);
                minY = Math.Min(minY, r.Pos.Y); maxY = Math.Max(maxY, r.Pos.Y);
                minZ = Math.Min(minZ, r.Pos.Z); maxZ = Math.Max(maxZ, r.Pos.Z);
            }
            if (hasExtents && showExtents)
            {
                minX = Math.Min(minX, extentsMin.X); maxX = Math.Max(maxX, extentsMax.X);
                minY = Math.Min(minY, extentsMin.Y); maxY = Math.Max(maxY, extentsMax.Y);
                minZ = Math.Min(minZ, extentsMin.Z); maxZ = Math.Max(maxZ, extentsMax.Z);
            }
            if (minX == double.MaxValue) return scene;

            var origin = new Vec3D((minX + maxX) * 0.5, (minY + maxY) * 0.5, minZ);
            var span = Math.Max(6.0, Math.Sqrt(Math.Pow(maxX - minX, 2) + Math.Pow(maxY - minY, 2) + Math.Pow(maxZ - minZ, 2)));
            var markerBase = visible.Count <= 25
                ? (float)Math.Clamp(span * 0.075, 0.55, 4.5)
                : (float)Math.Clamp(span * 0.015, 0.45, 3.0);

            var regBuilder = new MeshBuilder("Entities", RegisterColor(scene, 72, 152, 232), emissive: 0.16f);
            var selBuilder = new MeshBuilder("Selected", RegisterColor(scene, 246, 200, 68), emissive: 0.48f, renderBucket: 2);
            var headBuilder = new MeshBuilder("Headings", RegisterColor(scene, 96, 222, 156), emissive: 0.35f);
            var extBuilder = new MeshBuilder("Extents", RegisterColor(scene, 68, 198, 228), emissive: 0.48f);

            if (hasExtents && showExtents)
            {
                var p0 = GtaToRenderer(extentsMin, origin);
                var p1 = GtaToRenderer(extentsMax, origin);
                extBuilder.AddWireBox(Vector3.Min(p0, p1), Vector3.Max(p0, p1), (float)Math.Max(0.03, span * 0.0022));
            }

            foreach (var r in visible)
            {
                var pos = GtaToRenderer(r.Pos, origin);
                r.SetRendererCenter?.Invoke(pos);
                var q = NormalizeQuat(r.RotX, r.RotY, r.RotZ, r.RotW);
                var s = (float)Math.Clamp(r.Scale, 0.35, 4.0) * markerBase * (r.IsSelected ? 1.25f : 1f);
                var sz = (float)Math.Clamp(r.ScaleZ, 0.35, 4.0) * markerBase * (r.IsSelected ? 1.25f : 1f);

                var hx = GtaVecToRenderer(RotateByQuat(new Vec3D(s * 0.55, 0, 0), q));
                var hy = GtaVecToRenderer(RotateByQuat(new Vec3D(0, s * 0.75, 0), q));
                var hz = GtaVecToRenderer(RotateByQuat(new Vec3D(0, 0, sz * 0.55), q));
                (r.IsSelected ? selBuilder : regBuilder).AddOrientedBox(pos, hx, hy, hz);

                if (showHeading)
                {
                    var fwd = GtaVecToRenderer(RotateByQuat(new Vec3D(0, 1, 0), q));
                    headBuilder.AddSegmentBeam(pos + hy, pos + hy + fwd * (s * 1.15f), MathF.Max(0.025f, s * 0.08f));
                }
            }

            Commit(scene, regBuilder, headBuilder, extBuilder, selBuilder);
            return scene;
        }

        public static NativeModelScene BuildYtypScene(
            IReadOnlyList<SceneItemInput> allItems,
            IReadOnlyList<MloRoomData> mloRooms,
            IReadOnlyList<MloPortalData> mloPortals,
            bool gallery,
            bool showAabb,
            bool showSphere,
            bool showMlo,
            out int renderedCount)
        {
            var scene = new NativeModelScene();
            var hasMlo = showMlo && (mloRooms.Count > 0 || mloPortals.Count > 0);
            var visible = allItems.Where(r => r.IsVisible).ToList();
            var selected = visible.FirstOrDefault(r => r.IsSelected) ?? visible.FirstOrDefault();
            var display = gallery
                ? visible.Take(200).ToList()
                : (selected != null ? new List<SceneItemInput> { selected } : new List<SceneItemInput>());

            renderedCount = display.Count;
            if (display.Count == 0 && !hasMlo) return scene;

            var minX = double.MaxValue; var maxX = double.MinValue;
            var minY = double.MaxValue; var maxY = double.MinValue;
            var minZ = double.MaxValue; var maxZ = double.MinValue;
            void Track(Vec3D v)
            {
                minX = Math.Min(minX, v.X); maxX = Math.Max(maxX, v.X);
                minY = Math.Min(minY, v.Y); maxY = Math.Max(maxY, v.Y);
                minZ = Math.Min(minZ, v.Z); maxZ = Math.Max(maxZ, v.Z);
            }

            var staged = new List<(SceneItemInput Item, Vec3D Min, Vec3D Max, Vec3D SphereCen, double Radius)>(display.Count);
            double cursorX = 0;
            foreach (var r in display)
            {
                var w = Math.Max(0.25, r.BoxMax.X - r.BoxMin.X);
                var rad = Math.Max(0.25, r.Radius);
                var slotSpan = Math.Max(w, rad * 2.0);
                var gap = Math.Max(0.8, slotSpan * 0.45);
                var offset = gallery && display.Count > 1 && !hasMlo
                    ? new Vec3D(cursorX + slotSpan * 0.5 - (r.BoxMin.X + r.BoxMax.X) * 0.5, -(r.BoxMin.Y + r.BoxMax.Y) * 0.5, -r.BoxMin.Z)
                    : new Vec3D(0, 0, -r.BoxMin.Z);
                if (gallery && display.Count > 1 && !hasMlo) cursorX += slotSpan + gap;

                var pMin = r.BoxMin + offset;
                var pMax = r.BoxMax + offset;
                var sphCen = r.Pos + offset;
                Track(pMin); Track(pMax);
                Track(sphCen - new Vec3D(rad, rad, rad));
                Track(sphCen + new Vec3D(rad, rad, rad));
                staged.Add((r, pMin, pMax, sphCen, rad));
            }

            if (hasMlo)
            {
                foreach (var rm in mloRooms) { Track(rm.Min); Track(rm.Max); }
                foreach (var pt in mloPortals) foreach (var c in pt.Corners) Track(c);
            }
            if (minX == double.MaxValue) return scene;

            var origin = new Vec3D((minX + maxX) * 0.5, (minY + maxY) * 0.5, minZ);
            var solidReg = new MeshBuilder("AabbRegular", RegisterColor(scene, 70, 154, 226, 95), translucent: true, emissive: 0.22f, renderBucket: 1);
            var solidSel = new MeshBuilder("AabbSelected", RegisterColor(scene, 242, 188, 60, 125), translucent: true, emissive: 0.35f, renderBucket: 2);
            var wireReg = new MeshBuilder("WireRegular", RegisterColor(scene, 98, 186, 246), emissive: 0.45f);
            var wireSel = new MeshBuilder("WireSelected", RegisterColor(scene, 250, 208, 76), emissive: 0.65f, renderBucket: 2);
            var sphereRings = new MeshBuilder("SphereRings", RegisterColor(scene, 126, 224, 186), emissive: 0.45f);
            var mloRoomsBuilder = new MeshBuilder("MloRooms", RegisterColor(scene, 92, 198, 146, 75), translucent: true, emissive: 0.22f, renderBucket: 1);
            var mloPortalsBuilder = new MeshBuilder("MloPortals", RegisterColor(scene, 64, 214, 232, 155), translucent: true, emissive: 0.45f, renderBucket: 2);

            if (hasMlo)
            {
                foreach (var rm in mloRooms)
                {
                    var lo = GtaToRenderer(rm.Min, origin);
                    var hi = GtaToRenderer(rm.Max, origin);
                    var bmin = Vector3.Min(lo, hi); var bmax = Vector3.Max(lo, hi);
                    mloRoomsBuilder.AddBox(bmin, bmax);
                    wireReg.AddWireBox(bmin, bmax, 0.025f);
                }
                foreach (var pt in mloPortals)
                {
                    for (var i = 1; i < pt.Corners.Count - 1; i++)
                    {
                        mloPortalsBuilder.AddTriangle(
                            GtaToRenderer(pt.Corners[0], origin),
                            GtaToRenderer(pt.Corners[i], origin),
                            GtaToRenderer(pt.Corners[i + 1], origin));
                    }
                }
            }

            foreach (var entry in staged)
            {
                var lo = GtaToRenderer(entry.Min, origin);
                var hi = GtaToRenderer(entry.Max, origin);
                var bmin = Vector3.Min(lo, hi); var bmax = Vector3.Max(lo, hi);
                entry.Item.SetRendererCenter?.Invoke((bmin + bmax) * 0.5f);

                var ext = bmax - bmin;
                var thick = Math.Clamp(MathF.Max(ext.X, MathF.Max(ext.Y, ext.Z)) * 0.012f, 0.01f, 0.06f);
                if (showAabb)
                {
                    (entry.Item.IsSelected ? solidSel : solidReg).AddBox(bmin, bmax);
                    (entry.Item.IsSelected ? wireSel : wireReg).AddWireBox(bmin, bmax, thick);
                }
                if (showSphere)
                {
                    sphereRings.AddSphereWireRings(GtaToRenderer(entry.SphereCen, origin), (float)entry.Radius, thick * 0.8f, 36);
                }
            }

            Commit(scene, wireReg, wireSel, sphereRings, solidReg, mloRoomsBuilder, solidSel, mloPortalsBuilder);
            return scene;
        }

        public static NativeModelScene BuildYnvScene(
            IReadOnlyList<SceneItemInput> items,
            bool showPolys,
            bool showWire,
            out int renderedCount)
        {
            var scene = new NativeModelScene();
            var visible = showPolys ? items.Where(r => r.IsVisible && r.Points.Count >= 3).Take(40000).ToList() : new List<SceneItemInput>();
            renderedCount = visible.Count;
            if (visible.Count == 0) return scene;

            var minX = double.MaxValue; var maxX = double.MinValue;
            var minY = double.MaxValue; var maxY = double.MinValue;
            var minZ = double.MaxValue; var maxZ = double.MinValue;
            foreach (var r in visible)
            {
                foreach (var p in r.Points)
                {
                    minX = Math.Min(minX, p.X); maxX = Math.Max(maxX, p.X);
                    minY = Math.Min(minY, p.Y); maxY = Math.Max(maxY, p.Y);
                    minZ = Math.Min(minZ, p.Z); maxZ = Math.Max(maxZ, p.Z);
                }
            }
            var origin = new Vec3D((minX + maxX) * 0.5, (minY + maxY) * 0.5, minZ);
            var span = MathF.Max(2f, MathF.Sqrt((float)(Math.Pow(maxX - minX, 2) + Math.Pow(maxY - minY, 2) + Math.Pow(maxZ - minZ, 2))));
            var wireHalf = Math.Clamp(span * 0.0007f, 0.005f, 0.04f);

            var reg = new MeshBuilder("Navmesh", RegisterColor(scene, 40, 152, 190), emissive: 0.16f);
            var sel = new MeshBuilder("Selected", RegisterColor(scene, 238, 194, 72), emissive: 0.45f, renderBucket: 2);
            var wire = showWire ? new MeshBuilder("NavWire", RegisterColor(scene, 180, 228, 245), emissive: 0.45f) : null;

            foreach (var r in visible)
            {
                r.SetRendererCenter?.Invoke(GtaToRenderer(r.Pos, origin));
                var target = r.IsSelected ? sel : reg;
                var a = GtaToRenderer(r.Points[0], origin);
                for (var t = 1; t < r.Points.Count - 1; t++)
                {
                    var b = GtaToRenderer(r.Points[t], origin);
                    var c = GtaToRenderer(r.Points[t + 1], origin);
                    target.AddTriangle(a, b, c);
                    if (wire != null) wire.AddWireTriangle(a, b, c, wireHalf);
                }
            }

            Commit(scene, reg, wire, sel);
            return scene;
        }

        public static NativeModelScene BuildYptGuidesScene(
            PtfxPreviewEngine.PtfxEffectDescriptor desc,
            HashSet<int> disabledEmitters,
            bool showDomain,
            bool showOrigin)
        {
            var scene = new NativeModelScene();
            const float originLiftY = 0.85f;
            var origin = new Vector3(0f, originLiftY, 0f);

            // Invisible/subtle anchor bounds on Y=0..2.2m so camera auto-framing frames both the floor grid and emitter height cleanly.
            var domainBuilder = new MeshBuilder("EmitterDomain", RegisterColor(scene, 78, 194, 230, 175), translucent: true, emissive: 0.55f);
            var xGizmo = new MeshBuilder("OriginX", RegisterColor(scene, 230, 82, 82), emissive: 0.65f);
            var yGizmo = new MeshBuilder("OriginY", RegisterColor(scene, 82, 212, 118), emissive: 0.65f);
            var zGizmo = new MeshBuilder("OriginZ", RegisterColor(scene, 82, 152, 242), emissive: 0.65f);

            if (showOrigin)
            {
                xGizmo.AddSegmentBeam(origin, origin + Vector3.UnitX * 0.35f, 0.008f);
                yGizmo.AddSegmentBeam(origin, origin + Vector3.UnitY * 0.35f, 0.008f);
                zGizmo.AddSegmentBeam(origin, origin - Vector3.UnitZ * 0.35f, 0.008f);
                xGizmo.AddSphere(origin, 0.024f, 6, 8);
            }

            if (showDomain)
            {
                if (desc != null && desc.Emitters.Count > 0)
                {
                    for (var index = 0; index < desc.Emitters.Count; index++)
                    {
                        if (disabledEmitters?.Contains(index) == true) continue;
                        var em = desc.Emitters[index];
                        var domCenter = origin + new Vector3(em.CreationPos.X, em.CreationPos.Z, -em.CreationPos.Y);
                        var ext = new Vector3(Math.Max(0.08f, em.CreationSize.X), Math.Max(0.08f, em.CreationSize.Z), Math.Max(0.08f, em.CreationSize.Y));
                        if (em.CreationDomainType == ParticleDomainType.Box)
                        {
                            domainBuilder.AddWireBox(domCenter - ext, domCenter + ext, 0.005f);
                        }
                        else
                        {
                            var rad = Math.Clamp(Math.Max(ext.X, Math.Max(ext.Y, ext.Z)), 0.10f, 3.0f);
                            domainBuilder.AddSphereWireRings(domCenter, rad, 0.0045f, 24);
                        }
                    }
                }
                else
                {
                    domainBuilder.AddSphereWireRings(origin, 0.35f, 0.005f, 24);
                }
            }

            // Invisible anchor bounds covering floor Y=0..1.35m so camera auto-framing frames both grid and emitter height without visual clutter.
            var frameAnchor = new MeshBuilder("FrameAnchor", RegisterColor(scene, 0, 0, 0, 0), translucent: true, emissive: 0f);
            frameAnchor.AddSphereWireRings(new Vector3(0f, 0.01f, 0f), 0.72f, 0.001f, 8);
            frameAnchor.AddSphereWireRings(new Vector3(0f, 1.35f, 0f), 0.004f, 0.0005f, 4);

            Commit(scene, domainBuilder, xGizmo, yGizmo, zGizmo, frameAnchor);
            return scene;
        }

        private static Vector3 GtaVecToRenderer(Vec3D v) => new Vector3((float)v.X, (float)v.Z, (float)-v.Y);

        private static (double X, double Y, double Z, double W) NormalizeQuat(double x, double y, double z, double w)
        {
            var len = Math.Sqrt(x * x + y * y + z * z + w * w);
            return len < 1e-6 ? (0, 0, 0, 1) : (x / len, y / len, z / len, w / len);
        }

        private static Vec3D RotateByQuat(Vec3D v, (double X, double Y, double Z, double W) q)
        {
            var tx = 2.0 * (q.Y * v.Z - q.Z * v.Y);
            var ty = 2.0 * (q.Z * v.X - q.X * v.Z);
            var tz = 2.0 * (q.X * v.Y - q.Y * v.X);
            return new Vec3D(
                v.X + q.W * tx + (q.Y * tz - q.Z * ty),
                v.Y + q.W * ty + (q.Z * tx - q.X * tz),
                v.Z + q.W * tz + (q.X * ty - q.Y * tx));
        }
    }
}
