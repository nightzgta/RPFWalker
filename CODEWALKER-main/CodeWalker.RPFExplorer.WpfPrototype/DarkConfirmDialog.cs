using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>
    /// Compact dark confirmation dialog styled for RPF Walker (replaces bright native Win32 MessageBox).
    /// </summary>
    internal sealed class DarkConfirmDialog : Window
    {
        private MessageBoxResult result = MessageBoxResult.Cancel;

        private DarkConfirmDialog(
            string title,
            string message,
            string yesLabel,
            string noLabel,
            string cancelLabel,
            bool allowCancel)
        {
            Title = title ?? "Подтверждение";
            Width = 430;
            SizeToContent = SizeToContent.Height;
            MinWidth = 360;
            MaxWidth = 520;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;

            var card = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(10)
            };
            card.SetResourceReference(Border.BackgroundProperty, "Canvas");
            card.SetResourceReference(Border.BorderBrushProperty, "BorderStrong");
            card.Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 18,
                ShadowDepth = 4,
                Opacity = 0.55,
                Color = Colors.Black
            };

            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // Header bar
            var header = new Border
            {
                CornerRadius = new CornerRadius(7, 7, 0, 0),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(14, 10, 10, 10)
            };
            header.SetResourceReference(Border.BackgroundProperty, "Panel");
            header.SetResourceReference(Border.BorderBrushProperty, "Border");
            header.MouseLeftButtonDown += (_, e) =>
            {
                if (e.ChangedButton == MouseButton.Left)
                {
                    try { DragMove(); } catch { }
                }
            };

            var headerDock = new DockPanel();
            var badge = new Border
            {
                Width = 8,
                Height = 8,
                CornerRadius = new CornerRadius(4),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            badge.SetResourceReference(Border.BackgroundProperty, "Accent");
            DockPanel.SetDock(badge, Dock.Left);

            var closeBtn = new Button
            {
                Content = "✕",
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center
            };
            closeBtn.SetResourceReference(FrameworkElement.StyleProperty, "ChromeButton");
            closeBtn.Click += (_, __) =>
            {
                result = allowCancel ? MessageBoxResult.Cancel : MessageBoxResult.No;
                DialogResult = false;
            };
            DockPanel.SetDock(closeBtn, Dock.Right);

            var titleTb = new TextBlock
            {
                Text = Title,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            titleTb.SetResourceReference(TextBlock.ForegroundProperty, "Text");

            headerDock.Children.Add(badge);
            headerDock.Children.Add(closeBtn);
            headerDock.Children.Add(titleTb);
            header.Child = headerDock;
            Grid.SetRow(header, 0);
            root.Children.Add(header);

            // Message body
            var msgTb = new TextBlock
            {
                Text = message ?? string.Empty,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(16, 16, 16, 14),
                LineHeight = 18
            };
            msgTb.SetResourceReference(TextBlock.ForegroundProperty, "Text");
            Grid.SetRow(msgTb, 1);
            root.Children.Add(msgTb);

            // Footer buttons
            var footer = new Border
            {
                CornerRadius = new CornerRadius(0, 0, 7, 7),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(14, 10, 14, 12)
            };
            footer.SetResourceReference(Border.BackgroundProperty, "CanvasDeep");
            footer.SetResourceReference(Border.BorderBrushProperty, "Border");

            var btnPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };

            var yesBtn = new Button
            {
                Content = string.IsNullOrWhiteSpace(yesLabel) ? "Сохранить" : yesLabel,
                MinWidth = 92,
                Height = 28,
                Padding = new Thickness(12, 0, 12, 0),
                IsDefault = true
            };
            yesBtn.SetResourceReference(FrameworkElement.StyleProperty, "GoldButton");
            yesBtn.Click += (_, __) =>
            {
                result = MessageBoxResult.Yes;
                DialogResult = true;
            };

            var noBtn = new Button
            {
                Content = string.IsNullOrWhiteSpace(noLabel) ? "Не сохранять" : noLabel,
                MinWidth = 92,
                Height = 28,
                Padding = new Thickness(12, 0, 12, 0),
                Margin = new Thickness(8, 0, 0, 0),
                IsCancel = !allowCancel
            };
            noBtn.SetResourceReference(FrameworkElement.StyleProperty, "OutlineButton");
            noBtn.Click += (_, __) =>
            {
                result = MessageBoxResult.No;
                DialogResult = true;
            };

            btnPanel.Children.Add(yesBtn);
            btnPanel.Children.Add(noBtn);

            if (allowCancel)
            {
                var cancelBtn = new Button
                {
                    Content = string.IsNullOrWhiteSpace(cancelLabel) ? "Отмена" : cancelLabel,
                    MinWidth = 78,
                    Height = 28,
                    Padding = new Thickness(12, 0, 12, 0),
                    Margin = new Thickness(8, 0, 0, 0),
                    IsCancel = true
                };
                cancelBtn.SetResourceReference(FrameworkElement.StyleProperty, "OutlineButton");
                cancelBtn.Click += (_, __) =>
                {
                    result = MessageBoxResult.Cancel;
                    DialogResult = false;
                };
                btnPanel.Children.Add(cancelBtn);
            }

            footer.Child = btnPanel;
            Grid.SetRow(footer, 2);
            root.Children.Add(footer);

            card.Child = root;
            Content = card;

            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    result = allowCancel ? MessageBoxResult.Cancel : MessageBoxResult.No;
                    DialogResult = false;
                }
            };
        }

        public static MessageBoxResult Show(
            Window owner,
            string title,
            string message,
            bool allowCancel = true,
            string yesLabel = "Сохранить",
            string noLabel = "Не сохранять",
            string cancelLabel = "Отмена")
        {
            var dlg = new DarkConfirmDialog(title, message, yesLabel, noLabel, cancelLabel, allowCancel);
            if (owner != null && owner.IsLoaded && owner.IsVisible)
            {
                dlg.Owner = owner;
            }
            dlg.ShowDialog();
            return dlg.result;
        }
    }
}
