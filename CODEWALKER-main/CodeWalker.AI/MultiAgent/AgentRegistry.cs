// CodeWalker.AI/MultiAgent/AgentRegistry.cs
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using CodeWalker.AI.Mcp;

namespace CodeWalker.AI.MultiAgent
{
    /// <summary>
    /// Phase 16.6 & 16.8: Dynamic registry of specialized AI subagents with live status,
    /// concurrency load tracking, history, cancellation, and extensible registration for future specialists.
    /// </summary>
    public sealed class AgentRegistry
    {
        private sealed class AgentSlot
        {
            public AgentDefinition Definition { get; init; }
            public SemaphoreSlim ConcurrencyGate { get; init; }
            public readonly object StatsLock = new object();
            public int ActiveTasks;
            public int CompletedTasks;
            public int FailedTasks;
            public AgentExecutionStatus Status = AgentExecutionStatus.Idle;
            public readonly LinkedList<AgentTaskHistoryEntry> History = new LinkedList<AgentTaskHistoryEntry>();
            public readonly ConcurrentDictionary<string, CancellationTokenSource> RunningCts = new();
        }

        private readonly ConcurrentDictionary<string, AgentSlot> slots = new(StringComparer.OrdinalIgnoreCase);

        public event Action<string, AgentStatusSnapshot> AgentStatusChanged;

        /// <summary>
        /// Extensible future specialist slots (Phase 16.8).
        /// Explicitly marked Implemented = false; no fake capabilities are exposed until a real AgentDefinition is registered.
        /// </summary>
        private static readonly IReadOnlyList<PlannedAgentExtensionSlot> FutureExtensionSlots = new[]
        {
            new PlannedAgentExtensionSlot { SlotId = "vehicle_modding_agent", Name = "Vehicle Modding Agent", Domain = "vehicles.meta / handling / tuning kits / vehicle fragments", RegistrationHint = "Call AgentRegistry.RegisterAgent(...) with vehicle MCP tools." },
            new PlannedAgentExtensionSlot { SlotId = "map_world_agent", Name = "Map & World Agent", Domain = "YMAP / YTYP / MLO interiors / occluders / LODs", RegistrationHint = "Call AgentRegistry.RegisterAgent(...) with world MCP tools." },
            new PlannedAgentExtensionSlot { SlotId = "animation_agent", Name = "Animation Agent", Domain = "YCD clips / skeleton tracks / bone bindings", RegistrationHint = "Call AgentRegistry.RegisterAgent(...) with YCD analysis tools." },
            new PlannedAgentExtensionSlot { SlotId = "audio_asset_agent", Name = "Audio Asset Agent", Domain = "AWC wave containers / REL audio metadata", RegistrationHint = "Call AgentRegistry.RegisterAgent(...) with audio inspection tools." },
            new PlannedAgentExtensionSlot { SlotId = "shader_development_agent", Name = "Shader Development Agent", Domain = "FXC shaders / .sps presets / render buckets", RegistrationHint = "Call AgentRegistry.RegisterAgent(...) with shader tools." },
            new PlannedAgentExtensionSlot { SlotId = "script_analysis_agent", Name = "Script Analysis Agent", Domain = "YSC compiled scripts (requires future YSC parser extension)", RegistrationHint = "Implement YSC parser first, then register via AgentRegistry.RegisterAgent(...)." },
            new PlannedAgentExtensionSlot { SlotId = "localization_agent", Name = "Localization Agent", Domain = "GXT2 text tables / labels", RegistrationHint = "Call AgentRegistry.RegisterAgent(...) with GXT2 tools." },
            new PlannedAgentExtensionSlot { SlotId = "performance_agent", Name = "Performance Agent", Domain = "LOD polycount budgets / texture VRAM audits", RegistrationHint = "Call AgentRegistry.RegisterAgent(...) with geometry & texture metrics." },
            new PlannedAgentExtensionSlot { SlotId = "mod_compatibility_agent", Name = "Mod Compatibility Agent", Domain = "DLC conflict detection / hash collisions", RegistrationHint = "Call AgentRegistry.RegisterAgent(...) with archive compare tools." },
            new PlannedAgentExtensionSlot { SlotId = "documentation_agent", Name = "Documentation Agent", Domain = "Mod pack release notes / asset manifests", RegistrationHint = "Call AgentRegistry.RegisterAgent(...) with export tools." }
        };

