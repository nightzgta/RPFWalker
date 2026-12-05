using CodeWalker.Utils;
using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class ImageViewerWindow : Window
    {
        private const double MinimumZoom = 0.05;
        private const double MaximumZoom = 32.0;
        private readonly string filePath;
        private BitmapSource source;
        private double zoom = 1.0;
        private bool fitToWindow = true;

        public ImageViewerWindow(string filePath, string displayName)
        {
            InitializeComponent();
            this.filePath = filePath;
            Title = displayName + " — Просмотр изображений";
            TitleText.Text = displayName;
            LoadImage();
            Loaded += (_, __) => ApplyFit();
        }

        private void LoadImage()
        {
            var extension = Path.GetExtension(filePath).ToLowerInvariant();
            source = extension == ".dds" ? LoadDds(filePath) : LoadBitmap(filePath);
            Picture.Source = source;
            StatusText.Text = source.PixelWidth + " × " + source.PixelHeight + " · " + new FileInfo(filePath).Length.ToString("N0") + " bytes";
            FormatText.Text = extension.TrimStart('.').ToUpperInvariant();
        }

        private static BitmapSource LoadBitmap(string path)
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) throw new InvalidDataException("Файл не содержит изображения.");
            var bitmap = decoder.Frames[0];
            bitmap.Freeze();
            return bitmap;
        }

        private static BitmapSource LoadDds(string path)
        {
            var texture = DDSIO.GetTexture(File.ReadAllBytes(path));
            if (texture == null) throw new InvalidDataException("Не удалось прочитать DDS.");
            var width = Math.Max(1, (int)texture.Width);
            var height = Math.Max(1, (int)texture.Height);
            var pixels = YtdTextureDecoder.DecodeMipPixels(texture, 0);
            if (pixels == null || pixels.Length < checked(width * height * 4))
                throw new NotSupportedException("Формат DDS не поддерживается декодером CodeWalker.");
            var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            bitmap.Freeze();
            return bitmap;
        }

        private void SetZoom(double value, bool keepFit = false)
        {
            zoom = Math.Clamp(value, MinimumZoom, MaximumZoom);
            fitToWindow = keepFit;
            ImageScale.ScaleX = zoom;
            ImageScale.ScaleY = zoom;
            ZoomText.Text = Math.Round(zoom * 100) + "%";
        }

        private void ApplyFit()
        {
            if (source == null || ImageScroll.ViewportWidth <= 0 || ImageScroll.ViewportHeight <= 0) return;
            var horizontal = Math.Max(1, ImageScroll.ViewportWidth - 24) / source.PixelWidth;
            var vertical = Math.Max(1, ImageScroll.ViewportHeight - 24) / source.PixelHeight;
            SetZoom(Math.Min(horizontal, vertical), true);
        }

        private void ZoomIn_Click(object sender, RoutedEventArgs e) => SetZoom(zoom * 1.25);
        private void ZoomOut_Click(object sender, RoutedEventArgs e) => SetZoom(zoom / 1.25);
        private void ActualSize_Click(object sender, RoutedEventArgs e) => SetZoom(1.0);
        private void Fit_Click(object sender, RoutedEventArgs e) => ApplyFit();

        private void ImageScroll_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (fitToWindow) ApplyFit();
        }

        private void ImageScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            SetZoom(zoom * (e.Delta > 0 ? 1.15 : 1.0 / 1.15));
            e.Handled = true;
        }

        private void OpenExternal_Click(object sender, RoutedEventArgs e) =>
            Process.Start(new ProcessStartInfo { FileName = filePath, UseShellExecute = true });

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) Close();
            else if (e.Key == Key.D0 && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) SetZoom(1.0);
            else if ((e.Key == Key.Add || e.Key == Key.OemPlus) && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) SetZoom(zoom * 1.25);
            else if ((e.Key == Key.Subtract || e.Key == Key.OemMinus) && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) SetZoom(zoom / 1.25);
            else return;
            e.Handled = true;
        }
    }
}
