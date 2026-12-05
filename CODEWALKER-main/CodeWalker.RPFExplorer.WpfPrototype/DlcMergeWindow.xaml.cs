using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class DlcMergeWindow : Window
    {
        private readonly List<GroupRow> groups = new List<GroupRow>();
        public DlcMergeWindow(string initialSource = null) { InitializeComponent(); SourceBox.Text = initialSource ?? string.Empty; GroupsGrid.ItemsSource = groups; }
        private void Source_Click(object sender, RoutedEventArgs e) => Pick(SourceBox);
        private void Target_Click(object sender, RoutedEventArgs e) => Pick(TargetBox);
        private void Pick(System.Windows.Controls.TextBox box) { var dialog = new OpenFileDialog { Filter = "RPF archive|*.rpf" }; if (dialog.ShowDialog(this) == true) box.Text = dialog.FileName; }
        private async void Analyze_Click(object sender, RoutedEventArgs e)
        {
            if (!ValidatePaths()) return; SetBusy(true, "Анализ архивов…"); var manifest = Path.Combine(CacheManager.ForSource("DlcMerge", SourceBox.Text + "|" + TargetBox.Text), "analysis.txt");
            try { await RunHostAsync("--dlc-merge-analyze", SourceBox.Text, TargetBox.Text, manifest); LoadManifest(manifest); StatusText.Text = "Найдено групп: " + groups.Count; TransferButton.IsEnabled = groups.Count > 0; }
            catch (Exception ex) { LoadLog(manifest + ".log"); StatusText.Text = "Analyze error: " + ex.Message; }
            finally { SetBusy(false, null); }
        }
        private async void Transfer_Click(object sender, RoutedEventArgs e)
        {
            var selected = groups.Where(group => group.Selected).ToList(); if (selected.Count == 0) { StatusText.Text = "Выберите группы"; return; }
            if (MessageBox.Show(this, "Целевой dlc.rpf будет изменён. Перенести " + selected.Count + " групп?", "DLC Merge", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            var result = Path.Combine(CacheManager.ForSource("DlcMerge", SourceBox.Text + "|" + TargetBox.Text), "transfer.txt"); SetBusy(true, "Перенос и проверка целевого архива…");
            try { await RunHostAsync(new[] { "--dlc-merge-transfer", SourceBox.Text, TargetBox.Text, result }.Concat(selected.Select(group => group.Key)).ToArray()); LoadLog(result + ".log"); StatusText.Text = File.Exists(result) ? File.ReadAllText(result).Replace(Environment.NewLine, " · ").Trim(' ', '·') : "Перенос завершён"; groups.Clear(); GroupsGrid.ItemsSource = null; GroupsGrid.ItemsSource = groups; }
            catch (Exception ex) { LoadLog(result + ".log"); StatusText.Text = "Transfer error: " + ex.Message; }
            finally { SetBusy(false, null); }
        }
        private void LoadManifest(string path) { groups.Clear(); foreach (var line in File.ReadLines(path)) { var parts = line.Split('|'); if (parts.Length < 6 || parts[0] != "GROUP") continue; groups.Add(new GroupRow { Selected = true, Key = Decode(parts[1]), Name = Decode(parts[2]), Summary = Decode(parts[3]), Status = Decode(parts[4]), Files = int.TryParse(parts[5], out var count) ? count : 0 }); } GroupsGrid.ItemsSource = null; GroupsGrid.ItemsSource = groups; LoadLog(path + ".log"); }
        private void LoadLog(string path) { if (File.Exists(path)) LogBox.Text = File.ReadAllText(path); LogBox.ScrollToEnd(); }
        private bool ValidatePaths() { if (!File.Exists(SourceBox.Text) || !File.Exists(TargetBox.Text)) { StatusText.Text = "Выберите существующие source и target dlc.rpf"; return false; } if (string.Equals(Path.GetFullPath(SourceBox.Text), Path.GetFullPath(TargetBox.Text), StringComparison.OrdinalIgnoreCase)) { StatusText.Text = "Источник и цель должны отличаться"; return false; } return true; }
        private void SetBusy(bool busy, string text) { AnalyzeButton.IsEnabled = !busy; TransferButton.IsEnabled = !busy && groups.Count > 0; if (text != null) StatusText.Text = text; }
        private static async Task RunHostAsync(params string[] arguments) { var host = ConverterExecutable.Modern; if (!File.Exists(host)) throw new FileNotFoundException("DLC Merge backend не найден", host); var start = new ProcessStartInfo { FileName = host, UseShellExecute = false, CreateNoWindow = true }; foreach (var argument in arguments) start.ArgumentList.Add(argument); using var process = Process.Start(start) ?? throw new InvalidOperationException("DLC Merge backend не запущен"); await process.WaitForExitAsync(); if (process.ExitCode != 0 && process.ExitCode != 3) throw new InvalidOperationException("backend code " + process.ExitCode); }
        private static string Decode(string value) => Encoding.UTF8.GetString(Convert.FromBase64String(value));
        private sealed class GroupRow { public bool Selected { get; set; } public string Key { get; set; } public string Name { get; set; } public string Summary { get; set; } public string Status { get; set; } public int Files { get; set; } }
    }
}
