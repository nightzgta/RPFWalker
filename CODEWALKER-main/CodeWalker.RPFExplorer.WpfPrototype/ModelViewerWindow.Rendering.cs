using Microsoft.Win32;
using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class ModelViewerWindow
    {
        private bool RenderAsWebp => RenderFormatPicker.SelectedIndex == 1;

        private ModelRenderCamera GetRenderCamera()
        {
            var size = 512 << Math.Clamp(RenderSizePicker.SelectedIndex, 0, 3);
            var shortSide = size * 9 / 16;
            var (width, height) = RenderAspectPicker.SelectedIndex switch
            {
                1 => (size, shortSide),
                2 => (shortSide, size),
                _ => (size, size)
            };
            return new ModelRenderCamera(width, height, (float)RenderZoomSlider.Value,
                (float)(RenderFovSlider.Value * Math.PI / 180), activeBackdropMode);
        }

        private void Viewport_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateRenderCamera();
        private void RenderCameraValue_Changed(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateRenderCamera();
        private void RenderCameraChoice_Changed(object sender, SelectionChangedEventArgs e) => UpdateRenderCamera();

        private void RenderCameraToggle_Click(object sender, RoutedEventArgs e)
        {
            var enabled = RenderCameraToggle.IsChecked == true;
            RenderCameraPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            RenderCameraToggle.Content = enabled ? "Скрыть параметры камеры" : "Показать параметры камеры";
            UpdateRenderCamera();
            if (enabled) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(QuickRenderButton.BringIntoView));
        }

        private void UpdateRenderCamera()
        {
            if (renderer == null || RenderQualitySlider == null) return;
            var preview = RenderCameraToggle.IsChecked == true;
            var camera = GetRenderCamera();
            RenderZoomText.Text = $"{camera.Zoom:0.00}×";
            RenderFovText.Text = $"{RenderFovSlider.Value:0}°";
            RenderQualityText.Text = $"{RenderQualitySlider.Value:0}%";
            RenderWebpQualityPanel.Visibility = RenderAsWebp ? Visibility.Visible : Visibility.Collapsed;
            renderer.SetRenderPreview(preview ? camera : null);

            var visible = preview && ViewportContentGrid.ActualWidth > 0 && ViewportContentGrid.ActualHeight > 0;
            RenderFrameMask.Visibility = RenderFrameBorder.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (!visible) return;

            var width = ViewportContentGrid.ActualWidth;
            var height = ViewportContentGrid.ActualHeight;
            var frame = camera.FitFrame(width, height);
            RenderFrameMask.Data = new CombinedGeometry(GeometryCombineMode.Exclude,
                new RectangleGeometry(new Rect(0, 0, width, height)),
                new RectangleGeometry(new Rect(frame.X, frame.Y, frame.Width, frame.Height)));
            RenderFrameBorder.Width = frame.Width;
            RenderFrameBorder.Height = frame.Height;
            RenderFrameLabel.Text = $"{camera.Width} × {camera.Height} · {(RenderAsWebp ? "WebP" : "PNG")}";
        }

        private void QuickRenderButton_Click(object sender, RoutedEventArgs e)
        {
            if (renderer == null || currentScene == null)
            {
                StatusText.Text = "Сцена ещё не готова";
                return;
            }

            var webp = RenderAsWebp;
            var extension = webp ? ".webp" : ".png";
            var dialog = new SaveFileDialog
            {
                Filter = webp ? "WebP|*.webp" : "PNG|*.png",
                DefaultExt = extension,
                FileName = Sanitize(Path.GetFileNameWithoutExtension(displayName)) + "_render" + extension
            };
            if (dialog.ShowDialog(this) != true) return;

            try
            {
                int? webpQuality = webp ? (int)Math.Round(RenderQualitySlider.Value) : null;
                if (!renderer.CaptureOffscreen(dialog.FileName, GetRenderCamera(), webpQuality))
                {
                    StatusText.Text = "Кадр ещё не готов";
                    return;
                }
                StatusText.Text = "Кадр сохранён: " + Path.GetFileName(dialog.FileName);
            }
            catch (Exception ex)
            {
                StatusText.Text = "Ошибка рендера: " + ex.Message;
            }
        }
    }
}
