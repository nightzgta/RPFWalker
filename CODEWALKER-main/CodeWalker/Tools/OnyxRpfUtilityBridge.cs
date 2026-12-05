using CodeWalker.GameFiles;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace CodeWalker.Tools
{
    public sealed class OnyxProtectionAnalysisResult
    {
        public bool IsProtected { get; set; }
        public string ProtectionType { get; set; }
        public string ProtectionTypeName { get; set; }
        public List<string> LogMessages { get; } = new List<string>();
        public List<string> InvalidDirectoryNames { get; } = new List<string>();
        public List<string> InvalidFileNames { get; } = new List<string>();
    }

    public static class OnyxRpfUtilityBridge
    {
        private static readonly object SyncRoot = new object();
        private const int AnalyzeTimeoutMilliseconds = 30000;
        private const int MutationTimeoutMilliseconds = 120000;
        private const int MirzOpenRunMilliseconds = 2000;
        private static readonly string[] MirzPayloadFiles =
        {
            "RageLib.dll",
            "RageLib.GTA5_open.dll",
            "RageLib.GTA5_mirz.dll",
            "gtav_aes_key.dat",
            "gtav_hash_lut.dat",
            "gtav_ng_key.dat",
            "gtav_ng_decrypt_tables.dat",
            "gtav_ng_encrypt_tables.dat",
            "gtav_ng_encrypt_luts.dat",
            "open.exe",
            "mirz.exe",
            "rpf.exe",
            "rpf.dll",
            "rpf.runtimeconfig.json",
            "rpf.deps.json"
        };

        public static bool IsAvailable(out string reason)
        {
            try
            {
                var root = ResolveOnyxRoot();
                var exePath = Path.Combine(root, "ONYX RPF UTILITY.exe");
                var keysPath = Path.Combine(root, "keys", "gtav_aes_key.dat");
                var lockPath = Path.Combine(root, "lock1337");
                var libPath = Path.Combine(root, "lib");

                if (!File.Exists(exePath))
                {
                    reason = "ONYX RPF UTILITY.exe not found.";
                    return false;
                }

                if (!Directory.Exists(libPath))
                {
                    reason = "ONYX lib folder not found.";
                    return false;
                }

                if (!File.Exists(keysPath))
                {
                    reason = "ONYX keys not found.";
                    return false;
                }

                if (!Directory.Exists(lockPath))
                {
                    reason = "ONYX lock1337 folder not found.";
                    return false;
                }

                reason = null;
                return true;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                return false;
            }
        }

        public static OnyxProtectionAnalysisResult Analyze(string archivePath)
        {
            ValidateArchivePath(archivePath);
            return ParseAnalysisResult(RunBridgeCommand("analyze", archivePath));
        }

        public static void Unlock(string archivePath)
        {
            ValidateArchivePath(archivePath);
            var analysis = Analyze(archivePath);
            if (string.Equals(analysis.ProtectionType, "LockByMirz", StringComparison.OrdinalIgnoreCase))
            {
                RunMirzUnlockPipeline(archivePath);
                return;
            }

            RunBridgeCommand("unlock", archivePath);
        }

        public static void ForceUnlockMirz(string archivePath)
        {
            ValidateArchivePath(archivePath);
            RunMirzUnlockPipeline(archivePath);
        }

        public static void ForceUnlockNg(string archivePath)
        {
            ValidateArchivePath(archivePath);
            RunBridgeCommand("ng", archivePath);
        }

        public static bool TryValidateArchiveReadable(string archivePath, Action<string> log, out string error)
        {
            error = null;
            try
            {
                ValidateArchivePath(archivePath);
                EnsureCodeWalkerDecryptionKeys(Path.Combine(ResolveOnyxRoot(), "keys"));
                var root = new RpfFile(archivePath, Path.GetFileName(archivePath));
                root.ScanStructure(
                    text => log?.Invoke(text),
                    text => log?.Invoke("scan error: " + text));

                if (root.Root == null || root.LastException != null)
                {
                    error = root.LastException?.Message ?? root.LastError ?? "unknown RPF scan error";
                    return false;
                }

                var archives = EnumerateArchives(root).ToList();
                var candidates = BuildPayloadValidationCandidates(archives);
                long validatedBytes = 0;
                foreach (var entry in candidates)
                {
                    var owner = entry.File ?? root;
                    var data = owner.ExtractFile(entry);
                    if (data == null)
                    {
                        var detail = owner.LastException?.Message ?? owner.LastError ?? "no data";
                        error = "cannot read " + (entry.Path ?? entry.Name ?? "<unknown>") + ": " + detail;
                        return false;
                    }

                    if (entry is RpfBinaryFileEntry binary &&
                        binary.FileUncompressedSize > 0 &&
                        data.LongLength != binary.FileUncompressedSize)
                    {
                        error = "invalid extracted size for " + (entry.Path ?? entry.Name ?? "<unknown>") +
                            ": expected " + binary.FileUncompressedSize + ", got " + data.LongLength;
                        return false;
                    }

                    validatedBytes += data.LongLength;
                }

                log?.Invoke("payload verification OK: archives=" + archives.Count +
                    ", files=" + candidates.Count +
                    ", bytes=" + validatedBytes);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                log?.Invoke("payload verification exception: " + ex);
                return false;
            }
        }

        private static IEnumerable<RpfFile> EnumerateArchives(RpfFile root)
        {
            var pending = new Queue<RpfFile>();
            pending.Enqueue(root);
            while (pending.Count > 0)
            {
                var archive = pending.Dequeue();
                if (archive == null) continue;
                yield return archive;
                foreach (var child in archive.Children ?? Enumerable.Empty<RpfFile>())
                {
                    pending.Enqueue(child);
                }
            }
        }

        private static List<RpfFileEntry> BuildPayloadValidationCandidates(IEnumerable<RpfFile> archives)
        {
            const long maximumCandidateSize = 8L * 1024 * 1024;
            const long maximumValidationBytes = 64L * 1024 * 1024;
            const int maximumValidationFiles = 256;
            var criticalNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "setup2.xml",
                "content.xml",
                "mirz.meta"
            };
            var prioritized = new List<Tuple<int, long, RpfFileEntry>>();

            foreach (var archive in archives ?? Enumerable.Empty<RpfFile>())
            {
                var entries = ((IEnumerable<RpfEntry>)archive.AllEntries ?? Enumerable.Empty<RpfEntry>())
                    .OfType<RpfFileEntry>()
                    .Where(entry => !(entry.NameLower?.EndsWith(".rpf") ?? false))
                    .Where(entry => entry.GetFileSize() > 0)
                    .ToList();

                foreach (var entry in entries.OfType<RpfBinaryFileEntry>())
                {
                    var expectedSize = entry.FileUncompressedSize > 0 ? entry.FileUncompressedSize : entry.GetFileSize();
                    if (criticalNames.Contains(entry.Name ?? string.Empty))
                    {
                        prioritized.Add(Tuple.Create(0, expectedSize, (RpfFileEntry)entry));
                    }
                    else if (expectedSize <= maximumCandidateSize)
                    {
                        prioritized.Add(Tuple.Create(1, expectedSize, (RpfFileEntry)entry));
                    }
                }

                var resourceSample = entries
                    .OfType<RpfResourceFileEntry>()
                    .Where(entry => entry.GetFileSize() <= maximumCandidateSize)
                    .OrderBy(entry => entry.GetFileSize())
                    .FirstOrDefault();
                if (resourceSample != null)
                {
                    prioritized.Add(Tuple.Create(2, resourceSample.GetFileSize(), (RpfFileEntry)resourceSample));
                }
            }

            var result = new List<RpfFileEntry>();
            long selectedBytes = 0;
            foreach (var candidate in prioritized
                .OrderBy(item => item.Item1)
                .ThenBy(item => item.Item2))
            {
                if (result.Contains(candidate.Item3)) continue;
                if (result.Count >= maximumValidationFiles) break;
                if (candidate.Item1 > 0 && selectedBytes + candidate.Item2 > maximumValidationBytes) continue;

                result.Add(candidate.Item3);
                selectedBytes += candidate.Item2;
            }

            return result;
        }

        private static string RunBridgeCommand(string command, string archivePath)
        {
            lock (SyncRoot)
            {
                if (!IsAvailable(out var reason))
                {
                    throw new InvalidOperationException(reason);
                }

                var root = ResolveOnyxRoot();
                var exePath = Path.Combine(root, "ONYX RPF UTILITY.exe");

                //SetDllDirectory(<onyx>\lib) used to be called here and never restored. It is process-wide,
                //so it clobbered the <AppBase>\lib directory set at startup for the rest of the session -
                //after which OCR failed with DllNotFoundException on onnxruntime.dll and any DLL dropped in
                //the onyx folder (found by walking parent directories) won over System32. The child process
                //does not need it either: it starts with UseShellExecute=false and WorkingDirectory=root,
                //and does not inherit the parent's DLL directory.

                var stdout = new StringBuilder();
                var stderr = new StringBuilder();
                using (var process = new Process())
                {
                    process.StartInfo = new ProcessStartInfo
                    {
                        FileName = exePath,
                        Arguments = QuoteArgument("--cw-bridge") + " " + QuoteArgument(command) + " " + QuoteArgument(archivePath),
                        WorkingDirectory = root,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    process.OutputDataReceived += (s, e) =>
                    {
                        if (e.Data != null) stdout.AppendLine(e.Data);
                    };
                    process.ErrorDataReceived += (s, e) =>
                    {
                        if (e.Data != null) stderr.AppendLine(e.Data);
                    };

                    if (!process.Start())
                    {
                        throw new InvalidOperationException("Failed to start ONYX RPF UTILITY.exe.");
                    }

                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();

                    var timeoutMilliseconds = string.Equals(command, "analyze", StringComparison.OrdinalIgnoreCase)
                        ? AnalyzeTimeoutMilliseconds
                        : MutationTimeoutMilliseconds;
                    if (!process.WaitForExit(timeoutMilliseconds))
                    {
                        try
                        {
                            process.Kill();
                        }
                        catch
                        {
                        }
                        throw new TimeoutException("ONYX bridge timed out after " + timeoutMilliseconds + " ms.");
                    }

                    process.WaitForExit();

                    var outputText = stdout.ToString();
                    var errorText = stderr.ToString();
                    if (CrashLogger.IsEnabled)
                    {
                        CrashLogger.Log("[ONYX] command=" + command + " exit=" + process.ExitCode + " stdout=" + outputText.Trim() + " stderr=" + errorText.Trim());
                    }

                    if (process.ExitCode != 0)
                    {
                        throw new InvalidOperationException("ONYX bridge failed with exit code " + process.ExitCode + ": " + TrimProcessText(errorText, outputText));
                    }

                    return outputText;
                }
            }
        }

        private static void RunMirzUnlockPipeline(string archivePath)
        {
            lock (SyncRoot)
            {
                if (!IsAvailable(out var reason))
                {
                    throw new InvalidOperationException(reason);
                }

                var lockRoot = Path.Combine(ResolveOnyxRoot(), "lock1337");
                foreach (var fileName in MirzPayloadFiles)
                {
                    var sourcePath = Path.Combine(lockRoot, fileName);
                    if (!File.Exists(sourcePath))
                    {
                        throw new FileNotFoundException("ONYX MIRZ payload is incomplete: " + fileName, sourcePath);
                    }
                }

                var tempRoot = Path.Combine(Path.GetTempPath(), "rpf-mirz-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempRoot);
                try
                {
                    foreach (var fileName in MirzPayloadFiles)
                    {
                        File.Copy(Path.Combine(lockRoot, fileName), Path.Combine(tempRoot, fileName), true);
                    }

                    File.Copy(
                        Path.Combine(tempRoot, "RageLib.GTA5_open.dll"),
                        Path.Combine(tempRoot, "RageLib.GTA5.dll"),
                        true);

                    ReplaceAsciiMarkerInPlace(archivePath, "mirz><;;", "mirz1234");
                    RunMirzHelper(Path.Combine(tempRoot, "open.exe"), archivePath, tempRoot, MirzOpenRunMilliseconds);
                    CompleteMirzUnlockWithRageLib(archivePath, ResolveOnyxRoot());

                    if (CrashLogger.IsEnabled)
                    {
                        CrashLogger.Log("[ONYX] direct MIRZ pipeline completed: " + archivePath);
                    }
                }
                finally
                {
                    TryDeleteDirectory(tempRoot);
                }
            }
        }

        private static void CompleteMirzUnlockWithRageLib(string archivePath, string onyxRoot)
        {
            var libRoot = Path.Combine(onyxRoot, "lib");
            var keysRoot = Path.Combine(onyxRoot, "keys");
            EnsureCodeWalkerDecryptionKeys(keysRoot);
            var encryptedEntries = FindMisflaggedNgEntries(archivePath);
            var rageLibPath = Path.Combine(libRoot, "RageLib.dll");
            var rageGtaPath = Path.Combine(libRoot, "RageLib.GTA5.dll");
            if (!File.Exists(rageLibPath) || !File.Exists(rageGtaPath))
            {
                throw new FileNotFoundException("ONYX RageLib payload is incomplete.", rageGtaPath);
            }

            Assembly.LoadFrom(rageLibPath);
            var gtaAssembly = Assembly.LoadFrom(rageGtaPath);
            LoadRageLibKeys(gtaAssembly, keysRoot);

            var wrapperType = gtaAssembly.GetType("RageLib.GTA5.ArchiveWrappers.RageArchiveWrapper7", true);
            var openMethod = wrapperType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(method =>
                {
                    var parameters = method.GetParameters();
                    return method.Name == "Open" && parameters.Length == 1 && parameters[0].ParameterType == typeof(string);
                });
            if (openMethod == null)
            {
                throw new MissingMethodException(wrapperType.FullName, "Open(string)");
            }

            object wrapper = null;
            try
            {
                wrapper = openMethod.Invoke(null, new object[] { archivePath });
                if (wrapper == null) throw new InvalidOperationException("RageLib did not open the RPF archive.");

                var root = wrapperType.GetProperty("Root", BindingFlags.Public | BindingFlags.Instance)?.GetValue(wrapper, null);
                if (root == null) throw new InvalidOperationException("RageLib RPF root is missing.");

                RepairRageDirectory(root, string.Empty, encryptedEntries);

                var archiveField = wrapperType.GetField("archive_", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var archive = archiveField?.GetValue(wrapper);
                var protectedProperty = archive?.GetType().GetProperty("IsProtected", BindingFlags.Public | BindingFlags.Instance);
                if (protectedProperty?.CanWrite == true)
                {
                    protectedProperty.SetValue(archive, false, null);
                }

                wrapperType.GetMethod("Flush", BindingFlags.Public | BindingFlags.Instance)?.Invoke(wrapper, null);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                throw new InvalidOperationException("RageLib MIRZ cleanup failed: " + ex.InnerException.Message, ex.InnerException);
            }
            finally
            {
                (wrapper as IDisposable)?.Dispose();
            }

            // Some MIRZ variants keep the entry table unreadable until RageLib removes the
            // protection marker. In that state the first CodeWalker probe cannot discover
            // misflagged NG payloads. Probe once more after the structural cleanup and apply
            // the recovered flags in a second RageLib pass when necessary.
            if (encryptedEntries.Count == 0)
            {
                var recoveredEntries = FindMisflaggedNgEntries(archivePath);
                if (recoveredEntries.Count > 0)
                {
                    CompleteMirzUnlockWithRageLib(archivePath, onyxRoot);
                }
            }
        }

        private static void EnsureCodeWalkerDecryptionKeys(string keysRoot)
        {
            if (GTA5Keys.PC_AES_KEY != null &&
                GTA5Keys.PC_NG_KEYS != null &&
                GTA5Keys.PC_NG_DECRYPT_TABLES != null &&
                GTA5Keys.PC_LUT != null)
            {
                return;
            }

            var aesPath = Path.Combine(keysRoot, "gtav_aes_key.dat");
            var ngKeysPath = Path.Combine(keysRoot, "gtav_ng_key.dat");
            var decryptTablesPath = Path.Combine(keysRoot, "gtav_ng_decrypt_tables.dat");
            var lutPath = Path.Combine(keysRoot, "gtav_hash_lut.dat");
            var requiredPaths = new[] { aesPath, ngKeysPath, decryptTablesPath, lutPath };
            var missingPath = requiredPaths.FirstOrDefault(path => !File.Exists(path));
            if (missingPath != null)
            {
                throw new FileNotFoundException("ONYX decryption keys are incomplete.", missingPath);
            }

            // The unlocker can run before the GTA cache is initialized (and without a
            // configured game folder), so its NG probe must initialize decryption itself.
            GTA5Keys.PC_AES_KEY = File.ReadAllBytes(aesPath);
            GTA5Keys.PC_NG_KEYS = CryptoIO.ReadNgKeys(ngKeysPath);
            GTA5Keys.PC_NG_DECRYPT_TABLES = CryptoIO.ReadNgTables(decryptTablesPath);
            GTA5Keys.PC_LUT = File.ReadAllBytes(lutPath);
        }

        private static HashSet<string> FindMisflaggedNgEntries(string archivePath)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var archive = new RpfFile(archivePath, Path.GetFileName(archivePath));
            archive.ScanStructure(null, _ => { });
            if (archive.Root == null || archive.LastException != null) return result;

            foreach (var entry in (archive.AllEntries ?? new List<RpfEntry>()).OfType<RpfBinaryFileEntry>())
            {
                if (!ReferenceEquals(entry.File, archive)) continue;
                if (entry.IsEncrypted || (entry.NameLower?.EndsWith(".rpf") ?? false)) continue;
                if (archive.ExtractFile(entry) != null) continue;

                entry.IsEncrypted = true;
                try
                {
                    var data = archive.ExtractFile(entry);
                    if (data != null && (entry.FileUncompressedSize == 0 || data.LongLength == entry.FileUncompressedSize))
                    {
                        result.Add(NormalizeArchiveEntryPath(entry.Path, archive.Name));
                    }
                }
                finally
                {
                    entry.IsEncrypted = false;
                }
            }

            return result;
        }

        private static void LoadRageLibKeys(Assembly gtaAssembly, string keysRoot)
        {
            var constantsType = gtaAssembly.GetType("RageLib.GTA5.Cryptography.GTA5Constants", true);
            var loadMethod = constantsType.GetMethod("LoadFromPath", BindingFlags.Public | BindingFlags.Static);
            if (loadMethod == null)
            {
                throw new MissingMethodException(constantsType.FullName, "LoadFromPath");
            }

            try
            {
                loadMethod.Invoke(null, new object[] { keysRoot });
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                throw new InvalidOperationException("Unable to load ONYX RageLib keys: " + ex.InnerException.Message, ex.InnerException);
            }
        }

        private static void RepairRageDirectory(object directory, string relativePath, HashSet<string> encryptedEntries)
        {
            var directoryType = directory.GetType();
            var getFiles = directoryType.GetMethod("GetFiles", BindingFlags.Public | BindingFlags.Instance);
            var deleteFile = directoryType.GetMethod("DeleteFile", BindingFlags.Public | BindingFlags.Instance);
            var files = (getFiles?.Invoke(directory, null) as System.Collections.IEnumerable)?.Cast<object>().ToArray()
                ?? Array.Empty<object>();

            foreach (var file in files)
            {
                var fileType = file.GetType();
                var name = fileType.GetProperty("Name", BindingFlags.Public | BindingFlags.Instance)?.GetValue(file, null) as string;
                if (string.IsNullOrWhiteSpace(name)) continue;

                if (string.Equals(name, "mirz.meta", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "mirz1234", StringComparison.OrdinalIgnoreCase))
                {
                    deleteFile?.Invoke(directory, new[] { file });
                    continue;
                }

                var path = NormalizeArchiveEntryPath(Path.Combine(relativePath, name), null);
                if (!encryptedEntries.Contains(path)) continue;
                var encryptedProperty = fileType.GetProperty("IsEncrypted", BindingFlags.Public | BindingFlags.Instance);
                if (encryptedProperty?.CanWrite == true)
                {
                    encryptedProperty.SetValue(file, true, null);
                }
            }

            var getDirectories = directoryType.GetMethod("GetDirectories", BindingFlags.Public | BindingFlags.Instance);
            var directories = (getDirectories?.Invoke(directory, null) as System.Collections.IEnumerable)?.Cast<object>().ToArray()
                ?? Array.Empty<object>();
            foreach (var child in directories)
            {
                var name = child.GetType().GetProperty("Name", BindingFlags.Public | BindingFlags.Instance)?.GetValue(child, null) as string;
                if (string.IsNullOrWhiteSpace(name)) continue;
                RepairRageDirectory(child, Path.Combine(relativePath, name), encryptedEntries);
            }
        }

        private static string NormalizeArchiveEntryPath(string path, string archiveName)
        {
            var normalized = (path ?? string.Empty).Replace('/', '\\').TrimStart('\\');
            if (!string.IsNullOrWhiteSpace(archiveName))
            {
                var prefix = archiveName.TrimEnd('\\') + "\\";
                if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    normalized = normalized.Substring(prefix.Length);
                }
            }

            return normalized;
        }

        private static void RunMirzHelper(string executablePath, string archivePath, string workingDirectory, int runMilliseconds)
        {
            using (var process = new Process())
            {
                process.StartInfo = new ProcessStartInfo
                {
                    FileName = executablePath,
                    Arguments = QuoteArgument(archivePath),
                    WorkingDirectory = workingDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                if (!process.Start())
                {
                    throw new InvalidOperationException("Failed to start ONYX MIRZ helper: " + Path.GetFileName(executablePath));
                }

                if (!process.WaitForExit(runMilliseconds))
                {
                    process.Kill();
                    if (!process.WaitForExit(5000))
                    {
                        throw new TimeoutException(Path.GetFileName(executablePath) + " could not be stopped.");
                    }
                }

                Thread.Sleep(100);
            }
        }

        private static int ReplaceAsciiMarkerInPlace(string filePath, string oldValue, string newValue)
        {
            var oldBytes = Encoding.ASCII.GetBytes(oldValue);
            var newBytes = Encoding.ASCII.GetBytes(newValue);
            if (oldBytes.Length != newBytes.Length)
            {
                throw new InvalidOperationException("ONYX marker replacement must preserve file length.");
            }

            var replacements = 0;
            var buffer = new byte[(1024 * 1024) + oldBytes.Length - 1];
            using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                long scanPosition = 0;
                while (scanPosition < stream.Length)
                {
                    stream.Position = scanPosition;
                    var bytesRead = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, stream.Length - scanPosition));
                    if (bytesRead <= 0) break;

                    var lastStart = bytesRead - oldBytes.Length;
                    for (var i = 0; i <= lastStart; i++)
                    {
                        var matches = true;
                        for (var j = 0; j < oldBytes.Length; j++)
                        {
                            if (buffer[i + j] == oldBytes[j]) continue;
                            matches = false;
                            break;
                        }

                        if (!matches) continue;
                        stream.Position = scanPosition + i;
                        stream.Write(newBytes, 0, newBytes.Length);
                        replacements++;
                        i += oldBytes.Length - 1;
                    }

                    if (bytesRead < buffer.Length) break;
                    scanPosition += bytesRead - (oldBytes.Length - 1);
                }

                stream.Flush(true);
            }

            return replacements;
        }

        private static void TryDeleteDirectory(string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath)) return;
            try
            {
                Directory.Delete(directoryPath, true);
            }
            catch (Exception ex)
            {
                if (CrashLogger.IsEnabled)
                {
                    CrashLogger.Log("[ONYX] failed to clean MIRZ temp directory: " + directoryPath + " | " + ex.Message);
                }
            }
        }

        private static OnyxProtectionAnalysisResult ParseAnalysisResult(string output)
        {
            var mapped = new OnyxProtectionAnalysisResult();
            if (string.IsNullOrWhiteSpace(output)) return mapped;

            foreach (var rawLine in output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = rawLine.IndexOf('=');
                if (separator <= 0) continue;

                var key = rawLine.Substring(0, separator);
                var value = rawLine.Substring(separator + 1);
                switch (key)
                {
                    case "IsProtected":
                        mapped.IsProtected = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
                        break;
                    case "ProtectionType":
                        mapped.ProtectionType = value;
                        break;
                    case "ProtectionTypeName":
                        mapped.ProtectionTypeName = DecodeBridgeValue(value);
                        break;
                    case "Log":
                        mapped.LogMessages.Add(DecodeBridgeValue(value));
                        break;
                    case "InvalidDirectoryName":
                        mapped.InvalidDirectoryNames.Add(DecodeBridgeValue(value));
                        break;
                    case "InvalidFileName":
                        mapped.InvalidFileNames.Add(DecodeBridgeValue(value));
                        break;
                }
            }

            return mapped;
        }

        private static string ResolveOnyxRoot()
        {
            var cursor = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (cursor != null)
            {
                var candidate = Path.Combine(cursor.FullName, "onyx-rpf-utility");
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
                cursor = cursor.Parent;
            }

            var workCandidate = Path.Combine(Directory.GetCurrentDirectory(), "onyx-rpf-utility");
            if (Directory.Exists(workCandidate))
            {
                return workCandidate;
            }

            var repoCandidate = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", "..", "CODEWALKER-main", "PortableAssets", "onyx-rpf-utility"));
            if (Directory.Exists(repoCandidate))
            {
                return repoCandidate;
            }

            return Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", "..", "ArchiveTool"));
        }

        private static string DecodeBridgeValue(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            try
            {
                return Encoding.UTF8.GetString(Convert.FromBase64String(value));
            }
            catch
            {
                return value;
            }
        }

        private static string TrimProcessText(string primary, string fallback)
        {
            var text = string.IsNullOrWhiteSpace(primary) ? fallback : primary;
            text = (text ?? string.Empty).Trim();
            if (text.Length <= 2000) return text;
            return text.Substring(0, 2000) + "...";
        }

        private static string QuoteArgument(string value)
        {
            if (value == null) return "\"\"";
            return "\"" + value.Replace("\"", "\\\"") + "\"";
        }

        private static void ValidateArchivePath(string archivePath)
        {
            if (string.IsNullOrWhiteSpace(archivePath))
            {
                throw new ArgumentException("Archive path is empty.", nameof(archivePath));
            }

            if (!archivePath.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("RPF Unlocker works only with .rpf files.");
            }

            if (!File.Exists(archivePath))
            {
                throw new FileNotFoundException("RPF archive not found.", archivePath);
            }
        }

    }
}
