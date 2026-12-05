using System;
using System.Collections.Generic;
using CodeWalker.GameFiles;
using CodeWalker.Localization;
using CodeWalker.Utils;
#if RPF_MODERN_IMAGING
using CodeWalker.ModernImaging;
#else
using SixLabors.ImageSharp;
using Rgba32 = SixLabors.ImageSharp.PixelFormats.Rgba32;
using RasterImage = SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>;
#endif

namespace CodeWalker.Tools
{
    /// <summary>
    /// Bridges <see cref="TextureLab"/>'s pure image maths to CodeWalker's texture types: turns
    /// pixels into a game <see cref="Texture"/> (block compressed or uncompressed) and back.
    ///
    /// The block-compressed path is the alternative to YtdForm's CreateA8R8G8B8TextureFromImage,
    /// and follows the same conventions: mip chain in Data.FullData, level 0 first.
    /// </summary>
    public static class TextureLabDds
    {
        //Width/Height/Stride are ushort in the RPF texture header, and the uncompressed stride is
        //width*4. Anything from 16384 px wide overflows it (16384*4 = 65536 -> wraps to 0), producing
        //a texture whose declared row pitch is zero - it reads back as garbage with no error anywhere.
        public const int MaxTextureDimension = 16383;

        public const int DefaultMipLevels = 9;

        public static bool IsPowerOfTwo(int value)
        {
            return (value > 0) && ((value & (value - 1)) == 0);
        }

        /// <summary>
        /// Nearest power of two on each side, capped so the result still fits the ushort header fields.
        /// </summary>
        public static void PowerOfTwoSize(int width, int height, out int potWidth, out int potHeight)
        {
            potWidth = NearestPowerOfTwo(width);
            potHeight = NearestPowerOfTwo(height);
        }

        private static int NearestPowerOfTwo(int value)
        {
            if (value < 1) return 1;
            int lower = 1;
            while ((lower << 1) <= value && (lower << 1) <= MaxTextureDimension) lower <<= 1;
            int upper = (lower << 1) <= MaxTextureDimension ? (lower << 1) : lower;
            return ((value - lower) < (upper - value)) ? lower : upper;
        }

        /// <summary>
        /// Builds a game texture from pixels. Dxt1/Dxt3/Dxt5 get a real block-compressed mip chain,
        /// A8R8G8B8 the uncompressed BGRA layout the legacy importers use.
        /// </summary>
        public static Texture CreateTexture(string name, RasterImage image, TextureLabFormat format,
            int maxMipLevels = DefaultMipLevels, bool fitToPowerOfTwo = true)
        {
            if (image == null) throw new ArgumentNullException(nameof(image));

            //TextureData.Read sizes every mip as "previous / 4", which only holds when the surface is
            //power-of-two: a 1254x1254 DXT5 declares 2103365 bytes but really carries 2104672, and the
            //texture reads back shifted after an RPF round trip. Scaling to the nearest power of two
            //keeps the declared and real payload in step.
            var source = image;
            var scaled = false;
            if (fitToPowerOfTwo && (!IsPowerOfTwo(image.Width) || !IsPowerOfTwo(image.Height)))
            {
                int potWidth, potHeight;
                PowerOfTwoSize(image.Width, image.Height, out potWidth, out potHeight);
                source = TextureLab.ResizeBox(image, potWidth, potHeight);
                scaled = true;
            }

            try
            {
                return CreateTextureCore(name, source, format, maxMipLevels);
            }
            finally
            {
                if (scaled) source.Dispose();
            }
        }

        private static Texture CreateTextureCore(string name, RasterImage image, TextureLabFormat format,
            int maxMipLevels)
        {
            int width = image.Width, height = image.Height;
            if ((width < 1) || (height < 1))
            {
                throw new ArgumentException("Image has no pixels.", nameof(image));
            }
            if ((width > MaxTextureDimension) || (height > MaxTextureDimension))
            {
                throw new NotSupportedException(string.Format(UiText.T("texture.import.tooLarge",
                    "Изображение {0}x{1} слишком большое для импорта: максимум {2} пикселей по стороне."),
                    width, height, MaxTextureDimension));
            }

            var textureFormat = ToTextureFormat(format);
            var dxgiFormat = DDSIO.GetDXGIFormat(textureFormat);
            var levels = MipLevelCount(width, height, format, maxMipLevels);

            var data = new List<byte>();
            for (int mip = 0; mip < levels; mip++)
            {
                int w = Math.Max(width >> mip, 1);
                int h = Math.Max(height >> mip, 1);

                var level = (mip == 0) ? image : TextureLab.ResizeBox(image, w, h);
                try
                {
                    var payload = (format == TextureLabFormat.A8R8G8B8)
                        ? GetBgraBytes(level)
                        : TextureLab.EncodeBlockCompressed(level, format);

                    int rowPitch, slicePitch;
                    DDSIO.DXTex.ComputePitch(dxgiFormat, w, h, out rowPitch, out slicePitch, 0);
                    if (payload.Length != slicePitch)
                    {
                        //A mip of the wrong size silently shifts every following level, so refuse
                        //to hand back a texture that DDSIO would then read past the end of.
                        throw new InvalidOperationException("Mip " + mip + " encoded to " + payload.Length
                            + " bytes, expected " + slicePitch + ".");
                    }

                    data.AddRange(payload);
                }
                finally
                {
                    if (!ReferenceEquals(level, image)) level.Dispose();
                }
            }

            int level0RowPitch, level0SlicePitch;
            DDSIO.DXTex.ComputePitch(dxgiFormat, width, height, out level0RowPitch, out level0SlicePitch, 0);

            var texture = new Texture
            {
                Name = name,
                Width = (ushort)width,
                Height = (ushort)height,
                Depth = 1,
                Levels = (byte)levels,
                Format = textureFormat,
                //Stride is bytes per surface row, i.e. slicePitch/height - for a BC texture that is
                //width/2 (Dxt1) or width (Dxt3/Dxt5), not width*4. DDSIO.GetTexture derives it the
                //same way, so DDS import and this path agree.
                Stride = (ushort)(level0SlicePitch / height),
                Data = new TextureData { FullData = data.ToArray() }
            };

            if (!string.IsNullOrEmpty(name))
            {
                var key = name.ToLowerInvariant();
                texture.NameHash = JenkHash.GenHash(key);
                JenkIndex.Ensure(key);
            }

            return texture;
        }

