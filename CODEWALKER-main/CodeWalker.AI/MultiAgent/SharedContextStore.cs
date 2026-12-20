// CodeWalker.AI/MultiAgent/SharedContextStore.cs
using CodeWalker.AI.Bridge;
using CodeWalker.AI.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.AI.MultiAgent
{
    public sealed class AgentMemoryEntry
    {
        public string Id { get; init; } = Guid.NewGuid().ToString("N")[..8];
        public DateTime RecordedUtc { get; init; } = DateTime.UtcNow;
        public string SourceAgentId { get; init; }
        public string Topic { get; init; }
        public string Fact { get; init; }
        public string Evidence { get; init; }
    }

    /// <summary>
    /// Phase 16.5: 7-layer segmented shared context and session memory.
    /// Agents receive ONLY the context slices needed for their specialization,
    /// and secrets/API keys/tokens are strictly scrubbed.
    /// </summary>
    public sealed class SharedContextStore
    {
        private readonly object sync = new object();
        private readonly LinkedList<AgentMemoryEntry> memory = new LinkedList<AgentMemoryEntry>();
        private const int MaxMemoryEntries = 200;

        // 1. GLOBAL CONTEXT
        public Dictionary<string, object> GlobalContext { get; private set; } = new Dictionary<string, object>();

        // 2. PROJECT CONTEXT
        public Dictionary<string, object> ProjectContext { get; private set; } = new Dictionary<string, object>
        {
            ["project"] = "RPFWalker (CodeWalker .NET 10 WPF + Rust rpf_native)",
            ["coreProjects"] = new[] { "CodeWalker.Core", "CodeWalker.CLI", "CodeWalker.ModelConverter", "CodeWalker.RPFExplorer.WpfPrototype", "CodeWalker.AI", "CodeWalker.McpServer" },
            ["supportedFullFormats"] = new[] { "RPF", "YDR", "YDD", "YFT", "YTD", "YBN", "YMAP", "YTYP", "YMT", "YCD", "YPT", "FXC", "AWC" },
            ["partialHeaderOnlyFormats"] = new[] { "YSC (RSC7 header/entry metadata only; no bytecode decompiler in CodeWalker.Core)" }
        };

        // 3. ARCHIVE CONTEXT
        public Dictionary<string, object> ArchiveContext { get; private set; } = new Dictionary<string, object>();

        // 4. ASSET CONTEXT
        public Dictionary<string, object> AssetContext { get; private set; } = new Dictionary<string, object>();

        // 5. VIEWER CONTEXT
        public Dictionary<string, object> ViewerContext { get; private set; } = new Dictionary<string, object>();

        // 6. TASK CONTEXT
        public Dictionary<string, object> TaskContext { get; private set; } = new Dictionary<string, object>();

        public async Task RefreshLiveContextAsync(
            IApplicationBridge bridge,
            RpfWorkspaceService workspace,
            OperationLogService opLog,
            CancellationToken ct = default)
        {
            var status = await bridge.GetStatusAsync(ct).ConfigureAwait(false);
            var activeArchive = await bridge.GetActiveArchiveAsync(ct).ConfigureAwait(false);
            var viewerState = await bridge.GetViewerStateAsync(ct).ConfigureAwait(false);
            var recentOps = opLog.GetRecent(10);

            var effectiveArchive = !string.IsNullOrWhiteSpace(activeArchive?.ArchivePath)
                ? activeArchive.ArchivePath
                : workspace.ActiveArchivePath;

            lock (sync)
            {
                GlobalContext = new Dictionary<string, object>
                {
                    ["application"] = status.ApplicationName,
                    ["version"] = status.Version,
                    ["mode"] = status.Mode,
                    ["guiConnected"] = status.GuiConnected,
                    ["readOnlyMcpMode"] = status.ReadOnlyMcpMode,
                    ["editMode"] = status.EditMode,
                    ["gtaPathConfigured"] = !string.IsNullOrWhiteSpace(status.GtaPath),
                    ["gtaGen9"] = status.GtaGen9,
                    ["recentOperations"] = recentOps.Select(o => new { o.Name, o.Actor, o.Success, o.DurationMs }).ToList()
                };

                ArchiveContext = new Dictionary<string, object>
                {
                    ["hasActiveArchive"] = !string.IsNullOrWhiteSpace(effectiveArchive),
                    ["activeArchivePath"] = effectiveArchive,
                    ["currentFolderPath"] = activeArchive?.CurrentFolderPath,
                    ["openArchives"] = workspace.GetOpenArchivePaths(),
                    ["visibleRowCount"] = activeArchive?.VisibleRowCount ?? 0
                };

                AssetContext = new Dictionary<string, object>
                {
                    ["selectedEntryName"] = activeArchive?.SelectedEntryName,
                    ["selectedEntryPath"] = activeArchive?.SelectedEntryPath,
                    ["selectedEntryType"] = activeArchive?.SelectedEntryType,
                    ["selectedCount"] = activeArchive?.SelectedEntries?.Count ?? 0
                };

                ViewerContext = new Dictionary<string, object>
                {
                    ["isOpen"] = viewerState?.IsOpen ?? false,
                    ["isSceneLoaded"] = viewerState?.IsSceneLoaded ?? false,
                    ["displayName"] = viewerState?.DisplayName,
                    ["sourcePath"] = viewerState?.SourcePath,
                    ["sourceArchivePath"] = viewerState?.SourceArchivePath,
                    ["assetFormat"] = viewerState?.AssetFormat,
                    ["activeLod"] = viewerState?.ActiveLod,
                    ["isVehicleFragment"] = viewerState?.IsVehicleFragment ?? false,
                    ["isFragment"] = viewerState?.IsFragment ?? false
                };
            }
        }

        public void SetActiveTaskContext(string masterTaskId, string request, IReadOnlyList<DelegatedSubtask> subtasks)
        {
            lock (sync)
            {
                TaskContext = new Dictionary<string, object>
                {
                    ["masterTaskId"] = masterTaskId,
                    ["request"] = OperationLogService.ScrubSecrets(request ?? string.Empty),
                    ["subtaskCount"] = subtasks?.Count ?? 0,
                    ["subtasks"] = subtasks?.Select(s => new { s.TaskId, s.AgentId, s.Objective, s.ExecutionWave }).ToList()
                };
            }
        }

        public void RecordMemory(string sourceAgentId, string topic, string fact, string evidence)
        {
            if (string.IsNullOrWhiteSpace(fact)) return;
            var entry = new AgentMemoryEntry
            {
                SourceAgentId = sourceAgentId ?? "system",
                Topic = OperationLogService.ScrubSecrets(topic ?? "general"),
                Fact = OperationLogService.ScrubSecrets(fact),
                Evidence = OperationLogService.ScrubSecrets(evidence ?? string.Empty)
            };

            lock (sync)
            {
                memory.AddFirst(entry);
                while (memory.Count > MaxMemoryEntries)
                    memory.RemoveLast();
            }
        }

        public IReadOnlyList<AgentMemoryEntry> GetMemory(int limit = 25)
        {
            lock (sync)
            {
                return memory.Take(Math.Clamp(limit, 1, MaxMemoryEntries)).ToList();
            }
        }

        /// <summary>
        /// Builds a strictly filtered, secret-free context payload containing ONLY the layers
        /// required by the specified specialist agent.
        /// </summary>
        public string BuildScopedContextForAgent(AgentDefinition agent)
        {
            var layers = new HashSet<string>(
                agent?.RequiredContextLayers ?? new List<string> { "GLOBAL", "ARCHIVE", "TASK" },
                StringComparer.OrdinalIgnoreCase);

            var payload = new Dictionary<string, object>();
            lock (sync)
            {
                if (layers.Contains("GLOBAL")) payload["GLOBAL_CONTEXT"] = GlobalContext;
                if (layers.Contains("PROJECT")) payload["PROJECT_CONTEXT"] = ProjectContext;
                if (layers.Contains("ARCHIVE")) payload["ARCHIVE_CONTEXT"] = ArchiveContext;
                if (layers.Contains("ASSET")) payload["ASSET_CONTEXT"] = AssetContext;
                if (layers.Contains("VIEWER")) payload["VIEWER_CONTEXT"] = ViewerContext;
                if (layers.Contains("TASK")) payload["TASK_CONTEXT"] = TaskContext;
                if (layers.Contains("MEMORY")) payload["AGENT_MEMORY"] = memory.Take(15).ToList();
            }

            var raw = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
            return OperationLogService.ScrubSecrets(raw);
        }

        public string BuildCompactLiveContextJson()
        {
            lock (sync)
            {
                var all = new Dictionary<string, object>
                {
                    ["GLOBAL_CONTEXT"] = GlobalContext,
                    ["ARCHIVE_CONTEXT"] = ArchiveContext,
                    ["ASSET_CONTEXT"] = AssetContext,
                    ["VIEWER_CONTEXT"] = ViewerContext,
                    ["AGENT_MEMORY_RECENT"] = memory.Take(10).ToList()
                };
                return OperationLogService.ScrubSecrets(JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true }));
            }
        }
    }
}
