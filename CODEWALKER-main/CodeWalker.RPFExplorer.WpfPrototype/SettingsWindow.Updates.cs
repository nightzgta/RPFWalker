using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class SettingsWindow
    {
        private const string ReleasesPage = "https://github.com/nightzgta/RPFWalker/releases";
        private static readonly HttpClient releaseClient = new() { Timeout = TimeSpan.FromSeconds(10) };
        private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
        {
            if (!CheckUpdatesButton.IsEnabled) return;
            CheckUpdatesButton.IsEnabled = false;
            UpdateCheckStatus.Text = "Проверяю GitHub Releases…";
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/nightzgta/RPFWalker/releases/latest");
                request.Headers.UserAgent.ParseAdd("RPF-Walker");
                request.Headers.Accept.ParseAdd("application/vnd.github+json");
                using var response = await releaseClient.SendAsync(request);
                response.EnsureSuccessStatusCode();
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var release = json.RootElement;
                var tag = release.GetProperty("tag_name").GetString();
                var fileVersion = FileVersionInfo.GetVersionInfo(typeof(SettingsWindow).Assembly.Location);
                var installed = new Version(fileVersion.FileMajorPart, fileVersion.FileMinorPart, fileVersion.FileBuildPart);
                if (!Version.TryParse(tag?.TrimStart('v', 'V'), out var latest))
                    throw new FormatException("Не удалось прочитать номер версии из GitHub Releases.");
                if (!IsLoaded || !IsVisible) return;
                var result = latest > installed ? $"Доступна версия {tag}" : $"Установлена актуальная версия {installed}";
                var dialog = new Window
                {
                    Title = "Проверка обновлений", Owner = this, Width = 560, Height = 410, MinWidth = 440, MinHeight = 300,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner
                };
                dialog.SetResourceReference(BackgroundProperty, "Canvas");
                dialog.SetResourceReference(ForegroundProperty, "Text");
                var panel = new DockPanel { Margin = new Thickness(18) };
                var heading = new TextBlock
                {
                    Text = result,
                    FontSize = 19, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12)
                };
                DockPanel.SetDock(heading, Dock.Top);
                panel.Children.Add(heading);
                var buttons = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
                DockPanel.SetDock(buttons, Dock.Bottom);
                panel.Children.Add(buttons);
                void AddLink(string label, string url)
                {
                    var button = new Button { Content = label, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 0, 6, 0) };
                    button.SetResourceReference(StyleProperty, "OutlineButton");
                    button.Click += (_, _) =>
                    {
                        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
                        catch (Exception ex) { MessageBox.Show(dialog, ex.Message, "Не удалось открыть ссылку", MessageBoxButton.OK, MessageBoxImage.Error); }
                    };
                    buttons.Children.Add(button);
                }
                foreach (var asset in release.GetProperty("assets").EnumerateArray())
                {
                    var name = asset.GetProperty("name").GetString() ?? "";
                    var raw = asset.GetProperty("browser_download_url").GetString();
                    if (!Uri.TryCreate(raw, UriKind.Absolute, out var url) || url.Scheme != "https" ||
                        url.Host != "github.com" || !url.AbsolutePath.StartsWith("/nightzgta/RPFWalker/releases/download/", StringComparison.Ordinal))
                        continue;
                    if (name.EndsWith("-Setup.exe", StringComparison.OrdinalIgnoreCase)) AddLink("Setup", url.AbsoluteUri);
                    if (name.EndsWith("-Portable.zip", StringComparison.OrdinalIgnoreCase)) AddLink("Portable ZIP", url.AbsoluteUri);
                }
                AddLink("GitHub Releases", ReleasesPage);
                var notes = new TextBox
                {
                    Text = release.GetProperty("body").GetString() ?? "",
                    IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                };
                panel.Children.Add(notes);
                dialog.Content = panel;
                UpdateCheckStatus.Text = result;
                dialog.ShowDialog();
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or FormatException or KeyNotFoundException or InvalidOperationException)
            {
                UpdateCheckStatus.Text = "Не удалось проверить обновления · " + ex.Message;
            }
            finally { CheckUpdatesButton.IsEnabled = true; }
        }
    }
}
