using System;
using BCnEncoder.Encoder;
using BCnEncoder.Shared;
using CommunityToolkit.HighPerformance;
#if RPF_MODERN_IMAGING
using CodeWalker.ModernImaging;
using Size = System.Drawing.Size;
#else
using SixLabors.ImageSharp;
using Rgba32 = SixLabors.ImageSharp.PixelFormats.Rgba32;
using RasterImage = SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>;
#endif

namespace CodeWalker.Tools
{
    public enum TextureLabFormat
    {
        Dxt1,
        Dxt3,
        Dxt5,
        A8R8G8B8,
    }

    /// <summary>
    /// Texture generation helpers: normal (bump) maps, specular maps, background removal,
    /// aspect-preserving resize and block compression.
    ///
    /// The maths here deliberately mirrors the Pillow/numpy pipeline these presets came from,
    /// down to the rounding, so output can be diffed against the reference implementation.
    /// Anything that looks like a needlessly literal translation (truncating casts, the mean-based
    /// contrast pivot, the box-blur approximation of a gaussian) is that on purpose.
    ///
    /// Pure image maths only - no file or archive I/O, so it can be exercised headlessly.
    /// </summary>
    public static class TextureLab
    {
        public const float DefaultBumpStrength = 0.12f;
        public const bool DefaultInvertGreenChannel = true;
        public const float DefaultSpecContrast = 3.0f;
        public const float DefaultSpecBrightness = 0.6f;
        public const int DefaultBackgroundThreshold = 25;
        public const float DefaultBackgroundFeather = 0.4f;

        #region grayscale

        //Pillow's RGB->L conversion (ITU-R 601-2 luma in 16.16 fixed point). Matching it matters:
        //every preset below starts from this exact grayscale, so a different rounding here shifts
        //the whole result.
        private static byte[] ToLuma(RasterImage source)
        {
            var w = source.Width;
            var h = source.Height;
            var luma = new byte[w * h];
            source.ProcessPixelRows(accessor =>
            {
                for (int y = 0; y < h; y++)
                {
                    var row = accessor.GetRowSpan(y);
                    var o = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        var p = row[x];
                        luma[o + x] = (byte)((p.R * 19595 + p.G * 38470 + p.B * 7471 + 0x8000) >> 16);
                    }
                }
            });
            return luma;
        }

