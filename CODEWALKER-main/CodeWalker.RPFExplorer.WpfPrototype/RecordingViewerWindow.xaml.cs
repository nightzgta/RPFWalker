using CodeWalker.GameFiles;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Xml;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>
    /// Typed WPF viewer for the two recording resource formats.  The table is
    /// backed by the same Core models used by the WinForms YwrForm/YvrForm and
    /// the XML editor is converted back through XmlMeta so edits preserve the
    /// original resource writer and can be committed into an RPF archive.
    /// </summary>
    public partial class RecordingViewerWindow : Window
    {
        private readonly string sourcePath;
        private readonly string displayName;
        private readonly string extension;
        private readonly Func<string, Task> saveCallback;
        private readonly List<RecordingRow> allRows = new List<RecordingRow>();
        private string xmlPath;

        public RecordingViewerWindow(string sourcePath, string displayName, Func<string, Task> saveCallback = null)
        {
            InitializeComponent();
            this.sourcePath = sourcePath ?? throw new ArgumentNullException(nameof(sourcePath));
            this.displayName = string.IsNullOrWhiteSpace(displayName) ? Path.GetFileName(sourcePath) : displayName;
            extension = Path.GetExtension(sourcePath).ToLowerInvariant();
            this.saveCallback = saveCallback;
            TitleText.Text = this.displayName;
            ModeBadge.Text = extension == ".yvr" ? "YVR · VEHICLE RECORDING" : "YWR · WAYPOINT RECORDING";
            Title = this.displayName + " — " + (extension == ".yvr" ? "Vehicle Records Viewer" : "Waypoint Records Viewer");
            Loaded += async (_, __) => await LoadAsync();
        }

        private async Task LoadAsync()
        {
            try
            {
                var cache = CacheManager.ForSource("RecordingViewer", sourcePath);
                Directory.CreateDirectory(cache);
                xmlPath = Path.Combine(cache, Path.GetFileName(sourcePath) + ".xml");
                if (!File.Exists(xmlPath) || File.GetLastWriteTimeUtc(xmlPath) < File.GetLastWriteTimeUtc(sourcePath))
                    await RunHostAsync("--export-file-xml", sourcePath, xmlPath);
                XmlEditor.Text = File.ReadAllText(xmlPath, Encoding.UTF8);
                LoadRows(XmlEditor.Text);
            }
            catch (Exception ex)
            {
                StatusText.Text = "Ошибка декодирования: " + ex.Message;
                DetailsText.Text = ex.ToString();
            }
        }

        private void LoadRows(string xml)
        {
            var document = new XmlDocument { PreserveWhitespace = true };
            document.LoadXml(xml);
            allRows.Clear();
            if (extension == ".ywr")
            {
                var ywr = XmlYwr.GetYwr(document, sourcePath);
                var entries = ywr?.Waypoints?.Entries?.Data;
                if (entries != null)
                {
                    for (var i = 0; i < entries.Count; i++)
                    {
                        var e = entries[i];
                        allRows.Add(new RecordingRow
                        {
                            Index = i,
                            Position = Vector(e.Position.X, e.Position.Y, e.Position.Z),
                            Control = string.Format(CultureInfo.InvariantCulture, "Unk0={0} · Unk1={1} · Unk2={2} · Unk3={3}", e.Unk0, e.Unk1, e.Unk2, e.Unk3),
                            Details = string.Format(CultureInfo.InvariantCulture, "Waypoint #{0}\nPosition: {1}\nUnk0: {2}\nUnk1: {3}\nUnk2: {4}\nUnk3: {5}", i, Vector(e.Position.X, e.Position.Y, e.Position.Z), e.Unk0, e.Unk1, e.Unk2, e.Unk3)
                        });
                    }
                }
                SummaryText.Text = string.Format(CultureInfo.InvariantCulture, "{0:N0} waypoint records · 20 bytes/record · resource version 1", allRows.Count);
                DetailsText.Text = "YWR WaypointRecordList\n\n" + (allRows.Count == 0 ? "Записи отсутствуют." : "Выберите запись в таблице для подробных полей.");
            }
            else if (extension == ".yvr")
            {
                var yvr = XmlYvr.GetYvr(document, sourcePath);
                var entries = yvr?.Records?.Entries?.data_items;
                if (entries != null)
                {
                    for (var i = 0; i < entries.Length; i++)
                    {
                        var e = entries[i];
                        allRows.Add(new RecordingRow
                        {
                            Index = i,
                            Time = e.Time.ToString(CultureInfo.InvariantCulture),
                            Position = Vector(e.Position.X, e.Position.Y, e.Position.Z),
                            Velocity = Vector(e.Velocity.X, e.Velocity.Y, e.Velocity.Z),
                            Forward = Vector(e.Forward.X, e.Forward.Y, e.Forward.Z),
                            Right = Vector(e.Right.X, e.Right.Y, e.Right.Z),
                            Control = string.Format(CultureInfo.InvariantCulture, "Steer={0:0.###} · Gas={1:0.###} · Brake={2:0.###} · Handbrake={3}", e.Steering, e.GasPedal, e.BrakePedal, e.Handbrake),
                            Details = string.Format(CultureInfo.InvariantCulture, "Vehicle record #{0}\nTime: {1}\nPosition: {2}\nVelocity: {3}\nForward: {4}\nRight: {5}\nSteering: {6:0.###}\nGas pedal: {7:0.###}\nBrake pedal: {8:0.###}\nHandbrake: {9}", i, e.Time, Vector(e.Position.X, e.Position.Y, e.Position.Z), Vector(e.Velocity.X, e.Velocity.Y, e.Velocity.Z), Vector(e.Forward.X, e.Forward.Y, e.Forward.Z), Vector(e.Right.X, e.Right.Y, e.Right.Z), e.Steering, e.GasPedal, e.BrakePedal, e.Handbrake)
                        });
                    }
                }
                SummaryText.Text = string.Format(CultureInfo.InvariantCulture, "{0:N0} vehicle records · 32 bytes/record · resource version 1", allRows.Count);
                DetailsText.Text = "YVR VehicleRecordList\n\n" + (allRows.Count == 0 ? "Записи отсутствуют." : "Выберите запись в таблице для подробных полей.");
            }
            else throw new InvalidDataException("Неизвестный recording extension: " + extension);
            RecordsGrid.ItemsSource = null;
            RecordsGrid.ItemsSource = allRows;
            StatusText.Text = "Typed Core модель загружена · " + allRows.Count.ToString("N0", CultureInfo.InvariantCulture) + " записей";
        }

        private void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            var q = FilterBox.Text?.Trim() ?? string.Empty;
            RecordsGrid.ItemsSource = string.IsNullOrEmpty(q) ? allRows : allRows.Where(row => row.Matches(q)).ToList();
            StatusText.Text = string.IsNullOrEmpty(q) ? allRows.Count.ToString("N0", CultureInfo.InvariantCulture) + " записей" : RecordsGrid.Items.Count.ToString(CultureInfo.InvariantCulture) + " записей по фильтру";
        }

        private void RecordsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (RecordsGrid.SelectedItem is RecordingRow row)
            {
                SelectionText.Text = "Запись #" + row.Index.ToString(CultureInfo.InvariantCulture);
                DetailsText.Text = row.Details;
            }
            else SelectionText.Text = string.Empty;
        }

        private void ExportCsv_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new SaveFileDialog { Filter = "CSV|*.csv|All files|*.*", FileName = Path.GetFileNameWithoutExtension(displayName) + ".csv" };
            if (dialog.ShowDialog(this) != true) return;
            var rows = RecordsGrid.ItemsSource as IEnumerable<RecordingRow> ?? allRows;
            var builder = new StringBuilder();
            builder.AppendLine(extension == ".ywr" ? "Index,Position,Control" : "Index,Time,Position,Velocity,Forward,Right,Control");
            foreach (var row in rows)
            {
                if (extension == ".ywr") builder.AppendLine(string.Join(",", new[] { row.Index.ToString(CultureInfo.InvariantCulture), Csv(row.Position), Csv(row.Control) }));
                else builder.AppendLine(string.Join(",", new[] { row.Index.ToString(CultureInfo.InvariantCulture), Csv(row.Time), Csv(row.Position), Csv(row.Velocity), Csv(row.Forward), Csv(row.Right), Csv(row.Control) }));
            }
            File.WriteAllText(dialog.FileName, builder.ToString(), new UTF8Encoding(true));
            StatusText.Text = "CSV экспортирован: " + dialog.FileName;
        }

        private void ExportXml_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new SaveFileDialog { Filter = "XML|*.xml|All files|*.*", FileName = displayName + ".xml" };
            if (dialog.ShowDialog(this) == true)
            {
                File.WriteAllText(dialog.FileName, XmlEditor.Text, new UTF8Encoding(false));
                StatusText.Text = "XML экспортирован: " + dialog.FileName;
            }
        }

        private void ReparseXml_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                LoadRows(XmlEditor.Text);
                StatusText.Text = "XML корректен · typed Core модель обновлена";
            }
            catch (Exception ex)
            {
                StatusText.Text = "XML error: " + ex.Message;
                MessageBox.Show(this, ex.Message, "Проверка XML", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private async void BuildBinary_Click(object sender, RoutedEventArgs e)
        {
            string output = null;
            try
            {
                var document = new XmlDocument();
                document.LoadXml(XmlEditor.Text);
                var data = extension == ".ywr" ? XmlMeta.GetYwrData(document, sourcePath) : XmlMeta.GetYvrData(document, sourcePath);
                if (data == null || data.Length == 0) throw new InvalidDataException("Core XML parser не создал бинарные данные.");
                output = Path.Combine(Path.GetTempPath(), "RpfExplorerWpf", "RecordingBuild", Guid.NewGuid().ToString("N") + extension);
                Directory.CreateDirectory(Path.GetDirectoryName(output));
                File.WriteAllBytes(output, data);
                if (saveCallback != null)
                {
                    await saveCallback(output);
                    StatusText.Text = "Файл собран Core и сохранён обратно в архив";
                }
                else
                {
                    var dialog = new SaveFileDialog { Filter = "Recording|*" + extension + "|All files|*.*", FileName = displayName };
                    if (dialog.ShowDialog(this) == true) { File.Copy(output, dialog.FileName, true); StatusText.Text = "Файл собран: " + dialog.FileName; }
                }
            }
            catch (Exception ex) { StatusText.Text = "Ошибка сборки: " + ex.Message; MessageBox.Show(this, ex.Message, "Recording build", MessageBoxButton.OK, MessageBoxImage.Error); }
            finally { if (!string.IsNullOrWhiteSpace(output)) { try { File.Delete(output); } catch { } } }
        }

        private static string Csv(string value) => "\"" + (value ?? string.Empty).Replace("\"", "\"\"") + "\"";
        private static string Vector(float x, float y, float z) => string.Format(CultureInfo.InvariantCulture, "{0:0.######}; {1:0.######}; {2:0.######}", x, y, z);
        private static async Task RunHostAsync(params string[] args)
        {
            var start = new ProcessStartInfo { FileName = ConverterExecutable.Modern, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Converter не запущен");
            var error = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) throw new InvalidOperationException("Converter: " + error.Trim());
        }

        private sealed class RecordingRow
        {
            public int Index { get; set; }
            public string Time { get; set; } = string.Empty;
            public string Position { get; set; } = string.Empty;
            public string Velocity { get; set; } = string.Empty;
            public string Forward { get; set; } = string.Empty;
            public string Right { get; set; } = string.Empty;
            public string Control { get; set; } = string.Empty;
            public string Details { get; set; } = string.Empty;
            public bool Matches(string query) => (Time + " " + Position + " " + Velocity + " " + Forward + " " + Right + " " + Control + " " + Details).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
