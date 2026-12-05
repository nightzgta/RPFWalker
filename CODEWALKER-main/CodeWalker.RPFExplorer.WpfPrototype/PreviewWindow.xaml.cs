using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class PreviewWindow : Window
    {
        private readonly string filePath;
        private readonly string displayName;
        private readonly Func<string, Task> saveCallback;
        private bool loading;
        private bool dirty;
        private bool textMode;
        private bool allowClose;
        private byte[] originalBytes;
        private PreviewContentKind contentKind;
        private TextEncodingKind encodingKind;
        private bool nameTableTrailingNull;
        private double editorFontSize = 12.0;

        public PreviewWindow(string filePath, string displayName, Func<string, Task> saveCallback = null)
        {
            InitializeComponent();
            this.filePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
            this.displayName = string.IsNullOrWhiteSpace(displayName) ? Path.GetFileName(filePath) : displayName;
            this.saveCallback = saveCallback;
            TitleText.Text = this.displayName;
            Title = this.displayName;
            LoadContent();
        }

        private bool CanSave => saveCallback != null;

        private void LoadContent()
        {
            loading = true;
            try
            {
                var bytes = File.ReadAllBytes(filePath);
                originalBytes = bytes;
                var extension = Path.GetExtension(filePath).ToLowerInvariant();
                contentKind = extension == ".gxt2"
                    ? PreviewContentKind.Gxt2
                    : extension == ".nametable"
                        ? PreviewContentKind.NameTable
                        : extension == ".ymf"
                            ? PreviewContentKind.YmfManifest
                            : PreviewContentKind.Regular;
                textMode = contentKind != PreviewContentKind.Regular || IsTextExtension(extension) || LooksLikeText(bytes);
                if (contentKind == PreviewContentKind.Gxt2)
                {
                    ContentBox.Text = PreviewContentCodec.DecodeGxt2(bytes, filePath);
                    encodingKind = TextEncodingKind.Utf8;
                }
                else if (contentKind == PreviewContentKind.YmfManifest)
                {
                    ContentBox.Text = PreviewContentCodec.DecodeYmfManifest(bytes, filePath);
                    encodingKind = TextEncodingKind.Utf8;
                }
                else
                {
                    encodingKind = DetectEncoding(bytes);
                    if (contentKind == PreviewContentKind.NameTable)
                    {
                        ContentBox.Text = PreviewContentCodec.DecodeNameTable(bytes, out nameTableTrailingNull);
                    }
                    else ContentBox.Text = textMode ? Decode(bytes, encodingKind) : BuildHexPreview(bytes);
                }

                var isManifest = contentKind == PreviewContentKind.YmfManifest;
                ContentBox.IsReadOnly = !textMode || !CanSave;
                SaveButton.Visibility = textMode && CanSave ? Visibility.Visible : Visibility.Collapsed;
                SaveAsButton.Visibility = textMode ? Visibility.Visible : Visibility.Collapsed;
                EncodingCombo.IsEnabled = textMode && CanSave && contentKind != PreviewContentKind.Gxt2 && !isManifest;
                SelectEncodingItem();
                UpdateLineNumbers();
                SetDirty(false);
                if (isManifest) Title = displayName + " — Manifest Viewer";
                StatusText.Text = isManifest
                    ? (CanSave ? "Manifest Viewer (XML) · UTF-8 · редактирование разрешено" : "Manifest Viewer (XML) · UTF-8")
                    : (textMode ? "Текстовый редактор · " + EncodingLabel() : bytes.Length.ToString("N0") + " bytes · hex (первые 256 KB)");
            }
            catch (Exception ex)
            {
                textMode = false;
                ContentBox.IsReadOnly = true;
                ContentBox.Text = "Не удалось прочитать файл:\n" + ex.Message;
                UpdateLineNumbers();
                StatusText.Text = "Ошибка чтения: " + ex.Message;
            }
            finally { loading = false; UpdateCaretStatus(); }
        }

        private static bool IsTextExtension(string extension) => new[] { ".txt", ".xml", ".json", ".meta", ".ymap", ".ytyp", ".ybn", ".ynv", ".ycd", ".ini", ".cfg", ".log", ".csv", ".vdf", ".sps", ".ugc", ".ide", ".ipl" }.Contains(extension);

        private static bool LooksLikeText(byte[] bytes)
        {
            if (bytes.Length == 0) return true;
            var count = Math.Min(bytes.Length, 4096);
            var controls = 0;
            for (var i = 0; i < count; i++)
                if (bytes[i] == 0 || bytes[i] < 9 || bytes[i] > 13 && bytes[i] < 32) controls++;
            return controls < count / 20;
        }

        private static TextEncodingKind DetectEncoding(byte[] bytes)
        {
            if (bytes.Length >= 2 && bytes[0] == 0xff && bytes[1] == 0xfe) return TextEncodingKind.Utf16Le;
            if (bytes.Length >= 2 && bytes[0] == 0xfe && bytes[1] == 0xff) return TextEncodingKind.Utf16Be;
            if (bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf) return TextEncodingKind.Utf8Bom;
            return TextEncodingKind.Utf8;
        }

        private static Encoding GetEncoding(TextEncodingKind kind) => kind == TextEncodingKind.Utf16Le ? new UnicodeEncoding(false, false, true) : kind == TextEncodingKind.Utf16Be ? new UnicodeEncoding(true, false, true) : new UTF8Encoding(false, true);

        private static string Decode(byte[] bytes, TextEncodingKind kind)
        {
            var skip = kind == TextEncodingKind.Utf8Bom ? 3 : kind == TextEncodingKind.Utf16Le || kind == TextEncodingKind.Utf16Be ? 2 : 0;
            return GetEncoding(kind).GetString(bytes.Skip(Math.Min(skip, bytes.Length)).ToArray());
        }

        private string EncodingLabel() => encodingKind == TextEncodingKind.Utf8Bom ? "UTF-8 BOM" : encodingKind == TextEncodingKind.Utf16Le ? "UTF-16 LE" : encodingKind == TextEncodingKind.Utf16Be ? "UTF-16 BE" : "UTF-8";

        private void SelectEncodingItem()
        {
            var tag = encodingKind == TextEncodingKind.Utf8Bom ? "utf8bom" : encodingKind == TextEncodingKind.Utf16Le ? "utf16le" : encodingKind == TextEncodingKind.Utf16Be ? "utf16be" : "utf8";
            EncodingCombo.SelectedItem = EncodingCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(x => (x.Tag as string) == tag);
        }

        private void EncodingCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (loading || !(EncodingCombo.SelectedItem is ComboBoxItem item)) return;
            var tag = item.Tag as string;
            var next = tag == "utf8bom" ? TextEncodingKind.Utf8Bom : tag == "utf16le" ? TextEncodingKind.Utf16Le : tag == "utf16be" ? TextEncodingKind.Utf16Be : TextEncodingKind.Utf8;
            if (next != encodingKind) { encodingKind = next; SetDirty(true); }
        }

        private void ContentBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!loading && textMode && !ContentBox.IsReadOnly) SetDirty(true);
            UpdateLineNumbers();
            UpdateCaretStatus();
            UpdateFindMatchesCount();
        }

        private void ContentBox_SelectionChanged(object sender, RoutedEventArgs e) => UpdateCaretStatus();

        private void ContentBox_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            LineNumberScroll?.ScrollToVerticalOffset(e.VerticalOffset);
        }

        private void ContentBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            e.Handled = true;
            SetEditorFontSize(editorFontSize + (e.Delta > 0 ? 1.0 : -1.0));
        }

        private void SetEditorFontSize(double size)
        {
            var clamped = Math.Max(9.0, Math.Min(28.0, size));
            if (Math.Abs(clamped - editorFontSize) < 0.01) return;
            editorFontSize = clamped;
            if (ContentBox != null) ContentBox.FontSize = clamped;
            if (LineNumbersText != null) LineNumbersText.FontSize = clamped;
        }

        private void UpdateLineNumbers()
        {
            if (LineNumbersText == null || ContentBox == null) return;
            var text = ContentBox.Text ?? string.Empty;
            var lineCount = 1;
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] == '\n') lineCount++;
            }

            // Cap synchronous gutter string for huge multi-hundred-thousand-line hex dumps
            var displayCount = Math.Min(lineCount, 50000);
            var sb = new StringBuilder(displayCount * 5);
            for (var i = 1; i <= displayCount; i++)
            {
                if (i > 1) sb.Append('\n');
                sb.Append(i);
            }
            LineNumbersText.Text = sb.ToString();
        }

        private void SetDirty(bool value)
        {
            dirty = value;
            SaveButton.IsEnabled = dirty && CanSave;
            Title = (dirty ? "* " : "") + displayName + (contentKind == PreviewContentKind.YmfManifest ? " — Manifest Viewer" : string.Empty);
            if (textMode)
            {
                StatusText.Text = contentKind == PreviewContentKind.YmfManifest
                    ? "Manifest Viewer (XML) · UTF-8" + (dirty ? " · изменено" : string.Empty)
                    : EncodingLabel() + (dirty ? " · изменено" : "");
            }
        }

        private void UpdateCaretStatus()
        {
            if (CaretText == null || ContentBox == null || !textMode) return;
            var text = ContentBox.Text ?? string.Empty;
            var index = Math.Max(0, Math.Min(ContentBox.CaretIndex, text.Length));
            var line = ContentBox.GetLineIndexFromCharacterIndex(index);
            if (line < 0) line = 0;
            var start = ContentBox.GetCharacterIndexFromLineIndex(line);
            CaretText.Text = "Стр " + (line + 1) + ", Стб " + (index - start + 1) + " · " + ContentBox.LineCount + " строк · " + EncodingLabel();
        }

        private async void Save_Click(object sender, RoutedEventArgs e) { await SaveCurrentAsync(); }

        private async Task<bool> SaveCurrentAsync()
        {
            if (!textMode || !dirty) return true;
            try
            {
                var bytes = EncodeCurrent();
                var staged = filePath + ".pending-" + Guid.NewGuid().ToString("N");
                WriteAtomic(staged, bytes);
                try
                {
                    if (CanSave) await saveCallback(staged);
                    WriteAtomic(filePath, bytes);
                    originalBytes = bytes;
                }
                finally { TryDelete(staged); }
                SetDirty(false);
                StatusText.Text = "Сохранено";
                return true;
            }
            catch (Exception ex) { StatusText.Text = "Ошибка сохранения: " + ex.Message; return false; }
        }

        private byte[] EncodeCurrent()
        {
            if (contentKind == PreviewContentKind.Gxt2) return PreviewContentCodec.EncodeGxt2(ContentBox.Text);
            if (contentKind == PreviewContentKind.YmfManifest) return PreviewContentCodec.EncodeYmfManifest(ContentBox.Text, originalBytes, filePath);
            var text = ContentBox.Text ?? "";
            if (contentKind == PreviewContentKind.NameTable)
            {
                return PreviewContentCodec.EncodeNameTable(text, nameTableTrailingNull);
            }
            var payload = GetEncoding(encodingKind).GetBytes(text);
            var preamble = encodingKind == TextEncodingKind.Utf8Bom ? new UTF8Encoding(true).GetPreamble() : encodingKind == TextEncodingKind.Utf16Le ? new UnicodeEncoding(false, true).GetPreamble() : encodingKind == TextEncodingKind.Utf16Be ? new UnicodeEncoding(true, true).GetPreamble() : Array.Empty<byte>();
            return preamble.Concat(payload).ToArray();
        }

        private void SaveAs_Click(object sender, RoutedEventArgs e)
        {
            if (!textMode) return;
            var dialog = new SaveFileDialog { FileName = Path.GetFileName(filePath), Filter = "Текстовые файлы|*.txt;*.xml;*.json;*.meta;*.ymap;*.ytyp;*.ini;*.cfg;*.gxt2;*.nametable|Все файлы|*.*" };
            if (dialog.ShowDialog(this) == true)
            {
                try { WriteAtomic(dialog.FileName, EncodeCurrent()); StatusText.Text = "Сохранено как: " + Path.GetFileName(dialog.FileName); }
                catch (Exception ex) { StatusText.Text = "Ошибка сохранения: " + ex.Message; }
            }
        }

        private void FindToggle_Click(object sender, RoutedEventArgs e)
        {
            var open = FindToggleButton?.IsChecked == true;
            SetFindBarOpen(open);
        }

        private void SetFindBarOpen(bool open)
        {
            if (FindBar != null) FindBar.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            if (FindToggleButton != null) FindToggleButton.IsChecked = open;
            if (open)
            {
                if (!string.IsNullOrEmpty(ContentBox?.SelectedText) && !ContentBox.SelectedText.Contains('\n'))
                {
                    FindBox.Text = ContentBox.SelectedText;
                }
                FindBox?.Focus();
                FindBox?.SelectAll();
                UpdateFindMatchesCount();
            }
            else
            {
                ContentBox?.Focus();
            }
        }

        private void FindClose_Click(object sender, RoutedEventArgs e) => SetFindBarOpen(false);

        private void FindBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateFindMatchesCount();

        private void FindBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                FindStep((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1);
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                SetFindBarOpen(false);
            }
        }

        private void FindNext_Click(object sender, RoutedEventArgs e) => FindStep(1);
        private void FindPrev_Click(object sender, RoutedEventArgs e) => FindStep(-1);

        private void UpdateFindMatchesCount()
        {
            if (FindMatchText == null || FindBox == null || ContentBox == null) return;
            var query = FindBox.Text;
            if (string.IsNullOrEmpty(query))
            {
                FindMatchText.Text = string.Empty;
                return;
            }
            var text = ContentBox.Text ?? string.Empty;
            var count = 0;
            var idx = 0;
            while ((idx = text.IndexOf(query, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                count++;
                idx += Math.Max(1, query.Length);
            }
            FindMatchText.Text = count == 0 ? "0 совп." : count + " совп.";
        }

        private void FindStep(int direction)
        {
            var query = FindBox?.Text;
            if (string.IsNullOrEmpty(query) || ContentBox == null) return;
            var text = ContentBox.Text ?? string.Empty;
            if (text.Length == 0) return;

            int matchIdx;
            if (direction >= 0)
            {
                var start = Math.Min(text.Length, ContentBox.SelectionStart + ContentBox.SelectionLength);
                matchIdx = text.IndexOf(query, start, StringComparison.OrdinalIgnoreCase);
                if (matchIdx < 0) matchIdx = text.IndexOf(query, 0, StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                var start = Math.Max(0, ContentBox.SelectionStart - 1);
                matchIdx = start > 0 ? text.LastIndexOf(query, start, StringComparison.OrdinalIgnoreCase) : -1;
                if (matchIdx < 0) matchIdx = text.LastIndexOf(query, text.Length - 1, StringComparison.OrdinalIgnoreCase);
            }

            if (matchIdx >= 0)
            {
                ContentBox.Focus();
                ContentBox.Select(matchIdx, query.Length);
                var line = ContentBox.GetLineIndexFromCharacterIndex(matchIdx);
                if (line >= 0) ContentBox.ScrollToLine(line);
                UpdateCaretStatus();
            }
        }

        private void WrapToggle_Click(object sender, RoutedEventArgs e)
        {
            var wrap = WrapToggleButton?.IsChecked == true;
            if (ContentBox != null) ContentBox.TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
            if (GutterBorder != null) GutterBorder.Visibility = wrap ? Visibility.Collapsed : Visibility.Visible;
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (allowClose || !dirty) return;
            var result = DarkConfirmDialog.Show(
                this,
                "Изменения",
                "Есть несохранённые изменения. Сохранить перед закрытием?",
                allowCancel: true,
                yesLabel: "Сохранить",
                noLabel: "Не сохранять",
                cancelLabel: "Отмена");
            if (result == MessageBoxResult.Cancel) { e.Cancel = true; return; }
            if (result == MessageBoxResult.Yes) { e.Cancel = true; _ = SaveThenCloseAsync(); }
        }

        private async Task SaveThenCloseAsync() { if (await SaveCurrentAsync()) { allowClose = true; Close(); } }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.S && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift)) { e.Handled = true; SaveAs_Click(this, new RoutedEventArgs()); }
            else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; Save_Click(this, new RoutedEventArgs()); }
            else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; SetFindBarOpen(true); }
            else if (e.Key == Key.F3) { e.Handled = true; FindStep((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1); }
            else if (e.Key == Key.D0 && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; SetEditorFontSize(12.0); }
            else if (e.Key == Key.Escape && FindBar?.Visibility == Visibility.Visible) { e.Handled = true; SetFindBarOpen(false); }
            else if (e.Key == Key.F5)
            {
                e.Handled = true;
                if (!dirty || DarkConfirmDialog.Show(
                    this,
                    "Изменения",
                    "Есть несохранённые изменения. Перечитать файл без сохранения?",
                    allowCancel: false,
                    yesLabel: "Перечитать",
                    noLabel: "Отмена") == MessageBoxResult.Yes)
                {
                    LoadContent();
                }
            }
        }

        private static void WriteAtomic(string path, byte[] bytes)
        {
            var temp = path + ".write-" + Guid.NewGuid().ToString("N");
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
                if (File.Exists(path)) { try { File.Replace(temp, path, null); } catch (IOException) { File.Move(temp, path, true); } catch (PlatformNotSupportedException) { File.Move(temp, path, true); } }
                else File.Move(temp, path);
            }
            finally { TryDelete(temp); }
        }

        private static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }

        private static string BuildHexPreview(byte[] bytes)
        {
            var count = Math.Min(bytes.Length, 256 * 1024);
            var output = new StringBuilder(count * 4);
            for (var offset = 0; offset < count; offset += 16)
            {
                output.Append(offset.ToString("X8")).Append("  ");
                for (var i = 0; i < 16; i++) output.Append(offset + i < count ? bytes[offset + i].ToString("X2") + " " : "   ");
                output.Append(" | ");
                for (var i = 0; i < 16 && offset + i < count; i++) output.Append(bytes[offset + i] >= 32 && bytes[offset + i] < 127 ? (char)bytes[offset + i] : '.');
                output.AppendLine();
            }
            return output.ToString();
        }

        private enum PreviewContentKind { Regular, Gxt2, NameTable, YmfManifest }
        private enum TextEncodingKind { Utf8, Utf8Bom, Utf16Le, Utf16Be }
    }
}
