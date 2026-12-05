using CodeWalker.GameFiles;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace CodeWalker.Cli
{
    /// <summary>
    /// File-level transaction around CodeWalker's in-place RPF writer. The temporary
    /// snapshot lives next to the archive, so recovery never crosses volumes.
    /// </summary>
    internal sealed class MutationTransaction : IDisposable
    {
        private readonly string archivePath;
        private readonly string snapshotPath;
        private readonly string operation;
        private readonly string target;
        private readonly bool creation;
        private bool committed;

        private MutationTransaction(string archivePath, string snapshotPath, string operation, string target, bool creation = false)
        {
            this.archivePath = archivePath;
            this.snapshotPath = snapshotPath;
            this.operation = operation;
            this.target = target;
            this.creation = creation;
        }

        public static MutationTransaction Begin(string archivePath, string operation, long incomingBytes, string target)
        {
            archivePath = Path.GetFullPath(archivePath);
            if (!File.Exists(archivePath)) throw new FileNotFoundException("Archive was not found.", archivePath);
            RecoverPending(archivePath);

            try
            {
                using (File.Open(archivePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            }
            catch (IOException ex)
            {
                throw new IOException("Archive is locked by another process: " + archivePath, ex);
            }

            var info = new FileInfo(archivePath);
            var drive = new DriveInfo(Path.GetPathRoot(archivePath));
            var required = info.Length + Math.Max(incomingBytes, 0) + 32L * 1024 * 1024;
            if (drive.AvailableFreeSpace < required)
                throw new IOException("Not enough free space for a recoverable write. Required " + required + " bytes; available " + drive.AvailableFreeSpace + ".");

            var snapshot = Path.Combine(info.DirectoryName, "." + info.Name + ".rpfexplorer-txn-" + Guid.NewGuid().ToString("N") + ".tmp");
            CopyDurable(archivePath, snapshot);
            WriteAudit(operation, archivePath, target, "begin", "snapshot=" + snapshot);
            return new MutationTransaction(archivePath, snapshot, operation, target);
        }

        public static bool RecoverPending(string archivePath)
        {
            archivePath = Path.GetFullPath(archivePath);
            var directory = Path.GetDirectoryName(archivePath);
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return false;
            var pattern = "." + Path.GetFileName(archivePath) + ".rpfexplorer-txn-*.tmp";
            foreach (var committedSnapshot in Directory.GetFiles(directory, pattern + ".committed")) TryDelete(committedSnapshot);
            var snapshots = Directory.GetFiles(directory, pattern).OrderByDescending(File.GetLastWriteTimeUtc).ToArray();
            if (snapshots.Length == 0) return false;
            var snapshot = snapshots[0];
            CopyDurable(snapshot, archivePath);
            var reopened = new RpfFile(archivePath, Path.GetFileName(archivePath));
            reopened.ScanStructure(null, null);
            if (reopened.Root == null || reopened.AllEntries == null)
                throw new InvalidDataException("Pending RPF recovery snapshot is unreadable: " + snapshot);
            foreach (var path in snapshots) TryDelete(path);
            WriteAudit("startup-recovery", archivePath, archivePath, "rollback", "recovered=" + snapshot);
            return true;
        }

        public static MutationTransaction BeginCreation(string outputPath, string operation)
        {
            outputPath = Path.GetFullPath(outputPath);
            if (File.Exists(outputPath)) throw new IOException("Output archive already exists: " + outputPath);
            WriteAudit(operation, outputPath, outputPath, "begin", "new archive");
            return new MutationTransaction(outputPath, null, operation, outputPath, true);
        }

        public void Commit(string result)
        {
            CommitGroup(new[] { this }, result);
        }

        public static void CommitGroup(IReadOnlyList<MutationTransaction> transactions, string result)
        {
            if (transactions == null || transactions.Count == 0) return;
            if (Environment.GetEnvironmentVariable("RPFCLI_TEST_FAIL_AFTER_MUTATION") == "1")
                throw new IOException("Injected post-mutation failure for rollback verification.");
            var renamed = new List<KeyValuePair<string, string>>();
            try
            {
                foreach (var transaction in transactions.Where(value => value != null && !value.creation))
                {
                    var committedSnapshot = transaction.snapshotPath + ".committed";
                    File.Move(transaction.snapshotPath, committedSnapshot);
                    renamed.Add(new KeyValuePair<string, string>(transaction.snapshotPath, committedSnapshot));
                }
            }
            catch
            {
                foreach (var pair in renamed.AsEnumerable().Reverse())
                    try { if (File.Exists(pair.Value) && !File.Exists(pair.Key)) File.Move(pair.Value, pair.Key); } catch { }
                throw;
            }
            foreach (var transaction in transactions.Where(value => value != null))
            {
                transaction.committed = true;
                WriteAudit(transaction.operation, transaction.archivePath, result ?? transaction.target, "commit", null);
            }
            foreach (var pair in renamed) TryDelete(pair.Value);
        }

        public void Dispose()
        {
            if (committed) return;
            if (creation)
            {
                try { TryDelete(archivePath); WriteAudit(operation, archivePath, target, "rollback", "partial output removed"); }
                catch (Exception ex) { WriteAudit(operation, archivePath, target, "rollback-failed", ex.ToString()); throw; }
                return;
            }
            try
            {
                CopyDurable(snapshotPath, archivePath);
                var reopened = new RpfFile(archivePath, Path.GetFileName(archivePath));
                reopened.ScanStructure(null, null);
                if (reopened.Root == null || reopened.AllEntries == null)
                    throw new InvalidDataException("Restored archive could not be reopened: " + reopened.LastError);
                WriteAudit(operation, archivePath, target, "rollback", "restored and reopened");
                TryDelete(snapshotPath);
            }
            catch (Exception ex)
            {
                WriteAudit(operation, archivePath, target, "rollback-failed", ex.ToString());
                throw new IOException("RPF rollback failed. The recovery snapshot is preserved at: " + snapshotPath, ex);
            }
        }

        private static void CopyDurable(string source, string destination)
        {
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output, 1024 * 1024);
                output.Flush(true);
            }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private static void WriteAudit(string operation, string archive, string target, string status, string detail)
        {
            try
            {
                var verbose = string.Equals(Environment.GetEnvironmentVariable("RPF_EXPLORER_VERBOSE_LOG"), "1", StringComparison.OrdinalIgnoreCase);
                var isError = !string.IsNullOrWhiteSpace(status) &&
                              (status.IndexOf("fail", StringComparison.OrdinalIgnoreCase) >= 0 ||
                               status.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0 ||
                               status.IndexOf("rollback", StringComparison.OrdinalIgnoreCase) >= 0 ||
                               status.IndexOf("abort", StringComparison.OrdinalIgnoreCase) >= 0);
                if (!verbose && !isError) return;

                var directory = Path.Combine(Path.GetTempPath(), "RpfExplorerWpf", "logs");
                Directory.CreateDirectory(directory);
                var record = new Dictionary<string, object>
                {
                    ["utc"] = DateTime.UtcNow.ToString("O"), ["operation"] = operation,
                    ["archive"] = archive, ["target"] = target, ["status"] = status,
                    ["detail"] = detail ?? string.Empty, ["process"] = System.Diagnostics.Process.GetCurrentProcess().Id
                };
                var json = Json.Serialize(record).Replace("\r", string.Empty).Replace("\n", string.Empty);
                File.AppendAllText(Path.Combine(directory, "rpf-write-audit.log"), json + Environment.NewLine);
            }
            catch { }
        }
    }
}
