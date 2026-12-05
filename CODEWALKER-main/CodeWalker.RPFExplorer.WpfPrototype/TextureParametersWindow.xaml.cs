using System;
using System.Linq;
using System.Windows;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class TextureParametersWindow : Window
    {
        public string SelectedFormat => FormatBox.SelectedItem as string;
        public int SelectedMipLevels => MipBox.SelectedItem is int value ? value : 1;
        public string SelectedUsage => UsageBox.SelectedItem as string;

        public TextureParametersWindow(string name, string currentFormat, int currentMips, string currentUsage)
        {
            InitializeComponent(); TextureNameText.Text = name;
            FormatBox.ItemsSource = new[] { "DXT1", "DXT3", "DXT5", "BC7", "A8R8G8B8" };
            var normalized = (currentFormat ?? string.Empty).Replace("D3DFMT_", string.Empty);
            FormatBox.SelectedItem = FormatBox.Items.Cast<string>().FirstOrDefault(x => string.Equals(x, normalized, StringComparison.OrdinalIgnoreCase)) ?? "DXT5";
            MipBox.ItemsSource = Enumerable.Range(1, 16).ToArray(); MipBox.SelectedItem = Math.Max(1, Math.Min(16, currentMips));
            UsageBox.ItemsSource = new[] { "UNKNOWN", "DEFAULT", "DIFFUSE", "NORMAL", "SPECULAR", "DETAIL", "EMISSIVE", "TINTPALETTE", "DIFFUSEALPHAOPAQUE", "SKIPPROCESSING" };
            UsageBox.SelectedItem = UsageBox.Items.Cast<string>().FirstOrDefault(x => string.Equals(x, currentUsage, StringComparison.OrdinalIgnoreCase)) ?? "UNKNOWN";
        }

        private void Apply_Click(object sender, RoutedEventArgs e) => DialogResult = true;
    }
}
