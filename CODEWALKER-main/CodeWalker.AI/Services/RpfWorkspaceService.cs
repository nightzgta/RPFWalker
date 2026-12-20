// CodeWalker.AI/Services/RpfWorkspaceService.cs
using CodeWalker.AI.Security;
using CodeWalker.GameFiles;
using CodeWalker.ModernArchiveTools;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.AI.Services
{
    public sealed class OpenArchiveHandle
    {
        public string ArchivePath { get; init; }
        public string Name { get; init; }
        public RpfFile Rpf { get; set; }
        public DateTime OpenedUtc { get; init; } = DateTime.UtcNow;
        public long FileSizeBytes { get; set; }
        public DateTime LastWriteUtc { get; set; }
    }

    public sealed class ArchiveInfoDto
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public long FileSizeBytes { get; set; }
        public uint Version { get; set; }
        public string Encryption { get; set; }
        public bool IsAesEncrypted { get; set; }
        public bool IsWritableEncryption { get; set; }
        public uint EntryCount { get; set; }
        public int FileCount { get; set; }
        public int FolderCount { get; set; }
        public int ResourceCount { get; set; }
        public int BinaryCount { get; set; }
        public int GrandTotalRpfCount { get; set; }
        public int GrandTotalFileCount { get; set; }
        public int GrandTotalFolderCount { get; set; }
        public List<string> NestedArchives { get; set; } = new List<string>();
        public string LastError { get; set; }
    }

    public sealed class ArchiveEntryDto
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public string RelativePath { get; set; }
        public string EntryKind { get; set; } // directory, resource, binary, nested_rpf
        public string Extension { get; set; }
        public long SizeBytes { get; set; }
        public long UncompressedSizeBytes { get; set; }
        public bool IsEncrypted { get; set; }
        public uint? ResourceVersion { get; set; }
        public int? SystemSizeBytes { get; set; }
        public int? GraphicsSizeBytes { get; set; }
        public string OwnerArchivePath { get; set; }
        public int DirectoryChildCount { get; set; }
    }

    public sealed class DirectoryListingDto
    {
        public string ArchivePath { get; set; }
        public string DirectoryPath { get; set; }
        public int TotalDirectories { get; set; }
        public int TotalFiles { get; set; }
        public bool Truncated { get; set; }
        public List<ArchiveEntryDto> Directories { get; set; } = new List<ArchiveEntryDto>();
        public List<ArchiveEntryDto> Files { get; set; } = new List<ArchiveEntryDto>();
    }

    public sealed class ArchiveSearchResultDto
    {
        public string ArchivePath { get; set; }
        public string Query { get; set; }
        public string ExtensionFilter { get; set; }
        public int TotalMatches { get; set; }
        public bool Truncated { get; set; }
        public List<ArchiveEntryDto> Matches { get; set; } = new List<ArchiveEntryDto>();
    }

    public sealed class ArchiveExtractionResultDto
    {
        public string ArchivePath { get; set; }
        public string OutputDirectory { get; set; }
        public int MatchedCount { get; set; }
        public int ExtractedCount { get; set; }
        public long TotalBytesWritten { get; set; }
        public List<string> WrittenFiles { get; set; } = new List<string>();
        public List<string> Errors { get; set; } = new List<string>();
    }

    public sealed class ArchiveComparisonDto
    {
        public string LeftArchivePath { get; set; }
        public string RightArchivePath { get; set; }
        public int LeftEntryCount { get; set; }
        public int RightEntryCount { get; set; }
        public int IdenticalCount { get; set; }
        public List<ArchiveDiffItemDto> AddedInRight { get; set; } = new List<ArchiveDiffItemDto>();
        public List<ArchiveDiffItemDto> RemovedFromLeft { get; set; } = new List<ArchiveDiffItemDto>();
        public List<ArchiveDiffItemDto> Modified { get; set; } = new List<ArchiveDiffItemDto>();
    }

    public sealed class ArchiveDiffItemDto
    {
        public string Path { get; set; }
        public string Kind { get; set; }
        public long? LeftSizeBytes { get; set; }
        public long? RightSizeBytes { get; set; }
        public long SizeDeltaBytes { get; set; }
        public string LeftSha256 { get; set; }
        public string RightSha256 { get; set; }
    }

    public sealed class ArchiveAnalysisDto
    {
        public ArchiveInfoDto Info { get; set; }
        public long TotalLogicalFileBytes { get; set; }
        public long DefragmentedEstimateBytes { get; set; }
        public long ReclaimableBytes { get; set; }
        public Dictionary<string, int> ExtensionCounts { get; set; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, long> ExtensionBytes { get; set; } = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> CategoryCounts { get; set; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> EncryptionCounts { get; set; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public List<ArchiveEntryDto> LargestFiles { get; set; } = new List<ArchiveEntryDto>();
        public List<string> Warnings { get; set; } = new List<string>();
    }

    public sealed class ArchiveValidationResultDto
    {
        public string ArchivePath { get; set; }
        public bool IsValid { get; set; }
        public string Encryption { get; set; }
        public int ArchivesScanned { get; set; }
        public int EntriesChecked { get; set; }
        public int PayloadsSampled { get; set; }
        public long SampledBytes { get; set; }
        public List<string> Errors { get; set; } = new List<string>();
        public List<string> Warnings { get; set; } = new List<string>();
    }

    public sealed class BackupMetadataDto
    {
        public string BackupId { get; set; }
        public string SourceArchivePath { get; set; }
        public string BackupFilePath { get; set; }
        public string ManifestPath { get; set; }
        public long SizeBytes { get; set; }
        public string Sha256 { get; set; }
        public DateTime CreatedUtc { get; set; }
        public string Reason { get; set; }
    }

    /// <summary>
    /// Thread-safe, per-archive lock coordinator preventing conflicting concurrent writes to the same archive.
    /// </summary>
    public sealed class ArchiveWriteCoordinator
    {
        private readonly ConcurrentDictionary<string, SemaphoreSlim> locks = new(StringComparer.OrdinalIgnoreCase);

        public async Task<IDisposable> AcquireWriteLockAsync(string archivePath, CancellationToken ct = default)
        {
            var key = Path.GetFullPath(archivePath);
            var sem = locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
            await sem.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var fileLock = await AcquireCrossProcessLockAsync(key, ct).ConfigureAwait(false);
                return new Releaser(sem, fileLock);
            }
            catch
            {
                sem.Release();
                throw;
            }
        }

        /// <summary>
        /// Multiple RPF Walker windows can serve independent clients. The per-process semaphore
        /// cannot protect an archive opened in two windows, so writers also hold an exclusive
        /// lock file (per archive, in %TEMP%) released by the OS even if the process dies.
        /// </summary>
        private static async Task<FileStream> AcquireCrossProcessLockAsync(string fullPath, CancellationToken ct)
        {
            string lockPath;
            try
            {
                var dir = Path.Combine(Path.GetTempPath(), "RPFWalker", "locks");
                Directory.CreateDirectory(dir);
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullPath.ToUpperInvariant())))[..32];
                lockPath = Path.Combine(dir, hash + ".lock");
            }
            catch
            {
                return null; // temp folder unusable: fall back to in-process locking only
            }

            var denied = 0;
            for (var attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var fs = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                    try
                    {
                        var info = Encoding.UTF8.GetBytes($"{Environment.ProcessId} {fullPath}");
                        fs.SetLength(0);
                        fs.Write(info, 0, info.Length);
                        fs.Flush();
                    }
                    catch
                    {
                    }
                    return fs;
                }
                catch (IOException)
                {
                    // Another process is writing this archive: wait for it (cancellable).
                    await Task.Delay(Math.Min(1000, 100 + attempt * 50), ct).ConfigureAwait(false);
                }
                catch (UnauthorizedAccessException)
                {
                    // Usually the previous holder's DeleteOnClose is still pending; only give up on a lock file
                    // that stays inaccessible (ACL problem), falling back to in-process locking.
                    if (++denied > 50) return null;
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
            }
        }

        private sealed class Releaser : IDisposable
        {
            private SemaphoreSlim sem;
            private FileStream fileLock;
            public Releaser(SemaphoreSlim sem, FileStream fileLock)
            {
                this.sem = sem;
                this.fileLock = fileLock;
            }

            public void Dispose()
            {
                try { Interlocked.Exchange(ref fileLock, null)?.Dispose(); } catch { }
                Interlocked.Exchange(ref sem, null)?.Release();
            }
        }
    }

    /// <summary>
    /// Real RPF7 workspace service built directly on CodeWalker.Core.RpfFile.
    /// Handles opening, listing, searching, extracting, comparing, analyzing, validating,
    /// backing up, restoring, and safely mutating archives.
    /// </summary>
    public sealed class RpfWorkspaceService
    {
        private readonly McpSecurityPolicy security;
        private readonly PendingConfirmationManager confirmations;
        private readonly OperationLogService opLog;
        private readonly ArchiveWriteCoordinator writeCoordinator;
        private readonly ConcurrentDictionary<string, OpenArchiveHandle> openArchives = new(StringComparer.OrdinalIgnoreCase);
        private string activeArchivePath;
        private string gtaPath;
        private bool gtaGen9;

        public RpfWorkspaceService(
            McpSecurityPolicy security,
            PendingConfirmationManager confirmations,
            OperationLogService opLog,
            ArchiveWriteCoordinator writeCoordinator = null)
        {
            this.security = security ?? throw new ArgumentNullException(nameof(security));
            this.confirmations = confirmations ?? throw new ArgumentNullException(nameof(confirmations));
            this.opLog = opLog ?? throw new ArgumentNullException(nameof(opLog));
            this.writeCoordinator = writeCoordinator ?? new ArchiveWriteCoordinator();
        }

        public ArchiveWriteCoordinator WriteCoordinator => writeCoordinator;
        public string ActiveArchivePath => activeArchivePath;
        public string GtaPath => gtaPath;
        public bool GtaGen9 => gtaGen9;

        /// <summary>Stores the GTA folder/generation without loading keys (they load lazily on first use).</summary>
        public void SetGtaContext(string path, bool isGen9)
        {
            gtaPath = string.IsNullOrWhiteSpace(path) ? null : path;
            gtaGen9 = isGen9;
        }

        public void ConfigureGtaContext(string path, bool isGen9)
        {
            gtaPath = path;
            gtaGen9 = isGen9;
            RpfKeyInitializer.EnsureLoaded(gtaPath, gtaGen9, out _, out _);
        }

        public IReadOnlyList<string> GetOpenArchivePaths() =>
            openArchives.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();

        public IReadOnlyList<ArchiveInfoDto> ListOpenArchives()
        {
            var list = new List<ArchiveInfoDto>();
            foreach (var handle in openArchives.Values.OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(BuildArchiveInfo(handle.Rpf, handle.ArchivePath));
            }
            return list;
        }

        public Task<ArchiveInfoDto> OpenArchiveAsync(string archivePath, CancellationToken ct = default)
        {
            var fullPath = security.ValidateFileSystemPath(archivePath, mustExist: true);
            if (!fullPath.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Target file is not an .rpf archive: " + fullPath);

            return Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                RpfKeyInitializer.EnsureLoaded(gtaPath, gtaGen9, out _, out _);
                var rpf = LoadAndScanRpf(fullPath, ct);
                var fi = new FileInfo(fullPath);
                var handle = new OpenArchiveHandle
                {
                    ArchivePath = fullPath,
                    Name = Path.GetFileName(fullPath),
                    Rpf = rpf,
                    FileSizeBytes = fi.Length,
                    LastWriteUtc = fi.LastWriteTimeUtc
                };
                openArchives[fullPath] = handle;
                activeArchivePath = fullPath;
                return BuildArchiveInfo(rpf, fullPath);
            }, ct);
        }

        public bool CloseArchive(string archivePath)
        {
            if (string.IsNullOrWhiteSpace(archivePath))
            {
                archivePath = activeArchivePath;
            }
            if (string.IsNullOrWhiteSpace(archivePath)) return false;

            var fullPath = Path.GetFullPath(archivePath);
            var removed = openArchives.TryRemove(fullPath, out _);
            if (removed && string.Equals(activeArchivePath, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                activeArchivePath = openArchives.Keys.FirstOrDefault();
            }
            return removed;
        }

        public async Task<RpfFile> EnsureArchiveOpenAsync(string archivePath, CancellationToken ct = default)
        {
            var target = string.IsNullOrWhiteSpace(archivePath) ? activeArchivePath : archivePath;
            if (string.IsNullOrWhiteSpace(target))
                throw new InvalidOperationException("No RPF archive is open or specified. Open an archive first with rpf_open_archive.");

            var fullPath = security.ValidateFileSystemPath(target, mustExist: true);
            if (openArchives.TryGetValue(fullPath, out var existing))
            {
                var fi = new FileInfo(fullPath);
                if (fi.Exists && fi.Length == existing.FileSizeBytes && fi.LastWriteTimeUtc == existing.LastWriteUtc)
                {
                    activeArchivePath = fullPath;
                    return existing.Rpf;
                }
            }

            await OpenArchiveAsync(fullPath, ct).ConfigureAwait(false);
            return openArchives[fullPath].Rpf;
        }

        public async Task<ArchiveInfoDto> GetArchiveInfoAsync(string archivePath, CancellationToken ct = default)
        {
            var rpf = await EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);
            return BuildArchiveInfo(rpf, rpf.GetPhysicalFilePath());
        }

        public async Task<DirectoryListingDto> ListDirectoryAsync(string archivePath, string directoryPath = null, bool recursive = false, int maxEntries = 0, CancellationToken ct = default)
        {
            var rpf = await EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);
            var physicalPath = rpf.GetPhysicalFilePath();
            var limit = maxEntries > 0 ? Math.Min(maxEntries, security.MaxEntriesPerListing) : security.MaxEntriesPerListing;

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var dir = ResolveDirectory(rpf, directoryPath);
                if (dir == null)
                    throw new DirectoryNotFoundException("Directory not found in RPF: " + (directoryPath ?? "/"));

                var childMap = BuildChildArchiveMap(rpf);
                var result = new DirectoryListingDto
                {
                    ArchivePath = physicalPath,
                    DirectoryPath = NormalizeRelative(rpf, dir.Path)
                };

                if (!recursive)
                {
                    foreach (var sub in dir.Directories ?? Enumerable.Empty<RpfDirectoryEntry>())
                    {
                        ct.ThrowIfCancellationRequested();
                        result.TotalDirectories++;
                        if (result.Directories.Count < limit)
                            result.Directories.Add(ToEntryDto(rpf, sub, childMap));
                        else
                            result.Truncated = true;
                    }
                    foreach (var file in dir.Files ?? Enumerable.Empty<RpfFileEntry>())
                    {
                        ct.ThrowIfCancellationRequested();
                        result.TotalFiles++;
                        if (result.Files.Count < limit)
                            result.Files.Add(ToEntryDto(rpf, file, childMap));
                        else
                            result.Truncated = true;
                    }
                }
                else
                {
                    var stack = new Stack<RpfDirectoryEntry>();
                    stack.Push(dir);
                    while (stack.Count > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        var cur = stack.Pop();
                        foreach (var sub in cur.Directories ?? Enumerable.Empty<RpfDirectoryEntry>())
                        {
                            result.TotalDirectories++;
                            if (result.Directories.Count < limit)
                                result.Directories.Add(ToEntryDto(rpf, sub, childMap));
                            else
                                result.Truncated = true;
                            stack.Push(sub);
                        }
                        foreach (var file in cur.Files ?? Enumerable.Empty<RpfFileEntry>())
                        {
                            result.TotalFiles++;
                            if (result.Files.Count < limit)
                                result.Files.Add(ToEntryDto(rpf, file, childMap));
                            else
                                result.Truncated = true;

                            if (childMap.TryGetValue(file, out var nested) && nested.Root != null)
                            {
                                stack.Push(nested.Root);
                            }
                        }
                    }
                }

                return result;
            }, ct).ConfigureAwait(false);
        }

        public async Task<ArchiveSearchResultDto> SearchFilesAsync(
            string archivePath,
            string query = null,
            string extension = null,
            string pathFilter = null,
            long? minSize = null,
            long? maxSize = null,
            int maxResults = 250,
            CancellationToken ct = default)
        {
            var rpf = await EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);
            var physicalPath = rpf.GetPhysicalFilePath();
            var limit = Math.Clamp(maxResults <= 0 ? 250 : maxResults, 1, security.MaxSearchResults);
            var normalizedExt = NormalizeExtensionFilter(extension);
            var regex = BuildOptionalWildcardRegex(query);

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var childMap = BuildChildArchiveMap(rpf);
                var result = new ArchiveSearchResultDto
                {
                    ArchivePath = physicalPath,
                    Query = query ?? string.Empty,
                    ExtensionFilter = normalizedExt ?? string.Empty
                };

                foreach (var entry in EnumerateAllFileEntries(rpf))
                {
                    ct.ThrowIfCancellationRequested();
                    var name = entry.Name ?? string.Empty;
                    var path = entry.Path ?? name;
                    var size = entry.GetFileSize();

                    if (normalizedExt != null && !name.EndsWith(normalizedExt, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!string.IsNullOrWhiteSpace(pathFilter) &&
                        path.IndexOf(pathFilter, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;

                    if (minSize.HasValue && size < minSize.Value) continue;
                    if (maxSize.HasValue && size > maxSize.Value) continue;

                    if (!string.IsNullOrWhiteSpace(query))
                    {
                        var matched = regex != null
                            ? (regex.IsMatch(name) || regex.IsMatch(path))
                            : (name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                               path.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);
                        if (!matched) continue;
                    }

                    result.TotalMatches++;
                    if (result.Matches.Count < limit)
                        result.Matches.Add(ToEntryDto(rpf, entry, childMap));
                    else
                        result.Truncated = true;
                }

                return result;
            }, ct).ConfigureAwait(false);
        }

        public async Task<ArchiveEntryDto> GetEntryInfoAsync(string archivePath, string entryPath, CancellationToken ct = default)
        {
            var rpf = await EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);
            var safeEntry = McpSecurityPolicy.ValidateArchiveEntryPath(entryPath, allowEmpty: false);

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var entry = FindEntry(rpf, safeEntry);
                if (entry == null)
                    throw new FileNotFoundException("RPF entry not found: " + safeEntry);
                return ToEntryDto(rpf, entry, BuildChildArchiveMap(rpf));
            }, ct).ConfigureAwait(false);
        }

        public async Task<(RpfFileEntry Entry, byte[] RawDecompressedBytes, byte[] PackedBytes)> ReadEntryBytesAsync(
            string archivePath,
            string entryPath,
            bool includeResourceHeader = false,
            CancellationToken ct = default)
        {
            var rpf = await EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);
            var safeEntry = McpSecurityPolicy.ValidateArchiveEntryPath(entryPath, allowEmpty: false);

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var entry = FindEntry(rpf, safeEntry) as RpfFileEntry
                    ?? throw new FileNotFoundException("RPF file entry not found: " + safeEntry);

                if (entry.GetFileSize() > security.MaxInspectionFileBytes)
                    throw new InvalidOperationException(
                        $"Entry '{entry.Path}' ({entry.GetFileSize():N0} bytes) exceeds inspection cap ({security.MaxInspectionFileBytes:N0} bytes).");

                var owner = entry.File ?? rpf;
                var data = owner.ExtractFile(entry);
                if (data == null)
                    throw new InvalidDataException("Failed to extract entry data: " + (owner.LastError ?? entry.Path));

                byte[] packed = null;
                if (includeResourceHeader)
                {
                    if (entry is RpfResourceFileEntry re)
                    {
                        packed = ResourceBuilder.AddResourceHeader(re, ResourceBuilder.Compress(data));
                    }
                    else
                    {
                        packed = data;
                    }
                }

                return (entry, data, packed);
            }, ct).ConfigureAwait(false);
        }

        public async Task<ArchiveExtractionResultDto> ExtractFileAsync(
            string archivePath,
            string entryPath,
            string outputDirectory,
            bool rawMode = false,
            CancellationToken ct = default)
        {
            var rpf = await EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);
            var safeEntry = McpSecurityPolicy.ValidateArchiveEntryPath(entryPath, allowEmpty: false);
            var safeOutDir = security.ValidateFileSystemPath(outputDirectory, mustExist: false, expectDirectory: true);

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var entry = FindEntry(rpf, safeEntry) as RpfFileEntry
                    ?? throw new FileNotFoundException("RPF file entry not found: " + safeEntry);

                Directory.CreateDirectory(safeOutDir);
                var result = new ArchiveExtractionResultDto
                {
                    ArchivePath = rpf.GetPhysicalFilePath(),
                    OutputDirectory = safeOutDir,
                    MatchedCount = 1
                };

                ExtractSingleEntry(rpf, entry, safeOutDir, rawMode, result, security.MaxExtractBytes, streamedBudget: long.MaxValue);
                return result;
            }, ct).ConfigureAwait(false);
        }

        public async Task<ArchiveExtractionResultDto> ExtractDirectoryAsync(
            string archivePath,
            string directoryPath,
            string outputDirectory,
            bool rawMode = false,
            CancellationToken ct = default)
        {
            var rpf = await EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);
            var safeOutDir = security.ValidateFileSystemPath(outputDirectory, mustExist: false, expectDirectory: true);

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var dir = ResolveDirectory(rpf, directoryPath)
                    ?? throw new DirectoryNotFoundException("RPF directory not found: " + (directoryPath ?? "/"));

                Directory.CreateDirectory(safeOutDir);
                var files = new List<RpfFileEntry>();
                CollectDirectoryFiles(dir, files, ct);

                if (files.Count > security.MaxExtractFileCount)
                    throw new InvalidOperationException(
                        $"Directory contains {files.Count} files, exceeding extraction limit of {security.MaxExtractFileCount}.");

                var result = new ArchiveExtractionResultDto
                {
                    ArchivePath = rpf.GetPhysicalFilePath(),
                    OutputDirectory = safeOutDir,
                    MatchedCount = files.Count
                };

                foreach (var fe in files)
                {
                    ct.ThrowIfCancellationRequested();
                    if (result.TotalBytesWritten > security.MaxExtractBytes)
                    {
                        result.Errors.Add($"Stopped extraction: byte limit {security.MaxExtractBytes:N0} exceeded.");
                        break;
                    }
                    var remaining = security.MaxExtractBytes - result.TotalBytesWritten;
                    ExtractSingleEntry(rpf, fe, safeOutDir, rawMode, result, remaining, remaining);
                }

                return result;
            }, ct).ConfigureAwait(false);
        }

        public async Task<ArchiveComparisonDto> CompareArchivesAsync(
            string leftArchivePath,
            string rightArchivePath,
            bool computeContentHashes = false,
            string pathFilter = null,
            CancellationToken ct = default)
        {
            var leftRpf = await EnsureArchiveOpenAsync(leftArchivePath, ct).ConfigureAwait(false);
            var rightRpf = await EnsureArchiveOpenAsync(rightArchivePath, ct).ConfigureAwait(false);

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var leftEntries = EnumerateAllFileEntries(leftRpf)
                    .Where(e => string.IsNullOrWhiteSpace(pathFilter) || (e.Path ?? e.Name).IndexOf(pathFilter, StringComparison.OrdinalIgnoreCase) >= 0)
                    .GroupBy(e => NormalizeRelative(leftRpf, e.Path), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                var rightEntries = EnumerateAllFileEntries(rightRpf)
                    .Where(e => string.IsNullOrWhiteSpace(pathFilter) || (e.Path ?? e.Name).IndexOf(pathFilter, StringComparison.OrdinalIgnoreCase) >= 0)
                    .GroupBy(e => NormalizeRelative(rightRpf, e.Path), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                var dto = new ArchiveComparisonDto
                {
                    LeftArchivePath = leftRpf.GetPhysicalFilePath(),
                    RightArchivePath = rightRpf.GetPhysicalFilePath(),
                    LeftEntryCount = leftEntries.Count,
                    RightEntryCount = rightEntries.Count
                };

                foreach (var kv in rightEntries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!leftEntries.ContainsKey(kv.Key))
                    {
                        dto.AddedInRight.Add(new ArchiveDiffItemDto
                        {
                            Path = kv.Key,
                            Kind = GetEntryKind(kv.Value),
                            RightSizeBytes = kv.Value.GetFileSize(),
                            SizeDeltaBytes = kv.Value.GetFileSize()
                        });
                    }
                }

                foreach (var kv in leftEntries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!rightEntries.TryGetValue(kv.Key, out var rightEntry))
                    {
                        dto.RemovedFromLeft.Add(new ArchiveDiffItemDto
                        {
                            Path = kv.Key,
                            Kind = GetEntryKind(kv.Value),
                            LeftSizeBytes = kv.Value.GetFileSize(),
                            SizeDeltaBytes = -kv.Value.GetFileSize()
                        });
                        continue;
                    }

                    var leftSize = kv.Value.GetFileSize();
                    var rightSize = rightEntry.GetFileSize();
                    string leftHash = null;
                    string rightHash = null;
                    var isDifferent = leftSize != rightSize;

                    if (computeContentHashes && leftSize <= 16L * 1024 * 1024 && rightSize <= 16L * 1024 * 1024)
                    {
                        var lData = (kv.Value.File ?? leftRpf).ExtractFile(kv.Value);
                        var rData = (rightEntry.File ?? rightRpf).ExtractFile(rightEntry);
                        if (lData != null && rData != null)
                        {
                            leftHash = Convert.ToHexString(SHA256.HashData(lData)).ToLowerInvariant();
                            rightHash = Convert.ToHexString(SHA256.HashData(rData)).ToLowerInvariant();
                            isDifferent = !string.Equals(leftHash, rightHash, StringComparison.Ordinal);
                        }
                    }

                    if (isDifferent)
                    {
                        dto.Modified.Add(new ArchiveDiffItemDto
                        {
                            Path = kv.Key,
                            Kind = GetEntryKind(rightEntry),
                            LeftSizeBytes = leftSize,
                            RightSizeBytes = rightSize,
                            SizeDeltaBytes = rightSize - leftSize,
                            LeftSha256 = leftHash,
                            RightSha256 = rightHash
                        });
                    }
                    else
                    {
                        dto.IdenticalCount++;
                    }
                }

                return dto;
            }, ct).ConfigureAwait(false);
        }

        public async Task<ArchiveAnalysisDto> AnalyzeArchiveAsync(string archivePath, int topLargestCount = 15, CancellationToken ct = default)
        {
            var rpf = await EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);
            var physicalPath = rpf.GetPhysicalFilePath();

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var childMap = BuildChildArchiveMap(rpf);
                var info = BuildArchiveInfo(rpf, physicalPath);
                var analysis = new ArchiveAnalysisDto
                {
                    Info = info
                };

                try
                {
                    analysis.DefragmentedEstimateBytes = rpf.GetDefragmentedFileSize(true);
                    analysis.ReclaimableBytes = Math.Max(0, info.FileSizeBytes - analysis.DefragmentedEstimateBytes);
                }
                catch
                {
                    analysis.DefragmentedEstimateBytes = info.FileSizeBytes;
                    analysis.ReclaimableBytes = 0;
                }

                foreach (var archive in EnumerateAllArchives(rpf))
                {
                    var enc = archive.Encryption.ToString();
                    analysis.EncryptionCounts[enc] = analysis.EncryptionCounts.TryGetValue(enc, out var c) ? c + 1 : 1;
                    if (!RpfFile.IsValidEncryption(archive, recursive: false))
                    {
                        analysis.Warnings.Add($"Archive '{archive.Path}' uses encryption '{enc}' which is not directly writable without unlocking.");
                    }
                }

                var allFiles = EnumerateAllFileEntries(rpf).ToList();
                foreach (var fe in allFiles)
                {
                    ct.ThrowIfCancellationRequested();
                    var ext = Path.GetExtension(fe.Name ?? string.Empty).ToLowerInvariant();
                    if (string.IsNullOrEmpty(ext)) ext = "(none)";
                    var size = fe.GetFileSize();
                    analysis.TotalLogicalFileBytes += size;
                    analysis.ExtensionCounts[ext] = analysis.ExtensionCounts.TryGetValue(ext, out var ec) ? ec + 1 : 1;
                    analysis.ExtensionBytes[ext] = analysis.ExtensionBytes.TryGetValue(ext, out var eb) ? eb + size : size;

                    var cat = ClassifyExtensionCategory(ext);
                    analysis.CategoryCounts[cat] = analysis.CategoryCounts.TryGetValue(cat, out var cc) ? cc + 1 : 1;
                }

                analysis.LargestFiles = allFiles
                    .OrderByDescending(f => f.GetFileSize())
                    .Take(Math.Clamp(topLargestCount, 1, 100))
                    .Select(f => ToEntryDto(rpf, f, childMap))
                    .ToList();

                if (analysis.ReclaimableBytes > 1024 * 1024)
                {
                    analysis.Warnings.Add($"Fragmentation detected: ~{analysis.ReclaimableBytes / (1024.0 * 1024.0):F2} MiB can be reclaimed via defragmentation.");
                }

                return analysis;
            }, ct).ConfigureAwait(false);
        }

        public Task<ArchiveValidationResultDto> ValidateArchiveAsync(string archivePath, int maxPayloadSamples = 64, CancellationToken ct = default) =>
            ValidateArchiveAsync(archivePath, maxPayloadSamples, ct, tolerateUnreadable: null);

        /// <param name="tolerateUnreadable">
        /// Nested archive paths that were already unreadable before a mutation (e.g. NG archives while no keys are
        /// loaded): reported as warnings instead of errors so they do not force a rollback of an unrelated edit.
        /// </param>
        internal async Task<ArchiveValidationResultDto> ValidateArchiveAsync(string archivePath, int maxPayloadSamples, CancellationToken ct, IReadOnlyCollection<string> tolerateUnreadable)
        {
            var fullPath = security.ValidateFileSystemPath(
                string.IsNullOrWhiteSpace(archivePath) ? activeArchivePath : archivePath,
                mustExist: true);

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                RpfKeyInitializer.EnsureLoaded(gtaPath, gtaGen9, out _, out _);
                var result = new ArchiveValidationResultDto { ArchivePath = fullPath };
                var scanErrors = new List<string>();

                RpfFile rpf;
                try
                {
                    rpf = new RpfFile(fullPath, Path.GetFileName(fullPath));
                    rpf.ScanStructure(_ => { }, err => { if (!string.IsNullOrWhiteSpace(err)) scanErrors.Add(err); });
                }
                catch (Exception ex)
                {
                    result.IsValid = false;
                    result.Errors.Add("Failed to scan RPF structure: " + ex.Message);
                    return result;
                }

                result.Encryption = rpf.Encryption.ToString();
                if (rpf.Root == null || rpf.AllEntries == null || rpf.LastException != null)
                {
                    result.IsValid = false;
                    result.Errors.Add(rpf.LastException?.Message ?? rpf.LastError ?? "RPF root or entry table could not be read.");
                    result.Errors.AddRange(scanErrors);
                    return result;
                }

                if (scanErrors.Count > 0)
                {
                    result.Warnings.AddRange(scanErrors.Take(32));
                }

                var archives = EnumerateAllArchives(rpf).ToList();
                result.ArchivesScanned = archives.Count;

                var candidates = new List<RpfFileEntry>();
                foreach (var arch in archives)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(arch, rpf) && IsUnreadableArchive(arch))
                    {
                        // ReadHeader assigns AllEntries before parsing, so a nested header that decrypts to garbage
                        // (wrong NG key after a rename / re-encryption) leaves AllEntries non-null and Root null.
                        var msg = $"Nested archive '{arch.Path}' could not be read ({arch.Encryption}): {arch.LastException?.Message ?? arch.LastError ?? "unreadable entry table"}";
                        if (tolerateUnreadable != null && tolerateUnreadable.Contains(arch.Path, StringComparer.OrdinalIgnoreCase))
                            result.Warnings.Add(msg + " (already unreadable before this operation)");
                        else
                            result.Errors.Add(msg);
                        continue;
                    }
                    result.EntriesChecked += arch.AllEntries.Count;
                    foreach (var fe in arch.AllEntries.OfType<RpfFileEntry>())
                    {
                        if (fe.NameLower != null && fe.NameLower.EndsWith(".rpf", StringComparison.Ordinal)) continue;
                        if (fe.GetFileSize() > 0 && fe.GetFileSize() <= 8L * 1024 * 1024)
                            candidates.Add(fe);
                    }
                }

                long sampledBytes = 0;
                const long maxSampleBytes = 32L * 1024 * 1024;
                foreach (var fe in candidates.OrderBy(e => e.GetFileSize()).Take(Math.Clamp(maxPayloadSamples, 1, 256)))
                {
                    ct.ThrowIfCancellationRequested();
                    if (sampledBytes + fe.GetFileSize() > maxSampleBytes) break;
                    if (fe.IsEncrypted && !RpfKeyInitializer.AreKeysLoaded)
                    {
                        result.Warnings.Add($"Skipped encrypted payload '{fe.Path}': GTA V decryption keys are not loaded.");
                        continue;
                    }
                    try
                    {
                        var owner = fe.File ?? rpf;
                        var data = owner.ExtractFile(fe);
                        if (data == null)
                        {
                            result.Errors.Add($"Unreadable entry '{fe.Path}': {owner.LastError ?? "null payload"}");
                            continue;
                        }
                        if (fe is RpfBinaryFileEntry bin && bin.FileUncompressedSize > 0 && data.LongLength != bin.FileUncompressedSize)
                        {
                            result.Errors.Add($"Size mismatch on '{fe.Path}': expected {bin.FileUncompressedSize}, got {data.LongLength}.");
                            continue;
                        }
                        result.PayloadsSampled++;
                        sampledBytes += data.LongLength;
                    }
                    catch (Exception ex)
                    {
                        result.Errors.Add($"Extraction error on '{fe.Path}': {ex.Message}");
                    }
                }

                result.SampledBytes = sampledBytes;
                result.IsValid = result.Errors.Count == 0;
                return result;
            }, ct).ConfigureAwait(false);
        }

        public async Task<string> ExportMetadataAsync(string archivePath, string outputPath, string format = "json", CancellationToken ct = default)
        {
            var rpf = await EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);
            var safeOut = security.ValidateOutputFilePath(outputPath, ".json", ".csv", ".txt");
            var analysis = await AnalyzeArchiveAsync(rpf.GetPhysicalFilePath(), 25, ct).ConfigureAwait(false);
            var listing = await ListDirectoryAsync(rpf.GetPhysicalFilePath(), null, recursive: true, maxEntries: security.MaxEntriesPerListing, ct).ConfigureAwait(false);

            var dir = Path.GetDirectoryName(safeOut);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            if (string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase))
            {
                var sb = new StringBuilder();
                sb.AppendLine("Kind,Name,RelativePath,Extension,SizeBytes,UncompressedSizeBytes,Encrypted,ResourceVersion");
                foreach (var f in listing.Files)
                {
                    sb.AppendLine(string.Join(",",
                        CsvEscape(f.EntryKind),
                        CsvEscape(f.Name),
                        CsvEscape(f.RelativePath),
                        CsvEscape(f.Extension),
                        f.SizeBytes.ToString(CultureInfo.InvariantCulture),
                        f.UncompressedSizeBytes.ToString(CultureInfo.InvariantCulture),
                        f.IsEncrypted ? "true" : "false",
                        f.ResourceVersion?.ToString(CultureInfo.InvariantCulture) ?? string.Empty));
                }
                await File.WriteAllTextAsync(safeOut, sb.ToString(), new UTF8Encoding(false), ct).ConfigureAwait(false);
            }
            else
            {
                var payload = new
                {
                    exportedUtc = DateTime.UtcNow,
                    analysis,
                    totalDirectories = listing.TotalDirectories,
                    totalFiles = listing.TotalFiles,
                    truncated = listing.Truncated,
                    files = listing.Files
                };
                var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
                await File.WriteAllTextAsync(safeOut, json, new UTF8Encoding(false), ct).ConfigureAwait(false);
            }

            return safeOut;
        }

        public async Task<BackupMetadataDto> CreateBackupAsync(string archivePath, string backupDirectory = null, string reason = "manual", CancellationToken ct = default)
        {
            var fullArchive = security.ValidateFileSystemPath(
                string.IsNullOrWhiteSpace(archivePath) ? activeArchivePath : archivePath,
                mustExist: true);

            var targetDir = string.IsNullOrWhiteSpace(backupDirectory)
                ? Path.Combine(Path.GetDirectoryName(fullArchive) ?? Path.GetTempPath(), ".rpfwalker-backups")
                : security.ValidateFileSystemPath(backupDirectory, mustExist: false, expectDirectory: true);

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                Directory.CreateDirectory(targetDir);
                var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                var id = Guid.NewGuid().ToString("N")[..8];
                var baseName = Path.GetFileName(fullArchive);
                var backupFile = Path.Combine(targetDir, $"{baseName}.{stamp}.{id}.bak");
                var manifestFile = backupFile + ".json";

                var sourceLength = new FileInfo(fullArchive).Length;
                EnsureFreeSpace(targetDir, sourceLength, "create the archive backup");

                try
                {
                    // One streaming pass: copy + SHA-256 of exactly the bytes written, so the manifest hash
                    // describes the backup AND the source as it was read (2+ GB archives are never buffered
                    // in RAM and are not re-read just to hash them).
                    string hash;
                    long copied;
                    using (var src = OpenSourceForBackup(fullArchive, ct))
                    using (var dst = new FileStream(backupFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, CopyBufferSize, FileOptions.SequentialScan))
                    {
                        hash = CopyAndHash(src, dst, ct, out copied);
                        dst.Flush(true);
                    }

                    if (copied != sourceLength || new FileInfo(fullArchive).Length != sourceLength)
                        throw new IOException($"Archive '{fullArchive}' changed size while it was being backed up ({sourceLength} -> {copied} bytes). Close other tools writing to it and retry.");

                    var meta = new BackupMetadataDto
                    {
                        BackupId = id,
                        SourceArchivePath = fullArchive,
                        BackupFilePath = backupFile,
                        ManifestPath = manifestFile,
                        SizeBytes = copied,
                        Sha256 = hash,
                        CreatedUtc = DateTime.UtcNow,
                        Reason = reason ?? "manual"
                    };

                    var manifestTemp = manifestFile + ".tmp";
                    File.WriteAllText(manifestTemp, JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                    File.Move(manifestTemp, manifestFile, overwrite: true);
                    return meta;
                }
                catch
                {
                    // Never leave a truncated .bak (or a manifest pointing at one) behind after a failure/cancel.
                    TryDeleteFile(backupFile);
                    TryDeleteFile(manifestFile);
                    TryDeleteFile(manifestFile + ".tmp");
                    throw;
                }
            }, ct).ConfigureAwait(false);
        }

        public async Task<ArchiveValidationResultDto> RestoreBackupAsync(string backupFilePath, string targetArchivePath, Func<string, CancellationToken, Task<bool>> confirm, CancellationToken ct = default)
        {
            var fullBackup = security.ValidateFileSystemPath(backupFilePath, mustExist: true);
            var manifestPath = fullBackup + ".json";
            // Only RPF Walker backups (with their SHA-256 manifest) may be restored, and only over .rpf archives:
            // without this an agent could copy any file over any path (e.g. a DLL over GTA5_Enhanced.exe).
            if (!File.Exists(manifestPath))
                throw new InvalidOperationException($"Backup manifest '{Path.GetFileName(manifestPath)}' not found. Only backups created by RPF Walker (with a SHA-256 manifest) can be restored.");
            var manifest = JsonSerializer.Deserialize<BackupMetadataDto>(await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false))
                ?? throw new InvalidDataException("Backup manifest is empty or invalid.");
            if (string.IsNullOrWhiteSpace(manifest.Sha256))
                throw new InvalidDataException("Backup manifest has no SHA-256 checksum; refusing to restore an unverifiable backup.");
            if (manifest.SizeBytes > 0 && new FileInfo(fullBackup).Length != manifest.SizeBytes)
                throw new InvalidDataException($"Backup size {new FileInfo(fullBackup).Length:N0} does not match its manifest ({manifest.SizeBytes:N0}).");

            var destination = !string.IsNullOrWhiteSpace(targetArchivePath)
                ? security.ValidateFileSystemPath(targetArchivePath, mustExist: false)
                : (!string.IsNullOrWhiteSpace(manifest.SourceArchivePath)
                    ? security.ValidateFileSystemPath(manifest.SourceArchivePath, mustExist: false)
                    : throw new ArgumentException("Target archive path is required (manifest has no source archive)."));
            if (!destination.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Backups can only be restored over .rpf archives: " + destination);

            security.EnsureModsOnlyWriteAllowed(destination, gtaPath);
            if (!await confirm($"Восстановить архив из резервной копии?\n{fullBackup}\n\nБудет заменён файл\n{destination}", ct).ConfigureAwait(false))
                throw new UnauthorizedAccessException("Restore declined.");
            security.EnsureAccessAllowed(ToolAccessLevel.WriteArchive, "archive_restore_backup");
            using (await writeCoordinator.AcquireWriteLockAsync(destination, ct).ConfigureAwait(false))
            {
                return await RestoreBackupNoLockAsync(fullBackup, destination, manifest.Sha256, ct).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Restores <paramref name="backupFile"/> over <paramref name="destination"/> and re-validates it.
        /// The CALLER must already hold the archive write lock (the coordinator's semaphore is not re-entrant,
        /// so calling <see cref="RestoreBackupAsync"/> from inside a locked section dead-locks forever).
        /// </summary>
        internal async Task<ArchiveValidationResultDto> RestoreBackupNoLockAsync(string backupFile, string destination, string expectedSha256, CancellationToken ct)
        {
            await Task.Run(() => RestoreFileFromBackup(backupFile, destination, expectedSha256, ct), ct).ConfigureAwait(false);
            openArchives.TryRemove(destination, out _);
            return await ValidateArchiveAsync(destination, 32, ct).ConfigureAwait(false);
        }

        private const int CopyBufferSize = 1024 * 1024;
        private const long FreeSpaceMarginBytes = 64L * 1024 * 1024;

        /// <summary>
        /// Copies a backup over an archive. When there is room, the bytes go to a temp file next to the
        /// destination while being hashed, and only a verified copy atomically replaces the archive, so a
        /// failure or cancellation part-way leaves the archive untouched. Without room for a side-by-side
        /// copy the backup is verified first and then written in place without honouring cancellation
        /// (a half-overwritten archive is worse than a late cancel).
        /// </summary>
        internal static void RestoreFileFromBackup(string backupFile, string destination, string expectedSha256, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var length = new FileInfo(backupFile).Length;
            var destFull = Path.GetFullPath(destination);
            var destDir = Path.GetDirectoryName(destFull) ?? Path.GetTempPath();
            Directory.CreateDirectory(destDir);

            if (HasFreeSpace(destDir, length + FreeSpaceMarginBytes))
            {
                var temp = Path.Combine(destDir, "." + Path.GetFileName(destFull) + ".rpfwalker-restore-" + Guid.NewGuid().ToString("N")[..8] + ".tmp");
                try
                {
                    string actual;
                    using (var src = new FileStream(backupFile, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize, FileOptions.SequentialScan))
                    using (var dst = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, CopyBufferSize, FileOptions.SequentialScan))
                    {
                        actual = CopyAndHash(src, dst, ct, out _);
                        dst.Flush(true);
                    }
                    VerifyBackupHash(expectedSha256, actual);
                    RetryOnSharingViolation(() => File.Move(temp, destFull, overwrite: true), ct);
                    return;
                }
                finally
                {
                    TryDeleteFile(temp);
                }
            }

            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                using var verify = new FileStream(backupFile, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize, FileOptions.SequentialScan);
                VerifyBackupHash(expectedSha256, CopyAndHash(verify, Stream.Null, ct, out _));
            }

            RetryOnSharingViolation(() =>
            {
                using var src = new FileStream(backupFile, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize, FileOptions.SequentialScan);
                using var dst = new FileStream(destFull, FileMode.Create, FileAccess.Write, FileShare.None, CopyBufferSize);
                CopyAndHash(src, dst, CancellationToken.None, out _);
                dst.Flush(true);
            }, ct);
        }

        private static void VerifyBackupHash(string expectedSha256, string actual)
        {
            if (!string.IsNullOrWhiteSpace(expectedSha256) &&
                !string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Backup checksum mismatch. Expected {expectedSha256}, actual {actual}. The archive was NOT overwritten.");
            }
        }

        /// <summary>Streams <paramref name="src"/> into <paramref name="dst"/> and returns the lowercase SHA-256 of the copied bytes.</summary>
        internal static string CopyAndHash(Stream src, Stream dst, CancellationToken ct, out long copied)
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[CopyBufferSize];
            copied = 0;
            int read;
            while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                hasher.AppendData(buffer, 0, read);
                dst.Write(buffer, 0, read);
                copied += read;
            }
            return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        }

        private static FileStream OpenSourceForBackup(string path, CancellationToken ct)
        {
            // Prefer a snapshot nobody can write to while we copy; fall back to shared read access
            // (size is re-checked afterwards) if another tool keeps a writable handle open.
            for (var attempt = 0; attempt < 8; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize, FileOptions.SequentialScan);
                }
                catch (IOException ex) when (IsSharingViolation(ex))
                {
                    Thread.Sleep(250);
                }
            }
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, CopyBufferSize, FileOptions.SequentialScan);
        }

        private static void RetryOnSharingViolation(Action action, CancellationToken ct, int attempts = 20)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    action();
                    return;
                }
                catch (Exception ex) when (attempt < attempts && (ex is UnauthorizedAccessException || (ex is IOException io && IsSharingViolation(io))))
                {
                    if (ct.IsCancellationRequested) throw;
                    Thread.Sleep(Math.Min(1000, 100 * attempt));
                }
            }
        }

        private static bool IsSharingViolation(IOException ex)
        {
            var code = ex.HResult & 0xFFFF;
            return code == 32 || code == 33; // ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION
        }

        private static bool HasFreeSpace(string directory, long requiredBytes)
        {
            try
            {
                var root = Path.GetPathRoot(Path.GetFullPath(directory));
                if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return true; // UNC: cannot query, let the OS fail
                return new DriveInfo(root).AvailableFreeSpace >= requiredBytes;
            }
            catch
            {
                return true;
            }
        }

        private static void EnsureFreeSpace(string directory, long payloadBytes, string purpose)
        {
            if (!HasFreeSpace(directory, payloadBytes + FreeSpaceMarginBytes))
            {
                throw new IOException(
                    $"Not enough free disk space in '{directory}' to {purpose}: {payloadBytes / (1024.0 * 1024.0):F0} MiB (+64 MiB margin) required.");
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path);
            }
            catch
            {
            }
        }

        public async Task<PendingOperationPlan> CreateArchiveChangePlanAsync(
            string archivePath,
            IReadOnlyList<PlannedChangeItem> changes,
            string summary = null,
            CancellationToken ct = default)
        {
            if (changes == null || changes.Count == 0)
                throw new ArgumentException("At least one planned change is required.");

            var rpf = await EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);
            var physicalPath = rpf.GetPhysicalFilePath();

            var validatedChanges = new List<PlannedChangeItem>();
            var affected = new List<string>();

            foreach (var item in changes)
            {
                ct.ThrowIfCancellationRequested();
                var action = (item.Action ?? string.Empty).Trim().ToLowerInvariant();
                if (action is not ("add" or "replace" or "delete" or "mkdir" or "rename" or "defrag"))
                    throw new ArgumentException("Unsupported change action: " + item.Action);

                string safeSource = string.Empty;
                long sourceSize = 0;
                string sourceSha = string.Empty;
                if (action is "add" or "replace")
                {
                    safeSource = security.ValidateFileSystemPath(item.SourceLocalPath, mustExist: true);
                    sourceSize = new FileInfo(safeSource).Length;
                    // Pin the exact bytes the user is approving; apply refuses a source that changed afterwards
                    // (Blender re-export, half-written file, agent overwrite).
                    sourceSha = await Task.Run(() => Sha256OfFile(safeSource, ct), ct).ConfigureAwait(false);
                }

                var safeTarget = action == "defrag"
                    ? string.Empty
                    : McpSecurityPolicy.ValidateArchiveEntryPath(item.TargetEntryPath, allowEmpty: action is "add" or "mkdir");

                var newName = (item.NewName ?? string.Empty).Trim();
                if (action is "rename" or "mkdir" || (action == "add" && newName.Length > 0))
                    newName = ValidateEntryName(newName, action);

                RpfEntry existing = null;
                if (action is "replace" or "delete" or "rename")
                {
                    existing = FindEntry(rpf, safeTarget)
                        ?? throw new FileNotFoundException($"Target entry does not exist in archive: {safeTarget}");
                }

                if (action == "replace" && existing is RpfResourceFileEntry && !SourceIsRsc7(safeSource))
                {
                    throw new InvalidDataException(
                        $"'{safeSource}' is not an RSC7 resource, but '{safeTarget}' is a resource entry. Replacing it with a raw/decompressed/XML file would break the game; compile it first (e.g. model_import_from_xml).");
                }

                if (action == "rename" && existing?.Parent != null && HasSibling(existing.Parent, newName, existing))
                    throw new InvalidOperationException($"An entry named '{newName}' already exists next to '{safeTarget}'.");

                validatedChanges.Add(new PlannedChangeItem
                {
                    Action = action,
                    TargetEntryPath = safeTarget,
                    SourceLocalPath = safeSource,
                    NewName = newName,
                    SourceSizeBytes = sourceSize,
                    SourceSha256 = sourceSha,
                    Notes = item.Notes ?? string.Empty
                });
                affected.Add(string.IsNullOrEmpty(safeTarget) ? action : $"{action}: {safeTarget}");
            }

            var plan = new PendingOperationPlan
            {
                OperationType = "archive_modify",
                ArchivePath = physicalPath,
                Summary = string.IsNullOrWhiteSpace(summary)
                    ? $"Modify '{Path.GetFileName(physicalPath)}' ({validatedChanges.Count} operations)"
                    : summary,
                AffectedEntries = affected,
                Changes = validatedChanges
            };

            return confirmations.RegisterPlan(plan);
        }

        public async Task<(PendingOperationPlan Plan, ArchiveValidationResultDto Validation, BackupMetadataDto Backup, string FinalEncryption, int? ArchiveFixScanned, int? ArchiveFixFixed)> ApplyConfirmedPlanAsync(
            string planId,
            bool reencryptNg = false,
            CancellationToken ct = default)
        {
            security.EnsureAccessAllowed(ToolAccessLevel.WriteArchive, "archive_apply_plan");

            var plan = confirmations.GetPlan(planId)
                ?? throw new KeyNotFoundException("Change plan not found: " + planId);

            if (!string.Equals(plan.OperationType, "archive_modify", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Plan '{planId}' is a '{plan.OperationType}' plan; archive_apply_plan only applies archive_modify plans (use archive_repair_execute for repairs).");

            if (plan.Status != ConfirmationStatus.Approved)
                throw new InvalidOperationException(
                    $"Plan '{planId}' is in status '{plan.Status}'. Explicit user confirmation is required before applying archive changes.");

            if (reencryptNg && !ArchiveDiagnosticsService.CheckArchiveFixAvailable())
                throw new InvalidOperationException("reencrypt_ng=true requires Native ArchiveFix (rpf_native.dll + Cryptokeys tables), which were not found.");

            using (await writeCoordinator.AcquireWriteLockAsync(plan.ArchivePath, ct).ConfigureAwait(false))
            {
                security.EnsureAccessAllowed(ToolAccessLevel.WriteArchive, "archive_apply_plan");
                security.EnsureModsOnlyWriteAllowed(security.ValidateFileSystemPath(plan.ArchivePath, true), gtaPath);
                foreach (var change in plan.Changes)
                    if (!string.IsNullOrEmpty(change.SourceLocalPath))
                        security.ValidateFileSystemPath(change.SourceLocalPath, true);
                // Re-check under the lock: two concurrent archive_apply_plan calls for the same plan both pass the
                // pre-lock status check, and the second one would otherwise apply every change a second time.
                if (plan.Status != ConfirmationStatus.Approved)
                    throw new InvalidOperationException(
                        $"Plan '{planId}' is in status '{plan.Status}' (it was applied or failed concurrently).");

                // Read-only preflight BEFORE the (multi-GB) backup: unresolvable targets, missing/changed sources,
                // a non-writable encryption chain etc. used to be detected only after copying 2 GB, followed by a
                // pointless 2 GB "rollback" over an untouched archive.
                HashSet<string> preexistingUnreadable;
                try
                {
                    preexistingUnreadable = await Task.Run(() =>
                    {
                        RpfKeyInitializer.EnsureLoaded(gtaPath, gtaGen9, out _, out _);
                        var scan = LoadAndScanRpf(plan.ArchivePath, ct);
                        PreflightPlan(scan, plan, reencryptNg);
                        return CollectUnreadableArchives(scan);
                    }, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    confirmations.MarkFailed(plan.PlanId, "Preflight failed, nothing was written (archive untouched, no backup needed): " + ex.Message);
                    throw;
                }

                var backup = await CreateBackupAsync(plan.ArchivePath, reason: "plan-" + plan.PlanId, ct: ct).ConfigureAwait(false);
                plan.BackupPath = backup.BackupFilePath;
                plan.BackupSha256 = backup.Sha256;
                plan.BackupCreated = true;

                var mutationStarted = false;
                try
                {
                    await Task.Run(() =>
                    {
                        ct.ThrowIfCancellationRequested();
                        RpfKeyInitializer.EnsureLoaded(gtaPath, gtaGen9, out _, out _);
                        var rpf = LoadAndScanRpf(plan.ArchivePath, ct);

                        // Read (and verify) every source before the first byte is written.
                        var sources = new Dictionary<int, byte[]>();
                        for (var i = 0; i < plan.Changes.Count; i++)
                        {
                            if (plan.Changes[i].Action is "add" or "replace")
                                sources[i] = ReadVerifiedSource(plan.Changes[i]);
                        }

                        ct.ThrowIfCancellationRequested();
                        mutationStarted = true;
                        PrepareArchiveEncryptionForPlan(rpf, plan, reencryptNg, dryRun: false);

                        for (var i = 0; i < plan.Changes.Count; i++)
                        {
                            var change = plan.Changes[i];
                            ct.ThrowIfCancellationRequested();
                            switch (change.Action)
                            {
                                case "add":
                                {
                                    var dir = ResolveDirectory(rpf, change.TargetEntryPath)
                                        ?? throw new DirectoryNotFoundException("Target RPF folder not found: " + change.TargetEntryPath);
                                    var fileName = string.IsNullOrWhiteSpace(change.NewName)
                                        ? Path.GetFileName(change.SourceLocalPath)
                                        : change.NewName;
                                    RpfFile.CreateFile(dir, fileName, sources[i], true, true);
                                    break;
                                }
                                case "replace":
                                {
                                    var entry = FindEntry(rpf, change.TargetEntryPath) as RpfFileEntry
                                        ?? throw new FileNotFoundException("RPF entry not found: " + change.TargetEntryPath);
                                    RpfFile.CreateFile(entry.Parent, entry.Name, sources[i], true, true);
                                    break;
                                }
                                case "delete":
                                {
                                    var entry = FindEntry(rpf, change.TargetEntryPath)
                                        ?? throw new FileNotFoundException("RPF entry not found: " + change.TargetEntryPath);
                                    RpfFile.DeleteEntry(entry);
                                    break;
                                }
                                case "mkdir":
                                {
                                    var dir = ResolveDirectory(rpf, change.TargetEntryPath)
                                        ?? throw new DirectoryNotFoundException("Parent RPF folder not found: " + change.TargetEntryPath);
                                    if (string.IsNullOrWhiteSpace(change.NewName))
                                        throw new ArgumentException("mkdir requires newName.");
                                    RpfFile.CreateDirectory(dir, change.NewName);
                                    break;
                                }
                                case "rename":
                                {
                                    var entry = FindEntry(rpf, change.TargetEntryPath)
                                        ?? throw new FileNotFoundException("RPF entry not found: " + change.TargetEntryPath);
                                    if (string.IsNullOrWhiteSpace(change.NewName))
                                        throw new ArgumentException("rename requires newName.");
                                    if (entry.Parent != null && HasSibling(entry.Parent, change.NewName, entry))
                                        throw new InvalidOperationException($"An entry named '{change.NewName}' already exists next to '{change.TargetEntryPath}' (duplicate names corrupt game lookups).");
                                    RpfFile.RenameEntry(entry, change.NewName);
                                    break;
                                }
                                case "defrag":
                                {
                                    RpfFile.Defragment(rpf, null, recursive: true);
                                    break;
                                }
                                default:
                                    // Unknown actions used to be skipped silently and the plan reported "Applied".
                                    throw new NotSupportedException("Unsupported change action: " + change.Action);
                            }
                        }
                    }, ct).ConfigureAwait(false);

                    openArchives.TryRemove(plan.ArchivePath, out _);

                    int? fixScanned = null;
                    int? fixFixed = null;
                    if (reencryptNg)
                    {
                        var fixRes = await Task.Run(() => RunNativeArchiveFix(plan.ArchivePath, ct), ct).ConfigureAwait(false);
                        fixScanned = fixRes.Scanned;
                        fixFixed = fixRes.Fixed;
                    }

                    var validation = await ValidateArchiveAsync(plan.ArchivePath, 32, ct, preexistingUnreadable).ConfigureAwait(false);
                    if (validation.IsValid)
                    {
                        // The generic validation only samples the smallest payloads, which almost never include the
                        // entries this plan touched. Verify every added/replaced entry byte-for-byte (through all
                        // nested RPF levels and after the NG re-encryption) before declaring success.
                        var changeErrors = await Task.Run(() => VerifyAppliedChanges(plan, ct), ct).ConfigureAwait(false);
                        if (changeErrors.Count > 0)
                        {
                            validation.Errors.AddRange(changeErrors);
                            validation.IsValid = false;
                        }
                    }

                    if (!validation.IsValid)
                    {
                        // Automatic rollback from the verified backup (never cancellable: a half-restored archive is worse).
                        await RestoreBackupNoLockAsync(backup.BackupFilePath, plan.ArchivePath, backup.Sha256, CancellationToken.None).ConfigureAwait(false);
                        var err = "Post-mutation validation failed; archive was rolled back from backup: " + string.Join("; ", validation.Errors);
                        confirmations.MarkFailed(plan.PlanId, err);
                        throw new InvalidDataException(err);
                    }

                    await OpenArchiveAsync(plan.ArchivePath, CancellationToken.None).ConfigureAwait(false);
                    var finalEncryption = validation.Encryption ?? "UNKNOWN";
                    confirmations.MarkApplied(plan.PlanId, $"Applied {plan.Changes.Count} changes (encryption={finalEncryption}); validated OK. Backup: {backup.BackupFilePath}");
                    return (plan, validation, backup, finalEncryption, fixScanned, fixFixed);
                }
                catch (Exception ex)
                {
                    openArchives.TryRemove(plan.ArchivePath, out _);
                    if (plan.Status != ConfirmationStatus.Failed && !mutationStarted)
                    {
                        // Nothing was written: no 2 GB rollback over an untouched archive, and no orphaned backup.
                        TryDeleteFile(backup.BackupFilePath);
                        TryDeleteFile(backup.BackupFilePath + ".json");
                        plan.BackupCreated = false;
                        confirmations.MarkFailed(plan.PlanId, $"Apply aborted before any change was written (archive untouched): {ex.Message}");
                    }
                    else if (plan.Status != ConfirmationStatus.Failed)
                    {
                        Exception rollbackError = null;
                        try
                        {
                            await Task.Run(() => RestoreFileFromBackup(backup.BackupFilePath, plan.ArchivePath, backup.Sha256, CancellationToken.None)).ConfigureAwait(false);
                        }
                        catch (Exception rex)
                        {
                            rollbackError = rex;
                        }

                        if (rollbackError != null)
                        {
                            var fatal = $"Mutation failed ({ex.Message}) AND the automatic rollback failed ({rollbackError.Message}). " +
                                        $"The archive may be inconsistent: restore it manually from the verified backup '{backup.BackupFilePath}' (SHA-256 {backup.Sha256}).";
                            confirmations.MarkFailed(plan.PlanId, fatal);
                            throw new IOException(fatal, new AggregateException(ex, rollbackError));
                        }

                        confirmations.MarkFailed(plan.PlanId, $"Mutation failed and was rolled back to backup '{backup.BackupFilePath}': {ex.Message}");
                    }
                    throw;
                }
            }
        }

        /// <summary>
        /// Makes every archive touched by the plan writable. CodeWalker can only rewrite OPEN tables
        /// (NG headers need the NG *encrypt* tables, which the AI runtime never loads), so:
        ///  - reencrypt_ng=false: each target archive and all of its parents must already be OPEN; nested
        ///    NG targets are only allowed when the NG encrypt tables happen to be loaded. Fails BEFORE any
        ///    byte is written instead of half-way through a nested write.
        ///  - reencrypt_ng=true: converts just the chain(s) root -> ... -> target archive to OPEN (the whole tree
        ///    only for defrag); NativeArchiveFix re-encrypts every OPEN archive back to NG afterwards, untouched
        ///    nested archives simply stay NG.
        /// </summary>
        private static void PrepareArchiveEncryptionForPlan(RpfFile rpf, PendingOperationPlan plan, bool reencryptNg, bool dryRun)
        {
            if (plan.Changes.Any(c => c.Action == "defrag"))
            {
                if (RpfFile.IsValidEncryption(rpf, recursive: true)) return;
                if (!reencryptNg)
                    throw new InvalidOperationException($"Archive '{plan.ArchivePath}' (or one of its nested archives) is not OPEN ({rpf.Encryption}); defrag rewrites every nested header. Use an OPEN archive or pass reencrypt_ng=true.");
                if (dryRun) return;
                if (!RpfFile.EnsureValidEncryption(rpf, _ => true, recursive: true))
                    throw new InvalidOperationException($"Failed to convert archive '{plan.ArchivePath}' (and nested archives) from {rpf.Encryption} to OPEN.");
                return;
            }

            var targets = new List<RpfFile>();
            foreach (var change in plan.Changes)
            {
                RpfFile owner = change.Action switch
                {
                    "add" or "mkdir" => ResolveDirectory(rpf, change.TargetEntryPath)?.File,
                    _ => FindEntry(rpf, change.TargetEntryPath)?.File
                };
                owner ??= rpf;
                if (!targets.Contains(owner)) targets.Add(owner);

                // The NG key of a nested archive is derived from its NAME: renaming an NG nested .rpf without
                // re-encrypting it leaves a TOC that neither the game nor CodeWalker can decrypt any more.
                if (change.Action == "rename" && FindEntry(rpf, change.TargetEntryPath) is RpfBinaryFileEntry renamed &&
                    (renamed.NameLower ?? string.Empty).EndsWith(".rpf", StringComparison.Ordinal))
                {
                    var child = renamed.File?.FindChildArchive(renamed);
                    if (child != null && child.Encryption == RpfEncryption.NG)
                    {
                        if (!reencryptNg)
                            throw new InvalidOperationException(
                                $"'{change.TargetEntryPath}' is an NG-encrypted nested archive; its key depends on its name, so renaming it requires reencrypt_ng=true (OPEN -> rename -> NativeArchiveFix NG).");
                        if (!targets.Contains(child)) targets.Add(child);
                    }
                }
            }
            if (targets.Count == 0) targets.Add(rpf);

            var encryptTablesLoaded = GTA5Keys.PC_NG_ENCRYPT_TABLES != null && GTA5Keys.PC_NG_ENCRYPT_LUTs != null;
            foreach (var target in targets)
            {
                if (RpfFile.IsValidEncryption(target, recursive: false)) continue;

                if (!reencryptNg)
                {
                    var chain = new List<RpfFile>();
                    for (var a = target; a != null; a = a.Parent) chain.Add(a);
                    var rootOpen = chain[^1].Encryption == RpfEncryption.OPEN;
                    var nestedWritable = chain.Take(chain.Count - 1).All(a =>
                        a.Encryption == RpfEncryption.OPEN ||
                        a.Encryption == RpfEncryption.NONE || // plain TOC, written as-is
                        (a.Encryption == RpfEncryption.NG && encryptTablesLoaded));
                    if (rootOpen && nestedWritable) continue;

                    var desc = string.Join(" -> ", chain.AsEnumerable().Reverse().Select(a => $"{a.Name} [{a.Encryption}]"));
                    throw new InvalidOperationException(
                        $"Archive chain '{desc}' is not writable without re-encryption (CodeWalker can only rewrite OPEN tables). " +
                        "Use an OPEN archive or pass reencrypt_ng=true (OPEN -> apply -> NativeArchiveFix NG -> validate -> rollback on error).");
                }

                if (dryRun) continue;
                if (!RpfFile.EnsureValidEncryption(target, _ => true, recursive: false))
                    throw new InvalidOperationException($"Failed to convert archive '{target.Path}' (and its parents) to OPEN.");
            }
        }

        /// <summary>
        /// Read-only checks run before the backup: every target resolves, every source still has the approved
        /// size/SHA-256, the archives the plan writes to are readable and (without reencrypt_ng) writable.
        /// </summary>
        private static void PreflightPlan(RpfFile rpf, PendingOperationPlan plan, bool reencryptNg)
        {
            if (plan.Changes == null || plan.Changes.Count == 0)
                throw new InvalidOperationException("Plan has no changes.");

            foreach (var change in plan.Changes)
            {
                switch (change.Action)
                {
                    case "add":
                    case "mkdir":
                    {
                        var dir = ResolveDirectory(rpf, change.TargetEntryPath)
                            ?? throw new DirectoryNotFoundException("Target RPF folder not found: " + change.TargetEntryPath);
                        if (dir.File != null && IsUnreadableArchive(dir.File))
                            throw new InvalidDataException($"Archive '{dir.File.Path}' cannot be read, refusing to write into it.");
                        if (change.Action == "mkdir" && string.IsNullOrWhiteSpace(change.NewName))
                            throw new ArgumentException("mkdir requires newName.");
                        break;
                    }
                    case "replace":
                    case "delete":
                    case "rename":
                    {
                        var entry = FindEntry(rpf, change.TargetEntryPath)
                            ?? throw new FileNotFoundException("RPF entry not found: " + change.TargetEntryPath);
                        if (change.Action == "replace" && entry is not RpfFileEntry)
                            throw new InvalidOperationException($"'{change.TargetEntryPath}' is a folder; only files can be replaced.");
                        if (change.Action == "rename" && string.IsNullOrWhiteSpace(change.NewName))
                            throw new ArgumentException("rename requires newName.");
                        break;
                    }
                    case "defrag":
                        break;
                    default:
                        throw new NotSupportedException("Unsupported change action: " + change.Action);
                }

                if (change.Action is "add" or "replace")
                    VerifySourceUnchanged(change, hashContent: true);
            }

            PrepareArchiveEncryptionForPlan(rpf, plan, reencryptNg, dryRun: true);
        }

        private static void VerifySourceUnchanged(PlannedChangeItem change, bool hashContent)
        {
            if (!File.Exists(change.SourceLocalPath))
                throw new FileNotFoundException("Source file of the approved plan no longer exists: " + change.SourceLocalPath);
            var length = new FileInfo(change.SourceLocalPath).Length;
            if (change.SourceSizeBytes > 0 && length != change.SourceSizeBytes)
                throw new InvalidDataException(
                    $"Source '{change.SourceLocalPath}' changed after the plan was approved ({change.SourceSizeBytes:N0} -> {length:N0} bytes). Create and approve a new plan.");
            if (hashContent && !string.IsNullOrEmpty(change.SourceSha256))
            {
                var actual = Sha256OfFile(change.SourceLocalPath, CancellationToken.None);
                if (!string.Equals(actual, change.SourceSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Source '{change.SourceLocalPath}' changed after the plan was approved (SHA-256 mismatch). Create and approve a new plan.");
            }
        }

        /// <summary>Reads a plan source once and checks it is exactly the content the user approved.</summary>
        private static byte[] ReadVerifiedSource(PlannedChangeItem change)
        {
            VerifySourceUnchanged(change, hashContent: false);
            var bytes = File.ReadAllBytes(change.SourceLocalPath);
            if (change.SourceSizeBytes > 0 && bytes.LongLength != change.SourceSizeBytes)
                throw new InvalidDataException($"Source '{change.SourceLocalPath}' changed while it was being read.");
            if (!string.IsNullOrEmpty(change.SourceSha256))
            {
                var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                if (!string.Equals(actual, change.SourceSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Source '{change.SourceLocalPath}' changed after the plan was approved (SHA-256 mismatch). Create and approve a new plan.");
            }
            return bytes;
        }

        internal static string Sha256OfFile(string path, CancellationToken ct)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize, FileOptions.SequentialScan);
            return CopyAndHash(fs, Stream.Null, ct, out _);
        }

        private static bool SourceIsRsc7(string path)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                Span<byte> magic = stackalloc byte[4];
                return fs.Read(magic) == 4 && BitConverter.ToUInt32(magic) == 0x37435352; // "RSC7"
            }
            catch
            {
                return false;
            }
        }

        private static readonly char[] InvalidEntryNameChars = Path.GetInvalidFileNameChars();

        /// <summary>newName must be one path segment: no separators/invalid characters, at most 255 characters.</summary>
        private static string ValidateEntryName(string name, string action)
        {
            name = (name ?? string.Empty).Trim();
            if (name.Length == 0)
                throw new ArgumentException($"{action} requires a non-empty newName.");
            if (name.Length > 255)
                throw new ArgumentException($"newName is longer than 255 characters ({name.Length}).");
            if (name is "." or ".." || name.IndexOfAny(InvalidEntryNameChars) >= 0 || name.Contains('/') || name.Contains('\\'))
                throw new ArgumentException($"Invalid newName '{name}': it must be a single file/folder name without path separators or reserved characters.");
            return name;
        }

        private static bool HasSibling(RpfDirectoryEntry parent, string name, RpfEntry self)
        {
            var lower = name.ToLowerInvariant();
            return (parent.Files?.Any(f => !ReferenceEquals(f, self) && f.NameLower == lower) ?? false) ||
                   (parent.Directories?.Any(d => !ReferenceEquals(d, self) && d.NameLower == lower) ?? false);
        }

        /// <summary>
        /// NativeArchiveFix with the managed keys handed to rpf_native (it must decrypt NG sibling archives
        /// while recursing) and a bounded retry while another handle (AV scanner, a concurrent read tool, the
        /// GUI re-browsing) keeps the archive open: native opens it exclusively and fails BEFORE writing anything.
        /// </summary>
        internal static (int Scanned, int Fixed, int AlreadyEncrypted) RunNativeArchiveFix(string archivePath, CancellationToken ct)
        {
            RpfKeyInitializer.EnsureNativeKeys();
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return NativeArchiveFix.FixCancellable(archivePath, ct);
                }
                catch (InvalidDataException ex) when (attempt < 20 && !ct.IsCancellationRequested &&
                                                      (ex.Message.Contains("os error 32", StringComparison.Ordinal) ||
                                                       ex.Message.Contains("os error 33", StringComparison.Ordinal)))
                {
                    if (ct.WaitHandle.WaitOne(Math.Min(1000, 150 * attempt))) ct.ThrowIfCancellationRequested();
                }
            }
        }

        /// <summary>
        /// Re-reads the archive from disk and checks that every add/replace target now holds exactly the
        /// source file's content (resources are stored verbatim; binary files are compared decompressed).
        /// </summary>
        private List<string> VerifyAppliedChanges(PendingOperationPlan plan, CancellationToken ct)
        {
            var errors = new List<string>();
            if (!plan.Changes.Any(c => c.Action is "add" or "replace")) return errors;

            RpfKeyInitializer.EnsureLoaded(gtaPath, gtaGen9, out _, out _);
            var rpf = LoadAndScanRpf(plan.ArchivePath, ct);

            // Resolve every change to the entry path it affects, so a write that a LATER change in the same plan
            // legitimately modified again (same entry, or an entry inside a replaced nested .rpf) is not compared
            // against its now-outdated source.
            var touched = plan.Changes.Select(c => NormalizeMatchPath(NormalizeRelative(rpf, ResolveChangedEntryPath(rpf, c) ?? c.TargetEntryPath ?? string.Empty))).ToList();
            for (var i = 0; i < plan.Changes.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var change = plan.Changes[i];
                if (change.Action is not ("add" or "replace")) continue;

                var key = touched[i];
                var supersededLater = false;
                for (var j = i + 1; j < plan.Changes.Count && !supersededLater; j++)
                {
                    supersededLater = plan.Changes[j].Action == "defrag" ||
                                      touched[j] == key ||
                                      (key.Length > 0 && touched[j].StartsWith(key + "\\", StringComparison.Ordinal));
                }
                if (supersededLater) continue;

                var entryPath = ResolveChangedEntryPath(rpf, change);
                var entry = entryPath == null ? null : FindEntry(rpf, entryPath) as RpfFileEntry;
                if (entry == null)
                {
                    errors.Add($"Changed entry '{entryPath ?? change.TargetEntryPath}' is missing after apply.");
                    continue;
                }

                try
                {
                    var expected = File.ReadAllBytes(change.SourceLocalPath);
                    if (!EntryMatchesSource(entry, expected))
                        errors.Add($"Changed entry '{entry.Path}' does not match its source '{change.SourceLocalPath}' after apply.");
                }
                catch (Exception ex)
                {
                    errors.Add($"Changed entry '{entry.Path}' could not be read back: {ex.Message}");
                }
            }
            return errors;
        }

        private static string ResolveChangedEntryPath(RpfFile rpf, PlannedChangeItem change)
        {
            switch (change.Action)
            {
                case "add":
                {
                    var fileName = string.IsNullOrWhiteSpace(change.NewName) ? Path.GetFileName(change.SourceLocalPath ?? string.Empty) : change.NewName;
                    var dir = ResolveDirectory(rpf, change.TargetEntryPath);
                    return dir == null ? null : dir.Path + "\\" + fileName;
                }
                case "mkdir":
                {
                    var dir = ResolveDirectory(rpf, change.TargetEntryPath);
                    return dir == null ? null : dir.Path + "\\" + change.NewName;
                }
                default:
                    return change.TargetEntryPath;
            }
        }

        private static bool EntryMatchesSource(RpfFileEntry entry, byte[] expected)
        {
            var owner = entry.File ?? throw new InvalidDataException("Entry has no owning archive.");
            if (entry is RpfBinaryFileEntry nested && (entry.NameLower ?? string.Empty).EndsWith(".rpf", StringComparison.Ordinal))
            {
                // An imported nested archive is stored raw, but NativeArchiveFix may legitimately re-encrypt its
                // TOC to NG afterwards, so only its size can be compared.
                return nested.FileUncompressedSize == (uint)expected.Length;
            }
            if (entry is RpfResourceFileEntry && expected.Length >= 16 && BitConverter.ToUInt32(expected, 0) == 0x37435352)
            {
                // RSC7 resources are stored verbatim. CreateFile patches header bytes 2/5/7/14 for >=16 MiB
                // resources (size encoding), so those bytes are excluded from the comparison.
                var size = entry.GetFileSize();
                if (size != expected.Length) return false;
                var stored = new byte[size];
                using (var fs = new FileStream(owner.GetPhysicalFilePath(), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    fs.Position = owner.StartPos + ((long)entry.FileOffset * 512);
                    fs.ReadExactly(stored, 0, stored.Length);
                }
                for (var i = 0; i < stored.Length; i++)
                {
                    if (stored[i] == expected[i]) continue;
                    if (expected.Length >= 0xFFFFFF && (i == 2 || i == 5 || i == 7 || i == 14)) continue;
                    return false;
                }
                return true;
            }

            var data = owner.ExtractFile(entry);
            return data != null && data.AsSpan().SequenceEqual(expected);
        }

        internal static RpfFile LoadAndScanRpf(string fullPath, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var rpf = new RpfFile(fullPath, Path.GetFileName(fullPath));
            rpf.ScanStructure(_ => { }, _ => { });
            if (rpf.Root == null || rpf.AllEntries == null)
            {
                throw new InvalidDataException(
                    "Failed to read RPF archive structure: " + (rpf.LastException?.Message ?? rpf.LastError ?? "bad keys or corrupt archive"),
                    rpf.LastException);
            }
            return rpf;
        }

        internal static bool IsUnreadableArchive(RpfFile arch) =>
            arch.AllEntries == null || arch.Root == null || arch.LastException != null;

        /// <summary>Paths of nested archives that cannot be read (bad keys, corrupt TOC) in a scanned tree.</summary>
        internal static HashSet<string> CollectUnreadableArchives(RpfFile root)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var arch in EnumerateAllArchives(root).Skip(1))
            {
                if (IsUnreadableArchive(arch) && !string.IsNullOrEmpty(arch.Path)) set.Add(arch.Path);
            }
            return set;
        }

        internal static IEnumerable<RpfFile> EnumerateAllArchives(RpfFile root)
        {
            if (root == null) yield break;
            var stack = new Stack<RpfFile>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                yield return cur;
                if (cur.Children == null) continue;
                for (var i = cur.Children.Count - 1; i >= 0; i--)
                {
                    if (cur.Children[i] != null) stack.Push(cur.Children[i]);
                }
            }
        }

        internal static IEnumerable<RpfFileEntry> EnumerateAllFileEntries(RpfFile root)
        {
            foreach (var arch in EnumerateAllArchives(root))
            {
                if (arch.AllEntries == null) continue;
                foreach (var entry in arch.AllEntries)
                {
                    if (entry is RpfFileEntry fe) yield return fe;
                }
            }
        }

        internal static Dictionary<RpfFileEntry, RpfFile> BuildChildArchiveMap(RpfFile root)
        {
            var map = new Dictionary<RpfFileEntry, RpfFile>();
            foreach (var arch in EnumerateAllArchives(root))
            {
                if (arch.Children == null) continue;
                foreach (var child in arch.Children)
                {
                    if (child?.ParentFileEntry != null)
                        map[child.ParentFileEntry] = child;
                }
            }
            return map;
        }

        internal static RpfDirectoryEntry ResolveDirectory(RpfFile root, string directoryPath)
        {
            if (root?.Root == null) return null;
            if (string.IsNullOrWhiteSpace(directoryPath) || directoryPath.Trim() is "/" or "\\")
                return root.Root;

            var target = NormalizeMatchPath(directoryPath);
            var rootName = (root.Name ?? string.Empty).ToLowerInvariant();
            if (target == rootName) return root.Root;

            foreach (var arch in EnumerateAllArchives(root))
            {
                if (arch.Root != null)
                {
                    var archRootPath = NormalizeMatchPath(arch.Root.Path);
                    var archRel = NormalizeRelative(root, arch.Root.Path).ToLowerInvariant();
                    if (archRootPath == target || archRel == target) return arch.Root;
                }
                if (arch.AllEntries == null) continue;
                foreach (var dir in arch.AllEntries.OfType<RpfDirectoryEntry>())
                {
                    var dp = NormalizeMatchPath(dir.Path);
                    var rel = NormalizeRelative(root, dir.Path).ToLowerInvariant();
                    if (dp == target || rel == target) return dir;
                }
            }

            // Also allow entering a nested .rpf path directly as a directory
            var childMap = BuildChildArchiveMap(root);
            foreach (var kv in childMap)
            {
                var fp = NormalizeMatchPath(kv.Key.Path);
                var rel = NormalizeRelative(root, kv.Key.Path).ToLowerInvariant();
                if (fp == target || rel == target) return kv.Value.Root;
            }

            return null;
        }

        internal static RpfEntry FindEntry(RpfFile root, string entryPath)
        {
            if (root == null || string.IsNullOrWhiteSpace(entryPath)) return null;
            var target = NormalizeMatchPath(entryPath);

            foreach (var arch in EnumerateAllArchives(root))
            {
                if (arch.AllEntries == null) continue;
                foreach (var entry in arch.AllEntries)
                {
                    var ep = NormalizeMatchPath(entry.Path);
                    var rel = NormalizeRelative(root, entry.Path).ToLowerInvariant();
                    if (ep == target || rel == target) return entry;
                }
            }
            return null;
        }

        private static void CollectDirectoryFiles(RpfDirectoryEntry dir, List<RpfFileEntry> output, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (dir.Files != null) output.AddRange(dir.Files);
            if (dir.Directories != null)
            {
                foreach (var sub in dir.Directories)
                    CollectDirectoryFiles(sub, output, ct);
            }
        }

        /// <param name="byteBudget">Max bytes an entry may materialize in memory (and write).</param>
        /// <param name="streamedBudget">Max bytes for raw entries that are streamed from disk (nested .rpf etc.).</param>
        private void ExtractSingleEntry(RpfFile root, RpfFileEntry entry, string outputDir, bool rawMode, ArchiveExtractionResultDto result, long byteBudget, long streamedBudget)
        {
            try
            {
                var owner = entry.File ?? root;
                var rel0 = NormalizeRelative(root, entry.Path);
                if (string.IsNullOrWhiteSpace(rel0)) rel0 = entry.Name;

                if (entry is RpfBinaryFileEntry raw && raw.FileSize == 0 && !raw.IsEncrypted && raw.FileUncompressedSize > 0)
                {
                    // Stored uncompressed and unencrypted (nested .rpf archives, audio banks...): stream it instead of
                    // allocating the whole entry (hundreds of MB up to ~2 GB) in the GUI process.
                    if (raw.FileUncompressedSize > streamedBudget)
                    {
                        result.Errors.Add($"{entry.Path}: {raw.FileUncompressedSize:N0} bytes exceeds the remaining extraction limit ({Math.Max(0, streamedBudget):N0} bytes).");
                        return;
                    }
                    var streamTarget = McpSecurityPolicy.CombineSafeOutputPath(outputDir, rel0);
                    var streamDir = Path.GetDirectoryName(streamTarget);
                    if (!string.IsNullOrEmpty(streamDir)) Directory.CreateDirectory(streamDir);
                    EnsureFreeSpace(streamDir ?? outputDir, raw.FileUncompressedSize, "extract " + entry.Name);
                    using (var src = new FileStream(owner.GetPhysicalFilePath(), FileMode.Open, FileAccess.Read, FileShare.ReadWrite, CopyBufferSize))
                    using (var dst = new FileStream(streamTarget, FileMode.CreateNew, FileAccess.Write, FileShare.None, CopyBufferSize))
                    {
                        src.Position = owner.StartPos + ((long)raw.FileOffset * 512);
                        var buffer = new byte[CopyBufferSize];
                        long left = raw.FileUncompressedSize;
                        while (left > 0)
                        {
                            var read = src.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
                            if (read <= 0) throw new EndOfStreamException("Archive ended inside entry data.");
                            dst.Write(buffer, 0, read);
                            left -= read;
                        }
                    }
                    result.WrittenFiles.Add(streamTarget);
                    result.ExtractedCount++;
                    result.TotalBytesWritten += raw.FileUncompressedSize;
                    return;
                }

                long estimate = entry switch
                {
                    RpfResourceFileEntry res => rawMode ? (long)res.SystemSize + res.GraphicsSize : Math.Max(entry.GetFileSize(), (long)res.SystemSize + res.GraphicsSize),
                    RpfBinaryFileEntry bin => Math.Max(bin.FileSize, bin.FileUncompressedSize),
                    _ => entry.GetFileSize()
                };
                if (estimate > byteBudget)
                {
                    result.Errors.Add($"{entry.Path}: ~{estimate:N0} bytes exceeds the extraction limit ({Math.Max(0, byteBudget):N0} bytes left); skipped to avoid loading it into memory.");
                    return;
                }

                var data = owner.ExtractFile(entry);
                if (data == null)
                {
                    result.Errors.Add($"{entry.Path}: extraction returned null ({owner.LastError})");
                    return;
                }
                if (!rawMode && entry is RpfResourceFileEntry re)
                {
                    data = ResourceBuilder.AddResourceHeader(re, ResourceBuilder.Compress(data));
                }

                var rel = NormalizeRelative(root, entry.Path);
                if (string.IsNullOrWhiteSpace(rel)) rel = entry.Name;
                var targetPath = McpSecurityPolicy.CombineSafeOutputPath(outputDir, rel);
                var targetDir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(targetDir)) Directory.CreateDirectory(targetDir);
                using (var output = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    output.Write(data);
                result.WrittenFiles.Add(targetPath);
                result.ExtractedCount++;
                result.TotalBytesWritten += data.LongLength;
            }
            catch (Exception ex)
            {
                result.Errors.Add($"{entry.Path}: {ex.Message}");
            }
        }

        private static ArchiveInfoDto BuildArchiveInfo(RpfFile rpf, string physicalPath)
        {
            var nested = EnumerateAllArchives(rpf)
                .Skip(1)
                .Select(a => NormalizeRelative(rpf, a.Path))
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToList();

            return new ArchiveInfoDto
            {
                Name = rpf.Name,
                Path = physicalPath ?? rpf.FilePath,
                FileSizeBytes = rpf.FileSize,
                Version = rpf.Version,
                Encryption = rpf.Encryption.ToString(),
                IsAesEncrypted = rpf.IsAESEncrypted,
                IsWritableEncryption = RpfFile.IsValidEncryption(rpf, recursive: false),
                EntryCount = rpf.EntryCount,
                FileCount = (int)rpf.TotalFileCount,
                FolderCount = (int)rpf.TotalFolderCount,
                ResourceCount = (int)rpf.TotalResourceCount,
                BinaryCount = (int)rpf.TotalBinaryFileCount,
                GrandTotalRpfCount = (int)rpf.GrandTotalRpfCount,
                GrandTotalFileCount = (int)rpf.GrandTotalFileCount,
                GrandTotalFolderCount = (int)rpf.GrandTotalFolderCount,
                NestedArchives = nested,
                LastError = rpf.LastError
            };
        }

        internal static ArchiveEntryDto ToEntryDto(RpfFile root, RpfEntry entry, Dictionary<RpfFileEntry, RpfFile> childMap)
        {
            var dto = new ArchiveEntryDto
            {
                Name = entry.Name ?? string.Empty,
                Path = entry.Path ?? entry.Name ?? string.Empty,
                RelativePath = NormalizeRelative(root, entry.Path ?? entry.Name ?? string.Empty),
                Extension = Path.GetExtension(entry.Name ?? string.Empty).ToLowerInvariant(),
                OwnerArchivePath = entry.File?.Path ?? root?.Name ?? string.Empty
            };

            if (entry is RpfDirectoryEntry dir)
            {
                dto.EntryKind = "directory";
                dto.DirectoryChildCount = (dir.Directories?.Count ?? 0) + (dir.Files?.Count ?? 0);
            }
            else if (entry is RpfResourceFileEntry re)
            {
                dto.EntryKind = "resource";
                dto.SizeBytes = re.GetFileSize();
                dto.UncompressedSizeBytes = re.GetFileSize();
                dto.IsEncrypted = re.IsEncrypted;
                dto.ResourceVersion = (uint)re.Version;
                dto.SystemSizeBytes = re.SystemSize;
                dto.GraphicsSizeBytes = re.GraphicsSize;
            }
            else if (entry is RpfBinaryFileEntry be)
            {
                dto.EntryKind = (be.Name != null && be.Name.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase)) ||
                    (childMap != null && childMap.ContainsKey(be))
                    ? "nested_rpf"
                    : "binary";
                dto.SizeBytes = be.GetFileSize();
                dto.UncompressedSizeBytes = be.FileUncompressedSize;
                dto.IsEncrypted = be.IsEncrypted;
            }
            else if (entry is RpfFileEntry fe)
            {
                dto.EntryKind = "file";
                dto.SizeBytes = fe.GetFileSize();
                dto.IsEncrypted = fe.IsEncrypted;
            }

            return dto;
        }

        internal static string NormalizeRelative(RpfFile root, string entryPath)
        {
            if (string.IsNullOrWhiteSpace(entryPath)) return string.Empty;
            var clean = entryPath.Replace('/', '\\').Trim('\\');
            var rootName = (root?.Name ?? string.Empty).Trim('\\');
            if (!string.IsNullOrEmpty(rootName))
            {
                if (clean.Equals(rootName, StringComparison.OrdinalIgnoreCase)) return string.Empty;
                if (clean.StartsWith(rootName + "\\", StringComparison.OrdinalIgnoreCase))
                    return clean[(rootName.Length + 1)..];
            }
            return clean;
        }

        private static string NormalizeMatchPath(string path) =>
            (path ?? string.Empty).Trim().Replace('/', '\\').Trim('\\').ToLowerInvariant();

        private static string NormalizeExtensionFilter(string extension)
        {
            if (string.IsNullOrWhiteSpace(extension)) return null;
            var trimmed = extension.Trim().ToLowerInvariant();
            return trimmed.StartsWith('.') ? trimmed : "." + trimmed;
        }

        private static Regex BuildOptionalWildcardRegex(string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return null;
            if (query.IndexOf('*') < 0 && query.IndexOf('?') < 0) return null;
            return new Regex("^" + Regex.Escape(query.Trim()).Replace("\\*", ".*").Replace("\\?", ".") + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        private static string GetEntryKind(RpfFileEntry fe) =>
            fe is RpfResourceFileEntry ? "resource" :
            (fe.Name?.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) == true ? "nested_rpf" : "binary");

        private static string ClassifyExtensionCategory(string ext) => ext switch
        {
            ".ydr" or ".ydd" or ".yft" => "Models (YDR/YDD/YFT)",
            ".ytd" or ".dds" or ".png" => "Textures (YTD/DDS)",
            ".ybn" => "Collisions (YBN)",
            ".ymap" or ".ytyp" or ".ymf" => "Map & Archetypes (YMAP/YTYP/YMF)",
            ".ymt" or ".meta" or ".xml" or ".pso" => "Metadata (YMT/XML/META)",
            ".ycd" => "Animations (YCD)",
            ".ypt" => "Particles (YPT)",
            ".ysc" => "Scripts (YSC)",
            ".awc" or ".rel" => "Audio (AWC/REL)",
            ".fxc" => "Shaders (FXC)",
            ".rpf" => "Nested Archives (RPF)",
            _ => "Other"
        };

        private static string CsvEscape(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0
                ? "\"" + s.Replace("\"", "\"\"") + "\""
                : s;
        }
    }
}
