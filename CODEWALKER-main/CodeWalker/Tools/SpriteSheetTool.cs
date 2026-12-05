// Sprite sheet <-> animated GIF conversion for animated game textures.
// Ported from Archive Tool — MIT licence, Copyright (c) 2026 Mauro.

using System;
using System.Collections.Generic;
#if RPF_MODERN_IMAGING
using CodeWalker.ModernImaging;
#else
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Gif;
using RasterImage = SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>;
using RasterFrame = SixLabors.ImageSharp.ImageFrame<SixLabors.ImageSharp.PixelFormats.Rgba32>;
#endif

namespace CodeWalker.Tools
{
    public sealed class SpriteSheetInfo
    {
        internal SpriteSheetInfo(int frameCount, int frameWidth, int frameHeight, int columns, int rows)
        {
            FrameCount = frameCount;
            FrameWidth = frameWidth;
            FrameHeight = frameHeight;
            Columns = columns;
            Rows = rows;
        }

        public int FrameCount { get; private set; }
        public int FrameWidth { get; private set; }
        public int FrameHeight { get; private set; }
        public int Columns { get; private set; }
        public int Rows { get; private set; }

        /// <summary>Cells of the suggested grid left over after the last frame.</summary>
        public int EmptyCells { get { return (Columns * Rows) - FrameCount; } }

        public int SheetWidth { get { return Columns * FrameWidth; } }
        public int SheetHeight { get { return Rows * FrameHeight; } }
    }

    /// <summary>
    /// Turns an animated GIF into a sprite sheet and back. Frame cells are laid out row by row:
    /// cell index = row * columns + column, which is the order GTA's animated UV shaders expect.
    /// Pure image logic — nothing here touches the disk or the UI.
    /// </summary>
    public static class SpriteSheetTool
    {
        /// <summary>
        /// Frame count/size of the animation plus a square-ish grid that fits every frame.
        /// </summary>
        public static SpriteSheetInfo Probe(RasterImage gif)
        {
            if (gif == null) throw new ArgumentNullException("gif");

            int count = gif.Frames.Count;
            int columns = (int)Math.Ceiling(Math.Sqrt(count));
            if (columns < 1) columns = 1;
            int rows = (int)Math.Ceiling(count / (double)columns);
            if (rows < 1) rows = 1;

            return new SpriteSheetInfo(count, gif.Width, gif.Height, columns, rows);
        }

        /// <summary>
        /// Draws every GIF frame into a columns x rows grid. Cells past the last frame stay
        /// transparent unless <paramref name="fillEmptyWithLastFrame"/> is set — game shaders
        /// usually cycle through the whole grid, so a transparent tail shows up as a blink.
        /// </summary>
        public static RasterImage ToSpriteSheet(RasterImage gif, int columns, int rows, bool fillEmptyWithLastFrame)
        {
            if (gif == null) throw new ArgumentNullException("gif");
            if (columns < 1) throw new ArgumentOutOfRangeException("columns");
            if (rows < 1) throw new ArgumentOutOfRangeException("rows");

            int count = gif.Frames.Count;
            int cells = columns * rows;
            if (cells < count)
            {
                throw new ArgumentException("Grid " + columns + "x" + rows + " holds " + cells +
                    " cells but the animation has " + count + " frames.");
            }

            int fw = gif.Width;
            int fh = gif.Height;
            long sheetW = (long)columns * fw;
            long sheetH = (long)rows * fh;
            if ((sheetW > int.MaxValue) || (sheetH > int.MaxValue))
            {
                throw new ArgumentException("Sheet " + sheetW + "x" + sheetH + " is too large.");
            }

            var sheet = new RasterImage((int)sheetW, (int)sheetH);
            try
            {
                var dst = RootFrame(sheet);
                for (int i = 0; i < count; i++)
                {
                    CopyRegion(gif.Frames[i], 0, 0, dst, (i % columns) * fw, (i / columns) * fh, fw, fh);
                }
                if (fillEmptyWithLastFrame && (count > 0))
                {
                    var last = gif.Frames[count - 1];
                    for (int i = count; i < cells; i++)
                    {
                        CopyRegion(last, 0, 0, dst, (i % columns) * fw, (i / columns) * fh, fw, fh);
                    }
                }
            }
            catch
            {
                sheet.Dispose();
                throw;
            }
            return sheet;
        }

        /// <summary>
        /// Cell indices that carry any visible pixel (alpha &gt; 0), in ascending order. Used to
        /// preselect the frames of a sheet whose grid is only partly filled.
        /// </summary>
        public static IReadOnlyList<int> DetectNonEmptyFrames(RasterImage sheet, int columns, int rows)
        {
            int fw, fh;
            GetFrameSize(sheet, columns, rows, out fw, out fh);

            var nonEmpty = new bool[columns * rows];
            sheet.ProcessPixelRows(accessor =>
            {
                for (int r = 0; r < rows; r++)
                {
                    for (int y = r * fh; y < (r + 1) * fh; y++)
                    {
                        var row = accessor.GetRowSpan(y);
                        for (int c = 0; c < columns; c++)
                        {
                            int cell = (r * columns) + c;
                            if (nonEmpty[cell]) continue;
                            int end = (c + 1) * fw;
                            for (int x = c * fw; x < end; x++)
                            {
                                if (row[x].A > 0) { nonEmpty[cell] = true; break; }
                            }
                        }
                    }
                }
            });

            var result = new List<int>();
            for (int i = 0; i < nonEmpty.Length; i++)
            {
                if (nonEmpty[i]) result.Add(i);
            }
            return result;
        }

