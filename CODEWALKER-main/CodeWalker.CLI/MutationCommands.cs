using CodeWalker.GameFiles;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Xml;

namespace CodeWalker.Cli
{
    internal static class MutationCommands
    {
        public static int Import(CliOptions options)
        {
            if (options.Positionals.Count < 3) return Usage("import <rpf> <folder-path> <source-file>");
            using (AcquireMutationLock(options.Rpf))
            {
            if (!TryOpen(options, out var root, out var code)) return code;
            var sourcePath = Path.GetFullPath(options.Positionals[2]);
            if (!File.Exists(sourcePath)) return Error("Source file not found: " + sourcePath, Commands.ExNotFound);
            var directory = FindDirectory(root, options.Positionals[1]);
            if (directory == null) return Error("RPF folder not found: " + options.Positionals[1], Commands.ExNotFound);
            EnsureWritableChain(directory.File);
            EnsureFreeSpace(root.GetPhysicalFilePath(), new FileInfo(sourcePath).Length);
            using (var transaction = MutationTransaction.Begin(root.GetPhysicalFilePath(), "import", new FileInfo(sourcePath).Length, options.Positionals[1]))
            {
                var data = File.ReadAllBytes(sourcePath);
                var entry = RpfFile.CreateFile(directory, Path.GetFileName(sourcePath), data, true, true);
                ValidateReopen(root, reopened => RequireEntry(reopened, entry.Path, true));
                transaction.Commit(entry.Path);
                return Success(options, "imported", entry.Path);
            }
            }
        }

