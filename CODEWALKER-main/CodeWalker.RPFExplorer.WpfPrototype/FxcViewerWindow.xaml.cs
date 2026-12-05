using CodeWalker.GameFiles;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>
    /// FXC shader-container inspector/editor. The binary reader and XML writer
    /// are shared with Core/WinForms; edited XML is converted by FxcFile.Save,
    /// preserving the container layout and DXBC blocks.
    /// </summary>
    public partial class FxcViewerWindow : Window
    {
        private readonly string sourcePath;
        private readonly string displayName;
        private readonly Func<string, Task> saveCallback;
        private byte[] rawBytes;
        private FxcFile fxc;
        private string metadataXml;
        private string metadataAssetDirectory;

        public FxcViewerWindow(string sourcePath, string displayName, Func<string, Task> saveCallback = null)
        {
            InitializeComponent();
            this.sourcePath = sourcePath;
            this.displayName = string.IsNullOrWhiteSpace(displayName) ? Path.GetFileName(sourcePath) : displayName;
            this.saveCallback = saveCallback;
            Title = this.displayName + " — FXC Shader Viewer";
            TitleText.Text = this.displayName;
            TypeBadge.Text = ".FXC · XML edit";
            Loaded += async (_, __) => await LoadAsync();
        }

        private async Task LoadAsync()
        {
            try
            {
                if (!File.Exists(sourcePath)) throw new FileNotFoundException("FXC файл не найден", sourcePath);
                var bytes = await Task.Run(() => File.ReadAllBytes(sourcePath));
                if (bytes.Length < 4 || BitConverter.ToUInt32(bytes, 0) != 1702389618u)
                    throw new InvalidDataException("Не найден FXC magic 'rgxe'.");

                var name = Path.GetFileName(sourcePath);
                var entry = new RpfBinaryFileEntry
                {
                    Name = name,
                    NameLower = name.ToLowerInvariant(),
                    Path = sourcePath,
                    FileSize = (uint)Math.Min(uint.MaxValue, bytes.LongLength),
                    FileUncompressedSize = (uint)Math.Min(uint.MaxValue, bytes.LongLength)
                };
                var parsed = await Task.Run(() =>
                {
                    var value = new FxcFile();
                    value.Load(bytes, entry);
                    return value;
                });

                rawBytes = bytes;
                fxc = parsed;
                var cache = CacheManager.ForSource("FxcViewer", sourcePath);
                metadataAssetDirectory = Path.Combine(cache, "xml-assets");
                Directory.CreateDirectory(metadataAssetDirectory);
                metadataXml = await Task.Run(() => FxcXml.GetXml(parsed, metadataAssetDirectory));
                Render(parsed);
            }
            catch (Exception ex)
            {
                SummaryText.Text = "Не удалось декодировать FXC.\n\n" + ex.Message;
                DetailsText.Text = "Raw bytes доступны через кнопку «Raw / hex».";
                TypeBadge.Text = ".FXC · raw доступен";
                StatusText.Text = "Ошибка FXC: " + ex.Message;
            }
        }

        private void Render(FxcFile value)
        {
            var shaders = (value.Shaders ?? Array.Empty<FxcShader>()).Select((shader, index) => new ShaderRow(shader, index)).ToList();
            var techniques = (value.Techniques ?? Array.Empty<FxcTechnique>()).Select((technique, index) => new TechniqueRow(technique, index)).ToList();
            var buffers = (value.CBuffers1 ?? Array.Empty<FxcCBuffer>()).Concat(value.CBuffers2 ?? Array.Empty<FxcCBuffer>()).Select((buffer, index) => new BufferRow(buffer, index)).ToList();
            var variables = (value.Variables1 ?? Array.Empty<FxcVariable>()).Concat(value.Variables2 ?? Array.Empty<FxcVariable>()).Concat(value.GlobalVariables ?? Array.Empty<FxcVariable>()).Select((variable, index) => new VariableRow(variable, index)).ToList();

            ShadersGrid.ItemsSource = shaders;
            TechniquesGrid.ItemsSource = techniques;
            BuffersGrid.ItemsSource = buffers;
            VariablesGrid.ItemsSource = variables;
            if (shaders.Count > 0) ShadersGrid.SelectedIndex = 0;
            if (techniques.Count > 0) TechniquesGrid.SelectedIndex = 0;

            var groups = value.ShaderGroups ?? Array.Empty<FxcShaderGroup>();
            var sb = new StringBuilder();
            sb.AppendLine("FXC Summary");
            sb.AppendLine("Vertex type: " + value.VertexType);
            sb.AppendLine("Raw size: " + FormatBytes(rawBytes?.LongLength ?? 0));
            sb.AppendLine("Shaders: " + shaders.Count);
            sb.AppendLine("Shader groups: " + groups.Length);
            sb.AppendLine("Techniques: " + techniques.Count);
            sb.AppendLine("Constant buffers: " + buffers.Count);
            sb.AppendLine("Variables: " + variables.Count);
            sb.AppendLine("Preset params: " + (value.PresetParams?.Length ?? 0));
            sb.AppendLine();
            sb.AppendLine("DXBC bytecode и контейнер доступны для raw экспорта.");
            sb.AppendLine(saveCallback == null
                ? "XML можно отредактировать и экспортировать; standalone-файл сохраняется после явного действия."
                : "XML можно отредактировать и собрать обратно через Edit Mode и RPF mutation pipeline.");
            SummaryText.Text = sb.ToString();
            DetailsText.Text = BuildContainerDetails(value, groups);
            StatusText.Text = shaders.Count.ToString("N0") + " shaders · " + techniques.Count.ToString("N0") + " techniques · " + FormatBytes(rawBytes?.LongLength ?? 0);
        }

        private static string BuildContainerDetails(FxcFile value, IReadOnlyList<FxcShaderGroup> groups)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Shader groups");
            foreach (var group in groups)
                sb.AppendLine("  " + group.Type + ": " + (group.Shaders?.Length ?? 0) + " entries, marker " + group.Name);
            sb.AppendLine();
            sb.AppendLine("CBuffer dictionary: " + (value.CBufferDict?.Count ?? 0));
            sb.AppendLine("Global variables: " + (value.GlobalVariables?.Length ?? 0));
            return sb.ToString();
        }

        private void ShadersGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!(ShadersGrid.SelectedItem is ShaderRow row)) { ShaderDetailsText.Text = string.Empty; return; }
            var shader = row.Source;
            var sb = new StringBuilder();
            sb.AppendLine(shader.Type + " · " + shader.Name);
            sb.AppendLine("Offset: " + shader.Offset);
            sb.AppendLine("DXBC bytes: " + (shader.ByteCode?.Length ?? 0));
            sb.AppendLine("Shader model: " + shader.VersionMajor + "." + shader.VersionMinor);
            sb.AppendLine("Variables: " + string.Join(", ", shader.Variables ?? Array.Empty<string>()));
            sb.AppendLine("Buffers: " + string.Join(", ", (shader.Buffers ?? Array.Empty<FxcShaderBufferRef>()).Select(buffer => buffer.Name + " [slot " + buffer.Slot + "]")));
            if (!string.IsNullOrWhiteSpace(shader.LastError)) sb.AppendLine("Parser error: " + shader.LastError);
            sb.AppendLine();
            sb.AppendLine("DXBC preview:");
            sb.AppendLine(ToHex(shader.ByteCode, 192));
            ShaderDetailsText.Text = sb.ToString();
        }

        private void TechniquesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!(TechniquesGrid.SelectedItem is TechniqueRow row)) { TechniqueDetailsText.Text = string.Empty; return; }
            var sb = new StringBuilder();
            sb.AppendLine("technique " + row.Source.Name);
            sb.AppendLine("passes: " + (row.Source.Passes?.Length ?? 0));
            for (var i = 0; i < (row.Source.Passes?.Length ?? 0); i++)
            {
                var pass = row.Source.Passes[i];
                sb.AppendLine();
                sb.AppendLine("pass p" + i + " (params: " + (pass.Params?.Length ?? 0) + ")");
                sb.AppendLine("  VS " + pass.VS + NameSuffix(pass.VSName));
                sb.AppendLine("  PS " + pass.PS + NameSuffix(pass.PSName));
                sb.AppendLine("  CS " + pass.CS + NameSuffix(pass.CSName));
                sb.AppendLine("  DS " + pass.DS + NameSuffix(pass.DSName));
                sb.AppendLine("  GS " + pass.GS + NameSuffix(pass.GSName));
                sb.AppendLine("  HS " + pass.HS + NameSuffix(pass.HSName));
            }
            TechniqueDetailsText.Text = sb.ToString();
        }

        private static string NameSuffix(string name) => string.IsNullOrWhiteSpace(name) ? string.Empty : " · " + name;

        private void ExportXml_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(metadataXml)) { StatusText.Text = "XML не был создан из FXC"; return; }
            var dialog = new SaveFileDialog { Filter = "FXC XML (*.xml)|*.xml|All files (*.*)|*.*", FileName = Path.GetFileNameWithoutExtension(displayName) + ".xml" };
            if (dialog.ShowDialog(this) != true) return;
            try { File.WriteAllText(dialog.FileName, metadataXml, new UTF8Encoding(false)); StatusText.Text = "XML экспортирован: " + dialog.FileName; }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Не удалось экспортировать FXC XML", MessageBoxButton.OK, MessageBoxImage.Error); }
        }

        private void EditXml_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(metadataXml)) { StatusText.Text = "XML не был создан из FXC"; return; }
            var xmlPath = Path.Combine(Path.GetTempPath(), "RpfExplorerWpf", "FxcXml", Guid.NewGuid().ToString("N") + ".fxc.xml");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(xmlPath));
                File.WriteAllText(xmlPath, metadataXml, new UTF8Encoding(false));
                var editor = new PreviewWindow(xmlPath, displayName + ".fxc.xml", async stagedXml =>
                {
                    var xml = File.ReadAllText(stagedXml);
                    var parsed = XmlFxc.GetFxc(xml, metadataAssetDirectory ?? Path.GetDirectoryName(sourcePath) ?? string.Empty);
                    var bytes = parsed?.Save();
                    if (bytes == null || bytes.Length == 0) throw new InvalidDataException("XML не удалось собрать в FXC binary.");
                    var binaryPath = Path.Combine(Path.GetTempPath(), "RpfExplorerWpf", "FxcXml", Guid.NewGuid().ToString("N") + ".fxc");
                    try
                    {
                        File.WriteAllBytes(binaryPath, bytes);
                        if (saveCallback != null) await saveCallback(binaryPath);
                        File.Copy(binaryPath, sourcePath, true);
                        await LoadAsync();
                        StatusText.Text = "FXC собран и сохранён";
                    }
                    finally { TryDelete(binaryPath); }
                }) { Owner = this };
                editor.Closed += (_, __) => TryDelete(xmlPath);
                editor.Show();
            }
            catch (Exception ex) { TryDelete(xmlPath); MessageBox.Show(this, ex.Message, "Не удалось открыть FXC XML editor", MessageBoxButton.OK, MessageBoxImage.Error); }
        }

        private void ExportRaw_Click(object sender, RoutedEventArgs e)
        {
            if (rawBytes == null) return;
            var dialog = new SaveFileDialog { Filter = "FXC binary (*.fxc)|*.fxc|All files (*.*)|*.*", FileName = displayName };
            if (dialog.ShowDialog(this) != true) return;
            try { File.WriteAllBytes(dialog.FileName, rawBytes); StatusText.Text = "Raw FXC экспортирован: " + dialog.FileName; }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Не удалось экспортировать FXC", MessageBoxButton.OK, MessageBoxImage.Error); }
        }

        private void OpenRaw_Click(object sender, RoutedEventArgs e)
        {
            if (!File.Exists(sourcePath)) return;
            try { new PreviewWindow(sourcePath, displayName) { Owner = this }.Show(); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Не удалось открыть raw preview", MessageBoxButton.OK, MessageBoxImage.Error); }
        }

        private static string ToHex(byte[] bytes, int max)
        {
            if (bytes == null || bytes.Length == 0) return "(empty)";
            var count = Math.Min(bytes.Length, max);
            var sb = new StringBuilder(count * 3);
            for (var i = 0; i < count; i++) { if (i > 0) sb.Append(i % 16 == 0 ? Environment.NewLine : " "); sb.Append(bytes[i].ToString("X2")); }
            if (count < bytes.Length) sb.AppendLine().Append("…");
            return sb.ToString();
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024d).ToString("0.0") + " KB";
            return (bytes / (1024d * 1024d)).ToString("0.0") + " MB";
        }

        private static void TryDelete(string path)
        {
            try { if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) File.Delete(path); } catch { }
        }

        private sealed class ShaderRow
        {
            public ShaderRow(FxcShader source, int index) { Source = source; Index = index; }
            public FxcShader Source { get; }
            public int Index { get; }
            public string Type => Source.Type.ToString();
            public string Name => Source.Name ?? "(unnamed)";
            public long Offset => Source.Offset;
            public int ByteCodeLength => Source.ByteCode?.Length ?? 0;
        }
        private sealed class TechniqueRow
        {
            public TechniqueRow(FxcTechnique source, int index) { Source = source; Index = index; }
            public FxcTechnique Source { get; }
            public int Index { get; }
            public string Name => Source.Name ?? "(unnamed)";
            public int PassCount => Source.Passes?.Length ?? Source.PassCount;
        }
        private sealed class BufferRow
        {
            public BufferRow(FxcCBuffer source, int index) { Source = source; Index = index; }
            public FxcCBuffer Source { get; }
            public int Index { get; }
            public string Name => Source.Name ?? "(unnamed)";
            public uint Size => Source.Size;
            public string Slots => Source.SlotVS + "/" + Source.SlotPS + "/" + Source.SlotCS + "/" + Source.SlotDS + "/" + Source.SlotGS + "/" + Source.SlotHS;
            public int Variables => Source.Variables?.Length ?? Source.VariablesList?.Count ?? 0;
        }
        private sealed class VariableRow
        {
            public VariableRow(FxcVariable source, int index) { Source = source; Index = index; }
            public FxcVariable Source { get; }
            public int Index { get; }
            public string Name => string.IsNullOrWhiteSpace(Source.Name1) ? Source.Name2 : Source.Name1;
            public string Type => Source.Type.ToString();
            public string Buffer => Source.CBufferName.ToString();
            public byte Count => Source.Count;
            public byte Slot => Source.Slot;
        }
    }
}
