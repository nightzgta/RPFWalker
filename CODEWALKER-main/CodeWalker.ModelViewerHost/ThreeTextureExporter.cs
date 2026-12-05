using CodeWalker.GameFiles;
using CodeWalker.Utils;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using CodeWalker.Tools;

namespace CodeWalker.ModelViewerHost
{
    internal static class ThreeTextureExporter
    {
        public static int Export(string inputPath, string outputDirectory)
        {
            Directory.CreateDirectory(outputDirectory);
            var name = Path.GetFileName(inputPath);
            var lower = name.ToLowerInvariant();
            var data = File.ReadAllBytes(inputPath);
            RpfResourceFileEntry entry;
            if (data.Length >= 16 && BitConverter.ToUInt32(data, 0) == 0x37435352)
            {
                entry = RpfFile.CreateResourceFileEntry(ref data, 0);
                data = ResourceBuilder.Decompress(data);
            }
            else entry = new RpfResourceFileEntry();
            entry.Name = name; entry.NameLower = lower; entry.Path = inputPath;
            entry.NameHash = JenkHash.GenHash(lower);
            entry.ShortNameHash = JenkHash.GenHash(Path.GetFileNameWithoutExtension(lower) ?? lower);
            var ytd = RpfFile.GetFile<YtdFile>(entry, data);
            var textures = ytd?.TextureDict?.Textures?.data_items ?? new Texture[0];
            var manifest = new StringBuilder();
            var exported = 0;
            foreach (var texture in textures.Where(texture => texture != null))
            {
                var textureName = string.IsNullOrWhiteSpace(texture.Name) ? "texture_" + exported : texture.Name;
                var safeName = string.Concat(textureName.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
                var mipFiles = new List<string>();
                for (var mip = 0; mip < Math.Max(1, (int)texture.Levels); mip++)
                {
                    var fileName = safeName + ".mip" + mip + ".png";
                    if (ExportMip(texture, mip, outputDirectory, fileName) == null) break;
                    mipFiles.Add(fileName);
                }
                if (mipFiles.Count == 0) continue;
                manifest.Append(textureName.Replace("|", "_")).Append('|').Append(string.Join(";", mipFiles)).Append('|')
                    .Append(texture.Width).Append('x').Append(texture.Height).Append('|')
                    .Append(texture.Format).Append('|').Append(texture.Levels).Append('|')
                    .Append(texture.Depth).Append('|').Append(texture.Usage).Append('|').Append(texture.UsageFlags).AppendLine();
                exported++;
            }
            File.WriteAllText(Path.Combine(outputDirectory, "textures.manifest"), manifest.ToString(), Encoding.UTF8);
            return exported;
        }

        public static void ExportDds(string inputPath, string textureName, string outputPath)
        {
            var ytd = Load(inputPath);
            var texture = Find(ytd, textureName);
            File.WriteAllBytes(outputPath, DDSIO.GetDDSFile(texture));
        }

        public static int SelectThumbnailMip(Texture texture, int targetSize)
        {
            if (texture == null) return 0;
            var levels = Math.Max(1, (int)texture.Levels);
            if (levels <= 1 || targetSize <= 0) return 0;

            var chosen = 0;
            for (var mip = 0; mip < levels; mip++)
            {
                var width = Math.Max(1, texture.Width >> mip);
                var height = Math.Max(1, texture.Height >> mip);
                if (Math.Max(width, height) >= targetSize)
                    chosen = mip;
                else
                    break;
            }
            return chosen;
        }

        public static void ExportThumbnail(string inputPath, string outputPath, int size)
        {
            if (size < 16 || size > 512) throw new ArgumentOutOfRangeException("size");
            var ytd = Load(inputPath);
            var texture = GetTextures(ytd)
                .OrderByDescending(GetThumbnailScore)
                .ThenBy(textureItem => textureItem.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault() ?? throw new InvalidDataException("YTD не содержит доступных текстур");

            var preferredMip = SelectThumbnailMip(texture, size);
            byte[] pixels = null;
            int mipWidth = 0;
            int mipHeight = 0;
            for (var mip = preferredMip; mip >= 0; mip--)
            {
                var w = Math.Max(1, texture.Width >> mip);
                var h = Math.Max(1, texture.Height >> mip);
                try
                {
                    var candidate = DDSIO.GetPixels(texture, mip);
                    if (candidate != null && candidate.Length >= w * h * 4)
                    {
                        pixels = candidate;
                        mipWidth = w;
                        mipHeight = h;
                        break;
                    }
                }
                catch { }
            }
            if (pixels == null)
                throw new InvalidDataException("Не удалось декодировать текстуру для миниатюры");

            var outputDirectory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(outputDirectory)) Directory.CreateDirectory(outputDirectory);
            using (var source = new Bitmap(mipWidth, mipHeight, PixelFormat.Format32bppArgb))
            {
                var sourceData = source.LockBits(new Rectangle(0, 0, source.Width, source.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try { Marshal.Copy(pixels, 0, sourceData.Scan0, source.Width * source.Height * 4); }
                finally { source.UnlockBits(sourceData); }

                using (var thumbnail = new Bitmap(size, size, PixelFormat.Format32bppArgb))
                using (var graphics = Graphics.FromImage(thumbnail))
                {
                    graphics.Clear(Color.Transparent);
                    graphics.CompositingMode = CompositingMode.SourceCopy;
                    graphics.CompositingQuality = CompositingQuality.HighQuality;
                    graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    graphics.SmoothingMode = SmoothingMode.HighQuality;
                    var scale = Math.Min((double)size / source.Width, (double)size / source.Height);
                    var width = Math.Max(1, (int)Math.Round(source.Width * scale));
                    var height = Math.Max(1, (int)Math.Round(source.Height * scale));
                    var destination = new Rectangle((size - width) / 2, (size - height) / 2, width, height);
                    graphics.DrawImage(source, destination, 0, 0, source.Width, source.Height, GraphicsUnit.Pixel);
                    thumbnail.Save(outputPath, ImageFormat.Png);
                }
            }
        }

        private static long GetThumbnailScore(Texture texture)
        {
            var name = (texture.Name ?? string.Empty).ToLowerInvariant();
            long score = Math.Max(1, (long)texture.Width * texture.Height);
            if (name.Contains("diff") || name.Contains("albedo") || name.Contains("basecolor") ||
                name.EndsWith("_d") || name.Contains("colour") || name.Contains("color"))
                score += 1L << 50;
            if (name.Contains("normal") || name.EndsWith("_n") || name.Contains("bump") ||
                name.Contains("spec") || name.EndsWith("_s") || name.Contains("mask"))
                score -= 1L << 49;
            return score;
        }

        public static void Replace(string inputPath, string textureName, string replacementPath, string outputPath)
        {
            var ytd = Load(inputPath);
            var current = Find(ytd, textureName);
            Texture replacement;
            if (replacementPath.EndsWith(".dds", StringComparison.OrdinalIgnoreCase))
                replacement = DDSIO.GetTexture(File.ReadAllBytes(replacementPath));
            else
                replacement = CreateTextureFromImage(replacementPath);
            replacement.Name = current.Name;
            replacement.NameHash = current.NameHash;
            replacement.Usage = current.Usage;
            replacement.UsageFlags = current.UsageFlags;
            replacement.Unknown_32h = current.Unknown_32h;
            var textures = ytd.TextureDict.Textures.data_items.ToList();
            textures[textures.IndexOf(current)] = replacement;
            ytd.TextureDict.BuildFromTextureList(textures);
            SaveValidated(ytd, outputPath, textures.Select(x => x.Name));
        }

        public static void Add(string inputPath, string replacementPath, string textureName, string outputPath)
        {
            var ytd = Load(inputPath);
            var textures = GetTextures(ytd);
            if (textures.Any(x => string.Equals(x.Name, textureName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Текстура уже существует: " + textureName);
            var texture = LoadReplacement(replacementPath);
            SetName(texture, textureName);
            textures.Add(texture);
            ytd.TextureDict.BuildFromTextureList(textures);
            SaveValidated(ytd, outputPath, textures.Select(x => x.Name));
        }

        public static void Delete(string inputPath, string textureName, string outputPath)
        {
            var ytd = Load(inputPath);
            var textures = GetTextures(ytd);
            var current = Find(ytd, textureName);
            textures.Remove(current);
            ytd.TextureDict.BuildFromTextureList(textures);
            SaveValidated(ytd, outputPath, textures.Select(x => x.Name));
        }

        public static void Rename(string inputPath, string textureName, string newName, string outputPath)
        {
            if (string.IsNullOrWhiteSpace(newName) || newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidDataException("Недопустимое имя текстуры");
            var ytd = Load(inputPath);
            var textures = GetTextures(ytd);
            if (textures.Any(x => !string.Equals(x.Name, textureName, StringComparison.OrdinalIgnoreCase) && string.Equals(x.Name, newName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Текстура уже существует: " + newName);
            SetName(Find(ytd, textureName), newName.Trim());
            SaveValidated(ytd, outputPath, textures.Select(x => x.Name));
        }

        public static void UpdateProperties(string inputPath, string textureName, string formatName, int mipLevels, string usageName, string outputPath)
        {
            var ytd = Load(inputPath); var current = Find(ytd, textureName); var textures = GetTextures(ytd);
            if (!Enum.TryParse(usageName, true, out TextureUsage usage)) throw new InvalidDataException("Неизвестный usage: " + usageName);
            var targetFormat = ParseEditableFormat(formatName);
            if (mipLevels < 1 || mipLevels > 16) throw new InvalidDataException("Количество mip должно быть от 1 до 16");

            Texture replacement = current;
            if (current.Format != targetFormat || current.Levels != mipLevels)
            {
                using (var image = TextureLabDds.ToImage(current))
                {
                    var labFormat = targetFormat == TextureFormat.D3DFMT_DXT1 ? TextureLabFormat.Dxt1 :
                        targetFormat == TextureFormat.D3DFMT_DXT3 ? TextureLabFormat.Dxt3 :
                        targetFormat == TextureFormat.D3DFMT_DXT5 ? TextureLabFormat.Dxt5 : TextureLabFormat.A8R8G8B8;
                    replacement = TextureLabDds.CreateTexture(current.Name, image, labFormat, mipLevels, false);
                }
                replacement.UsageFlags = current.UsageFlags; replacement.Unknown_32h = current.Unknown_32h;
                textures[textures.IndexOf(current)] = replacement;
            }
            replacement.Usage = usage;
            ytd.TextureDict.BuildFromTextureList(textures);
            SaveValidated(ytd, outputPath, textures.Select(x => x.Name));
            var check = Find(Load(outputPath), textureName);
            if (check.Format != targetFormat || check.Levels != replacement.Levels || check.Usage != usage)
                throw new InvalidDataException("Проверка параметров записанной текстуры не пройдена");
        }

        private static TextureFormat ParseEditableFormat(string value)
        {
            if (string.Equals(value, "DXT1", StringComparison.OrdinalIgnoreCase)) return TextureFormat.D3DFMT_DXT1;
            if (string.Equals(value, "DXT3", StringComparison.OrdinalIgnoreCase)) return TextureFormat.D3DFMT_DXT3;
            if (string.Equals(value, "DXT5", StringComparison.OrdinalIgnoreCase)) return TextureFormat.D3DFMT_DXT5;
            if (string.Equals(value, "A8R8G8B8", StringComparison.OrdinalIgnoreCase)) return TextureFormat.D3DFMT_A8R8G8B8;
            throw new NotSupportedException("Для безопасной перекодировки доступны DXT1, DXT3, DXT5 и A8R8G8B8");
        }

        public static void BatchImport(string inputPath, string outputPath, IEnumerable<string> replacementPaths)
        {
            var files = replacementPaths.ToArray();
            if (files.Length == 0) throw new InvalidDataException("Не выбраны текстуры");
            var prepared = files.Select(path => new { Path = path, Name = Path.GetFileNameWithoutExtension(path), Texture = LoadReplacement(path) }).ToArray();
            var duplicate = prepared.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(x => x.Count() > 1);
            if (duplicate != null) throw new InvalidDataException("Повторяющееся имя в пакете: " + duplicate.Key);
            var ytd = Load(inputPath);
            var textures = GetTextures(ytd);
            foreach (var item in prepared)
            {
                var current = textures.FirstOrDefault(x => string.Equals(x.Name, item.Name, StringComparison.OrdinalIgnoreCase));
                SetName(item.Texture, current?.Name ?? item.Name);
                if (current != null)
                {
                    item.Texture.Usage = current.Usage; item.Texture.UsageFlags = current.UsageFlags; item.Texture.Unknown_32h = current.Unknown_32h;
                    textures[textures.IndexOf(current)] = item.Texture;
                }
                else textures.Add(item.Texture);
            }
            ytd.TextureDict.BuildFromTextureList(textures);
            SaveValidated(ytd, outputPath, textures.Select(x => x.Name));
        }

        public static void ReplaceMip(string inputPath, string textureName, int mip, string replacementPath, string outputPath)
        {
            var ytd = Load(inputPath); var texture = Find(ytd, textureName);
            if (mip < 0 || mip >= texture.Levels) throw new ArgumentOutOfRangeException("mip");
            var width = Math.Max(1, texture.Width >> mip); var height = Math.Max(1, texture.Height >> mip);
            byte[] pixels;
            if (replacementPath.EndsWith(".dds", StringComparison.OrdinalIgnoreCase))
            {
                var replacement = DDSIO.GetTexture(File.ReadAllBytes(replacementPath));
                if (replacement.Format != texture.Format || replacement.Width != width || replacement.Height != height || replacement.Depth != texture.Depth)
                    throw new InvalidDataException("DDS mip должен иметь формат " + texture.Format + " и размер " + width + "x" + height + "x" + texture.Depth);
                pixels = GetMipBytes(replacement, 0);
            }
            else if (texture.Format == TextureFormat.D3DFMT_A8R8G8B8)
            using (var source = new Bitmap(replacementPath))
            using (var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb))
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic; graphics.DrawImage(source, 0, 0, width, height);
                var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb); pixels = new byte[width * height * 4];
                try { for (var y = 0; y < height; y++) Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), pixels, y * width * 4, width * 4); } finally { bitmap.UnlockBits(data); }
            }
            else throw new NotSupportedException("Для отдельного mip формата " + texture.Format + " выберите DDS того же формата и размера");
            var offset = GetMipOffset(texture, mip); var expected = GetMipSize(texture, mip);
            if (pixels.Length < expected) throw new InvalidDataException("DDS содержит неполный mip");
            if (texture.Data?.FullData == null || offset + pixels.Length > texture.Data.FullData.Length) throw new InvalidDataException("Повреждённая mip-цепочка");
            Buffer.BlockCopy(pixels, 0, texture.Data.FullData, offset, expected);
            SaveValidated(ytd, outputPath, GetTextures(ytd).Select(x => x.Name));
        }

        private static Texture LoadReplacement(string path) => path.EndsWith(".dds", StringComparison.OrdinalIgnoreCase)
            ? DDSIO.GetTexture(File.ReadAllBytes(path)) : CreateTextureFromImage(path);

        private static List<Texture> GetTextures(YtdFile ytd) => (ytd.TextureDict?.Textures?.data_items ?? new Texture[0]).Where(x => x != null).ToList();

        private static void SetName(Texture texture, string name)
        {
            texture.Name = name; texture.NameHash = JenkHash.GenHash(name.ToLowerInvariant());
        }

        private static int GetMipSize(Texture texture, int mip)
        {
            var width = Math.Max(1, texture.Width >> mip); var height = Math.Max(1, texture.Height >> mip);
            DDSIO.DXTex.ComputePitch(DDSIO.GetDXGIFormat(texture.Format), width, height, out var rowPitch, out var slicePitch, 0);
            return slicePitch * Math.Max(1, (int)texture.Depth);
        }

        private static int GetMipOffset(Texture texture, int mip)
        {
            var offset = 0; for (var i = 0; i < mip; i++) offset += GetMipSize(texture, i); return offset;
        }

        private static byte[] GetMipBytes(Texture texture, int mip)
        {
            var offset = GetMipOffset(texture, mip); var size = GetMipSize(texture, mip);
            if (texture.Data?.FullData == null || offset + size > texture.Data.FullData.Length) throw new InvalidDataException("Повреждённый DDS mip");
            var result = new byte[size]; Buffer.BlockCopy(texture.Data.FullData, offset, result, 0, size); return result;
        }

        private static void SaveValidated(YtdFile ytd, string outputPath, IEnumerable<string> expectedNames)
        {
            var names = expectedNames.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
            ytd.TextureDict.BuildFromTextureList(GetTextures(ytd));
            File.WriteAllBytes(outputPath, ytd.Save());
            var check = Load(outputPath);
            var actual = GetTextures(check).Select(x => x.Name).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
            if (!names.SequenceEqual(actual, StringComparer.OrdinalIgnoreCase)) { try { File.Delete(outputPath); } catch { } throw new InvalidDataException("Проверка записанного YTD не пройдена. Ожидалось: [" + string.Join(", ", names) + "]; прочитано: [" + string.Join(", ", actual) + "]"); }
        }

        private static YtdFile Load(string inputPath)
        {
            var name = Path.GetFileName(inputPath); var data = File.ReadAllBytes(inputPath);
            RpfResourceFileEntry entry;
            if (data.Length >= 16 && BitConverter.ToUInt32(data, 0) == 0x37435352) { entry = RpfFile.CreateResourceFileEntry(ref data, 0); data = ResourceBuilder.Decompress(data); }
            else entry = new RpfResourceFileEntry();
            entry.Name = name; entry.NameLower = name.ToLowerInvariant(); entry.Path = inputPath;
            entry.NameHash = JenkHash.GenHash(entry.NameLower); entry.ShortNameHash = JenkHash.GenHash(Path.GetFileNameWithoutExtension(entry.NameLower));
            return RpfFile.GetFile<YtdFile>(entry, data) ?? throw new InvalidDataException("YTD не распознан");
        }

        private static Texture Find(YtdFile ytd, string name) => ytd.TextureDict?.Textures?.data_items?
            .FirstOrDefault(x => x != null && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("Текстура не найдена: " + name);

        private static string ExportMip(Texture texture, int mip, string directory, string fileName)
        {
            var width = Math.Max(1, texture.Width >> mip); var height = Math.Max(1, texture.Height >> mip);
            var pixels = DDSIO.GetPixels(texture, mip);
            if (pixels == null || pixels.Length < width * height * 4) return null;
            var path = Path.Combine(directory, fileName);
            using (var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb))
            {
                var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try { Marshal.Copy(pixels, 0, data.Scan0, width * height * 4); } finally { bitmap.UnlockBits(data); }
                bitmap.Save(path, ImageFormat.Png);
            }
            return fileName;
        }

        private static Texture CreateTextureFromImage(string path)
        {
            using (var source = new Bitmap(path))
            using (var bitmap = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb))
            using (var graphics = Graphics.FromImage(bitmap))
            {
                if (source.Width > 16383 || source.Height > 16383) throw new InvalidDataException("Максимальный размер текстуры 16383 px");
                graphics.DrawImage(source, 0, 0, source.Width, source.Height);
                var levels = 1; var levelWidth = source.Width; var levelHeight = source.Height;
                for (; (levelWidth > 1 || levelHeight > 1) && levels < 9; levels++) { levelWidth = Math.Max(1, levelWidth >> 1); levelHeight = Math.Max(1, levelHeight >> 1); }
                var bytes = new List<byte>();
                for (var mip = 0; mip < levels; mip++)
                {
                    var w = Math.Max(1, source.Width >> mip); var h = Math.Max(1, source.Height >> mip);
                    using (var image = new Bitmap(w, h, PixelFormat.Format32bppArgb))
                    using (var g = Graphics.FromImage(image))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.DrawImage(bitmap, 0, 0, w, h);
                        var d = image.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                        try { var row = new byte[w * 4]; for (var y = 0; y < h; y++) { Marshal.Copy(IntPtr.Add(d.Scan0, y * d.Stride), row, 0, row.Length); bytes.AddRange(row); } } finally { image.UnlockBits(d); }
                    }
                }
                return new Texture { Width=(ushort)source.Width, Height=(ushort)source.Height, Depth=1, Levels=(byte)levels, Format=TextureFormat.D3DFMT_A8R8G8B8, Stride=(ushort)(source.Width*4), Data=new TextureData { FullData=bytes.ToArray() } };
            }
        }
    }
}