        private static RasterImage FromGray(byte[] gray, int w, int h)
        {
            var image = new RasterImage(w, h);
            image.ProcessPixelRows(accessor =>
            {
                for (int y = 0; y < h; y++)
                {
                    var row = accessor.GetRowSpan(y);
                    var o = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        var v = gray[o + x];
                        row[x] = new Rgba32(v, v, v, 255);
                    }
                }
            });
            return image;
        }

        #endregion

        #region bump map

        /// <summary>
        /// Normal map from height, derived from the image's luminance gradient.
        /// </summary>
        public static RasterImage GenerateBumpMap(RasterImage source, float strength = DefaultBumpStrength,
            bool invertGreenChannel = DefaultInvertGreenChannel)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));

            int w = source.Width, h = source.Height;
            var luma = ToLuma(source);

            var result = new RasterImage(w, h);
            result.ProcessPixelRows(accessor =>
            {
                for (int y = 0; y < h; y++)
                {
                    var row = accessor.GetRowSpan(y);
                    for (int x = 0; x < w; x++)
                    {
                        //np.gradient: central difference inside, one-sided on the edges.
                        float dx = Gradient(luma, w, h, x, y, true);
                        float dy = Gradient(luma, w, h, x, y, false);

                        dx *= strength;
                        dy *= strength;
                        const float dz = 1.0f;

                        float norm = (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
                        dx /= norm;
                        dy /= norm;
                        float nz = dz / norm;

                        //float->uint8 in numpy truncates, it does not round.
                        byte r = (byte)((dx + 1.0f) * 127.5f);
                        byte g = (byte)((dy + 1.0f) * 127.5f);
                        if (invertGreenChannel) g = (byte)(255 - g);
                        byte b = (byte)((nz + 1.0f) * 127.5f);

                        row[x] = new Rgba32(r, g, b, 255);
                    }
                }
            });
            return result;
        }

        private static float Gradient(byte[] a, int w, int h, int x, int y, bool horizontal)
        {
            if (horizontal)
            {
                if (w == 1) return 0f;
                if (x == 0) return a[y * w + 1] - a[y * w];
                if (x == w - 1) return a[y * w + x] - a[y * w + x - 1];
                return (a[y * w + x + 1] - a[y * w + x - 1]) * 0.5f;
            }

            if (h == 1) return 0f;
            if (y == 0) return a[w + x] - a[x];
            if (y == h - 1) return a[y * w + x] - a[(y - 1) * w + x];
            return (a[(y + 1) * w + x] - a[(y - 1) * w + x]) * 0.5f;
        }

        #endregion

        #region spec map

        /// <summary>
        /// Specular map: grayscale, contrast boosted around the image mean, then darkened.
        /// </summary>
        public static RasterImage GenerateSpecMap(RasterImage source, float contrast = DefaultSpecContrast,
            float brightness = DefaultSpecBrightness)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));

            int w = source.Width, h = source.Height;
            var gray = ToLuma(source);

            //Pillow pivots contrast around the mean grey level, not around 128.
            long sum = 0;
            for (int i = 0; i < gray.Length; i++) sum += gray[i];
            int mean = (int)(((double)sum / gray.Length) + 0.5);

            for (int i = 0; i < gray.Length; i++)
            {
                float v = mean + contrast * (gray[i] - mean);
                byte c = v <= 0f ? (byte)0 : v >= 255f ? (byte)255 : (byte)v;
                gray[i] = (byte)(brightness * c);
            }

            return FromGray(gray, w, h);
        }

        #endregion

        #region background removal

        /// <summary>
        /// Knocks out dark backgrounds by turning RGB magnitude into alpha, with a soft edge.
        /// </summary>
        public static RasterImage RemoveBackground(RasterImage source, int threshold = DefaultBackgroundThreshold,
            float feather = DefaultBackgroundFeather)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));

            int w = source.Width, h = source.Height;
            var alpha = new byte[w * h];
            var rgb = new Rgba32[w * h];

            source.ProcessPixelRows(accessor =>
            {
                for (int y = 0; y < h; y++)
                {
                    var row = accessor.GetRowSpan(y);
                    var o = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        var p = row[x];
                        rgb[o + x] = p;
                        float d = (float)Math.Sqrt((float)p.R * p.R + (float)p.G * p.G + (float)p.B * p.B);
                        float a = (d - threshold) / 8.0f;
                        if (a < 0f) a = 0f;
                        else if (a > 1f) a = 1f;
                        alpha[o + x] = (byte)(a * 255.0f);
                    }
                }
            });

            var blurred = GaussianBlurGray(alpha, w, h, feather);

            var result = new RasterImage(w, h);
            result.ProcessPixelRows(accessor =>
            {
                for (int y = 0; y < h; y++)
                {
                    var row = accessor.GetRowSpan(y);
                    var o = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        var p = rgb[o + x];
                        row[x] = new Rgba32(p.R, p.G, p.B, blurred[o + x]);
                    }
                }
            });
            return result;
        }

        //Pillow approximates a gaussian with three box blur passes per axis (Gwosdek et al.),
        //where the box radius carries a fractional part. Reimplemented rather than swapped for
        //ImageSharp's gaussian so the soft edge lands on the same pixels.
        private static byte[] GaussianBlurGray(byte[] source, int w, int h, float radius, int passes = 3)
        {
            if (radius <= 0f || passes <= 0) return (byte[])source.Clone();

            float sigma2 = radius * radius / passes;
            float bigL = (float)Math.Sqrt(12.0 * sigma2 + 1.0);
            float l = (float)Math.Floor((bigL - 1.0) / 2.0);
            float a = (2 * l + 1) * (l * (l + 1) - 3 * sigma2);
            a /= (float)(6 * (sigma2 - (l + 1) * (l + 1)));
            float floatRadius = l + a;
            if (floatRadius <= 0f) return (byte[])source.Clone();

            //Pillow runs every horizontal pass first, then transposes and runs every vertical pass.
            //Interleaving them (H,V,H,V,...) gives a slightly different result.
            var buf = (byte[])source.Clone();
            var tmp = new byte[w * h];
            for (int p = 0; p < passes; p++)
            {
                BoxBlurAxis(buf, tmp, w, h, floatRadius, true);
                var swap = buf; buf = tmp; tmp = swap;
            }
            for (int p = 0; p < passes; p++)
            {
                BoxBlurAxis(buf, tmp, w, h, floatRadius, false);
                var swap = buf; buf = tmp; tmp = swap;
            }
            return buf;
        }

        //Pillow runs the box blur in 24-bit fixed point, not floating point. Using floats here
        //drifts by a level or two on soft edges, so the integer maths is reproduced verbatim.
        private static void BoxBlurAxis(byte[] src, byte[] dst, int w, int h, float floatRadius, bool horizontal)
        {
            int radius = (int)floatRadius;
            uint ww = (uint)((1 << 24) / (floatRadius * 2 + 1));
            uint fw = (uint)(((1 << 24) - (radius * 2 + 1) * ww) / 2);

            int outer = horizontal ? h : w;
            int inner = horizontal ? w : h;

            for (int o = 0; o < outer; o++)
            {
                for (int i = 0; i < inner; i++)
                {
                    uint acc = 0;
                    for (int k = -radius; k <= radius; k++) acc += Sample(src, w, h, o, i + k, horizontal);
                    uint edge = (uint)(Sample(src, w, h, o, i - radius - 1, horizontal)
                                     + Sample(src, w, h, o, i + radius + 1, horizontal));
                    ulong bulk = (ulong)acc * ww + (ulong)edge * fw;
                    byte b = (byte)((bulk + (1 << 23)) >> 24);
                    if (horizontal) dst[o * w + i] = b;
                    else dst[i * w + o] = b;
                }
            }
        }

        private static byte Sample(byte[] src, int w, int h, int outer, int inner, bool horizontal)
        {
            int limit = (horizontal ? w : h) - 1;
            if (inner < 0) inner = 0;
            else if (inner > limit) inner = limit;
            return horizontal ? src[outer * w + inner] : src[inner * w + outer];
        }

        #endregion

        #region resize

        /// <summary>
        /// Scales so the smaller side becomes <paramref name="baseSize"/>, keeping the aspect ratio.
        /// </summary>
        public static Size CalculateAspectSize(int originalWidth, int originalHeight, int baseSize)
        {
            float aspect = (float)originalWidth / originalHeight;
            if (aspect >= 1.0f)
            {
                return new Size((int)Math.Round(baseSize * aspect, MidpointRounding.ToEven), baseSize);
            }
            return new Size(baseSize, (int)Math.Round(baseSize / aspect, MidpointRounding.ToEven));
        }

        public static RasterImage ResizeKeepAspect(RasterImage source, int baseSize)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var size = CalculateAspectSize(source.Width, source.Height, baseSize);
            return ResizeBox(source, size.Width, size.Height);
        }

        //Pillow's BOX resampler, including its 22-bit fixed point accumulator. ImageSharp's own Box
        //sampler is a different (equally valid) implementation and lands a level off on ~25% of
        //pixels; this keeps output identical to the reference pipeline.
        private const int PrecisionBits = 32 - 8 - 2;

        public static RasterImage ResizeBox(RasterImage source, int outWidth, int outHeight)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (outWidth < 1) outWidth = 1;
            if (outHeight < 1) outHeight = 1;

            int inW = source.Width, inH = source.Height;
            var src = new byte[inW * inH * 4];
            source.CopyPixelDataTo(src);

            var horizontal = new byte[outWidth * inH * 4];
            ResamplePass(src, inW, inH, horizontal, outWidth, inH, true);

            var vertical = new byte[outWidth * outHeight * 4];
            ResamplePass(horizontal, outWidth, inH, vertical, outWidth, outHeight, false);

