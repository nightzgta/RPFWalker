using CodeWalker.GameFiles;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace CodeWalker.Tools
{
    public sealed class DlcRpfMergeEngine
    {
        public const string MergeTargetArchiveName = "nightzmodz.rpf";

        private static readonly Regex DrawableNameRegex = new Regex(
            @"^(?<component>.+?)_(?<index>\d{3})(?:_(?<variant>[a-z0-9]+))?\.ydd$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex DiffTextureNameRegex = new Regex(
            @"^(?<component>.+?)_diff_(?<index>\d{3})_(?<texture>[a-z0-9]+)(?:_.+)?\.ytd$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public DlcMergeAnalysis AnalyzeArchives(string sourcePath, string targetPath, IProgress<string> progress)
        {
            progress = progress ?? new NullProgress();
            var watch = Stopwatch.StartNew();
            progress.Report("=== DLC RPF MERGE ANALYZE START ===");
            progress.Report("Source: " + sourcePath);
            progress.Report("Target: " + targetPath);

            var sourceRoot = LoadRpf(sourcePath, "SOURCE", progress);
            var targetRoot = LoadRpf(targetPath, "TARGET", progress);

            progress.Report("SOURCE root encryption: " + sourceRoot.Encryption + ", children: " + (sourceRoot.Children?.Count ?? 0));
            progress.Report("TARGET root encryption: " + targetRoot.Encryption + ", children: " + (targetRoot.Children?.Count ?? 0));
            progress.Report("Encryption check is informational only. OPEN/NG will not block analyze or transfer.");

            var targetMergeArchive = RequireTargetMergeArchive(targetRoot, progress);
            var targetMergeArchiveRelativePath = GetArchiveRelativePath(targetRoot, targetMergeArchive);
            progress.Report("TARGET merge archive: " + FormatArchivePath(targetMergeArchiveRelativePath) + " | encryption=" + targetMergeArchive.Encryption);

            var groups = CollectClothingGroups(sourceRoot, targetRoot, targetMergeArchiveRelativePath, progress);
            watch.Stop();
            progress.Report("Analyze elapsed ms: " + watch.ElapsedMilliseconds);

            return new DlcMergeAnalysis
            {
                SourcePath = sourcePath,
                TargetPath = targetPath,
                SourceRoot = sourceRoot,
                TargetRoot = targetRoot,
                TargetMergeArchiveRelativePath = targetMergeArchiveRelativePath,
                Groups = groups
            };
        }

        public DlcMergeTransferResult TransferGroups(DlcMergeAnalysis analysis, List<DlcMergeClothingGroup> groups, IProgress<string> progress)
        {
            progress = progress ?? new NullProgress();
            if (analysis == null) throw new InvalidOperationException("\u0421\u043D\u0430\u0447\u0430\u043B\u0430 \u0432\u044B\u043F\u043E\u043B\u043D\u0438 \u0430\u043D\u0430\u043B\u0438\u0437.");
            if (!File.Exists(analysis.TargetPath)) throw new FileNotFoundException("\u0426\u0435\u043B\u0435\u0432\u043E\u0439 dlc.rpf \u043D\u0435 \u043D\u0430\u0439\u0434\u0435\u043D.", analysis.TargetPath);

            var watch = Stopwatch.StartNew();
            progress.Report("=== DLC RPF MERGE TRANSFER START ===");
            progress.Report("Selected groups: " + groups.Count);
            progress.Report("No backup mode: existing files will be overwritten in-place.");
            progress.Report("Target root encryption: " + analysis.TargetRoot.Encryption + " (not blocking).");
            EnsureNgCryptoReady(progress);

            var result = new DlcMergeTransferResult();
            progress.Report("TARGET: refreshing scan before transfer...");
            analysis.TargetRoot = LoadRpf(analysis.TargetPath, "TARGET-TRANSFER", progress);
            progress.Report("TARGET: fresh scan ready. encryption=" + analysis.TargetRoot.Encryption + ", children=" + (analysis.TargetRoot.Children?.Count ?? 0));
            var targetMergeArchive = RequireTargetMergeArchive(analysis.TargetRoot, progress);
            analysis.TargetMergeArchiveRelativePath = GetArchiveRelativePath(analysis.TargetRoot, targetMergeArchive);
            progress.Report("TARGET merge archive for transfer: " + FormatArchivePath(analysis.TargetMergeArchiveRelativePath));

            try
            {
                foreach (var group in groups)
                {
                    progress.Report("--- GROUP START: " + group.DisplayName + " ---");
                    progress.Report("Source archive: " + FormatArchivePath(group.SourceArchiveRelativePath));
                    progress.Report("Target archive: " + FormatArchivePath(analysis.TargetMergeArchiveRelativePath));
                    progress.Report("Source folder: " + FormatFolderPath(group.SourceFolderRelativePath));

                    var targetArchive = targetMergeArchive;
                    var targetDirectory = EnsureDirectory(targetArchive.Root, group.SourceFolderRelativePath, progress);
                    progress.Report("Target archive ready: " + targetArchive.Path + " | folder=" + targetDirectory.Path);

                    var groupFileIndex = 0;
                    foreach (var file in group.Files)
                    {
                        groupFileIndex++;
                        var data = ExtractFileForCreate(file, progress);
                        var existing = FindFile(targetDirectory, file.Name);
                        progress.Report((existing == null ? "CREATE" : "OVERWRITE") + " [" + groupFileIndex + "/" + group.Files.Count + "]: " + targetDirectory.Path + "\\" + file.Name + " | bytesForImport=" + data.Length);
                        RpfFile.CreateFile(targetDirectory, file.Name, data, true);
                        result.TransferredFiles++;
                        progress.Report("WRITE OK [" + groupFileIndex + "/" + group.Files.Count + "]: " + file.Name);
                    }

                    result.TransferredGroups++;
                    targetMergeArchive = VerifyTransferReadableAfterGroup(analysis, targetMergeArchive, group, progress);
                    progress.Report("--- GROUP DONE: " + group.DisplayName + " ---");
                }
            }
            catch (Exception transferEx)
            {
                // This runs in-place with no backup, so by the time anything throws the target dlc.rpf has
                // already been modified. Repair it before rethrowing so the target archive is not left broken.
                progress.Report("TRANSFER FAILED: " + transferEx.Message);
                progress.Report("POST FIX: running repair anyway so the partially modified target is not left broken...");
                try
                {
                    VerifyAndRepairTransferredArchive(analysis, targetMergeArchive, progress);
                    progress.Report("POST FIX: repair after failure completed.");
                }
                catch (Exception repairEx)
                {
                    progress.Report("POST FIX: repair after failure ALSO failed: " + repairEx.Message);
                }
                throw;
            }

            VerifyAndRepairTransferredArchive(analysis, targetMergeArchive, progress);

            watch.Stop();
            progress.Report("Transfer elapsed ms: " + watch.ElapsedMilliseconds);
            return result;
        }

        private RpfFile LoadRpf(string path, string role, IProgress<string> progress, bool allowAutoFix = true)
        {
            progress.Report(role + ": opening " + path);

            var rpf = ScanRpfOnce(path, role, progress);
            if (rpf.Root == null || rpf.LastException != null)
            {
                var message = rpf.LastException?.Message ?? rpf.LastError ?? "\u041D\u0435 \u0443\u0434\u0430\u043B\u043E\u0441\u044C \u043F\u0440\u043E\u0447\u0438\u0442\u0430\u0442\u044C RPF.";
                if (allowAutoFix && TryAutoFixArchiveBeforeAnalyze(path, role, message, progress))
                {
                    progress.Report(role + ": reopening after AUTO FIX...");
                    rpf = ScanRpfOnce(path, role + "-AFTER-FIX", progress);
                    if (rpf.Root == null || rpf.LastException != null)
                    {
                        var afterFixMessage = rpf.LastException?.Message ?? rpf.LastError ?? "unknown RPF scan error after ArchiveFix";
                        progress.Report(role + ": scan still failed after AUTO FIX: " + afterFixMessage);
                        throw new InvalidOperationException(role + ": scan failed after ArchiveFix: " + afterFixMessage);
                    }
                }
                else
                {
                    throw new InvalidOperationException(role + ": scan failed: " + message);
                }
            }

            var archives = new List<RpfFile>();
            CollectArchives(rpf, archives, progress);
            progress.Report(role + ": scan ok. archives=" + archives.Count + ", files=" + rpf.GrandTotalFileCount + ", folders=" + rpf.GrandTotalFolderCount);
            return rpf;
        }

        private static RpfFile ScanRpfOnce(string path, string role, IProgress<string> progress)
        {
            var rpf = new RpfFile(path, Path.GetFileName(path));
            rpf.ScanStructure(
                text => progress.Report(role + ": " + text),
                text => progress.Report(role + " SCAN ERROR: " + text));
            return rpf;
        }

        private bool TryAutoFixArchiveBeforeAnalyze(string archivePath, string role, string scanError, IProgress<string> progress)
        {
            if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            {
                progress.Report(role + ": AUTO FIX skipped, archive file not found: " + archivePath);
                return false;
            }

            progress.Report(role + ": AUTO FIX BEFORE ANALYZE triggered. Scan error: " + scanError);
            progress.Report(role + ": ArchiveFix will repair this archive in-place: " + archivePath);

            try
            {
                var archiveFixPath = ResolveArchiveFixExecutablePath();
                if (!File.Exists(archiveFixPath))
                {
                    progress.Report(role + ": AUTO FIX skipped, ArchiveFix not found. Run build.bat Full/--full or check PortableAssets.");
                }
                else if (!EnsureArchiveFixCryptoKeys(archiveFixPath, progress))
                {
                    progress.Report(role + ": AUTO FIX skipped, ArchiveFix cryptokeys are missing.");
                }
                else
                {
                    RunArchiveFixProcess(archiveFixPath, archivePath, progress);
                    progress.Report(role + ": AUTO FIX BEFORE ANALYZE finished. Retrying scan.");
                    return true;
                }
            }
            catch (Exception ex)
            {
                progress.Report(role + ": AUTO FIX BEFORE ANALYZE failed: " + ex);
            }

            return TryOnyxUnlockBeforeAnalyze(archivePath, role, progress);
        }

        private bool TryOnyxUnlockBeforeAnalyze(string archivePath, string role, IProgress<string> progress)
        {
            progress.Report(role + ": ONYX FALLBACK BEFORE ANALYZE triggered.");

            if (!OnyxRpfUtilityBridge.IsAvailable(out var unavailableReason))
            {
                progress.Report(role + ": ONYX fallback skipped: " + unavailableReason);
                return false;
            }

            OnyxProtectionAnalysisResult analysis = null;
            try
            {
                analysis = OnyxRpfUtilityBridge.Analyze(archivePath);
                progress.Report(role + ": ONYX analyze: protected=" + analysis.IsProtected + ", type=" + (analysis.ProtectionTypeName ?? analysis.ProtectionType ?? "(unknown)"));
                foreach (var line in analysis.LogMessages.Take(12))
                {
                    progress.Report(role + ": ONYX analyze log: " + line);
                }
            }
            catch (Exception ex)
            {
                progress.Report(role + ": ONYX analyze failed, force steps will be tried: " + ex.Message);
            }

            var steps = BuildOnyxUnlockSteps(analysis, archivePath);
            var errors = new List<string>();
            foreach (var step in steps)
            {
                try
                {
                    progress.Report(role + ": ONYX step start: " + step.Name);
                    step.Action();
                    progress.Report(role + ": ONYX step success: " + step.Name);

                    string verifyError;
                    if (TryVerifyArchiveReadable(archivePath, role + "-ONYX-VERIFY-" + step.Name, progress, out verifyError))
                    {
                        progress.Report(role + ": ONYX fallback fixed archive. Read check passed after " + step.Name + ".");
                        return true;
                    }

                    progress.Report(role + ": ONYX read check still failed after " + step.Name + ": " + verifyError);
                    errors.Add(step.Name + " verify: " + verifyError);
                }
                catch (Exception ex)
                {
                    progress.Report(role + ": ONYX step failed: " + step.Name + " | " + ex);
                    errors.Add(step.Name + ": " + ex.Message);
                }
            }

            progress.Report(role + ": ONYX fallback failed. " + (errors.Count == 0 ? "No ONYX step succeeded." : string.Join(" | ", errors)));
            return false;
        }

        private static List<OnyxUnlockStep> BuildOnyxUnlockSteps(OnyxProtectionAnalysisResult analysis, string archivePath)
        {
            var steps = new List<OnyxUnlockStep>();
            Action<string, Action> add = (name, action) =>
            {
                if (steps.Any(step => string.Equals(step.Name, name, StringComparison.OrdinalIgnoreCase))) return;
                steps.Add(new OnyxUnlockStep(name, action));
            };

            if (IsOnyxProtectionType(analysis, "InvalidCharacters"))
            {
                add("Force NG", () => OnyxRpfUtilityBridge.ForceUnlockNg(archivePath));
                add("Unlock", () => OnyxRpfUtilityBridge.Unlock(archivePath));
                add("Force MIRZ", () => OnyxRpfUtilityBridge.ForceUnlockMirz(archivePath));
            }
            else if (IsOnyxProtectionType(analysis, "LockByMirz"))
            {
                add("Force MIRZ", () => OnyxRpfUtilityBridge.ForceUnlockMirz(archivePath));
            }
            else
            {
                add("Unlock", () => OnyxRpfUtilityBridge.Unlock(archivePath));
                add("Force NG", () => OnyxRpfUtilityBridge.ForceUnlockNg(archivePath));
                add("Force MIRZ", () => OnyxRpfUtilityBridge.ForceUnlockMirz(archivePath));
            }

            return steps;
        }

        private static bool IsOnyxProtectionType(OnyxProtectionAnalysisResult result, string type)
        {
            return string.Equals(result?.ProtectionType, type, StringComparison.OrdinalIgnoreCase);
        }

        private List<DlcMergeClothingGroup> CollectClothingGroups(RpfFile sourceRoot, RpfFile targetRoot, string targetMergeArchiveRelativePath, IProgress<string> progress)
        {
            var archives = new List<RpfFile>();
            CollectArchives(sourceRoot, archives, progress);
            progress.Report("SOURCE: clothing scan archives=" + archives.Count);

            var stats = new DlcClothingScanStats();
            var groups = new List<DlcMergeClothingGroup>();
            foreach (var archive in archives)
            {
                stats.ArchivesScanned++;
                if (archive.Root == null || archive.LastException != null)
                {
                    progress.Report("SOURCE: skip archive with scan error: " + archive.Path);
                    continue;
                }

                if (!ShouldAnalyzeArchiveForClothing(sourceRoot, archive))
                {
                    progress.Report("SOURCE: skip non-level archive: " + FormatArchivePath(GetArchiveRelativePath(sourceRoot, archive)));
                    continue;
                }

                ScanDirectoryForClothing(sourceRoot, targetRoot, targetMergeArchiveRelativePath, archive, archive.Root, groups, progress, stats);
            }

            progress.Report("SOURCE scan summary: archives=" + stats.ArchivesScanned
                + ", folders=" + stats.FoldersScanned
                + ", files=" + stats.FilesScanned
                + ", ydd=" + stats.YddFiles
                + ", ytd=" + stats.YtdFiles
                + ", matchedYdd=" + stats.DrawableMatches
                + ", matchedDiffYtd=" + stats.DiffTextureMatches
                + ", unmatchedYdd=" + stats.UnmatchedYdd
                + ", unmatchedYtd=" + stats.UnmatchedYtd);

            groups.Sort((a, b) =>
            {
                var c = string.Compare(a.SourceArchiveRelativePath, b.SourceArchiveRelativePath, StringComparison.InvariantCultureIgnoreCase);
                if (c != 0) return c;
                c = string.Compare(a.SourceFolderRelativePath, b.SourceFolderRelativePath, StringComparison.InvariantCultureIgnoreCase);
                if (c != 0) return c;
                c = string.Compare(a.Component, b.Component, StringComparison.InvariantCultureIgnoreCase);
                if (c != 0) return c;
                return string.Compare(a.Index, b.Index, StringComparison.InvariantCultureIgnoreCase);
            });

            ReportTransferOptions(groups, progress);
            return groups;
        }

        private bool ShouldAnalyzeArchiveForClothing(RpfFile sourceRoot, RpfFile archive)
        {
            if (archive == null) return false;

            var relativeArchivePath = NormalizeRpfPath(GetArchiveRelativePath(sourceRoot, archive));
            if (string.IsNullOrWhiteSpace(relativeArchivePath)) return true;

            var normalized = "\\" + relativeArchivePath.Trim('\\').ToLowerInvariant() + "\\";
            if (normalized.Contains("\\models\\")) return false;
            return normalized.Contains("\\levels\\");
        }

        private void ScanDirectoryForClothing(RpfFile sourceRoot, RpfFile targetRoot, string targetMergeArchiveRelativePath, RpfFile archive, RpfDirectoryEntry directory, List<DlcMergeClothingGroup> groups, IProgress<string> progress, DlcClothingScanStats stats)
        {
            stats.FoldersScanned++;
            if (directory?.Files != null && directory.Files.Count > 0)
            {
                AnalyzeClothingFolder(sourceRoot, targetRoot, targetMergeArchiveRelativePath, archive, directory, groups, progress, stats);
            }

            if (directory?.Directories == null) return;
            foreach (var child in directory.Directories)
            {
                ScanDirectoryForClothing(sourceRoot, targetRoot, targetMergeArchiveRelativePath, archive, child, groups, progress, stats);
            }
        }

        private void AnalyzeClothingFolder(RpfFile sourceRoot, RpfFile targetRoot, string targetMergeArchiveRelativePath, RpfFile archive, RpfDirectoryEntry directory, List<DlcMergeClothingGroup> groups, IProgress<string> progress, DlcClothingScanStats stats)
        {
            var drawables = new Dictionary<string, List<RpfFileEntry>>(StringComparer.InvariantCultureIgnoreCase);
            var textures = new Dictionary<string, List<RpfFileEntry>>(StringComparer.InvariantCultureIgnoreCase);
            var metadata = new Dictionary<string, Tuple<string, string>>(StringComparer.InvariantCultureIgnoreCase);
            var yddNames = new List<string>();
            var ytdNames = new List<string>();
            var unmatchedYddNames = new List<string>();
            var unmatchedYtdNames = new List<string>();

            foreach (var file in directory.Files)
            {
                stats.FilesScanned++;
                var name = file.Name ?? string.Empty;
                var drawableMatch = DrawableNameRegex.Match(name);
                if (drawableMatch.Success)
                {
                    stats.YddFiles++;
                    stats.DrawableMatches++;
                    yddNames.Add(name);
                    var component = drawableMatch.Groups["component"].Value;
                    var index = drawableMatch.Groups["index"].Value;
                    var key = MakeGroupKey(component, index);
                    AddFile(drawables, key, file);
                    metadata[key] = Tuple.Create(component, index);
                    continue;
                }
                else if (name.EndsWith(".ydd", StringComparison.OrdinalIgnoreCase))
                {
                    stats.YddFiles++;
                    stats.UnmatchedYdd++;
                    yddNames.Add(name);
                    unmatchedYddNames.Add(name);
                }

                var textureMatch = DiffTextureNameRegex.Match(name);
                if (textureMatch.Success)
                {
                    stats.YtdFiles++;
                    stats.DiffTextureMatches++;
                    ytdNames.Add(name);
                    var component = textureMatch.Groups["component"].Value;
                    var index = textureMatch.Groups["index"].Value;
                    var key = MakeGroupKey(component, index);
                    AddFile(textures, key, file);
                    if (!metadata.ContainsKey(key))
                    {
                        metadata[key] = Tuple.Create(component, index);
                    }
                }
                else if (name.EndsWith(".ytd", StringComparison.OrdinalIgnoreCase))
                {
                    stats.YtdFiles++;
                    stats.UnmatchedYtd++;
                    ytdNames.Add(name);
                    unmatchedYtdNames.Add(name);
                }
            }

            var folderRelativePath = GetDirectoryRelativePath(archive, directory);
            var archiveRelativePath = GetArchiveRelativePath(sourceRoot, archive);
            if (yddNames.Count > 0 || ytdNames.Count > 0)
            {
                progress.Report("SOURCE asset folder: archive=\"" + FormatArchivePath(archiveRelativePath) + "\" folder=\"" + FormatFolderPath(folderRelativePath) + "\" ydd=" + yddNames.Count + " ytd=" + ytdNames.Count + " matchedYddKeys=" + drawables.Count + " matchedYtdKeys=" + textures.Count);
                if (unmatchedYddNames.Count > 0)
                {
                    progress.Report("WARN: unmatched .ydd names: " + string.Join(", ", LimitNames(unmatchedYddNames, 12)));
                }
                if (unmatchedYtdNames.Count > 0)
                {
                    progress.Report("WARN: unmatched .ytd names: " + string.Join(", ", LimitNames(unmatchedYtdNames, 12)));
                }
            }

            if (drawables.Count == 0 && textures.Count == 0) return;

            progress.Report("SOURCE folder candidates: archive=\"" + FormatArchivePath(archiveRelativePath) + "\" folder=\"" + FormatFolderPath(folderRelativePath) + "\" yddKeys=" + drawables.Count + " ytdKeys=" + textures.Count);

            foreach (var pair in drawables)
            {
                var key = pair.Key;
                List<RpfFileEntry> textureFiles;
                textures.TryGetValue(key, out textureFiles);
                Tuple<string, string> meta;
                metadata.TryGetValue(key, out meta);

                var group = new DlcMergeClothingGroup
                {
                    Key = key,
                    Component = meta?.Item1 ?? key,
                    Index = meta?.Item2 ?? string.Empty,
                    SourceArchive = archive,
                    SourceFolder = directory,
                    SourceArchiveRelativePath = archiveRelativePath,
                    TargetArchiveRelativePath = targetMergeArchiveRelativePath,
                    SourceFolderRelativePath = folderRelativePath,
                    Drawables = pair.Value.OrderBy(f => f.Name, StringComparer.InvariantCultureIgnoreCase).ToList(),
                    Textures = (textureFiles ?? new List<RpfFileEntry>()).OrderBy(f => f.Name, StringComparer.InvariantCultureIgnoreCase).ToList()
                };
                group.Files.AddRange(group.Drawables);
                group.Files.AddRange(group.Textures);
                AssignPreviewFiles(group);
                group.DisplayName = BuildTransferSummary(group);
                group.TransferSummary = group.DisplayName;
                group.TargetStatus = BuildTargetStatus(targetRoot, group);

                if (group.Textures.Count == 0)
                {
                    progress.Report("WARN: group without diff textures: " + group.DisplayName + " at " + group.SourceFolderRelativePath);
                }

                progress.Report("GROUP: " + group.TransferSummary + " | files=" + group.Files.Count + " | target=" + group.TargetStatus);
                groups.Add(group);
            }

            foreach (var textureOnly in textures.Keys.Where(k => !drawables.ContainsKey(k)).OrderBy(k => k))
            {
                Tuple<string, string> meta;
                metadata.TryGetValue(textureOnly, out meta);
                var label = (meta?.Item1 ?? textureOnly) + " " + (meta?.Item2 ?? string.Empty);
                progress.Report("WARN: textures without matching ydd skipped: " + label + " | folder=" + FormatFolderPath(folderRelativePath) + " | count=" + textures[textureOnly].Count);
            }
        }

        private void VerifyAndRepairTransferredArchive(DlcMergeAnalysis analysis, RpfFile targetMergeArchive, IProgress<string> progress)
        {
            string verifyError = null;
            var archiveFixPath = ResolveArchiveFixExecutablePath();

            if (!File.Exists(archiveFixPath))
            {
                throw new InvalidOperationException("Не удалось выполнить обязательный ремонт после переноса: ArchiveFix.exe не найден. Целевой dlc.rpf изменён и может быть нерабочим.");
            }

            if (!EnsureArchiveFixCryptoKeys(archiveFixPath, progress))
            {
                throw new InvalidOperationException("Не удалось выполнить обязательный ремонт после переноса: криптоключи ArchiveFix не найдены. Целевой dlc.rpf изменён и может быть нерабочим.");
            }

            progress.Report("POST FIX: step 1/2 nested archive " + FormatArchivePath(analysis.TargetMergeArchiveRelativePath));
            FixNestedTargetArchiveWithArchiveFix(targetMergeArchive, archiveFixPath, progress);

            progress.Report("POST FIX: step 2/2 root dlc.rpf " + analysis.TargetPath);
            RunArchiveFixProcess(archiveFixPath, analysis.TargetPath, progress);

            if (!TryVerifyArchiveReadable(analysis.TargetPath, "VERIFY-AFTER-FIX", progress, out verifyError))
            {
                throw new InvalidOperationException("Даже после ArchiveFix целевой dlc.rpf не открылся: " + verifyError);
            }

            progress.Report("POST FIX: target dlc.rpf reopened successfully.");
            analysis.TargetRoot = LoadRpf(analysis.TargetPath, "TARGET-REFRESH", progress);
            RequireTargetMergeArchive(analysis.TargetRoot, progress);
        }

        private void FixNestedTargetArchiveWithArchiveFix(RpfFile archive, string archiveFixPath, IProgress<string> progress)
        {
            if (archive == null)
            {
                throw new InvalidOperationException("Целевой " + MergeTargetArchiveName + " не найден в памяти после переноса.");
            }

            if (archive.ParentFileEntry == null)
            {
                progress.Report("POST FIX: target merge archive is physical, running ArchiveFix directly.");
                RunArchiveFixProcess(archiveFixPath, archive.GetPhysicalFilePath(), progress);
                return;
            }

            if (archive.ParentFileEntry.File == null)
            {
                throw new InvalidOperationException("У " + MergeTargetArchiveName + " нет parent RPF для обратной записи.");
            }

            if (archive.Parent == null)
            {
                throw new InvalidOperationException("У " + MergeTargetArchiveName + " нет parent archive для обновления offsets.");
            }

            var parentDirectory = archive.ParentFileEntry.Parent;
            if (parentDirectory == null)
            {
                throw new InvalidOperationException("У " + MergeTargetArchiveName + " нет parent folder для обратной записи.");
            }

            var tempRoot = Path.Combine(Path.GetTempPath(), "RpfExplorerDlcMergeFix", Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(tempRoot);
                var tempPath = Path.Combine(tempRoot, archive.Name);

                progress.Report("POST FIX: extracting nested archive to temp: " + tempPath);
                var sourceData = archive.ParentFileEntry.File.ExtractFile(archive.ParentFileEntry);
                if (sourceData == null || sourceData.Length == 0)
                {
                    throw new InvalidOperationException("Не удалось извлечь " + MergeTargetArchiveName + " из dlc.rpf.");
                }

                File.WriteAllBytes(tempPath, sourceData);
                progress.Report("POST FIX: temp nested bytes=" + sourceData.Length);

                RunArchiveFixProcess(archiveFixPath, tempPath, progress);

                string verifyError;
                if (!TryVerifyArchiveReadable(tempPath, "VERIFY-NESTED-AFTER-FIX", progress, out verifyError))
                {
                    throw new InvalidOperationException(MergeTargetArchiveName + " после ArchiveFix не открылся: " + verifyError);
                }

                var fixedData = File.ReadAllBytes(tempPath);
                progress.Report("POST FIX: writing fixed nested archive back into dlc.rpf | bytes=" + fixedData.Length);
                if (archive.Parent != null && archive.Parent.Children == null)
                {
                    archive.Parent.Children = new List<RpfFile>();
                }
                var newEntry = RpfFile.CreateFile(parentDirectory, archive.Name, fixedData, true);
                var binaryEntry = newEntry as RpfBinaryFileEntry;
                if (binaryEntry == null)
                {
                    throw new InvalidOperationException("После обратной записи " + MergeTargetArchiveName + " не стал RPF binary entry.");
                }

                var createdChild = archive.Parent?.FindChildArchive(binaryEntry);
                if (createdChild != null && !ReferenceEquals(createdChild, archive))
                {
                    archive.Parent?.Children?.Remove(createdChild);
                }

                archive.ParentFileEntry = binaryEntry;
                archive.FileSize = fixedData.LongLength;
                archive.StartPos = archive.Parent.StartPos + ((long)binaryEntry.FileOffset * 512);
                archive.Root = null;
                archive.AllEntries = null;
                archive.Children = null;
                archive.LastError = null;
                archive.LastException = null;
                progress.Report("POST FIX: nested " + MergeTargetArchiveName + " replaced in dlc.rpf.");
            }
            finally
            {
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
            }
        }

        private RpfFile VerifyTransferReadableAfterGroup(
            DlcMergeAnalysis analysis,
            RpfFile targetMergeArchive,
            DlcMergeClothingGroup group,
            IProgress<string> progress)
        {
            string verifyError;
            if (TryVerifyArchiveReadable(analysis.TargetPath, "VERIFY-GROUP", progress, out verifyError))
            {
                progress.Report("VERIFY-GROUP OK: " + group.DisplayName);
                return targetMergeArchive;
            }

            progress.Report("VERIFY-GROUP ERROR: dlc.rpf did not reopen after \"" + group.DisplayName + "\": " + verifyError);
            progress.Report("VERIFY-GROUP: running ArchiveFix before continuing with the remaining groups...");
            VerifyAndRepairTransferredArchive(analysis, targetMergeArchive, progress);

            var refreshedTargetArchive = RequireTargetMergeArchive(analysis.TargetRoot, progress);
            analysis.TargetMergeArchiveRelativePath = GetArchiveRelativePath(analysis.TargetRoot, refreshedTargetArchive);
            progress.Report("VERIFY-GROUP RECOVERED: " + group.DisplayName);
            return refreshedTargetArchive;
        }

        private static bool TryVerifyArchiveReadable(string archivePath, string role, IProgress<string> progress, out string error)
        {
            return OnyxRpfUtilityBridge.TryValidateArchiveReadable(
                archivePath,
                text => progress.Report(role + ": " + text),
                out error);
        }

        private string ResolveArchiveFixExecutablePath()
        {
            var root = ResolveArchiveFixRoot();
            var candidates = new[]
            {
                Path.Combine(root, "Main", "bin", "Release", "net48", "ArchiveFix.exe"),
                Path.Combine(root, "Main", "bin", "Debug", "net48", "ArchiveFix.exe"),
                Path.Combine(root, "Main", "ArchiveFix.exe"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "archive-fix-cli", "ArchiveFix.exe"),
                Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "archive-fix-cli", "ArchiveFix.exe")),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "gta-v-archive-fix-main", "Main", "bin", "Release", "net48", "ArchiveFix.exe"),
                Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", "PortableAssets", "gta-v-archive-fix-main", "Main", "bin", "Release", "net48", "ArchiveFix.exe")),
                Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", "..", "CODEWALKER-main", "PortableAssets", "gta-v-archive-fix-main", "Main", "bin", "Release", "net48", "ArchiveFix.exe"))
            };

            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate)) return candidate;
            }

            return candidates[0];
        }

        private string ResolveArchiveFixRoot()
        {
            var cursor = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (cursor != null)
            {
                var candidate = Path.Combine(cursor.FullName, "gta-v-archive-fix-main");
                if (Directory.Exists(candidate)) return candidate;
                cursor = cursor.Parent;
            }

            var portableCandidates = new[]
            {
                Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", "PortableAssets", "gta-v-archive-fix-main")),
                Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", "..", "CODEWALKER-main", "PortableAssets", "gta-v-archive-fix-main")),
                Path.Combine(Directory.GetCurrentDirectory(), "CODEWALKER-main", "PortableAssets", "gta-v-archive-fix-main")
            };

            foreach (var candidate in portableCandidates)
            {
                if (Directory.Exists(candidate)) return candidate;
            }

            return Path.Combine(Directory.GetCurrentDirectory(), "gta-v-archive-fix-main");
        }

        private bool EnsureArchiveFixCryptoKeys(string exePath, IProgress<string> progress)
        {
            var exeDirectory = Path.GetDirectoryName(exePath);
            var keysDirectory = Path.Combine(ResolveArchiveFixRoot(), "Cryptokeys");
            var requiredFiles = new[]
            {
                "gtav_aes_key.dat",
                "gtav_ng_key.dat",
                "gtav_ng_decrypt_tables.dat",
                "gtav_ng_encrypt_tables.dat",
                "gtav_ng_encrypt_luts.dat",
                "gtav_hash_lut.dat"
            };

            if (string.IsNullOrEmpty(exeDirectory)) return false;

            if (requiredFiles.All(file => File.Exists(Path.Combine(exeDirectory, file))))
            {
                progress.Report("AUTO FIX: ArchiveFix keys already prepared.");
                return true;
            }

            if (!Directory.Exists(keysDirectory))
            {
                progress.Report("AUTO FIX: Cryptokeys folder not found: " + keysDirectory);
                return false;
            }

            try
            {
                foreach (var file in requiredFiles)
                {
                    var source = Path.Combine(keysDirectory, file);
                    var target = Path.Combine(exeDirectory, file);
                    if (!File.Exists(source))
                    {
                        progress.Report("AUTO FIX: missing key file " + source);
                        return false;
                    }

                    File.Copy(source, target, true);
                    progress.Report("AUTO FIX: prepared key " + file);
                }

                return true;
            }
            catch (Exception ex)
            {
                progress.Report("AUTO FIX: failed preparing keys: " + ex.Message);
                return false;
            }
        }

        private static void RunArchiveFixProcess(string exePath, string archivePath, IProgress<string> progress)
        {
            var output = new StringBuilder();
            var error = new StringBuilder();
            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = QuoteProcessArgument("--cw-cli") + " " + QuoteProcessArgument("fix") + " " + QuoteProcessArgument(archivePath),
                WorkingDirectory = Path.GetDirectoryName(exePath),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.Unicode,
                StandardErrorEncoding = Encoding.Unicode
            };

            using (var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true })
            {
                process.OutputDataReceived += (s, args) =>
                {
                    if (string.IsNullOrEmpty(args.Data)) return;
                    lock (output) output.AppendLine(args.Data);
                    progress.Report("AUTO FIX OUT: " + args.Data);
                };
                process.ErrorDataReceived += (s, args) =>
                {
                    if (string.IsNullOrEmpty(args.Data)) return;
                    lock (error) error.AppendLine(args.Data);
                    progress.Report("AUTO FIX ERR: " + args.Data);
                };

                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                const int timeoutMs = 120000;
                if (!process.WaitForExit(timeoutMs))
                {
                    try { process.Kill(); } catch { }
                    throw new TimeoutException("ArchiveFix timed out after " + (timeoutMs / 1000) + " seconds.");
                }

                process.WaitForExit();
                var exitCode = process.ExitCode;
                string outputText;
                string errorText;
                lock (output) outputText = output.ToString();
                lock (error) errorText = error.ToString();

                var failedByOutput = outputText.IndexOf("Not all cryptokeys are present", StringComparison.OrdinalIgnoreCase) >= 0
                    || outputText.IndexOf("Failed performing tasks", StringComparison.OrdinalIgnoreCase) >= 0
                    || outputText.IndexOf("Error loading crypto keys", StringComparison.OrdinalIgnoreCase) >= 0
                    || errorText.Length > 0;

                if (exitCode != 0 || failedByOutput)
                {
                    var details = FirstNonEmptyLine(errorText) ?? FirstNonEmptyLine(outputText);
                    throw new InvalidOperationException("ArchiveFix failed with exit " + exitCode + (details == null ? "." : ": " + details));
                }
            }
        }

        private static string QuoteProcessArgument(string value)
        {
            if (string.IsNullOrEmpty(value)) return "\"\"";
            if (value.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return value;
            return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }

        private static string FirstNonEmptyLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            using (var reader = new StringReader(text))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (!string.IsNullOrWhiteSpace(line)) return line.Trim();
                }
            }
            return null;
        }

        private static byte[] ExtractFileForCreate(RpfFileEntry file, IProgress<string> progress)
        {
            if (file?.File == null)
            {
                throw new InvalidOperationException("\u0424\u0430\u0439\u043B \u0431\u0435\u0437 RPF-\u0441\u0441\u044B\u043B\u043A\u0438: " + (file?.Name ?? "(null)"));
            }

            progress.Report("EXTRACT: " + file.Path + " | type=" + file.GetType().Name + " | packedSize=" + file.GetFileSize());
            var data = file.File.ExtractFile(file);
            if (data == null)
            {
                var error = file.File.LastError ?? "ExtractFile \u0432\u0435\u0440\u043D\u0443\u043B null.";
                throw new InvalidOperationException("\u041D\u0435 \u0443\u0434\u0430\u043B\u043E\u0441\u044C \u0438\u0437\u0432\u043B\u0435\u0447\u044C " + file.Path + ": " + error);
            }

            var resource = file as RpfResourceFileEntry;
            if (resource != null)
            {
                progress.Report("RESOURCE PACK: " + file.Name + " | rawBytes=" + data.Length + " | version=" + resource.Version + " | sys=0x" + ((uint)resource.SystemFlags).ToString("X8") + " | gfx=0x" + ((uint)resource.GraphicsFlags).ToString("X8"));
                data = ResourceBuilder.Compress(data);
                data = ResourceBuilder.AddResourceHeader(resource, data);
            }

            return data;
        }

        private static void EnsureNgCryptoReady(IProgress<string> progress)
        {
            if (GTA5Keys.PC_NG_ENCRYPT_TABLES != null && GTA5Keys.PC_NG_ENCRYPT_LUTs != null)
            {
                progress.Report("NG crypto: encrypt tables already loaded.");
                return;
            }

            foreach (var directory in GetNgCryptoCandidateDirectories())
            {
                var tablesPath = Path.Combine(directory, "gtav_ng_encrypt_tables.dat");
                var lutsPath = Path.Combine(directory, "gtav_ng_encrypt_luts.dat");
                progress.Report("NG crypto: checking " + directory);
                if (!File.Exists(tablesPath) || !File.Exists(lutsPath)) continue;

                try
                {
                    GTA5Keys.PC_NG_ENCRYPT_TABLES = CryptoIO.ReadNgTables(tablesPath);
                    GTA5Keys.PC_NG_ENCRYPT_LUTs = CryptoIO.ReadNgLuts(lutsPath);
                    progress.Report("NG crypto: loaded encrypt tables from " + directory);
                    return;
                }
                catch (Exception ex)
                {
                    progress.Report("WARN: NG crypto load failed from " + directory + ": " + ex.Message);
                    GTA5Keys.PC_NG_ENCRYPT_TABLES = null;
                    GTA5Keys.PC_NG_ENCRYPT_LUTs = null;
                }
            }

            throw new InvalidOperationException("NG encrypt tables not loaded. Missing gtav_ng_encrypt_tables.dat and gtav_ng_encrypt_luts.dat near RPF Explorer / ArchiveFix / ONYX.");
        }

        private static IEnumerable<string> GetNgCryptoCandidateDirectories()
        {
            var yielded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dirs = new List<string>();
            Action<string> addDir = path =>
            {
                if (string.IsNullOrWhiteSpace(path)) return;
                try
                {
                    var full = Path.GetFullPath(path);
                    if (yielded.Add(full)) dirs.Add(full);
                }
                catch { }
            };

            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            addDir(baseDir);
            addDir(Path.Combine(baseDir, "gta-v-archive-fix-main", "Cryptokeys"));
            addDir(Path.Combine(baseDir, "gta-v-archive-fix-main", "Main", "bin", "Release", "net48"));
            addDir(Path.Combine(baseDir, "gta-v-archive-fix-main", "Main", "bin", "Debug", "net48"));
            addDir(Path.Combine(baseDir, "archive-fix-cli"));
            addDir(Path.Combine(baseDir, "onyx-rpf-utility", "keys"));
            addDir(Path.Combine(baseDir, "onyx-rpf-utility", "lock1337"));

            var current = new DirectoryInfo(baseDir);
            for (var i = 0; i < 8 && current != null; i++, current = current.Parent)
            {
                addDir(Path.Combine(current.FullName, "archive-fix-cli"));
                addDir(Path.Combine(current.FullName, "PortableAssets", "gta-v-archive-fix-main", "Cryptokeys"));
                addDir(Path.Combine(current.FullName, "PortableAssets", "gta-v-archive-fix-main", "Main", "bin", "Release", "net48"));
                addDir(Path.Combine(current.FullName, "PortableAssets", "onyx-rpf-utility", "keys"));
                addDir(Path.Combine(current.FullName, "PortableAssets", "onyx-rpf-utility", "lock1337"));
                addDir(Path.Combine(current.FullName, "gta-v-archive-fix-main", "Cryptokeys"));
                addDir(Path.Combine(current.FullName, "gta-v-archive-fix-main", "Main", "bin", "Release", "net48"));
                addDir(Path.Combine(current.FullName, "onyx-rpf-utility", "keys"));
                addDir(Path.Combine(current.FullName, "onyx-rpf-utility", "lock1337"));
            }

            return dirs.Where(Directory.Exists);
        }

        private RpfFile RequireTargetMergeArchive(RpfFile targetRoot, IProgress<string> progress)
        {
            var archive = FindTargetMergeArchive(targetRoot);
            if (archive != null) return archive;

            var message = "В целевом dlc.rpf не найден " + MergeTargetArchiveName + ". Выбери dlc.rpf, внутри которого уже есть " + MergeTargetArchiveName + ", подходящий для совмещения.";
            progress.Report("TARGET ERROR: " + message);
            throw new InvalidOperationException(message);
        }

        private RpfFile FindTargetMergeArchive(RpfFile targetRoot)
        {
            var archives = new List<RpfFile>();
            CollectArchives(targetRoot, archives, null);

            return archives
                .Where(archive => archive != null
                    && string.Equals(archive.Name, MergeTargetArchiveName, StringComparison.InvariantCultureIgnoreCase)
                    && archive.Root != null
                    && archive.LastException == null)
                .OrderByDescending(IsPreferredTargetMergeArchivePath)
                .ThenBy(archive => NormalizeRpfPath(GetArchiveRelativePath(targetRoot, archive)).Length)
                .FirstOrDefault();
        }

        private static bool IsPreferredTargetMergeArchivePath(RpfFile archive)
        {
            var path = "\\" + NormalizeRpfPath(archive?.Path).Trim('\\').ToLowerInvariant() + "\\";
            return path.Contains("\\levels\\gta5\\");
        }

        private static RpfDirectoryEntry EnsureDirectory(RpfDirectoryEntry root, string relativePath, IProgress<string> progress)
        {
            var current = root;
            foreach (var segment in SplitRpfPath(relativePath))
            {
                current = EnsureDirectorySegment(current, segment, progress);
            }
            return current;
        }

        private static RpfDirectoryEntry EnsureDirectorySegment(RpfDirectoryEntry parent, string name, IProgress<string> progress)
        {
            var existing = FindDirectory(parent, name);
            if (existing != null) return existing;

            progress.Report("TARGET create folder: " + parent.Path + "\\" + name + " | archiveEncryption=" + parent.File.Encryption);
            return RpfFile.CreateDirectory(parent, name);
        }

        private string BuildTargetStatus(RpfFile targetRoot, DlcMergeClothingGroup group)
        {
            var archive = FindArchiveByRelativePath(targetRoot, group.TargetArchiveRelativePath);
            if (archive == null) return "нет " + MergeTargetArchiveName;

            var directory = FindDirectoryByRelativePath(archive, group.SourceFolderRelativePath);
            if (directory == null) return "\u0432 " + MergeTargetArchiveName + ": \u0441\u043E\u0437\u0434\u0430\u0441\u0442 \u043F\u0430\u043F\u043A\u0443";

            var conflicts = group.Files.Count(f => FindFile(directory, f.Name) != null);
            if (conflicts > 0) return "\u0432 " + MergeTargetArchiveName + ": \u0437\u0430\u043C\u0435\u043D\u0438\u0442 \u0444\u0430\u0439\u043B\u043E\u0432: " + conflicts;
            return "\u0432 " + MergeTargetArchiveName + ": \u0433\u043E\u0442\u043E\u0432\u043E";
        }

        private RpfFile FindArchiveByRelativePath(RpfFile root, string relativePath)
        {
            var normalized = NormalizeRpfPath(relativePath);
            if (string.IsNullOrWhiteSpace(normalized)) return root;

            var archives = new List<RpfFile>();
            CollectArchives(root, archives, null);
            foreach (var archive in archives)
            {
                var archiveRelativePath = NormalizeRpfPath(GetArchiveRelativePath(root, archive));
                if (string.Equals(archiveRelativePath, normalized, StringComparison.InvariantCultureIgnoreCase))
                {
                    return archive;
                }
            }
            return null;
        }

        private static RpfDirectoryEntry FindDirectoryByRelativePath(RpfFile archive, string relativePath)
        {
            var current = archive?.Root;
            if (current == null) return null;
            foreach (var segment in SplitRpfPath(relativePath))
            {
                current = FindDirectory(current, segment);
                if (current == null) return null;
            }
            return current;
        }

        private static RpfDirectoryEntry FindDirectory(RpfDirectoryEntry parent, string name)
        {
            if (parent?.Directories == null || string.IsNullOrWhiteSpace(name)) return null;
            return parent.Directories.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.InvariantCultureIgnoreCase));
        }

        private static RpfFileEntry FindFile(RpfDirectoryEntry parent, string name)
        {
            if (parent?.Files == null || string.IsNullOrWhiteSpace(name)) return null;
            return parent.Files.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.InvariantCultureIgnoreCase));
        }

        private static void CollectArchives(RpfFile archive, List<RpfFile> archives, IProgress<string> progress)
        {
            if (archive == null) return;
            archives.Add(archive);

            if (archive.Children == null) return;
            foreach (var child in archive.Children)
            {
                if (child == null) continue;
                if (child.Root == null || child.LastException != null)
                {
                    progress?.Report("WARN: child RPF skipped after scan error: " + child.Path + " | " + (child.LastException?.Message ?? child.LastError));
                    continue;
                }

                CollectArchives(child, archives, progress);
            }
        }

        private static string GetArchiveRelativePath(RpfFile root, RpfFile archive)
        {
            if (root == null || archive == null || ReferenceEquals(root, archive)) return string.Empty;

            var rootPath = NormalizeRpfPath(root.Path);
            var archivePath = NormalizeRpfPath(archive.Path);
            if (!string.IsNullOrWhiteSpace(rootPath) && archivePath.StartsWith(rootPath + "\\", StringComparison.InvariantCultureIgnoreCase))
            {
                return archivePath.Substring(rootPath.Length + 1);
            }

            var rootName = NormalizeRpfPath(root.Name);
            if (!string.IsNullOrWhiteSpace(rootName) && archivePath.StartsWith(rootName + "\\", StringComparison.InvariantCultureIgnoreCase))
            {
                return archivePath.Substring(rootName.Length + 1);
            }

            return archivePath;
        }

        private static string GetDirectoryRelativePath(RpfFile archive, RpfDirectoryEntry directory)
        {
            if (archive == null || directory == null || ReferenceEquals(directory, archive.Root)) return string.Empty;

            var segments = new Stack<string>();
            var current = directory;
            while (current != null && !ReferenceEquals(current, archive.Root))
            {
                if (!string.IsNullOrEmpty(current.Name)) segments.Push(current.Name);
                current = current.Parent;
            }
            return string.Join("\\", segments.ToArray());
        }

        private static IEnumerable<string> SplitRpfPath(string path)
        {
            return NormalizeRpfPath(path)
                .Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim())
                .Where(p => p.Length > 0);
        }

        private static string NormalizeRpfPath(string path)
        {
            return (path ?? string.Empty).Replace('/', '\\').Trim('\\', ' ', '\t', '\r', '\n');
        }

        private static string MakeGroupKey(string component, string index)
        {
            return (component ?? string.Empty).ToLowerInvariant() + ":" + (index ?? string.Empty);
        }

        private static void AddFile(Dictionary<string, List<RpfFileEntry>> map, string key, RpfFileEntry file)
        {
            List<RpfFileEntry> list;
            if (!map.TryGetValue(key, out list))
            {
                list = new List<RpfFileEntry>();
                map[key] = list;
            }
            list.Add(file);
        }

        private static string BuildTransferSummary(DlcMergeClothingGroup group)
        {
            var folder = FormatFolderPath(group.SourceFolderRelativePath);
            var drawable = group.PreviewDrawable?.Name ?? group.Drawables.FirstOrDefault()?.Name ?? "\u0431\u0435\u0437 .ydd";
            var texture = group.PreviewTexture?.Name ?? "\u0431\u0435\u0437 diff .ytd";
            return folder + " + render " + drawable + " + " + texture;
        }

        private static void AssignPreviewFiles(DlcMergeClothingGroup group)
        {
            if (group == null) return;
            group.PreviewDrawable = SelectPreviewDrawable(group.Drawables);
            group.PreviewTexture = SelectPreviewTexture(group.Textures);
            group.PreviewTextureVariant = GetDiffTextureVariant(group.PreviewTexture);
        }

        private static RpfFileEntry SelectPreviewDrawable(List<RpfFileEntry> drawables)
        {
            return (drawables ?? new List<RpfFileEntry>())
                .OrderBy(file => GetDrawableVariantRank(file?.Name))
                .ThenBy(file => (file?.Name ?? string.Empty).Length)
                .ThenBy(file => file?.Name ?? string.Empty, StringComparer.InvariantCultureIgnoreCase)
                .FirstOrDefault();
        }

        private static int GetDrawableVariantRank(string name)
        {
            var match = DrawableNameRegex.Match(name ?? string.Empty);
            if (!match.Success) return 50;

            var variant = match.Groups["variant"].Success ? match.Groups["variant"].Value : string.Empty;
            if (string.IsNullOrWhiteSpace(variant)) return 0;
            if (string.Equals(variant, "u", StringComparison.OrdinalIgnoreCase)) return 1;
            if (string.Equals(variant, "r", StringComparison.OrdinalIgnoreCase)) return 2;
            return 10;
        }

        private static RpfFileEntry SelectPreviewTexture(List<RpfFileEntry> textures)
        {
            return (textures ?? new List<RpfFileEntry>())
                .OrderBy(file => GetDiffTextureVariantRank(file?.Name))
                .ThenBy(file => (file?.Name ?? string.Empty).Length)
                .ThenBy(file => file?.Name ?? string.Empty, StringComparer.InvariantCultureIgnoreCase)
                .FirstOrDefault();
        }

        private static int GetDiffTextureVariantRank(string name)
        {
            var variant = GetDiffTextureVariant(name);
            if (string.IsNullOrWhiteSpace(variant)) return 1000;
            var lower = variant.ToLowerInvariant();
            if (lower == "a") return 0;
            if (lower.StartsWith("a", StringComparison.OrdinalIgnoreCase)) return 1;
            var first = lower[0];
            if (first >= 'b' && first <= 'z') return 10 + (first - 'a');
            return 100;
        }

        public static string GetDiffTextureVariant(RpfFileEntry file) => GetDiffTextureVariant(file?.Name);

        public static string GetDiffTextureVariant(string name)
        {
            var match = DiffTextureNameRegex.Match(name ?? string.Empty);
            return match.Success ? match.Groups["texture"].Value : string.Empty;
        }

        private static void ReportTransferOptions(List<DlcMergeClothingGroup> groups, IProgress<string> progress)
        {
            progress.Report("\u0427\u0442\u043E \u043C\u043E\u0436\u043D\u043E \u043F\u0435\u0440\u0435\u043D\u0435\u0441\u0442\u0438:");
            if (groups == null || groups.Count == 0)
            {
                progress.Report("  0. \u041D\u0438\u0447\u0435\u0433\u043E \u043D\u0435 \u043D\u0430\u0439\u0434\u0435\u043D\u043E.");
                return;
            }

            for (var i = 0; i < groups.Count; i++)
            {
                var group = groups[i];
                var sourceArchive = FormatArchivePath(group.SourceArchiveRelativePath);
                var targetArchive = FormatArchivePath(group.TargetArchiveRelativePath);
                progress.Report("  " + (i + 1) + ". " + group.TransferSummary + " | source: " + sourceArchive + " -> target: " + targetArchive + " | files: " + group.Files.Count);
            }
        }

        private static IEnumerable<string> LimitNames(List<string> names, int max)
        {
            if (names == null) yield break;
            var count = Math.Min(max, names.Count);
            for (var i = 0; i < count; i++) yield return names[i];
            if (names.Count > max) yield return "... +" + (names.Count - max) + " more";
        }

        private static string FormatArchivePath(string relativePath) => string.IsNullOrWhiteSpace(relativePath) ? "(root dlc.rpf)" : relativePath;
        private static string FormatFolderPath(string relativePath) => string.IsNullOrWhiteSpace(relativePath) ? "(root)" : relativePath;

        private sealed class NullProgress : IProgress<string>
        {
            public void Report(string value) { }
        }

        private sealed class OnyxUnlockStep
        {
            public OnyxUnlockStep(string name, Action action)
            {
                Name = name;
                Action = action;
            }

            public string Name { get; }
            public Action Action { get; }
        }

        private sealed class DlcClothingScanStats
        {
            public int ArchivesScanned { get; set; }
            public int FoldersScanned { get; set; }
            public int FilesScanned { get; set; }
            public int YddFiles { get; set; }
            public int YtdFiles { get; set; }
            public int DrawableMatches { get; set; }
            public int DiffTextureMatches { get; set; }
            public int UnmatchedYdd { get; set; }
            public int UnmatchedYtd { get; set; }
        }
    }

    public sealed class DlcMergeAnalysis
    {
        public string SourcePath { get; set; }
        public string TargetPath { get; set; }
        public RpfFile SourceRoot { get; set; }
        public RpfFile TargetRoot { get; set; }
        public string TargetMergeArchiveRelativePath { get; set; }
        public List<DlcMergeClothingGroup> Groups { get; set; } = new List<DlcMergeClothingGroup>();
    }

    public sealed class DlcMergeClothingGroup
    {
        public string Key { get; set; }
        public string Component { get; set; }
        public string Index { get; set; }
        public string DisplayName { get; set; }
        public string TransferSummary { get; set; }
        public string SourceArchiveRelativePath { get; set; }
        public string TargetArchiveRelativePath { get; set; }
        public string SourceFolderRelativePath { get; set; }
        public string TargetStatus { get; set; }
        public RpfFile SourceArchive { get; set; }
        public RpfDirectoryEntry SourceFolder { get; set; }
        public List<RpfFileEntry> Drawables { get; set; } = new List<RpfFileEntry>();
        public List<RpfFileEntry> Textures { get; set; } = new List<RpfFileEntry>();
        public List<RpfFileEntry> Files { get; } = new List<RpfFileEntry>();
        public RpfFileEntry PreviewDrawable { get; set; }
        public RpfFileEntry PreviewTexture { get; set; }
        public string PreviewTextureVariant { get; set; }
    }

    public sealed class DlcMergeTransferResult
    {
        public int TransferredGroups { get; set; }
        public int TransferredFiles { get; set; }
    }
}
