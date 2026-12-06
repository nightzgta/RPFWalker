using CodeWalker.GameFiles;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
#if !NETFRAMEWORK
using CodeWalker.ModernArchiveTools;
#endif

namespace CodeWalker.Cli
{
    internal static class ArchiveFullFix
    {
        private const int ProcessTimeoutMilliseconds = 120000;
        private const string ProcessMutexName = "RpfExplorer.ArchiveFix.Serial";

        public static int Run(CliOptions options)
        {
            if (options.Positionals.Count == 0)
            {
                Console.Error.WriteLine("usage: rpfcli fullfix <archive-or-directory> [more paths...]");
                return Commands.ExUsage;
            }
            if (!KeyLoader.TryLoad(options, out var keyError, out _))
            {
                Console.Error.WriteLine("could not load RPF decryption keys: " + keyError);
                return Commands.ExKeys;
            }

            Action<string> fix;
#if NETFRAMEWORK
            var executablePath = FindExecutable();
            if (executablePath == null)
            {
                Console.Error.WriteLine("ArchiveFix.exe was not found.");
                return Commands.ExNotFound;
            }
            fix = archive => FixInPlace(archive, executablePath);
#else
            fix = archive => NativeArchiveFix.Fix(archive);
#endif

            var archives = ResolveArchives(options.Positionals);
            if (archives.Count == 0)
            {
                Console.Error.WriteLine("no .rpf files were found.");
                return Commands.ExNotFound;
            }

            var failed = 0;
            for (var i = 0; i < archives.Count; i++)
            {
                var path = archives[i];
                Console.WriteLine("[" + (i + 1) + "/" + archives.Count + "] fullfix " + path);
                try
                {
                    FixFileTransactional(path, fix);
                    Console.WriteLine("[" + (i + 1) + "/" + archives.Count + "] OK " + path);
                }
                catch (Exception ex)
                {
                    failed++;
                    Console.Error.WriteLine("[" + (i + 1) + "/" + archives.Count + "] FAILED " + path + ": " + ex.Message);
                }
            }

            Console.WriteLine("fullfix complete: " + (archives.Count - failed) + "/" + archives.Count + " succeeded.");
            return failed == 0 ? Commands.ExOk : Commands.ExFailed;
        }

        public static void FixFileInPlace(string archivePath)
        {
#if NETFRAMEWORK
            var executablePath = FindExecutable();
            if (executablePath == null) throw new FileNotFoundException("ArchiveFix.exe was not found.");
            FixInPlace(archivePath, executablePath);
#else
            NativeArchiveFix.Fix(archivePath);
#endif
        }

        private static List<string> ResolveArchives(IEnumerable<string> inputs)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var input in inputs)
            {
                var path = Path.GetFullPath(input);
                if (File.Exists(path))
                {
                    if (path.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase)) result.Add(path);
                    continue;
                }
                if (!Directory.Exists(path))
                {
                    Console.Error.WriteLine("path not found: " + path);
                    continue;
                }
                foreach (var archive in Directory.EnumerateFiles(path, "*.rpf", SearchOption.AllDirectories))
                {
                    result.Add(Path.GetFullPath(archive));
                }
            }
            return result.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static void FixFileTransactional(string archivePath, Action<string> fix)
        {
            var parent = Path.GetDirectoryName(archivePath);
            var temporaryDirectory = Path.Combine(parent, ".fullfix-" + Guid.NewGuid().ToString("N"));
            var temporaryArchive = Path.Combine(temporaryDirectory, Path.GetFileName(archivePath));
            try
            {
                Directory.CreateDirectory(temporaryDirectory);
                File.Copy(archivePath, temporaryArchive, false);
                fix(temporaryArchive);
                Validate(temporaryArchive);
                File.Replace(temporaryArchive, archivePath, null);
            }
            finally
            {
                if (File.Exists(temporaryArchive)) File.Delete(temporaryArchive);
                if (Directory.Exists(temporaryDirectory)) Directory.Delete(temporaryDirectory, true);
            }
        }