        public static int ImportDirectory(CliOptions options)
        {
            if (options.Positionals.Count < 3) return Usage("import-dir <rpf> <folder-path> <source-directory>");
            using (AcquireMutationLock(options.Rpf))
            {
            if (!TryOpen(options, out var root, out var code)) return code;
            var sourceRoot = Path.GetFullPath(options.Positionals[2]);
            if (!Directory.Exists(sourceRoot)) return Error("Source directory not found: " + sourceRoot, Commands.ExNotFound);
            var target = FindDirectory(root, options.Positionals[1]);
            if (target == null) return Error("RPF folder not found: " + options.Positionals[1], Commands.ExNotFound);
            EnsureWritableChain(target.File);
            var sources = Directory.GetFiles(sourceRoot, "*", SearchOption.AllDirectories);
            EnsureFreeSpace(root.GetPhysicalFilePath(), sources.Sum(path => new FileInfo(path).Length));
            using (var transaction = MutationTransaction.Begin(root.GetPhysicalFilePath(), "import-dir", sources.Sum(path => new FileInfo(path).Length), options.Positionals[1]))
            {
            var errors = new List<object>();
            var imported = new List<object>();
            var top = FindOrCreateDirectory(target, new DirectoryInfo(sourceRoot).Name);
            foreach (var source in sources)
            {
                try
                {
                    var relative = source.Substring(sourceRoot.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    var segments = relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
                    var destination = top;
                    for (var i = 0; i < segments.Length - 1; i++) destination = FindOrCreateDirectory(destination, segments[i]);
                    var entry = RpfFile.CreateFile(destination, segments[segments.Length - 1], File.ReadAllBytes(source), true, true);
                    imported.Add(entry.Path);
                }
                catch (Exception ex) { errors.Add(source + ": " + ex.Message); }
            }
            if (errors.Count > 0) throw new IOException("Directory import failed: " + string.Join("; ", errors.Take(8)));
            ValidateReopen(root, reopened => RequireEntry(reopened, top.Path, true));
            transaction.Commit(top.Path);
            Console.WriteLine(Json.Serialize(new Dictionary<string, object>
            {
                ["ok"] = errors.Count == 0, ["matched"] = (long)sources.Length,
                ["imported"] = imported, ["errors"] = errors
            }));
            return Commands.ExOk;
            }
            }
        }

        public static int ImportMany(CliOptions options)
        {
            if (options.Positionals.Count < 3) return Usage("import-many <rpf> <folder-path> <source...> [--conflict replace|skip|error]");
            var conflict = (options.Conflict ?? "replace").ToLowerInvariant();
            if (conflict != "replace" && conflict != "skip" && conflict != "error") return Error("--conflict must be replace, skip, or error.", Commands.ExUsage);
            using (AcquireMutationLock(options.Rpf))
            {
                if (!TryOpen(options, out var root, out var code)) return code;
                var target = FindDirectory(root, options.Positionals[1]);
                if (target == null) return Error("RPF folder not found: " + options.Positionals[1], Commands.ExNotFound);
                EnsureWritableChain(target.File);
                var plans = BuildImportPlans(options.Positionals.Skip(2));
                if (plans.Count == 0) return Error("No source files or directories were found.", Commands.ExNotFound);
                var totalBytes = plans.Sum(plan => new FileInfo(plan.Source).Length);
                EnsureFreeSpace(root.GetPhysicalFilePath(), totalBytes);
                using (var transaction = MutationTransaction.Begin(root.GetPhysicalFilePath(), "import-many", totalBytes, target.Path))
                {
                    var imported = new List<string>();
                    var skipped = new List<string>();
                    var affected = new HashSet<RpfFile>();
                    long completedBytes = 0;
                    for (var index = 0; index < plans.Count; index++)
                    {
                        ThrowIfCancelled(options);
                        var plan = plans[index];
                        var destination = EnsureBatchDirectory(target, plan.Directories);
                        var existing = destination.Files.FirstOrDefault(file => string.Equals(file.Name, plan.Name, StringComparison.OrdinalIgnoreCase));
                        if (existing != null && conflict == "skip") skipped.Add(existing.Path);
                        else
                        {
                            if (existing != null && conflict == "error") throw new IOException("Destination already contains: " + existing.Path);
                            var entry = RpfFile.CreateFile(destination, plan.Name, File.ReadAllBytes(plan.Source), true, false);
                            affected.Add(entry.File);
                            imported.Add(entry.Path);
                        }
                        completedBytes += new FileInfo(plan.Source).Length;
                        ReportProgress(index + 1, plans.Count, completedBytes, totalBytes, plan.Source);
                    }
                    ThrowIfCancelled(options);
                    RpfFile.CommitPendingChanges(affected);
                    ValidateReopen(root, reopened => RequireEntries(reopened, imported, true));
                    transaction.Commit(target.Path + " (" + imported.Count + " imported, " + skipped.Count + " skipped)");
                    Console.WriteLine(Json.Serialize(new Dictionary<string, object>
                    {
                        ["ok"] = true, ["matched"] = (long)plans.Count, ["bytes"] = totalBytes,
                        ["imported"] = imported, ["skipped"] = skipped
                    }));
                    return Commands.ExOk;
                }
            }
        }

        public static int CreateDirectory(CliOptions options)
        {
            if (options.Positionals.Count < 3) return Usage("mkdir <rpf> <folder-path> <new-name>");
            using (AcquireMutationLock(options.Rpf))
            {
            if (!TryOpen(options, out var root, out var code)) return code;
            var parent = FindDirectory(root, options.Positionals[1]);
            if (parent == null) return Error("RPF folder not found: " + options.Positionals[1], Commands.ExNotFound);
            EnsureName(options.Positionals[2]);
            EnsureWritableChain(parent.File);
            using (var transaction = MutationTransaction.Begin(root.GetPhysicalFilePath(), "mkdir", 0, options.Positionals[1]))
            {
                var entry = RpfFile.CreateDirectory(parent, options.Positionals[2]);
                ValidateReopen(root, reopened => RequireEntry(reopened, entry.Path, true));
                transaction.Commit(entry.Path);
                return Success(options, "created", entry.Path);
            }
            }
        }

        public static int Rename(CliOptions options)
        {
            if (options.Positionals.Count < 3) return Usage("rename <rpf> <entry-path> <new-name>");
            using (AcquireMutationLock(options.Rpf))
            {
            if (!TryOpen(options, out var root, out var code)) return code;
            var entry = FindEntry(root, options.Positionals[1]);
            if (entry == null) return Error("RPF entry not found: " + options.Positionals[1], Commands.ExNotFound);
            EnsureName(options.Positionals[2]);
            EnsureWritableChain(entry.File);
            using (var transaction = MutationTransaction.Begin(root.GetPhysicalFilePath(), "rename", 0, options.Positionals[1]))
            {
                var oldPath = entry.Path;
                RpfFile.RenameEntry(entry, options.Positionals[2]);
                var newPath = entry.Path;
                ValidateReopen(root, reopened => { RequireEntry(reopened, oldPath, false); RequireEntry(reopened, newPath, true); });
                transaction.Commit(newPath);
                return Success(options, "renamed", newPath);
            }
            }
        }

        public static int Delete(CliOptions options)
        {
            if (options.Positionals.Count < 2) return Usage("delete <rpf> <entry-path>");
            using (AcquireMutationLock(options.Rpf))
            {
            if (!TryOpen(options, out var root, out var code)) return code;
            var entry = FindEntry(root, options.Positionals[1]);
            if (entry == null) return Error("RPF entry not found: " + options.Positionals[1], Commands.ExNotFound);
            EnsureWritableChain(entry.File);
            using (var transaction = MutationTransaction.Begin(root.GetPhysicalFilePath(), "delete", 0, options.Positionals[1]))
            {
                var deletedPath = entry.Path;
                RpfFile.DeleteEntry(entry);
                ValidateReopen(root, reopened => RequireEntry(reopened, deletedPath, false));
                transaction.Commit(deletedPath);
                return Success(options, "deleted", deletedPath);
            }
            }
        }

        public static int DeleteMany(CliOptions options)
        {
            if (options.Positionals.Count < 2) return Usage("delete-many <rpf> <entry-path...>");
            using (AcquireMutationLock(options.Rpf))
            {
                if (!TryOpen(options, out var root, out var code)) return code;
                var requested = options.Positionals.Skip(1).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var entries = requested.Select(path => FindEntry(root, path)).ToArray();
                var missing = requested.Where((path, index) => entries[index] == null).ToArray();
                if (missing.Length > 0) return Error("RPF entries not found: " + string.Join(", ", missing.Take(8)), Commands.ExNotFound);
                var selected = entries.Where(entry => entry != null).Where(entry => !entries.Any(parent => !ReferenceEquals(parent, entry) &&
                    Normalize(entry.Path).StartsWith(Normalize(parent.Path) + "\\", StringComparison.OrdinalIgnoreCase))).ToArray();
                foreach (var entry in selected) EnsureWritableChain(entry.File);
                ThrowIfCancelled(options);
                using (var transaction = MutationTransaction.Begin(root.GetPhysicalFilePath(), "delete-many", 0, string.Join(";", requested)))
                {
                    ReportProgress(0, selected.Length, 0, 0, "Preparing delete");
                    RpfFile.DeleteEntries(selected);
                    ThrowIfCancelled(options);
                    ValidateReopen(root, reopened => RequireEntries(reopened, selected.Select(entry => entry.Path), false));
                    transaction.Commit(selected.Length + " entries");
                    ReportProgress(selected.Length, selected.Length, 0, 0, "Completed");
                    Console.WriteLine(Json.Serialize(new Dictionary<string, object> { ["ok"] = true, ["deleted"] = selected.Select(entry => entry.Path).ToArray() }));
                    return Commands.ExOk;
                }
            }
        }

        public static int MoveMany(CliOptions options)
        {
            if (options.Positionals.Count < 3 || options.MoveEntries.Count == 0 || options.MoveEntries.Count != options.MoveSources.Count)
                return Usage("move-many <source.rpf> <destination.rpf> <folder-path> --move-entry <path> --move-source <staged-path> [...]");
            var conflict = (options.Conflict ?? "replace").ToLowerInvariant();
            if (conflict != "replace" && conflict != "skip" && conflict != "error") return Error("--conflict must be replace, skip, or error.", Commands.ExUsage);
            using (AcquireMutationLock(options.Positionals[0]))
            {
                if (!TryOpenPath(options, options.Positionals[0], out var sourceRoot, out var code)) return code;
                var sameArchive = string.Equals(Path.GetFullPath(options.Positionals[0]), Path.GetFullPath(options.Positionals[1]), StringComparison.OrdinalIgnoreCase);
                RpfFile destinationRoot;
                if (sameArchive) destinationRoot = sourceRoot;
                else if (!TryOpenPath(options, options.Positionals[1], out destinationRoot, out code)) return code;
                var target = FindDirectory(destinationRoot, options.Positionals[2]);
                if (target == null) return Error("Destination RPF folder not found: " + options.Positionals[2], Commands.ExNotFound);
                EnsureWritableChain(target.File);

                var pairs = options.MoveEntries.Select((entryPath, index) => new MovePair
                {
                    EntryPath = entryPath, SourcePath = Path.GetFullPath(options.MoveSources[index]), Entry = FindEntry(sourceRoot, entryPath)
                }).ToList();
                var missingEntries = pairs.Where(pair => pair.Entry == null).Select(pair => pair.EntryPath).ToArray();
                if (missingEntries.Length > 0) return Error("Move entries not found: " + string.Join(", ", missingEntries.Take(8)), Commands.ExNotFound);
                var missingSources = pairs.Where(pair => !File.Exists(pair.SourcePath) && !Directory.Exists(pair.SourcePath)).Select(pair => pair.SourcePath).ToArray();
                if (missingSources.Length > 0) return Error("Staged move sources not found: " + string.Join(", ", missingSources.Take(8)), Commands.ExNotFound);
                foreach (var pair in pairs) EnsureWritableChain(pair.Entry.File);
                if (sameArchive && pairs.Any(pair => Normalize(target.Path).StartsWith(Normalize(pair.Entry.Path) + "\\", StringComparison.OrdinalIgnoreCase)))
                    return Error("Cannot move an RPF directory inside itself.", Commands.ExUsage);

                var active = new List<MovePair>(); var skipped = new List<string>();
                foreach (var pair in pairs)
                {
                    var topName = Path.GetFileName(pair.SourcePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    var exists = target.Files.Any(file => string.Equals(file.Name, topName, StringComparison.OrdinalIgnoreCase)) ||
                                 target.Directories.Any(directory => string.Equals(directory.Name, topName, StringComparison.OrdinalIgnoreCase));
                    if (exists && conflict == "skip") { skipped.Add(pair.EntryPath); continue; }
                    if (exists && conflict == "error") throw new IOException("Destination already contains: " + target.Path + "\\" + topName);
                    active.Add(pair);
                }
                if (active.Count == 0)
                {
                    Console.WriteLine(Json.Serialize(new Dictionary<string, object> { ["ok"] = true, ["moved"] = Array.Empty<string>(), ["skipped"] = skipped }));
                    return Commands.ExOk;
                }

                var totalBytes = active.Sum(pair => GetPhysicalSourceSize(pair.SourcePath));
                var transactions = new List<MutationTransaction>();
                try
                {
                    transactions.Add(MutationTransaction.Begin(sourceRoot.GetPhysicalFilePath(), "move-many-source", 0, string.Join(";", active.Select(pair => pair.EntryPath))));
                    if (!sameArchive) transactions.Add(MutationTransaction.Begin(destinationRoot.GetPhysicalFilePath(), "move-many-destination", totalBytes, target.Path));
                    var imported = new List<string>(); var affected = new HashSet<RpfFile>(); long completedBytes = 0; var completedFiles = 0;
                    var totalFiles = active.Sum(pair => Directory.Exists(pair.SourcePath) ? Directory.GetFiles(pair.SourcePath, "*", SearchOption.AllDirectories).Length : 1);
                    foreach (var pair in active)
                    {
                        ThrowIfCancelled(options);
                        if (Directory.Exists(pair.SourcePath))
                        {
                            var directoryName = new DirectoryInfo(pair.SourcePath).Name;
                            var directory = EnsureBatchDirectory(target, new[] { directoryName });
                            imported.Add(directory.Path);
                        }
                        foreach (var plan in BuildImportPlans(new[] { pair.SourcePath }))
                        {
                            ThrowIfCancelled(options);
                            var destination = EnsureBatchDirectory(target, plan.Directories);
                            var entry = RpfFile.CreateFile(destination, plan.Name, File.ReadAllBytes(plan.Source), true, false);
                            affected.Add(entry.File); imported.Add(entry.Path); completedFiles++;
                            completedBytes += new FileInfo(plan.Source).Length;
                            ReportProgress(completedFiles, totalFiles, completedBytes, totalBytes, plan.Source);
                        }
                    }
                    RpfFile.CommitPendingChanges(affected);
                    var deletedPaths = active.Select(pair => pair.Entry.Path).ToArray();
                    RpfFile.DeleteEntries(active.Select(pair => pair.Entry));
                    ThrowIfCancelled(options);
                    if (sameArchive) ValidateReopen(sourceRoot, reopened => { RequireEntries(reopened, imported, true); RequireEntries(reopened, deletedPaths, false); });
                    else
                    {
                        ValidateReopen(destinationRoot, reopened => RequireEntries(reopened, imported, true));
                        ValidateReopen(sourceRoot, reopened => RequireEntries(reopened, deletedPaths, false));
                    }
                    MutationTransaction.CommitGroup(transactions, active.Count + " moved, " + skipped.Count + " skipped");
                    Console.WriteLine(Json.Serialize(new Dictionary<string, object> { ["ok"] = true, ["moved"] = deletedPaths, ["imported"] = imported, ["skipped"] = skipped }));
                    return Commands.ExOk;
                }
                finally
                {
                    foreach (var transaction in transactions.AsEnumerable().Reverse()) transaction.Dispose();
                }
            }
        }

        public static int Replace(CliOptions options)
        {
            if (options.Positionals.Count < 3) return Usage("replace <rpf> <entry-path> <source-file>");
            using (AcquireMutationLock(options.Rpf))
            {
            if (!TryOpen(options, out var root, out var code)) return code;
            var entry = FindEntry(root, options.Positionals[1]) as RpfFileEntry;
            if (entry == null) return Error("RPF file not found: " + options.Positionals[1], Commands.ExNotFound);
            var sourcePath = Path.GetFullPath(options.Positionals[2]);
            if (!File.Exists(sourcePath)) return Error("Source file not found: " + sourcePath, Commands.ExNotFound);
            EnsureWritableChain(entry.File);
            EnsureFreeSpace(root.GetPhysicalFilePath(), new FileInfo(sourcePath).Length);
            using (var transaction = MutationTransaction.Begin(root.GetPhysicalFilePath(), "replace", new FileInfo(sourcePath).Length, options.Positionals[1]))
            {
                var replaced = RpfFile.CreateFile(entry.Parent, entry.Name, File.ReadAllBytes(sourcePath), true, true);
                ValidateReopen(root, reopened => RequireEntry(reopened, replaced.Path, true));
                transaction.Commit(replaced.Path);
                return Success(options, "replaced", replaced.Path);
            }
            }
        }

        public static int CreateRpf(CliOptions options)
        {
            if (options.Positionals.Count < 1) return Usage("create-rpf <output.rpf>");
            using (AcquireMutationLock(options.Positionals[0]))
            {
            var outputPath = Path.GetFullPath(options.Positionals[0]);
            if (!outputPath.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))
                return Error("Output must have .rpf extension.", Commands.ExUsage);
            var directory = Path.GetDirectoryName(outputPath);
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                return Error("Output directory not found: " + directory, Commands.ExNotFound);
            using (var transaction = MutationTransaction.BeginCreation(outputPath, "create-rpf"))
            {
                var created = RpfFile.CreateNew(directory, outputPath, RpfEncryption.OPEN);
                ValidateReopen(created);
                transaction.Commit(created.GetPhysicalFilePath());
                return Success(options, "created", created.GetPhysicalFilePath());
            }
            }
        }

        public static int ImportXml(CliOptions options)
        {
            if (options.Positionals.Count < 3) return Usage("import-xml <rpf> <folder-path> <source.xml>");
            using (AcquireMutationLock(options.Rpf))
            {
                if (!TryOpen(options, out var root, out var code)) return code;
                var target = FindDirectory(root, options.Positionals[1]);
                if (target == null) return Error("RPF folder not found: " + options.Positionals[1], Commands.ExNotFound);
                var sourcePath = Path.GetFullPath(options.Positionals[2]);
                if (!File.Exists(sourcePath)) return Error("XML source was not found: " + sourcePath, Commands.ExNotFound);
                EnsureWritableChain(target.File);
                var converted = ConvertXmlSource(sourcePath);
                EnsureName(converted.Name);
                EnsureFreeSpace(root.GetPhysicalFilePath(), converted.Data.LongLength);
                using (var transaction = MutationTransaction.Begin(root.GetPhysicalFilePath(), "import-xml", converted.Data.LongLength, target.Path))
                {
                    var entry = RpfFile.CreateFile(target, converted.Name, converted.Data, true, true);
                    ValidateReopen(root, reopened => RequireEntry(reopened, entry.Path, true));
                    transaction.Commit(entry.Path);
                    return Success(options, "imported", entry.Path);
                }
            }
        }

        public static int ConvertXml(CliOptions options)
        {
            if (options.Positionals.Count < 2) return Usage("convert-xml <source.xml> <out-dir>");
            var sourcePath = Path.GetFullPath(options.Positionals[0]);
            var outputDirectory = Path.GetFullPath(options.Positionals[1]);
            if (!File.Exists(sourcePath)) return Error("XML source was not found: " + sourcePath, Commands.ExNotFound);
            Directory.CreateDirectory(outputDirectory);
            var converted = ConvertXmlSource(sourcePath);
            var outputPath = Path.Combine(outputDirectory, converted.Name);
            File.WriteAllBytes(outputPath, converted.Data);
            return Success(options, "converted", outputPath);
        }

        public static int CreateYtd(CliOptions options)
        {
            if (options.Positionals.Count < 3) return Usage("new-ytd <rpf> <folder-path> <name.ytd>");
            using (AcquireMutationLock(options.Rpf))
            {
                if (!TryOpen(options, out var root, out var code)) return code;
                var target = FindDirectory(root, options.Positionals[1]);
                if (target == null) return Error("RPF folder not found: " + options.Positionals[1], Commands.ExNotFound);
                var name = NormalizeYtdName(options.Positionals[2]);
                EnsureWritableChain(target.File);
                var data = CreateEmptyYtdData();
                using (var transaction = MutationTransaction.Begin(root.GetPhysicalFilePath(), "new-ytd", data.LongLength, target.Path))
                {
                    var entry = RpfFile.CreateFile(target, name, data, true, true);
                    ValidateReopen(root, reopened => RequireEntry(reopened, entry.Path, true));
                    transaction.Commit(entry.Path);
                    return Success(options, "created", entry.Path);
                }
            }
        }

        public static int CreateYtdFile(CliOptions options)
        {
            if (options.Positionals.Count < 1) return Usage("new-ytd-file <output.ytd>");
            var outputPath = Path.GetFullPath(options.Positionals[0]);
            if (!outputPath.EndsWith(".ytd", StringComparison.OrdinalIgnoreCase)) outputPath += ".ytd";
            var directory = Path.GetDirectoryName(outputPath);
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                return Error("Output directory not found: " + directory, Commands.ExNotFound);
            if (File.Exists(outputPath)) return Error("Output already exists: " + outputPath, Commands.ExFailed);
            File.WriteAllBytes(outputPath, CreateEmptyYtdData());
            return Success(options, "created", outputPath);
        }

        public static int Defragment(CliOptions options)
        {
            if (options.Positionals.Count < 1) return Usage("defrag <rpf>");
            using (AcquireMutationLock(options.Rpf))
            {
                if (!TryOpen(options, out var root, out var code)) return code;
                EnsureWritableChain(root);
                var physicalPath = root.GetPhysicalFilePath();
                var before = new FileInfo(physicalPath).Length;
                var planned = root.GetDefragmentedFileSize(true);
                using (var transaction = MutationTransaction.Begin(physicalPath, "defrag", 0, root.Path))
                {
                    RpfFile.Defragment(root, (message, value) =>
                        Console.Error.WriteLine("[defrag-progress] " + Math.Max(0, Math.Min(100, (int)(value * 100))) + "% " + message), true);
                    ValidateReopen(root);
                    var after = new FileInfo(physicalPath).Length;
                    if (after > before) throw new InvalidDataException("Defragmentation increased archive size unexpectedly.");
                    transaction.Commit(physicalPath);
                    Console.WriteLine(Json.Serialize(new Dictionary<string, object>
                    {
                        ["ok"] = true, ["archive"] = physicalPath, ["before"] = before,
                        ["planned"] = planned, ["after"] = after, ["saved"] = before - after
                    }));
                    return Commands.ExOk;
                }
            }
        }

        private static ConvertedXml ConvertXmlSource(string sourcePath)
        {
            var sourceName = Path.GetFileName(sourcePath);
            var lowerName = sourceName.ToLowerInvariant();
            if (!lowerName.EndsWith(".xml", StringComparison.Ordinal))
                throw new InvalidDataException("Source must have .xml extension: " + sourceName);

            // A plain name.xml is an ordinary XML file. CodeWalker conversion is selected
            // by the round-trip suffix, for example model.ydr.xml or data.pso.xml.
            if (lowerName.IndexOf('.') == lowerName.LastIndexOf('.'))
                return new ConvertedXml { Name = sourceName, Data = File.ReadAllBytes(sourcePath) };

            var format = XmlMeta.GetXMLFormat(lowerName, out var trimLength);
            var targetName = sourceName.Substring(0, sourceName.Length - trimLength);
            var inputStem = sourcePath.Substring(0, sourcePath.Length - trimLength);
            inputStem = Path.Combine(Path.GetDirectoryName(inputStem) ?? string.Empty,
                Path.GetFileNameWithoutExtension(inputStem) ?? string.Empty);
            var document = new XmlDocument { XmlResolver = null };
            document.LoadXml(File.ReadAllText(sourcePath));
            var data = XmlMeta.GetData(document, format, inputStem);
            if (data == null || data.Length == 0)
                throw new NotSupportedException("XML schema could not be converted (" + XmlMeta.GetXMLFormatName(format) + "): " + sourceName);
            return new ConvertedXml { Name = targetName, Data = data };
        }

        private static string NormalizeYtdName(string value)
        {
            var name = (value ?? string.Empty).Trim();
            if (!name.EndsWith(".ytd", StringComparison.OrdinalIgnoreCase)) name += ".ytd";
            EnsureName(name);
            return name;
        }

        private static byte[] CreateEmptyYtdData()
        {
            var ytd = new YtdFile
            {
                TextureDict = new TextureDictionary
                {
                    Textures = new ResourcePointerList64<Texture>(),
                    TextureNameHashes = new ResourceSimpleList64_uint()
                }
            };
            return ytd.Save();
        }

        private sealed class ConvertedXml
        {
            public string Name;
            public byte[] Data;
        }

        private static bool TryOpen(CliOptions options, out RpfFile rpf, out int code)
        {
            return TryOpenPath(options, options.Rpf, out rpf, out code);
        }

        private static bool TryOpenPath(CliOptions options, string archivePath, out RpfFile rpf, out int code)
        {
            rpf = null;
            code = Commands.ExOk;
            if (string.IsNullOrWhiteSpace(archivePath)) { code = Error("No .rpf path provided.", Commands.ExUsage); return false; }
            var fullPath = Path.GetFullPath(archivePath);
            if (!File.Exists(fullPath)) { code = Error("File not found: " + fullPath, Commands.ExNotFound); return false; }
            MutationTransaction.RecoverPending(fullPath);
            KeyLoader.TryLoad(options, out _, out _);
            try
            {
                rpf = new RpfFile(fullPath, Path.GetFileName(fullPath));
                rpf.ScanStructure(null, null);
            }
            catch (IOException ex) { code = Error("Archive is locked or unavailable: " + fullPath + ". " + ex.Message, Commands.ExFailed); return false; }
            catch (UnauthorizedAccessException ex) { code = Error("Archive is not writable: " + fullPath + ". " + ex.Message, Commands.ExFailed); return false; }
            if (rpf.AllEntries == null) { code = Error("Failed to read archive structure.", Commands.ExKeys); return false; }
            if (!RpfFile.IsValidEncryption(rpf, recursive: true))
            {
                if (!RpfFile.EnsureValidEncryption(rpf, _ => true, recursive: true))
                {
                    code = Error("Archive encryption could not be validated. Writing was blocked; provide correct GTA keys or unlock the archive first.", Commands.ExKeys);
                    return false;
                }
            }
            return true;
        }

        private static IEnumerable<RpfFile> Archives(RpfFile root)
        {
            var stack = new Stack<RpfFile>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var current = stack.Pop();
                yield return current;
                if (current.Children == null) continue;
                foreach (var child in current.Children) if (child != null) stack.Push(child);
            }
        }

