using System;
using System.Diagnostics;
using System.IO;
using System.Windows;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class UnsupportedFormatWindow : Window
    {
        private readonly string sourcePath;
        private readonly Action openRaw;

        public UnsupportedFormatWindow(string sourcePath, string displayName, Action openRaw = null)
        {
            InitializeComponent();
            this.sourcePath = sourcePath;
            this.openRaw = openRaw;
            var name = string.IsNullOrWhiteSpace(displayName) ? Path.GetFileName(sourcePath) : displayName;
            Title = name + " — WPF Explorer";
            TitleText.Text = name;
            ActionText.Text = "WinForms action: " + WpfFileRouting.GetLegacyAction(name);
            PathText.Text = sourcePath ?? string.Empty;
            ReasonText.Text = WpfFileRouting.TryGetUnsupportedReason(name, out var reason)
                ? reason
                : "Для этого типа пока нет отдельного WPF viewer/editor.";
        }

        private void OpenRaw_Click(object sender, RoutedEventArgs e)
        {
            if (openRaw != null) { openRaw(); Close(); return; }
            if (File.Exists(sourcePath))
            {
                new PreviewWindow(sourcePath, Path.GetFileName(sourcePath)) { Owner = this }.Show();
                Close();
            }
        }

        private void OpenExternal_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (File.Exists(sourcePath))
                    Process.Start(new ProcessStartInfo { FileName = sourcePath, UseShellExecute = true });
                else if (Directory.Exists(sourcePath))
                    Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = "\"" + sourcePath + "\"", UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Не удалось открыть файл", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();
    }
}
