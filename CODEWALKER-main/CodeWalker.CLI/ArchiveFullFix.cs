using CodeWalker.GameFiles;
using CodeWalker.ModernArchiveTools;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace CodeWalker.Cli
{
    internal static class ArchiveFullFix
    {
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
                    FixFileTransactional(path);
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

        private static void FixFileTransactional(string archivePath)
        {
            var parent = Path.GetDirectoryName(archivePath);
            var temporaryDirectory = Path.Combine(parent, ".fullfix-" + Guid.NewGuid().ToString("N"));
            var temporaryArchive = Path.Combine(temporaryDirectory, Path.GetFileName(archivePath));
            try
            {
                Directory.CreateDirectory(temporaryDirectory);
                File.Copy(archivePath, temporaryArchive, false);
                NativeArchiveFix.Fix(temporaryArchive);
                Validate(temporaryArchive);
                File.Replace(temporaryArchive, archivePath, null);
            }
            finally
            {
                if (File.Exists(temporaryArchive)) File.Delete(temporaryArchive);
                if (Directory.Exists(temporaryDirectory)) Directory.Delete(temporaryDirectory, true);
            }
        }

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

        private static void Validate(string archivePath)
        {
            var archive = OpenArchive(archivePath);
            if (archive.Encryption != RpfEncryption.NG && archive.Encryption != RpfEncryption.AES)
            {
                throw new InvalidDataException("ArchiveFix did not produce an NG or AES header.");
            }
            CollectNestedArchives(archive);
        }
    }
}