        private static RpfEntry FindEntry(RpfFile root, string path)
        {
            var normalized = Normalize(path);
            return Archives(root).SelectMany(file => file.AllEntries ?? Enumerable.Empty<RpfEntry>())
                .FirstOrDefault(entry => Normalize(entry.Path) == normalized);
        }

        private static RpfDirectoryEntry FindDirectory(RpfFile root, string path)
        {
            var normalized = Normalize(path);
            foreach (var archive in Archives(root))
            {
                if (archive.Root != null && Normalize(archive.Root.Path) == normalized) return archive.Root;
                var match = (archive.AllEntries ?? Enumerable.Empty<RpfEntry>()).OfType<RpfDirectoryEntry>()
                    .FirstOrDefault(entry => Normalize(entry.Path) == normalized);
                if (match != null) return match;
            }
            return null;
        }

        private static string Normalize(string value) => (value ?? string.Empty).Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();

        private static void EnsureWritableChain(RpfFile archive)
        {
            var depth = 0;
            for (var current = archive; current != null; current = current.Parent)
            {
                if (!RpfFile.IsValidEncryption(current))
                    throw new InvalidOperationException("Archive chain is encrypted at " + current.Path + ". Unlock the complete chain before editing.");
                if (current.Parent != null && current.ParentFileEntry == null)
                    throw new InvalidDataException("Nested RPF chain is incomplete at " + current.Path + "; writing was blocked.");
                depth++;
            }
            if (depth > 16) throw new InvalidDataException("Nested RPF depth is unsafe (more than 16 levels); writing was blocked.");
        }

