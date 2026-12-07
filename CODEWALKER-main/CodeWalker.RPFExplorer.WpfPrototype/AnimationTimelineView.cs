using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal sealed class AnimationTimelineView : FrameworkElement
    {
        internal readonly record struct Track(string Name, double Duration, double Start = 0)
        {
            public bool Enabled { get; init; } = true;
            public bool Guide { get; init; }
        }

        internal const double RulerHeight = 20;
        internal const double RowHeight = 20;
        public double HeaderWidth { get; set; } = 136;
        public bool PinTrackHeaders { get; set; }
        private readonly Typeface font = new Typeface("Consolas");
        private double visibleLeft;
        private double visibleWidth;

        public double PixelsPerSecond { get; set; } = 160;
        public double Duration { get; set; }
        public IReadOnlyList<Track> Tracks { get; set; } = Array.Empty<Track>();
        public double PixelAt(double time) => HeaderWidth + time * PixelsPerSecond;
        public bool AllowSeekPastDuration { get; set; }
        public double SeekEnd => AllowSeekPastDuration ? Math.Max(Duration, (Width - HeaderWidth) / PixelsPerSecond) : Duration;
        public double TimeAt(double x) => Math.Clamp((x - HeaderWidth) / PixelsPerSecond, 0, SeekEnd);

        public double TrackHeaderLeft => PinTrackHeaders ? visibleLeft : 0;
        public int TrackAt(double y) => y < RulerHeight ? -1 : (int)((y - RulerHeight) / RowHeight);

        internal static string FormatTime(double seconds) => TimeSpan.FromSeconds(seconds).ToString(@"mm\:ss\.fff");
        internal static double HeightLimit(double windowHeight) => Math.Clamp(windowHeight * .24, 64, 180);

        public void UpdateExtent(double viewportWidth)
        {
            var timelineEnd = AllowSeekPastDuration ? Math.Max(6, Duration * 3) : Duration;
            var viewportExtent = AllowSeekPastDuration ? viewportWidth * 2.5 : viewportWidth;
            Width = Math.Max(Math.Max(1, viewportExtent), PixelAt(timelineEnd) + 72);
            Height = RulerHeight + RowHeight * Tracks.Count;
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

            var headerLeft = TrackHeaderLeft;
            var graphLeft = headerLeft + HeaderWidth;
            var graphWidth = Math.Max(0, RenderSize.Width - graphLeft);
            dc.DrawRectangle(canvas, null, new Rect(RenderSize));
            dc.DrawRectangle(panel, null, new Rect(0, 0, RenderSize.Width, RulerHeight));

            dc.PushClip(new RectangleGeometry(new Rect(graphLeft, 0, graphWidth, RenderSize.Height)));
            if (AllowSeekPastDuration)
            {
                var after = PixelAt(Duration);
                if (after < RenderSize.Width)
                {
                    var shade = panel.CloneCurrentValue();
                    shade.Opacity = .55;
                    dc.DrawRectangle(shade, null, new Rect(after, RulerHeight, RenderSize.Width - after, RenderSize.Height - RulerHeight));
                    dc.DrawLine(new Pen(muted, .75) { DashStyle = DashStyles.Dash },
                        new Point(after, RulerHeight), new Point(after, RenderSize.Height));
                }
            }

            var roughStep = 82 / PixelsPerSecond;
            var scale = Math.Pow(10, Math.Floor(Math.Log10(roughStep)));
            var step = roughStep <= scale ? scale : roughStep <= 2 * scale ? 2 * scale : roughStep <= 5 * scale ? 5 * scale : 10 * scale;
            var tickSpacing = step * PixelsPerSecond / 5;
            var firstTick = (int)Math.Max(0, Math.Floor((Math.Max(visibleLeft, graphLeft) - HeaderWidth) / tickSpacing));
            var right = visibleWidth > 0 ? Math.Min(RenderSize.Width, visibleLeft + visibleWidth + tickSpacing) : RenderSize.Width;
            for (var index = firstTick; PixelAt(index * step / 5) <= right; index++)
            {
                var t = index * step / 5;
                var x = PixelAt(t);
                var major = index % 5 == 0;
                dc.DrawLine(major ? border : grid, new Point(x, major ? 13 : 17), new Point(x, RenderSize.Height));
                if (major) DrawText($"{t.ToString("0.###", CultureInfo.InvariantCulture)} с", muted, 10, x + 3, 3, step * PixelsPerSecond - 5);
            }

            var guideFill = muted.CloneCurrentValue();
            guideFill.Opacity = .18;
            var disabledFill = muted.CloneCurrentValue();
            disabledFill.Opacity = .08;
            var barOutline = new Pen(accent, .6);
            var guideOutline = new Pen(muted, .6) { DashStyle = DashStyles.Dash };
            for (var index = 0; index < Tracks.Count; index++)
            {
                var track = Tracks[index];
                var y = RulerHeight + index * RowHeight;
                var rect = new Rect(PixelAt(track.Start), y + 3, Math.Max(1, track.Duration * PixelsPerSecond), RowHeight - 6);
                dc.DrawRoundedRectangle(track.Enabled ? track.Guide ? guideFill : bar : disabledFill,
                    track.Enabled ? track.Guide ? guideOutline : barOutline : null, rect, 2, 2);
            }
            dc.Pop();

            dc.DrawRectangle(panel, null, new Rect(headerLeft, 0, HeaderWidth, RenderSize.Height));
            dc.DrawLine(border, new Point(graphLeft, 0), new Point(graphLeft, RenderSize.Height));
            DrawText("СЛОЙ", muted, 10, headerLeft + 9, 4, HeaderWidth - 16);
            var labelInset = PinTrackHeaders ? 32d : 9d;
            for (var index = 0; index < Tracks.Count; index++)
            {
                var track = Tracks[index];
                var y = RulerHeight + index * RowHeight;
                dc.DrawLine(border, new Point(headerLeft, y), new Point(RenderSize.Width, y));
                DrawText(track.Name, track.Enabled ? text : muted, 10, headerLeft + labelInset, y + 4, HeaderWidth - labelInset - 7);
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
