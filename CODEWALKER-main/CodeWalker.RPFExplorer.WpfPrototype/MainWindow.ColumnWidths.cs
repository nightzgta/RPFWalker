using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class MainWindow
    {
        private IEnumerable<FileRow> columnWidthRows;

        private void MeasureFileListColumns(IEnumerable<FileRow> rows = null, bool growOnly = false)
        {
            if (FileGridView == null || FileList == null) return;
            if (!growOnly && rows != null) columnWidthRows = rows;
            rows ??= columnWidthRows ?? FileList.Items.OfType<FileRow>();
            var fontSize = TryFindResource("ExplorerRowFontSize") is double size ? size : FileList.FontSize;
            var typeface = new Typeface(FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            typeface.TryGetGlyphTypeface(out var glyphs);
            var dpi = VisualTreeHelper.GetDpi(FileList).PixelsPerDip;
            double TextWidth(string text)
            {
                if (string.IsNullOrEmpty(text)) return 0;
                if (glyphs != null)
                {
                    var width = 0d;
                    var simple = true;
                    foreach (var character in text)
                    {
                        if ((character >= '\u0590' && character <= '\u08ff') || char.IsSurrogate(character) ||
                            !glyphs.CharacterToGlyphMap.TryGetValue(character, out var glyph))
                        {
                            simple = false;
                            break;
                        }
                        width += glyphs.AdvanceWidths[glyph];
                    }
                    if (simple) return width * fontSize;
                }
                return new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    typeface, fontSize, Brushes.Transparent, dpi).WidthIncludingTrailingWhitespace;
            }

            var name = 96d;
            // Reserve room for archive labels and asynchronously loaded encryption badges and folder sizes.
            var type = Math.Max(122, TextWidth("Windows Command Script") + 16);
            var sizeWidth = Math.Max(82, TextWidth("~9999,99 GB") + 16);
            var path = 70d;
            var extension = 70d;
            var attributes = 85d;
            var modified = 140d;
            var includePath = FileGridView.Columns.Contains(PathColumn);
            var includeDetails = FileGridView.Columns.Contains(ExtensionColumn) ||
                FileGridView.Columns.Contains(AttributesColumn) || FileGridView.Columns.Contains(ModifiedColumn);
            var thumbnailExtraWidth = Math.Clamp(settings.YtdThumbnailSize, 18, 72) - 18;
            foreach (var row in rows)
            {
                var cellPadding = 42 + (row.IsYtd && row.ShowThumbnail ? thumbnailExtraWidth : 0);
                name = Math.Max(name, TextWidth(row.Name) + cellPadding);
                type = Math.Max(type, TextWidth(row.Type) + (row.IsArchive ? 51 : 16));
                sizeWidth = Math.Max(sizeWidth, TextWidth(row.Size) + 16);
                if (includePath) path = Math.Max(path, TextWidth(row.Path) + 16);
                if (includeDetails)
                {
                    extension = Math.Max(extension, TextWidth(row.ExtensionLabel) + 16);
                    attributes = Math.Max(attributes, TextWidth(row.Attributes) + 16);
                    modified = Math.Max(modified, TextWidth(row.ModifiedText) + 16);
                }
            }

            SetWidth(NameColumn, name);
            SetWidth(TypeColumn, type);
            SetWidth(SizeColumn, sizeWidth);
            SetWidth(PathColumn, path);
            SetWidth(ExtensionColumn, extension);
            SetWidth(AttributesColumn, attributes);
            SetWidth(ModifiedColumn, modified);

            void SetWidth(System.Windows.Controls.GridViewColumn column, double width)
            {
                width = Math.Ceiling(width);
                if (double.IsNaN(column.Width) || (growOnly ? width > column.Width : width != column.Width))
                    column.Width = width;
            }
        }
    }
}
