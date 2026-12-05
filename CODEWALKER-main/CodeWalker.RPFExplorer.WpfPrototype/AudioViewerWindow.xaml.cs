using Microsoft.Win32;
using CodeWalker.GameFiles;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Path = System.IO.Path;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class AudioViewerWindow : Window
    {
        private readonly string sourcePath, cacheDirectory;
        private readonly Func<string, Task> saveCallback;
        private readonly ObservableCollection<AudioItem> items = new ObservableCollection<AudioItem>();
        private readonly DispatcherTimer positionTimer;
        private List<float> waveform = new List<float>();
        private AwcFile awc;
        private readonly List<AudioItem> playbackQueue = new List<AudioItem>();

        public AudioViewerWindow(string sourcePath, string displayName, Func<string, Task> saveCallback = null)
        {
            InitializeComponent(); this.sourcePath = sourcePath; this.saveCallback = saveCallback; TitleText.Text = displayName; StreamsGrid.ItemsSource = items;
            cacheDirectory = CacheManager.ForSource("AudioViewer", sourcePath);
            positionTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            positionTimer.Tick += (_, __) => { if (Player.NaturalDuration.HasTimeSpan) PositionSlider.Value = Player.Position.TotalSeconds; };
            positionTimer.Start(); Loaded += async (_, __) => await LoadAsync();
        }

        private async Task LoadAsync()
        {
            try
            {
                Directory.CreateDirectory(cacheDirectory); var manifest = Path.Combine(cacheDirectory, "audio.manifest");
                if (!File.Exists(manifest) || File.GetLastWriteTimeUtc(manifest) < File.GetLastWriteTimeUtc(sourcePath))
                { StatusText.Text = "Декодирование AWC…"; await RunHostAsync("--export-awc", sourcePath, cacheDirectory); }
                items.Clear();
                foreach (var line in File.ReadLines(manifest).Where(value => !string.IsNullOrWhiteSpace(value)))
                {
                    var parts = line.Split('|');
                    if (parts.Length >= 4 && long.TryParse(parts[3], out var bytes)) items.Add(new AudioItem { Index = parts[0], Name = string.IsNullOrWhiteSpace(parts[1]) ? "stream_" + parts[0] : parts[1], Path = string.IsNullOrWhiteSpace(parts[1]) ? null : Path.Combine(cacheDirectory, parts[1]), Type = parts[2], Size = parts.Length > 4 && parts[2] == "ERROR" ? parts[4] : FormatSize(bytes) });
                }
                TryLoadAwcMetadata();
                StatusText.Text = items.Count + " audio streams"; if (items.Count > 0) StreamsGrid.SelectedIndex = 0;
            }
            catch (Exception ex) { StatusText.Text = "AWC error: " + ex.Message; }
        }

        private void Play_Click(object sender, RoutedEventArgs e) => PlaySelected();
        private void StreamsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e) => PlaySelected();
        private void PlaySelected()
        {
            if (!(StreamsGrid.SelectedItem is AudioItem item) || item.Type != "WAV" || string.IsNullOrWhiteSpace(item.Path)) return;
            if (Player.Source == null || !string.Equals(Player.Source.LocalPath, item.Path, StringComparison.OrdinalIgnoreCase)) Player.Source = new Uri(item.Path);
            Player.Volume = VolumeSlider.Value; Player.Play(); NowPlayingText.Text = item.Name;
        }
        private void Previous_Click(object sender, RoutedEventArgs e) { SelectPlayable(-1); }
        private void Next_Click(object sender, RoutedEventArgs e) { SelectPlayable(1); }
        private void Queue_Click(object sender, RoutedEventArgs e)
        {
            if (!(StreamsGrid.SelectedItem is AudioItem item) || item.Type != "WAV" || string.IsNullOrWhiteSpace(item.Path)) return;
            if (!playbackQueue.Contains(item)) playbackQueue.Add(item);
            QueueButton.Content = "В очереди (" + playbackQueue.Count + ")";
            StatusText.Text = item.Name + " добавлен в очередь · " + playbackQueue.Count;
        }
        private void SelectPlayable(int direction)
        {
            if (items.Count == 0) return;
            var index = StreamsGrid.SelectedIndex;
            for (var i = 0; i < items.Count; i++)
            {
                index = (index + direction + items.Count) % items.Count;
                if (items[index].Type == "WAV" && !string.IsNullOrWhiteSpace(items[index].Path)) { StreamsGrid.SelectedIndex = index; PlaySelected(); return; }
            }
        }
        private void Pause_Click(object sender, RoutedEventArgs e) => Player.Pause();
        private void Stop_Click(object sender, RoutedEventArgs e) { Player.Stop(); PositionSlider.Value = 0; NowPlayingText.Text = string.Empty; }
        private void Player_MediaOpened(object sender, RoutedEventArgs e) { if (Player.NaturalDuration.HasTimeSpan) PositionSlider.Maximum = Player.NaturalDuration.TimeSpan.TotalSeconds; }
        private void Player_MediaEnded(object sender, RoutedEventArgs e)
        {
            if (LoopCheckBox.IsChecked == true) { Player.Position = TimeSpan.Zero; Player.Play(); return; }
            if (playbackQueue.Count > 0) { var queued = playbackQueue[0]; playbackQueue.RemoveAt(0); QueueButton.Content = playbackQueue.Count == 0 ? "В очередь" : "В очереди (" + playbackQueue.Count + ")"; StreamsGrid.SelectedItem = queued; PlaySelected(); return; }
            SelectPlayable(1);
        }
        private void StreamsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!(StreamsGrid.SelectedItem is AudioItem item)) return;
            StatusText.Text = item.Name + " · " + item.Type + " · " + item.Size;
            UpdateStreamMetadata(item);
            waveform = item.Type != "WAV" || string.IsNullOrWhiteSpace(item.Path) ? new List<float>() : LoadWaveform(item.Path, 6000); DrawWaveform();
        }
        private void ChunksGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ChunksGrid.SelectedItem is ChunkItem chunk) StatusText.Text = "chunk #" + chunk.Index + " · " + chunk.Type + " · " + chunk.Size + " bytes at " + chunk.Offset;
        }
        private void ChunksGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (!(ChunksGrid.SelectedItem is ChunkItem item) || item.Chunk == null) return;
            var dialog = new SaveFileDialog { Filter = "Binary files|*.bin|All files|*.*", FileName = "stream_chunk" + item.Index + "_" + item.Type + ".bin" };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                byte[] data;
                if (item.Chunk is AwcDataChunk dataChunk) data = dataChunk.Data ?? new byte[0];
                else using (var stream = new MemoryStream()) { var writer = new DataWriter(stream); item.Chunk.Write(writer); data = stream.ToArray(); }
                File.WriteAllBytes(dialog.FileName, data);
                StatusText.Text = "Экспортирован чанк: " + data.Length + " bytes";
            }
            catch (Exception ex) { StatusText.Text = "Ошибка экспорта чанка: " + ex.Message; }
        }
        private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) { if (Player != null) Player.Volume = e.NewValue; }
        private void PositionSlider_PreviewMouseUp(object sender, MouseButtonEventArgs e) { if (Player.NaturalDuration.HasTimeSpan) Player.Position = TimeSpan.FromSeconds(PositionSlider.Value); }
        private void WaveformCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!Player.NaturalDuration.HasTimeSpan || WaveformCanvas.ActualWidth <= 0) return;
            var ratio = Math.Max(0, Math.Min(1, e.GetPosition(WaveformCanvas).X / WaveformCanvas.ActualWidth));
            Player.Position = TimeSpan.FromSeconds(Player.NaturalDuration.TimeSpan.TotalSeconds * ratio); PositionSlider.Value = Player.Position.TotalSeconds;
        }
        private void WaveformCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => DrawWaveform();

        private void DrawWaveform()
        {
            WaveformCanvas.Children.Clear(); if (waveform.Count == 0 || WaveformCanvas.ActualWidth < 2) return;
            var width = WaveformCanvas.ActualWidth; var height = WaveformCanvas.ActualHeight; var centre = height / 2;
            var line = new Polyline { Stroke = new SolidColorBrush(Color.FromRgb(215, 180, 85)), StrokeThickness = 1, Opacity = .9 };
            for (var pixel = 0; pixel < (int)width; pixel++)
            {
                var index = Math.Min(waveform.Count - 1, (int)(pixel / width * waveform.Count));
                line.Points.Add(new Point(pixel, centre - waveform[index] * (height * .42)));
            }
            WaveformCanvas.Children.Add(line);
        }

        private static List<float> LoadWaveform(string path, int targetSamples)
        {
            var result = new List<float>();
            try
            {
                using var reader = new BinaryReader(File.OpenRead(path));
                if (new string(reader.ReadChars(4)) != "RIFF") return result; reader.ReadInt32(); if (new string(reader.ReadChars(4)) != "WAVE") return result;
                short channels = 1, bits = 16; long dataOffset = 0; int dataLength = 0;
                while (reader.BaseStream.Position + 8 <= reader.BaseStream.Length)
                {
                    var id = new string(reader.ReadChars(4)); var length = reader.ReadInt32(); var next = reader.BaseStream.Position + length;
                    if (id == "fmt ") { reader.ReadInt16(); channels = reader.ReadInt16(); reader.ReadInt32(); reader.ReadInt32(); reader.ReadInt16(); bits = reader.ReadInt16(); }
                    else if (id == "data") { dataOffset = reader.BaseStream.Position; dataLength = length; break; }
                    reader.BaseStream.Position = next + (length & 1);
                }
                if (dataOffset == 0 || dataLength <= 0) return result; reader.BaseStream.Position = dataOffset;
                var bytesPerSample = Math.Max(1, bits / 8); var frames = dataLength / Math.Max(1, bytesPerSample * channels); var step = Math.Max(1, frames / targetSamples);
                for (var frame = 0; frame < frames && result.Count < targetSamples; frame += step)
                {
                    reader.BaseStream.Position = dataOffset + (long)frame * bytesPerSample * channels;
                    float value = bits == 16 ? reader.ReadInt16() / 32768f : bits == 8 ? (reader.ReadByte() - 128) / 128f : 0;
                    result.Add(value);
                }
            }
            catch { }
            return result;
        }

        private void Export_Click(object sender, RoutedEventArgs e) { if (!(StreamsGrid.SelectedItem is AudioItem item) || string.IsNullOrWhiteSpace(item.Path) || !File.Exists(item.Path)) return; var dialog = new SaveFileDialog { Filter = item.Type == "MIDI" ? "MIDI|*.midi" : "WAV audio|*.wav", FileName = Path.GetFileName(item.Path) }; if (dialog.ShowDialog(this) == true) File.Copy(item.Path, dialog.FileName, true); }
        private void ExportAll_Click(object sender, RoutedEventArgs e)
        {
            var first = items.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item.Path) && File.Exists(item.Path));
            if (first == null) return;
            var dialog = new SaveFileDialog { Filter = "Audio files|*.wav", FileName = Path.GetFileName(first.Path), Title = "Выберите папку и имя первого файла" };
            if (dialog.ShowDialog(this) != true) return;
            var directory = Path.GetDirectoryName(dialog.FileName);
            var written = 0;
            foreach (var item in items.Where(item => !string.IsNullOrWhiteSpace(item.Path) && File.Exists(item.Path)))
            {
                var target = Path.Combine(directory, Path.GetFileName(item.Path));
                File.Copy(item.Path, target, true); written++;
            }
            StatusText.Text = "Экспортировано файлов: " + written;
        }
        private void EditXml_Click(object sender, RoutedEventArgs e)
        {
            var editor = new StructuredViewerWindow(sourcePath, Path.GetFileName(sourcePath), saveCallback) { Owner = this };
            editor.Show();
        }
        private void Window_Closing(object sender, CancelEventArgs e) { positionTimer.Stop(); Player.Close(); }
        private static async Task RunHostAsync(params string[] args) { var exe = ConverterExecutable.Modern; using var process = Process.Start(new ProcessStartInfo { FileName = exe, UseShellExecute = false, CreateNoWindow = true, Arguments = string.Join(" ", args.Select(value => "\"" + value.Replace("\"", "\\\"") + "\"")) }); if (process == null) throw new InvalidOperationException("Converter не запущен"); await process.WaitForExitAsync(); if (process.ExitCode != 0) throw new InvalidOperationException("Converter: " + process.ExitCode); }
        private static string FormatSize(long value) => value < 1024 ? value + " B" : value < 1048576 ? (value / 1024d).ToString("0.#") + " KB" : (value / 1048576d).ToString("0.#") + " MB";
        private void TryLoadAwcMetadata()
        {
            try
            {
                if (!File.Exists(sourcePath)) return;
                var entry = new RpfBinaryFileEntry { Name = Path.GetFileName(sourcePath) };
                var parsed = new AwcFile(); parsed.Load(File.ReadAllBytes(sourcePath), entry);
                if (parsed.Streams == null || parsed.Streams.Length == 0) return;
                awc = parsed;
                for (var i = 0; i < items.Count && i < awc.Streams.Length; i++)
                {
                    var stream = awc.Streams[i];
                    items[i].Codec = stream.MidiChunk != null ? "MIDI" : GetCodec(stream);
                    var rate = GetSampleRate(stream); var samples = GetSampleCount(stream);
                    items[i].SampleRate = rate <= 0 ? "-" : rate.ToString();
                    items[i].Duration = rate <= 0 ? "-" : TimeSpan.FromSeconds((double)samples / rate).ToString(@"m\:ss");
                    items[i].Stream = stream;
                }
            }
            catch (Exception ex) { StatusText.Text = "AWC metadata unavailable: " + ex.Message; }
        }
        private void UpdateStreamMetadata(AudioItem item)
        {
            var stream = item.Stream;
            if (awc == null || stream == null) { MetadataText.Text = "Metadata unavailable (decoded stream only)."; ChunksGrid.ItemsSource = null; return; }
            var rate = GetSampleRate(stream);
            MetadataText.Text = "File\n  Magic: 0x" + awc.Magic.ToString("X8") + "\n  Version: " + awc.Version + "\n  Flags: 0x" + awc.Flags.ToString("X4") + "\n  Streams: " + awc.StreamCount + "\n\nStream\n  Hash: 0x" + ((uint)stream.Hash).ToString("X8") + "\n  Name: " + stream.Name + "\n  Codec: " + GetCodec(stream) + "\n  Sample rate: " + (rate > 0 ? rate.ToString() : "-") + "\n  Samples: " + GetSampleCount(stream);
            ChunksGrid.ItemsSource = (stream.Chunks ?? new AwcChunk[0]).Select((chunk, index) => new ChunkItem { Index = index.ToString(), Type = chunk?.ChunkInfo?.Type.ToString() ?? "?", Size = chunk?.ChunkInfo?.Size.ToString() ?? "0", Offset = chunk?.ChunkInfo?.Offset.ToString() ?? "0", Chunk = chunk }).ToList();
        }
        private static string GetCodec(AwcStream stream) => stream.FormatChunk != null ? stream.FormatChunk.Codec.ToString() : stream.StreamFormat != null ? stream.StreamFormat.Codec.ToString() : "-";
        private static int GetSampleRate(AwcStream stream) => stream.FormatChunk != null ? stream.FormatChunk.SamplesPerSecond : stream.StreamFormat?.SamplesPerSecond ?? 0;
        private static int GetSampleCount(AwcStream stream) => stream.FormatChunk != null ? (int)stream.FormatChunk.Samples : (int)(stream.StreamFormat?.Samples ?? 0);
        private sealed class AudioItem { public string Index { get; set; } public string Name { get; set; } public string Path { get; set; } public string Type { get; set; } public string Size { get; set; } public string Codec { get; set; } = "-"; public string SampleRate { get; set; } = "-"; public string Duration { get; set; } = "-"; public AwcStream Stream { get; set; } }
        private sealed class ChunkItem { public string Index { get; set; } public string Type { get; set; } public string Size { get; set; } public string Offset { get; set; } public AwcChunk Chunk { get; set; } }
    }
}