        private static void EnsureName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }) >= 0)
                throw new ArgumentException("Invalid RPF entry name: " + name);
        }

        private static RpfDirectoryEntry FindOrCreateDirectory(RpfDirectoryEntry parent, string name)
        {
            EnsureName(name);
            var existing = parent.Directories.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
            return existing ?? RpfFile.CreateDirectory(parent, name);
        }

        private static void EnsureFreeSpace(string physicalPath, long incomingBytes)
        {
            var root = Path.GetPathRoot(Path.GetFullPath(physicalPath));
            var drive = new DriveInfo(root);
            var required = Math.Max(16L * 1024 * 1024, incomingBytes + 8L * 1024 * 1024);
            if (drive.AvailableFreeSpace < required)
                throw new IOException("Not enough free disk space. Required at least " + required + " bytes; available " + drive.AvailableFreeSpace + ".");
        }

        private static void ValidateReopen(RpfFile source, Action<RpfFile> expected = null)
        {
            var physicalPath = source.GetPhysicalFilePath();
            if (!File.Exists(physicalPath) || new FileInfo(physicalPath).Length < 512)
                throw new InvalidDataException("Archive validation failed: physical file is missing or truncated.");
            var reopened = new RpfFile(physicalPath, Path.GetFileName(physicalPath));
            reopened.ScanStructure(null, null);
            if (reopened.AllEntries == null || reopened.Root == null)
                throw new InvalidDataException("Archive validation failed after mutation: " + reopened.LastError);

            foreach (var archive in Archives(reopened))
            {
                if (archive.Root == null || archive.AllEntries == null)
                    throw new InvalidDataException("Archive validation failed: unreadable nested archive " + archive.Path);
                var duplicate = archive.AllEntries.GroupBy(entry => Normalize(entry.Path)).FirstOrDefault(group => group.Count() > 1);
                if (duplicate != null)
                    throw new InvalidDataException("Archive validation failed: duplicate entry path " + duplicate.Key);
            }
            long verifiedBytes = 0;
            var candidates = Archives(reopened).SelectMany(archive => archive.AllEntries ?? Enumerable.Empty<RpfEntry>())
                .OfType<RpfFileEntry>().Where(entry => !entry.Name.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))
                .OrderBy(entry => entry.GetFileSize()).Take(64);
            foreach (var entry in candidates)
            {
                if (verifiedBytes >= 64L * 1024 * 1024) break;
                var data = entry.File.ExtractFile(entry);
                if (data == null) throw new InvalidDataException("Archive payload validation failed: " + entry.Path);
                verifiedBytes += data.LongLength;
            }
            expected?.Invoke(reopened);
        }

        private static void RequireEntry(RpfFile root, string path, bool expected)
        {
            var exists = FindEntry(root, path) != null || FindDirectory(root, path) != null;
            if (exists != expected)
                throw new InvalidDataException("Archive validation failed: entry " + path + (expected ? " was not persisted." : " still exists."));
        }

        private static void RequireEntries(RpfFile root, IEnumerable<string> paths, bool expected)
        {
            var available = new HashSet<string>(Archives(root).SelectMany(archive => archive.AllEntries ?? Enumerable.Empty<RpfEntry>()).Select(entry => Normalize(entry.Path)));
            foreach (var path in paths)
            {
                var exists = available.Contains(Normalize(path));
                if (exists != expected) throw new InvalidDataException("Archive validation failed: entry " + path + (expected ? " was not persisted." : " still exists."));
            }
        }

        private static List<ImportPlan> BuildImportPlans(IEnumerable<string> sourceValues)
        {
            var result = new List<ImportPlan>();
            foreach (var value in sourceValues)
            {
                var source = Path.GetFullPath(value);
                if (File.Exists(source))
                {
                    result.Add(new ImportPlan { Source = source, Name = Path.GetFileName(source), Directories = Array.Empty<string>() });
                    continue;
                }
                if (!Directory.Exists(source)) throw new FileNotFoundException("Import source was not found.", source);
                var rootName = new DirectoryInfo(source).Name;
                foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
                {
                    var relative = file.Substring(source.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    var segments = relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
                    result.Add(new ImportPlan { Source = file, Name = segments[segments.Length - 1], Directories = new[] { rootName }.Concat(segments.Take(segments.Length - 1)).ToArray() });
                }
            }
            return result;
        }

        private static RpfDirectoryEntry EnsureBatchDirectory(RpfDirectoryEntry root, IEnumerable<string> segments)
        {
            var current = root;
            foreach (var segment in segments)
            {
                EnsureName(segment);
                if (current.Files.Any(file => string.Equals(file.Name, segment, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("A file blocks destination directory: " + current.Path + "\\" + segment);
                current = current.Directories.FirstOrDefault(directory => string.Equals(directory.Name, segment, StringComparison.OrdinalIgnoreCase)) ?? RpfFile.CreateDirectory(current, segment);
            }
            return current;
        }

        private static void ThrowIfCancelled(CliOptions options)
        {
            if (!string.IsNullOrWhiteSpace(options.CancelFile) && File.Exists(options.CancelFile))
                throw new OperationCanceledException("Batch mutation was cancelled; all changes are being rolled back.");
        }

        private static void ReportProgress(int completed, int total, long completedBytes, long totalBytes, string item)
        {
            Console.Error.WriteLine("[mutation-progress] " + completed + "/" + total + " " + completedBytes + "/" + totalBytes + " " + item);
        }

        private static long GetPhysicalSourceSize(string path)
        {
            if (File.Exists(path)) return new FileInfo(path).Length;
            return Directory.GetFiles(path, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length);
        }

        private sealed class ImportPlan
        {
            public string Source;
            public string Name;
            public string[] Directories;
        }

        private sealed class MovePair
        {
            public string EntryPath;
            public string SourcePath;
            public RpfEntry Entry;
        }

        private static IDisposable AcquireMutationLock(string archivePath)
        {
            var normalized = Path.GetFullPath(archivePath ?? string.Empty).ToLowerInvariant();
            string hash;
            using (var sha = SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(normalized))).Replace("-", string.Empty);
            var mutex = new Mutex(false, "Local\\RpfExplorerWrite_Global");
            if (!mutex.WaitOne(TimeSpan.FromSeconds(2))) { mutex.Dispose(); throw new IOException("Another write operation is already running for this archive."); }
            return new MutationLock(mutex);
        }

        private sealed class MutationLock : IDisposable
        {
            private Mutex mutex;
            public MutationLock(Mutex value) { mutex = value; }
            public void Dispose() { var value = Interlocked.Exchange(ref mutex, null); if (value == null) return; try { value.ReleaseMutex(); } finally { value.Dispose(); } }
        }

        private static int Success(CliOptions options, string verb, string path)
        {
            if (options.Json)
                Console.WriteLine(Json.Serialize(new Dictionary<string, object> { ["ok"] = true, [verb] = path }));
            else Console.WriteLine(verb + ": " + path);
            return Commands.ExOk;
        }

        private static int Usage(string usage) => Error("usage: rpfcli " + usage, Commands.ExUsage);
        private static int Error(string message, int code)
        {
            Console.Error.WriteLine("error: " + message);
            return code;
        }
    }
}
