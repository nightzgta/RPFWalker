using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class ModelBatchRenderWindow : Window
    {
        private readonly List<string> files = new List<string>(); private CancellationTokenSource cancellation; private readonly ToolPreferences preferences = ToolPreferences.Load();
        public ModelBatchRenderWindow(IEnumerable<string> initialFiles = null) { InitializeComponent(); OutputBox.Text = string.IsNullOrWhiteSpace(preferences.BatchRenderOutput) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Model Renders") : preferences.BatchRenderOutput; TransparentCheck.IsChecked = preferences.BatchTransparent; foreach (ComboBoxItem item in FormatBox.Items) if (string.Equals(item.Tag?.ToString(), preferences.BatchRenderFormat, StringComparison.OrdinalIgnoreCase)) FormatBox.SelectedItem = item; AddFiles(initialFiles ?? Array.Empty<string>()); Closing += (_, __) => { preferences.BatchRenderOutput = OutputBox.Text.Trim(); preferences.BatchTransparent = TransparentCheck.IsChecked == true; preferences.BatchRenderFormat = (FormatBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "png"; preferences.Save(); }; }
        private void AddFiles(IEnumerable<string> paths) { foreach (var path in paths.Where(File.Exists).Where(IsModel)) if (!files.Contains(path, StringComparer.OrdinalIgnoreCase)) files.Add(path); RefreshList(); }
        private void RefreshList() { FilesList.ItemsSource = null; FilesList.ItemsSource = files; StatusText.Text = files.Count + " моделей в очереди"; }
        private void Add_Click(object sender, RoutedEventArgs e) { var dialog = new OpenFileDialog { Multiselect = true, Filter = "GTA models|*.ydr;*.ydd;*.yft" }; if (dialog.ShowDialog(this) == true) AddFiles(dialog.FileNames); }
        private void Remove_Click(object sender, RoutedEventArgs e) { foreach (var path in FilesList.SelectedItems.Cast<string>().ToArray()) files.Remove(path); RefreshList(); }
        private void Browse_Click(object sender, RoutedEventArgs e) { var dialog = new OpenFolderDialog { InitialDirectory = OutputBox.Text }; if (dialog.ShowDialog(this) == true) OutputBox.Text = dialog.FolderName; }
        private void Cancel_Click(object sender, RoutedEventArgs e) => cancellation?.Cancel();
        private void Window_DragOver(object sender, DragEventArgs e) { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; }
        private void Window_Drop(object sender, DragEventArgs e) { if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) AddFiles(paths.SelectMany(path => Directory.Exists(path) ? Directory.EnumerateFiles(path, "*.*", SearchOption.TopDirectoryOnly) : new[] { path })); }
        private async void Run_Click(object sender, RoutedEventArgs e)
        {
            var views = new List<string>(); if (FrontCheck.IsChecked == true) views.Add("front"); if (SideCheck.IsChecked == true) views.Add("side"); if (TopCheck.IsChecked == true) views.Add("top");
            if (files.Count == 0 || views.Count == 0) { StatusText.Text = "Добавьте модели и выберите хотя бы один вид"; return; }
            Directory.CreateDirectory(OutputBox.Text); cancellation = new CancellationTokenSource(); RunButton.IsEnabled = false; CancelButton.IsEnabled = true; Progress.Maximum = files.Count; Progress.Value = 0;
            try
            {
                foreach (var path in files.ToArray())
                {
                    cancellation.Token.ThrowIfCancellationRequested(); var viewer = new ModelViewerWindow(path, Path.GetFileName(path), path) { Owner = this, ShowInTaskbar = false, ShowActivated = false, Left = SystemParameters.VirtualScreenLeft - 2400, Top = SystemParameters.VirtualScreenTop, Width = 900, Height = 760 };
                    try { viewer.Show(); await viewer.WaitUntilReadyAsync(); await viewer.RenderPresetsAsync(OutputBox.Text, views, TransparentCheck.IsChecked == true, ((FormatBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "webp"), new Progress<string>(text => StatusText.Text = text), cancellation.Token); }
                    finally { viewer.Close(); }
                    Progress.Value++;
                }
                StatusText.Text = "Готово: " + files.Count + " моделей · " + OutputBox.Text;
            }
            catch (OperationCanceledException) { StatusText.Text = "Пакетный рендер отменён"; }
            catch (Exception ex) { StatusText.Text = "Render error: " + ex.Message; }
            finally { cancellation.Dispose(); cancellation = null; RunButton.IsEnabled = true; CancelButton.IsEnabled = false; }
        }
        private static bool IsModel(string path) { var ext = Path.GetExtension(path).ToLowerInvariant(); return ext == ".ydr" || ext == ".ydd" || ext == ".yft"; }
    }
}