        public void RegisterAgent(AgentDefinition definition)
        {
            if (definition == null || string.IsNullOrWhiteSpace(definition.AgentId))
                throw new ArgumentException("AgentDefinition with a valid AgentId is required.");
            if (definition.CanDelegate)
                throw new InvalidOperationException("Subagents cannot set CanDelegate=true; only Master Orchestrator may delegate.");

            var maxConcurrent = Math.Clamp(definition.MaxConcurrentTasks, 1, 8);
            var slot = new AgentSlot
            {
                Definition = definition,
                ConcurrencyGate = new SemaphoreSlim(maxConcurrent, maxConcurrent)
            };
            slots[definition.AgentId] = slot;
            Notify(definition.AgentId);
        }

        public bool UnregisterAgent(string agentId)
        {
            if (string.IsNullOrWhiteSpace(agentId)) return false;
            CancelAgentTasks(agentId);
            return slots.TryRemove(agentId, out _);
        }

        public AgentDefinition GetAgent(string agentId) =>
            !string.IsNullOrWhiteSpace(agentId) && slots.TryGetValue(agentId, out var slot) ? slot.Definition : null;

        public IReadOnlyList<AgentDefinition> GetAllAgents() =>
            slots.Values.Select(s => s.Definition).OrderBy(d => d.AgentId, StringComparer.OrdinalIgnoreCase).ToList();

        public IReadOnlyList<PlannedAgentExtensionSlot> GetPlannedExtensionSlots() =>
            FutureExtensionSlots.Where(f => !slots.ContainsKey(f.SlotId)).ToList();

