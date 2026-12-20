// CodeWalker.AI/Services/ArchiveDiagnosticsService.cs
using CodeWalker.AI.Security;
using CodeWalker.GameFiles;
using CodeWalker.ModernArchiveTools;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.AI.Services
{
    public sealed class ArchiveDiagnosticIssue
    {
        public string Code { get; init; }
        public string Severity { get; init; } // info, warning, error, critical
        public string Component { get; init; }
        public string Message { get; init; }
        public string RecommendedAction { get; init; }
    }

    public sealed class ArchiveDiagnosticReportDto
    {
        public string ArchivePath { get; set; }
        public bool Exists { get; set; }
        public long FileSizeBytes { get; set; }
        public bool ValidRpf7Header { get; set; }
        public string HeaderEncryption { get; set; }
        public bool StructureReadable { get; set; }
        public bool PayloadValidationPassed { get; set; }
        public bool ArchiveFixAvailable { get; set; }
        public bool NeedsArchiveFix { get; set; }
        public long ReclaimableFragmentationBytes { get; set; }
        public int NestedRpfCount { get; set; }
        public int OpenNestedRpfCount { get; set; }
        public List<ArchiveDiagnosticIssue> Issues { get; set; } = new List<ArchiveDiagnosticIssue>();
        public List<string> Errors { get; set; } = new List<string>();
    }

    public sealed class ArchiveRepairPreviewDto
    {
        public string ArchivePath { get; set; }
        public string ProposedAction { get; set; } // archive_fix, defrag, none
        public bool SafeToExecute { get; set; }
        public bool RequiresUserConfirmation { get; set; } = true;
        public bool WillCreateBackupFirst { get; set; } = true;
        public List<string> AffectedArchives { get; set; } = new List<string>();
        public List<string> Steps { get; set; } = new List<string>();
        public List<string> Risks { get; set; } = new List<string>();
        public string Notes { get; set; }
    }

    public sealed class ArchiveRepairExecutionDto
    {
        public string PlanId { get; set; }
        public string ArchivePath { get; set; }
        public bool Success { get; set; }
        public string ActionExecuted { get; set; }
        public string BackupPath { get; set; }
        public int? ScannedRpfCount { get; set; }
        public int? FixedRpfCount { get; set; }
        public int? AlreadyEncryptedCount { get; set; }
        public ArchiveValidationResultDto PostRepairValidation { get; set; }
        public string Message { get; set; }
    }

    /// <summary>
    /// Integrates existing RPFWalker ArchiveFix (NativeArchiveFix) and CodeWalker RPF validation/defrag.
    /// Strictly honors read-only defaults, creates verified backups before repair, and requires user confirmation.
    /// Does NOT implement unauthorized DRM bypass.
    /// </summary>
    public sealed class ArchiveDiagnosticsService
    {
        private const uint Rpf7Magic = 0x52504637; // "RPF7"
        private readonly RpfWorkspaceService workspace;
        private readonly McpSecurityPolicy security;
        private readonly PendingConfirmationManager confirmations;

        public ArchiveDiagnosticsService(
            RpfWorkspaceService workspace,
            McpSecurityPolicy security,
            PendingConfirmationManager confirmations)
        {
            this.workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
            this.security = security ?? throw new ArgumentNullException(nameof(security));
            this.confirmations = confirmations ?? throw new ArgumentNullException(nameof(confirmations));
        }

        public async Task<ArchiveDiagnosticReportDto> DiagnoseAsync(string archivePath, CancellationToken ct = default)
        {
            var fullPath = security.ValidateFileSystemPath(
                string.IsNullOrWhiteSpace(archivePath) ? workspace.ActiveArchivePath : archivePath,
                mustExist: false);

            var report = new ArchiveDiagnosticReportDto
            {
                ArchivePath = fullPath,
                Exists = File.Exists(fullPath),
                ArchiveFixAvailable = CheckArchiveFixAvailable()
            };

            if (!report.Exists)
            {
                report.Errors.Add("Archive file does not exist: " + fullPath);
                report.Issues.Add(new ArchiveDiagnosticIssue
                {
                    Code = "FILE_NOT_FOUND", Severity = "critical", Component = "filesystem",
                    Message = "Archive file not found on disk.", RecommendedAction = "Verify archive path."
                });
                return report;
            }

            report.FileSizeBytes = new FileInfo(fullPath).Length;

            // Step 1: Raw 16-byte RPF7 header check
            await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                Span<byte> header = stackalloc byte[16];
                using var fs = File.Open(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var read = fs.Read(header);
                if (read < 16 || BinaryPrimitives.ReadUInt32LittleEndian(header) != Rpf7Magic)
                {
                    report.ValidRpf7Header = false;
                    report.Errors.Add("Invalid RPF7 magic header.");
                    report.Issues.Add(new ArchiveDiagnosticIssue
                    {
                        Code = "INVALID_MAGIC", Severity = "critical", Component = "header",
                        Message = "File does not begin with RPF7 signature (0x52504637).",
                        RecommendedAction = "Restore archive from backup; file is truncated or not an RPF7 archive."
                    });
                    return;
                }

                report.ValidRpf7Header = true;
                var enc = (RpfEncryption)BinaryPrimitives.ReadUInt32LittleEndian(header[12..]);
                report.HeaderEncryption = enc.ToString();
                if (enc == RpfEncryption.OPEN || enc == RpfEncryption.NONE)
                {
                    report.NeedsArchiveFix = true;
                    report.Issues.Add(new ArchiveDiagnosticIssue
                    {
                        Code = "OPEN_ARCHIVE_HEADER", Severity = "warning", Component = "header",
                        Message = $"Archive header encryption is '{enc}'. Standard GTA V runtime expects NG encryption for modified mod archives (ArchiveFix).",
                        RecommendedAction = "Run ArchiveFix (NG re-encryption) if deploying this archive into GTA V."
                    });
                }
            }, ct).ConfigureAwait(false);

            if (!report.ValidRpf7Header) return report;

            // Step 2: Deep validation & payload check
            var validation = await workspace.ValidateArchiveAsync(fullPath, 48, ct).ConfigureAwait(false);
            report.StructureReadable = validation.ArchivesScanned > 0;
            report.PayloadValidationPassed = validation.IsValid;
            report.Errors.AddRange(validation.Errors);

            foreach (var err in validation.Errors)
            {
                report.Issues.Add(new ArchiveDiagnosticIssue
                {
                    Code = "VALIDATION_ERROR", Severity = "error", Component = "structure",
                    Message = err, RecommendedAction = "Inspect affected entry or restore from clean backup."
                });
            }
            foreach (var warn in validation.Warnings)
            {
                report.Issues.Add(new ArchiveDiagnosticIssue
                {
                    Code = "SCAN_WARNING", Severity = "warning", Component = "structure",
                    Message = warn, RecommendedAction = "Verify GTA V keys and nested archive integrity."
                });
            }

            // Step 3: Check nested archives & fragmentation if readable
            if (report.StructureReadable)
            {
                try
                {
                    var rpf = await workspace.EnsureArchiveOpenAsync(fullPath, ct).ConfigureAwait(false);
                    var nested = RpfWorkspaceService.EnumerateAllArchives(rpf).Skip(1).ToList();
                    report.NestedRpfCount = nested.Count;
                    report.OpenNestedRpfCount = nested.Count(a => a.Encryption == RpfEncryption.OPEN || a.Encryption == RpfEncryption.NONE);
                    if (report.OpenNestedRpfCount > 0)
                    {
                        report.NeedsArchiveFix = true;
                        report.Issues.Add(new ArchiveDiagnosticIssue
                        {
                            Code = "OPEN_NESTED_RPF", Severity = "warning", Component = "nested_rpf",
                            Message = $"{report.OpenNestedRpfCount} nested RPF archive(s) have OPEN encryption.",
                            RecommendedAction = "Run full recursive ArchiveFix to re-encrypt nested OPEN archives to NG."
                        });
                    }

                    var defragSize = rpf.GetDefragmentedFileSize(true);
                    report.ReclaimableFragmentationBytes = Math.Max(0, report.FileSizeBytes - defragSize);
                    if (report.ReclaimableFragmentationBytes > 1024 * 1024)
                    {
                        report.Issues.Add(new ArchiveDiagnosticIssue
                        {
                            Code = "FRAGMENTATION", Severity = "info", Component = "layout",
                            Message = $"Archive has ~{report.ReclaimableFragmentationBytes / (1024.0 * 1024.0):F2} MiB of reclaimable slack space.",
                            RecommendedAction = "Run archive defragmentation after creating a backup."
                        });
                    }
                }
                catch (Exception ex)
                {
                    report.Issues.Add(new ArchiveDiagnosticIssue
                    {
                        Code = "ANALYSIS_INCOMPLETE", Severity = "warning", Component = "analysis",
                        Message = ex.Message, RecommendedAction = "Verify encryption keys."
                    });
                }
            }

            return report;
        }

        public async Task<ArchiveRepairPreviewDto> PreviewRepairAsync(string archivePath, string repairAction = "auto", CancellationToken ct = default)
        {
            var diag = await DiagnoseAsync(archivePath, ct).ConfigureAwait(false);
            var action = (repairAction ?? "auto").Trim().ToLowerInvariant();
            if (action is not ("auto" or "archive_fix" or "defrag"))
                throw new ArgumentException($"Unsupported repair_action '{repairAction}'. Use auto, archive_fix or defrag (archive_convert_encryption converts OPEN/NG).");
            // Defrag rewrites every nested header, which CodeWalker can only do for OPEN/NONE tables.
            var allOpen = diag.HeaderEncryption == "OPEN" && diag.OpenNestedRpfCount == diag.NestedRpfCount;
            if (action == "auto")
            {
                if (diag.NeedsArchiveFix && diag.ArchiveFixAvailable) action = "archive_fix";
                else if (diag.ReclaimableFragmentationBytes > 512 * 1024 && allOpen) action = "defrag";
                else action = "none";
            }

            var preview = new ArchiveRepairPreviewDto
            {
                ArchivePath = diag.ArchivePath,
                ProposedAction = action,
                AffectedArchives = new List<string> { diag.ArchivePath }
            };

            if (action == "archive_fix")
            {
                preview.SafeToExecute = diag.Exists && diag.ValidRpf7Header && diag.ArchiveFixAvailable;
                preview.Steps.Add("1. Create durable SHA-256 verified backup of the archive.");
                preview.Steps.Add("2. Run existing RPFWalker NativeArchiveFix (rpf_native_archive_fix_full_cancellable) across root and nested OPEN archives.");
                preview.Steps.Add("3. Reopen and validate the repaired archive structure and payload integrity.");
                preview.Steps.Add("4. Roll back automatically from backup if post-repair validation fails.");
                if (!diag.ArchiveFixAvailable)
                    preview.Risks.Add("Native rpf_native.dll or ArchiveFix crypto tables (gtav_ng_key.dat / encrypt tables) were not found.");
                preview.Notes = "Uses existing RPFWalker NativeArchiveFix backend without duplicating logic.";
            }
            else if (action == "defrag")
            {
                preview.SafeToExecute = diag.Exists && diag.StructureReadable && allOpen;
                preview.Steps.Add("1. Create durable SHA-256 verified backup of the archive.");
                preview.Steps.Add("2. Run CodeWalker RpfFile.Defragment(rpf, recursive: true).");
                preview.Steps.Add("3. Reopen and verify archive readability and size reduction.");
                if (diag.HeaderEncryption != "OPEN")
                    preview.Risks.Add($"Archive encryption is {diag.HeaderEncryption}; CodeWalker in-place defrag requires an OPEN archive.");
                if (diag.OpenNestedRpfCount != diag.NestedRpfCount)
                    preview.Risks.Add($"{diag.NestedRpfCount - diag.OpenNestedRpfCount} nested archive(s) are not OPEN; defrag would fail. Convert to OPEN first (archive_convert_encryption target=OPEN).");
            }
            else
            {
                preview.SafeToExecute = false;
                preview.RequiresUserConfirmation = false;
                preview.Notes = diag.Errors.Count == 0
                    ? "No repair action required; archive passed diagnostics."
                    : "Automated repair cannot fix structural corruption; restore from a known-good backup.";
            }

            return preview;
        }

        public async Task<PendingOperationPlan> CreateRecoveryPlanAsync(string archivePath, string repairAction = "auto", CancellationToken ct = default)
        {
            var preview = await PreviewRepairAsync(archivePath, repairAction, ct).ConfigureAwait(false);
            if (preview.ProposedAction == "none")
                throw new InvalidOperationException(preview.Notes);
            if (!preview.SafeToExecute)
            {
                // Registering an unsafe plan only led to a full backup + restore cycle after the user approved it.
                throw new InvalidOperationException(
                    $"Repair '{preview.ProposedAction}' cannot run safely on this archive: " +
                    (preview.Risks.Count > 0 ? string.Join("; ", preview.Risks) : "preconditions not met."));
            }

            var plan = new PendingOperationPlan
            {
                OperationType = "archive_repair",
                ArchivePath = preview.ArchivePath,
                Summary = $"Archive repair ({preview.ProposedAction}) on '{Path.GetFileName(preview.ArchivePath)}'",
                AffectedEntries = preview.AffectedArchives,
                Changes = new List<PlannedChangeItem>
                {
                    new PlannedChangeItem
                    {
                        Action = preview.ProposedAction,
                        TargetEntryPath = preview.ArchivePath,
                        Notes = string.Join(" | ", preview.Steps)
                    }
                }
            };

            return confirmations.RegisterPlan(plan);
        }

        public async Task<PendingOperationPlan> CreateConvertEncryptionPlanAsync(
            string archivePath,
            string targetEncryption,
            bool recursive = true,
            CancellationToken ct = default)
        {
            var fullPath = security.ValidateFileSystemPath(
                string.IsNullOrWhiteSpace(archivePath) ? workspace.ActiveArchivePath : archivePath,
                mustExist: true);

            var target = (targetEncryption ?? string.Empty).Trim().ToUpperInvariant();
            if (target is not ("OPEN" or "NG"))
                throw new ArgumentException("target must be 'OPEN' or 'NG'.");

            if (target == "NG" && !CheckArchiveFixAvailable())
                throw new InvalidOperationException("Native ArchiveFix (rpf_native.dll + Cryptokeys tables) is not available for NG re-encryption.");
            if (target == "NG" && !recursive)
                throw new ArgumentException("NG conversion via NativeArchiveFix is always recursive (every nested OPEN archive is re-encrypted); pass recursive=true.");

            var action = target == "OPEN" ? "convert_open" : "convert_ng";
            var diag = await DiagnoseAsync(fullPath, ct).ConfigureAwait(false);
            if (!diag.ValidRpf7Header)
                throw new InvalidDataException($"Archive '{fullPath}' does not have a valid RPF7 header.");

            var plan = new PendingOperationPlan
            {
                OperationType = "archive_repair",
                ArchivePath = fullPath,
                Summary = $"Convert encryption to {target} (recursive={recursive}) on '{Path.GetFileName(fullPath)}'",
                AffectedEntries = new List<string> { fullPath },
                Changes = new List<PlannedChangeItem>
                {
                    new PlannedChangeItem
                    {
                        Action = action,
                        TargetEntryPath = fullPath,
                        NewName = recursive ? "recursive" : "single",
                        Notes = target == "OPEN"
                            ? $"1. Create SHA-256 backup. 2. Run CodeWalker RpfFile.EnsureValidEncryption(recursive={recursive}) to convert to OPEN. 3. Validate archive."
                            : "1. Create SHA-256 backup. 2. Run NativeArchiveFix to re-encrypt archive(s) to NG. 3. Validate archive."
                    }
                }
            };

            return confirmations.RegisterPlan(plan);
        }

        public async Task<ArchiveRepairExecutionDto> ExecuteConfirmedRepairAsync(string planId, CancellationToken ct = default)
        {
            security.EnsureAccessAllowed(ToolAccessLevel.RepairArchive, "archive_repair_execute");

            var plan = confirmations.GetPlan(planId)
                ?? throw new KeyNotFoundException("Repair plan not found: " + planId);

            if (!string.Equals(plan.OperationType, "archive_repair", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Plan '{planId}' is type '{plan.OperationType}', not 'archive_repair'.");

            if (plan.Status != ConfirmationStatus.Approved)
                throw new InvalidOperationException(
                    $"Repair plan '{planId}' is '{plan.Status}'. Explicit user confirmation is mandatory before executing repair.");

            var primaryChange = plan.Changes.FirstOrDefault();
            var action = primaryChange?.Action ?? "archive_fix";
            var recursive = !string.Equals(primaryChange?.NewName, "single", StringComparison.OrdinalIgnoreCase);

            if (action is not ("archive_fix" or "convert_ng" or "convert_open" or "defrag"))
                throw new NotSupportedException("Unsupported repair action: " + action);

            if ((action is "archive_fix" or "convert_ng") && !CheckArchiveFixAvailable())
                throw new InvalidOperationException("Native ArchiveFix (rpf_native.dll + Cryptokeys tables) is not available.");

            using (await workspace.WriteCoordinator.AcquireWriteLockAsync(plan.ArchivePath, ct).ConfigureAwait(false))
            {
                security.EnsureAccessAllowed(ToolAccessLevel.RepairArchive, "archive_repair_execute");
                security.EnsureModsOnlyWriteAllowed(security.ValidateFileSystemPath(plan.ArchivePath, true), workspace.GtaPath);
                if (plan.Status != ConfirmationStatus.Approved)
                    throw new InvalidOperationException($"Repair plan '{planId}' is '{plan.Status}' (it was executed concurrently).");

                // Read-only preflight before the (multi-GB) backup.
                HashSet<string> preexistingUnreadable;
                try
                {
                    preexistingUnreadable = await Task.Run(() =>
                    {
                        RpfKeyInitializer.EnsureLoaded(workspace.GtaPath, workspace.GtaGen9, out _, out _);
                        var scan = RpfWorkspaceService.LoadAndScanRpf(plan.ArchivePath, ct);
                        if (action == "defrag" && !RpfFile.IsValidEncryption(scan, recursive: true))
                            throw new InvalidOperationException($"Archive '{plan.ArchivePath}' (or a nested archive) is not OPEN ({scan.Encryption}); convert it to OPEN first (archive_convert_encryption target=OPEN), defrag, then re-encrypt to NG.");
                        return RpfWorkspaceService.CollectUnreadableArchives(scan);
                    }, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    confirmations.MarkFailed(plan.PlanId, $"Repair '{action}' preflight failed, nothing was written (archive untouched): {ex.Message}");
                    throw;
                }

                var backup = await workspace.CreateBackupAsync(plan.ArchivePath, reason: "repair-" + plan.PlanId, ct: ct).ConfigureAwait(false);
                plan.BackupPath = backup.BackupFilePath;
                plan.BackupSha256 = backup.Sha256;
                plan.BackupCreated = true;

                var mutationStarted = false;
                try
                {
                    int? scanned = null, fixedCount = null, alreadyEncrypted = null;
                    ct.ThrowIfCancellationRequested();
                    mutationStarted = true;
                    if (action == "archive_fix" || action == "convert_ng")
                    {
                        var res = await Task.Run(() => RpfWorkspaceService.RunNativeArchiveFix(plan.ArchivePath, ct), ct).ConfigureAwait(false);
                        scanned = res.Scanned;
                        fixedCount = res.Fixed;
                        alreadyEncrypted = res.AlreadyEncrypted;
                    }
                    else if (action == "convert_open")
                    {
                        await Task.Run(() =>
                        {
                            RpfKeyInitializer.EnsureLoaded(workspace.GtaPath, workspace.GtaGen9, out _, out _);
                            var rpf = RpfWorkspaceService.LoadAndScanRpf(plan.ArchivePath, ct);
                            if (!RpfFile.IsValidEncryption(rpf, recursive: recursive))
                            {
                                if (!RpfFile.EnsureValidEncryption(rpf, _ => true, recursive: recursive))
                                {
                                    throw new InvalidOperationException($"Failed to convert archive '{plan.ArchivePath}' encryption to OPEN.");
                                }
                            }
                        }, ct).ConfigureAwait(false);
                    }
                    else if (action == "defrag")
                    {
                        await Task.Run(() =>
                        {
                            RpfKeyInitializer.EnsureLoaded(workspace.GtaPath, workspace.GtaGen9, out _, out _);
                            var rpf = RpfWorkspaceService.LoadAndScanRpf(plan.ArchivePath, ct);
                            // Defragment rewrites every (nested) header; CodeWalker can only write OPEN tables here,
                            // an NG archive would fail half-way with "tables not loaded".
                            if (!RpfFile.IsValidEncryption(rpf, recursive: true))
                                throw new InvalidOperationException($"Archive '{plan.ArchivePath}' (or a nested archive) is not OPEN ({rpf.Encryption}); convert it to OPEN first (archive_convert_encryption target=OPEN), defrag, then re-encrypt to NG.");
                            RpfFile.Defragment(rpf, null, recursive: true);
                        }, ct).ConfigureAwait(false);
                    }

                    workspace.CloseArchive(plan.ArchivePath);
                    var validation = await workspace.ValidateArchiveAsync(plan.ArchivePath, 32, ct, preexistingUnreadable).ConfigureAwait(false);
                    if (!validation.IsValid)
                    {
                        // NOTE: must not call workspace.RestoreBackupAsync here - it takes the same (non re-entrant)
                        // archive write lock we already hold, which dead-locked the call forever.
                        await workspace.RestoreBackupNoLockAsync(backup.BackupFilePath, plan.ArchivePath, backup.Sha256, CancellationToken.None).ConfigureAwait(false);
                        var err = "Post-repair validation failed; rolled back from backup: " + string.Join("; ", validation.Errors);
                        confirmations.MarkFailed(plan.PlanId, err);
                        throw new InvalidDataException(err);
                    }

                    confirmations.MarkApplied(plan.PlanId, $"Repair '{action}' completed and validated.");
                    return new ArchiveRepairExecutionDto
                    {
                        PlanId = plan.PlanId,
                        ArchivePath = plan.ArchivePath,
                        Success = true,
                        ActionExecuted = action,
                        BackupPath = backup.BackupFilePath,
                        ScannedRpfCount = scanned,
                        FixedRpfCount = fixedCount,
                        AlreadyEncryptedCount = alreadyEncrypted,
                        PostRepairValidation = validation,
                        Message = $"Repair '{action}' succeeded and archive validated cleanly."
                    };
                }
                catch (Exception ex)
                {
                    if (plan.Status != ConfirmationStatus.Failed && !mutationStarted)
                    {
                        // Cancelled between backup and the first write: the archive is untouched.
                        workspace.CloseArchive(plan.ArchivePath);
                        confirmations.MarkFailed(plan.PlanId, $"Repair '{action}' aborted before any change was written (archive untouched): {ex.Message}");
                    }
                    else if (plan.Status != ConfirmationStatus.Failed)
                    {
                        // Any failure/cancel after the backup (half-done convert_open/defrag, NativeArchiveFix error)
                        // must put the original archive back instead of leaving it half-modified.
                        workspace.CloseArchive(plan.ArchivePath);
                        try
                        {
                            await Task.Run(() => RpfWorkspaceService.RestoreFileFromBackup(backup.BackupFilePath, plan.ArchivePath, backup.Sha256, CancellationToken.None)).ConfigureAwait(false);
                            confirmations.MarkFailed(plan.PlanId, $"Repair '{action}' failed and was rolled back to backup '{backup.BackupFilePath}': {ex.Message}");
                        }
                        catch (Exception rex)
                        {
                            var fatal = $"Repair '{action}' failed ({ex.Message}) AND the automatic rollback failed ({rex.Message}). " +
                                        $"Restore manually from the verified backup '{backup.BackupFilePath}' (SHA-256 {backup.Sha256}).";
                            confirmations.MarkFailed(plan.PlanId, fatal);
                            throw new IOException(fatal, new AggregateException(ex, rex));
                        }
                    }
                    throw;
                }
            }
        }

        private static int archiveFixAvailableCache; // 0 = unknown, 1 = yes, 2 = no

        /// <summary>
        /// Same table search as NativeArchiveFix itself (it used to look in fewer folders and blocked working
        /// setups with tables in archive-fix-cli\ or onyx-rpf-utility\keys\), plus a check that the loaded
        /// rpf_native.dll actually exports the cancellable ArchiveFix entry point (a stale DLL failed later).
        /// </summary>
        public static bool CheckArchiveFixAvailable()
        {
            var cached = Volatile.Read(ref archiveFixAvailableCache);
            if (cached != 0) return cached == 1;
            var available = false;
            try
            {
                if (NativeArchiveFix.FindDataDirectory() != null)
                {
                    var dll = Path.Combine(AppContext.BaseDirectory, "rpf_native.dll");
                    if (File.Exists(dll) && NativeLibrary.TryLoad(dll, out var handle))
                    {
                        available = NativeLibrary.TryGetExport(handle, "rpf_native_archive_fix_full_cancellable", out _);
                    }
                }
            }
            catch
            {
                available = false;
            }
            // Only cache a positive answer: tables may be copied in while the app runs.
            if (available) Volatile.Write(ref archiveFixAvailableCache, 1);
            return available;
        }
    }
}
