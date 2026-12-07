using CodeWalker.GameFiles;
using CodeWalker.ModelViewer;
using CodeWalker.ModelViewerHost;
using CodeWalker.Tools;
using CodeWalker.Utils;
using System;
using System.IO;
using System.Linq;
using System.Text;

namespace CodeWalker.ModelConverter
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            try
            {
                if (args.Length >= 3 && Is(args[0], "--export-textures"))
                    return ThreeTextureExporter.Export(Full(args[1]), Full(args[2])) > 0 ? 0 : 3;
                if (args.Length >= 3 && Is(args[0], "--export-thumbnail"))
                {
                    ThreeTextureExporter.ExportThumbnail(Full(args[1]), Full(args[2]), 72);
                    return 0;
                }
                if (args.Length >= 4 && Is(args[0], "--export-dds"))
                {
                    ThreeTextureExporter.ExportDds(Full(args[1]), args[2], Full(args[3]));
                    return 0;
                }
                if (args.Length >= 5 && Is(args[0], "--replace-texture"))
                {
                    ThreeTextureExporter.Replace(Full(args[1]), args[2], Full(args[3]), Full(args[4]));
                    return 0;
                }
                if (args.Length >= 6 && Is(args[0], "--replace-mip"))
                {
                    ThreeTextureExporter.ReplaceMip(Full(args[1]), args[2], int.Parse(args[3]), Full(args[4]), Full(args[5]));
                    return 0;
                }
                if (args.Length >= 5 && Is(args[0], "--add-texture"))
                {
                    ThreeTextureExporter.Add(Full(args[1]), Full(args[2]), args[3], Full(args[4]));
                    return 0;
                }
                if (args.Length >= 4 && Is(args[0], "--delete-texture"))
                {
                    ThreeTextureExporter.Delete(Full(args[1]), args[2], Full(args[3]));
                    return 0;
                }
                if (args.Length >= 5 && Is(args[0], "--rename-texture"))
                {
                    ThreeTextureExporter.Rename(Full(args[1]), args[2], args[3], Full(args[4]));
                    return 0;
                }
                if (args.Length >= 7 && Is(args[0], "--texture-properties"))
                {
                    ThreeTextureExporter.UpdateProperties(Full(args[1]), args[2], args[3], int.Parse(args[4]), args[5], Full(args[6]));
                    return 0;
                }
                if (args.Length >= 4 && Is(args[0], "--batch-import-textures"))
                {
                    ThreeTextureExporter.BatchImport(Full(args[1]), Full(args[2]), args.Skip(3).Select(Full));
                    return 0;
                }
                if (args.Length >= 3 && Is(args[0], "--export-file-xml"))
                {
                    SpecializedFileExporter.ExportXml(Full(args[1]), Full(args[2]));
                    return 0;
                }
                if (args.Length >= 3 && Is(args[0], "--export-file-xml-directory"))
                {
                    SpecializedFileExporter.ExportXmlToDirectory(Full(args[1]), Full(args[2]));
                    return 0;
                }
                if (args.Length >= 3 && Is(args[0], "--export-awc"))
                    return SpecializedFileExporter.ExportAwc(Full(args[1]), Full(args[2])) > 0 ? 0 : 3;
                if (args.Length >= 4 && Is(args[0], "--probe-animation"))
                {
                    ModelViewerSceneAdapter adapter;
                    var session = OpenSession(Full(args[1]), out adapter);
                    return AnimationSceneExporter.Probe(session, Full(args[2]), Full(args[3])) > 0 ? 0 : 3;
                }
                if (args.Length >= 5 && Is(args[0], "--export-animation"))
                {
                    ModelViewerSceneAdapter adapter;
                    var session = OpenSession(Full(args[1]), out adapter);
                    return AnimationSceneExporter.Export(session, Full(args[2]), args[3], Full(args[4])) > 0 ? 0 : 3;
                }
                if (args.Length >= 3 && Is(args[0], "--export-scene"))
                {
                    ModelViewerSceneAdapter adapter;
                    var session = OpenSession(Full(args[1]), out adapter);
                    Texture diffuse = null;
                    string diffuseSource;
                    if (session.DefaultExistingYtd != null)
                        adapter.TryResolveExistingYtdDiffuse(session, session.DefaultExistingYtd, out diffuse, out diffuseSource);
                    var stats = ThreeSceneExporter.Export(session, Full(args[2]), diffuse);
                    Log("scene exported: meshes=" + stats.Meshes + ", vertices=" + stats.Vertices + ", triangles=" + stats.Triangles);
                    return stats.Meshes > 0 ? 0 : 3;
                }
                if (args.Length >= 4 && Is(args[0], "--dlc-merge-analyze"))
                    return AnalyzeDlcMerge(Full(args[1]), Full(args[2]), Full(args[3]));
                if (args.Length >= 5 && Is(args[0], "--dlc-merge-transfer"))
                    return TransferDlcMerge(Full(args[1]), Full(args[2]), Full(args[3]), args.Skip(4).ToArray());
                if (args.Length >= 9 && Is(args[0], "--texture-lab"))
                {
                    TextureLabCommand.Process(Full(args[1]), Full(args[2]), args[3],
                        int.Parse(args[4]), int.Parse(args[5]),
                        float.Parse(args[6], System.Globalization.CultureInfo.InvariantCulture),
                        float.Parse(args[7], System.Globalization.CultureInfo.InvariantCulture), args[8]);
                    return 0;
                }

                Console.Error.WriteLine("Unsupported or incomplete converter command.");
                return 1;
            }
            catch (Exception ex)
            {
                Log("FATAL " + ex);
                Console.Error.WriteLine(ex.Message);
                return 2;
            }
        }

        private static ModelViewerSession OpenSession(string path, out ModelViewerSceneAdapter adapter)
        {
            var name = Path.GetFileName(path);
            var lower = name.ToLowerInvariant();
            var data = File.ReadAllBytes(path);
            RpfResourceFileEntry entry;
            if (data.Length >= 16 && BitConverter.ToUInt32(data, 0) == 0x37435352)
            {
                entry = RpfFile.CreateResourceFileEntry(ref data, 0);
                data = ResourceBuilder.Decompress(data);
            }
            else entry = new RpfResourceFileEntry();
            entry.Name = name;
            entry.NameLower = lower;
            entry.Path = path;
            entry.NameHash = JenkHash.GenHash(lower);
            entry.ShortNameHash = JenkHash.GenHash(Path.GetFileNameWithoutExtension(lower) ?? lower);
            adapter = new ModelViewerSceneAdapter(null, message => Log("ERROR " + message), message => Log("INFO " + message));
            return adapter.Open(entry, data);
        }

        private static int AnalyzeDlcMerge(string source, string target, string manifestPath)
        {
            var log = new StringBuilder();
            Directory.CreateDirectory(Path.GetDirectoryName(manifestPath) ?? ".");
            try
            {
                var engine = new DlcRpfMergeEngine();
                var analysis = engine.AnalyzeArchives(source, target, new InlineProgress(value => log.AppendLine(value)));
                var lines = analysis.Groups.Select(group => string.Join("|",
                    "GROUP",
                    EncodeBase64(group.Key),
                    EncodeBase64(group.DisplayName),
                    EncodeBase64(group.TransferSummary),
                    EncodeBase64(group.TargetStatus),
                    group.Files.Count.ToString())).ToList();
                lines.Insert(0, string.Join("|", "META", EncodeBase64(analysis.TargetMergeArchiveRelativePath), analysis.Groups.Count.ToString()));
                File.WriteAllLines(manifestPath, lines, new UTF8Encoding(false));
                return analysis.Groups.Count > 0 ? 0 : 3;
            }
            finally
            {
                File.WriteAllText(manifestPath + ".log", log.ToString(), new UTF8Encoding(false));
            }
        }

        private static int TransferDlcMerge(string source, string target, string resultPath, string[] keys)
        {
            var log = new StringBuilder();
            Directory.CreateDirectory(Path.GetDirectoryName(resultPath) ?? ".");
            try
            {
                var progress = new InlineProgress(value => log.AppendLine(value));
                var engine = new DlcRpfMergeEngine();
                var analysis = engine.AnalyzeArchives(source, target, progress);
                var wanted = new System.Collections.Generic.HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
                var groups = analysis.Groups.Where(group => wanted.Contains(group.Key)).ToList();
                if (groups.Count == 0) throw new InvalidOperationException("Не выбраны группы для переноса.");
                var result = engine.TransferGroups(analysis, groups, progress);
                File.WriteAllText(resultPath, "groups=" + result.TransferredGroups + Environment.NewLine + "files=" + result.TransferredFiles + Environment.NewLine, new UTF8Encoding(false));
                return 0;
            }
            finally
            {
                File.WriteAllText(resultPath + ".log", log.ToString(), new UTF8Encoding(false));
            }
        }

        private static string EncodeBase64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value ?? string.Empty));
        private sealed class InlineProgress : IProgress<string>
        {
            private readonly Action<string> action;
            public InlineProgress(Action<string> action) { this.action = action; }
            public void Report(string value) => action(value);
        }

        private static bool Is(string value, string expected) => string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);
        private static string Full(string value) => Path.GetFullPath(value);

        private static void Log(string message)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(message)) return;
                var verbose = string.Equals(Environment.GetEnvironmentVariable("RPF_EXPLORER_VERBOSE_LOG"), "1", StringComparison.OrdinalIgnoreCase);
                var isError = message.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase) ||
                              message.StartsWith("FATAL", StringComparison.OrdinalIgnoreCase) ||
                              message.IndexOf("FAIL", StringComparison.OrdinalIgnoreCase) >= 0 ||
                              message.IndexOf("EXCEPTION", StringComparison.OrdinalIgnoreCase) >= 0;
                if (!verbose && !isError) return;

                var directory = Path.Combine(Path.GetTempPath(), "RpfExplorerWpf", "logs");
                Directory.CreateDirectory(directory);
                File.AppendAllText(Path.Combine(directory, "model-converter.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + message + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }
    }
}