#if NETFRAMEWORK
        private static void FixInPlace(string archivePath, string executablePath)
        {
            var archive = OpenArchive(archivePath);
            var nestedArchives = CollectNestedArchives(archive);
            var eligible = nestedArchives
                .Where(child => IsOpenChain(child, archive))
                .OrderByDescending(GetDepth)
                .ThenBy(child => child.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var temporaryRoot = Path.Combine(
                Path.GetTempPath(),
                "RpfExplorerCliFullFix",
                Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(temporaryRoot);
                foreach (var nested in eligible)
                {
                    FixNestedArchive(nested, executablePath, temporaryRoot);
                }

                // The selected physical archive is always fixed last.
                RunArchiveFix(executablePath, archivePath);
            }
            finally
            {
                if (Directory.Exists(temporaryRoot)) Directory.Delete(temporaryRoot, true);
            }
        }

#endif

        private static RpfFile OpenArchive(string archivePath)
        {
            var archive = new RpfFile(archivePath, Path.GetFileName(archivePath));
            archive.ScanStructure(_ => { }, _ => { });
            if ((archive.Root == null) || (archive.AllEntries == null) || (archive.LastException != null))
            {
                throw new InvalidDataException(
                    "Could not scan RPF: " + (archive.LastException?.Message ?? archive.LastError ?? "unknown error"),
                    archive.LastException);
            }
            return archive;
        }

        private static List<RpfFile> CollectNestedArchives(RpfFile archive)
        {
            var result = new List<RpfFile>();
            CollectNestedArchives(archive, result);
            return result;
        }

        private static void CollectNestedArchives(RpfFile archive, ICollection<RpfFile> result)
        {
            if (!archive.EnsureMetadataScanned(_ => { }, _ => { }))
            {
                throw new InvalidDataException(
                    "Could not scan nested RPF metadata: " + (archive.LastException?.Message ?? archive.LastError));
            }

            foreach (var entry in archive.AllEntries.OfType<RpfBinaryFileEntry>())
            {
                if (!entry.Name.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase)) continue;
                var child = archive.FindChildArchive(entry) ?? new RpfFile(entry.Name, entry.Path, entry.GetFileSize())
                {
                    Parent = archive,
                    ParentFileEntry = entry
                };
                if (archive.Children == null) archive.Children = new List<RpfFile>();
                if (!archive.Children.Contains(child)) archive.Children.Add(child);
                result.Add(child);
                CollectNestedArchives(child, result);
            }
        }