        /// <summary>
        /// Builds a looping animation out of the given cells of a sheet, in the order they are
        /// listed (repeats allowed). <paramref name="fps"/> above 100 is capped by the format.
        /// </summary>
        public static RasterImage ToAnimatedGif(RasterImage sheet, int columns, int rows, IEnumerable<int> frameIndices, int fps)
        {
            if (frameIndices == null) throw new ArgumentNullException("frameIndices");
            if (fps < 1) throw new ArgumentOutOfRangeException("fps");

            int fw, fh;
            GetFrameSize(sheet, columns, rows, out fw, out fh);

            int cells = columns * rows;
            var indices = new List<int>();
            foreach (int i in frameIndices)
            {
                if ((i < 0) || (i >= cells))
                {
                    throw new ArgumentOutOfRangeException("frameIndices", "Frame " + i + " is outside the " + columns + "x" + rows + " grid.");
                }
                indices.Add(i);
            }
            if (indices.Count == 0) throw new ArgumentException("No frames selected.", "frameIndices");

            // GIF keeps the delay in hundredths of a second, so a frame lasts 100/fps. The upstream
            // tool truncated that (30 fps -> 3cs -> really 33 fps, and >100 fps produced 0, which
            // every viewer interprets differently). Round instead, never go below 1cs, and carry the
            // rounding error into the next frame so the animation keeps its total length.
            double exact = 100.0 / fps;
            double elapsed = 0.0;
            int emitted = 0;

            RasterImage gif = null;
            try
            {
                foreach (int index in indices)
                {
                    elapsed += exact;
                    int delay = (int)Math.Round(elapsed) - emitted;
                    if (delay < 1) delay = 1;
                    emitted += delay;

                    using (var frame = new RasterImage(fw, fh))
                    {
                        CopyRegion(RootFrame(sheet), ((index % columns) * fw), ((index / columns) * fh),
                                   RootFrame(frame), 0, 0, fw, fh);

#if RPF_MODERN_IMAGING
                        frame.RootFrame.GifDelay = (uint)delay;
#else
                        var meta = frame.Frames.RootFrame.Metadata.GetGifMetadata();
                        meta.FrameDelay = delay;
                        // Sprite frames are usually partly transparent; without clearing the canvas
                        // between them the previous frame keeps showing through the holes.
                        meta.DisposalMethod = GifDisposalMethod.RestoreToBackground;
#endif

                        if (gif == null)
                        {
                            // A new Image<T> always starts with one blank frame — the upstream tool
                            // appended everything and then dropped frame 0, which left the blank one
                            // behind whenever a single frame was selected. Seeding the image with the
                            // first real crop avoids the whole dance.
                            gif = frame.Clone();
                        }
                        else
                        {
#if RPF_MODERN_IMAGING
                            gif.AddFrame(frame.RootFrame);
#else
                            gif.Frames.AddFrame(frame.Frames.RootFrame);
#endif
                        }
                    }
                }

#if !RPF_MODERN_IMAGING
                gif.Metadata.GetGifMetadata().RepeatCount = 0; // 0 = loop forever
#endif
            }
            catch
            {
                if (gif != null) gif.Dispose();
                throw;
            }
            return gif;
        }

        private static void GetFrameSize(RasterImage sheet, int columns, int rows, out int frameWidth, out int frameHeight)
        {
            if (sheet == null) throw new ArgumentNullException("sheet");
            if (columns < 1) throw new ArgumentOutOfRangeException("columns");
            if (rows < 1) throw new ArgumentOutOfRangeException("rows");

            frameWidth = sheet.Width / columns;
            frameHeight = sheet.Height / rows;
            if ((frameWidth < 1) || (frameHeight < 1))
            {
                throw new ArgumentException("Sheet " + sheet.Width + "x" + sheet.Height +
                    " is too small for a " + columns + "x" + rows + " grid.");
            }
        }

        private static RasterFrame RootFrame(RasterImage image) =>
#if RPF_MODERN_IMAGING
            image.RootFrame;
#else
            image.Frames.RootFrame;
#endif

        private static void CopyRegion(RasterFrame src, int srcX, int srcY,
                                       RasterFrame dst, int dstX, int dstY, int width, int height)
        {
            src.ProcessPixelRows(dst, (s, d) =>
            {
                for (int y = 0; y < height; y++)
                {
                    s.GetRowSpan(srcY + y).Slice(srcX, width).CopyTo(d.GetRowSpan(dstY + y).Slice(dstX, width));
                }
            });
        }
    }
}
