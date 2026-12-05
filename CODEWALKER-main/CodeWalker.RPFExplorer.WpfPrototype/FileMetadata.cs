using CodeWalker.GameFiles;
using CodeWalker.ModelViewer;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Media.Imaging;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal sealed record FileMetadataField(string Label, string Value);

    internal static class FileMetadata
    {
        internal const long MaxInspectionBytes = 128L * 1024 * 1024;
        private const uint ResourceMagic = 0x37435352;

        internal static bool IsImage(string extension) => extension is
            ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".tif" or ".tiff" or ".ico";

        internal static IReadOnlyList<FileMetadataField> Read(string path, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var fields = new List<FileMetadataField>();
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var extension = Path.GetExtension(path).ToLowerInvariant();
            if (IsImage(extension))
            {
                var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                var image = decoder.Frames.FirstOrDefault();
                if (image != null)
                {
                    fields.Add(new("Размер изображения", $"{image.PixelWidth} × {image.PixelHeight}"));
                    fields.Add(new("Формат пикселей", image.Format.ToString()));
                    fields.Add(new("Кадры", decoder.Frames.Count.ToString("N0")));
                }
                return fields;
            }

            Span<byte> header = stackalloc byte[16];
            if (stream.ReadAtLeast(header, header.Length, false) != header.Length ||
                BinaryPrimitives.ReadUInt32LittleEndian(header) != ResourceMagic) return fields;

            var version = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            var systemSize = RpfResourceFileEntry.GetSizeFromFlags(BinaryPrimitives.ReadUInt32LittleEndian(header[8..]));
            var graphicsSize = RpfResourceFileEntry.GetSizeFromFlags(BinaryPrimitives.ReadUInt32LittleEndian(header[12..]));
            fields.Add(new("Ресурс", $"RSC7 · версия {version}"));
            if (systemSize >= 0) fields.Add(new("Системные данные", $"{systemSize:N0} байт"));
            if (graphicsSize >= 0) fields.Add(new("Графические данные", $"{graphicsSize:N0} байт"));

            if (extension is not (".ydd" or ".ydr" or ".yft" or ".ytd" or ".ypt" or ".ycd" or ".ymap" or ".ytyp"))
                return fields;
            if (systemSize < 0 || graphicsSize < 0 || (long)systemSize + graphicsSize > MaxInspectionBytes ||
                stream.Length > MaxInspectionBytes)
            {
                fields.Add(new("Подробности", "Ресурс превышает предел разбора 128 МиБ"));
                return fields;
            }

            token.ThrowIfCancellationRequested();
            stream.Position = 0;
            var data = new byte[stream.Length];
            stream.ReadExactly(data);
            var entry = RpfFile.CreateResourceFileEntry(ref data, 0);
            entry.Name = Path.GetFileName(path);
            entry.NameLower = entry.Name.ToLowerInvariant();
            entry.Path = path;
            data = ResourceBuilder.Decompress(data);
            token.ThrowIfCancellationRequested();
            string Count(long count) => count.ToString("N0");

            switch (extension)
            {
                case ".ydd":
                case ".ydr":
                case ".yft":
                    var model = new ModelViewerSceneAdapter(null, null, null).Open(entry, data);
                    fields.Add(new("Вершины по всем LOD", Count(model.Meshes.Sum(mesh => (long)mesh.VerticesCount))));
                    fields.Add(new("Треугольники по всем LOD", Count(model.Meshes.Sum(mesh => (long)mesh.TrianglesCount))));
                    fields.Add(new("Геометрии", Count(model.Meshes.Count)));
                    fields.Add(new("Уровни детализации", Count(model.LodCount)));
                    fields.Add(new("Материалы", Count(model.Materials.Count)));
                    break;
                case ".ytd":
                    var textures = YtdTextureDecoder.GetTextures(RpfFile.GetFile<YtdFile>(entry, data));
                    fields.Add(new("Текстуры", Count(textures.Count)));
                    if (textures.Count > 0)
                    {
                        var largest = textures.MaxBy(texture => (long)texture.Width * texture.Height);
                        fields.Add(new("Самая большая текстура", $"{largest.Width} × {largest.Height}"));
                        fields.Add(new("Максимум mip-уровней", Count(textures.Max(texture => texture.Levels))));
                        fields.Add(new("Форматы текстур", string.Join(", ", textures.Select(t => t.Format).Distinct())));
                    }
                    break;
                case ".ypt":
                    var effects = RpfFile.GetFile<YptFile>(entry, data);
                    fields.Add(new("Эффекты", Count(effects.AllEffects?.Length ?? 0)));
                    fields.Add(new("Геометрические ресурсы", Count(effects.DrawableDict?.Count ?? 0)));
                    fields.Add(new("Текстуры", Count(effects.PtfxList?.TextureDictionary?.Textures?.data_items?.Length ?? 0)));
                    break;
                case ".ycd":
                    var clips = RpfFile.GetFile<YcdFile>(entry, data);
                    fields.Add(new("Клипы", Count(clips.ClipMap?.Count ?? 0)));
                    fields.Add(new("Анимации", Count(clips.AnimMap?.Count ?? 0)));
                    break;
                case ".ymap":
                    var map = RpfFile.GetFile<YmapFile>(entry, data);
                    fields.Add(new("Объекты карты", Count(map.AllEntities?.Length ?? 0)));
                    break;
                case ".ytyp":
                    var types = RpfFile.GetFile<YtypFile>(entry, data);
                    fields.Add(new("Архетипы", Count(types.AllArchetypes?.Length ?? 0)));
                    break;
            }
            return fields;
        }
    }
}
