// CodeWalker.AI/Security/McpSecurityPolicy.cs
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace CodeWalker.AI.Security
{
    public enum ToolAccessLevel
    {
        ReadOnly = 0,
        UiAction = 1,
        WriteArchive = 2,
        RepairArchive = 3,
        WriteFiles = 4
    }

    public enum ConfirmationStatus
    {
        Pending,
        Approved,
        Rejected,
        Applied,
        Expired,
        Failed
    }

    public sealed class PendingOperationPlan
    {
        public string PlanId { get; init; } = Guid.NewGuid().ToString("N");
        public string OperationType { get; init; } = string.Empty;
        public string ArchivePath { get; init; } = string.Empty;
        public string Summary { get; init; } = string.Empty;
        public List<string> AffectedEntries { get; init; } = new List<string>();
        public List<PlannedChangeItem> Changes { get; init; } = new List<PlannedChangeItem>();
        public string BackupPath { get; set; } = string.Empty;
        public string BackupSha256 { get; set; } = string.Empty;
        public bool BackupCreated { get; set; }
        public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
        public DateTime ExpiresUtc { get; init; } = DateTime.UtcNow.AddMinutes(30);
        public ConfirmationStatus Status { get; set; } = ConfirmationStatus.Pending;
        public string ApprovedBy { get; set; }
        public DateTime? ConfirmedUtc { get; set; }
        public string ExecutionResult { get; set; }

        public string DescribeForApproval()
        {
            var changes = Changes.Select(c => $"{c.Action}  {c.TargetEntryPath}  {c.NewName}  {c.SourceLocalPath}".Trim());
            return $"Разрешить изменение архива?\n{ArchivePath}\n{Summary}\n\n" +
                string.Join("\n", changes.Take(12)) +
                (Changes.Count > 12 ? $"\n… ещё {Changes.Count - 12}" : "");
        }
    }

    public sealed class PlannedChangeItem
    {
        public string Action { get; init; } = string.Empty; // add, replace, delete, mkdir, rename, defrag, archive_fix
        public string TargetEntryPath { get; init; } = string.Empty;
        public string SourceLocalPath { get; init; } = string.Empty;
        public string NewName { get; init; } = string.Empty;
        public long SourceSizeBytes { get; init; }
        /// <summary>SHA-256 of the source file at plan time: apply refuses bytes the user did not approve.</summary>
        public string SourceSha256 { get; init; } = string.Empty;
        public string Notes { get; init; } = string.Empty;
    }

    public sealed class McpSecurityPolicy
    {
        private readonly object sync = new object();
        private readonly HashSet<string> allowedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public volatile bool ReadOnlyMode = true;
        public bool RequireLocalAuthToken { get; set; } = false;
        public string LocalAuthToken { get; set; }
        public long MaxInspectionFileBytes { get; set; } = 128L * 1024 * 1024;
        public long MaxExtractBytes { get; set; } = 256L * 1024 * 1024;
        public int MaxExtractFileCount { get; set; } = 500;
        public int MaxSearchResults { get; set; } = 2000;
        public int MaxEntriesPerListing { get; set; } = 5000;
        public int DefaultToolTimeoutSeconds { get; set; } = 60;

        public IReadOnlyCollection<string> AllowedRoots
        {
            get
            {
                lock (sync)
                {
                    return allowedRoots.ToArray();
                }
            }
        }

        public void SetAllowedRoots(IEnumerable<string> paths)
        {
            var next = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                if (!Path.IsPathFullyQualified(path))
                    throw new ArgumentException($"Укажите полный путь к папке: {path}");
                next.Add(Path.GetFullPath(path));
            }
            // Never expose the temporary unrestricted state during a settings update.
            lock (sync)
            {
                allowedRoots.Clear();
                allowedRoots.UnionWith(next);
            }
        }

        public bool ValidateAuthToken(string suppliedToken)
        {
            if (!RequireLocalAuthToken) return true;
            if (string.IsNullOrWhiteSpace(LocalAuthToken) || string.IsNullOrWhiteSpace(suppliedToken)) return false;
            var expected = Encoding.UTF8.GetBytes(LocalAuthToken);
            var actual = Encoding.UTF8.GetBytes(suppliedToken);
            return expected.Length == actual.Length && CryptographicOperations.FixedTimeEquals(expected, actual);
        }

        public void EnsureAccessAllowed(ToolAccessLevel level, string toolName)
        {
            if (level == ToolAccessLevel.ReadOnly || level == ToolAccessLevel.UiAction) return;
            if (level == ToolAccessLevel.WriteFiles && ReadOnlyMode)
                throw new UnauthorizedAccessException($"Tool '{toolName}' is disabled in READ-ONLY mode. Enable writing in the MCP panel.");
            if (ReadOnlyMode)
            {
                throw new UnauthorizedAccessException(
                    $"Tool '{toolName}' requires write/repair permission, but MCP server is in READ-ONLY mode. " +
                    "Enable write mode and explicitly confirm the operation plan before modifying archives.");
            }
        }

        /// <summary>
        /// Hard safety guard: prevents modifying original GTA V game archives outside &lt;game_dir&gt;\mods\.
        /// Detects the owning GTA V installation either from configuredGameDir or by walking ancestor folders
        /// for GTA5_Enhanced.exe / GTA5.exe.
        /// </summary>
        public void EnsureModsOnlyWriteAllowed(string targetArchivePath, string configuredGameDir = null)
        {
            if (string.IsNullOrWhiteSpace(targetArchivePath))
                throw new ArgumentException("Target archive path is required.");

            var fullTarget = Path.GetFullPath(targetArchivePath.Trim());
            RejectReparsePoints(fullTarget);
            var gameRoot = FindOwningGtaGameDirectory(fullTarget, configuredGameDir);
            if (string.IsNullOrEmpty(gameRoot))
                return; // Standalone/external archive outside any GTA V installation

            var modsRoot = NormalizeDirectoryPath(Path.Combine(gameRoot, "mods"));
            if (!IsInsideDirectory(fullTarget, modsRoot))
            {
                throw new UnauthorizedAccessException(
                    $"Modifying original GTA V game archive '{fullTarget}' is blocked. " +
                    $"Only archives inside '{modsRoot}' may be modified. " +
                    "Use mods_prepare_archive to copy the archive into mods\\ first.");
            }
        }

        public static string FindOwningGtaGameDirectory(string fullPath, string configuredGameDir = null)
        {
            if (!string.IsNullOrWhiteSpace(configuredGameDir) && Directory.Exists(configuredGameDir))
            {
                var normGame = NormalizeDirectoryPath(configuredGameDir);
                if (IsInsideDirectory(fullPath, normGame) &&
                    (File.Exists(Path.Combine(normGame, "GTA5_Enhanced.exe")) || File.Exists(Path.Combine(normGame, "GTA5.exe"))))
                {
                    return normGame;
                }
            }

            try
            {
                var dir = Directory.Exists(fullPath)
                    ? new DirectoryInfo(fullPath)
                    : new FileInfo(fullPath).Directory;
                while (dir != null)
                {
                    if (File.Exists(Path.Combine(dir.FullName, "GTA5_Enhanced.exe")) ||
                        File.Exists(Path.Combine(dir.FullName, "GTA5.exe")))
                    {
                        return NormalizeDirectoryPath(dir.FullName);
                    }
                    dir = dir.Parent;
                }
            }
            catch { }

            return null;
        }

        public static bool IsInsideDirectory(string fullPath, string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrWhiteSpace(directoryPath))
                return false;
            var normDir = NormalizeDirectoryPath(directoryPath);
            if (string.IsNullOrEmpty(normDir)) return false;
            // Separator-aware: "D:\GTA\mods_old\x.rpf" is NOT inside "D:\GTA\mods".
            return IsPathUnderRoot(fullPath, normDir);
        }

        /// <summary>
        /// Resolves and validates a host filesystem path against path traversal, alternate data streams,
        /// device paths, and configured allowed root directories.
        /// </summary>
        public string ValidateFileSystemPath(string rawPath, bool mustExist = false, bool expectDirectory = false)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                throw new ArgumentException("Path must not be empty.");

            var trimmed = rawPath.Trim();
            if (trimmed.IndexOf('\0') >= 0)
                throw new ArgumentException("Path contains null character.");

            if (trimmed.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                trimmed.StartsWith(@"\\.\", StringComparison.Ordinal))
                throw new UnauthorizedAccessException("Raw device paths are not permitted.");

            // Reject NTFS alternate data streams (colon outside drive prefix C:\)
            var colonSearchStart = trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':' ? 2 : 0;
            if (trimmed.IndexOf(':', colonSearchStart) >= 0)
                throw new UnauthorizedAccessException("Alternate data streams are not permitted.");

            // Reject raw traversal segments before normalization
            var rawSegments = trimmed.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (rawSegments.Any(s => s == ".."))
                throw new UnauthorizedAccessException("Path traversal ('..') is not permitted.");

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(trimmed);
            }
            catch (Exception ex)
            {
                throw new ArgumentException("Invalid path format: " + ex.Message, ex);
            }

            IReadOnlyCollection<string> roots;
            lock (sync)
            {
                roots = allowedRoots.Count > 0 ? allowedRoots.ToArray() : Array.Empty<string>();
            }

            if (roots.Count > 0)
            {
                var insideAllowed = roots.Any(root => IsPathUnderRoot(fullPath, root));
                if (!insideAllowed)
                {
                    throw new UnauthorizedAccessException(
                        $"Path '{fullPath}' is outside the allowed filesystem roots.");
                }
            }

            if (roots.Count > 0) RejectReparsePoints(fullPath);

            if (mustExist)
            {
                if (expectDirectory)
                {
                    if (!Directory.Exists(fullPath))
                        throw new DirectoryNotFoundException("Directory not found: " + fullPath);
                }
                else
                {
                    if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
                        throw new FileNotFoundException("Path not found: " + fullPath, fullPath);
                }
            }

            return fullPath;
        }

        /// <summary>
        /// Validates an archive-internal relative entry path against traversal or invalid characters.
        /// </summary>
        public static string ValidateArchiveEntryPath(string entryPath, bool allowEmpty = false)
        {
            if (string.IsNullOrWhiteSpace(entryPath))
            {
                if (allowEmpty) return string.Empty;
                throw new ArgumentException("Archive entry path must not be empty.");
            }

            var cleaned = entryPath.Trim().Replace('/', '\\');
            if (cleaned.IndexOf('\0') >= 0)
                throw new ArgumentException("Archive entry path contains null character.");

            if (Path.IsPathRooted(cleaned) || cleaned.StartsWith(@"\\", StringComparison.Ordinal))
                throw new UnauthorizedAccessException("Archive entry path must be relative to archive root.");

            var segments = cleaned.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            foreach (var seg in segments)
            {
                if (seg == "." || seg == "..")
                    throw new UnauthorizedAccessException("Archive entry path cannot contain '.' or '..' segments.");
                if (seg.IndexOfAny(new[] { ':', '*', '?', '"', '<', '>', '|' }) >= 0)
                    throw new ArgumentException("Archive entry path contains invalid character in segment: " + seg);
            }

            return string.Join("\\", segments);
        }

        private static void RejectReparsePoints(string path)
        {
            for (var current = path; current != null; current = Path.GetDirectoryName(current))
            {
                try
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        throw new UnauthorizedAccessException("Links and junctions are not allowed: " + current);
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
        }

        public static string CombineSafeOutputPath(string outputDir, string relativePath)
        {
            var fullRoot = Path.GetFullPath(outputDir);
            var safeRel = ValidateArchiveEntryPath(relativePath, allowEmpty: false);
            var combined = Path.GetFullPath(Path.Combine(fullRoot, safeRel));
            if (!IsPathUnderRoot(combined, fullRoot))
                throw new UnauthorizedAccessException("Output path escapes target extraction directory.");
            RejectReparsePoints(combined);
            return combined;
        }

        private static readonly HashSet<string> NeverOverwriteExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".rpf", ".exe", ".dll", ".asi", ".sys", ".bat", ".cmd", ".ps1", ".lnk", ".vbs", ".js", ".msi", ".scr"
        };

        /// <summary>
        /// Output-file validation for metadata export and screenshots:
        /// the extension must be one the tool actually produces, so they can no longer truncate an original
        /// .rpf archive or an executable by pointing output_path at it.
        /// </summary>
        public string ValidateOutputFilePath(string path, params string[] allowedExtensions)
        {
            var full = ValidateFileSystemPath(path, mustExist: false);
            var ext = Path.GetExtension(full);
            if (NeverOverwriteExtensions.Contains(ext) ||
                (allowedExtensions != null && allowedExtensions.Length > 0 &&
                 !allowedExtensions.Any(a => string.Equals(a, ext, StringComparison.OrdinalIgnoreCase))))
            {
                throw new UnauthorizedAccessException(
                    $"Output file '{Path.GetFileName(full)}' must have one of these extensions: {string.Join(", ", allowedExtensions ?? Array.Empty<string>())}.");
            }
            if (Directory.Exists(full))
                throw new ArgumentException("Output path is a directory, expected a file: " + full);
            return full;
        }

        public static bool IsPathUnderRoot(string candidateFullPath, string rootFullPath)
        {
            var cand = Path.GetFullPath(candidateFullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var root = Path.GetFullPath(rootFullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(cand, root, StringComparison.OrdinalIgnoreCase)) return true;
            return cand.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeDirectoryPath(string path)
        {
            try
            {
                var full = Path.GetFullPath(path.Trim());
                // Keep drive roots intact: "G:\" trimmed to "G:" made Path.Combine("G:", "mods") the
                // drive-RELATIVE "G:mods" (resolved against the per-drive current directory).
                if (string.Equals(Path.GetPathRoot(full), full, StringComparison.OrdinalIgnoreCase)) return full;
                return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return string.Empty;
            }
        }

        public static string GetOrCreateLocalTokenFile(string overrideDirectory = null)
        {
            overrideDirectory ??= Environment.GetEnvironmentVariable("RPF_EXPLORER_SETTINGS_DIR");
            var dir = !string.IsNullOrWhiteSpace(overrideDirectory)
                ? overrideDirectory
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RPF Walker");
            Directory.CreateDirectory(dir);
            var tokenPath = Path.Combine(dir, "mcp-auth.token");

            // The GUI and `RPF Walker.exe --mcp` start concurrently on first run. The old read-then-write let
            // both generate different tokens (last writer wins -> "Unauthorized bridge token" until restart),
            // and a read racing a write threw IOException, which aborted the whole AI/MCP initialisation of the
            // GUI (no pipe, no HTTP endpoint). Create the file atomically and retry transient sharing errors.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var existing = TryReadToken(tokenPath);
                    if (existing != null) return existing;

                    var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
                    var temp = tokenPath + "." + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
                    File.WriteAllText(temp, token, new UTF8Encoding(false));
                    try
                    {
                        if (File.Exists(tokenPath))
                        {
                            // Present but invalid (empty/truncated): replace it.
                            if (TryReadToken(tokenPath) is { } raced) return raced;
                            File.Move(temp, tokenPath, overwrite: true);
                        }
                        else
                        {
                            // Fails with IOException if another process created it in the meantime -> loop and read theirs.
                            File.Move(temp, tokenPath, overwrite: false);
                        }
                        return token;
                    }
                    finally
                    {
                        try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                    }
                }
                catch (IOException) when (attempt < 20)
                {
                    Thread.Sleep(50);
                }
                catch (UnauthorizedAccessException) when (attempt < 20)
                {
                    Thread.Sleep(50);
                }
            }
        }

        private static string TryReadToken(string tokenPath)
        {
            if (!File.Exists(tokenPath)) return null;
            using var fs = new FileStream(tokenPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            var existing = reader.ReadToEnd().Trim();
            return existing.Length >= 32 ? existing : null;
        }

        public static string GetDefaultPipeName()
        {
            var user = Environment.UserName ?? "user";
            var machine = Environment.MachineName ?? "local";
            var settings = Environment.GetEnvironmentVariable("RPF_EXPLORER_SETTINGS_DIR");
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(machine + "|" + user + "|" + settings))).Substring(0, 12).ToLowerInvariant();
            return "rpfwalker-mcp-bridge-v2-" + hash;
        }
    }

    public sealed class PendingConfirmationManager
    {
        private readonly ConcurrentDictionary<string, PendingOperationPlan> plans = new(StringComparer.OrdinalIgnoreCase);

        public event Action<PendingOperationPlan> PlanChanged;

        public PendingOperationPlan RegisterPlan(PendingOperationPlan plan)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            CleanupExpired();
            plans[plan.PlanId] = plan;
            PlanChanged?.Invoke(plan);
            return plan;
        }

        public PendingOperationPlan GetPlan(string planId)
        {
            if (string.IsNullOrWhiteSpace(planId)) return null;
            CleanupExpired();
            return plans.TryGetValue(planId, out var plan) ? plan : null;
        }

        public IReadOnlyList<PendingOperationPlan> ListPlans(bool includeCompleted = true)
        {
            CleanupExpired();
            var all = plans.Values.OrderByDescending(p => p.CreatedUtc).ToList();
            return includeCompleted ? all : all.Where(p => p.Status == ConfirmationStatus.Pending || p.Status == ConfirmationStatus.Approved).ToList();
        }

        public PendingOperationPlan Approve(string planId, string approvedBy = "user")
        {
            var plan = GetPlan(planId) ?? throw new KeyNotFoundException("Operation plan not found: " + planId);
            if (plan.Status == ConfirmationStatus.Expired)
                throw new InvalidOperationException("Operation plan has expired. Create a new plan.");
            if (plan.Status == ConfirmationStatus.Applied)
                throw new InvalidOperationException("Operation plan was already applied.");
            if (plan.Status == ConfirmationStatus.Rejected)
                throw new InvalidOperationException("Operation plan was already rejected.");

            plan.Status = ConfirmationStatus.Approved;
            plan.ApprovedBy = string.IsNullOrWhiteSpace(approvedBy) ? "user" : approvedBy;
            plan.ConfirmedUtc = DateTime.UtcNow;
            PlanChanged?.Invoke(plan);
            return plan;
        }

        public PendingOperationPlan Reject(string planId, string reason = "Rejected by user")
        {
            var plan = GetPlan(planId) ?? throw new KeyNotFoundException("Operation plan not found: " + planId);
            plan.Status = ConfirmationStatus.Rejected;
            plan.ExecutionResult = reason;
            plan.ConfirmedUtc = DateTime.UtcNow;
            PlanChanged?.Invoke(plan);
            return plan;
        }

        public void MarkApplied(string planId, string resultSummary)
        {
            if (plans.TryGetValue(planId, out var plan))
            {
                plan.Status = ConfirmationStatus.Applied;
                plan.ExecutionResult = resultSummary;
                PlanChanged?.Invoke(plan);
            }
        }

        public void MarkFailed(string planId, string error)
        {
            if (plans.TryGetValue(planId, out var plan))
            {
                plan.Status = ConfirmationStatus.Failed;
                plan.ExecutionResult = error;
                PlanChanged?.Invoke(plan);
            }
        }

        private void CleanupExpired()
        {
            var now = DateTime.UtcNow;
            foreach (var plan in plans.Values)
            {
                if ((plan.Status == ConfirmationStatus.Pending || plan.Status == ConfirmationStatus.Approved) && plan.ExpiresUtc < now)
                {
                    plan.Status = ConfirmationStatus.Expired;
                }
            }
        }
    }
}