#if RPF_MODERN_IMAGING
            return RasterImage.FromRgbaBytes(vertical, outWidth, outHeight);
#else
            return Image.LoadPixelData<Rgba32>(vertical, outWidth, outHeight);
#endif
        }

        private static void ResamplePass(byte[] src, int srcW, int srcH, byte[] dst, int dstW, int dstH, bool horizontal)
        {
            int inSize = horizontal ? srcW : srcH;
            int outSize = horizontal ? dstW : dstH;
            PrecomputeCoeffs(inSize, outSize, out var boundsMin, out var boundsSize, out var kk, out int kmax);

            int rows = horizontal ? srcH : dstH;
            int cols = horizontal ? dstW : dstW;

            for (int y = 0; y < rows; y++)
            {
                for (int x = 0; x < cols; x++)
                {
                    int oi = horizontal ? x : y;                 //index along the resampled axis
                    int min = boundsMin[oi], count = boundsSize[oi], ko = oi * kmax;

                    for (int ch = 0; ch < 4; ch++)
                    {
                        int ss = 1 << (PrecisionBits - 1);
                        for (int k = 0; k < count; k++)
                        {
                            int sx = horizontal ? (min + k) : x;
                            int sy = horizontal ? y : (min + k);
                            ss += src[(sy * srcW + sx) * 4 + ch] * kk[ko + k];
                        }
                        int v = ss >> PrecisionBits;
                        dst[(y * dstW + x) * 4 + ch] = v <= 0 ? (byte)0 : v >= 255 ? (byte)255 : (byte)v;
                    }
                }
            }
        }

        private static void PrecomputeCoeffs(int inSize, int outSize, out int[] boundsMin, out int[] boundsSize,
            out int[] kk, out int kmax)
        {
            double scale = (double)inSize / outSize;
            double filterscale = scale < 1.0 ? 1.0 : scale;
            double support = 0.5 * filterscale;            //BOX support is 0.5

            kmax = (int)Math.Ceiling(support) * 2 + 1;
            boundsMin = new int[outSize];
            boundsSize = new int[outSize];
            var k = new double[outSize * kmax];
            kk = new int[outSize * kmax];

            for (int xx = 0; xx < outSize; xx++)
            {
                double center = (xx + 0.5) * scale;
                double invScale = 1.0 / filterscale;

                int xmin = (int)(center - support + 0.5);
                if (xmin < 0) xmin = 0;
                int xmax = (int)(center + support + 0.5);
                if (xmax > inSize) xmax = inSize;
                xmax -= xmin;

                double total = 0.0;
                for (int x = 0; x < xmax; x++)
                {
                    double t = (x + xmin - center + 0.5) * invScale;
                    double w = (t > -0.5 && t <= 0.5) ? 1.0 : 0.0;   //Pillow's box is half-open the other way
                    k[xx * kmax + x] = w;
                    total += w;
                }
                if (total != 0.0)
                {
                    for (int x = 0; x < xmax; x++) k[xx * kmax + x] /= total;
                }

                boundsMin[xx] = xmin;
                boundsSize[xx] = xmax;
            }

            for (int i = 0; i < outSize * kmax; i++)
            {
                kk[i] = (int)(k[i] * (1 << PrecisionBits) + (k[i] < 0 ? -0.5 : 0.5));
            }
        }

        #endregion

        #region block compression

        public static CompressionFormat ToCompressionFormat(TextureLabFormat format)
        {
            switch (format)
            {
                case TextureLabFormat.Dxt1: return CompressionFormat.Bc1;
                case TextureLabFormat.Dxt3: return CompressionFormat.Bc2;
                case TextureLabFormat.Dxt5: return CompressionFormat.Bc3;
                default: return CompressionFormat.Rgba;
            }
        }

        /// <summary>
        /// Block-compresses a single mip level and returns the raw payload, ready to drop into a
        /// texture's data buffer.
        /// </summary>
        public static byte[] EncodeBlockCompressed(RasterImage source, TextureLabFormat format,
            CompressionQuality quality = CompressionQuality.Balanced)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));

            int w = source.Width, h = source.Height;
            var pixels = new ColorRgba32[w * h];
            source.ProcessPixelRows(accessor =>
            {
                for (int y = 0; y < h; y++)
                {
                    var row = accessor.GetRowSpan(y);
                    var o = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        var p = row[x];
                        pixels[o + x] = new ColorRgba32(p.R, p.G, p.B, p.A);
                    }
                }
            });

            var encoder = new BcEncoder();
            encoder.OutputOptions.GenerateMipMaps = false;
            encoder.OutputOptions.Quality = quality;
            encoder.OutputOptions.Format = ToCompressionFormat(format);

            var memory2d = new ReadOnlyMemory2D<ColorRgba32>(pixels, h, w);
            return encoder.EncodeToRawBytes(memory2d)[0];
        }

        #endregion
    }
}