        public IReadOnlyList<AgentDefinition> FindAgentsByTag(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return Array.Empty<AgentDefinition>();
            return slots.Values
                .Select(s => s.Definition)
                .Where(d => d.CapabilityTags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)) ||
                            d.Specialization.IndexOf(tag, StringComparison.OrdinalIgnoreCase) >= 0)
                .ToList();
        }

        public AgentStatusSnapshot GetAgentStatusSnapshot(string agentId)
        {
            if (string.IsNullOrWhiteSpace(agentId) || !slots.TryGetValue(agentId, out var slot)) return null;
            return BuildSnapshot(slot);
        }

        public IReadOnlyList<AgentStatusSnapshot> GetAgentStatusSnapshots() =>
            slots.Values.OrderBy(s => s.Definition.AgentId, StringComparer.OrdinalIgnoreCase)
                .Select(BuildSnapshot)
                .ToList();

        internal async System.Threading.Tasks.Task<(CancellationTokenSource LinkedCts, IDisposable Lease)> AcquireExecutionLeaseAsync(
            string agentId,
            string taskId,
            CancellationToken callerCt)
        {
            if (!slots.TryGetValue(agentId, out var slot))
                throw new KeyNotFoundException("Agent is not registered: " + agentId);

            await slot.ConcurrencyGate.WaitAsync(callerCt).ConfigureAwait(false);
            var linked = CancellationTokenSource.CreateLinkedTokenSource(callerCt);
            linked.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(slot.Definition.TimeoutSeconds, 10, McpServerEngine.LongRunningToolTimeoutSeconds)));
            slot.RunningCts[taskId] = linked;

            lock (slot.StatsLock)
            {
                slot.ActiveTasks++;
                slot.Status = AgentExecutionStatus.Running;
            }
            Notify(agentId);

            return (linked, new Lease(this, slot, taskId, linked));
        }

        internal void RecordTaskCompletion(string agentId, AgentTaskHistoryEntry entry, bool failed, bool timedOut, bool cancelled)
        {
            if (!slots.TryGetValue(agentId, out var slot)) return;
            lock (slot.StatsLock)
            {
                if (failed || timedOut) slot.FailedTasks++;
                else if (!cancelled) slot.CompletedTasks++;

                slot.History.AddFirst(entry);
                while (slot.History.Count > 30) slot.History.RemoveLast();

                if (slot.ActiveTasks <= 0)
                {
                    slot.Status = cancelled ? AgentExecutionStatus.Cancelled
                        : timedOut ? AgentExecutionStatus.TimedOut
                        : failed ? AgentExecutionStatus.Failed
                        : AgentExecutionStatus.Idle;
                }
            }
            Notify(agentId);
        }

        public int CancelAgentTasks(string agentId)
        {
            if (string.IsNullOrWhiteSpace(agentId) || !slots.TryGetValue(agentId, out var slot)) return 0;
            var cancelled = 0;
            foreach (var kv in slot.RunningCts.ToArray())
            {
                try { kv.Value.Cancel(); cancelled++; } catch { }
            }
            return cancelled;
        }

        private void ReleaseLease(AgentSlot slot, string taskId, CancellationTokenSource linked)
        {
            slot.RunningCts.TryRemove(taskId, out _);
            try { linked.Dispose(); } catch { }
            lock (slot.StatsLock)
            {
                slot.ActiveTasks = Math.Max(0, slot.ActiveTasks - 1);
                if (slot.ActiveTasks == 0 && slot.Status == AgentExecutionStatus.Running)
                {
                    slot.Status = AgentExecutionStatus.Idle;
                }
            }
            slot.ConcurrencyGate.Release();
            Notify(slot.Definition.AgentId);
        }

        private void Notify(string agentId)
        {
            var snap = GetAgentStatusSnapshot(agentId);
            if (snap != null) AgentStatusChanged?.Invoke(agentId, snap);
        }

        private static AgentStatusSnapshot BuildSnapshot(AgentSlot slot)
        {
            lock (slot.StatsLock)
            {
                return new AgentStatusSnapshot
                {
                    AgentId = slot.Definition.AgentId,
                    Name = slot.Definition.Name,
                    Specialization = slot.Definition.Specialization,
                    Status = slot.Status.ToString(),
                    Available = slot.ActiveTasks < slot.Definition.MaxConcurrentTasks,
                    ActiveTasks = slot.ActiveTasks,
                    MaxConcurrentTasks = slot.Definition.MaxConcurrentTasks,
                    CompletedTasks = slot.CompletedTasks,
                    FailedTasks = slot.FailedTasks,
                    AllowedToolCount = slot.Definition.AllowedTools.Count,
                    AllowedTools = new List<string>(slot.Definition.AllowedTools),
                    AllowWriteTools = slot.Definition.AllowWriteTools,
                    CanDelegate = slot.Definition.CanDelegate,
                    TimeoutSeconds = slot.Definition.TimeoutSeconds,
                    TokenBudget = slot.Definition.TokenBudget,
                    RecentHistory = slot.History.Take(10).ToList()
                };
            }
        }

        private sealed class Lease : IDisposable
        {
            private readonly AgentRegistry registry;
            private readonly AgentSlot slot;
            private readonly string taskId;
            private readonly CancellationTokenSource linked;
            private int released;

            public Lease(AgentRegistry registry, AgentSlot slot, string taskId, CancellationTokenSource linked)
            {
                this.registry = registry;
                this.slot = slot;
                this.taskId = taskId;
                this.linked = linked;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref released, 1) == 0)
                    registry.ReleaseLease(slot, taskId, linked);
            }
        }

        /// <summary>
        /// Registers all 8 specialized RPFWalker subagents defined in Phase 16.2.
        /// </summary>
        public void RegisterDefaultRpfWalkerAgents()
        {
            // AGENT 1 — RPF ARCHIVE SPECIALIST
            RegisterAgent(new AgentDefinition
            {
                AgentId = "rpf_archive_specialist",
                Name = "RPF Archive Specialist",
                Specialization = "RPF7 archive structure, directory navigation, file search, extraction, metadata, comparison, and validation.",
                SystemInstructions =
                    "You are the RPF Archive Specialist. Inspect RPF7 archives, nested RPFs, directories, file entries, size breakdowns, comparisons, and archive validation.\n" +
                    "Use ONLY your assigned RPF MCP tools. Report real paths, byte sizes, entry counts, and encryption flags. Never guess unseen entries.",
                AllowedTools = new List<string>
                {
                    "gta_catalog", "gta_find_assets",
                    "app_search_files", "app_navigate", "app_list_rows", "app_preview_asset", "app_export_asset",
                    "rpf_list_archives", "rpf_open_archive", "rpf_close_archive", "rpf_get_archive_info",
                    "rpf_list_directory", "rpf_search_files", "rpf_get_entry_info", "rpf_extract_file",
                    "rpf_extract_directory", "rpf_compare_entries", "rpf_analyze_archive", "rpf_validate_archive",
                    "rpf_export_metadata", "archive_create_change_plan", "archive_list_pending_plans", "archive_create_backup",
                    "mods_status", "mods_prepare_archive", "archive_convert_encryption"
                },
                AllowedResources = new List<string> { "rpfwalker://archives/active", "rpfwalker://application/status" },
                RequiredContextLayers = new List<string> { "GLOBAL", "ARCHIVE", "TASK", "MEMORY" },
                TimeoutSeconds = 1800, // may run archive backup / mods copy on 2+ GB archives
                MaxToolCalls = 8,
                TokenBudget = 16000,
                AllowWriteTools = false,
                CanDelegate = false,
                CapabilityTags = new List<string> { "rpf", "archive", "search", "compare", "extract", "structure" }
            });

            // AGENT 2 — GTA V ASSET SPECIALIST
            RegisterAgent(new AgentDefinition
            {
                AgentId = "gtav_asset_specialist",
                Name = "GTA V Asset Specialist",
                Specialization = "GTA V asset formats (YDR, YDD, YFT, YTD, YBN, YMAP, YTYP, YMT, YCD, YSC), dependency tracing, metadata, and reverse references.",
                SystemInstructions =
                    "You are the GTA V Asset Specialist. Identify and analyze YDR, YDD, YFT, YTD, YBN, YMAP, YTYP, YMT, YCD, and YSC files using real CodeWalker.Core MCP tools.\n" +
                    "Trace forward dependencies and reverse references. For YSC files, explicitly note that CodeWalker.Core supports container/RSC7 header metadata only (no bytecode decompiler).",
                AllowedTools = new List<string>
                {
                    "gta_catalog", "gta_find_assets",
                    "gta_identify_asset", "gta_analyze_asset", "gta_get_asset_metadata",
                    "gta_find_dependencies", "gta_find_references", "gta_search_models",
                    "gta_search_textures", "gta_search_materials", "gta_asset_report", "gta_list_weapons",
                    "rpf_search_files", "rpf_get_entry_info"
                },
                AllowedResources = new List<string> { "rpfwalker://archives/active", "rpfwalker://assets/current" },
                RequiredContextLayers = new List<string> { "ARCHIVE", "ASSET", "TASK", "MEMORY" },
                TimeoutSeconds = 75,
                MaxToolCalls = 8,
                TokenBudget = 18000,
                AllowWriteTools = false,
                CanDelegate = false,
                CapabilityTags = new List<string> { "asset", "ydr", "ydd", "yft", "ytd", "ybn", "ymap", "ytyp", "ymt", "ycd", "ysc", "dependencies", "references" }
            });

            // AGENT 3 — 3D MODEL SPECIALIST
            RegisterAgent(new AgentDefinition
            {
                AgentId = "model_3d_specialist",
                Name = "3D Model Specialist",
                Specialization = "3D geometry, meshes, drawables, model hierarchy, bounding boxes, LOD levels, skeleton, and live Model Viewer interaction.",
                SystemInstructions =
                    "You are the 3D Model Specialist. Inspect active Model Viewer scenes and 3D model assets (.ydr, .ydd, .yft).\n" +
                    "Report verified vertex/triangle counts, mesh hierarchy, LOD levels, skeleton bone counts, bounding box dimensions, camera state, and load/screenshot models when requested.",
                AllowedTools = new List<string>
                {
                    "viewer_get_state", "viewer_get_loaded_model", "viewer_get_model_info",
                    "viewer_get_geometry_info", "viewer_get_materials", "viewer_get_textures",
                    "viewer_get_shader_info", "viewer_get_camera_state", "viewer_take_screenshot",
                    "app_list_windows", "app_inspect_window", "app_control_window", "viewer_render_presets",
                    "viewer_load_asset", "viewer_unload_asset", "gta_analyze_asset", "gta_get_asset_metadata", "gta_search_models", "gta_list_weapons",
                    "model_blender_status", "model_export_for_blender", "model_import_from_xml",
                    "model_generate_blender_script", "model_open_in_blender", "model_validate_gta_budget"
                },
                AllowedResources = new List<string> { "rpfwalker://viewer/current", "rpfwalker://assets/current" },
                RequiredContextLayers = new List<string> { "ARCHIVE", "ASSET", "VIEWER", "TASK" },
                TimeoutSeconds = 75,
                MaxToolCalls = 8,
                TokenBudget = 18000,
                AllowWriteTools = false,
                CanDelegate = false,
                CapabilityTags = new List<string> { "3d", "model", "mesh", "lod", "bounds", "viewer", "geometry", "skeleton", "screenshot" }
            });

            // AGENT 4 — TEXTURE & MATERIAL SPECIALIST
            RegisterAgent(new AgentDefinition
            {
                AgentId = "texture_material_specialist",
                Name = "Texture & Material Specialist",
                Specialization = "YTD texture dictionaries, materials, shaders (.sps), texture roles, dimensions, DXGI formats, unused and missing texture dependencies.",
                SystemInstructions =
                    "You are the Texture & Material Specialist. Analyze YTD dictionaries, shader presets, sampler slots, texture resolutions/formats/VRAM, similar textures, missing dependencies, and unused textures.\n" +
                    "Always cite real texture names, resolutions, formats, and owning YTD/model paths from MCP tool outputs.",
                AllowedTools = new List<string>
                {
                    "texture_export_image", "texture_lab", "texture_edit_ytd", "app_preview_asset",
                    "texture_photocraft_status", "texture_export_photocraft", "texture_import_photocraft",
                    "texture_analyze_ytd", "texture_find_missing", "texture_find_unused", "texture_find_similar",
                    "gta_search_textures", "gta_search_materials", "gta_find_references", "gta_analyze_asset", "gta_list_weapons",
                    "viewer_get_textures", "viewer_get_materials", "viewer_get_shader_info", "rpf_search_files"
                },
                AllowedResources = new List<string> { "rpfwalker://archives/active", "rpfwalker://viewer/current", "rpfwalker://assets/current" },
                RequiredContextLayers = new List<string> { "ARCHIVE", "ASSET", "VIEWER", "TASK", "MEMORY" },
                TimeoutSeconds = 75,
                MaxToolCalls = 8,
                TokenBudget = 18000,
                AllowWriteTools = false,
                CanDelegate = false,
                CapabilityTags = new List<string> { "texture", "ytd", "material", "shader", "missing", "unused", "similar", "dds" }
            });

            // AGENT 5 — ARCHIVE REPAIR SPECIALIST
            RegisterAgent(new AgentDefinition
            {
                AgentId = "archive_repair_specialist",
                Name = "Archive Repair Specialist",
                Specialization = "Archive diagnostics, validation, error investigation, backup verification, recovery planning, and ArchiveFix integration.",
                SystemInstructions =
                    "You are the Archive Repair Specialist. Diagnose RPF7 archives, identify header/encryption/structure/fragmentation issues, create recovery plans and dry-run previews, and verify backups.\n" +
                    "NEVER execute destructive repair or mutation without an approved confirmation plan and verified backup.",
                AllowedTools = new List<string>
                {
                    "archive_diagnose", "archive_validate", "archive_get_errors",
                    "archive_create_recovery_plan", "archive_repair_preview", "archive_create_backup",
                    "archive_list_pending_plans", "rpf_get_archive_info", "rpf_validate_archive",
                    "archive_repair_execute"
                },
                AllowedResources = new List<string> { "rpfwalker://archives/active", "rpfwalker://diagnostics/recent" },
                RequiredContextLayers = new List<string> { "GLOBAL", "ARCHIVE", "TASK", "MEMORY" },
                TimeoutSeconds = 1800, // backup + repair + ArchiveFix + validation of 2+ GB archives
                MaxToolCalls = 8,
                TokenBudget = 16000,
                AllowWriteTools = true, // Still gated by security.ReadOnlyMode + explicit Confirmed plan!
                CanDelegate = false,
                CapabilityTags = new List<string> { "repair", "diagnose", "archivefix", "recovery", "backup", "errors", "corrupt" }
            });

            // AGENT 6 — CODEWALKER ENGINEER
            RegisterAgent(new AgentDefinition
            {
                AgentId = "codewalker_engineer",
                Name = "CodeWalker Engineer",
                Specialization = "C#/.NET 10, CodeWalker.Core internals, RPFWalker WPF/Vortice/Rust architecture, application state, settings, and performance diagnostics.",
                SystemInstructions =
                    "You are the CodeWalker Engineer. Inspect RPFWalker runtime status, capabilities, settings, diagnostics, recent operations, and architectural constraints.\n" +
                    "Ground every technical statement in real application telemetry and CodeWalker.Core classes.",
                AllowedTools = new List<string>
                {
                    "app_get_tool_access", "app_list_windows", "app_inspect_window", "app_list_rows",
                    "app_get_status", "app_get_version", "app_get_open_documents",
                    "app_get_active_archive", "app_get_active_viewer", "app_get_application_settings",
                    "app_get_recent_operations", "app_get_diagnostics", "app_get_capabilities",
                    "gta_identify_asset", "rpf_analyze_archive"
                },
                AllowedResources = new List<string> { "rpfwalker://application/status", "rpfwalker://application/capabilities", "rpfwalker://diagnostics/recent" },
                RequiredContextLayers = new List<string> { "GLOBAL", "PROJECT", "TASK", "MEMORY" },
                TimeoutSeconds = 60,
                MaxToolCalls = 6,
                TokenBudget = 14000,
                AllowWriteTools = false,
                CanDelegate = false,
                CapabilityTags = new List<string> { "codewalker", "architecture", "app", "settings", "performance", "capabilities", "csharp" }
            });

            // AGENT 7 — RESEARCH SPECIALIST
            RegisterAgent(new AgentDefinition
            {
                AgentId = "research_specialist",
                Name = "Research Specialist",
                Specialization = "GTA V game format specifications, compatibility analysis, unknown/partial format research, separating verified facts from hypotheses.",
                SystemInstructions =
                    "You are the Research Specialist. Investigate GTA V file format details, RSC7 resource versions, Gen8 vs Gen9 differences, and format compatibility.\n" +
                    "CRITICAL RULE: Clearly separate CONFIRMED FACTS (backed by real MCP tool output) from HYPOTHESES (explicitly labeled as unverified hypotheses).",
                AllowedTools = new List<string>
                {
                    "gta_identify_asset", "gta_analyze_asset", "gta_get_asset_metadata", "gta_asset_report",
                    "rpf_get_entry_info", "app_get_capabilities"
                },
                AllowedResources = new List<string> { "rpfwalker://application/capabilities", "rpfwalker://assets/current" },
                RequiredContextLayers = new List<string> { "PROJECT", "ASSET", "TASK", "MEMORY" },
                TimeoutSeconds = 60,
                MaxToolCalls = 6,
                TokenBudget = 16000,
                AllowWriteTools = false,
                CanDelegate = false,
                CapabilityTags = new List<string> { "research", "format", "spec", "unknown", "ysc", "compatibility", "gen9" }
            });

            // AGENT 8 — QA & VALIDATION SPECIALIST
            RegisterAgent(new AgentDefinition
            {
                AgentId = "qa_validation_specialist",
                Name = "QA & Validation Specialist",
                Specialization = "Cross-checking specialist outputs, verifying evidence, detecting contradictions/omissions, archive integrity and MCP health validation.",
                SystemInstructions =
                    "You are the QA & Validation Specialist. Audit findings produced by other specialists, cross-verify critical claims with real validation/diagnostic MCP tools, detect contradictions or unsupported claims, and report pass/warning/rework verdicts.",
                AllowedTools = new List<string>
                {
                    "rpf_validate_archive", "archive_validate", "archive_diagnose", "archive_get_errors",
                    "app_get_diagnostics", "app_get_recent_operations", "viewer_get_state",
                    "texture_find_missing", "rpf_get_archive_info"
                },
                AllowedResources = new List<string> { "rpfwalker://diagnostics/recent", "rpfwalker://application/status" },
                RequiredContextLayers = new List<string> { "GLOBAL", "ARCHIVE", "VIEWER", "TASK", "MEMORY" },
                TimeoutSeconds = 60,
                MaxToolCalls = 6,
                TokenBudget = 14000,
                AllowWriteTools = false,
                CanDelegate = false,
                CapabilityTags = new List<string> { "qa", "validation", "verify", "audit", "integrity", "regression" }
            });
        }
    }
}
