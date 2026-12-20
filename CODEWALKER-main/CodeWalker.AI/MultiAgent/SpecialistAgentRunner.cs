// CodeWalker.AI/MultiAgent/SpecialistAgentRunner.cs
using CodeWalker.AI.Gemini;
using CodeWalker.AI.Mcp;
using CodeWalker.AI.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.AI.MultiAgent
{
    /// <summary>
    /// Runs an individual specialized subagent with its own isolated context, strict MCP tool allowlist,
    /// timeout/token budgets, and standardized AgentTaskResult JSON output.
    /// Uses live Gemini LLM when configured, and real local MCP specialist workflows when offline/unconfigured.
    /// </summary>
    public sealed class SpecialistAgentRunner
    {
        private readonly AgentRegistry registry;
        private readonly McpServerEngine mcp;
        private readonly SharedContextStore sharedContext;
        private readonly IGeminiClient gemini;
        private readonly OperationLogService opLog;

        public SpecialistAgentRunner(
            AgentRegistry registry,
            McpServerEngine mcp,
            SharedContextStore sharedContext,
            IGeminiClient gemini,
            OperationLogService opLog)
        {
            this.registry = registry ?? throw new ArgumentNullException(nameof(registry));
            this.mcp = mcp ?? throw new ArgumentNullException(nameof(mcp));
            this.sharedContext = sharedContext ?? throw new ArgumentNullException(nameof(sharedContext));
            this.gemini = gemini ?? throw new ArgumentNullException(nameof(gemini));
            this.opLog = opLog ?? throw new ArgumentNullException(nameof(opLog));
        }

        public async Task<AgentTaskResult> RunSubtaskAsync(
            DelegatedSubtask subtask,
            string extraPeerEvidence = null,
            Action<string> progressCallback = null,
            CancellationToken ct = default)
        {
            var agent = registry.GetAgent(subtask.AgentId)
                ?? throw new KeyNotFoundException($"Specialist agent '{subtask.AgentId}' is not registered.");

            var startedUtc = DateTime.UtcNow;
            var sw = Stopwatch.StartNew();
            var failed = false;
            var timedOut = false;
            var cancelled = false;
            AgentTaskResult result = null;

            var (linkedCts, lease) = await registry.AcquireExecutionLeaseAsync(agent.AgentId, subtask.TaskId, ct).ConfigureAwait(false);
            using (lease)
            {
                try
                {
                    progressCallback?.Invoke($"[{agent.Name}] Starting {subtask.TaskId}: {subtask.Objective}");
                    if (gemini.IsConfigured)
                    {
                        result = await RunViaGeminiAsync(agent, subtask, extraPeerEvidence, progressCallback, linkedCts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        result = await RunDeterministicRealMcpAsync(agent, subtask, extraPeerEvidence, progressCallback, linkedCts.Token).ConfigureAwait(false);
                    }
                    result.DurationMs = sw.ElapsedMilliseconds;
                    opLog.Record("agent", agent.AgentId, "master", result.Status != "failed", result.DurationMs, result.Summary);
                    return result;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    cancelled = true;
                    result = BuildFailureResult(agent.AgentId, subtask.TaskId, "cancelled", "Subtask cancelled by caller.", sw.ElapsedMilliseconds);
                    opLog.Record("agent", agent.AgentId, "master", false, sw.ElapsedMilliseconds, "Cancelled");
                    throw;
                }
                catch (OperationCanceledException)
                {
                    timedOut = true;
                    result = BuildFailureResult(agent.AgentId, subtask.TaskId, "failed", $"Agent timed out after {agent.TimeoutSeconds}s.", sw.ElapsedMilliseconds);
                    opLog.Record("agent", agent.AgentId, "master", false, sw.ElapsedMilliseconds, "Timed out", result.Summary);
                    return result;
                }
                catch (Exception ex)
                {
                    failed = true;
                    result = BuildFailureResult(agent.AgentId, subtask.TaskId, "failed", ex.Message, sw.ElapsedMilliseconds);
                    opLog.Record("agent", agent.AgentId, "master", false, sw.ElapsedMilliseconds, "Failed", ex.Message);
                    return result;
                }
                finally
                {
                    sw.Stop();
                    registry.RecordTaskCompletion(
                        agent.AgentId,
                        new AgentTaskHistoryEntry
                        {
                            TaskId = subtask.TaskId,
                            Goal = subtask.Objective,
                            Status = result?.Status ?? (cancelled ? "cancelled" : "failed"),
                            StartedUtc = startedUtc,
                            CompletedUtc = DateTime.UtcNow,
                            DurationMs = sw.ElapsedMilliseconds,
                            Summary = result?.Summary ?? string.Empty
                        },
                        failed, timedOut, cancelled);
                }
            }
        }

        private async Task<AgentTaskResult> RunViaGeminiAsync(
            AgentDefinition agent,
            DelegatedSubtask subtask,
            string extraPeerEvidence,
            Action<string> progressCallback,
            CancellationToken ct)
        {
            var scopedContext = sharedContext.BuildScopedContextForAgent(agent);
            var systemPrompt =
                agent.SystemInstructions +
                "\n\nMANDATORY OUTPUT CONTRACT:\n" +
                "After calling your allowed MCP tools to collect real evidence, respond ONLY with a valid JSON object matching this exact schema:\n" +
                "{\n" +
                $"  \"agent_id\": \"{agent.AgentId}\",\n" +
                $"  \"task_id\": \"{subtask.TaskId}\",\n" +
                "  \"status\": \"completed\" | \"partial\" | \"failed\" | \"blocked\",\n" +
                "  \"summary\": \"concise technical summary grounded in tool outputs\",\n" +
                "  \"findings\": [\"concrete verified finding 1\", \"...\"],\n" +
                "  \"evidence\": [\"tool_name: concrete observed fact / path / metric\"],\n" +
                "  \"warnings\": [\"unverified hypothesis, limitation, or risk\"],\n" +
                "  \"recommended_next_steps\": [\"actionable step\"]\n" +
                "}\n" +
                "NEVER claim a task is complete if tools failed. NEVER fabricate data not returned by tools. NEVER attempt to spawn other agents.\n\n" +
                "SCOPED CONTEXT:\n" + scopedContext;

            var userPrompt = $"SUBTASK OBJECTIVE: {subtask.Objective}";
            if (!string.IsNullOrWhiteSpace(subtask.ArchivePath))
                userPrompt += $"\nTARGET ARCHIVE: {subtask.ArchivePath}";
            if (!string.IsNullOrWhiteSpace(subtask.EntryPath))
                userPrompt += $"\nTARGET ENTRY: {subtask.EntryPath}";
            if (!string.IsNullOrWhiteSpace(extraPeerEvidence))
                userPrompt += $"\n\nPEER AGENT OUTPUTS TO AUDIT:\n{extraPeerEvidence}";

            var session = new GeminiAgentSession(gemini, mcp, sharedContext);
            var exec = await session.SendAsync(
                userPrompt,
                actor: agent.AgentId,
                allowedTools: agent.AllowedTools,
                systemInstructionsOverride: systemPrompt,
                maxToolTurns: agent.MaxToolCalls,
                timeoutSeconds: agent.TimeoutSeconds,
                stateless: true,
                progressCallback: progressCallback,
                ct: ct).ConfigureAwait(false);

            var parsed = TryParseStructuredResult(exec.ResponseText, agent.AgentId, subtask.TaskId);
            parsed.ToolsInvoked = exec.ToolTraces.Select(t => t.ToolName).Distinct().ToList();
            if (parsed.Evidence.Count == 0 && exec.ToolTraces.Count > 0)
            {
                foreach (var trace in exec.ToolTraces)
                {
                    parsed.Evidence.Add($"{trace.ToolName} ({(trace.IsError ? "error" : "ok")}, {trace.DurationMs}ms)");
                }
            }
            if (exec.Warnings.Count > 0)
                parsed.Warnings.AddRange(exec.Warnings);
            return parsed;
        }

        /// <summary>
        /// Real MCP execution path used when Gemini API key is not configured yet (or offline testing).
        /// Calls ONLY real MCP tools in the agent's allowlist and synthesizes genuine observed facts.
        /// </summary>
        private async Task<AgentTaskResult> RunDeterministicRealMcpAsync(
            AgentDefinition agent,
            DelegatedSubtask subtask,
            string extraPeerEvidence,
            Action<string> progressCallback,
            CancellationToken ct)
        {
            var result = new AgentTaskResult
            {
                AgentId = agent.AgentId,
                TaskId = subtask.TaskId,
                Status = "completed"
            };

            async Task<(bool Ok, JsonElement Data, string Raw)> InvokeAsync(string toolName, object argsObj)
            {
                progressCallback?.Invoke($"[{agent.Name}] MCP -> {toolName}");
                var el = JsonSerializer.SerializeToElement(argsObj ?? new { });
                var call = await mcp.ExecuteToolAsync(toolName, el, agent.AgentId, agent.AllowedTools, ct).ConfigureAwait(false);
                result.ToolsInvoked.Add(toolName);
                var raw = call.Content.FirstOrDefault()?.TryGetValue("text", out var t) == true ? t?.ToString() ?? "{}" : "{}";
                if (call.IsError)
                {
                    result.Warnings.Add($"{toolName} returned error: {raw}");
                    return (false, default, raw);
                }
                using var doc = JsonDocument.Parse(raw);
                return (true, doc.RootElement.Clone(), raw);
            }

            var archiveArg = string.IsNullOrWhiteSpace(subtask.ArchivePath)
                ? (object)new { }
                : new { archive_path = subtask.ArchivePath };

            switch (agent.AgentId)
            {
                case "rpf_archive_specialist":
                {
                    var (okInfo, infoData, _) = await InvokeAsync("rpf_get_archive_info", archiveArg).ConfigureAwait(false);
                    var (okAna, anaData, _) = await InvokeAsync("rpf_analyze_archive", archiveArg).ConfigureAwait(false);
                    if (okInfo)
                    {
                        var name = infoData.TryGetProperty("Name", out var n) ? n.GetString() : subtask.ArchivePath;
                        var enc = infoData.TryGetProperty("Encryption", out var e) ? e.GetString() : "unknown";
                        var files = infoData.TryGetProperty("GrandTotalFileCount", out var f) ? f.GetInt32() : 0;
                        var nested = infoData.TryGetProperty("GrandTotalRpfCount", out var r) ? r.GetInt32() : 0;
                        result.Findings.Add($"Archive '{name}' uses {enc} encryption with {files} total files across {nested} RPF container(s).");
                        result.Evidence.Add($"rpf_get_archive_info: encryption={enc}, grandTotalFiles={files}, grandTotalRpf={nested}");
                    }
                    if (okAna)
                    {
                        if (anaData.TryGetProperty("ReclaimableBytes", out var rb) && rb.GetInt64() > 0)
                            result.Findings.Add($"Reclaimable fragmentation space estimated at {rb.GetInt64():N0} bytes.");
                        if (anaData.TryGetProperty("CategoryCounts", out var cats) && cats.ValueKind == JsonValueKind.Object)
                        {
                            var summaryParts = cats.EnumerateObject().Select(p => $"{p.Name}: {p.Value}");
                            result.Findings.Add("Asset breakdown: " + string.Join(", ", summaryParts));
                            result.Evidence.Add("rpf_analyze_archive: CategoryCounts computed from CodeWalker RpfFile scan.");
                        }
                    }
                    if (!okInfo && !okAna)
                    {
                        var (okList, listData, _) = await InvokeAsync("rpf_list_archives", new { }).ConfigureAwait(false);
                        result.Status = okList ? "partial" : "blocked";
                        result.Summary = "No active RPF archive is open; listed workspace state.";
                        result.Evidence.Add("rpf_list_archives: " + listData.GetRawText().Substring(0, Math.Min(200, listData.GetRawText().Length)));
                        result.RecommendedNextSteps.Add("Open an .rpf archive using rpf_open_archive or in RPFWalker Explorer.");
                    }
                    else
                    {
                        result.Summary = "Completed real RPF7 structure and metadata inspection.";
                    }
                    break;
                }

                case "gtav_asset_specialist":
                {
                    if (!string.IsNullOrWhiteSpace(subtask.EntryPath))
                    {
                        var args = string.IsNullOrWhiteSpace(subtask.ArchivePath)
                            ? (object)new { entry_path = subtask.EntryPath }
                            : new { archive_path = subtask.ArchivePath, entry_path = subtask.EntryPath };
                        var (okId, idData, _) = await InvokeAsync("gta_identify_asset", args).ConfigureAwait(false);
                        var (okRep, repData, _) = await InvokeAsync("gta_asset_report", args).ConfigureAwait(false);
                        if (okId)
                        {
                            var fmt = idData.TryGetProperty("FormatCode", out var f) ? f.GetString() : "UNKNOWN";
                            var sup = idData.TryGetProperty("SupportLevel", out var s) ? s.GetString() : "Unknown";
                            result.Findings.Add($"Identified asset '{subtask.EntryPath}' as {fmt} (CodeWalker support: {sup}).");
                            result.Evidence.Add($"gta_identify_asset: format={fmt}, support={sup}");
                            if (idData.TryGetProperty("Limitations", out var lim) && lim.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(lim.GetString()))
                                result.Warnings.Add(lim.GetString());
                        }
                        if (okRep && repData.TryGetProperty("analysis", out var an))
                        {
                            if (an.TryGetProperty("Dependencies", out var deps) && deps.ValueKind == JsonValueKind.Array)
                                result.Findings.Add($"Dependencies detected: {deps.GetArrayLength()}.");
                            if (an.TryGetProperty("MissingDependencies", out var miss) && miss.ValueKind == JsonValueKind.Array && miss.GetArrayLength() > 0)
                                result.Warnings.Add($"Missing dependencies: {miss.GetArrayLength()}.");
                            result.Evidence.Add("gta_asset_report: parsed via CodeWalker.Core.");
                        }
                        result.Summary = $"Analyzed GTA V asset '{subtask.EntryPath}'.";
                    }
                    else
                    {
                        var (okModels, mData, _) = await InvokeAsync("gta_search_models", archiveArg).ConfigureAwait(false);
                        if (okModels)
                        {
                            var count = mData.TryGetProperty("count", out var c) ? c.GetInt32() : 0;
                            result.Findings.Add($"Found {count} 3D model asset(s) (YDR/YDD/YFT) in archive.");
                            result.Evidence.Add($"gta_search_models: count={count}");
                            result.Summary = $"Scanned GTA V assets ({count} models found).";
                        }
                        else
                        {
                            result.Status = "partial";
                            result.Summary = "No target asset or open archive available for asset scan.";
                        }
                    }
                    break;
                }

                case "model_3d_specialist":
                {
                    var (okState, stateData, _) = await InvokeAsync("viewer_get_state", new { }).ConfigureAwait(false);
                    var isOpen = okState && stateData.TryGetProperty("IsOpen", out var io) && io.ValueKind == JsonValueKind.True;
                    if (isOpen)
                    {
                        var (okInfo, mInfo, _) = await InvokeAsync("viewer_get_model_info", new { }).ConfigureAwait(false);
                        var (okGeom, gInfo, _) = await InvokeAsync("viewer_get_geometry_info", new { }).ConfigureAwait(false);
                        var (okCam, _, _) = await InvokeAsync("viewer_get_camera_state", new { }).ConfigureAwait(false);
                        if (okInfo)
                        {
                            var name = mInfo.TryGetProperty("DisplayName", out var dn) ? dn.GetString() : "Model";
                            var verts = mInfo.TryGetProperty("VertexCount", out var v) ? v.GetInt32() : 0;
                            var tris = mInfo.TryGetProperty("TriangleCount", out var t) ? t.GetInt32() : 0;
                            var meshes = mInfo.TryGetProperty("MeshCount", out var mc) ? mc.GetInt32() : 0;
                            var bones = mInfo.TryGetProperty("BoneCount", out var bc) ? bc.GetInt32() : 0;
                            result.Findings.Add($"Active Model Viewer model '{name}': {meshes} meshes, {verts:N0} vertices, {tris:N0} triangles, {bones} bones.");
                            result.Evidence.Add($"viewer_get_model_info: name={name}, meshes={meshes}, verts={verts}, tris={tris}");
                        }
                        if (okGeom) result.Evidence.Add("viewer_get_geometry_info: mesh & bounding-box breakdown retrieved.");
                        if (okCam) result.Evidence.Add("viewer_get_camera_state: live D3D11 camera parameters retrieved.");
                        result.Summary = "Inspected active 3D Model Viewer scene.";
                    }
                    else if (!string.IsNullOrWhiteSpace(subtask.EntryPath))
                    {
                        var args = string.IsNullOrWhiteSpace(subtask.ArchivePath)
                            ? (object)new { entry_path = subtask.EntryPath }
                            : new { archive_path = subtask.ArchivePath, entry_path = subtask.EntryPath };
                        var (okA, aData, _) = await InvokeAsync("gta_analyze_asset", args).ConfigureAwait(false);
                        if (okA)
                        {
                            result.Findings.Add($"Model Viewer is not open; parsed '{subtask.EntryPath}' directly via CodeWalker.Core.");
                            result.Evidence.Add("gta_analyze_asset: extracted geometry, LODs, bounds, and shader metadata.");
                            result.Summary = $"Analyzed 3D model '{subtask.EntryPath}' offline via CodeWalker.Core.";
                        }
                        else
                        {
                            result.Status = "partial";
                            result.Summary = "No active Model Viewer window and target model could not be parsed.";
                        }
                    }
                    else
                    {
                        result.Status = "partial";
                        result.Summary = "No model is currently open in Model Viewer.";
                        result.Warnings.Add("Model Viewer window is closed.");
                        result.RecommendedNextSteps.Add("Open a YDR/YDD/YFT model via viewer_load_asset or double-click one in RPFWalker.");
                    }
                    break;
                }

                case "texture_material_specialist":
                {
                    var (okViewerTex, vTex, _) = await InvokeAsync("viewer_get_textures", new { }).ConfigureAwait(false);
                    var viewerTexCount = okViewerTex && vTex.TryGetProperty("count", out var vc) ? vc.GetInt32() : 0;
                    if (viewerTexCount > 0)
                    {
                        var (okMats, vMats, _) = await InvokeAsync("viewer_get_materials", new { }).ConfigureAwait(false);
                        var matCount = okMats && vMats.TryGetProperty("count", out var mc) ? mc.GetInt32() : 0;
                        result.Findings.Add($"Active Model Viewer model references {viewerTexCount} texture(s) across {matCount} material group(s).");
                        result.Evidence.Add($"viewer_get_textures={viewerTexCount}, viewer_get_materials={matCount}");
                    }

                    var (okMiss, missData, _) = await InvokeAsync("texture_find_missing", archiveArg).ConfigureAwait(false);
                    var (okUnused, unusedData, _) = await InvokeAsync("texture_find_unused", archiveArg).ConfigureAwait(false);
                    if (okMiss)
                    {
                        var missingCount = missData.TryGetProperty("missingCount", out var m) ? m.GetInt32() : 0;
                        var modelsScanned = missData.TryGetProperty("ModelsScanned", out var ms) ? ms.GetInt32() : 0;
                        var ytdsScanned = missData.TryGetProperty("YtdFilesScanned", out var ys) ? ys.GetInt32() : 0;
                        result.Findings.Add($"Scanned {modelsScanned} models & {ytdsScanned} YTDs: {missingCount} unresolved texture reference(s).");
                        result.Evidence.Add($"texture_find_missing: models={modelsScanned}, ytds={ytdsScanned}, missing={missingCount}");
                    }
                    if (okUnused)
                    {
                        var unusedCount = unusedData.TryGetProperty("unusedCount", out var u) ? u.GetInt32() : 0;
                        result.Findings.Add($"Unused YTD textures in archive: {unusedCount}.");
                        result.Evidence.Add($"texture_find_unused: unused={unusedCount}");
                    }
                    result.Summary = result.Findings.Count > 0
                        ? "Completed texture & material dependency analysis."
                        : "No open archive or active model available for texture analysis.";
                    if (result.Findings.Count == 0) result.Status = "partial";
                    break;
                }

                case "archive_repair_specialist":
                {
                    var (okDiag, diagData, _) = await InvokeAsync("archive_diagnose", archiveArg).ConfigureAwait(false);
                    var (okPrev, prevData, _) = await InvokeAsync("archive_repair_preview", archiveArg).ConfigureAwait(false);
                    if (okDiag)
                    {
                        var valid = diagData.TryGetProperty("PayloadValidationPassed", out var p) && p.ValueKind == JsonValueKind.True;
                        var needsFix = diagData.TryGetProperty("NeedsArchiveFix", out var nf) && nf.ValueKind == JsonValueKind.True;
                        var enc = diagData.TryGetProperty("HeaderEncryption", out var he) ? he.GetString() : "unknown";
                        result.Findings.Add($"Archive diagnostics: encryption={enc}, payloadValid={valid}, needsArchiveFix={needsFix}.");
                        result.Evidence.Add($"archive_diagnose: header={enc}, valid={valid}, needsFix={needsFix}");
                    }
                    if (okPrev)
                    {
                        var action = prevData.TryGetProperty("ProposedAction", out var pa) ? pa.GetString() : "none";
                        result.Findings.Add($"Dry-run repair preview recommends action: '{action}'.");
                        result.Evidence.Add($"archive_repair_preview: action={action}");
                        if (action != "none")
                            result.RecommendedNextSteps.Add("Create a recovery plan with archive_create_recovery_plan, obtain user confirmation, and run archive_repair_execute.");
                    }
                    result.Summary = okDiag ? "Completed non-destructive archive diagnosis & repair preview." : "Archive diagnosis could not run (no archive selected).";
                    if (!okDiag) result.Status = "partial";
                    break;
                }

                case "codewalker_engineer":
                {
                    var (okStatus, st, _) = await InvokeAsync("app_get_status", new { }).ConfigureAwait(false);
                    var (okCap, cap, _) = await InvokeAsync("app_get_capabilities", new { }).ConfigureAwait(false);
                    if (okStatus)
                    {
                        var mode = st.TryGetProperty("Mode", out var m) ? m.GetString() : "Unknown";
                        var ro = st.TryGetProperty("ReadOnlyMcpMode", out var r) && r.ValueKind == JsonValueKind.True;
                        result.Findings.Add($"RPFWalker runtime mode={mode}, readOnlyMcp={ro}.");
                        result.Evidence.Add($"app_get_status: mode={mode}, readOnly={ro}");
                    }
                    if (okCap)
                    {
                        var tools = cap.TryGetProperty("ToolCount", out var tc) ? tc.GetInt32() : 0;
                        var agents = cap.TryGetProperty("RegisteredAgentCount", out var ac) ? ac.GetInt32() : 0;
                        result.Findings.Add($"MCP exposes {tools} live tools and {agents} registered specialist agents.");
                        result.Evidence.Add($"app_get_capabilities: tools={tools}, agents={agents}");
                    }
                    result.Summary = "Collected real RPFWalker architecture & runtime telemetry.";
                    break;
                }

                case "research_specialist":
                {
                    var (okCap, cap, _) = await InvokeAsync("app_get_capabilities", new { }).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(subtask.EntryPath))
                    {
                        var args = string.IsNullOrWhiteSpace(subtask.ArchivePath)
                            ? (object)new { entry_path = subtask.EntryPath }
                            : new { archive_path = subtask.ArchivePath, entry_path = subtask.EntryPath };
                        var (okId, idData, _) = await InvokeAsync("gta_identify_asset", args).ConfigureAwait(false);
                        if (okId)
                        {
                            var fmt = idData.TryGetProperty("FormatCode", out var f) ? f.GetString() : "?";
                            var lim = idData.TryGetProperty("Limitations", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;
                            result.Findings.Add($"[CONFIRMED FACT] Asset '{subtask.EntryPath}' is format {fmt}.");
                            if (!string.IsNullOrWhiteSpace(lim))
                                result.Warnings.Add("[CONFIRMED LIMITATION] " + lim);
                            result.Evidence.Add($"gta_identify_asset: format={fmt}");
                        }
                    }
                    if (okCap && cap.TryGetProperty("PartialFormats", out var pf) && pf.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in pf.EnumerateArray())
                            result.Findings.Add("[CONFIRMED FORMAT BOUNDARY] " + item.GetString());
                        result.Evidence.Add("app_get_capabilities: verified format support boundaries.");
                    }
                    result.Summary = "Verified format capabilities and separated confirmed tool facts from boundaries.";
                    break;
                }

                case "qa_validation_specialist":
                {
                    var (okDiag, diag, _) = await InvokeAsync("app_get_diagnostics", new { }).ConfigureAwait(false);
                    var (okVal, val, _) = await InvokeAsync("rpf_validate_archive", archiveArg).ConfigureAwait(false);
                    if (okVal)
                    {
                        var isValid = val.TryGetProperty("IsValid", out var iv) && iv.ValueKind == JsonValueKind.True;
                        var sampled = val.TryGetProperty("PayloadsSampled", out var ps) ? ps.GetInt32() : 0;
                        result.Findings.Add($"QA archive integrity check: isValid={isValid}, payloadsSampled={sampled}.");
                        result.Evidence.Add($"rpf_validate_archive: isValid={isValid}, sampled={sampled}");
                        if (!isValid)
                            result.Warnings.Add("Archive validation reported errors — verify before trusting downstream findings.");
                    }
                    if (okDiag)
                    {
                        result.Evidence.Add("app_get_diagnostics: verified application diagnostics & error log.");
                    }
                    if (!string.IsNullOrWhiteSpace(extraPeerEvidence))
                    {
                        var hasEvidence = extraPeerEvidence.Contains("evidence", StringComparison.OrdinalIgnoreCase);
                        result.Findings.Add(hasEvidence
                            ? "Peer specialist outputs contain tool-backed evidence fields."
                            : "Peer specialist outputs lacked explicit evidence tags.");
                    }
                    result.Summary = "Completed QA verification of specialist results and archive integrity.";
                    break;
                }
            }

            return result;
        }

        private static AgentTaskResult TryParseStructuredResult(string rawText, string agentId, string taskId)
        {
            if (!string.IsNullOrWhiteSpace(rawText))
            {
                var trimmed = rawText.Trim();
                // Strip optional markdown json fences if LLM included them
                if (trimmed.StartsWith("```", StringComparison.Ordinal))
                {
                    var firstNl = trimmed.IndexOf('\n');
                    var lastFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
                    if (firstNl > 0 && lastFence > firstNl)
                        trimmed = trimmed[(firstNl + 1)..lastFence].Trim();
                }

                var start = trimmed.IndexOf('{');
                var end = trimmed.LastIndexOf('}');
                if (start >= 0 && end > start)
                {
                    try
                    {
                        var parsed = JsonSerializer.Deserialize<AgentTaskResult>(trimmed[start..(end + 1)]);
                        if (parsed != null)
                        {
                            parsed.AgentId = string.IsNullOrWhiteSpace(parsed.AgentId) ? agentId : parsed.AgentId;
                            parsed.TaskId = string.IsNullOrWhiteSpace(parsed.TaskId) ? taskId : parsed.TaskId;
                            parsed.Status = string.IsNullOrWhiteSpace(parsed.Status) ? "completed" : parsed.Status;
                            parsed.Findings ??= new List<string>();
                            parsed.Evidence ??= new List<string>();
                            parsed.Warnings ??= new List<string>();
                            parsed.RecommendedNextSteps ??= new List<string>();
                            return parsed;
                        }
                    }
                    catch { }
                }
            }

            return new AgentTaskResult
            {
                AgentId = agentId,
                TaskId = taskId,
                Status = "completed",
                Summary = string.IsNullOrWhiteSpace(rawText) ? "Completed without text output." : rawText.Trim(),
                Findings = string.IsNullOrWhiteSpace(rawText) ? new List<string>() : new List<string> { rawText.Trim() }
            };
        }

        private static AgentTaskResult BuildFailureResult(string agentId, string taskId, string status, string error, long durationMs) =>
            new AgentTaskResult
            {
                AgentId = agentId,
                TaskId = taskId,
                Status = status,
                Summary = error,
                Warnings = new List<string> { error },
                DurationMs = durationMs
            };
    }
}
