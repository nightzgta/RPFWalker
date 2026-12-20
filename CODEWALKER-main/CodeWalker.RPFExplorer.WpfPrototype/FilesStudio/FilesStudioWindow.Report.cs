using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace CodeWalker.RpfExplorer.WpfPrototype;

public partial class FilesStudioWindow
{
    private readonly Dictionary<string, int> formats = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<StudioKind> present = [];
    private int physical, archives, nested;

    private void ResetReport()
    {
        physical = archives = nested = 0;
        formats.Clear();
        present.Clear();
        ReportIssues.Visibility = Visibility.Collapsed;
        ReportButton.Content = "Индекс и форматы";
        if (IndexReport.IsOpen) UpdateReport();
    }

    private void AddToReport(List<StudioAsset> batch)
    {
        foreach (var asset in batch)
        {
            present.Add(asset.Kind);
            string ext = asset.File.Extension;
            formats[ext] = formats.GetValueOrDefault(ext) + 1;
            if (asset.File.Entry.Length == 0)
            {
                physical++;
                if (asset.Kind == StudioKind.Archive) archives++;
            }
            else if (asset.Kind == StudioKind.Archive) nested++;
        }
        ReportButton.Content = $"Индекс  ·  {archives:N0} RPF  ·  {formats.Count:N0} форматов";
        if (IndexReport.IsOpen) UpdateReport();
    }

    private static string ExtensionName(string ext) => ext.Length == 0 ? "Без расширения" : ext;
    private void ReportClick(object sender, RoutedEventArgs e) => ShowReport();
    private void HideReport(object sender, RoutedEventArgs e) => IndexReport.IsOpen = false;
    private void ShowReport()
    {
        ExtensionQuery.Clear();
        UpdateReport();
        IndexReport.IsOpen = true;
        ExtensionQuery.Focus();
    }

    private void ExtensionQueryChanged(object sender, TextChangedEventArgs e)
    {
        if (IndexReport.IsOpen) UpdateReport();
    }

    private void UpdateReport()
    {
        ReportSummary.Text = $"{entries.Count:N0} файлов   ·   {(scanning ? "Идёт индексация" : warnings != null ? "Есть пропуски" : "Готово")}\n" +
            $"На диске  {physical:N0}   ·   Внутри RPF  {entries.Count - physical:N0}\n" +
            $"Архивы  {archives:N0}   ·   Вложенные RPF  {nested:N0}";
        void SelectFormat(string value)
        {
            IndexReport.IsOpen = false;
            extension = value;
            Apply();
        }
        FormatRows.Children.Clear();
        FormatRows.Children.Add(Row("Все форматы", "\uECA5", entries.Count, extension == null, () => SelectFormat(null)));
        var term = ExtensionQuery.Text.Trim();
        foreach (var (ext, count) in formats.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key))
        {
            string name = ExtensionName(ext);
            if (name.Contains(term, StringComparison.OrdinalIgnoreCase))
                FormatRows.Children.Add(Row(name, "\uE7C3", count, extension == ext, () => SelectFormat(ext)));
        }
    }
}
