// CodeWalker.AI/Mcp/McpResourcesAndPrompts.cs
using CodeWalker.AI.Bridge;
using CodeWalker.AI.MultiAgent;
using CodeWalker.AI.Security;
using CodeWalker.AI.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.AI.Mcp
{
    public static class McpResourcesAndPrompts
    {
        public static void RegisterAll(
            McpServerEngine engine,
            IApplicationBridge bridge,
            RpfWorkspaceService workspace,
            GtaAssetIntelligenceService assetIntel,
            PendingConfirmationManager confirmations,
            OperationLogService opLog,
            Func<int> registeredAgentCountProvider = null)
        {
            RegisterResources(engine, bridge, workspace, assetIntel, confirmations, opLog, registeredAgentCountProvider);
            RegisterPrompts(engine);
            GtaModCatalog.Register(engine, workspace);
        }

        private static void RegisterResources(
            McpServerEngine engine,
            IApplicationBridge bridge,
            RpfWorkspaceService workspace,
            GtaAssetIntelligenceService assetIntel,
            PendingConfirmationManager confirmations,
            OperationLogService opLog,
            Func<int> registeredAgentCountProvider)
        {
            engine.RegisterResource(new McpResourceDefinition
            {
                Uri = "rpfwalker://application/status",
                Name = "Application Status",
                Description = "Real-time status of RPFWalker GUI/MCP process, open archives, active viewer, and read-only lock.",
                MimeType = "application/json",
                Reader = async ct => await bridge.GetStatusAsync(ct).ConfigureAwait(false)
            });

            engine.RegisterResource(new McpResourceDefinition
            {
                Uri = "rpfwalker://application/capabilities",
                Name = "Application Capabilities",
                Description = "Real capabilities, supported GTA V asset formats, tool/resource/prompt/agent counts, and security posture.",
                MimeType = "application/json",
                Reader = async ct =>
                {
                    var status = await bridge.GetStatusAsync(ct).ConfigureAwait(false);
                    return new ApplicationCapabilitiesSnapshot
                    {
                        McpProtocolVersion = McpServerEngine.ProtocolVersion,
                        ServerName = McpServerEngine.ServerName,
                        ServerVersion = McpServerEngine.ServerVersion,
                        GuiBridgeConnected = status.GuiConnected,
                        ReadOnlyMode = engine.Security.ReadOnlyMode,
                        SupportedAssetFormats = GtaAssetIntelligenceService.FormatCatalog.Values
                            .Where(f => f.SupportLevel == "Full")
                            .Select(f => f.FormatCode)
                            .ToList(),
                        PartialFormats = GtaAssetIntelligenceService.FormatCatalog.Values
                            .Where(f => f.SupportLevel != "Full")
                            .Select(f => $"{f.FormatCode} ({f.Limitations})")
                            .ToList(),
                        ToolCount = engine.GetTools().Count,
                        ResourceCount = engine.GetResources().Count,
                        PromptCount = engine.GetPrompts().Count,
                        RegisteredAgentCount = registeredAgentCountProvider?.Invoke() ?? 0,
                        Features = new List<string>
                        {
                            "RPF7 Archive Navigation & Search",
                            "GTA V Asset Parsing (CodeWalker.Core)",
                            "Live Model Viewer Bridge (Vortice D3D11)",
                            "Texture & Material Dependency Analysis",
                            "Explorer navigation, work windows and viewer controls (app_list_windows)",
                            "Texture Lab, PhotoCraft, YTD copies, sprite sheets and weather XML",
                            "GUI permission and tool inventory (app_get_tool_access)",
                            "Transactional Backup & Confirmed Archive Editing",
                            "Native ArchiveFix Diagnostics & Recovery Planning",
                            "Gemini Multi-Agent Orchestrator & Specialist Subagents"
                        }
                    };
                }
            });

            engine.RegisterResource(new McpResourceDefinition
            {
                Uri = "rpfwalker://archives/active",
                Name = "Active Archive Context",
                Description = "Currently active RPF archive in RPFWalker Explorer and all open workspace archives.",
                MimeType = "application/json",
                Reader = async ct =>
                {
                    var guiActive = await bridge.GetActiveArchiveAsync(ct).ConfigureAwait(false);
                    var openArchives = workspace.ListOpenArchives();
                    ArchiveInfoDto activeInfo = null;
                    var path = !string.IsNullOrWhiteSpace(guiActive?.ArchivePath)
                        ? guiActive.ArchivePath
                        : workspace.ActiveArchivePath;
                    if (!string.IsNullOrWhiteSpace(path) && System.IO.File.Exists(path))
                    {
                        try { activeInfo = await workspace.GetArchiveInfoAsync(path, ct).ConfigureAwait(false); } catch { }
                    }
                    return new
                    {
                        guiActive,
                        workspaceActiveArchivePath = workspace.ActiveArchivePath,
                        activeArchiveInfo = activeInfo,
                        openWorkspaceArchives = openArchives
                    };
                }
            });

            engine.RegisterResource(new McpResourceDefinition
            {
                Uri = "rpfwalker://viewer/current",
                Name = "Current Model Viewer Context",
                Description = "Live state, loaded model metadata, materials, textures, and camera of the active Model Viewer window.",
                MimeType = "application/json",
                Reader = async ct =>
                {
                    var state = await bridge.GetViewerStateAsync(ct).ConfigureAwait(false);
                    if (!state.IsOpen) return (object)new { state };
                    var modelInfo = await bridge.GetViewerModelInfoAsync(ct).ConfigureAwait(false);
                    var camera = await bridge.GetViewerCameraStateAsync(ct).ConfigureAwait(false);
                    return new { state, modelInfo, camera };
                }
            });

            engine.RegisterResource(new McpResourceDefinition
            {
                Uri = "rpfwalker://assets/current",
                Name = "Current Asset Context",
                Description = "Currently selected asset in RPF Explorer or loaded asset in Model Viewer.",
                MimeType = "application/json",
                Reader = async ct =>
                {
                    var activeArchive = await bridge.GetActiveArchiveAsync(ct).ConfigureAwait(false);
                    var viewer = await bridge.GetViewerStateAsync(ct).ConfigureAwait(false);
                    AssetIdentificationDto identified = null;

                    if (viewer?.IsOpen == true && !string.IsNullOrWhiteSpace(viewer.SourcePath))
                    {
                        try
                        {
                            identified = !string.IsNullOrWhiteSpace(viewer.SourceArchivePath)
                                ? await assetIntel.IdentifyAssetAsync(viewer.SourceArchivePath, viewer.SourcePath, null, ct).ConfigureAwait(false)
                                : await assetIntel.IdentifyAssetAsync(null, null, viewer.ExtractedPath ?? viewer.SourcePath, ct).ConfigureAwait(false);
                        }
                        catch { }
                    }
                    else if (activeArchive?.HasActiveArchive == true && !string.IsNullOrWhiteSpace(activeArchive.SelectedEntryPath))
                    {
                        try
                        {
                            identified = await assetIntel.IdentifyAssetAsync(activeArchive.ArchivePath, activeArchive.SelectedEntryPath, null, ct).ConfigureAwait(false);
                        }
                        catch { }
                    }

                    return new
                    {
                        selectedArchivePath = activeArchive?.ArchivePath,
                        selectedEntryName = activeArchive?.SelectedEntryName,
                        selectedEntryPath = activeArchive?.SelectedEntryPath,
                        viewerAsset = viewer?.IsOpen == true ? viewer.DisplayName : null,
                        identifiedAsset = identified
                    };
                }
            });

            engine.RegisterResource(new McpResourceDefinition
            {
                Uri = "rpfwalker://diagnostics/recent",
                Name = "Recent Diagnostics & Operations",
                Description = "Live application diagnostics, recent MCP/agent operations, and pending confirmation plans.",
                MimeType = "application/json",
                Reader = async ct =>
                {
                    var status = await bridge.GetStatusAsync(ct).ConfigureAwait(false);
                    var recent = opLog.GetRecent(40);
                    return new
                    {
                        diagnostics = new ApplicationDiagnosticsSnapshot
                        {
                            GuiConnected = status.GuiConnected,
                            WorkingSetMb = Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024),
                            GtaKeysLoaded = RpfKeyInitializer.AreKeysLoaded,
                            NativeArchiveFixTablesFound = ArchiveDiagnosticsService.CheckArchiveFixAvailable(),
                            NativeArchiveFixStatus = ArchiveDiagnosticsService.CheckArchiveFixAvailable()
                                ? "Available (rpf_native.dll + NG tables found)"
                                : "Unavailable (missing rpf_native.dll or Cryptokeys tables)",
                            OpenArchiveCount = Math.Max(status.OpenArchiveCount, workspace.GetOpenArchivePaths().Count),
                            OpenViewerCount = status.OpenViewerCount,
                            PendingPlanCount = confirmations.ListPlans(includeCompleted: false).Count,
                            RecentErrors = recent.Where(r => !r.Success).Select(r => $"{r.TimestampUtc:HH:mm:ss} {r.Name}: {r.Error}").Take(15).ToList()
                        },
                        recentOperations = recent,
                        pendingPlans = confirmations.ListPlans(includeCompleted: false)
                    };
                }
            });

            engine.RegisterResource(new McpResourceDefinition
            {
                Uri = "rpfwalker://catalog/weapons",
                Name = "GTA V Weapons Code-Name Catalog",
                Description = "GTA V weapons reference mapping Russian/English names and slang to WEAPON_* IDs, w_* model names, .ydr/.ytd filenames, and DLC archive hints.",
                MimeType = "application/json",
                Reader = _ => Task.FromResult<object>(new
                {
                    count = GtaWeaponCatalogService.AllWeapons.Count,
                    categories = GtaWeaponCatalogService.Categories,
                    weapons = GtaWeaponCatalogService.AllWeapons
                })
            });
        }

        private static void RegisterPrompts(McpServerEngine engine)
        {
            engine.RegisterPrompt(new McpPromptDefinition
            {
                Name = "analyze_gtav_archive",
                Title = "Analyze GTA V Archive",
                Description = "Inspect an RPF archive structure, encryption, asset categories, nested RPFs, and largest entries.",
                Arguments = new List<McpPromptArgument>
                {
                    new McpPromptArgument { Name = "archive_path", Description = "Optional path to .rpf archive (defaults to active archive)", Required = false }
                },
                Builder = (args, _) =>
                {
                    args.TryGetValue("archive_path", out var path);
                    var target = string.IsNullOrWhiteSpace(path) ? "the currently active archive (check app_get_active_archive)" : path;
                    return Task.FromResult(
                        $"Analyze GTA V RPF archive: {target}.\n" +
                        "1. Call app_get_active_archive / rpf_open_archive as needed.\n" +
                        "2. Call rpf_get_archive_info and rpf_analyze_archive.\n" +
                        "3. Call rpf_validate_archive to confirm structural integrity.\n" +
                        "4. Summarize encryption, nested RPFs, asset format breakdown (YDR/YDD/YFT/YTD/YBN/YMAP/YTYP/YMT/YCD), reclaimable fragmentation space, and largest assets.");
                }
            });

            engine.RegisterPrompt(new McpPromptDefinition
            {
                Name = "analyze_3d_model",
                Title = "Analyze 3D Model",
                Description = "Inspect the active 3D model in Model Viewer or a specified YDR/YDD/YFT entry (geometry, LODs, bounds, materials, shaders, textures).",
                Arguments = new List<McpPromptArgument>
                {
                    new McpPromptArgument { Name = "entry_path", Description = "Optional model entry path (defaults to currently loaded Model Viewer asset)", Required = false }
                },
                Builder = (args, _) =>
                {
                    args.TryGetValue("entry_path", out var entry);
                    var target = string.IsNullOrWhiteSpace(entry) ? "the currently loaded Model Viewer asset" : entry;
                    return Task.FromResult(
                        $"Perform a complete 3D technical analysis of {target}.\n" +
                        "1. Check viewer_get_state and viewer_get_loaded_model (or gta_analyze_asset if an archive entry is specified).\n" +
                        "2. Inspect viewer_get_geometry_info, viewer_get_materials, viewer_get_textures, and viewer_get_shader_info.\n" +
                        "3. Report vertex/triangle totals, LOD levels, bounding box dimensions, skeleton bone count, shaders/render buckets, resolved vs missing textures, and optimization findings.");
                }
            });

            engine.RegisterPrompt(new McpPromptDefinition
            {
                Name = "find_missing_textures",
                Title = "Find Missing Textures",
                Description = "Audit an RPF archive or loaded model for missing or unresolved texture references and unused YTD textures.",
                Arguments = new List<McpPromptArgument>
                {
                    new McpPromptArgument { Name = "archive_path", Description = "Optional .rpf path", Required = false }
                },
                Builder = (args, _) =>
                {
                    args.TryGetValue("archive_path", out var path);
                    var target = string.IsNullOrWhiteSpace(path) ? "the active archive" : path;
                    return Task.FromResult(
                        $"Audit missing and unused textures in {target}.\n" +
                        "1. Call texture_find_missing and texture_find_unused.\n" +
                        "2. Group missing references by model file and suggest candidate YTD dictionaries.\n" +
                        "3. Highlight unused high-memory textures that can be cleaned up.");
                }
            });

            engine.RegisterPrompt(new McpPromptDefinition
            {
                Name = "investigate_asset_dependencies",
                Title = "Investigate Asset Dependencies",
                Description = "Trace forward dependencies and reverse references for a GTA V asset across the archive.",
                Arguments = new List<McpPromptArgument>
                {
                    new McpPromptArgument { Name = "asset_path", Description = "Asset entry path or texture/model name", Required = true }
                },
                Builder = (args, _) =>
                {
                    args.TryGetValue("asset_path", out var asset);
                    return Task.FromResult(
                        $"Investigate all dependencies and reverse references for '{asset}'.\n" +
                        "1. Call gta_identify_asset and gta_find_dependencies.\n" +
                        "2. Call gta_find_references to find every model, YTYP archetype, or YMAP entity referencing it.\n" +
                        "3. Present a clear dependency graph and flag any broken links.");
                }
            });

            engine.RegisterPrompt(new McpPromptDefinition
            {
                Name = "diagnose_rpf_archive",
                Title = "Diagnose RPF Archive",
                Description = "Run diagnostics, validation, and safe repair preview on an RPF archive without modifying files.",
                Arguments = new List<McpPromptArgument>
                {
                    new McpPromptArgument { Name = "archive_path", Description = "Optional .rpf path", Required = false }
                },
                Builder = (args, _) =>
                {
                    args.TryGetValue("archive_path", out var path);
                    var target = string.IsNullOrWhiteSpace(path) ? "the active archive" : path;
                    return Task.FromResult(
                        $"Diagnose RPF archive health for {target}.\n" +
                        "1. Call archive_diagnose, archive_validate, and archive_get_errors.\n" +
                        "2. Call archive_repair_preview to evaluate safe recovery steps.\n" +
                        "3. Explain root causes clearly and NEVER execute archive_repair_execute without explicit user confirmation.");
                }
            });

            engine.RegisterPrompt(new McpPromptDefinition
            {
                Name = "compare_game_assets",
                Title = "Compare Game Assets",
                Description = "Compare two RPF archives or two GTA V asset entries to identify added, removed, and modified data.",
                Arguments = new List<McpPromptArgument>
                {
                    new McpPromptArgument { Name = "left_path", Description = "First archive or entry path", Required = true },
                    new McpPromptArgument { Name = "right_path", Description = "Second archive or entry path", Required = true }
                },
                Builder = (args, _) =>
                {
                    args.TryGetValue("left_path", out var left);
                    args.TryGetValue("right_path", out var right);
                    return Task.FromResult(
                        $"Compare '{left}' against '{right}'.\n" +
                        "1. Use rpf_compare_entries (with compute_hashes=true if comparing RPF archives) or gta_analyze_asset on both entries.\n" +
                        "2. Summarize additions, removals, size deltas, and structural/material/texture differences.");
                }
            });

            engine.RegisterPrompt(new McpPromptDefinition
            {
                Name = "explain_model_materials",
                Title = "Explain Model Materials",
                Description = "Explain shaders, render buckets, sampler slots, and textures used by the current or target GTA V model.",
                Arguments = new List<McpPromptArgument>
                {
                    new McpPromptArgument { Name = "entry_path", Description = "Optional model entry path", Required = false }
                },
                Builder = (args, _) =>
                {
                    args.TryGetValue("entry_path", out var entry);
                    var target = string.IsNullOrWhiteSpace(entry) ? "the active Model Viewer model" : entry;
                    return Task.FromResult(
                        $"Explain every material and shader on {target}.\n" +
                        "1. Inspect viewer_get_materials, viewer_get_shader_info, and viewer_get_textures (or gta_analyze_asset).\n" +
                        "2. Group by shader preset (.sps), explain render bucket behavior, sampler assignments (diffuse/normal/spec/detail/env), and call out missing textures.");
                }
            });

            engine.RegisterPrompt(new McpPromptDefinition
            {
                Name = "optimize_asset_workflow",
                Title = "Optimize Asset Workflow",
                Description = "Audit an RPF mod package for oversized textures, missing dependencies, fragmentation, and ArchiveFix readiness.",
                Arguments = new List<McpPromptArgument>
                {
                    new McpPromptArgument { Name = "archive_path", Description = "Optional .rpf path", Required = false }
                },
                Builder = (args, _) =>
                {
                    args.TryGetValue("archive_path", out var path);
                    var target = string.IsNullOrWhiteSpace(path) ? "the active archive" : path;
                    return Task.FromResult(
                        $"Run an optimization audit on {target}.\n" +
                        "1. Check rpf_analyze_archive (largest files, fragmentation).\n" +
                        "2. Check texture_find_unused and texture_find_missing (VRAM waste & broken texture links).\n" +
                        "3. Check archive_diagnose (OPEN vs NG ArchiveFix readiness).\n" +
                        "4. Produce a prioritized, evidence-backed optimization checklist.");
                }
            });

            engine.RegisterPrompt(new McpPromptDefinition
            {
                Name = "reskin_gtav_weapon",
                Title = "Reskin GTA V Weapon (RPF Walker + Blender)",
                Description = "End-to-end weapon skin workflow: resolve weapon code name, export .ydr/.ytd for Blender, apply/bake custom texture, compile back, validate budget, and preview in Model Viewer.",
                Arguments = new List<McpPromptArgument>
                {
                    new McpPromptArgument { Name = "weapon_name", Description = "Weapon name or slang (e.g. 'калаш', 'Carbine Rifle', 'WEAPON_PISTOL50')", Required = true },
                    new McpPromptArgument { Name = "texture_idea", Description = "Desired skin idea or local texture path", Required = false }
                },
                Builder = (args, _) =>
                {
                    args.TryGetValue("weapon_name", out var weapon);
                    args.TryGetValue("texture_idea", out var idea);
                    var targetWeapon = string.IsNullOrWhiteSpace(weapon) ? "requested weapon" : weapon;
                    var skinDesc = string.IsNullOrWhiteSpace(idea) ? "user-provided texture/concept" : idea;
                    return Task.FromResult(
                        $"Create a custom GTA V weapon skin for '{targetWeapon}' ({skinDesc}).\n" +
                        "1. Call gta_list_weapons(query) to resolve the exact Weapon ID and w_* model name.\n" +
                        "2. Call rpf_search_files for <model>.ydr and <model>.ytd in the active/weapon RPF archive.\n" +
                        "3. Export both via model_export_for_blender into a working directory.\n" +
                        "4. Open in Blender (model_open_in_blender / blender-mcp), apply or bake the custom diffuse texture onto the weapon UV while preserving original normal (_n) and specular (_s) maps, and save updated .dds.\n" +
                        "5. Compile back via model_import_from_xml(preview_in_viewer=true) and validate via model_validate_gta_budget.\n" +
                        "6. Only after user approval, prepare archive_create_change_plan -> archive_apply_plan (with SHA-256 backup).");
                }
            });
        }
    }
}
