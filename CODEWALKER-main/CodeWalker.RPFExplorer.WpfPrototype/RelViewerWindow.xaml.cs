using CodeWalker.GameFiles;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Xml;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>
    /// Inspector/editor for audio .rel files. REL files are decoded with the
    /// same RelFile/RelXml implementation used by the WinForms editor. XML is
    /// converted back through XmlMeta.GetRelData, then handed to the caller's
    /// physical or RPF replacement callback.
    /// </summary>
    public partial class RelViewerWindow : Window
    {
        private readonly string sourcePath;
        private readonly string displayName;
        private readonly Func<string, Task> saveCallback;
        private readonly List<RelItemRow> allItems = new List<RelItemRow>();
        private RelFile rel;
        private string xml;

        public RelViewerWindow(string sourcePath, string displayName, Func<string, Task> saveCallback = null)
        {
            InitializeComponent();
            this.sourcePath = sourcePath;
            this.displayName = string.IsNullOrWhiteSpace(displayName) ? Path.GetFileName(sourcePath) : displayName;
            this.saveCallback = saveCallback;
            Title = this.displayName + " — REL Audio Viewer";
            TitleText.Text = this.displayName;
            TypeBadge.Text = ".REL · XML edit";
            Loaded += async (_, __) => await LoadAsync();
        }

        private async Task LoadAsync()
        {
            try
            {
                if (!File.Exists(sourcePath)) throw new FileNotFoundException("REL файл не найден", sourcePath);
                var bytes = await Task.Run(() => File.ReadAllBytes(sourcePath));
                var parsed = new RelFile();
                await Task.Run(() => parsed.Load(bytes, null));
                rel = parsed;
                xml = await Task.Run(() => RelXml.GetXml(parsed));
                Render(parsed);
            }
            catch (Exception ex)
            {
                SummaryText.Text = "Не удалось декодировать REL.\n\n" + ex.Message;
                StatusText.Text = "Ошибка REL: " + ex.Message;
                TypeBadge.Text = ".REL · raw доступен";
            }
        }

        private void Render(RelFile value)
        {
            TypeBadge.Text = value.RelType + (saveCallback == null ? " · standalone" : " · save-back");
            var data = value.RelDatasSorted ?? value.RelDatas ?? Array.Empty<RelData>();
            allItems.Clear();
            foreach (var item in data)
            {
                if (item == null) continue;
                allItems.Add(new RelItemRow
                {
                    Name = item.GetNameString(),
                    Type = GetItemType(value, item),
                    Hash = "0x" + item.NameHash.Hex,
                    Offset = item.DataOffset,
                    Length = item.DataLength
                });
            }
            ItemsGrid.ItemsSource = allItems;

            NamesGrid.ItemsSource = (value.NameTable ?? Array.Empty<string>())
                .Select((name, index) => new NameRow { Index = index, Name = name ?? string.Empty }).ToList();

            if (value.IndexStrings != null)
            {
                IndexGrid.ItemsSource = value.IndexStrings.Select(x => new IndexRow
                {
                    Name = x.Name ?? string.Empty, Hash = string.Empty, Offset = x.Offset, Length = x.Length
                }).ToList();
            }
            else
            {
                IndexGrid.ItemsSource = (value.IndexHashes ?? Array.Empty<RelIndexHash>()).Select(x => new IndexRow
                {
                    Name = ResolveHash(x.Name), Hash = "0x" + x.Name.Hex, Offset = x.Offset, Length = x.Length
                }).ToList();
            }

            HashGrid.ItemsSource = BuildHashRows(value.HashTable, value.HashTableOffsets);
            PackGrid.ItemsSource = BuildHashRows(value.PackTable, value.PackTableOffsets);
            SummaryText.Text = BuildSummary(value, data.Length);
            StatusText.Text = data.Length.ToString("N0") + " записей · " + FormatBytes(value.RawFileData?.LongLength ?? 0) + " · XML экспорт доступен";
        }

        private static IEnumerable<HashRow> BuildHashRows(MetaHash[] hashes, uint[] offsets)
        {
            if (hashes == null) return Array.Empty<HashRow>();
            return hashes.Select((hash, index) => new HashRow
            {
                Index = index,
                Offset = offsets != null && index < offsets.Length ? offsets[index] : 0,
                Hash = "0x" + hash.Hex + (string.IsNullOrEmpty(ResolveHash(hash)) ? string.Empty : " · " + ResolveHash(hash))
            }).ToList();
        }

        private string BuildSummary(RelFile value, int itemCount)
        {
            var sb = new StringBuilder();
            sb.AppendLine("REL Summary");
            sb.AppendLine("Type: " + value.RelType);
            sb.AppendLine("Version / data flags: " + value.DataUnkVal);
            sb.AppendLine("Raw size: " + FormatBytes(value.RawFileData?.LongLength ?? 0));
            sb.AppendLine("Data block: " + FormatBytes(value.DataLength));
            sb.AppendLine("Items: " + itemCount);
            sb.AppendLine("Name table: " + (value.NameTable?.Length ?? 0));
            sb.AppendLine("Index hashes: " + (value.IndexHashes?.Length ?? 0));
            sb.AppendLine("Index strings: " + (value.IndexStrings?.Length ?? 0));
            sb.AppendLine("Hash table: " + (value.HashTable?.Length ?? 0));
            sb.AppendLine("Pack table: " + (value.PackTable?.Length ?? 0));
            sb.AppendLine();
            sb.AppendLine(saveCallback == null
                ? "XML можно отредактировать и экспортировать; standalone-файл сохраняется только после явного действия."
                : "XML можно отредактировать и собрать обратно через Edit Mode и RPF mutation pipeline.");
            return sb.ToString();
        }

        private static string GetItemType(RelFile value, RelData item)
        {
            if (item == null) return string.Empty;
            var typeName = item.GetType().Name;
            return typeName == nameof(RelData) ? "Type " + item.TypeID : typeName + " (" + item.TypeID + ")";
        }

        private static string ResolveHash(MetaHash hash)
        {
            try { return JenkIndex.TryGetString(hash.Hash) ?? string.Empty; }
            catch { return string.Empty; }
        }

        private void FilterBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            var filter = FilterBox.Text?.Trim();
            if (string.IsNullOrEmpty(filter)) { ItemsGrid.ItemsSource = allItems; return; }
            ItemsGrid.ItemsSource = allItems.Where(x =>
                x.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                x.Type.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                x.Hash.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
        }

        private void ExportXml_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(xml)) { StatusText.Text = "XML не был создан из REL"; return; }
            var dialog = new SaveFileDialog { Filter = "REL XML (*.xml)|*.xml|All files (*.*)|*.*", FileName = Path.GetFileNameWithoutExtension(displayName) + ".xml" };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                File.WriteAllText(dialog.FileName, xml, new UTF8Encoding(false));
                StatusText.Text = "XML экспортирован: " + dialog.FileName;
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Не удалось экспортировать XML", MessageBoxButton.OK, MessageBoxImage.Error); }
        }

        private void EditXml_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(xml)) { StatusText.Text = "XML не был создан из REL"; return; }
            var xmlPath = Path.Combine(Path.GetTempPath(), "RpfExplorerWpf", "RelXml", Guid.NewGuid().ToString("N") + ".rel.xml");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(xmlPath));
                File.WriteAllText(xmlPath, xml, new UTF8Encoding(false));
                var editor = new PreviewWindow(xmlPath, displayName + ".rel.xml", async stagedXml =>
                {
                    var document = new XmlDocument { XmlResolver = null };
                    document.Load(stagedXml);
                    var bytes = XmlMeta.GetRelData(document);
                    if (bytes == null || bytes.Length == 0) throw new InvalidDataException("XML не удалось собрать в REL binary.");
                    var binaryPath = Path.Combine(Path.GetTempPath(), "RpfExplorerWpf", "RelXml", Guid.NewGuid().ToString("N") + ".rel");
                    try
                    {
                        File.WriteAllBytes(binaryPath, bytes);
                        if (saveCallback != null) await saveCallback(binaryPath);
                        File.Copy(binaryPath, sourcePath, true);
                        await LoadAsync();
                        StatusText.Text = "REL собран и сохранён";
                    }
                    finally { TryDelete(binaryPath); }
                }) { Owner = this };
                editor.Closed += (_, __) => TryDelete(xmlPath);
                editor.Show();
            }
            catch (Exception ex) { TryDelete(xmlPath); MessageBox.Show(this, ex.Message, "Не удалось открыть REL XML editor", MessageBoxButton.OK, MessageBoxImage.Error); }
        }

        private void OpenRaw_Click(object sender, RoutedEventArgs e)
        {
            try { new PreviewWindow(sourcePath, displayName) { Owner = this }.Show(); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Не удалось открыть raw preview", MessageBoxButton.OK, MessageBoxImage.Error); }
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

        private sealed class RelItemRow
        {
            public string Name { get; set; }
            public string Type { get; set; }
            public string Hash { get; set; }
            public uint Offset { get; set; }
            public uint Length { get; set; }
        }
        private sealed class NameRow { public int Index { get; set; } public string Name { get; set; } }
        private sealed class IndexRow { public string Name { get; set; } public string Hash { get; set; } public uint Offset { get; set; } public uint Length { get; set; } }
        private sealed class HashRow { public int Index { get; set; } public uint Offset { get; set; } public string Hash { get; set; } }
    }
}
