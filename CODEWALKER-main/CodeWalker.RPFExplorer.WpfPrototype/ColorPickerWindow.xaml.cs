using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class ColorPickerWindow : Window
    {
        private bool updating;
        private bool draggingSv;
        private bool draggingHue;
        private double hue; // 0..360
        private double sat; // 0..1
        private double val; // 0..1

        public Color SelectedColor { get; private set; }
        public string SelectedHex => $"#{SelectedColor.R:X2}{SelectedColor.G:X2}{SelectedColor.B:X2}";

        public ColorPickerWindow(Color initialColor)
        {
            InitializeComponent();
            SelectedColor = Color.FromRgb(initialColor.R, initialColor.G, initialColor.B);
            OldSwatch.Background = new SolidColorBrush(SelectedColor);
            Loaded += (_, __) => SetFromRgb(SelectedColor, updateHsv: true);
        }

        private void SetFromRgb(Color c, bool updateHsv)
        {
            updating = true;
            try
            {
                SelectedColor = Color.FromRgb(c.R, c.G, c.B);
                RedSlider.Value = c.R;
                GreenSlider.Value = c.G;
                BlueSlider.Value = c.B;
                RedValueText.Text = c.R.ToString();
                GreenValueText.Text = c.G.ToString();
                BlueValueText.Text = c.B.ToString();

                if (updateHsv)
                {
                    RgbToHsv(c, out hue, out sat, out val);
                }

                UpdateVisualMarkers();
            }
            finally
            {
                updating = false;
            }
        }

        private void SetFromHsv()
        {
            var c = HsvToRgb(hue, sat, val);
            SetFromRgb(c, updateHsv: false);
        }

        private void UpdateVisualMarkers()
        {
            var pureHue = HsvToRgb(hue, 1.0, 1.0);
            HueBaseRect.Fill = new SolidColorBrush(pureHue);
            NewSwatch.Background = new SolidColorBrush(SelectedColor);
            RgbSummaryText.Text = $"RGB({SelectedColor.R}, {SelectedColor.G}, {SelectedColor.B})";
            HexBadgeText.Text = SelectedHex;

            if (SvSurface.ActualWidth > 0 && SvSurface.ActualHeight > 0)
            {
                var cx = sat * SvSurface.ActualWidth;
                var cy = (1.0 - val) * SvSurface.ActualHeight;
                Canvas.SetLeft(SvCursorOuter, cx - 7);
                Canvas.SetTop(SvCursorOuter, cy - 7);
                Canvas.SetLeft(SvCursorInner, cx - 5);
                Canvas.SetTop(SvCursorInner, cy - 5);
            }

            if (HueBar.ActualWidth > 0)
            {
                var hx = (hue / 360.0) * HueBar.ActualWidth;
                Canvas.SetLeft(HueMarker, Math.Clamp(hx - 3, 0, Math.Max(0, HueBar.ActualWidth - 6)));
                Canvas.SetTop(HueMarker, 0);
            }
        }

        private void RgbSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (updating) return;
            var r = (byte)Math.Clamp((int)Math.Round(RedSlider.Value), 0, 255);
            var g = (byte)Math.Clamp((int)Math.Round(GreenSlider.Value), 0, 255);
            var b = (byte)Math.Clamp((int)Math.Round(BlueSlider.Value), 0, 255);
            SetFromRgb(Color.FromRgb(r, g, b), updateHsv: true);
        }

        private void SvSurface_MouseDown(object sender, MouseButtonEventArgs e)
        {
            draggingSv = true;
            SvSurface.CaptureMouse();
            ApplySvPoint(e.GetPosition(SvSurface));
        }

        private void SvSurface_MouseMove(object sender, MouseEventArgs e)
        {
            if (draggingSv) ApplySvPoint(e.GetPosition(SvSurface));
        }

        private void SvSurface_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (!draggingSv) return;
            draggingSv = false;
            SvSurface.ReleaseMouseCapture();
        }

        private void ApplySvPoint(Point pt)
        {
            if (SvSurface.ActualWidth <= 0 || SvSurface.ActualHeight <= 0) return;
            sat = Math.Clamp(pt.X / SvSurface.ActualWidth, 0.0, 1.0);
            val = Math.Clamp(1.0 - (pt.Y / SvSurface.ActualHeight), 0.0, 1.0);
            SetFromHsv();
        }

        private void HueBar_MouseDown(object sender, MouseButtonEventArgs e)
        {
            draggingHue = true;
            HueBar.CaptureMouse();
            ApplyHuePoint(e.GetPosition(HueBar));
        }

        private void HueBar_MouseMove(object sender, MouseEventArgs e)
        {
            if (draggingHue) ApplyHuePoint(e.GetPosition(HueBar));
        }

        private void HueBar_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (!draggingHue) return;
            draggingHue = false;
            HueBar.ReleaseMouseCapture();
        }

        private void ApplyHuePoint(Point pt)
        {
            if (HueBar.ActualWidth <= 0) return;
            hue = Math.Clamp(pt.X / HueBar.ActualWidth, 0.0, 1.0) * 360.0;
            SetFromHsv();
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) { DialogResult = false; e.Handled = true; }
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
        private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;

        private static void RgbToHsv(Color c, out double h, out double s, out double v)
        {
            double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b));
            double min = Math.Min(r, Math.Min(g, b));
            double delta = max - min;
            v = max;
            s = max <= 1e-6 ? 0.0 : delta / max;
            if (delta <= 1e-6) { h = 0.0; return; }
            if (Math.Abs(max - r) < 1e-6) h = 60.0 * (((g - b) / delta) % 6.0);
            else if (Math.Abs(max - g) < 1e-6) h = 60.0 * (((b - r) / delta) + 2.0);
            else h = 60.0 * (((r - g) / delta) + 4.0);
            if (h < 0) h += 360.0;
        }

        private static Color HsvToRgb(double h, double s, double v)
        {
            h = ((h % 360.0) + 360.0) % 360.0;
            double c = v * s;
            double x = c * (1.0 - Math.Abs((h / 60.0) % 2.0 - 1.0));
            double m = v - c;
            double r, g, b;
            if (h < 60) { r = c; g = x; b = 0; }
            else if (h < 120) { r = x; g = c; b = 0; }
            else if (h < 180) { r = 0; g = c; b = x; }
            else if (h < 240) { r = 0; g = x; b = c; }
            else if (h < 300) { r = x; g = 0; b = c; }
            else { r = c; g = 0; b = x; }
            byte Byte(double u) => (byte)Math.Clamp((int)Math.Round((u + m) * 255.0), 0, 255);
            return Color.FromRgb(Byte(r), Byte(g), Byte(b));
        }
    }
}
