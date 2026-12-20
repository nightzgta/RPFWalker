// CodeWalker.AI/MultiAgent/MasterOrchestrator.cs
using CodeWalker.AI.Bridge;
using CodeWalker.AI.Gemini;
using CodeWalker.AI.Mcp;
using CodeWalker.AI.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.AI.MultiAgent
{
    /// <summary>
    /// Phase 16.1, 16.4, 16.7: RPFWalker Master Agent (Orchestrator).
    /// Decomposes complex requests, delegates exclusively to specialized subagents, executes independent
    /// read-only tasks in parallel with CancellationToken, serializes archive-mutating work, detects
    /// contradictions across specialists, retries failed subtasks, runs QA verification, and synthesizes one answer.
    /// </summary>
    public sealed class MasterOrchestrator
    {
        public const string MasterAgentId = "rpfwalker_master";

        private readonly AgentRegistry registry;
        private readonly SpecialistAgentRunner runner;
        private readonly SharedContextStore sharedContext;
        private readonly IApplicationBridge bridge;
        private readonly RpfWorkspaceService workspace;
        private readonly IGeminiClient gemini;
        private readonly OperationLogService opLog;

        public bool UsesGemini => gemini.IsConfigured;

        public event Action<string> ProgressReported;

        public MasterOrchestrator(
            AgentRegistry registry,
            SpecialistAgentRunner runner,
            SharedContextStore sharedContext,
            IApplicationBridge bridge,
            RpfWorkspaceService workspace,
            IGeminiClient gemini,
            OperationLogService opLog)
        {
            this.registry = registry ?? throw new ArgumentNullException(nameof(registry));
            this.runner = runner ?? throw new ArgumentNullException(nameof(runner));
            this.sharedContext = sharedContext ?? throw new ArgumentNullException(nameof(sharedContext));
            this.bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
            this.workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
            this.gemini = gemini ?? throw new ArgumentNullException(nameof(gemini));
            this.opLog = opLog ?? throw new ArgumentNullException(nameof(opLog));
        }

        public async Task<OrchestratorRunReport> ExecuteRequestAsync(
            string userRequest,
            string explicitArchivePath = null,
            string explicitEntryPath = null,
            string forcedAgentId = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(userRequest))
                throw new ArgumentException("Request cannot be empty.");

            var sw = Stopwatch.StartNew();
            var report = new OrchestratorRunReport
            {
                UserRequest = userRequest,
                Mode = gemini.IsConfigured ? "GeminiOrchestrated" : "LocalMcpOrchestrated"
            };

            Emit("[Master] Refreshing live 7-layer RPFWalker context...");
            await sharedContext.RefreshLiveContextAsync(bridge, workspace, opLog, ct).ConfigureAwait(false);

            var activeArchive = !string.IsNullOrWhiteSpace(explicitArchivePath)
                ? explicitArchivePath
                : (await bridge.GetActiveArchiveAsync(ct).ConfigureAwait(false))?.ArchivePath ?? workspace.ActiveArchivePath;

            // Step 1: Plan subtask decomposition (Gemini planner when configured, deterministic domain router otherwise)
            var subtasks = await PlanSubtasksAsync(userRequest, activeArchive, explicitEntryPath, forcedAgentId, ct).ConfigureAwait(false);
            report.PlannedSubtasks.AddRange(subtasks);
            sharedContext.SetActiveTaskContext(report.MasterTaskId, userRequest, subtasks);

            Emit($"[Master] Planned {subtasks.Count} specialist subtask(s): {string.Join(", ", subtasks.Select(s => s.AgentId))}");

            // Step 2: Execute wave 0 (safe parallel read-only specialist tasks)
            var parallelWave = subtasks.Where(s => !s.RequiresWriteLock && s.ExecutionWave == 0 && s.AgentId != "qa_validation_specialist").ToList();
            if (parallelWave.Count > 0)
            {
                Emit($"[Master] Dispatching {parallelWave.Count} read-only specialist(s) in parallel...");
                var tasks = parallelWave.Select(st => ExecuteWithRetryAsync(st, null, ct)).ToArray();
                var results = await Task.WhenAll(tasks).ConfigureAwait(false);
                report.SubagentResults.AddRange(results);
            }

            // Step 3: Execute wave 1 (serialized tasks or archive-mutating tasks protected by ArchiveWriteCoordinator)
            var serialWave = subtasks.Where(s => (s.RequiresWriteLock || s.ExecutionWave == 1) && s.AgentId != "qa_validation_specialist").ToList();
            foreach (var st in serialWave)
            {
                ct.ThrowIfCancellationRequested();
                Emit($"[Master] Dispatching serialized task to {st.AgentId}...");
                // This wave already runs strictly one task at a time, and every mutating tool takes the archive
                // write lock itself. Holding that (non-reentrant) lock here dead-locked archive_repair_execute /
                // archive_apply_plan issued by the specialist until the agent lease timed out.
                var res = await ExecuteWithRetryAsync(st, null, ct).ConfigureAwait(false);
                report.SubagentResults.Add(res);
            }

            // Step 4: Detect cross-agent contradictions
            DetectContradictions(report);

            // Step 5: QA Verification on multi-agent runs, critical repair tasks, or when explicitly scheduled
            var needsQa = subtasks.Any(s => s.AgentId == "qa_validation_specialist") ||
                          report.SubagentResults.Count >= 2 ||
                          report.ContradictionsDetected.Count > 0 ||
                          report.SubagentResults.Any(r => r.AgentId == "archive_repair_specialist");

            if (needsQa && registry.GetAgent("qa_validation_specialist") != null)
            {
                Emit("[Master] Invoking QA & Validation Specialist to audit findings...");
                var peerJson = JsonSerializer.Serialize(report.SubagentResults, new JsonSerializerOptions { WriteIndented = true });
                var qaTask = new DelegatedSubtask
                {
                    AgentId = "qa_validation_specialist",
                    Objective = $"Audit and validate specialist results for user request: '{userRequest}'. Detect missing evidence or contradictions.",
                    ArchivePath = activeArchive,
                    EntryPath = explicitEntryPath,
                    ExecutionWave = 2
                };
                report.QaVerification = await runner.RunSubtaskAsync(qaTask, peerJson, Emit, ct).ConfigureAwait(false);
            }

            // Step 6: Persist verified findings into AGENT MEMORY (strictly scrubbed)
            foreach (var r in report.SubagentResults)
            {
                foreach (var finding in r.Findings.Take(5))
                {
                    sharedContext.RecordMemory(r.AgentId, userRequest, finding, string.Join("; ", r.Evidence.Take(2)));
                }
            }

            // Step 7: Synthesize single unified answer
            report.FinalAnswer = await SynthesizeFinalAnswerAsync(report, ct).ConfigureAwait(false);
            report.Status = report.SubagentResults.All(r => r.Status == "failed") ? "failed"
                : report.SubagentResults.Any(r => r.Status != "completed") ? "partial"
                : "completed";
            report.ElapsedMs = sw.ElapsedMilliseconds;

            opLog.Record("agent", MasterAgentId, "user", report.Status != "failed", report.ElapsedMs,
                $"Delegated {report.SubagentResults.Count} specialists ({report.Mode})");
            return report;
        }

        private async Task<AgentTaskResult> ExecuteWithRetryAsync(DelegatedSubtask subtask, string extraPeerEvidence, CancellationToken ct)
        {
            var first = await runner.RunSubtaskAsync(subtask, extraPeerEvidence, Emit, ct).ConfigureAwait(false);
            if (!string.Equals(first.Status, "failed", StringComparison.OrdinalIgnoreCase))
                return first;

            // Automatic one-time retry on transient failure
            Emit($"[Master] Subtask {subtask.TaskId} ({subtask.AgentId}) failed; retrying once...");
            var retry = new DelegatedSubtask
            {
                TaskId = subtask.TaskId + "-r1",
                AgentId = subtask.AgentId,
                Objective = subtask.Objective,
                ArchivePath = subtask.ArchivePath,
                EntryPath = subtask.EntryPath,
                RequiresWriteLock = subtask.RequiresWriteLock,
                ExecutionWave = subtask.ExecutionWave
            };
            var second = await runner.RunSubtaskAsync(retry, extraPeerEvidence, Emit, ct).ConfigureAwait(false);
            return second;
        }

        private async Task<List<DelegatedSubtask>> PlanSubtasksAsync(
            string request,
            string activeArchive,
            string explicitEntry,
            string forcedAgentId,
            CancellationToken ct)
        {
            if (!string.IsNullOrWhiteSpace(forcedAgentId))
            {
                if (registry.GetAgent(forcedAgentId) == null)
                    throw new KeyNotFoundException("Unknown specialist agent: " + forcedAgentId);
                return new List<DelegatedSubtask>
                {
                    new DelegatedSubtask
                    {
                        AgentId = forcedAgentId,
                        Objective = request,
                        ArchivePath = activeArchive,
                        EntryPath = explicitEntry,
                        RequiresWriteLock = forcedAgentId == "archive_repair_specialist",
                        ExecutionWave = 0
                    }
                };
            }

            if (gemini.IsConfigured)
            {
                try
                {
                    var geminiPlan = await TryPlanWithGeminiAsync(request, activeArchive, explicitEntry, ct).ConfigureAwait(false);
                    if (geminiPlan.Count > 0) return geminiPlan;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    Emit("[Master] Gemini planner fallback to deterministic router: " + ex.Message);
                }
            }

            return PlanDeterministicSubtasks(request, activeArchive, explicitEntry);
        }

        private async Task<List<DelegatedSubtask>> TryPlanWithGeminiAsync(
            string request,
            string activeArchive,
            string explicitEntry,
            CancellationToken ct)
        {
            var roster = registry.GetAllAgents()
                .Select(a => new { a.AgentId, a.Name, a.Specialization, a.CapabilityTags, a.AllowWriteTools })
                .ToList();

            var plannerPrompt =
                "You are the RPFWalker Master Orchestrator planner. Break the user's task into specialized subtasks for registered agents.\n" +
                "Do NOT execute specialized work yourself — delegate to the right specialist(s). Put independent read-only subtasks in execution_wave=0 so they run in parallel.\n" +
                "Return ONLY valid JSON: { \"subtasks\": [ { \"agent_id\": \"...\", \"objective\": \"...\", \"requires_write_lock\": false, \"execution_wave\": 0 } ] }\n" +
                "REGISTERED AGENTS:\n" + JsonSerializer.Serialize(roster) +
                "\nLIVE CONTEXT:\n" + sharedContext.BuildCompactLiveContextJson();

            var resp = await gemini.GenerateAsync(new GeminiGenerationRequest
            {
                SystemInstruction = plannerPrompt,
                Messages = new List<GeminiMessage>
                {
                    new GeminiMessage
                    {
                        Role = "user",
                        Parts = new List<GeminiPart> { new GeminiPart { Text = request } }
                    }
                },
                Temperature = 0.1f,
                MaxOutputTokens = 1024,
                ResponseMimeType = "application/json"
            }, ct).ConfigureAwait(false);

            var text = (resp.Text ?? string.Empty).Trim();
            var start = text.IndexOf('{');
            var end = text.LastIndexOf('}');
            if (start < 0 || end <= start) return new List<DelegatedSubtask>();

            using var doc = JsonDocument.Parse(text[start..(end + 1)]);
            if (!doc.RootElement.TryGetProperty("subtasks", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return new List<DelegatedSubtask>();

            var planned = new List<DelegatedSubtask>();
            foreach (var item in arr.EnumerateArray())
            {
                var agentId = item.TryGetProperty("agent_id", out var a) ? a.GetString() : null;
                var objective = item.TryGetProperty("objective", out var o) ? o.GetString() : request;
                var writeLock = item.TryGetProperty("requires_write_lock", out var w) && w.ValueKind == JsonValueKind.True;
                var wave = item.TryGetProperty("execution_wave", out var ew) && ew.TryGetInt32(out var wv) ? wv : 0;

                if (!string.IsNullOrWhiteSpace(agentId) && registry.GetAgent(agentId) != null)
                {
                    planned.Add(new DelegatedSubtask
                    {
                        AgentId = agentId,
                        Objective = string.IsNullOrWhiteSpace(objective) ? request : objective,
                        ArchivePath = activeArchive,
                        EntryPath = explicitEntry,
                        RequiresWriteLock = writeLock,
                        ExecutionWave = Math.Clamp(wave, 0, 2)
                    });
                }
            }
            return planned;
        }

        private List<DelegatedSubtask> PlanDeterministicSubtasks(string request, string activeArchive, string explicitEntry)
        {
            var q = request.ToLowerInvariant();
            var tasks = new List<DelegatedSubtask>();

            void Add(string agentId, string objective, bool writeLock = false, int wave = 0)
            {
                if (registry.GetAgent(agentId) == null) return;
                if (tasks.Any(t => string.Equals(t.AgentId, agentId, StringComparison.OrdinalIgnoreCase))) return;
                tasks.Add(new DelegatedSubtask
                {
                    AgentId = agentId,
                    Objective = objective,
                    ArchivePath = activeArchive,
                    EntryPath = explicitEntry,
                    RequiresWriteLock = writeLock,
                    ExecutionWave = wave
                });
            }

            // Full 3D model audit scenario (Phase 16.4 canonical example!)
            var isFullModelAudit = (q.Contains("полностью") || q.Contains("full") || q.Contains("complete") || q.Contains("глубок")) &&
                                   (q.Contains("модел") || q.Contains("model") || q.Contains("ydr") || q.Contains("ydd") || q.Contains("yft"));
            if (isFullModelAudit)
            {
                Add("model_3d_specialist", "Analyze 3D geometry, meshes, LODs, bounds, and Model Viewer state: " + request);
                Add("texture_material_specialist", "Analyze textures, materials, shaders, and missing texture links: " + request);
                Add("gtav_asset_specialist", "Identify asset format, metadata, dependencies, and archive references: " + request);
                Add("research_specialist", "Verify format specifications and flag any parser boundaries/unknowns: " + request);
                Add("qa_validation_specialist", "Verify consistency and integrity across specialist results.", false, 2);
                return tasks;
            }

            if (q.Contains("текстур") || q.Contains("texture") || q.Contains("ytd") || q.Contains("материал") || q.Contains("material") || q.Contains("шейдер") || q.Contains("shader") || q.Contains("неиспользу") || q.Contains("отсутств") || q.Contains("missing") || q.Contains("unused"))
            {
                Add("texture_material_specialist", request);
            }

            if (q.Contains("модел") || q.Contains("model") || q.Contains("viewer") || q.Contains("3d") || q.Contains("камер") || q.Contains("camera") || q.Contains("скриншот") || q.Contains("screenshot") || q.Contains("меш") || q.Contains("mesh") || q.Contains("геометр") || q.Contains("lod") || q.Contains("скелет"))
            {
                Add("model_3d_specialist", request);
            }

            if (q.Contains("ошибк") || q.Contains("диагност") || q.Contains("почин") || q.Contains("восстанов") || q.Contains("fix") || q.Contains("repair") || q.Contains("diagnos") || q.Contains("corrupt") || q.Contains("бэкап") || q.Contains("backup"))
            {
                Add("archive_repair_specialist", request, writeLock: q.Contains("примен") || q.Contains("execute") || q.Contains("восстанов"));
            }

            if (q.Contains("зависимост") || q.Contains("depend") || q.Contains("связан") || q.Contains("reference") || q.Contains("ydr") || q.Contains("ydd") || q.Contains("yft") || q.Contains("ybn") || q.Contains("ymap") || q.Contains("ytyp") || q.Contains("ymt") || q.Contains("ycd") || q.Contains("ysc") || q.Contains("ресурс"))
            {
                Add("gtav_asset_specialist", request);
            }

            if (q.Contains("архив") || q.Contains("rpf") || q.Contains("сравни") || q.Contains("compare") || q.Contains("структур") || q.Contains("извлеч") || q.Contains("extract") || q.Contains("план") || q.Contains("замен") || q.Contains("удал"))
            {
                Add("rpf_archive_specialist", request);
            }

            if (q.Contains("архитектур") || q.Contains("codewalker") || q.Contains("статус") || q.Contains("status") || q.Contains("настройк") || q.Contains("settings") || q.Contains("возможност") || q.Contains("capabilit"))
            {
                Add("codewalker_engineer", request);
            }

            if (q.Contains("формат") || q.Contains("спецификац") || q.Contains("research") || q.Contains("ysc") || q.Contains("gen9") || q.Contains("совместим"))
            {
                Add("research_specialist", request);
            }

            if (q.Contains("провер") || q.Contains("тест") || q.Contains("валидац") || q.Contains("qa") || q.Contains("validat"))
            {
                Add("qa_validation_specialist", request, false, 2);
            }

            // Default delegation if request was broad
            if (tasks.Count == 0)
            {
                Add("rpf_archive_specialist", request);
                Add("gtav_asset_specialist", request);
            }

            return tasks;
        }

        private static void DetectContradictions(OrchestratorRunReport report)
        {
            var repair = report.SubagentResults.FirstOrDefault(r => r.AgentId == "archive_repair_specialist");
            var rpf = report.SubagentResults.FirstOrDefault(r => r.AgentId == "rpf_archive_specialist");
            if (repair != null && rpf != null)
            {
                var repairFailed = repair.Findings.Any(f => f.Contains("payloadValid=False", StringComparison.OrdinalIgnoreCase));
                var rpfClean = rpf.Status == "completed" && rpf.Warnings.Count == 0;
                if (repairFailed && rpfClean)
                {
                    report.ContradictionsDetected.Add(
                        "archive_repair_specialist reported payload validation errors while rpf_archive_specialist reported no warnings; QA verification triggered.");
                }
            }

            var model = report.SubagentResults.FirstOrDefault(r => r.AgentId == "model_3d_specialist");
            var tex = report.SubagentResults.FirstOrDefault(r => r.AgentId == "texture_material_specialist");
            if (model != null && tex != null)
            {
                var modelBlocked = model.Status is "partial" or "blocked" or "failed";
                var texFoundViewer = tex.Evidence.Any(e => e.Contains("viewer_get_textures", StringComparison.OrdinalIgnoreCase));
                if (modelBlocked && texFoundViewer)
                {
                    report.ContradictionsDetected.Add(
                        "model_3d_specialist reported Model Viewer unavailable while texture_material_specialist read live viewer textures.");
                }
            }
        }

        private async Task<string> SynthesizeFinalAnswerAsync(OrchestratorRunReport report, CancellationToken ct)
        {
            if (gemini.IsConfigured)
            {
                try
                {
                    var bundle = new
                    {
                        userRequest = report.UserRequest,
                        subagentResults = report.SubagentResults,
                        contradictions = report.ContradictionsDetected,
                        qaVerification = report.QaVerification
                    };

                    var resp = await gemini.GenerateAsync(new GeminiGenerationRequest
                    {
                        SystemInstruction =
                            "You are RPFWalker Master Agent synthesizing verified results from specialized subagents into one clear, accurate response for the user.\n" +
                            "Answer in the same language as the user's request. Cite concrete metrics/files from subagent evidence, flag any warnings/limitations/contradictions honestly, and never fabricate facts.",
                        Messages = new List<GeminiMessage>
                        {
                            new GeminiMessage
                            {
                                Role = "user",
                                Parts = new List<GeminiPart>
                                {
                                    new GeminiPart { Text = JsonSerializer.Serialize(bundle, new JsonSerializerOptions { WriteIndented = true }) }
                                }
                            }
                        },
                        Temperature = 0.2f,
                        MaxOutputTokens = 4096
                    }, ct).ConfigureAwait(false);

                    if (!string.IsNullOrWhiteSpace(resp.Text))
                        return resp.Text.Trim();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    Emit("[Master] Falling back to structured local synthesis: " + ex.Message);
                }
            }

            var sb = new StringBuilder();
            sb.AppendLine($"[RPFWalker Master Orchestrator · {report.Mode}]");
            sb.AppendLine($"Task: {report.UserRequest}");
            sb.AppendLine();

            foreach (var res in report.SubagentResults)
            {
                sb.AppendLine($"## {res.AgentId} ({res.Status}, {res.DurationMs} ms)");
                sb.AppendLine(res.Summary);
                foreach (var f in res.Findings) sb.AppendLine("  - " + f);
                foreach (var e in res.Evidence) sb.AppendLine("  [evidence] " + e);
                foreach (var w in res.Warnings) sb.AppendLine("  [warning] " + w);
                foreach (var n in res.RecommendedNextSteps) sb.AppendLine("  [next] " + n);
                sb.AppendLine();
            }

            if (report.ContradictionsDetected.Count > 0)
            {
                sb.AppendLine("## Contradictions Detected");
                foreach (var c in report.ContradictionsDetected) sb.AppendLine("  ! " + c);
                sb.AppendLine();
            }

            if (report.QaVerification != null)
            {
                sb.AppendLine($"## QA Verification ({report.QaVerification.Status})");
                sb.AppendLine(report.QaVerification.Summary);
                foreach (var f in report.QaVerification.Findings) sb.AppendLine("  - " + f);
                foreach (var w in report.QaVerification.Warnings) sb.AppendLine("  [warning] " + w);
            }

            return sb.ToString().Trim();
        }

        private void Emit(string message) => ProgressReported?.Invoke(message);
    }
}
