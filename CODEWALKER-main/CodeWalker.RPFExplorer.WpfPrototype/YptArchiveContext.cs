using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal static partial class YptArchiveContext
    {
        private const string CommonEffects = @"common\data\effects";

        private static readonly HashSet<string> EffectTables = new(StringComparer.OrdinalIgnoreCase)
        {
            "bloodfx.dat", "entityfx.dat", "explosionfx.dat", "scriptfx.dat", "weaponfx.dat", "wheelfx.dat"
        };

        public static async Task<string> ReadAsync(string archivePath, string entryPath,
            IEnumerable<string> effectNames, IEnumerable<string> textureNames, CancellationToken token)
        {
            if (!File.Exists(archivePath)) throw new FileNotFoundException("Открытый архив не найден.", archivePath);
            var effects = new HashSet<string>(effectNames, StringComparer.OrdinalIgnoreCase);
            var textures = new HashSet<string>(textureNames, StringComparer.OrdinalIgnoreCase);
            var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { CommonEffects };
            var entryFolder = Path.GetDirectoryName(entryPath?.Replace('/', '\\'));
            if (!string.IsNullOrEmpty(entryFolder)) folders.Add(entryFolder);

            var report = new StringBuilder().AppendLine(archivePath).AppendLine(entryPath).AppendLine();
            var matches = 0;
            using var backend = new RpfCliBackend();
            var temporary = Directory.CreateTempSubdirectory("rpf-ypt-context-");
            try
            {
                var inspected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var folder in folders)
                {
                    RpfNode contents;
                    try
                    {
                        contents = await backend.BrowseAsync(archivePath, folder, null, token).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException ex)
                    {
                        AppLog.Write($"YPT context: could not read {archivePath} \\ {folder}: {ex.Message}");
                        continue;
                    }

                    foreach (var file in contents.Files)
                    {
                        token.ThrowIfCancellationRequested();
                        var isClipTable = string.Equals(file.Name, "ptxclipregions.dat", StringComparison.OrdinalIgnoreCase);
                        if (!(isClipTable || EffectTables.Contains(file.Name)) || !inspected.Add(file.Path)) continue;
                        var extracted = await backend.ExtractForPreviewAsync(archivePath, file.Path, temporary.FullName, token)
                            .ConfigureAwait(false);
                        var text = await File.ReadAllTextAsync(extracted, token).ConfigureAwait(false);
                        var references = FindReferences(text, isClipTable ? textures : effects);
                        if (references.Count == 0) continue;

                        matches++;
                        report.AppendLine(file.Path);
                        report.AppendLine(isClipTable ? "Области UV текстур" : "Ссылки на эффекты");
                        report.Append("  ").AppendLine(string.Join(", ", references));
                        if (file.Name.Equals("bloodfx.dat", StringComparison.OrdinalIgnoreCase))
                            AppendBloodContext(report, text, references);
                        report.AppendLine();
                    }
                }
            }
            finally
            {
                try { temporary.Delete(recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    AppLog.Write("YPT temporary files cleanup FAILED: " + ex.Message);
                }
            }

            if (matches == 0) report.AppendLine("В этом архиве не найдены DAT со ссылками на эффекты или текстуры из YPT.");
            return report.ToString().TrimEnd();
        }

        private static void AppendBloodContext(StringBuilder report, string text, IEnumerable<string> references)
        {
            if (!text.Contains("BLOODFX_ENTRY_INFO_START", StringComparison.OrdinalIgnoreCase)) return;

            var names = new HashSet<string>(references, StringComparer.OrdinalIgnoreCase);
            var zones = new List<(string Name, int[] Ids)>();
            var effectIds = new HashSet<int>();
            var entryOrExit = false;
            var bodyTable = false;
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Split('#', 2)[0].Trim();
                if (line.StartsWith("BLOODFX_", StringComparison.OrdinalIgnoreCase))
                {
                    var start = line.EndsWith("_START", StringComparison.OrdinalIgnoreCase);
                    bodyTable = start && line.StartsWith("BLOODFX_TABLE_", StringComparison.OrdinalIgnoreCase);
                    entryOrExit = start && (line.StartsWith("BLOODFX_ENTRY_", StringComparison.OrdinalIgnoreCase) ||
                        line.StartsWith("BLOODFX_EXIT_", StringComparison.OrdinalIgnoreCase));
                    continue;
                }

                if (line.Length == 0) continue;
                var fields = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (entryOrExit && int.TryParse(fields[0], out var effectId) && fields.Skip(1).Any(names.Contains))
                    effectIds.Add(effectId);
                if (bodyTable && fields.Length > 1)
                    zones.Add((fields[0], fields.Skip(1).Select(value => int.TryParse(value, out var id) ? id : 0).ToArray()));
            }

            var matchedZones = zones.Where(zone => zone.Ids.Any(effectIds.Contains))
                .Select(zone => zone.Name).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(zone => zone).ToList();
            if (matchedZones.Count > 0)
                report.Append("  Зоны попадания в GTA V: ").AppendLine(string.Join(", ", matchedZones));
            report.AppendLine("  Точка и направление запуска зависят от попадания в игре. Здесь эффект запускается в сцене предпросмотра.");
        }

        private static List<string> FindReferences(string text, HashSet<string> names)
        {
            var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in text.Split('\n'))
            {
                foreach (Match token in NameToken().Matches(line.Split('#', 2)[0]))
                {
                    if (names.Contains(token.Value)) matches.Add(token.Value);
                }
            }
            return matches.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        [GeneratedRegex(@"[a-zA-Z0-9_]+")]
        private static partial Regex NameToken();
    }
}
