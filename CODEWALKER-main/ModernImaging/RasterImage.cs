using ImageMagick;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace CodeWalker.ModernImaging
{
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public readonly record struct Rgba32(byte R, byte G, byte B, byte A);

    public sealed class RasterFrame
    {
        private readonly Rgba32[] pixels;
        public int Width { get; }
        public int Height { get; }
        public uint GifDelay { get; set; }

        internal RasterFrame(int width, int height)
        {
            Width = width;
            Height = height;
            pixels = new Rgba32[RasterImage.ValidateSize(width, height)];
        }

        public Rgba32 this[int x, int y] => GetRowSpan(y)[x];
        public Span<Rgba32> GetRowSpan(int y) => pixels.AsSpan(checked(y * Width), Width);
        internal Span<byte> Bytes => MemoryMarshal.AsBytes(pixels.AsSpan());

        internal RasterFrame Clone()
        {
            var frame = new RasterFrame(Width, Height) { GifDelay = GifDelay };
            pixels.AsSpan().CopyTo(frame.pixels);
            return frame;
        }

        public void ProcessPixelRows(RasterFrame other, Action<RasterFrame, RasterFrame> process) => process(this, other);
    }

    public sealed class RasterImage : IDisposable
    {
        private const int MaxSide = 16_384;
        private const int MaxTotalPixels = 67_108_864;
        private const uint MaxFrames = 1024;
        private readonly List<RasterFrame> frames = new();
        public IReadOnlyList<RasterFrame> Frames => frames;
        public RasterFrame RootFrame => frames[0];
        public int Width => RootFrame.Width;
        public int Height => RootFrame.Height;

        static RasterImage()
        {
            ResourceLimits.Width = MaxSide;
            ResourceLimits.Height = MaxSide;
            ResourceLimits.ListLength = MaxFrames;
            ResourceLimits.Memory = 512UL * 1024 * 1024;
            ResourceLimits.Disk = 0;
        }

        public RasterImage(int width, int height) => frames.Add(new RasterFrame(width, height));
        private RasterImage() { }

        internal static int ValidateSize(int width, int height)
        {
            if (width <= 0 || height <= 0 || width > MaxSide || height > MaxSide || (long)width * height > MaxTotalPixels)
                throw new InvalidDataException("Недопустимый размер изображения.");
            return width * height;
        }

        public static RasterImage FromRgbaBytes(ReadOnlySpan<byte> pixels, int width, int height)
        {
            if (pixels.Length != ValidateSize(width, height) * 4)
                throw new InvalidDataException("Неверная длина буфера изображения.");
            var image = new RasterImage(width, height);
            pixels.CopyTo(image.RootFrame.Bytes);
            return image;
        }

        public static RasterImage Load(string path, bool allFrames = false)
        {
            using var stream = File.OpenRead(path);
            var format = DetectFormat(stream, Path.GetExtension(path));
            using var collection = new MagickImageCollection();
            collection.Read(stream, new MagickReadSettings { Format = format, FrameCount = allFrames ? null : 1 });
            if (allFrames && collection.Count > 1) collection.Coalesce();

            var result = new RasterImage();
            foreach (var image in collection)
            {
                var width = checked((int)image.Width);
                var height = checked((int)image.Height);
                if ((long)ValidateSize(width, height) * (result.frames.Count + 1) > MaxTotalPixels)
                    throw new InvalidDataException("Слишком большой объём кадров изображения.");
                var frame = new RasterFrame(width, height) { GifDelay = image.AnimationDelay };
                using var pixels = image.GetPixels();
                var data = pixels.ToByteArray(PixelMapping.RGBA)
                    ?? throw new InvalidDataException("Не удалось прочитать пиксели изображения.");
                data.AsSpan().CopyTo(frame.Bytes);
                result.frames.Add(frame);
            }
            if (result.frames.Count == 0) throw new InvalidDataException("Изображение не содержит кадров.");
            return result;
        }

        public static (byte[] Bgra, int Width, int Height) ReadBgra(string path)
        {
            using var stream = File.OpenRead(path);
            return ReadBgra(stream, Path.GetExtension(path));
        }

        public static (byte[] Bgra, int Width, int Height) ReadBgra(Stream stream, string extension = null)
        {
            var format = DetectFormat(stream, extension);
            using var image = new MagickImage(stream, new MagickReadSettings { Format = format, FrameCount = 1 });
            var width = checked((int)image.Width);
            var height = checked((int)image.Height);
            ValidateSize(width, height);
            using var pixels = image.GetPixels();
            return (pixels.ToByteArray(PixelMapping.BGRA)
                ?? throw new InvalidDataException("Не удалось прочитать пиксели изображения."), width, height);
        }

        public static void WriteBgraPng(string path, ReadOnlySpan<byte> pixels, int width, int height)
            => WriteBgra(path, pixels, width, height, MagickFormat.Png);

        public static void WriteBgraWebp(string path, ReadOnlySpan<byte> pixels, int width, int height, int quality)
            => WriteBgra(path, pixels, width, height, MagickFormat.WebP, quality);

        private static void WriteBgra(string path, ReadOnlySpan<byte> pixels, int width, int height, MagickFormat format, int? quality = null)
        {
            if (pixels.Length != ValidateSize(width, height) * 4)
                throw new InvalidDataException("Неверная длина буфера изображения.");
            using var image = new MagickImage(pixels, new PixelReadSettings((uint)width, (uint)height, StorageType.Char, PixelMapping.BGRA));
            if (quality.HasValue) image.Quality = (uint)Math.Clamp(quality.Value, 1, 100);
            image.Write(path, format);
        }

        private static MagickFormat DetectFormat(Stream stream, string extension)
        {
            Span<byte> header = stackalloc byte[12];
            var start = stream.Position;
            stream.ReadExactly(header);
            stream.Position = start;
            if (header[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return MagickFormat.Png;
            if (header[..6].SequenceEqual("GIF87a"u8) || header[..6].SequenceEqual("GIF89a"u8)) return MagickFormat.Gif;
            if (header[..4].SequenceEqual("RIFF"u8) && header[8..].SequenceEqual("WEBP"u8)) return MagickFormat.WebP;
            if (header[0] == 255 && header[1] == 216 && header[2] == 255) return MagickFormat.Jpeg;
            if (header[..2].SequenceEqual("BM"u8)) return MagickFormat.Bmp;
            if (header[..4].SequenceEqual("II*\0"u8) || header[..4].SequenceEqual("MM\0*"u8) ||
                header[..4].SequenceEqual("II+\0"u8) || header[..4].SequenceEqual("MM\0+"u8)) return MagickFormat.Tiff;
            if (header[..4].SequenceEqual(new byte[] { 0, 0, 1, 0 })) return MagickFormat.Ico;
            if (string.Equals(extension, ".tga", StringComparison.OrdinalIgnoreCase)) return MagickFormat.Tga;
            throw new InvalidDataException("Формат изображения не поддерживается.");
        }

        public void CopyPixelDataTo(Span<byte> output) => RootFrame.Bytes.CopyTo(output);
        public void ProcessPixelRows(Action<RasterFrame> process) => process(RootFrame);

        public void AddFrame(RasterFrame frame)
        {
            if (frame.Width != Width || frame.Height != Height)
                throw new InvalidDataException("Размеры кадров должны совпадать.");
            if (frames.Count >= MaxFrames || (long)Width * Height * (frames.Count + 1) > MaxTotalPixels)
                throw new InvalidDataException("Слишком большой объём кадров изображения.");
            frames.Add(frame.Clone());
        }

        public RasterImage Clone()
        {
            var copy = new RasterImage();
            foreach (var frame in frames) copy.frames.Add(frame.Clone());
            return copy;
        }

        public RasterImage CloneFrame(int index)
        {
            var copy = new RasterImage();
            copy.frames.Add(frames[index].Clone());
            return copy;
        }

        public void SavePng(string path) => SaveStill(path, MagickFormat.Png);
        public void SaveWebp(string path) => SaveStill(path, MagickFormat.WebP);

        private void SaveStill(string path, MagickFormat format)
        {
            using var image = CreateMagickFrame(RootFrame);
            image.Write(path, format);
        }

        public void SaveGif(string path)
        {
            using var collection = new MagickImageCollection();
            foreach (var frame in frames)
            {
                var image = CreateMagickFrame(frame);
                image.AnimationDelay = frame.GifDelay;
                image.AnimationIterations = 0;
                image.GifDisposeMethod = GifDisposeMethod.Background;
                collection.Add(image);
            }
            collection.Write(path, MagickFormat.Gif);
        }

        private static MagickImage CreateMagickFrame(RasterFrame frame) =>
            new(frame.Bytes, new PixelReadSettings((uint)frame.Width, (uint)frame.Height, StorageType.Char, PixelMapping.RGBA));

        public void Dispose() => frames.Clear();
    }
}
