using CodeWalker.GameFiles;
using System;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Win32;

namespace CodeWalker.ModelViewerHost
{
    internal static class SpecializedFileExporter
    {
        public static void ExportXml(string inputPath, string outputPath)
        {
            var xml = ConvertXml(inputPath, Path.GetDirectoryName(outputPath), out _);
            File.WriteAllText(outputPath, xml, Encoding.UTF8);
        }

        public static void ExportXmlToDirectory(string inputPath, string outputDirectory)
        {
            Directory.CreateDirectory(outputDirectory);
            var xml = ConvertXml(inputPath, outputDirectory, out var fileName);
            File.WriteAllText(Path.Combine(outputDirectory, Path.GetFileName(fileName)), xml, Encoding.UTF8);
        }

        private static string ConvertXml(string inputPath, string outputDirectory, out string fileName)
        {
            var data = File.ReadAllBytes(inputPath);
            var entry = CreateEntry(inputPath, ref data);
            var xml = MetaXml.GetXml(entry, data, out fileName, outputDirectory);
            if (string.IsNullOrWhiteSpace(xml)) throw new InvalidDataException("Формат не поддерживает XML-представление");
            return xml;
        }

        public static int ExportAwc(string inputPath, string outputDirectory)
        {
            EnsureGameKeys();
            Directory.CreateDirectory(outputDirectory);
            var data = File.ReadAllBytes(inputPath);
            var entry = CreateEntry(inputPath, ref data);
            var awc = RpfFile.GetFile<AwcFile>(entry, data);
            if (awc?.Streams == null) throw new InvalidDataException("AWC не содержит потоков");
            var manifest = new StringBuilder();
            var index = 0;
            var exported = 0;
            foreach (var stream in awc.Streams)
            {
                index++;
                try
                {
                    var isMidi = stream?.MidiChunk != null;
                    var bytes = isMidi ? stream.MidiChunk.Data : stream?.GetWavFile();
                    if (bytes == null || bytes.Length == 0) continue;
                    var fileName = "stream_" + index.ToString("D3") + (isMidi ? ".midi" : ".wav");
                    File.WriteAllBytes(Path.Combine(outputDirectory, fileName), bytes);
                    manifest.Append(index).Append('|').Append(fileName).Append('|').Append(isMidi ? "MIDI" : "WAV").Append('|').Append(bytes.Length).AppendLine();
                    exported++;
                }
                catch (Exception ex)
                {
                    manifest.Append(index).Append("||ERROR|").Append(0).Append('|').Append(ex.Message.Replace('|', '/')).AppendLine();
                }
            }
            File.WriteAllText(Path.Combine(outputDirectory, "audio.manifest"), manifest.ToString(), Encoding.UTF8);
            return exported;
        }

        private static void EnsureGameKeys()
        {
            if (GTA5Keys.PC_AWC_KEY != null) return;
            foreach (var keyPath in new[] { @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Rockstar Games\Grand Theft Auto V", @"HKEY_LOCAL_MACHINE\SOFTWARE\Rockstar Games\Grand Theft Auto V" })
            {
                var gtaPath = Registry.GetValue(keyPath, "InstallFolder", null) as string;
                if (!string.IsNullOrWhiteSpace(gtaPath) && File.Exists(Path.Combine(gtaPath, "GTA5.exe"))) { GTA5Keys.LoadFromPath(gtaPath, false, null); return; }
            }
            throw new InvalidOperationException("Не найден GTA5.exe для загрузки AWC key");
        }

        private static RpfFileEntry CreateEntry(string inputPath, ref byte[] data)
        {
            var name = Path.GetFileName(inputPath); RpfFileEntry entry;
            if (data.Length >= 16 && BitConverter.ToUInt32(data, 0) == 0x37435352)
            {
                var resource = RpfFile.CreateResourceFileEntry(ref data, 0); data = ResourceBuilder.Decompress(data); entry = resource;
            }
            else entry = new RpfBinaryFileEntry();
            entry.Name = name; entry.NameLower = name.ToLowerInvariant(); entry.Path = inputPath;
            return entry;
        }
    }
}