        /// <summary>
        /// A complete .dds file - header plus the same mip chain <see cref="CreateTexture"/> builds.
        /// </summary>
        public static byte[] BuildDdsFile(RasterImage image, TextureLabFormat format,
            int maxMipLevels = DefaultMipLevels)
        {
            return DDSIO.GetDDSFile(CreateTexture(null, image, format, maxMipLevels));
        }

        /// <summary>
        /// Decodes a game texture's top mip level back to pixels.
        /// </summary>
        public static RasterImage ToImage(Texture texture)
        {
            if (texture == null) throw new ArgumentNullException(nameof(texture));
            if ((texture.Data == null) || (texture.Data.FullData == null))
            {
                throw new ArgumentException("Texture has no data.", nameof(texture));
            }

            int w = texture.Width, h = texture.Height;
            if ((w < 1) || (h < 1))
            {
                throw new ArgumentException("Texture has invalid dimensions.", nameof(texture));
            }

            //GetPixels hands back BGRA whatever the source format was.
            var pixels = DDSIO.GetPixels(texture, 0);
            if ((pixels == null) || (pixels.Length < checked(w * h * 4)))
            {
                throw new NotSupportedException(UiText.T("texture.decode.unsupported",
                    "Формат текстуры не поддерживается для декодирования в пиксели."));
            }

            var image = new RasterImage(w, h);
            image.ProcessPixelRows(accessor =>
            {
                for (int y = 0; y < h; y++)
                {
                    var row = accessor.GetRowSpan(y);
                    int o = y * w * 4;
                    for (int x = 0; x < w; x++)
                    {
                        row[x] = new Rgba32(pixels[o + 2], pixels[o + 1], pixels[o], pixels[o + 3]);
                        o += 4;
                    }
                }
            });
            return image;
        }

        private static TextureFormat ToTextureFormat(TextureLabFormat format)
        {
            switch (format)
            {
                case TextureLabFormat.Dxt1: return TextureFormat.D3DFMT_DXT1;
                case TextureLabFormat.Dxt3: return TextureFormat.D3DFMT_DXT3;
                case TextureLabFormat.Dxt5: return TextureFormat.D3DFMT_DXT5;
                case TextureLabFormat.A8R8G8B8: return TextureFormat.D3DFMT_A8R8G8B8;
                default: throw new ArgumentOutOfRangeException(nameof(format));
            }
        }

        private static int MipLevelCount(int width, int height, TextureLabFormat format, int maxMipLevels)
        {
            if (maxMipLevels < 1) maxMipLevels = 1;
            if (maxMipLevels > byte.MaxValue) maxMipLevels = byte.MaxValue;

            //A 2x2 or 1x1 BC mip still costs a whole 4x4 block, but TextureData.Read sizes every
            //level as the previous one over four - so those tail mips fall outside the data it reads
            //back and the texture returns corrupt after a save/reload. Stopping at 4x4 keeps the
            //real layout and that formula in agreement.
            int minSize = (format == TextureLabFormat.A8R8G8B8) ? 1 : 4;

            int levels = 1;
            while (levels < maxMipLevels)
            {
                int w = width >> levels, h = height >> levels;
                if (minSize > 1)
                {
                    if ((w < minSize) || (h < minSize)) break;
                }
                else
                {
                    if ((w < 1) && (h < 1)) break;
                }
                levels++;
            }
            return levels;
        }

        private static byte[] GetBgraBytes(RasterImage image)
        {
            int w = image.Width, h = image.Height;
            var bytes = new byte[checked(w * h * 4)];
            image.ProcessPixelRows(accessor =>
            {
                for (int y = 0; y < h; y++)
                {
                    var row = accessor.GetRowSpan(y);
                    int o = y * w * 4;
                    for (int x = 0; x < w; x++)
                    {
                        var p = row[x];
                        bytes[o] = p.B;
                        bytes[o + 1] = p.G;
                        bytes[o + 2] = p.R;
                        bytes[o + 3] = p.A;
                        o += 4;
                    }
                }
            });
            return bytes;
        }
    }
}
