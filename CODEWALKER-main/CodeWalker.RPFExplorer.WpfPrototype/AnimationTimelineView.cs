using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal sealed class AnimationTimelineView : FrameworkElement
    {
        internal readonly record struct Track(string Name, double Duration);
        private const double HeaderWidth = 136;
        private const double RulerHeight = 24;
        private const double RowHeight = 24;
        private readonly Typeface font = new Typeface("Consolas");
        private double visibleLeft;
        private double visibleWidth;

        public double PixelsPerSecond { get; set; } = 160;
        public double Duration { get; set; }
        public IReadOnlyList<Track> Tracks { get; set; } = Array.Empty<Track>();
        public double PixelAt(double time) => HeaderWidth + time * PixelsPerSecond;
        public double TimeAt(double x) => Math.Clamp((x - HeaderWidth) / PixelsPerSecond, 0, Duration);

        public void UpdateExtent(double viewportWidth, double viewportHeight)
        {
            Width = Math.Max(Math.Max(1, viewportWidth), PixelAt(Duration) + 72);
            Height = Math.Max(Math.Max(1, viewportHeight), RulerHeight + RowHeight * Math.Max(1, Tracks.Count));
            InvalidateVisual();
        }

        public void UpdateVisibleRange(double offset, double width)
        {
            visibleLeft = offset;
            visibleWidth = width;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (RenderSize.Height < RulerHeight || RenderSize.Width <= 0) return;
            var canvas = (Brush)FindResource("CanvasDeep");
            var panel = (Brush)FindResource("Panel");
            var border = new Pen((Brush)FindResource("Border"), 1);
            var accent = (Brush)FindResource("Accent");
            var muted = (Brush)FindResource("Muted");
            var text = (Brush)FindResource("Text");
            var bar = accent.CloneCurrentValue();
            bar.Opacity = .28;
            var grid = new Pen(border.Brush, .6);

            dc.DrawRectangle(canvas, null, new Rect(RenderSize));
            dc.DrawRectangle(panel, null, new Rect(0, 0, RenderSize.Width, RulerHeight));
            dc.DrawRectangle(panel, null, new Rect(0, RulerHeight, HeaderWidth, RenderSize.Height - RulerHeight));
            dc.DrawLine(border, new Point(HeaderWidth, 0), new Point(HeaderWidth, RenderSize.Height));
            DrawText("СЛОЙ", muted, 10, 9, 6, HeaderWidth - 16);

            var roughStep = 82 / PixelsPerSecond;
            var scale = Math.Pow(10, Math.Floor(Math.Log10(roughStep)));
            var step = roughStep <= scale ? scale : roughStep <= 2 * scale ? 2 * scale : roughStep <= 5 * scale ? 5 * scale : 10 * scale;
            var tickSpacing = step * PixelsPerSecond / 5;
            var firstTick = (int)Math.Max(0, Math.Floor((visibleLeft - HeaderWidth) / tickSpacing));
            var right = visibleWidth > 0 ? Math.Min(RenderSize.Width, visibleLeft + visibleWidth + tickSpacing) : RenderSize.Width;
            for (var index = firstTick; PixelAt(index * step / 5) <= right; index++)
            {
                var t = index * step / 5;
                var x = PixelAt(t);
                var major = index % 5 == 0;
                dc.DrawLine(major ? border : grid, new Point(x, major ? 15 : 20), new Point(x, RenderSize.Height));
                if (major) DrawText(t.ToString("0.##", CultureInfo.InvariantCulture) + " с", muted, 10, x + 3, 4, step * PixelsPerSecond - 5);
            }

            for (var index = 0; index < Tracks.Count; index++)
            {
                var track = Tracks[index];
                var y = RulerHeight + index * RowHeight;
                dc.DrawLine(border, new Point(0, y), new Point(RenderSize.Width, y));
                DrawText(track.Name, text, 10, 9, y + 6, HeaderWidth - 16);
                var rect = new Rect(PixelAt(0), y + 4, Math.Max(1, track.Duration * PixelsPerSecond), RowHeight - 8);
                dc.DrawRoundedRectangle(bar, new Pen(accent, .6), rect, 2, 2);
            }

            void DrawText(string value, Brush brush, double size, double x, double y, double maxWidth)
            {
                var label = new FormattedText(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    font, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip)
                {
                    MaxTextWidth = Math.Max(1, maxWidth),
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis
                };
                dc.DrawText(label, new Point(x, y));
            }
        }
    }
}
