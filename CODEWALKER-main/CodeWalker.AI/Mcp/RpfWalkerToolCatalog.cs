// CodeWalker.AI/Mcp/RpfWalkerToolCatalog.cs
using CodeWalker.AI.Bridge;
using CodeWalker.AI.MultiAgent;
using CodeWalker.AI.Security;
using CodeWalker.AI.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.AI.Mcp
{
    public static class RpfWalkerToolCatalog
    {
        public static void RegisterAll(
            McpServerEngine engine,
            IApplicationBridge bridge,
            RpfWorkspaceService workspace,
            GtaAssetIntelligenceService assetIntel,
            ArchiveDiagnosticsService diagnostics,
            ModelWorkshopService modelWorkshop,
            ModsWorkspaceService modsWorkspace,
            PendingConfirmationManager confirmations,
            OperationLogService opLog,
            Func<AgentRegistry> agentRegistryProvider = null,
            Func<MasterOrchestrator> orchestratorProvider = null)
        {
            async Task<string> ResolveArchivePathAsync(JsonElement args, CancellationToken ct)
            {
                var explicitPath = JsonArgs.GetString(args, "archive_path");
                if (!string.IsNullOrWhiteSpace(explicitPath)) return explicitPath;
                var guiActive = await bridge.GetActiveArchiveAsync(ct).ConfigureAwait(false);
                if (guiActive?.HasActiveArchive == true && !string.IsNullOrWhiteSpace(guiActive.ArchivePath))
                    return guiActive.ArchivePath;
                return workspace.ActiveArchivePath;
            }

            // After an archive was already modified + validated, a GUI refresh failure (bridge busy, window closing,
            // STDIO host lost the pipe) must not turn the successful write into a tool error that the AI then retries.
            async Task<bool> TryRefreshGuiAsync(string archivePath, CancellationToken ct)
            {
                try
                {
                    return await bridge.RefreshArchiveInGuiAsync(archivePath, ct).ConfigureAwait(false);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    return false;
                }
            }

            // =========================================================================
            // PHASE 3: RPF EXPLORER TOOLS (13)
            // =========================================================================

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "rpf_list_archives",
                Category = "rpf",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "List currently open RPF archives in RPFWalker GUI and MCP workspace, plus optional discovery inside a directory.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["directory_path"] = McpSchemaBuilder.String("Optional filesystem directory to scan for .rpf files"),
                    ["recursive"] = McpSchemaBuilder.Boolean("Whether to scan subdirectories when directory_path is provided (default false)")
                }),
                Handler = async (args, ct) =>
                {
                    var guiActive = await bridge.GetActiveArchiveAsync(ct).ConfigureAwait(false);
                    var workspaceOpen = workspace.ListOpenArchives();
                    var discovered = new List<object>();

                    var dirPath = JsonArgs.GetString(args, "directory_path");
                    if (!string.IsNullOrWhiteSpace(dirPath))
                    {
                        var safeDir = engine.Security.ValidateFileSystemPath(dirPath, mustExist: true, expectDirectory: true);
                        var recursive = JsonArgs.GetBool(args, "recursive", false);
                        var opt = new EnumerationOptions
                        {
                            RecurseSubdirectories = recursive, IgnoreInaccessible = true,
                            AttributesToSkip = FileAttributes.ReparsePoint
                        };
                        foreach (var file in Directory.EnumerateFiles(safeDir, "*.rpf", opt).Take(500))
                        {
                            ct.ThrowIfCancellationRequested();
                            var fi = new FileInfo(file);
                            discovered.Add(new { name = fi.Name, path = fi.FullName, sizeBytes = fi.Length });
                        }
                    }

                    return new
                    {
                        guiActiveArchive = guiActive?.ArchivePath,
                        guiOpenRoots = guiActive?.OpenRootPaths ?? new List<string>(),
                        workspaceActiveArchive = workspace.ActiveArchivePath,
                        workspaceOpenArchives = workspaceOpen,
                        discoveredArchives = discovered
                    };
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "rpf_open_archive",
                Category = "rpf",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Open an RPF7 archive in the MCP workspace and optionally display it in the connected RPFWalker GUI.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Absolute path to the .rpf archive"),
                    ["open_in_gui"] = McpSchemaBuilder.Boolean("Also open the archive in RPFWalker Explorer GUI if connected (default true)")
                }, "archive_path"),
                Handler = async (args, ct) =>
                {
                    var path = JsonArgs.RequireString(args, "archive_path");
                    var info = await workspace.OpenArchiveAsync(path, ct).ConfigureAwait(false);
                    var guiOpened = false;
                    if (JsonArgs.GetBool(args, "open_in_gui", true))
                    {
                        guiOpened = await bridge.OpenArchiveInGuiAsync(info.Path, ct).ConfigureAwait(false);
                    }
                    return new { opened = true, guiOpened, archive = info };
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "rpf_close_archive",
                Category = "rpf",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Close an open RPF archive handle in the MCP workspace (and optionally in GUI).",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (defaults to active archive)"),
                    ["close_in_gui"] = McpSchemaBuilder.Boolean("Also close tab in GUI if connected (default false)")
                }),
                Handler = async (args, ct) =>
                {
                    var path = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(path)) path = engine.Security.ValidateFileSystemPath(path);
                    var closedWorkspace = workspace.CloseArchive(path);
                    var closedGui = false;
                    if (JsonArgs.GetBool(args, "close_in_gui", false) && !string.IsNullOrWhiteSpace(path))
                    {
                        closedGui = await bridge.CloseArchiveInGuiAsync(path, ct).ConfigureAwait(false);
                    }
                    return new { archivePath = path, closedWorkspace, closedGui };
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "rpf_get_archive_info",
                Category = "rpf",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Return real RPF7 header, encryption, entry counts, and nested RPF list for an archive.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (defaults to active archive)")
                }),
                Handler = async (args, ct) =>
                {
                    var path = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    return await workspace.GetArchiveInfoAsync(path, ct).ConfigureAwait(false);
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "rpf_list_directory",
                Category = "rpf",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "List directories and files inside an RPF archive folder (supports nested RPFs and recursive walk).",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (defaults to active archive)"),
                    ["directory_path"] = McpSchemaBuilder.String("Relative directory path inside the archive (empty = root)"),
                    ["recursive"] = McpSchemaBuilder.Boolean("Recurse into subdirectories and nested RPFs (default false)"),
                    ["max_entries"] = McpSchemaBuilder.Integer("Maximum entries to return (default 500)", 1, 5000)
                }),
                Handler = async (args, ct) =>
                {
                    var path = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    var dir = JsonArgs.GetString(args, "directory_path");
                    var recursive = JsonArgs.GetBool(args, "recursive", false);
                    var max = JsonArgs.GetInt(args, "max_entries", 500);
                    return await workspace.ListDirectoryAsync(path, dir, recursive, max, ct).ConfigureAwait(false);
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "rpf_search_files",
                Category = "rpf",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Search entries across an RPF archive (including nested RPFs) by name/wildcard, extension, path filter, and byte size.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (defaults to active archive)"),
                    ["query"] = McpSchemaBuilder.String("Substring or wildcard pattern (e.g. '*car*', 'adder', '*.ytd')"),
                    ["extension"] = McpSchemaBuilder.String("Optional extension filter (e.g. '.ytd', '.yft', '.ydr')"),
                    ["path_filter"] = McpSchemaBuilder.String("Optional substring that must appear in entry path"),
                    ["min_size"] = McpSchemaBuilder.Integer("Minimum size in bytes"),
                    ["max_size"] = McpSchemaBuilder.Integer("Maximum size in bytes"),
                    ["max_results"] = McpSchemaBuilder.Integer("Maximum results to return (default 250)", 1, 2000)
                }),
                Handler = async (args, ct) =>
                {
                    var path = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    return await workspace.SearchFilesAsync(
                        path,
                        JsonArgs.GetString(args, "query"),
                        JsonArgs.GetString(args, "extension"),
                        JsonArgs.GetString(args, "path_filter"),
                        JsonArgs.GetNullableLong(args, "min_size"),
                        JsonArgs.GetNullableLong(args, "max_size"),
                        JsonArgs.GetInt(args, "max_results", 250),
                        ct).ConfigureAwait(false);
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "rpf_get_entry_info",
                Category = "rpf",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Get detailed RPF metadata for a single entry (size, compressed/uncompressed, encryption, RSC7 version & page sizes).",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (defaults to active archive)"),
                    ["entry_path"] = McpSchemaBuilder.String("Relative entry path inside the RPF archive")
                }, "entry_path"),
                Handler = async (args, ct) =>
                {
                    var path = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    var entryPath = JsonArgs.RequireString(args, "entry_path");
                    return await workspace.GetEntryInfoAsync(path, entryPath, ct).ConfigureAwait(false);
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "rpf_extract_file",
                Category = "rpf",
                AccessLevel = ToolAccessLevel.WriteFiles,
                Annotations = new McpToolAnnotations { ReadOnlyHint = false, IdempotentHint = false },
                Description = "Extract a single file from an RPF archive to a validated output directory (reconstructs RSC7 header unless raw=true).",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (defaults to active archive)"),
                    ["entry_path"] = McpSchemaBuilder.String("Relative entry path inside the RPF archive"),
                    ["output_directory"] = McpSchemaBuilder.String("Destination directory on disk"),
                    ["raw"] = McpSchemaBuilder.Boolean("Extract raw decompressed bytes without RSC7 header (default false)")
                }, "entry_path", "output_directory"),
                Handler = async (args, ct) =>
                {
                    var path = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    return await workspace.ExtractFileAsync(
                        path,
                        JsonArgs.RequireString(args, "entry_path"),
                        JsonArgs.RequireString(args, "output_directory"),
                        JsonArgs.GetBool(args, "raw", false),
                        ct).ConfigureAwait(false);
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "rpf_extract_directory",
                Category = "rpf",
                AccessLevel = ToolAccessLevel.WriteFiles,
                Annotations = new McpToolAnnotations { ReadOnlyHint = false, IdempotentHint = false },
                Description = "Extract all files inside an RPF directory to a validated output directory (enforces file count & byte caps).",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (defaults to active archive)"),
                    ["directory_path"] = McpSchemaBuilder.String("Relative directory path inside the RPF archive (empty = root)"),
                    ["output_directory"] = McpSchemaBuilder.String("Destination directory on disk"),
                    ["raw"] = McpSchemaBuilder.Boolean("Extract raw bytes without RSC7 header (default false)")
                }, "output_directory"),
                Handler = async (args, ct) =>
                {
                    var path = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    return await workspace.ExtractDirectoryAsync(
                        path,
                        JsonArgs.GetString(args, "directory_path"),
                        JsonArgs.RequireString(args, "output_directory"),
                        JsonArgs.GetBool(args, "raw", false),
                        ct).ConfigureAwait(false);
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "rpf_compare_entries",
                Category = "rpf",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Compare two RPF archives to find added, removed, modified, and identical entries (optional SHA-256 comparison).",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["left_archive_path"] = McpSchemaBuilder.String("Path to baseline/left .rpf archive"),
                    ["right_archive_path"] = McpSchemaBuilder.String("Path to target/right .rpf archive"),
                    ["compute_hashes"] = McpSchemaBuilder.Boolean("Compute SHA-256 content hashes for same-sized entries (default false)"),
                    ["path_filter"] = McpSchemaBuilder.String("Optional path substring filter")
                }, "left_archive_path", "right_archive_path"),
                Handler = async (args, ct) => await workspace.CompareArchivesAsync(
                    JsonArgs.RequireString(args, "left_archive_path"),
                    JsonArgs.RequireString(args, "right_archive_path"),
                    JsonArgs.GetBool(args, "compute_hashes", false),
                    JsonArgs.GetString(args, "path_filter"),
                    ct).ConfigureAwait(false)
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "rpf_analyze_archive",
                Category = "rpf",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Perform deep structural analysis of an RPF archive: format/category counts, byte totals, fragmentation estimate, encryption breakdown, and largest files.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (defaults to active archive)"),
                    ["top_largest"] = McpSchemaBuilder.Integer("Number of largest entries to return (default 15)", 1, 100)
                }),
                Handler = async (args, ct) =>
                {
                    var path = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    return await workspace.AnalyzeArchiveAsync(path, JsonArgs.GetInt(args, "top_largest", 15), ct).ConfigureAwait(false);
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "rpf_validate_archive",
                Category = "rpf",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Validate an RPF archive structure, nested RPF tables, encryption readability, and sampled entry extraction.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (defaults to active archive)"),
                    ["max_payload_samples"] = McpSchemaBuilder.Integer("Number of entry payloads to extract and verify (default 64)", 1, 256)
                }),
                Handler = async (args, ct) =>
                {
                    var path = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    return await workspace.ValidateArchiveAsync(path, JsonArgs.GetInt(args, "max_payload_samples", 64), ct).ConfigureAwait(false);
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "rpf_export_metadata",
                Category = "rpf",
                AccessLevel = ToolAccessLevel.WriteFiles,
                Annotations = new McpToolAnnotations { ReadOnlyHint = false, IdempotentHint = false },
                Description = "Export full RPF archive structure and metadata report to JSON or CSV on disk.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (defaults to active archive)"),
                    ["output_path"] = McpSchemaBuilder.String("Destination file path (.json or .csv)"),
                    ["format"] = McpSchemaBuilder.String("Export format: json or csv", new[] { "json", "csv" })
                }, "output_path"),
                Handler = async (args, ct) =>
                {
                    var path = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    var written = await workspace.ExportMetadataAsync(
                        path,
                        JsonArgs.RequireString(args, "output_path"),
                        JsonArgs.GetString(args, "format", "json"),
                        ct).ConfigureAwait(false);
                    return new { exported = true, outputPath = written, sizeBytes = new FileInfo(written).Length };
                }
            });

            // =========================================================================
            // PHASE 4: GTA V ASSET INTELLIGENCE TOOLS (9)
            // =========================================================================

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "gta_identify_asset",
                Category = "gta_asset",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Identify a GTA V asset format (YDR/YDD/YFT/YTD/YBN/YMAP/YTYP/YMT/YCD/YSC/RPF/etc.), its purpose, domain hint, RSC7 header, and real CodeWalker parser support level.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (optional if local_file_path is set or active archive exists)"),
                    ["entry_path"] = McpSchemaBuilder.String("Relative entry path inside archive"),
                    ["local_file_path"] = McpSchemaBuilder.String("Optional loose file path on disk")
                }),
                Handler = async (args, ct) =>
                {
                    var local = JsonArgs.GetString(args, "local_file_path");
                    var archive = string.IsNullOrWhiteSpace(local) ? await ResolveArchivePathAsync(args, ct).ConfigureAwait(false) : null;
                    var entry = JsonArgs.GetString(args, "entry_path");
                    return await assetIntel.IdentifyAssetAsync(archive, entry, local, ct).ConfigureAwait(false);
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "gta_analyze_asset",
                Category = "gta_asset",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Deeply parse a GTA V asset using CodeWalker.Core (models, textures, bounds, maps, archetypes, metadata, clips; honest header-only info for YSC).",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive"),
                    ["entry_path"] = McpSchemaBuilder.String("Relative entry path inside archive"),
                    ["local_file_path"] = McpSchemaBuilder.String("Optional loose file path on disk")
                }),
                Handler = async (args, ct) =>
                {
                    var local = JsonArgs.GetString(args, "local_file_path");
                    var archive = string.IsNullOrWhiteSpace(local) ? await ResolveArchivePathAsync(args, ct).ConfigureAwait(false) : null;
                    var entry = JsonArgs.GetString(args, "entry_path");
                    return await assetIntel.AnalyzeAssetAsync(archive, entry, local, ct).ConfigureAwait(false);
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "gta_get_asset_metadata",
                Category = "gta_asset",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Extract structured CodeWalker metadata fields (vertex/triangle/LOD counts, texture stats, archetype counts, entity counts, clip counts) for an asset.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive"),
                    ["entry_path"] = McpSchemaBuilder.String("Relative entry path inside archive"),
                    ["local_file_path"] = McpSchemaBuilder.String("Optional loose file path on disk")
                }),
                Handler = async (args, ct) =>
                {
                    var local = JsonArgs.GetString(args, "local_file_path");
                    var archive = string.IsNullOrWhiteSpace(local) ? await ResolveArchivePathAsync(args, ct).ConfigureAwait(false) : null;
                    var analysis = await assetIntel.AnalyzeAssetAsync(archive, JsonArgs.GetString(args, "entry_path"), local, ct).ConfigureAwait(false);
                    return new { identity = analysis.Identity, metadata = analysis.Metadata, warnings = analysis.Warnings };
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "gta_find_dependencies",
                Category = "gta_asset",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Find forward dependencies of a GTA V asset (textures referenced by model shaders, YTD/YDD/YBN/YCD linked by YTYP, archetypes referenced by YMAP).",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive"),
                    ["entry_path"] = McpSchemaBuilder.String("Relative entry path inside archive"),
                    ["local_file_path"] = McpSchemaBuilder.String("Optional loose file path on disk")
                }),
                Handler = async (args, ct) =>
                {
                    var local = JsonArgs.GetString(args, "local_file_path");
                    var archive = string.IsNullOrWhiteSpace(local) ? await ResolveArchivePathAsync(args, ct).ConfigureAwait(false) : null;
                    var analysis = await assetIntel.AnalyzeAssetAsync(archive, JsonArgs.GetString(args, "entry_path"), local, ct).ConfigureAwait(false);
                    return new
                    {
                        asset = analysis.Identity.Path,
                        format = analysis.Identity.FormatCode,
                        referencedTextures = analysis.ReferencedTextures,
                        dependencies = analysis.Dependencies,
                        missingDependencies = analysis.MissingDependencies
                    };
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "gta_find_references",
                Category = "gta_asset",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Scan an RPF archive to find all models, YTYP archetypes, or YMAP files that reference a given texture, texture dictionary, or model name.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (defaults to active archive)"),
                    ["target_name"] = McpSchemaBuilder.String("Texture name, YTD name, or model/archetype name to search references for"),
                    ["max_scanned_entries"] = McpSchemaBuilder.Integer("Max entries to inspect (default 300)", 1, 2000)
                }, "target_name"),
                Handler = async (args, ct) =>
                {
                    var path = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    var target = JsonArgs.RequireString(args, "target_name");
                    var refs = await assetIntel.FindReferencesAsync(path, target, JsonArgs.GetInt(args, "max_scanned_entries", 300), ct).ConfigureAwait(false);
                    return new { archivePath = path, targetName = target, referenceCount = refs.Count, references = refs };
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "gta_search_models",
                Category = "gta_asset",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Search 3D model entries (.ydr, .ydd, .yft) in an RPF archive by name, path, or domain hint (vehicle/ped/weapon/prop).",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (defaults to active archive)"),
                    ["query"] = McpSchemaBuilder.String("Optional name/wildcard filter"),
                    ["format"] = McpSchemaBuilder.String("Optional model extension: ydr, ydd, or yft"),
                    ["max_results"] = McpSchemaBuilder.Integer("Maximum results (default 200)", 1, 2000)
                }),
                Handler = async (args, ct) =>
                {
                    var path = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    var query = JsonArgs.GetString(args, "query");
                    var fmt = JsonArgs.GetString(args, "format");
                    var max = JsonArgs.GetInt(args, "max_results", 200);
                    // Search each model extension on its own: one generic search capped at max*3 entries of ANY type
                    // (ytd/ymt/awc...) and filtered afterwards often returned 0 models in x64e.rpf-sized archives.
                    var extensions = string.IsNullOrWhiteSpace(fmt)
                        ? new[] { ".ydr", ".ydd", ".yft" }
                        : new[] { fmt.StartsWith(".", StringComparison.Ordinal) ? fmt : "." + fmt };
                    string archivePathOut = path;
                    var models = new List<ArchiveEntryDto>();
                    var truncated = false;
                    foreach (var ext in extensions)
                    {
                        var part = await workspace.SearchFilesAsync(path, query, ext, null, null, null, max, ct).ConfigureAwait(false);
                        archivePathOut = part.ArchivePath ?? archivePathOut;
                        models.AddRange(part.Matches.Where(m => m.Extension is ".ydr" or ".ydd" or ".yft"));
                        truncated |= part.Truncated || part.Matches.Count >= max;
                    }
                    truncated |= models.Count > max;
                    var result = models.Take(max).ToList();
                    return new { archivePath = archivePathOut, count = result.Count, truncated, models = result };
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "gta_search_textures",
                Category = "gta_asset",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Parse YTD texture dictionaries in an RPF archive and search embedded textures by name, inferred role (Diffuse/Normal/Specular/Mask), DXGI format, or minimum width.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (defaults to active archive)"),
                    ["query"] = McpSchemaBuilder.String("Optional texture or YTD name substring"),
                    ["role"] = McpSchemaBuilder.String("Optional role filter (Diffuse, Normal, Specular, Mask/Utility)"),
                    ["format"] = McpSchemaBuilder.String("Optional format filter (e.g. D3DFMT_DXT5, BC7)"),
                    ["min_width"] = McpSchemaBuilder.Integer("Optional minimum texture width in pixels"),
                    ["max_ytds"] = McpSchemaBuilder.Integer("Max YTD files to parse (default 120)", 1, 500)
                }),
                Handler = async (args, ct) =>
                {
                    var path = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    var hits = await assetIntel.SearchTexturesInArchiveAsync(
                        path,
                        JsonArgs.GetString(args, "query"),
                        JsonArgs.GetString(args, "role"),
                        JsonArgs.GetString(args, "format"),
                        JsonArgs.GetNullableInt(args, "min_width"),
                        JsonArgs.GetInt(args, "max_ytds", 120),
                        ct).ConfigureAwait(false);
                    return new { archivePath = path, count = hits.Count, textures = hits };
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "gta_search_materials",
                Category = "gta_asset",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Scan 3D models in an RPF archive and search materials/shaders by shader preset (.sps), material name, or referenced texture.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (defaults to active archive)"),
                    ["query"] = McpSchemaBuilder.String("Shader name, preset, material name, or texture name substring"),
                    ["max_models"] = McpSchemaBuilder.Integer("Max models to inspect (default 100)", 1, 400)
                }),
                Handler = async (args, ct) =>
                {
                    var path = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    var hits = await assetIntel.SearchMaterialsInArchiveAsync(
                        path,
                        JsonArgs.GetString(args, "query"),
                        JsonArgs.GetInt(args, "max_models", 100),
                        ct).ConfigureAwait(false);
                    return new { archivePath = path, count = hits.Count, materials = hits };
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "gta_asset_report",
                Category = "gta_asset",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Generate a comprehensive report for a GTA V asset combining identification, deep metadata, materials, textures, dependencies, and reverse references inside the archive.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive"),
                    ["entry_path"] = McpSchemaBuilder.String("Relative entry path inside archive"),
                    ["local_file_path"] = McpSchemaBuilder.String("Optional loose file path on disk"),
                    ["include_references"] = McpSchemaBuilder.Boolean("Scan archive for reverse references (default true)")
                }),
                Handler = async (args, ct) =>
                {
                    var local = JsonArgs.GetString(args, "local_file_path");
                    var archive = string.IsNullOrWhiteSpace(local) ? await ResolveArchivePathAsync(args, ct).ConfigureAwait(false) : null;
                    var entry = JsonArgs.GetString(args, "entry_path");
                    var analysis = await assetIntel.AnalyzeAssetAsync(archive, entry, local, ct).ConfigureAwait(false);
                    var refs = new List<AssetReferenceDto>();
                    if (JsonArgs.GetBool(args, "include_references", true) && !string.IsNullOrWhiteSpace(archive))
                    {
                        refs = await assetIntel.FindReferencesAsync(archive, analysis.Identity.Name, 200, ct).ConfigureAwait(false);
                    }
                    return new
                    {
                        analysis,
                        reverseReferenceCount = refs.Count,
                        reverseReferences = refs,
                        formatSupportCatalogNote = analysis.Identity.Limitations
                    };
                }
            });

            // =========================================================================
            // PHASE 5: MODEL VIEWER AI TOOLS (11)
            // =========================================================================

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "viewer_get_state",
                Category = "viewer",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Get the live state of RPFWalker's 3D Model Viewer (whether open, loaded asset, active LOD, lighting, wireframe, grid, skeleton).",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>()),
                Handler = async (_, ct) => await bridge.GetViewerStateAsync(ct).ConfigureAwait(false)
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "viewer_get_loaded_model",
                Category = "viewer",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Get summary of the currently loaded model in Model Viewer (or report cleanly that no model is loaded).",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>()),
                Handler = async (_, ct) =>
                {
                    var state = await bridge.GetViewerStateAsync(ct).ConfigureAwait(false);
                    if (!state.IsOpen || !state.IsSceneLoaded)
                        return (object)new { loaded = false, state };
                    var info = await bridge.GetViewerModelInfoAsync(ct).ConfigureAwait(false);
                    return new { loaded = true, state, model = info };
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "viewer_get_model_info",
                Category = "viewer",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Get detailed 3D model info from the active Model Viewer: meshes, vertices, triangles, bones, LODs, bounding box, dimensions, and part groups.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>()),
                Handler = async (_, ct) =>
                {
                    var info = await bridge.GetViewerModelInfoAsync(ct).ConfigureAwait(false);
                    return info != null ? (object)info : new { loaded = false, message = "No model is currently loaded in Model Viewer." };
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "viewer_get_materials",
                Category = "viewer",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "List all materials, shaders, render buckets, and texture slots of the model currently open in Model Viewer.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>()),
                Handler = async (_, ct) =>
                {
                    var mats = await bridge.GetViewerMaterialsAsync(ct).ConfigureAwait(false);
                    return new { count = mats.Count, materials = mats };
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "viewer_get_textures",
                Category = "viewer",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "List all textures bound or referenced by the model currently open in Model Viewer (with status, source, dimensions, format, role).",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>()),
                Handler = async (_, ct) =>
                {
                    var tex = await bridge.GetViewerTexturesAsync(ct).ConfigureAwait(false);
                    return new { count = tex.Count, textures = tex };
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "viewer_get_shader_info",
                Category = "viewer",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Inspect all shaders (.sps), render buckets, sampler slots, and usage counts on the currently open Model Viewer asset.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>()),
                Handler = async (_, ct) =>
                {
                    var shaders = await bridge.GetViewerShaderInfoAsync(ct).ConfigureAwait(false);
                    return new { count = shaders.Count, shaders };
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "viewer_get_geometry_info",
                Category = "viewer",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Inspect per-mesh geometry breakdown, LODs, vertex/triangle counts, skinning flags, bone bindings, and bounding boxes of the open Model Viewer model.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>()),
                Handler = async (_, ct) =>
                {
                    var geom = await bridge.GetViewerGeometryInfoAsync(ct).ConfigureAwait(false);
                    return geom != null ? (object)geom : new { loaded = false, message = "No geometry loaded in Model Viewer." };
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "viewer_get_camera_state",
                Category = "viewer",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Get the live 3D camera yaw, pitch, distance, target, eye position, FOV, projection mode, and lighting parameters from Model Viewer.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>()),
                Handler = async (_, ct) =>
                {
                    var cam = await bridge.GetViewerCameraStateAsync(ct).ConfigureAwait(false);
                    return cam != null ? (object)cam : new { loaded = false, message = "No active Model Viewer camera." };
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "viewer_take_screenshot",
                Category = "viewer",
                AccessLevel = ToolAccessLevel.WriteFiles,
                Annotations = new McpToolAnnotations { ReadOnlyHint = false, IdempotentHint = false },
                Description = "Render an offscreen Direct3D 11 PNG screenshot of the currently open Model Viewer scene via NativeModelRenderer.CaptureOffscreen.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["output_path"] = McpSchemaBuilder.String("Optional output PNG path (defaults to temp folder)"),
                    ["width"] = McpSchemaBuilder.Integer("Output image width in pixels (256-2048, default 1024)", 256, 2048),
                    ["height"] = McpSchemaBuilder.Integer("Output image height in pixels (256-2048, default 1024)", 256, 2048),
                    ["include_base64"] = McpSchemaBuilder.Boolean("Include base64-encoded PNG preview in response (default false)")
                }),
                Handler = async (args, ct) =>
                {
                    var outPath = JsonArgs.GetString(args, "output_path");
                    if (!string.IsNullOrWhiteSpace(outPath))
                        outPath = engine.Security.ValidateOutputFilePath(outPath, ".png");
                    var w = Math.Clamp(JsonArgs.GetInt(args, "width", 1024), 256, 2048);
                    var h = Math.Clamp(JsonArgs.GetInt(args, "height", 1024), 256, 2048);
                    var b64 = JsonArgs.GetBool(args, "include_base64", false);
                    return await bridge.TakeViewerScreenshotAsync(outPath, w, h, b64, ct).ConfigureAwait(false);
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "viewer_load_asset",
                Category = "viewer",
                AccessLevel = ToolAccessLevel.UiAction,
                Description = "Open a 3D model (.ydr, .ydd, .yft) from an RPF archive or local disk directly inside the existing RPFWalker Model Viewer.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (defaults to active archive)"),
                    ["entry_path"] = McpSchemaBuilder.String("Relative model entry path inside archive"),
                    ["local_file_path"] = McpSchemaBuilder.String("Optional loose model file path on disk")
                }),
                Handler = async (args, ct) =>
                {
                    var local = JsonArgs.GetString(args, "local_file_path");
                    if (!string.IsNullOrWhiteSpace(local))
                    {
                        local = engine.Security.ValidateFileSystemPath(local, mustExist: true);
                        return await bridge.LoadAssetInViewerAsync(null, null, local, ct).ConfigureAwait(false);
                    }
                    var archive = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    var entry = McpSecurityPolicy.ValidateArchiveEntryPath(JsonArgs.RequireString(args, "entry_path"), allowEmpty: false);
                    archive = engine.Security.ValidateFileSystemPath(archive, mustExist: true);
                    return await bridge.LoadAssetInViewerAsync(archive, entry, null, ct).ConfigureAwait(false);
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "viewer_unload_asset",
                Category = "viewer",
                AccessLevel = ToolAccessLevel.UiAction,
                Description = "Close/unload the currently active Model Viewer window cleanly.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>()),
                Handler = async (_, ct) =>
                {
                    var unloaded = await bridge.UnloadViewerAssetAsync(ct).ConfigureAwait(false);
                    return new { unloaded };
                }
            });

            // =========================================================================
            // PHASE 6: TEXTURE & MATERIAL ASSISTANT TOOLS (4)
            // =========================================================================

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "texture_analyze_ytd",
                Category = "texture",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Analyze every texture inside a YTD dictionary (dimensions, DXGI format, mip levels, VRAM memory usage, inferred role).",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive"),
                    ["entry_path"] = McpSchemaBuilder.String("Relative .ytd entry path inside archive"),
                    ["local_file_path"] = McpSchemaBuilder.String("Optional loose .ytd path on disk")
                }),
                Handler = async (args, ct) =>
                {
                    var local = JsonArgs.GetString(args, "local_file_path");
                    var archive = string.IsNullOrWhiteSpace(local) ? await ResolveArchivePathAsync(args, ct).ConfigureAwait(false) : null;
                    var textures = await assetIntel.AnalyzeYtdAsync(archive, JsonArgs.GetString(args, "entry_path"), local, ct).ConfigureAwait(false);
                    return new
                    {
                        count = textures.Count,
                        totalMemoryBytes = textures.Sum(t => t.MemoryUsageBytes),
                        textures
                    };
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "texture_find_missing",
                Category = "texture",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Cross-check all models against embedded and YTD textures in an archive to report missing or unresolved texture dependencies.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (defaults to active archive)"),
                    ["max_models"] = McpSchemaBuilder.Integer("Max models to audit (default 150)", 1, 500),
                    ["max_ytds"] = McpSchemaBuilder.Integer("Max YTDs to index (default 150)", 1, 500)
                }),
                Handler = async (args, ct) =>
                {
                    var path = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    var audit = await assetIntel.AuditArchiveTexturesAsync(
                        path,
                        JsonArgs.GetInt(args, "max_models", 150),
                        JsonArgs.GetInt(args, "max_ytds", 150),
                        ct).ConfigureAwait(false);
                    return new
                    {
                        audit.ArchivePath,
                        audit.ModelsScanned,
                        audit.YtdFilesScanned,
                        audit.TotalTexturesIndexed,
                        missingCount = audit.MissingTextureReferences.Count,
                        missingTextureReferences = audit.MissingTextureReferences,
                        modelTextureMappings = audit.ModelTextureMappings
                    };
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "texture_find_unused",
                Category = "texture",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Find YTD textures inside an RPF archive that are not referenced by any scanned model shader in that archive.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (defaults to active archive)"),
                    ["max_models"] = McpSchemaBuilder.Integer("Max models to audit (default 150)", 1, 500),
                    ["max_ytds"] = McpSchemaBuilder.Integer("Max YTDs to index (default 150)", 1, 500)
                }),
                Handler = async (args, ct) =>
                {
                    var path = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    var audit = await assetIntel.AuditArchiveTexturesAsync(
                        path,
                        JsonArgs.GetInt(args, "max_models", 150),
                        JsonArgs.GetInt(args, "max_ytds", 150),
                        ct).ConfigureAwait(false);
                    return new
                    {
                        audit.ArchivePath,
                        audit.ModelsScanned,
                        audit.YtdFilesScanned,
                        unusedCount = audit.UnusedTextures.Count,
                        unusedMemoryBytes = audit.UnusedTextures.Sum(t => t.MemoryUsageBytes),
                        unusedTextures = audit.UnusedTextures
                    };
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "texture_find_similar",
                Category = "texture",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Find similar textures in an RPF archive by naming family, role (Diffuse/Normal/Specular), resolution, and compression format.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (defaults to active archive)"),
                    ["texture_name"] = McpSchemaBuilder.String("Reference texture name"),
                    ["max_results"] = McpSchemaBuilder.Integer("Maximum matches (default 25)", 1, 100)
                }, "texture_name"),
                Handler = async (args, ct) =>
                {
                    var path = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    var texName = JsonArgs.RequireString(args, "texture_name");
                    var hits = await assetIntel.FindSimilarTexturesAsync(path, texName, JsonArgs.GetInt(args, "max_results", 25), ct).ConfigureAwait(false);
                    return new { archivePath = path, targetTexture = texName, count = hits.Count, similar = hits };
                }
            });

            // =========================================================================
            // PHASE 7: AI ARCHIVE MANAGEMENT TOOLS (6)
            // =========================================================================

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "archive_create_change_plan",
                Category = "archive_edit",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Create a dry-run modification plan for an RPF archive (add, replace, delete, mkdir, rename, defrag) listing all affected files. Does NOT modify the archive until user confirms and archive_apply_plan runs.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (defaults to active archive)"),
                    ["summary"] = McpSchemaBuilder.String("Human-readable summary of planned changes"),
                    ["changes"] = McpSchemaBuilder.Array("List of planned change items", McpSchemaBuilder.Object(new Dictionary<string, object>
                    {
                        ["action"] = McpSchemaBuilder.String("Operation: add, replace, delete, mkdir, rename, defrag", new[] { "add", "replace", "delete", "mkdir", "rename", "defrag" }),
                        ["target_entry_path"] = McpSchemaBuilder.String("Target folder/entry path inside the RPF"),
                        ["source_local_path"] = McpSchemaBuilder.String("Local source file path (required for add/replace)"),
                        ["new_name"] = McpSchemaBuilder.String("New name (for mkdir/rename or optional add filename)"),
                        ["notes"] = McpSchemaBuilder.String("Optional rationale")
                    }, "action"))
                }, "changes"),
                Handler = async (args, ct) =>
                {
                    var path = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    var summary = JsonArgs.GetString(args, "summary");
                    var list = new List<PlannedChangeItem>();
                    if (args.TryGetProperty("changes", out var changesEl) && changesEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in changesEl.EnumerateArray())
                        {
                            list.Add(new PlannedChangeItem
                            {
                                Action = JsonArgs.RequireString(item, "action"),
                                TargetEntryPath = JsonArgs.GetString(item, "target_entry_path", string.Empty),
                                SourceLocalPath = JsonArgs.GetString(item, "source_local_path", string.Empty),
                                NewName = JsonArgs.GetString(item, "new_name", string.Empty),
                                Notes = JsonArgs.GetString(item, "notes", string.Empty)
                            });
                        }
                    }
                    var plan = await workspace.CreateArchiveChangePlanAsync(path, list, summary, ct).ConfigureAwait(false);
                    return new
                    {
                        plan,
                        nextStep = "Review affected entries with the user, create/verify backup, have the user confirm the plan (in AI panel or archive_confirm_plan), then execute archive_apply_plan."
                    };
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "archive_list_pending_plans",
                Category = "archive_edit",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "List pending, approved, and recent archive change/repair plans awaiting or completing confirmation.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["include_completed"] = McpSchemaBuilder.Boolean("Include applied/rejected/expired plans (default false)")
                }),
                Handler = (args, _) =>
                {
                    var plans = confirmations.ListPlans(JsonArgs.GetBool(args, "include_completed", false));
                    return Task.FromResult<object>(new { count = plans.Count, plans });
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "archive_confirm_plan",
                Category = "archive_edit",
                AccessLevel = ToolAccessLevel.WriteArchive,
                Annotations = new McpToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, RequiresConfirmation = true },
                Description = "Approve or reject a pending archive change/repair plan after explicit user confirmation (requires write mode enabled).",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["plan_id"] = McpSchemaBuilder.String("Plan ID returned by archive_create_change_plan or archive_create_recovery_plan"),
                    ["approve"] = McpSchemaBuilder.Boolean("true to request approval in the GUI, false to reject")
                }, "plan_id", "approve"),
                Handler = async (args, ct) =>
                {
                    var planId = JsonArgs.RequireString(args, "plan_id");
                    var approve = JsonArgs.RequireBool(args, "approve");
                    var plan = confirmations.GetPlan(planId) ?? throw new KeyNotFoundException("Unknown plan.");
                    if (plan.Status != ConfirmationStatus.Pending)
                        throw new InvalidOperationException("Plan is no longer pending.");
                    if (!approve) return confirmations.Reject(planId, "Rejected by MCP client");
                    var ok = await bridge.ConfirmAsync(plan.DescribeForApproval(), ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    engine.Security.EnsureAccessAllowed(ToolAccessLevel.WriteArchive, "archive_confirm_plan");
                    return ok ? confirmations.Approve(planId, Environment.UserName)
                              : confirmations.Reject(planId, "Declined in RPF Walker");
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "archive_apply_plan",
                Category = "archive_edit",
                AccessLevel = ToolAccessLevel.WriteArchive,
                Annotations = new McpToolAnnotations { ReadOnlyHint = false, DestructiveHint = true, IdempotentHint = false, RequiresConfirmation = true },
                Description = "Apply a user-confirmed archive modification plan: creates verified SHA-256 backup first; with reencrypt_ng=true converts root and nested RPFs to OPEN, applies changes, re-encrypts back to NG via NativeArchiveFix (recursive), validates result, and rolls back automatically from backup on any failure.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["plan_id"] = McpSchemaBuilder.String("Approved plan ID"),
                    ["reencrypt_ng"] = McpSchemaBuilder.Boolean("If true: backup SHA-256 -> convert to OPEN (recursive) -> apply replacements -> re-encrypt back to NG via NativeArchiveFix (recursive) -> validate -> rollback on error (default false)")
                }, "plan_id"),
                Handler = async (args, ct) =>
                {
                    var planId = JsonArgs.RequireString(args, "plan_id");
                    var reencryptNg = JsonArgs.GetBool(args, "reencrypt_ng", false);
                    var (plan, validation, backup, finalEncryption, fixScanned, fixFixed) =
                        await workspace.ApplyConfirmedPlanAsync(planId, reencryptNg, ct).ConfigureAwait(false);
                    // The archive is already modified and validated at this point: a GUI refresh failure (bridge busy,
                    // window closing) must not turn a successful apply into an error the AI then "retries".
                    var guiRefreshed = await TryRefreshGuiAsync(plan.ArchivePath, ct).ConfigureAwait(false);
                    return new
                    {
                        applied = true,
                        reencryptNg,
                        backupPath = backup.BackupFilePath,
                        backupSha256 = backup.Sha256,
                        finalEncryption,
                        replacedEntries = plan.AffectedEntries,
                        archiveFixScanned = fixScanned,
                        archiveFixFixed = fixFixed,
                        guiRefreshed,
                        plan,
                        backup,
                        validation
                    };
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "archive_create_backup",
                Category = "archive_edit",
                AccessLevel = ToolAccessLevel.WriteFiles,
                Annotations = new McpToolAnnotations { ReadOnlyHint = false, IdempotentHint = false },
                Description = "Create a durable SHA-256 verified backup copy and JSON manifest of an RPF archive before editing or repairing.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (defaults to active archive)"),
                    ["backup_directory"] = McpSchemaBuilder.String("Optional directory for backups (defaults to .rpfwalker-backups next to archive)"),
                    ["reason"] = McpSchemaBuilder.String("Reason label stored in backup manifest")
                }),
                Handler = async (args, ct) =>
                {
                    var path = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    return await workspace.CreateBackupAsync(
                        path,
                        JsonArgs.GetString(args, "backup_directory"),
                        JsonArgs.GetString(args, "reason", "manual"),
                        ct).ConfigureAwait(false);
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "archive_restore_backup",
                Category = "archive_edit",
                AccessLevel = ToolAccessLevel.WriteArchive,
                Annotations = new McpToolAnnotations { ReadOnlyHint = false, DestructiveHint = true, RequiresConfirmation = true },
                Description = "Restore an RPF archive from a verified backup file (verifies SHA-256 manifest if present and re-validates restored archive).",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["backup_file_path"] = McpSchemaBuilder.String("Path to the .bak archive backup file"),
                    ["target_archive_path"] = McpSchemaBuilder.String("Optional destination .rpf path (defaults to original source path from manifest)")
                }, "backup_file_path"),
                Handler = async (args, ct) =>
                {
                    var backupPath = JsonArgs.RequireString(args, "backup_file_path");
                    var target = JsonArgs.GetString(args, "target_archive_path");
                    var validation = await workspace.RestoreBackupAsync(backupPath, target, bridge.ConfirmAsync, ct).ConfigureAwait(false);
                    var guiRefreshed = await TryRefreshGuiAsync(validation.ArchivePath, ct).ConfigureAwait(false);
                    return new { restored = true, guiRefreshed, validation };
                }
            });

            // =========================================================================
            // PHASE 8: ARCHIVE FIX & DIAGNOSTICS TOOLS (6)
            // =========================================================================

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "archive_diagnose",
                Category = "diagnostics",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Run full RPF7 header, encryption, structure, nested archive, fragmentation, and ArchiveFix readiness diagnostics.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (defaults to active archive)")
                }),
                Handler = async (args, ct) =>
                {
                    var path = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    return await diagnostics.DiagnoseAsync(path, ct).ConfigureAwait(false);
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "archive_validate",
                Category = "diagnostics",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Validate RPF archive structure and verify payload extraction integrity.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (defaults to active archive)"),
                    ["max_payload_samples"] = McpSchemaBuilder.Integer("Max entries to extract-verify (default 64)", 1, 256)
                }),
                Handler = async (args, ct) =>
                {
                    var path = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    return await workspace.ValidateArchiveAsync(path, JsonArgs.GetInt(args, "max_payload_samples", 64), ct).ConfigureAwait(false);
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "archive_get_errors",
                Category = "diagnostics",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Return only errors and actionable diagnostic issues found in an RPF archive.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (defaults to active archive)")
                }),
                Handler = async (args, ct) =>
                {
                    var path = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    var diag = await diagnostics.DiagnoseAsync(path, ct).ConfigureAwait(false);
                    return new
                    {
                        archivePath = diag.ArchivePath,
                        errorCount = diag.Errors.Count,
                        issueCount = diag.Issues.Count,
                        errors = diag.Errors,
                        issues = diag.Issues
                    };
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "archive_create_recovery_plan",
                Category = "diagnostics",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Create a pending user-confirmable recovery/repair plan (ArchiveFix or defrag) without modifying the archive yet.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (defaults to active archive)"),
                    ["repair_action"] = McpSchemaBuilder.String("Repair strategy: auto, archive_fix, or defrag", new[] { "auto", "archive_fix", "defrag" })
                }),
                Handler = async (args, ct) =>
                {
                    var path = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    var action = JsonArgs.GetString(args, "repair_action", "auto");
                    return await diagnostics.CreateRecoveryPlanAsync(path, action, ct).ConfigureAwait(false);
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "archive_repair_preview",
                Category = "diagnostics",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Preview what archive repair (existing NativeArchiveFix or defrag) would do, including risks and backup steps, without modifying anything.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (defaults to active archive)"),
                    ["repair_action"] = McpSchemaBuilder.String("Repair strategy: auto, archive_fix, or defrag", new[] { "auto", "archive_fix", "defrag" })
                }),
                Handler = async (args, ct) =>
                {
                    var path = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    return await diagnostics.PreviewRepairAsync(path, JsonArgs.GetString(args, "repair_action", "auto"), ct).ConfigureAwait(false);
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "archive_repair_execute",
                Category = "diagnostics",
                AccessLevel = ToolAccessLevel.RepairArchive,
                Annotations = new McpToolAnnotations { ReadOnlyHint = false, DestructiveHint = true, IdempotentHint = false, RequiresConfirmation = true },
                Description = "Execute a user-confirmed archive repair plan using existing NativeArchiveFix or CodeWalker defrag, with automatic backup and post-repair validation.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["plan_id"] = McpSchemaBuilder.String("Approved repair plan ID from archive_create_recovery_plan")
                }, "plan_id"),
                Handler = async (args, ct) =>
                {
                    var planId = JsonArgs.RequireString(args, "plan_id");
                    var exec = await diagnostics.ExecuteConfirmedRepairAsync(planId, ct).ConfigureAwait(false);
                    await TryRefreshGuiAsync(exec.ArchivePath, ct).ConfigureAwait(false);
                    return exec;
                }
            });

            // =========================================================================
            // PHASE 9: APPLICATION CONTROL TOOLS (9)
            // =========================================================================

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "app_get_status",
                Category = "app",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Get current RPFWalker application status (GUI connection, active archive, open viewers, edit/read-only mode, GTA path).",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>()),
                Handler = async (_, ct) => await bridge.GetStatusAsync(ct).ConfigureAwait(false)
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "app_get_version",
                Category = "app",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Get RPFWalker application version, MCP protocol version, and .NET runtime version.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>()),
                Handler = async (_, ct) =>
                {
                    var status = await bridge.GetStatusAsync(ct).ConfigureAwait(false);
                    return new
                    {
                        application = status.ApplicationName,
                        appVersion = status.Version,
                        mcpServer = McpServerEngine.ServerName,
                        mcpServerVersion = McpServerEngine.ServerVersion,
                        mcpProtocolVersion = McpServerEngine.ProtocolVersion,
                        dotnetVersion = Environment.Version.ToString(),
                        os = System.Runtime.InteropServices.RuntimeInformation.OSDescription
                    };
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "app_get_open_documents",
                Category = "app",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "List all open archives, folders, and viewer windows in RPFWalker.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>()),
                Handler = async (_, ct) =>
                {
                    var docs = await bridge.GetOpenDocumentsAsync(ct).ConfigureAwait(false);
                    return new { count = docs.Count, documents = docs };
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "app_get_active_archive",
                Category = "app",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Get the active RPF archive, current folder, and selected entries in RPFWalker Explorer.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>()),
                Handler = async (_, ct) => await bridge.GetActiveArchiveAsync(ct).ConfigureAwait(false)
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "app_get_active_viewer",
                Category = "app",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Get the active Model Viewer window state and loaded model summary.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>()),
                Handler = async (_, ct) => await bridge.GetViewerStateAsync(ct).ConfigureAwait(false)
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "app_get_application_settings",
                Category = "app",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Read safe, non-secret RPFWalker settings (GTA path, Gen9 flag, theme, Rust engine flags, confirmation defaults).",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>()),
                Handler = async (_, ct) => await bridge.GetSettingsAsync(ct).ConfigureAwait(false)
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "app_get_recent_operations",
                Category = "app",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Return recent audited MCP, bridge, archive, and multi-agent operations.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["limit"] = McpSchemaBuilder.Integer("Max operation entries to return (default 30)", 1, 500),
                    ["category"] = McpSchemaBuilder.String("Optional category filter: mcp, bridge, agent, archive, repair")
                }),
                Handler = (args, _) =>
                {
                    var limit = JsonArgs.GetInt(args, "limit", 30);
                    var cat = JsonArgs.GetString(args, "category");
                    var ops = opLog.GetRecent(limit, cat);
                    return Task.FromResult<object>(new { count = ops.Count, operations = ops });
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "app_get_diagnostics",
                Category = "app",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Return runtime diagnostics: memory usage, GTA key status, ArchiveFix availability, open windows, pending plans, and recent errors.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>()),
                Handler = async (_, ct) => await engine.ReadResourceAsync("rpfwalker://diagnostics/recent", ct).ConfigureAwait(false)
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "app_get_capabilities",
                Category = "app",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Return complete RPFWalker AI & MCP capability discovery manifest (supported formats, limitations, tool/resource/prompt/agent counts).",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>()),
                Handler = async (_, ct) => await engine.ReadResourceAsync("rpfwalker://application/capabilities", ct).ConfigureAwait(false)
            });

            // =========================================================================
            // PHASE 16: MULTI-AGENT ORCHESTRATION TOOLS (3)
            // =========================================================================

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "agent_list_specialists",
                Category = "multi_agent",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "List all registered specialized AI subagents in the dynamic Agent Registry, their allowed MCP tools, availability, and current load.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>()),
                Handler = (_, _) =>
                {
                    var registry = agentRegistryProvider?.Invoke();
                    if (registry == null)
                        return Task.FromResult<object>(new { count = 0, agents = Array.Empty<object>(), extensionSlots = Array.Empty<object>() });
                    return Task.FromResult<object>(new
                    {
                        count = registry.GetAllAgents().Count,
                        agents = registry.GetAgentStatusSnapshots(),
                        plannedExtensionSlots = registry.GetPlannedExtensionSlots()
                    });
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "agent_get_status",
                Category = "multi_agent",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Get live execution status, history, load, and recent findings of a specific subagent or all subagents.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["agent_id"] = McpSchemaBuilder.String("Optional agent_id (if omitted, returns status of all agents)")
                }),
                Handler = (args, _) =>
                {
                    var registry = agentRegistryProvider?.Invoke();
                    if (registry == null)
                        return Task.FromResult<object>(new { available = false });
                    var agentId = JsonArgs.GetString(args, "agent_id");
                    if (!string.IsNullOrWhiteSpace(agentId))
                    {
                        var snap = registry.GetAgentStatusSnapshot(agentId)
                            ?? throw new KeyNotFoundException("Unknown agent_id: " + agentId);
                        return Task.FromResult<object>(snap);
                    }
                    return Task.FromResult<object>(new { agents = registry.GetAgentStatusSnapshots() });
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "agent_delegate_task",
                Category = "multi_agent",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Delegate a complex RPFWalker task locally or, when configured and approved in the GUI, via Google Gemini to the Master Orchestrator, which decomposes it across specialized subagents in parallel and runs QA validation.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["request"] = McpSchemaBuilder.String("Task description for the Master Orchestrator"),
                    ["target_agent_id"] = McpSchemaBuilder.String("Optional specific specialist agent_id to focus delegation on"),
                    ["archive_path"] = McpSchemaBuilder.String("Optional archive path context"),
                    ["entry_path"] = McpSchemaBuilder.String("Optional asset entry path context")
                }, "request"),
                Handler = async (args, ct) =>
                {
                    var orchestrator = orchestratorProvider?.Invoke()
                        ?? throw new InvalidOperationException("Multi-Agent Master Orchestrator is not initialized.");
                    var request = JsonArgs.RequireString(args, "request");
                    if (orchestrator.UsesGemini && !await bridge.ConfirmAsync(
                        $"Передать запрос и контекст проекта в Google Gemini? Возможна оплата по тарифу API.\n\n{request}", ct).ConfigureAwait(false))
                        throw new UnauthorizedAccessException("Gemini request declined.");
                    var targetAgent = JsonArgs.GetString(args, "target_agent_id");
                    var archive = JsonArgs.GetString(args, "archive_path");
                    var entry = JsonArgs.GetString(args, "entry_path");
                    return await orchestrator.ExecuteRequestAsync(request, archive, entry, targetAgent, ct).ConfigureAwait(false);
                }
            });

            // =========================================================================
            // MODEL WORKSHOP & BLENDER/SOLLUMZ BRIDGE TOOLS (6)
            // =========================================================================

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "model_blender_status",
                Category = "model_workshop",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Detect local Blender installations, version, and whether the Sollumz GTA V addon is installed.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>()),
                Handler = (_, _) => Task.FromResult<object>(modelWorkshop.DetectBlenderEnvironment())
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "model_export_for_blender",
                Category = "model_workshop",
                AccessLevel = ToolAccessLevel.WriteFiles,
                Annotations = new McpToolAnnotations { ReadOnlyHint = false, IdempotentHint = false },
                Description = "Export a GTA V asset (.ydr/.ydd/.yft/.ybn/.ytd) to CodeWalker XML (+ DDS textures), optional Wavefront .obj, and a ready-to-run Blender/Sollumz import script.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive (optional if local_file_path is set or active archive exists)"),
                    ["entry_path"] = McpSchemaBuilder.String("Relative entry path inside archive"),
                    ["local_file_path"] = McpSchemaBuilder.String("Optional loose asset file path on disk"),
                    ["output_directory"] = McpSchemaBuilder.String("Destination workspace folder for Blender export"),
                    ["export_obj"] = McpSchemaBuilder.Boolean("Also export Wavefront .obj for 3D models (default true)")
                }, "output_directory"),
                Handler = async (args, ct) =>
                {
                    var local = JsonArgs.GetString(args, "local_file_path");
                    var archive = string.IsNullOrWhiteSpace(local) ? await ResolveArchivePathAsync(args, ct).ConfigureAwait(false) : null;
                    return await modelWorkshop.ExportForBlenderAsync(
                        archive,
                        JsonArgs.GetString(args, "entry_path"),
                        local,
                        JsonArgs.RequireString(args, "output_directory"),
                        JsonArgs.GetBool(args, "export_obj", true),
                        ct).ConfigureAwait(false);
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "model_import_from_xml",
                Category = "model_workshop",
                AccessLevel = ToolAccessLevel.WriteFiles,
                Annotations = new McpToolAnnotations { ReadOnlyHint = false, IdempotentHint = false },
                Description = "Compile an edited CodeWalker/Sollumz XML (.ydr.xml/.ydd.xml/.yft.xml/.ybn.xml/.ytd.xml) back into a binary GTA V resource and validate it through CodeWalker.Core.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["source_xml_path"] = McpSchemaBuilder.String("Path to edited CodeWalker XML file"),
                    ["output_directory"] = McpSchemaBuilder.String("Destination directory for compiled GTA V binary"),
                    ["preview_in_viewer"] = McpSchemaBuilder.Boolean("Also open compiled 3D model in RPFWalker Model Viewer (default false)")
                }, "source_xml_path", "output_directory"),
                Handler = async (args, ct) =>
                {
                    var compiled = await modelWorkshop.CompileFromXmlAsync(
                        JsonArgs.RequireString(args, "source_xml_path"),
                        JsonArgs.RequireString(args, "output_directory"),
                        ct).ConfigureAwait(false);
                    ViewerStateSnapshot viewer = null;
                    if (JsonArgs.GetBool(args, "preview_in_viewer", false))
                    {
                        var ext = Path.GetExtension(compiled.CompiledBinaryPath).ToLowerInvariant();
                        if (ext is ".ydr" or ".ydd" or ".yft")
                            viewer = await bridge.LoadAssetInViewerAsync(null, null, compiled.CompiledBinaryPath, ct).ConfigureAwait(false);
                    }
                    return new { compiled, viewer };
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "model_generate_blender_script",
                Category = "model_workshop",
                AccessLevel = ToolAccessLevel.WriteFiles,
                Annotations = new McpToolAnnotations { ReadOnlyHint = false, IdempotentHint = false },
                Description = "Generate a ready-to-run Blender Python (bpy) script for GTA V modeling: starter prop template, Sollumz XML import, automatic LOD decimation, or export.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["template"] = McpSchemaBuilder.String("Script template", new[] { "create_gta_prop_template", "import_sollumz_xml", "create_lod_decimate", "export_sollumz_xml" }),
                    ["output_script_path"] = McpSchemaBuilder.String("Destination .py script path"),
                    ["model_name"] = McpSchemaBuilder.String("Target model name (default custom_gta_prop)"),
                    ["source_path"] = McpSchemaBuilder.String("Optional XML/OBJ path for import_sollumz_xml")
                }, "template", "output_script_path"),
                Handler = async (args, ct) => await modelWorkshop.GenerateBlenderScriptAsync(
                    JsonArgs.RequireString(args, "template"),
                    JsonArgs.RequireString(args, "output_script_path"),
                    JsonArgs.GetString(args, "model_name", "custom_gta_prop"),
                    JsonArgs.GetString(args, "source_path"),
                    ct).ConfigureAwait(false)
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "model_open_in_blender",
                Category = "model_workshop",
                AccessLevel = ToolAccessLevel.WriteFiles,
                Annotations = new McpToolAnnotations { ReadOnlyHint = false, IdempotentHint = false },
                Description = "Launch installed Blender GUI with an exported .obj, Sollumz .xml, .blend, or a .py script generated in this session by model_generate_blender_script / model_export_for_blender (other .py files are refused).",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["file_path"] = McpSchemaBuilder.String("Optional .obj, .xml, .blend, or session-generated .py file to open in Blender")
                }),
                Handler = async (args, ct) =>
                {
                    var path = JsonArgs.GetString(args, "file_path");
                    if (!string.IsNullOrWhiteSpace(path)) path = engine.Security.ValidateFileSystemPath(path, true);
                    if (!await bridge.ConfirmAsync($"Запустить Blender?\n{path}", ct).ConfigureAwait(false))
                        throw new UnauthorizedAccessException("Blender launch declined.");
                    ct.ThrowIfCancellationRequested();
                    engine.Security.EnsureAccessAllowed(ToolAccessLevel.WriteFiles, "model_open_in_blender");
                    return modelWorkshop.OpenInBlender(path);
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "model_validate_gta_budget",
                Category = "model_workshop",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Validate a GTA V 3D model (.ydr/.ydd/.yft) against GTA V engine limits (65,535 verts/geometry, 128 bones, LOD tiers, shaders, missing textures).",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Path to .rpf archive"),
                    ["entry_path"] = McpSchemaBuilder.String("Relative model entry path inside archive"),
                    ["local_file_path"] = McpSchemaBuilder.String("Optional loose model file path on disk")
                }),
                Handler = async (args, ct) =>
                {
                    var local = JsonArgs.GetString(args, "local_file_path");
                    var archive = string.IsNullOrWhiteSpace(local) ? await ResolveArchivePathAsync(args, ct).ConfigureAwait(false) : null;
                    return await modelWorkshop.ValidateGtaModelBudgetAsync(archive, JsonArgs.GetString(args, "entry_path"), local, ct).ConfigureAwait(false);
                }
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "gta_list_weapons",
                Category = "asset_intel",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Search or list GTA V weapons with internal Weapon IDs (WEAPON_*), model names (w_*), .ydr/.ytd filenames, and DLC/archive hints. Supports English, Russian, and slang aliases (e.g. 'калаш', 'м4', 'дигл', 'узи', 'снайпа').",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["query"] = McpSchemaBuilder.String("Optional search query (Russian/English name, slang alias, WEAPON_* ID, or w_* model name)"),
                    ["category"] = McpSchemaBuilder.String("Optional weapon category filter", new[] { "pistol", "smg", "shotgun", "assault_rifle", "lmg", "sniper", "heavy", "throwable", "melee" })
                }),
                Handler = (args, _) =>
                {
                    var query = JsonArgs.GetString(args, "query");
                    var category = JsonArgs.GetString(args, "category");
                    var matches = GtaWeaponCatalogService.Search(query, category);
                    return Task.FromResult<object>(new
                    {
                        totalCatalogCount = GtaWeaponCatalogService.AllWeapons.Count,
                        matchedCount = matches.Count,
                        categories = GtaWeaponCatalogService.Categories,
                        weapons = matches
                    });
                }
            });

            // =========================================================================
            // SAFE MODS FOLDER & ENCRYPTION CONVERSION TOOLS (3)
            // =========================================================================

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "mods_status",
                Category = "mods",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Inspect <game_dir>\\mods folder, detect GTA V Legacy/Enhanced (Gen9) and mod loaders (OpenRPF.asi / RageOpenV.asi / OpenIV.asi / ScriptHookV.dll / dinput8.dll / dsound.dll), and list overridden .rpf archives in mods\\.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["game_dir"] = McpSchemaBuilder.String("Optional path to GTA V installation folder (defaults to configured GTA V folder in RPF Walker settings)")
                }),
                Handler = async (args, ct) =>
                    await modsWorkspace.GetModsStatusAsync(JsonArgs.GetString(args, "game_dir"), ct).ConfigureAwait(false)
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "mods_prepare_archive",
                Category = "mods",
                AccessLevel = ToolAccessLevel.WriteArchive,
                Annotations = new McpToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, IdempotentHint = true },
                Description = "Safely copy an original .rpf archive from <game_dir> into <game_dir>\\mods\\<same relative path> with SHA-256 verification. Never overwrites an existing copy in mods\\ and never modifies original game files.",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["game_dir"] = McpSchemaBuilder.String("Optional path to GTA V installation folder (defaults to configured GTA V folder)"),
                    ["archive_relative_path"] = McpSchemaBuilder.String("Relative archive path inside game_dir, e.g. 'x64e.rpf' or 'update\\update.rpf'")
                }, "archive_relative_path"),
                Handler = async (args, ct) =>
                    await modsWorkspace.PrepareArchiveInModsAsync(
                        JsonArgs.GetString(args, "game_dir"),
                        JsonArgs.RequireString(args, "archive_relative_path"),
                        ct).ConfigureAwait(false)
            });

            engine.RegisterTool(new McpToolDefinition
            {
                Name = "archive_convert_encryption",
                Category = "mods",
                AccessLevel = ToolAccessLevel.ReadOnly,
                Description = "Create a confirmation plan to convert an archive between OPEN (RpfFile.EnsureValidEncryption) and NG (NativeArchiveFix). Requires archive_confirm_plan -> archive_repair_execute (with SHA-256 backup & validation).",
                InputSchema = McpSchemaBuilder.Object(new Dictionary<string, object>
                {
                    ["archive_path"] = McpSchemaBuilder.String("Full path to .rpf archive"),
                    ["target"] = McpSchemaBuilder.String("Target encryption format", new[] { "OPEN", "NG" }),
                    ["recursive"] = McpSchemaBuilder.Boolean("Convert nested RPF archives recursively (default true)")
                }, "archive_path", "target"),
                Handler = async (args, ct) =>
                {
                    var path = await ResolveArchivePathAsync(args, ct).ConfigureAwait(false);
                    var target = JsonArgs.RequireString(args, "target");
                    var recursive = JsonArgs.GetBool(args, "recursive", true);
                    var plan = await diagnostics.CreateConvertEncryptionPlanAsync(path, target, recursive, ct).ConfigureAwait(false);
                    return new
                    {
                        plan,
                        nextStep = "Confirm the plan via archive_confirm_plan(plan_id, approve=true), then execute via archive_repair_execute(plan_id)."
                    };
                }
            });
        }
    }
}
