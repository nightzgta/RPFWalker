using CodeWalker.GameFiles;
using CodeWalker.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>
    /// Thread-safe in-process YTD loader and BGRA mip/thumbnail decoder.
    /// Avoids spawning external converter processes for read/preview workflows
    /// and guarantees returned WPF BitmapSource instances are frozen.
    /// </summary>
    internal static class YtdTextureDecoder
    {
        public static YtdFile LoadYtd(string inputPath)
        {
            if (string.IsNullOrWhiteSpace(inputPath)) throw new ArgumentNullException(nameof(inputPath));
            var name = Path.GetFileName(inputPath);
            var lower = name.ToLowerInvariant();
            var data = File.ReadAllBytes(inputPath);
            RpfResourceFileEntry entry;
            if (data.Length >= 16 && BitConverter.ToUInt32(data, 0) == 0x37435352)
            {
                entry = RpfFile.CreateResourceFileEntry(ref data, 0);
                data = ResourceBuilder.Decompress(data);
            }
            else
            {
                entry = new RpfResourceFileEntry();
            }

            entry.Name = name;
            entry.NameLower = lower;
            entry.Path = inputPath;
            entry.NameHash = JenkHash.GenHash(lower);
            entry.ShortNameHash = JenkHash.GenHash(Path.GetFileNameWithoutExtension(lower) ?? lower);
            return RpfFile.GetFile<YtdFile>(entry, data) ?? throw new InvalidDataException("YTD не распознан: " + name);
        }

        public static List<Texture> GetTextures(YtdFile ytd)
        {
            return (ytd?.TextureDict?.Textures?.data_items ?? Array.Empty<Texture>())
                .Where(texture => texture != null)
                .OrderBy(texture => GetTextureSortPriority(texture.Name))
                .ThenBy(texture => texture.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static int GetTextureSortPriority(string textureName)
        {
            if (string.IsNullOrWhiteSpace(textureName)) return 1;
            var stem = Path.GetFileNameWithoutExtension(textureName.Trim()).ToLowerInvariant();
            if (string.IsNullOrEmpty(stem)) return 1;

            // Specular / Roughness / Metallic at bottom
            if (stem.EndsWith("_s", StringComparison.Ordinal) ||
                stem.EndsWith("_spec", StringComparison.Ordinal) ||
                stem.EndsWith("_specular", StringComparison.Ordinal) ||
                stem.EndsWith("_rough", StringComparison.Ordinal) ||
                stem.EndsWith("_roughness", StringComparison.Ordinal) ||
                stem.EndsWith("_metal", StringComparison.Ordinal) ||
                stem.EndsWith("_metallic", StringComparison.Ordinal) ||
                stem.EndsWith("_gloss", StringComparison.Ordinal) ||
                stem.Contains("_spec_", StringComparison.Ordinal) ||
                stem.Contains("specular", StringComparison.Ordinal))
            {
                return 4;
            }

            // Normal / Bump right above Specular
            if (stem.EndsWith("_n", StringComparison.Ordinal) ||
                stem.EndsWith("_nrm", StringComparison.Ordinal) ||
                stem.EndsWith("_normal", StringComparison.Ordinal) ||
                stem.EndsWith("_bump", StringComparison.Ordinal) ||
                stem.EndsWith("_bmp", StringComparison.Ordinal) ||
                stem.Contains("_normal_", StringComparison.Ordinal) ||
                stem.Contains("normalmap", StringComparison.Ordinal) ||
                stem.Contains("bumpmap", StringComparison.Ordinal) ||
                stem.Contains("_bump_", StringComparison.Ordinal) ||
                stem.Contains("_nrm_", StringComparison.Ordinal))
            {
                return 3;
            }

            // Utility / Mask / Detail / Emissive / AO / Env
            if (stem.EndsWith("_m", StringComparison.Ordinal) ||
                stem.EndsWith("_mask", StringComparison.Ordinal) ||
                stem.EndsWith("_ao", StringComparison.Ordinal) ||
                stem.EndsWith("_e", StringComparison.Ordinal) ||
                stem.EndsWith("_emissive", StringComparison.Ordinal) ||
                stem.EndsWith("_detail", StringComparison.Ordinal) ||
                stem.EndsWith("_env", StringComparison.Ordinal) ||
                stem.EndsWith("_tint", StringComparison.Ordinal) ||
                stem.EndsWith("_pal", StringComparison.Ordinal) ||
                stem.EndsWith("_palette", StringComparison.Ordinal) ||
                stem.Contains("_mask", StringComparison.Ordinal) ||
                stem.Contains("emissive", StringComparison.Ordinal) ||
                stem.Contains("detail", StringComparison.Ordinal))
            {
                return 2;
            }

            // Diffuse / Albedo / Color always first
            if (stem.EndsWith("_d", StringComparison.Ordinal) ||
                stem.EndsWith("_diff", StringComparison.Ordinal) ||
                stem.EndsWith("_diffuse", StringComparison.Ordinal) ||
                stem.EndsWith("_albedo", StringComparison.Ordinal) ||
                stem.EndsWith("_basecolor", StringComparison.Ordinal) ||
                stem.EndsWith("_col", StringComparison.Ordinal) ||
                stem.EndsWith("_color", StringComparison.Ordinal) ||
                stem.EndsWith("_colour", StringComparison.Ordinal) ||
                stem.EndsWith("_c", StringComparison.Ordinal) ||
                stem.EndsWith("_a", StringComparison.Ordinal) ||
                stem.Contains("_diff_", StringComparison.Ordinal) ||
                stem.Contains("_diff", StringComparison.Ordinal) ||
                stem.Contains("_diffuse", StringComparison.Ordinal) ||
                stem.Contains("albedo", StringComparison.Ordinal) ||
                stem.Contains("basecolor", StringComparison.Ordinal) ||
                stem.Contains("colour", StringComparison.Ordinal) ||
                stem.Contains("_color", StringComparison.Ordinal))
            {
                return 0;
            }

            return 1;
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
                {
                    chosen = mip;
                }
                else
                {
                    break;
                }
            }
            return chosen;
        }

        public static BitmapSource DecodeMipBitmap(Texture texture, int requestedMip, out int actualMip)
        {
            actualMip = 0;
            if (texture == null) throw new ArgumentNullException(nameof(texture));
            var pixels = DecodeMipPixelsWithFallback(texture, requestedMip, out actualMip, out var width, out var height);
            if (pixels == null)
            {
                throw new InvalidDataException("Не удалось декодировать текстуру " + (texture.Name ?? "(unnamed)"));
            }

            return CreateFrozenBitmap(pixels, width, height);
        }

        public static BitmapSource DecodeThumbnailBitmap(Texture texture, int targetSize, bool padToSquare, out int usedMip)
        {
            usedMip = 0;
            if (texture == null) throw new ArgumentNullException(nameof(texture));
            if (targetSize < 16 || targetSize > 512) throw new ArgumentOutOfRangeException(nameof(targetSize));

            var preferredMip = SelectThumbnailMip(texture, targetSize);
            var pixels = DecodeMipPixelsWithFallback(texture, preferredMip, out usedMip, out var srcW, out var srcH);
            if (pixels == null)
            {
                throw new InvalidDataException("Не удалось декодировать текстуру для миниатюры");
            }

            var scale = Math.Min((double)targetSize / srcW, (double)targetSize / srcH);
            var dstW = Math.Max(1, Math.Min(targetSize, (int)Math.Round(srcW * scale)));
            var dstH = Math.Max(1, Math.Min(targetSize, (int)Math.Round(srcH * scale)));

            byte[] resized;
            if (dstW == srcW && dstH == srcH)
            {
                resized = pixels;
            }
            else
            {
                resized = ResizeBgraBilinear(pixels, srcW, srcH, dstW, dstH);
            }

            if (!padToSquare || (dstW == targetSize && dstH == targetSize))
            {
                return CreateFrozenBitmap(resized, dstW, dstH);
            }

            var canvas = new byte[targetSize * targetSize * 4];
            var offsetX = (targetSize - dstW) / 2;
            var offsetY = (targetSize - dstH) / 2;
            var rowBytes = dstW * 4;
            var dstStride = targetSize * 4;
            for (var y = 0; y < dstH; y++)
            {
                Buffer.BlockCopy(resized, y * rowBytes, canvas, (offsetY + y) * dstStride + offsetX * 4, rowBytes);
            }
            return CreateFrozenBitmap(canvas, targetSize, targetSize);
        }

        public static BitmapSource ApplyChannelFilter(BitmapSource source, string channel)
        {
            if (source == null) return null;
            if (string.IsNullOrEmpty(channel) || string.Equals(channel, "RGBA", StringComparison.OrdinalIgnoreCase))
            {
                return source;
            }

            BitmapSource converted = source.Format == PixelFormats.Bgra32
                ? source
                : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

            var width = converted.PixelWidth;
            var height = converted.PixelHeight;
            var stride = width * 4;
            var pixels = new byte[stride * height];
            converted.CopyPixels(pixels, stride, 0);

            if (string.Equals(channel, "RGB", StringComparison.OrdinalIgnoreCase))
            {
                for (var i = 0; i < pixels.Length; i += 4)
                {
                    pixels[i + 3] = 255;
                }
            }
            else
            {
                var offset = string.Equals(channel, "R", StringComparison.OrdinalIgnoreCase) ? 2 :
                    string.Equals(channel, "G", StringComparison.OrdinalIgnoreCase) ? 1 :
                    string.Equals(channel, "B", StringComparison.OrdinalIgnoreCase) ? 0 : 3;
                for (var i = 0; i < pixels.Length; i += 4)
                {
                    var v = pixels[i + offset];
                    pixels[i] = v;
                    pixels[i + 1] = v;
                    pixels[i + 2] = v;
                    pixels[i + 3] = 255;
                }
            }

            var result = BitmapSource.Create(width, height, converted.DpiX > 0 ? converted.DpiX : 96, converted.DpiY > 0 ? converted.DpiY : 96, PixelFormats.Bgra32, null, pixels, stride);
            result.Freeze();
            return result;
        }

        public static void SaveBitmapAsPng(BitmapSource bitmap, string outputPath)
        {
            if (bitmap == null) throw new ArgumentNullException(nameof(bitmap));
            if (string.IsNullOrWhiteSpace(outputPath)) throw new ArgumentNullException(nameof(outputPath));
            var fullPath = Path.GetFullPath(outputPath);
            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            var tempPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                {
                    encoder.Save(stream);
                }
                File.Move(tempPath, fullPath, true);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }

        public static Texture SelectBestThumbnailTexture(YtdFile ytd)
        {
            return GetTextures(ytd)
                .OrderByDescending(GetThumbnailScore)
                .ThenBy(texture => texture.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }

        public static bool TryCreateAndSaveThumbnail(string ytdPath, string outputPath, int size, out BitmapSource thumbnail, out int usedMip)
        {
            thumbnail = null;
            usedMip = 0;
            try
            {
                var ytd = LoadYtd(ytdPath);
                var texture = SelectBestThumbnailTexture(ytd);
                if (texture == null) return false;
                thumbnail = DecodeThumbnailBitmap(texture, size, padToSquare: true, out usedMip);
                if (!string.IsNullOrWhiteSpace(outputPath))
                {
                    SaveBitmapAsPng(thumbnail, outputPath);
                }
                return true;
            }
            catch
            {
                thumbnail = null;
                usedMip = 0;
                return false;
            }
        }

        public static bool TryExportPrimaryDiffusePng(string ytdPath, string outputPath)
        {
            try
            {
                var ytd = LoadYtd(ytdPath);
                var texture = SelectBestThumbnailTexture(ytd) ?? GetTextures(ytd).FirstOrDefault();
                if (texture == null) return false;
                var bitmap = DecodeMipBitmap(texture, 0, out _);
                SaveBitmapAsPng(bitmap, outputPath);
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static byte[] DecodeMipPixels(Texture texture, int requestedMip)
        {
            return DecodeMipPixelsWithFallback(texture, requestedMip, out _, out _, out _);
        }

        private static bool TryComputeMipRange(Texture texture, int clampedMip, out int offset, out int length, out int mipW, out int mipH)
        {
            offset = 0;
            length = 0;
            mipW = Math.Max(1, (int)texture.Width);
            mipH = Math.Max(1, (int)texture.Height);
            var fmt = (uint)texture.Format;
            var curOffset = 0L;
            var div = 1;
            for (var i = 0; i <= clampedMip; i++)
            {
                var w = Math.Max(1, (int)texture.Width / div);
                var h = Math.Max(1, (int)texture.Height / div);
                long sliceBytes;
                switch (fmt)
                {
                    case 0x31545844u: // DXT1
                    case 0x31495441u: // ATI1 (BC4)
                        sliceBytes = (long)Math.Max(1, (w + 3) / 4) * Math.Max(1, (h + 3) / 4) * 8L;
                        break;
                    case 0x33545844u: // DXT3
                    case 0x35545844u: // DXT5
                    case 0x32495441u: // ATI2 (BC5)
                    case 0x20374342u: // BC7
                        sliceBytes = (long)Math.Max(1, (w + 3) / 4) * Math.Max(1, (h + 3) / 4) * 16L;
                        break;
                    case 21u: // A8R8G8B8
                    case 22u: // X8R8G8B8
                    case 32u: // A8B8G8R8
                        sliceBytes = (long)w * h * 4L;
                        break;
                    case 25u: // A1R5G5B5
                        sliceBytes = (long)w * h * 2L;
                        break;
                    case 28u: // A8
                    case 50u: // L8
                        sliceBytes = (long)w * h;
                        break;
                    default:
                        return false;
                }
                if (i == clampedMip)
                {
                    if (curOffset > int.MaxValue || sliceBytes > int.MaxValue) return false;
                    offset = (int)curOffset;
                    length = (int)sliceBytes;
                    mipW = w;
                    mipH = h;
                    return true;
                }
                curOffset += sliceBytes;
                div *= 2;
            }
            return false;
        }

        private static byte[] DecodeMipPixelsWithFallback(Texture texture, int requestedMip, out int actualMip, out int width, out int height)
        {
            var maxMip = Math.Max(0, Math.Max(1, (int)texture.Levels) - 1);
            var startMip = Math.Clamp(requestedMip, 0, maxMip);
            var fullData = texture.Data?.FullData;
            for (var mip = startMip; mip >= 0; mip--)
            {
                var w = Math.Max(1, (int)texture.Width >> mip);
                var h = Math.Max(1, (int)texture.Height >> mip);
                var expectedBytes = w * h * 4;
                try
                {
                    if (fullData != null && TryComputeMipRange(texture, mip, out var mipOffset, out var mipLen, out var exactW, out var exactH)
                        && (long)mipOffset + mipLen <= fullData.LongLength)
                    {
                        var nativeDst = new byte[exactW * exactH * 4];
                        if (RpfNativeBridge.TryDecodeTextureBgra((uint)texture.Format, fullData.AsSpan(mipOffset, mipLen), exactW, exactH, nativeDst))
                        {
                            actualMip = mip;
                            width = exactW;
                            height = exactH;
                            return nativeDst;
                        }
                    }

                    var pixels = DDSIO.GetPixels(texture, mip);
                    if (pixels != null && pixels.Length >= expectedBytes)
                    {
                        actualMip = mip;
                        width = w;
                        height = h;
                        return pixels;
                    }
                }
                catch
                {
                    // Fall back toward mip 0 if a lower mip level is missing or malformed.
                }
            }

            actualMip = 0;
            width = 0;
            height = 0;
            return null;
        }

        private static BitmapSource CreateFrozenBitmap(byte[] bgraPixels, int width, int height)
        {
            var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bgraPixels, width * 4);
            bitmap.Freeze();
            return bitmap;
        }

        private static byte[] ResizeBgraBilinear(byte[] src, int srcW, int srcH, int dstW, int dstH)
        {
            var dst = new byte[dstW * dstH * 4];
            if (RpfNativeBridge.TryResizeBgra(src, srcW, srcH, dst, dstW, dstH))
            {
                return dst;
            }
            var srcStride = srcW * 4;
            var dstStride = dstW * 4;

            if (dstW == 1 || dstH == 1 || srcW == 1 || srcH == 1)
            {
                for (var y = 0; y < dstH; y++)
                {
                    var sy = Math.Min(srcH - 1, (int)((y + 0.5) * srcH / dstH));
                    for (var x = 0; x < dstW; x++)
                    {
                        var sx = Math.Min(srcW - 1, (int)((x + 0.5) * srcW / dstW));
                        var si = sy * srcStride + sx * 4;
                        var di = y * dstStride + x * 4;
                        dst[di] = src[si];
                        dst[di + 1] = src[si + 1];
                        dst[di + 2] = src[si + 2];
                        dst[di + 3] = src[si + 3];
                    }
                }
                return dst;
            }

            var xRatio = (double)(srcW - 1) / Math.Max(1, dstW - 1);
            var yRatio = (double)(srcH - 1) / Math.Max(1, dstH - 1);
            for (var y = 0; y < dstH; y++)
            {
                var gy = y * yRatio;
                var y0 = (int)gy;
                var y1 = Math.Min(srcH - 1, y0 + 1);
                var fy = gy - y0;
                var row0 = y0 * srcStride;
                var row1 = y1 * srcStride;
                var dstRow = y * dstStride;

                for (var x = 0; x < dstW; x++)
                {
                    var gx = x * xRatio;
                    var x0 = (int)gx;
                    var x1 = Math.Min(srcW - 1, x0 + 1);
                    var fx = gx - x0;

                    var c00 = row0 + x0 * 4;
                    var c10 = row0 + x1 * 4;
                    var c01 = row1 + x0 * 4;
                    var c11 = row1 + x1 * 4;
                    var w00 = (1.0 - fx) * (1.0 - fy);
                    var w10 = fx * (1.0 - fy);
                    var w01 = (1.0 - fx) * fy;
                    var w11 = fx * fy;

                    var di = dstRow + x * 4;
                    for (var ch = 0; ch < 4; ch++)
                    {
                        var value = src[c00 + ch] * w00 + src[c10 + ch] * w10 + src[c01 + ch] * w01 + src[c11 + ch] * w11;
                        dst[di + ch] = (byte)Math.Clamp((int)Math.Round(value), 0, 255);
                    }
                }
            }
            return dst;
        }

        private static long GetThumbnailScore(Texture texture)
        {
            var priority = GetTextureSortPriority(texture?.Name);
            long area = Math.Max(1L, (long)(texture?.Width ?? 1) * (texture?.Height ?? 1));
            return ((long)(4 - priority) << 50) + area;
        }
    }
}
