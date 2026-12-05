using CodeWalker.GameFiles;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Path = System.IO.Path;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class DistantLightsViewerWindow : Window
    {
        private readonly string sourcePath;
        private readonly List<PathRow> rows = new List<PathRow>();

        public DistantLightsViewerWindow(string sourcePath, string displayName)
        {
            InitializeComponent();
            this.sourcePath = sourcePath;
            Title = displayName + " — Distant Lights Viewer";
            TitleText.Text = displayName;
            Loaded += (_, __) => LoadFile();
        }

        private void LoadFile()
        {
            try
            {
                var name = Path.GetFileName(sourcePath);
                var entry = new RpfBinaryFileEntry { Name = name, NameLower = name.ToLowerInvariant(), Path = sourcePath };
                var file = new DistantLightsFile(entry); file.Load(File.ReadAllBytes(sourcePath), entry);
                rows.Clear();
                rows.AddRange((file.Paths ?? Array.Empty<DistantLightsPath>()).Select((path, index) => new PathRow
                {
                    Index = index, Center = path.CenterX + ", " + path.CenterY, Size = path.SizeX + " × " + path.SizeY,
                    NodeCount = path.NodeCount, Flags = path.Byte1 + "/" + path.Byte2 + "/" + path.Byte3 + "/" + path.Byte4,
                    Nodes = (path.Nodes ?? Array.Empty<DistantLightsNode>()).Select(node => new PointValue(node.X, node.Y, node.Z)).ToList()
                }));
                PathsGrid.ItemsSource = rows;
                ModeText.Text = (file.HD ? "HD" : "SD") + " · grid " + file.GridSize + " × " + file.GridSize;
                StatusText.Text = rows.Count.ToString("N0") + " paths · " + (file.Nodes?.Length ?? 0).ToString("N0") + " nodes";
                if (rows.Count > 0) PathsGrid.SelectedIndex = 0;
                DrawMap();
            }
            catch (Exception ex) { StatusText.Text = "Ошибка декодирования: " + ex.Message; }
        }

        private void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            var query = FilterBox.Text.Trim();
            PathsGrid.ItemsSource = string.IsNullOrEmpty(query) ? rows : rows.Where(row =>
                row.Index.ToString().Contains(query) || row.Center.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 || row.Flags.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            DrawMap();
        }

        private void PathsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => DrawMap();
        private void MapCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => DrawMap();

        private void DrawMap()
        {
            if (MapCanvas.ActualWidth < 20 || MapCanvas.ActualHeight < 20) return;
            MapCanvas.Children.Clear();
            var visible = (PathsGrid.ItemsSource as IEnumerable<PathRow> ?? rows).Where(row => row.Nodes.Count > 0).ToList();
            var points = visible.SelectMany(row => row.Nodes).ToList();
            if (points.Count == 0) return;
            var minX = points.Min(point => point.X); var maxX = points.Max(point => point.X);
            var minY = points.Min(point => point.Y); var maxY = points.Max(point => point.Y);
            var scale = Math.Min((MapCanvas.ActualWidth - 34) / Math.Max(1, maxX - minX), (MapCanvas.ActualHeight - 34) / Math.Max(1, maxY - minY));
            Point Map(PointValue point) => new Point(17 + (point.X - minX) * scale, MapCanvas.ActualHeight - 17 - (point.Y - minY) * scale);
            foreach (var row in visible.Take(20000))
            {
                var selected = ReferenceEquals(PathsGrid.SelectedItem, row);
                var line = new Polyline { Stroke = selected ? (Brush)FindResource("Accent") : new SolidColorBrush(Color.FromArgb(105, 100, 150, 215)), StrokeThickness = selected ? 2.4 : 1.0 };
                foreach (var point in row.Nodes) line.Points.Add(Map(point));
                MapCanvas.Children.Add(line);
            }
        }

        private void ExportCsv_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new SaveFileDialog { Filter = "CSV file|*.csv", FileName = Path.GetFileName(sourcePath) + ".csv" };
            if (dialog.ShowDialog(this) != true) return;
            var builder = new StringBuilder("index,center_x,center_y,size_x,size_y,node_count,flags\r\n");
            foreach (var row in rows)
            {
                var center = row.Center.Split(','); var size = row.Size.Split('×');
                builder.Append(row.Index).Append(',').Append(center[0].Trim()).Append(',').Append(center.ElementAtOrDefault(1)?.Trim()).Append(',')
                    .Append(size[0].Trim()).Append(',').Append(size.ElementAtOrDefault(1)?.Trim()).Append(',').Append(row.NodeCount).Append(',').Append(row.Flags).AppendLine();
            }
            File.WriteAllText(dialog.FileName, builder.ToString(), new UTF8Encoding(true));
            StatusText.Text = "CSV экспортирован: " + dialog.FileName;
        }

        private sealed class PathRow
        {
            public int Index { get; set; } public string Center { get; set; } public string Size { get; set; }
            public int NodeCount { get; set; } public string Flags { get; set; } public List<PointValue> Nodes { get; set; }
        }
        private readonly struct PointValue
        {
            public PointValue(double x, double y, double z) { X = x; Y = y; Z = z; }
            public double X { get; } public double Y { get; } public double Z { get; }
        }
    }
}
