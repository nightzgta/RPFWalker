using CodeWalker.GameFiles;
using CodeWalker.Utils;
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace CodeWalker.ModelViewer
{
    internal static class ModelViewerTexturePreview
    {
        public static Bitmap CreateBitmap(Texture texture, int mip = 0)
        {
            if (texture == null)
            {
                return null;
            }

            try
            {
                var cmip = Math.Min(Math.Max(mip, 0), Math.Max(0, texture.Levels - 1));
                var pixels = DDSIO.GetPixels(texture, cmip);
                if (pixels == null)
                {
                    return null;
                }

                var width = Math.Max(1, texture.Width >> cmip);
                var height = Math.Max(1, texture.Height >> cmip);
                var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                var rect = new Rectangle(0, 0, width, height);
                var data = bitmap.LockBits(rect, ImageLockMode.WriteOnly, bitmap.PixelFormat);
                try
                {
                    var bytes = data.Stride * height;
                    Marshal.Copy(pixels, 0, data.Scan0, Math.Min(bytes, pixels.Length));
                }
                finally
                {
                    bitmap.UnlockBits(data);
                }

                return bitmap;
            }
            catch
            {
                return null;
            }
        }

        public static Bitmap CreateThumbnail(Texture texture, int size)
        {
            using (var source = CreateBitmap(texture))
            {
                if (source == null)
                {
                    return CreateMissingPlaceholder(size);
                }

                var thumbnail = new Bitmap(size, size, PixelFormat.Format32bppArgb);
                using (var graphics = Graphics.FromImage(thumbnail))
                {
                    graphics.Clear(Color.FromArgb(33, 38, 46));
                    graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    graphics.SmoothingMode = SmoothingMode.HighQuality;
                    graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;

                    var scale = Math.Min((float)size / source.Width, (float)size / source.Height);
                    var drawWidth = Math.Max(1, (int)Math.Round(source.Width * scale));
                    var drawHeight = Math.Max(1, (int)Math.Round(source.Height * scale));
                    var x = (size - drawWidth) / 2;
                    var y = (size - drawHeight) / 2;
                    graphics.DrawImage(source, new Rectangle(x, y, drawWidth, drawHeight));
                }
                return thumbnail;
            }
        }

        public static void SaveAsPng(Texture texture, string path)
        {
            using (var bitmap = CreateBitmap(texture))
            {
                bitmap?.Save(path, ImageFormat.Png);
            }
        }

        public static void SaveAsDds(Texture texture, string path)
        {
            if (texture == null || string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            System.IO.File.WriteAllBytes(path, DDSIO.GetDDSFile(texture));
        }

        private static Bitmap CreateMissingPlaceholder(int size)
        {
            var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
            using (var border = new Pen(Color.FromArgb(88, 96, 112)))
            using (var brush = new SolidBrush(Color.FromArgb(43, 48, 56)))
            {
                graphics.Clear(Color.FromArgb(33, 38, 46));
                graphics.FillRectangle(brush, 1, 1, size - 2, size - 2);
                graphics.DrawRectangle(border, 1, 1, size - 3, size - 3);
                graphics.DrawLine(border, 4, 4, size - 5, size - 5);
                graphics.DrawLine(border, size - 5, 4, 4, size - 5);
            }
            return bitmap;
        }
    }
}