#if NETFRAMEWORK
        private static bool IsOpenChain(RpfFile archive, RpfFile root)
        {
            for (var current = archive; current != null; current = current.Parent)
            {
                if ((current.Encryption != RpfEncryption.OPEN) && (current.Encryption != RpfEncryption.NONE))
                {
                    return false;
                }
                if (ReferenceEquals(current, root)) return true;
            }
            return false;
        }

        private static int GetDepth(RpfFile archive)
        {
            var depth = 0;
            for (var current = archive.Parent; current != null; current = current.Parent) depth++;
            return depth;
        }

        private static void FixNestedArchive(RpfFile archive, string executablePath, string temporaryRoot)
        {
            if ((archive.ParentFileEntry == null) || (archive.ParentFileEntry.Parent == null))
            {
                throw new InvalidDataException("Nested RPF has no parent entry: " + archive.Path);
            }

            var sourceData = archive.ParentFileEntry.File.ExtractFile(archive.ParentFileEntry);
            if ((sourceData == null) || (sourceData.Length == 0))
            {
                throw new InvalidDataException("Could not extract nested RPF: " + archive.Path);
            }

            var directory = Path.Combine(temporaryRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var temporaryArchive = Path.Combine(directory, archive.Name);
            File.WriteAllBytes(temporaryArchive, sourceData);
            RunArchiveFix(executablePath, temporaryArchive);

            var fixedData = File.ReadAllBytes(temporaryArchive);
            var newEntry = RpfFile.CreateFile(archive.ParentFileEntry.Parent, archive.Name, fixedData, true);
            var binaryEntry = newEntry as RpfBinaryFileEntry;
            if (binaryEntry == null)
            {
                throw new InvalidDataException("ArchiveFix result is not an RPF: " + archive.Path);
            }

            var createdChild = archive.Parent?.FindChildArchive(binaryEntry);
            if ((createdChild != null) && !ReferenceEquals(createdChild, archive))
            {
                archive.Parent.Children?.Remove(createdChild);
            }
            archive.ParentFileEntry = binaryEntry;
            archive.FileSize = fixedData.LongLength;
            archive.StartPos = archive.Parent.StartPos + ((long)binaryEntry.FileOffset * 512);
            archive.Root = null;
            archive.AllEntries = null;
            archive.Children = null;
            archive.LastError = null;
            archive.LastException = null;
        }

#endif

        private static void Validate(string archivePath)
        {
            var archive = OpenArchive(archivePath);
            if (archive.Encryption != RpfEncryption.NG
#if !NETFRAMEWORK
                && archive.Encryption != RpfEncryption.AES
#endif
            )
            {
                throw new InvalidDataException("ArchiveFix did not produce an NG header.");
            }
            CollectNestedArchives(archive);
        }

#if NETFRAMEWORK
        private static void RunArchiveFix(string executablePath, string archivePath)
        {
            using (var mutex = new Mutex(false, ProcessMutexName))
            {
                if (!mutex.WaitOne(ProcessTimeoutMilliseconds))
                {
                    throw new TimeoutException("Timed out waiting for another ArchiveFix process.");
                }
                try
                {
                    RunArchiveFixProcess(executablePath, archivePath);
                }
                finally
                {
                    mutex.ReleaseMutex();
                }
            }
        }

        private static void RunArchiveFixProcess(string executablePath, string archivePath)
        {
            var output = new StringBuilder();
            var error = new StringBuilder();
            using (var process = new Process())
            {
                process.StartInfo = new ProcessStartInfo
                {
                    FileName = executablePath,
                    Arguments = Quote("--cw-cli") + " " + Quote("fix") + " " + Quote(archivePath),
                    WorkingDirectory = Path.GetDirectoryName(executablePath),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.Unicode,
                    StandardErrorEncoding = Encoding.Unicode
                };
                process.OutputDataReceived += (_, e) => { if (e.Data != null) output.AppendLine(e.Data); };
                process.ErrorDataReceived += (_, e) => { if (e.Data != null) error.AppendLine(e.Data); };

                if (!process.Start()) throw new InvalidOperationException("Could not start ArchiveFix.exe.");
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                if (!process.WaitForExit(ProcessTimeoutMilliseconds))
                {
                    try { process.Kill(); } catch { }
                    throw new TimeoutException("ArchiveFix timed out after 120 seconds.");
                }
                process.WaitForExit();

                var outputText = output.ToString();
                var errorText = error.ToString();
                var failedByOutput = outputText.IndexOf("Not all cryptokeys are present", StringComparison.OrdinalIgnoreCase) >= 0
                    || outputText.IndexOf("Failed performing tasks", StringComparison.OrdinalIgnoreCase) >= 0
                    || outputText.IndexOf("Error loading crypto keys", StringComparison.OrdinalIgnoreCase) >= 0
                    || !string.IsNullOrWhiteSpace(errorText);
                if ((process.ExitCode != 0) || failedByOutput)
                {
                    var detail = string.IsNullOrWhiteSpace(errorText) ? outputText : errorText;
                    throw new InvalidOperationException(
                        "ArchiveFix failed with exit " + process.ExitCode + ": " + detail.Trim());
                }
            }
        }

        private static string FindExecutable()
        {
            var relatives = new[]
            {
                Path.Combine("gta-v-archive-fix-main", "Main", "bin", "Release", "net48", "ArchiveFix.exe"),
                Path.Combine("PortableAssets", "gta-v-archive-fix-main", "Main", "bin", "Release", "net48", "ArchiveFix.exe"),
                Path.Combine("CODEWALKER-main", "PortableAssets", "gta-v-archive-fix-main", "Main", "bin", "Release", "net48", "ArchiveFix.exe")
            };
            for (var cursor = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory); cursor != null; cursor = cursor.Parent)
            {
                foreach (var relative in relatives)
                {
                    var candidate = Path.Combine(cursor.FullName, relative);
                    if (File.Exists(candidate)) return candidate;
                }
            }
            return null;
        }

        private static string Quote(string value)
        {
            return "\"" + (value ?? string.Empty).Replace("\"", "\\\"") + "\"";
        }
#endif
    }
}
