// CodeWalker.AI/Services/ModsWorkspaceService.cs
using CodeWalker.AI.Security;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.AI.Services
{
    public sealed class ModsLoaderFileDto
    {
        public string Name { get; set; }
        public string RelativePath { get; set; }
        public string FullPath { get; set; }
        public long SizeBytes { get; set; }
    }

    public sealed class ModsArchiveOverrideDto
    {
        public string RelativePath { get; set; }
        public string FullPath { get; set; }
        public long SizeBytes { get; set; }
        public string HeaderEncryption { get; set; }
        public DateTime LastModifiedUtc { get; set; }
    }

    public sealed class ModsStatusDto
    {
        public string GameDirectory { get; set; }
        public bool GameDirectoryExists { get; set; }
        public bool IsEnhancedGen9 { get; set; }
        public bool IsLegacy { get; set; }
        public string ModsDirectory { get; set; }
        public bool ModsDirectoryExists { get; set; }
        public bool LoaderDetected { get; set; }
        public List<ModsLoaderFileDto> DetectedLoaders { get; set; } = new List<ModsLoaderFileDto>();
        public int OverriddenArchiveCount { get; set; }
        public List<ModsArchiveOverrideDto> OverriddenArchives { get; set; } = new List<ModsArchiveOverrideDto>();
        public bool ReadyForMods { get; set; }
        public List<string> Warnings { get; set; } = new List<string>();
        public string Guidance { get; set; }
    }

    public sealed class ModsPrepareResultDto
    {
        public string GameDirectory { get; set; }
        public string SourceArchivePath { get; set; }
        public string ModsArchivePath { get; set; }
        public string ArchiveRelativePath { get; set; }
        public bool AlreadyExisted { get; set; }
        public bool Copied { get; set; }
        public bool Sha256Verified { get; set; }
        public string Sha256 { get; set; }
        public long SizeBytes { get; set; }
        public string HeaderEncryption { get; set; }
        public string Message { get; set; }
    }

    /// <summary>
    /// Manages safe GTA V (Legacy &amp; Enhanced/Gen9) modding via the &lt;game_dir&gt;\mods folder
    /// (OpenRPF / RageOpenV / ASI loaders) without ever mutating original game archives.
    /// </summary>
    public sealed class ModsWorkspaceService
    {
        private static readonly string[] KnownLoaderFiles =
        {
            "OpenRPF.asi",
            "RageOpenV.asi",
            "OpenIV.asi",
            "ScriptHookV.dll",
            "dinput8.dll",
            "dsound.dll"
        };

        private readonly RpfWorkspaceService workspace;
        private readonly McpSecurityPolicy security;

        public ModsWorkspaceService(RpfWorkspaceService workspace, McpSecurityPolicy security)
        {
            this.workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
            this.security = security ?? throw new ArgumentNullException(nameof(security));
        }

        public async Task<ModsStatusDto> GetModsStatusAsync(string gameDir, CancellationToken ct = default)
        {
            var resolvedGameDir = ResolveGameDir(gameDir);
            var safeGameDir = security.ValidateFileSystemPath(resolvedGameDir, mustExist: false, expectDirectory: true);

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var dto = new ModsStatusDto
                {
                    GameDirectory = safeGameDir,
                    GameDirectoryExists = Directory.Exists(safeGameDir),
                    ModsDirectory = Path.Combine(safeGameDir, "mods")
                };

                if (!dto.GameDirectoryExists)
                {
                    dto.Warnings.Add($"Game directory does not exist: {safeGameDir}");
                    dto.Guidance = "Specify a valid GTA V installation directory containing GTA5_Enhanced.exe or GTA5.exe.";
                    return dto;
                }

                dto.IsEnhancedGen9 = File.Exists(Path.Combine(safeGameDir, "GTA5_Enhanced.exe"));
                dto.IsLegacy = File.Exists(Path.Combine(safeGameDir, "GTA5.exe"));
                dto.ModsDirectoryExists = Directory.Exists(dto.ModsDirectory);

                if (!dto.IsEnhancedGen9 && !dto.IsLegacy)
                {
                    dto.Warnings.Add("Neither GTA5_Enhanced.exe nor GTA5.exe was found in game_dir.");
                }

                var searchDirs = new[]
                {
                    safeGameDir,
                    Path.Combine(safeGameDir, "scripts"),
                    Path.Combine(safeGameDir, "plugins")
                };

                var seenLoaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var dir in searchDirs)
                {
                    if (!Directory.Exists(dir)) continue;
                    foreach (var loaderName in KnownLoaderFiles)
                    {
                        var candidate = Path.Combine(dir, loaderName);
                        if (!File.Exists(candidate) || !seenLoaders.Add(candidate)) continue;
                        var fi = new FileInfo(candidate);
                        dto.DetectedLoaders.Add(new ModsLoaderFileDto
                        {
                            Name = fi.Name,
                            RelativePath = Path.GetRelativePath(safeGameDir, fi.FullName),
                            FullPath = fi.FullName,
                            SizeBytes = fi.Length
                        });
                    }
                }

                var hasAsiLoader = dto.DetectedLoaders.Any(l =>
                    l.Name.Equals("dinput8.dll", StringComparison.OrdinalIgnoreCase) ||
                    l.Name.Equals("dsound.dll", StringComparison.OrdinalIgnoreCase));
                var hasModsAsi = dto.DetectedLoaders.Any(l =>
                    l.Name.Equals("OpenRPF.asi", StringComparison.OrdinalIgnoreCase) ||
                    l.Name.Equals("RageOpenV.asi", StringComparison.OrdinalIgnoreCase) ||
                    l.Name.Equals("OpenIV.asi", StringComparison.OrdinalIgnoreCase));

                dto.LoaderDetected = hasAsiLoader && hasModsAsi;

                if (dto.IsEnhancedGen9 && dto.DetectedLoaders.Any(l => l.Name.Equals("OpenIV.asi", StringComparison.OrdinalIgnoreCase)) &&
                    !dto.DetectedLoaders.Any(l => l.Name.Equals("OpenRPF.asi", StringComparison.OrdinalIgnoreCase) || l.Name.Equals("RageOpenV.asi", StringComparison.OrdinalIgnoreCase)))
                {
                    dto.Warnings.Add("Legacy OpenIV.asi detected in GTA V Enhanced directory; Enhanced (Gen9) requires OpenRPF.asi or RageOpenV.asi.");
                }
                if (!hasAsiLoader)
                {
                    dto.Warnings.Add("No ASI proxy DLL (dinput8.dll / dsound.dll) detected in game_dir.");
                }
                if (!hasModsAsi)
                {
                    dto.Warnings.Add("No RPF mods loader (OpenRPF.asi / RageOpenV.asi) detected in game_dir.");
                }

                if (dto.ModsDirectoryExists)
                {
                    foreach (var rpfFile in Directory.EnumerateFiles(dto.ModsDirectory, "*.rpf", SearchOption.AllDirectories)
                        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                    {
                        ct.ThrowIfCancellationRequested();
                        var fi = new FileInfo(rpfFile);
                        dto.OverriddenArchives.Add(new ModsArchiveOverrideDto
                        {
                            RelativePath = Path.GetRelativePath(dto.ModsDirectory, fi.FullName),
                            FullPath = fi.FullName,
                            SizeBytes = fi.Length,
                            HeaderEncryption = ReadHeaderEncryptionLabel(fi.FullName),
                            LastModifiedUtc = fi.LastWriteTimeUtc
                        });
                    }
                    dto.OverriddenArchiveCount = dto.OverriddenArchives.Count;
                }
                else
                {
                    dto.Warnings.Add("mods directory does not exist yet (will be created automatically by mods_prepare_archive).");
                }

                dto.ReadyForMods = dto.GameDirectoryExists && (dto.IsEnhancedGen9 || dto.IsLegacy) && dto.LoaderDetected;
                dto.Guidance = dto.ReadyForMods
                    ? "Mods loader detected. Use mods_prepare_archive to copy an archive into mods\\ before editing."
                    : dto.IsEnhancedGen9
                        ? "Install an Enhanced (Gen9) ASI loader (dinput8.dll/dsound.dll) + OpenRPF.asi or RageOpenV.asi, disable BattlEye in Rockstar Launcher for Story Mode, and use mods_prepare_archive."
                        : "Install an ASI loader (dinput8.dll/dsound.dll) + OpenRPF.asi/OpenIV.asi and use mods_prepare_archive.";

                return dto;
            }, ct).ConfigureAwait(false);
        }

        public async Task<ModsPrepareResultDto> PrepareArchiveInModsAsync(
            string gameDir,
            string archiveRelativePath,
            CancellationToken ct = default)
        {
            security.EnsureAccessAllowed(ToolAccessLevel.WriteArchive, "mods_prepare_archive");

            var resolvedGameDir = ResolveGameDir(gameDir);
            var safeGameDir = security.ValidateFileSystemPath(resolvedGameDir, mustExist: true, expectDirectory: true);

            if (!File.Exists(Path.Combine(safeGameDir, "GTA5_Enhanced.exe")) &&
                !File.Exists(Path.Combine(safeGameDir, "GTA5.exe")))
            {
                throw new InvalidOperationException($"Directory '{safeGameDir}' does not appear to be a GTA V installation (missing GTA5_Enhanced.exe / GTA5.exe).");
            }

            if (string.IsNullOrWhiteSpace(archiveRelativePath))
                throw new ArgumentException("archive_relative_path is required (e.g. 'x64e.rpf' or 'update\\update.rpf').");

            var normalizedRel = archiveRelativePath.Trim().Replace('/', '\\').TrimStart('\\');
            if (Path.IsPathRooted(normalizedRel) || normalizedRel.Contains("..", StringComparison.Ordinal))
                throw new UnauthorizedAccessException("archive_relative_path must be a relative path inside game_dir without '..' traversal.");

            if (normalizedRel.Equals("mods", StringComparison.OrdinalIgnoreCase) ||
                normalizedRel.StartsWith("mods\\", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("archive_relative_path must specify the original archive relative to game_dir (e.g. 'x64e.rpf'), not already prefixed with 'mods\\'.");
            }

            if (!normalizedRel.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("archive_relative_path must point to a .rpf archive.");

            var sourcePath = Path.GetFullPath(Path.Combine(safeGameDir, normalizedRel));
            if (!McpSecurityPolicy.IsInsideDirectory(sourcePath, safeGameDir))
                throw new UnauthorizedAccessException("Resolved source archive escapes game_dir.");

            if (!File.Exists(sourcePath))
                throw new FileNotFoundException($"Original game archive not found: {sourcePath}");

            var modsRoot = Path.GetFullPath(Path.Combine(safeGameDir, "mods"));
            var destPath = Path.GetFullPath(Path.Combine(modsRoot, normalizedRel));

            // Strict guard: destination MUST be inside <game_dir>\mods\
            if (!McpSecurityPolicy.IsInsideDirectory(destPath, modsRoot))
                throw new UnauthorizedAccessException($"Destination '{destPath}' is outside '{modsRoot}'.");

            security.EnsureModsOnlyWriteAllowed(destPath, safeGameDir);

            using (await workspace.WriteCoordinator.AcquireWriteLockAsync(destPath, ct).ConfigureAwait(false))
            {
                if (File.Exists(destPath))
                {
                    var existingInfo = new FileInfo(destPath);
                    var existingHash = await ComputeSha256Async(destPath, ct).ConfigureAwait(false);
                    return new ModsPrepareResultDto
                    {
                        GameDirectory = safeGameDir,
                        SourceArchivePath = sourcePath,
                        ModsArchivePath = destPath,
                        ArchiveRelativePath = normalizedRel,
                        AlreadyExisted = true,
                        Copied = false,
                        Sha256Verified = false,
                        Sha256 = existingHash,
                        SizeBytes = existingInfo.Length,
                        HeaderEncryption = ReadHeaderEncryptionLabel(destPath),
                        Message = $"Archive already exists in mods\\ ('{destPath}'); existing file was preserved without overwriting."
                    };
                }

                var destParent = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(destParent))
                    Directory.CreateDirectory(destParent);

                var tempPath = destPath + ".rpfwalker-copy.tmp";
                try
                {
                    string srcHash;
                    long totalBytes;
                    using (var srcStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true))
                    using (var dstStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true))
                    using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                    {
                        var buffer = new byte[1024 * 1024];
                        totalBytes = 0;
                        int read;
                        while ((read = await srcStream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                        {
                            sha.AppendData(buffer, 0, read);
                            await dstStream.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                            totalBytes += read;
                        }
                        await dstStream.FlushAsync(ct).ConfigureAwait(false);
                        srcHash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
                    }

                    // Independent read-back SHA-256 verification of the copied file
                    var dstHash = await ComputeSha256Async(tempPath, ct).ConfigureAwait(false);
                    if (!string.Equals(srcHash, dstHash, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException($"SHA-256 verification failed after copying '{normalizedRel}' to mods\\. Source={srcHash}, Copy={dstHash}.");
                    }

                    File.Move(tempPath, destPath, overwrite: false);

                    return new ModsPrepareResultDto
                    {
                        GameDirectory = safeGameDir,
                        SourceArchivePath = sourcePath,
                        ModsArchivePath = destPath,
                        ArchiveRelativePath = normalizedRel,
                        AlreadyExisted = false,
                        Copied = true,
                        Sha256Verified = true,
                        Sha256 = dstHash,
                        SizeBytes = totalBytes,
                        HeaderEncryption = ReadHeaderEncryptionLabel(destPath),
                        Message = $"Copied '{normalizedRel}' into mods\\ and verified SHA-256 ({dstHash[..12]}…)."
                    };
                }
                catch
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                    throw;
                }
            }
        }

        private string ResolveGameDir(string explicitGameDir)
        {
            if (!string.IsNullOrWhiteSpace(explicitGameDir))
                return explicitGameDir.Trim();
            if (!string.IsNullOrWhiteSpace(workspace.GtaPath))
                return workspace.GtaPath;
            throw new ArgumentException("game_dir is required (or configure GTA V folder in RPF Walker settings).");
        }

        private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[1024 * 1024];
            int read;
            while ((read = await fs.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
            {
                sha.AppendData(buffer, 0, read);
            }
            return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        }

        private static string ReadHeaderEncryptionLabel(string rpfPath)
        {
            try
            {
                using var fs = new FileStream(rpfPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (fs.Length < 16) return "INVALID";
                Span<byte> hdr = stackalloc byte[16];
                if (fs.Read(hdr) < 16) return "INVALID";
                var magic = BitConverter.ToUInt32(hdr[..4]);
                if (magic != 0x52504637) return "NOT_RPF7";
                var enc = BitConverter.ToUInt32(hdr.Slice(12, 4));
                return enc switch
                {
                    0x4E45504F => "OPEN",
                    0x0FFFFFF9 => "AES",
                    0x0FEFFFFF => "NG",
                    0x00000000 => "NONE",
                    _ => $"0x{enc:X8}"
                };
            }
            catch
            {
                return "UNKNOWN";
            }
        }
    }
}
