using CodeWalker.GameFiles;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace CodeWalker.Cli
{
    internal static class Commands
    {
        public const int ExOk = 0;
        public const int ExUsage = 1;
        public const int ExKeys = 2;
        public const int ExNotFound = 3;
        public const int ExFailed = 4;

        // ---- info -------------------------------------------------------------

        public static int Info(CliOptions o)
        {
            if (!TryOpen(o, out var rpf, out var code)) return code;

            var d = new Dictionary<string, object>
            {
                ["name"] = rpf.Name,
                ["path"] = rpf.FilePath,
                ["fileSize"] = rpf.FileSize,
                ["version"] = (long)rpf.Version,
                ["encryption"] = rpf.Encryption.ToString(),
                ["aesEncrypted"] = rpf.IsAESEncrypted,
                ["entryCount"] = (long)rpf.EntryCount,
                ["fileCount"] = (long)rpf.TotalFileCount,
                ["folderCount"] = (long)rpf.TotalFolderCount,
                ["resourceCount"] = (long)rpf.TotalResourceCount,
                ["binaryCount"] = (long)rpf.TotalBinaryFileCount,
                ["grandTotalRpf"] = (long)rpf.GrandTotalRpfCount,
                ["grandTotalFiles"] = (long)rpf.GrandTotalFileCount,
                ["grandTotalFolders"] = (long)rpf.GrandTotalFolderCount,
            };

            if (o.Json)
            {
                EmitJson(d);
            }
            else
            {
                foreach (var kv in d)
                {
                    Console.Out.WriteLine(kv.Key.PadRight(18) + ": " + kv.Value);
                }
            }
            return ExOk;
        }

        // ---- list -------------------------------------------------------------

        public static int List(CliOptions o)
        {
            if (!TryOpen(o, out var rpf, out var code)) return code;

            IEnumerable<RpfEntry> entries;
            if (o.Recursive)
            {
                var all = new List<RpfEntry>();
                foreach (var r in AllRpfs(rpf))
                {
                    if (r.AllEntries != null) all.AddRange(r.AllEntries);
                }
                entries = all;
            }
            else
            {
                var top = new List<RpfEntry>();
                if (rpf.Root != null)
                {
                    top.AddRange(rpf.Root.Directories);
                    top.AddRange(rpf.Root.Files);
                }
                entries = top;
            }

            var rows = new List<object>();
            foreach (var e in entries)
            {
                if (e is RpfFileEntry fe) rows.Add(FileDict(fe));
                else if (e is RpfDirectoryEntry dir) rows.Add(DirDict(dir));
            }

            if (o.Json)
            {
                EmitJson(new Dictionary<string, object> { ["count"] = (long)rows.Count, ["entries"] = rows });
            }
            else
            {
                foreach (var row in rows.Cast<Dictionary<string, object>>())
                {
                    var type = (string)row["type"];
                    var size = row.TryGetValue("size", out var s) ? s.ToString() : "";
                    Console.Out.WriteLine(type.PadRight(9) + size.PadLeft(12) + "  " + row["path"]);
                }
                Console.Out.WriteLine("(" + rows.Count + " entries)");
            }
            return ExOk;
        }

        // ---- tree -------------------------------------------------------------

        public static int Tree(CliOptions o)
        {
            if (!TryOpen(o, out var rpf, out var code)) return code;

            if (rpf.Root == null)
            {
                Err(o, "Archive has no root directory.");
                return ExFailed;
            }

            var childMap = BuildChildMap(rpf);
            var tree = DirNode(rpf.Root, childMap);
            if (o.Json)
            {
                EmitJson(tree);
            }
            else
            {
                PrintTree(rpf.Root, "", childMap);
            }
            return ExOk;
        }

        // ---- extract ----------------------------------------------------------

        public static int Extract(CliOptions o)
        {
            if (string.IsNullOrWhiteSpace(o.Selector))
            {
                Err(o, "extract requires a name/mask, e.g. \"*.ytd\".");
                return ExUsage;
            }
            if (!TryOpen(o, out var rpf, out var code)) return code;

            var outDir = ResolveOutDir(o);
            Directory.CreateDirectory(outDir);

            var match = BuildMatcher(o.Selector);
            var matches = AllFileEntries(rpf).Where(match).ToList();

            var written = new List<object>();
            var errors = new List<object>();
            foreach (var fe in matches)
            {
                try
                {
                    var data = (fe.File ?? rpf).ExtractFile(fe);
                    if (data == null)
                    {
                        errors.Add(fe.Path + ": no data");
                        continue;
                    }
                    if (!o.Raw && fe is RpfResourceFileEntry re)
                    {
                        data = ResourceBuilder.AddResourceHeader(re, ResourceBuilder.Compress(data));
                    }
                    //keep the archive's folder structure: flattening onto fe.Name alone let two entries with
                    //the same file name in different folders overwrite each other while still reporting success
                    var target = ArchiveEntryPath.CombineSafeRelative(outDir, fe.Path ?? fe.Name);
                    var targetDirectory = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(targetDirectory)) Directory.CreateDirectory(targetDirectory);
                    WriteAllBytesWithRetry(target, data);
                    written.Add(target);
                }
                catch (Exception ex)
                {
                    errors.Add(fe.Path + ": " + ex.Message);
                }
            }

            return Report(o, "extracted", matches.Count, written, errors, outDir);
        }

        private static void WriteAllBytesWithRetry(string path, byte[] data)
        {
            IOException last = null;
            for (var attempt = 0; attempt < 4; attempt++)
            {
                try { File.WriteAllBytes(path, data); return; }
                catch (IOException ex)
                {
                    last = ex;
                    if (attempt < 3) Thread.Sleep(80 * (attempt + 1));
                }
            }
            throw last ?? new IOException("Не удалось записать файл: " + path);
        }

        // ---- export-xml -------------------------------------------------------

        public static int ExportXml(CliOptions o)
        {
            if (string.IsNullOrWhiteSpace(o.Selector))
            {
                Err(o, "export-xml requires a name/mask, e.g. \"*.ydd\".");
                return ExUsage;
            }
            if (!TryOpen(o, out var rpf, out var code)) return code;

            var outDir = ResolveOutDir(o);
            Directory.CreateDirectory(outDir);

            var match = BuildMatcher(o.Selector);
            var matches = AllFileEntries(rpf).Where(match).ToList();

            var written = new List<object>();
            var errors = new List<object>();
            foreach (var fe in matches)
            {
                try
                {
                    var data = (fe.File ?? rpf).ExtractFile(fe);
                    if (data == null)
                    {
                        errors.Add(fe.Path + ": no data");
                        continue;
                    }
                    var xml = MetaXml.GetXml(fe, data, out var newfn, outDir);
                    if (string.IsNullOrEmpty(xml))
                    {
                        errors.Add(fe.Path + ": not XML-convertible");
                        continue;
                    }
                    //newfn comes from MetaXml, fe.Path straight from the archive - both need sanitising.
                    //Mirror the archive folders so same-named entries do not overwrite each other.
                    var relativeDirectory = Path.GetDirectoryName((fe.Path ?? string.Empty).Replace('/', '\\')) ?? string.Empty;
                    var outputName = string.IsNullOrEmpty(newfn) ? fe.Name + ".xml" : newfn;
                    var target = ArchiveEntryPath.CombineSafeRelative(outDir, Path.Combine(relativeDirectory, outputName));
                    var targetDirectory = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(targetDirectory)) Directory.CreateDirectory(targetDirectory);
                    File.WriteAllText(target, xml);
                    written.Add(target);
                }
                catch (Exception ex)
                {
                    errors.Add(fe.Path + ": " + ex.Message);
                }
            }

            return Report(o, "converted", matches.Count, written, errors, outDir);
        }


        // ---- export-audio -----------------------------------------------------

        public static int ExportAudio(CliOptions o)
        {
            if (!TryOpen(o, out var rpf, out var code)) return code;

            var outDir = ResolveOutDir(o);
            Directory.CreateDirectory(outDir);

            // An omitted selector is useful for automation: decode every AWC in the archive.
            var selector = string.IsNullOrWhiteSpace(o.Selector) ? "*.awc" : o.Selector;
            var match = BuildMatcher(selector);
            var matches = AllFileEntries(rpf)
                .Where(fe => (fe.Name ?? string.Empty).EndsWith(".awc", StringComparison.OrdinalIgnoreCase))
                .Where(match)
                .ToList();

            var written = new List<object>();
            var errors = new List<object>();
            foreach (var fe in matches)
            {
                try
                {
                    var data = (fe.File ?? rpf).ExtractFile(fe);
                    if (data == null)
                    {
                        errors.Add(fe.Path + ": no data");
                        continue;
                    }

                    var awc = RpfFile.GetFile<AwcFile>(fe, data);
                    if (awc?.Streams == null || awc.Streams.Length == 0)
                    {
                        errors.Add(fe.Path + ": contains no audio streams");
                        continue;
                    }

                    var relativeDirectory = Path.GetDirectoryName((fe.Path ?? string.Empty).Replace('/', '\\')) ?? string.Empty;
                    var baseName = Path.GetFileNameWithoutExtension(fe.Name) ?? "audio";
                    var streamNumber = 0;
                    foreach (var stream in awc.Streams)
                    {
                        streamNumber++;
                        try
                        {
                            var isMidi = stream?.MidiChunk != null;
                            var bytes = isMidi ? stream.MidiChunk.Data : stream?.GetWavFile();
                            if (bytes == null || bytes.Length == 0)
                            {
                                errors.Add(fe.Path + " stream " + streamNumber + ": no decodable data");
                                continue;
                            }

                            var extension = isMidi ? ".midi" : ".wav";
                            var fileName = SafeFileName(baseName) + "_" + streamNumber.ToString("D3") + extension;
                            var target = ArchiveEntryPath.CombineSafeRelative(outDir, Path.Combine(relativeDirectory, fileName));
                            var targetDirectory = Path.GetDirectoryName(target);
                            if (!string.IsNullOrEmpty(targetDirectory)) Directory.CreateDirectory(targetDirectory);
                            File.WriteAllBytes(target, bytes);
                            written.Add(target);
                        }
                        catch (Exception ex)
                        {
                            errors.Add(fe.Path + " stream " + streamNumber + ": " + ex.Message);
                        }
                    }
                }
                catch (Exception ex)
                {
                    errors.Add(fe.Path + ": " + ex.Message);
                }
            }

            return Report(o, "audio files exported", matches.Count, written, errors, outDir);
        }

        // ---- shared helpers ---------------------------------------------------

        private static bool TryOpen(CliOptions o, out RpfFile rpf, out int code)
        {
            rpf = null;
            code = ExOk;

            var path = o.Rpf;
            if (string.IsNullOrWhiteSpace(path))
            {
                Err(o, "No .rpf path provided.");
                code = ExUsage;
                return false;
            }

            var full = Path.GetFullPath(path);
            if (!File.Exists(full))
            {
                Err(o, "File not found: " + full);
                code = ExNotFound;
                return false;
            }

            var keysLoaded = KeyLoader.TryLoad(o, out var keyErr, out var keySource);
            if (keysLoaded)
            {
                if (o.Verbose) Console.Error.WriteLine("[keys] loaded via " + keySource);
            }
            else if (o.Verbose)
            {
                Console.Error.WriteLine("[keys] " + keyErr + " (continuing; unencrypted archives may still work)");
            }

            try
            {
                rpf = new RpfFile(full, Path.GetFileName(full));
                rpf.ScanStructure(
                    s => { if (o.Verbose) Console.Error.WriteLine("[scan] " + s); },
                    e => { if (o.Verbose) Console.Error.WriteLine("[scan-err] " + e); });
            }
            catch (Exception ex)
            {
                Err(o, "Failed to open archive: " + ex.Message);
                code = ExFailed;
                return false;
            }

            if (rpf.AllEntries == null)
            {
                //without this the specific reason ("--keys path not found", "registry keys unavailable", ...)
                //was only visible with --verbose, leaving a bare "bad keys or corrupt file" to debug
                var keyDetail = keysLoaded ? string.Empty : " Key loading failed: " + (keyErr ?? "unknown reason") + ".";
                Err(o, "Failed to read archive structure (bad keys or corrupt file)." + keyDetail + " " + (rpf.LastError ?? string.Empty));
                code = ExKeys;
                return false;
            }

            return true;
        }

        private static string ResolveOutDir(CliOptions o)
        {
            return string.IsNullOrWhiteSpace(o.Out) ? Directory.GetCurrentDirectory() : Path.GetFullPath(o.Out);
        }


        private static string SafeFileName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var safe = new string((name ?? "audio").Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
            return string.IsNullOrEmpty(safe) ? "audio" : safe;
        }

        private static Func<RpfFileEntry, bool> BuildMatcher(string selector)
        {
            var rx = new Regex(
                "^" + Regex.Escape(selector).Replace("\\*", ".*").Replace("\\?", ".") + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return fe => rx.IsMatch(fe.Name ?? string.Empty) || rx.IsMatch(fe.Path ?? string.Empty);
        }

        private static int Report(CliOptions o, string verb, int matched, List<object> written, List<object> errors, string outDir)
        {
            if (o.Json)
            {
                EmitJson(new Dictionary<string, object>
                {
                    ["matched"] = (long)matched,
                    [verb] = (long)written.Count,
                    ["outDir"] = outDir,
                    ["files"] = written,
                    ["errors"] = errors,
                });
            }
            else
            {
                Console.Out.WriteLine(verb + " " + written.Count + " / " + matched + " -> " + outDir);
                foreach (var e in errors) Console.Error.WriteLine("  skip: " + e);
            }

            //Exit codes have to be usable from a script. Previously anything that wrote at least one file
            //returned 0, so a run that failed on 40 of 41 entries - or matched nothing at all - looked like
            //a clean success.
            if (matched == 0) return ExNotFound;
            if (errors.Count > 0) return ExFailed;
            return ExOk;
        }

        private static Dictionary<string, object> FileDict(RpfFileEntry fe)
        {
            var d = new Dictionary<string, object>
            {
                ["name"] = fe.Name,
                ["path"] = fe.Path,
            };
            if (fe is RpfResourceFileEntry re)
            {
                d["type"] = "resource";
                d["size"] = re.GetFileSize();
                d["resourceVersion"] = (long)re.Version;
            }
            else if (fe is RpfBinaryFileEntry be)
            {
                d["type"] = be.Name != null && be.Name.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) ? "rpf" : "binary";
                d["size"] = be.GetFileSize();
                d["uncompressedSize"] = (long)be.FileUncompressedSize;
            }
            else
            {
                d["type"] = "file";
                d["size"] = fe.GetFileSize();
            }
            d["encrypted"] = fe.IsEncrypted;
            return d;
        }

        private static Dictionary<string, object> DirDict(RpfDirectoryEntry dir)
        {
            return new Dictionary<string, object>
            {
                ["name"] = dir.Name,
                ["path"] = dir.Path,
                ["type"] = "dir",
            };
        }

        private static Dictionary<string, object> DirNode(RpfDirectoryEntry dir, Dictionary<RpfFileEntry, RpfFile> childMap)
        {
            var dirs = new List<object>();
            foreach (var sub in dir.Directories) dirs.Add(DirNode(sub, childMap));

            var files = new List<object>();
            foreach (var f in dir.Files)
            {
                if (childMap.TryGetValue(f, out var childRpf) && childRpf.Root != null)
                {
                    // Nested RPF: embed its structure inline.
                    var node = DirNode(childRpf.Root, childMap);
                    node["name"] = f.Name;
                    node["path"] = f.Path;
                    node["type"] = "rpf";
                    node["size"] = f.GetFileSize();
                    files.Add(node);
                }
                else
                {
                    files.Add(FileDict(f));
                }
            }

            return new Dictionary<string, object>
            {
                ["name"] = dir.Name,
                ["path"] = dir.Path,
                ["type"] = "dir",
                ["directories"] = dirs,
                ["files"] = files,
            };
        }

        private static void PrintTree(RpfDirectoryEntry dir, string indent, Dictionary<RpfFileEntry, RpfFile> childMap)
        {
            Console.Out.WriteLine(indent + "[" + (string.IsNullOrEmpty(dir.Name) ? "/" : dir.Name) + "]");
            foreach (var sub in dir.Directories) PrintTree(sub, indent + "  ", childMap);
            foreach (var f in dir.Files)
            {
                if (childMap.TryGetValue(f, out var childRpf) && childRpf.Root != null)
                {
                    Console.Out.WriteLine(indent + "  <" + f.Name + ">  (" + f.GetFileSize() + ")");
                    PrintTree(childRpf.Root, indent + "    ", childMap);
                }
                else
                {
                    Console.Out.WriteLine(indent + "  " + f.Name + "  (" + f.GetFileSize() + ")");
                }
            }
        }

        // ---- tree traversal across nested RPFs --------------------------------

        private static IEnumerable<RpfFile> AllRpfs(RpfFile root)
        {
            yield return root;
            if (root.Children != null)
            {
                foreach (var child in root.Children)
                {
                    foreach (var r in AllRpfs(child)) yield return r;
                }
            }
        }

        private static IEnumerable<RpfFileEntry> AllFileEntries(RpfFile root)
        {
            foreach (var r in AllRpfs(root))
            {
                if (r.AllEntries == null) continue;
                foreach (var e in r.AllEntries)
                {
                    if (e is RpfFileEntry fe) yield return fe;
                }
            }
        }

        private static Dictionary<RpfFileEntry, RpfFile> BuildChildMap(RpfFile root)
        {
            var map = new Dictionary<RpfFileEntry, RpfFile>();
            foreach (var r in AllRpfs(root))
            {
                if (r.Children == null) continue;
                foreach (var child in r.Children)
                {
                    if (child.ParentFileEntry != null)
                    {
                        map[child.ParentFileEntry] = child;
                    }
                }
            }
            return map;
        }

        private static void EmitJson(object obj)
        {
            Console.Out.WriteLine(Json.Serialize(obj));
        }

        private static void Err(CliOptions o, string message)
        {
            if (o.Json)
            {
                Console.Error.WriteLine(Json.Serialize(new Dictionary<string, object> { ["error"] = message }, false));
            }
            else
            {
                Console.Error.WriteLine("error: " + message);
            }
        }
    }
}
