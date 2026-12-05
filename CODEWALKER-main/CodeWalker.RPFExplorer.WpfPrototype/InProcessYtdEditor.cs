using CodeWalker.GameFiles;
using CodeWalker.Utils;
using CodeWalker.ModernImaging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>
    /// Fast in-process YTD editor and TextureLab DDS encoder powered by Rust (texenc).
    /// Avoids spawning CodeWalker.ModelConverter.exe for YTD mutations and TextureLab copy/resize.
    /// </summary>
    internal static class InProcessYtdEditor
    {
        public static bool TryExecute(string command, string[] args, string outputPath)
        {
            if (!RpfNativeBridge.IsAvailable) return false;
            try
            {
                switch (command)
                {
                    case "--replace-texture":
                        if (args.Length < 3) return false;
                        ReplaceTexture(args[0], args[1], args[2], outputPath);
                        return true;
                    case "--add-texture":
                        if (args.Length < 3) return false;
                        AddTexture(args[0], args[1], args[2], outputPath);
                        return true;
                    case "--delete-texture":
                        if (args.Length < 2) return false;
                        DeleteTexture(args[0], args[1], outputPath);
                        return true;
                    case "--rename-texture":
                        if (args.Length < 3) return false;
                        RenameTexture(args[0], args[1], args[2], outputPath);
                        return true;
                    case "--texture-properties":
                        if (args.Length < 5 || !int.TryParse(args[3], out var mipLevels)) return false;
                        UpdateProperties(args[0], args[1], args[4], mipLevels, args[2], outputPath);
                        return true;
                    default:
                        return false;
                }
            }
            catch (DllNotFoundException)
            {
                return false;
            }
            catch (EntryPointNotFoundException)
            {
                return false;
            }
        }

        public static bool TryProcessTextureLab(
            string inputPath,
            string outputPath,
            string operation,
            int width,
            int height,
            string formatTag)
        {
            if (!RpfNativeBridge.IsAvailable) return false;
            var op = (operation ?? string.Empty).ToLowerInvariant();
            if (op != "copy" && op != "resize") return false;

            var dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var (bgra, srcW, srcH) = LoadImageAsBgra(inputPath);
            if (op == "resize")
            {
                int targetW = Math.Max(1, width);
                int targetH = height > 0
                    ? height
                    : Math.Max(1, (int)Math.Round((double)srcH * targetW / Math.Max(1, srcW)));
                if (targetW != srcW || targetH != srcH)
                {
                    var resized = new byte[checked(targetW * targetH * 4)];
                    if (!RpfNativeBridge.TryResizeBgra(bgra, srcW, srcH, resized, targetW, targetH))
                    {
                        return false;
                    }
                    bgra = resized;
                    srcW = targetW;
                    srcH = targetH;
                }
            }

            if (outputPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                RasterImage.WriteBgraPng(outputPath, bgra, srcW, srcH);
                return true;
            }

            var texFormat = ParseEditableFormatOrDefault(formatTag, TextureFormat.D3DFMT_DXT5);
            var tex = BuildTextureFromBgra(null, bgra, srcW, srcH, texFormat, 9, fitToPowerOfTwo: true);
            File.WriteAllBytes(outputPath, DDSIO.GetDDSFile(tex));
            return true;
        }

        public static void ReplaceTexture(string inputPath, string textureName, string replacementPath, string outputPath)
        {
            var ytd = YtdTextureDecoder.LoadYtd(inputPath);
            var textures = YtdTextureDecoder.GetTextures(ytd);
            var current = Find(textures, textureName);

            Texture replacement;
            if (replacementPath.EndsWith(".dds", StringComparison.OrdinalIgnoreCase))
            {
                replacement = DDSIO.GetTexture(File.ReadAllBytes(replacementPath))
                    ?? throw new InvalidDataException("Не удалось прочитать DDS: " + replacementPath);
            }
            else
            {
                var appSettings = ExplorerSettings.Current;
                var (bgra, w, h) = LoadImageAsBgra(replacementPath);
                TextureFormat targetFormat;
                if (string.Equals(appSettings.TextureDefaultFormat, "Preserve", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(appSettings.TextureDefaultFormat))
                    targetFormat = IsRustEncodableFormat(current.Format) ? current.Format : TextureFormat.D3DFMT_DXT5;
                else
                    targetFormat = ParseEditableFormatOrDefault(appSettings.TextureDefaultFormat, TextureFormat.D3DFMT_DXT5);
                var maxMips = Math.Clamp(Math.Max((int)current.Levels, appSettings.TextureMaxMipLevels), 1, 12);
                replacement = BuildTextureFromBgra(current.Name, bgra, w, h, targetFormat, maxMips, fitToPowerOfTwo: appSettings.TextureFitPowerOfTwo && targetFormat != TextureFormat.D3DFMT_A8R8G8B8);
            }

            replacement.Name = current.Name;
            replacement.NameHash = current.NameHash;
            replacement.Usage = current.Usage;
            replacement.UsageFlags = current.UsageFlags;
            replacement.Unknown_32h = current.Unknown_32h;
            textures[textures.IndexOf(current)] = replacement;
            SaveValidated(ytd, textures, outputPath, textures.Select(t => t.Name));
        }

        public static void AddTexture(string inputPath, string replacementPath, string textureName, string outputPath)
        {
            var ytd = YtdTextureDecoder.LoadYtd(inputPath);
            var textures = YtdTextureDecoder.GetTextures(ytd);
            if (textures.Any(x => string.Equals(x.Name, textureName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Текстура уже существует: " + textureName);

            Texture texture;
            if (replacementPath.EndsWith(".dds", StringComparison.OrdinalIgnoreCase))
            {
                texture = DDSIO.GetTexture(File.ReadAllBytes(replacementPath))
                    ?? throw new InvalidDataException("Не удалось прочитать DDS: " + replacementPath);
            }
            else
            {
                var appSettings = ExplorerSettings.Current;
                var (bgra, w, h) = LoadImageAsBgra(replacementPath);
                var targetFormat = ParseEditableFormatOrDefault(appSettings.TextureDefaultFormat, TextureFormat.D3DFMT_DXT5);
                var maxMips = Math.Clamp(appSettings.TextureMaxMipLevels, 1, 12);
                texture = BuildTextureFromBgra(textureName, bgra, w, h, targetFormat, maxMips, fitToPowerOfTwo: appSettings.TextureFitPowerOfTwo && targetFormat != TextureFormat.D3DFMT_A8R8G8B8);
            }

            SetName(texture, textureName);
            textures.Add(texture);
            SaveValidated(ytd, textures, outputPath, textures.Select(t => t.Name));
        }

        public static void DeleteTexture(string inputPath, string textureName, string outputPath)
        {
            var ytd = YtdTextureDecoder.LoadYtd(inputPath);
            var textures = YtdTextureDecoder.GetTextures(ytd);
            var current = Find(textures, textureName);
            textures.Remove(current);
            SaveValidated(ytd, textures, outputPath, textures.Select(t => t.Name));
        }

        public static void RenameTexture(string inputPath, string textureName, string newName, string outputPath)
        {
            if (string.IsNullOrWhiteSpace(newName) || newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidDataException("Недопустимое имя текстуры");
            var ytd = YtdTextureDecoder.LoadYtd(inputPath);
            var textures = YtdTextureDecoder.GetTextures(ytd);
            if (textures.Any(x => !string.Equals(x.Name, textureName, StringComparison.OrdinalIgnoreCase) && string.Equals(x.Name, newName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Текстура уже существует: " + newName);
            SetName(Find(textures, textureName), newName.Trim());
            SaveValidated(ytd, textures, outputPath, textures.Select(t => t.Name));
        }

        public static void UpdateProperties(string inputPath, string textureName, string usageName, int mipLevels, string formatName, string outputPath)
        {
            var ytd = YtdTextureDecoder.LoadYtd(inputPath);
            var textures = YtdTextureDecoder.GetTextures(ytd);
            var current = Find(textures, textureName);
            if (!Enum.TryParse(usageName, true, out TextureUsage usage))
                throw new InvalidDataException("Неизвестный usage: " + usageName);
            var targetFormat = ParseEditableFormat(formatName);
            if (mipLevels < 1 || mipLevels > 16)
                throw new InvalidDataException("Количество mip должно быть от 1 до 16");

            var replacement = current;
            if (current.Format != targetFormat || current.Levels != mipLevels)
            {
                var bgra = YtdTextureDecoder.DecodeMipPixels(current, 0)
                    ?? throw new InvalidDataException("Не удалось декодировать исходную текстуру.");
                replacement = BuildTextureFromBgra(current.Name, bgra, current.Width, current.Height, targetFormat, mipLevels, fitToPowerOfTwo: false);
                replacement.UsageFlags = current.UsageFlags;
                replacement.Unknown_32h = current.Unknown_32h;
                textures[textures.IndexOf(current)] = replacement;
            }
            replacement.Usage = usage;
            SaveValidated(ytd, textures, outputPath, textures.Select(t => t.Name));

            var check = Find(YtdTextureDecoder.GetTextures(YtdTextureDecoder.LoadYtd(outputPath)), textureName);
            if (check.Format != targetFormat || check.Levels != replacement.Levels || check.Usage != usage)
                throw new InvalidDataException("Проверка параметров записанной текстуры не пройдена");
        }

        private static Texture BuildTextureFromBgra(
            string name,
            byte[] bgra,
            int width,
            int height,
            TextureFormat targetFormat,
            int maxMips,
            bool fitToPowerOfTwo)
        {
            const int MaxDim = 16383;
            int w = width;
            int h = height;
            byte[] src = bgra;

            if (fitToPowerOfTwo && (!IsPow2(w) || !IsPow2(h)))
            {
                int pw = NearestPow2(w, MaxDim);
                int ph = NearestPow2(h, MaxDim);
                var scaled = new byte[checked(pw * ph * 4)];
                if (!RpfNativeBridge.TryResizeBgra(src, w, h, scaled, pw, ph))
                    throw new InvalidOperationException("Не удалось масштабировать текстуру в POT.");
                src = scaled;
                w = pw;
                h = ph;
            }
            if (w < 1 || h < 1 || w > MaxDim || h > MaxDim)
                throw new NotSupportedException($"Размер текстуры {w}x{h} вне допустимого диапазона 1..{MaxDim}.");

            if (!RpfNativeBridge.TryEncodeMipChainBgra((uint)targetFormat, src, w, h, maxMips, out var payload, out var actualLevels))
                throw new InvalidOperationException($"Rust-энкодер не поддержал формат {targetFormat} ({w}x{h}).");

            var dxgiFormat = DDSIO.GetDXGIFormat(targetFormat);
            DDSIO.DXTex.ComputePitch(dxgiFormat, w, h, out _, out var level0SlicePitch, 0);

            var texture = new Texture
            {
                Name = name,
                Width = (ushort)w,
                Height = (ushort)h,
                Depth = 1,
                Levels = (byte)actualLevels,
                Format = targetFormat,
                Stride = (ushort)(level0SlicePitch / h),
                Data = new TextureData { FullData = payload }
            };
            if (!string.IsNullOrEmpty(name))
            {
                var key = name.ToLowerInvariant();
                texture.NameHash = JenkHash.GenHash(key);
                JenkIndex.Ensure(key);
            }
            return texture;
        }

        private static (byte[] Bgra, int Width, int Height) LoadImageAsBgra(string path)
        {
            if (path.EndsWith(".dds", StringComparison.OrdinalIgnoreCase))
            {
                var tex = DDSIO.GetTexture(File.ReadAllBytes(path))
                    ?? throw new InvalidDataException("Не удалось прочитать DDS: " + path);
                var px = YtdTextureDecoder.DecodeMipPixels(tex, 0)
                    ?? throw new InvalidDataException("Не удалось декодировать DDS: " + path);
                return (px, tex.Width, tex.Height);
            }
            return RasterImage.ReadBgra(path);
        }

        private static bool IsPow2(int v) => v > 0 && (v & (v - 1)) == 0;

        private static int NearestPow2(int value, int maxDim)
        {
            if (value < 1) return 1;
            int lower = 1;
            while ((lower << 1) <= value && (lower << 1) <= maxDim) lower <<= 1;
            int upper = (lower << 1) <= maxDim ? (lower << 1) : lower;
            return (value - lower) < (upper - value) ? lower : upper;
        }

        private static bool IsRustEncodableFormat(TextureFormat fmt) => fmt switch
        {
            TextureFormat.D3DFMT_DXT1 or TextureFormat.D3DFMT_DXT3 or TextureFormat.D3DFMT_DXT5
            or TextureFormat.D3DFMT_ATI1 or TextureFormat.D3DFMT_ATI2 or TextureFormat.D3DFMT_BC7
            or TextureFormat.D3DFMT_A8R8G8B8 => true,
            _ => false
        };

        private static TextureFormat ParseEditableFormatOrDefault(string value, TextureFormat fallback)
        {
            if (string.Equals(value, "DXT1", StringComparison.OrdinalIgnoreCase)) return TextureFormat.D3DFMT_DXT1;
            if (string.Equals(value, "DXT3", StringComparison.OrdinalIgnoreCase)) return TextureFormat.D3DFMT_DXT3;
            if (string.Equals(value, "DXT5", StringComparison.OrdinalIgnoreCase)) return TextureFormat.D3DFMT_DXT5;
            if (string.Equals(value, "BC7", StringComparison.OrdinalIgnoreCase)) return TextureFormat.D3DFMT_BC7;
            if (string.Equals(value, "A8R8G8B8", StringComparison.OrdinalIgnoreCase)) return TextureFormat.D3DFMT_A8R8G8B8;
            return fallback;
        }

        private static TextureFormat ParseEditableFormat(string value)
        {
            if (string.Equals(value, "DXT1", StringComparison.OrdinalIgnoreCase)) return TextureFormat.D3DFMT_DXT1;
            if (string.Equals(value, "DXT3", StringComparison.OrdinalIgnoreCase)) return TextureFormat.D3DFMT_DXT3;
            if (string.Equals(value, "DXT5", StringComparison.OrdinalIgnoreCase)) return TextureFormat.D3DFMT_DXT5;
            if (string.Equals(value, "BC7", StringComparison.OrdinalIgnoreCase)) return TextureFormat.D3DFMT_BC7;
            if (string.Equals(value, "A8R8G8B8", StringComparison.OrdinalIgnoreCase)) return TextureFormat.D3DFMT_A8R8G8B8;
            throw new NotSupportedException("Для безопасной перекодировки доступны DXT1, DXT3, DXT5, BC7 и A8R8G8B8");
        }

        private static void SaveValidated(YtdFile ytd, List<Texture> textures, string outputPath, IEnumerable<string> expectedNames)
        {
            var expected = expectedNames.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
            ytd.TextureDict.BuildFromTextureList(textures);
            File.WriteAllBytes(outputPath, ytd.Save());
            var check = YtdTextureDecoder.LoadYtd(outputPath);
            var actual = YtdTextureDecoder.GetTextures(check).Select(x => x.Name).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
            if (!expected.SequenceEqual(actual, StringComparer.OrdinalIgnoreCase))
            {
                try { File.Delete(outputPath); } catch { }
                throw new InvalidDataException("Проверка записанного YTD не пройдена.");
            }
        }

        private static Texture Find(IEnumerable<Texture> textures, string name) =>
            textures.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("Текстура не найдена: " + name);

        private static void SetName(Texture texture, string name)
        {
            texture.Name = name;
            var key = name.ToLowerInvariant();
            texture.NameHash = JenkHash.GenHash(key);
            JenkIndex.Ensure(key);
        }
    }
}
