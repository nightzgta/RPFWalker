using CodeWalker.GameFiles;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>
    /// Format-specific text conversion used by PreviewWindow. Keeping GXT2 and
    /// name-table conversion outside the WPF code-behind makes the legacy
    /// FileTypeAction routes testable without starting a Dispatcher.
    /// </summary>
    public static class PreviewContentCodec
    {
        public static string DecodeGxt2(byte[] bytes, string fileName)
        {
            if (bytes == null) throw new ArgumentNullException(nameof(bytes));
            var name = string.IsNullOrWhiteSpace(fileName) ? "preview.gxt2" : Path.GetFileName(fileName);
            var entry = new RpfBinaryFileEntry
            {
                Name = name,
                NameLower = name.ToLowerInvariant(),
                Path = name,
                FileSize = (uint)Math.Min(bytes.Length, uint.MaxValue),
                FileUncompressedSize = (uint)Math.Min(bytes.Length, uint.MaxValue)
            };
            var gxt = new Gxt2File();
            gxt.Load(bytes, entry);
            if (gxt.TextEntries == null) throw new InvalidDataException("Некорректный заголовок GXT2.");
            return gxt.ToText() ?? string.Empty;
        }

        public static byte[] EncodeGxt2(string text) => Gxt2File.FromText(text ?? string.Empty).Save();

        public static string DecodeNameTable(byte[] bytes, out bool trailingNull)
        {
            if (bytes == null) throw new ArgumentNullException(nameof(bytes));
            trailingNull = bytes.Length > 0 && bytes[bytes.Length - 1] == 0;
            return Encoding.UTF8.GetString(bytes).Replace('\0', '\n');
        }

        public static byte[] EncodeNameTable(string text, bool trailingNull)
        {
            text = (text ?? string.Empty).Replace("\r", string.Empty);
            if (trailingNull && !text.EndsWith("\n", StringComparison.Ordinal)) text += "\n";
            return Encoding.UTF8.GetBytes(text.Replace('\n', '\0'));
        }

        public static string DecodeYmfManifest(byte[] bytes, string fileName)
        {
            if (bytes == null) throw new ArgumentNullException(nameof(bytes));
            var utf8 = Encoding.UTF8.GetString(bytes);
            var trimmed = utf8.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            if (trimmed.StartsWith("<", StringComparison.Ordinal))
            {
                return utf8;
            }

            var name = string.IsNullOrWhiteSpace(fileName) ? "manifest.ymf" : Path.GetFileName(fileName);
            var lower = name.ToLowerInvariant();
            var data = bytes;
            RpfFileEntry entry;

            if (data.Length >= 16 && BitConverter.ToUInt32(data, 0) == 0x37435352)
            {
                var resEntry = RpfFile.CreateResourceFileEntry(ref data, 0);
                data = ResourceBuilder.Decompress(data);
                entry = resEntry;
            }
            else
            {
                entry = new RpfBinaryFileEntry
                {
                    FileSize = (uint)Math.Min(data.Length, uint.MaxValue),
                    FileUncompressedSize = (uint)Math.Min(data.Length, uint.MaxValue)
                };
            }

            entry.Name = name;
            entry.NameLower = lower;
            entry.Path = name;
            entry.NameHash = JenkHash.GenHash(lower);
            entry.ShortNameHash = JenkHash.GenHash(Path.GetFileNameWithoutExtension(lower) ?? lower);

            var ymf = new YmfFile();
            ymf.Load(data, entry);

            string xml = null;
            if (ymf.Meta != null) xml = MetaXml.GetXml(ymf.Meta);
            else if (ymf.Pso != null) xml = PsoXml.GetXml(ymf.Pso);
            else if (ymf.Rbf != null) xml = RbfXml.GetXml(ymf.Rbf);

            if (string.IsNullOrWhiteSpace(xml))
            {
                throw new InvalidDataException("Не удалось декодировать бинарный Manifest (.ymf) в XML.");
            }
            return xml;
        }

        public static byte[] EncodeYmfManifest(string xmlText, byte[] originalBytes, string fileName)
        {
            if (originalBytes != null && originalBytes.Length > 0)
            {
                var origUtf8 = Encoding.UTF8.GetString(originalBytes);
                if (origUtf8.TrimStart('\uFEFF', ' ', '\t', '\r', '\n').StartsWith("<", StringComparison.Ordinal))
                {
                    return new UTF8Encoding(false).GetBytes(xmlText ?? string.Empty);
                }
            }

            var doc = new XmlDocument();
            doc.LoadXml(xmlText ?? string.Empty);

            byte[] encoded = null;
            if (originalBytes != null && originalBytes.Length >= 4)
            {
                var magic = BitConverter.ToUInt32(originalBytes, 0);
                if (magic == 0x37435352) // RSC7
                {
                    encoded = XmlMeta.GetRSCData(doc);
                }
                else if (magic == 0x30464252) // RBF0
                {
                    encoded = XmlMeta.GetRBFData(doc);
                }
            }

            encoded ??= XmlMeta.GetPSOData(doc) ?? XmlMeta.GetRBFData(doc) ?? XmlMeta.GetRSCData(doc);
            if (encoded == null || encoded.Length == 0)
            {
                throw new InvalidDataException("Не удалось закодировать XML обратно в бинарный Manifest (.ymf).");
            }
            return encoded;
        }
    }
}
