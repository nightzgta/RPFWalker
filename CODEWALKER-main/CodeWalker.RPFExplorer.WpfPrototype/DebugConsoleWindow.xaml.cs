using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class DebugConsoleWindow : Window
    {
        private readonly List<string> allLines = new List<string>();
        private readonly Action<string> logSink;
        private bool paused;

        public DebugConsoleWindow()
        {
            InitializeComponent();
            logSink = AppendLog;
            var existing = AppLog.ReadAll();
            if (!string.IsNullOrWhiteSpace(existing)) allLines.AddRange(existing.Split(new[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries));
            AppLog.MessageWritten += logSink;
            RefreshVisibleLog(false);
            StatusText.Text = "Консоль подключена · новые сообщения появляются автоматически";
            Closed += (_, __) => AppLog.MessageWritten -= logSink;
        }

        private void AppendLog(string line)
        {
            if (Dispatcher.HasShutdownStarted) return;
            if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(new Action(() => AppendLog(line))); return; }
            allLines.Add(line ?? string.Empty);
            if (MatchesFilter(line)) RefreshVisibleLog(false);
            StatusText.Text = $"Сообщений: {allLines.Count}";
        }

        private bool MatchesFilter(string line)
        {
            var filter = FilterBox?.Text?.Trim();
            return string.IsNullOrEmpty(filter) || (line ?? string.Empty).IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void RefreshVisibleLog(bool scroll)
        {
            LogBox.Text = string.Join(Environment.NewLine, allLines.Where(MatchesFilter));
            if (LogBox.Text.Length > 0) LogBox.AppendText(Environment.NewLine);
            if (scroll && !paused) LogBox.ScrollToEnd();
        }

        private void FilterBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => RefreshVisibleLog(true);
        private void PauseButton_Click(object sender, RoutedEventArgs e) { paused = !paused; PauseButton.Content = paused ? "Продолжить" : "Пауза"; if (!paused) LogBox.ScrollToEnd(); }

        private void Copy_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(LogBox.Text)) return;
            try { Clipboard.SetText(LogBox.Text); StatusText.Text = "Лог скопирован в буфер обмена"; } catch { StatusText.Text = "Не удалось скопировать лог"; }
        }

        private void Clear_Click(object sender, RoutedEventArgs e) { allLines.Clear(); LogBox.Clear(); AppLog.Clear(); StatusText.Text = "Журнал очищен"; }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new SaveFileDialog { Filter = "Log files|*.log|Text files|*.txt|All files|*.*", FileName = "rpf-explorer-debug.log" };
            if (dialog.ShowDialog(this) != true) return;
            try { System.IO.File.WriteAllText(dialog.FileName, LogBox.Text); StatusText.Text = "Сохранено: " + dialog.FileName; }
            catch (Exception ex) { StatusText.Text = "Ошибка сохранения: " + ex.Message; }
        }
    }
}
