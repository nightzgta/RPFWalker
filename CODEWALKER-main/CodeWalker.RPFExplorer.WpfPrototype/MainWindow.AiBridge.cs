// CodeWalker.RPFExplorer.WpfPrototype/MainWindow.AiBridge.cs
using CodeWalker.AI;
using CodeWalker.AI.Bridge;
using CodeWalker.AI.Mcp;
using CodeWalker.AI.Security;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class MainWindow
    {
        private WpfApplicationBridge aiBridge;
        private RpfWalkerAiRuntime aiRuntime;
        private NamedPipeApplicationBridgeServer mcpPipeServer;
        private LocalHttpMcpServer mcpHttpServer;
        private bool aiPanelVisible;

        internal RpfWalkerAiRuntime AiRuntime => aiRuntime;
        internal NamedPipeApplicationBridgeServer McpPipeServer => mcpPipeServer;
        internal LocalHttpMcpServer McpHttpServer => mcpHttpServer;

        private void InitializeAiIntegration()
        {
            try
            {
                // Always reopen in read-only mode, even after an editing session.
                var policy = new McpSecurityPolicy();
                policy.SetAllowedRoots(settings.McpAllowedRoots ?? new List<string>());

                aiBridge = new WpfApplicationBridge(this);
                aiRuntime = new RpfWalkerAiRuntime(
                    bridge: aiBridge,
                    security: policy,
                    geminiClient: null,
                    gtaPath: settings.GtaPath,
                    gtaGen9: settings.GtaGen9);
                RegisterMcpWindows();
                new McpWorkshop(aiRuntime.Mcp, aiRuntime.Workspace, backend).Register();
                new PhotoCraftTools(aiRuntime.Mcp, aiRuntime.Workspace).Register();
                aiRuntime.ModelWorkshop.CustomBlenderPath = settings.BlenderPath;
                aiRuntime.Mcp.ToolActivityChanged += ReportAiActivityFromBridge;

                mcpPipeServer = new NamedPipeApplicationBridgeServer(aiRuntime.Mcp);
                if (!mcpPipeServer.Start())
                    AppLog.Write("[AI/MCP] Bridge pipe NOT started: " + mcpPipeServer.LastError);

                mcpHttpServer = new LocalHttpMcpServer(aiRuntime.Mcp);
                if (settings.McpHttpEnabled && !mcpHttpServer.Start())
                    AppLog.Write("[AI/MCP] HTTP MCP endpoint failed to start.");

                AiPanel?.AttachRuntime(aiRuntime, mcpPipeServer, mcpHttpServer);
                AppLog.Write($"[AI/MCP] Runtime ready: tools={aiRuntime.Mcp.GetTools().Count}, agents={aiRuntime.AgentRegistry.GetAllAgents().Count}, http={mcpHttpServer.EndpointUrl}, pipe={mcpPipeServer.PipeName}");
            }
            catch (Exception ex)
            {
                AppLog.Write("[AI/MCP] Initialization error: " + ex);
            }
        }

        /// <summary>
        /// Pushes the GUI's current GTA folder / generation into the AI runtime (keys + RpfManager.IsGen9).
        /// The runtime is built in the constructor, before auto-detection or the settings dialog may change
        /// the folder, and used to keep the stale (often empty) context until restart. Runs off the UI thread:
        /// loading keys reads and searches the whole GTA executable.
        /// </summary>
        internal void SyncAiGtaContext()
        {
            var runtime = aiRuntime;
            if (runtime == null) return;
            var path = settings.GtaPath;
            var gen9 = settings.GtaGen9;
            _ = Task.Run(() =>
            {
                try { runtime.Workspace.ConfigureGtaContext(path, gen9); }
                catch (Exception ex) { AppLog.Write("[AI/MCP] GTA context update failed: " + ex.Message); }
            });
        }

        internal LocalHttpMcpServer SetHttpEnabled(bool enabled)
        {
            if (enabled)
            {
                mcpHttpServer ??= new LocalHttpMcpServer(aiRuntime.Mcp);
                if (!mcpHttpServer.Start()) throw new IOException("Не удалось открыть локальный порт MCP.");
            }
            else
            {
                mcpHttpServer?.Dispose();
                mcpHttpServer = null;
            }
            settings.McpHttpEnabled = enabled;
            settings.Save();
            return mcpHttpServer;
        }

        private void DisposeAiIntegration()
        {
            try { mcpHttpServer?.Dispose(); } catch { }
            try { mcpPipeServer?.Dispose(); } catch { }
            try { aiRuntime?.Dispose(); } catch { }
            try { aiBridge?.Dispose(); } catch { }
            mcpHttpServer = null;
            mcpPipeServer = null;
            aiRuntime = null;
            aiBridge = null;
        }

        private void ToggleAiPanel_Click(object sender, RoutedEventArgs e)
        {
            SetAiPanelVisible(!aiPanelVisible);
        }

        internal void SetAiPanelVisible(bool visible)
        {
            aiPanelVisible = visible;
            if (AiToggleButton != null) AiToggleButton.IsChecked = visible;
            if (AiPanel != null) AiPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (AiPanelSplitter != null) AiPanelSplitter.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (AiPanelSplitterColumn != null) AiPanelSplitterColumn.Width = visible ? new GridLength(3) : new GridLength(0);
            if (AiPanelColumn != null)
            {
                AiPanelColumn.MinWidth = visible ? 340 : 0;
                AiPanelColumn.MaxWidth = visible ? 680 : 0;
                AiPanelColumn.Width = visible ? new GridLength(430) : new GridLength(0);
            }

            if (visible)
            {
                AiPanel?.RefreshLivePanelsAsync();
            }
        }

        private void ReportAiActivityFromBridge(McpActivityEvent ev)
        {
            if (ev == null) return;
            Dispatcher.BeginInvoke(() =>
            {
                var running = string.Equals(ev.Phase, "started", StringComparison.OrdinalIgnoreCase);
                var detailPart = string.IsNullOrWhiteSpace(ev.Detail) ? string.Empty : $" ({ev.Detail})";
                var label = running
                    ? $"AI: выполняется {ev.ToolName}{detailPart}…"
                    : ev.Success
                        ? $"AI: {ev.ToolName}{detailPart} ✓ ({ev.DurationMs}ms)"
                        : $"AI: {ev.ToolName} ✕ {ev.Detail}";

                if (AiActivityBanner != null)
                {
                    AiActivityBanner.Visibility = Visibility.Visible;
                }
                if (AiActivityProgress != null)
                {
                    AiActivityProgress.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
                }
                if (AiActivityText != null)
                {
                    AiActivityText.Text = label;
                }

                AiPanel?.ShowLiveActivity(ev, label, running);
            });
        }

        internal AppStatusSnapshot GetBridgeStatusSnapshot()
        {
            return new AppStatusSnapshot
            {
                ApplicationName = "RPF Walker",
                Mode = "LiveGui",
                GuiConnected = true,
                ProcessId = Environment.ProcessId,
                Version = "1.0.3",
                EditMode = editMode,
                ReadOnlyMcpMode = aiRuntime?.Security.ReadOnlyMode ?? true,
                OperationRunning = operationRunning,
                GtaPath = gtaRootPath ?? settings.GtaPath,
                GtaGen9 = settings.GtaGen9,
                NativeRustEngineAvailable = RpfNativeBridge.IsAvailable,
                ActiveArchivePath = currentArchivePath,
                ActiveFolderPath = currentNode?.Path,
                OpenArchiveCount = rootArchivePaths.Values.Count(v => !string.IsNullOrEmpty(v)),
                OpenViewerCount = ModelViewerRegistry.GetAll().Count,
                StatusBarText = StatusText?.Text ?? string.Empty
            };
        }

        internal IReadOnlyList<OpenDocumentInfo> GetBridgeOpenDocumentsSnapshot()
        {
            var docs = new List<OpenDocumentInfo>();
            foreach (var treeRoot in treeRoots)
            {
                var node = treeRoot.Node;
                if (node == null) continue;
                var archivePath = rootArchivePaths.TryGetValue(node, out var ap) && !string.IsNullOrEmpty(ap)
                    ? ap
                    : node.SourcePath;
                docs.Add(new OpenDocumentInfo
                {
                    Kind = !string.IsNullOrEmpty(ap) ? "Archive" : "Folder",
                    Title = treeRoot.DisplayName,
                    Path = archivePath,
                    IsActive = ReferenceEquals(node, rootNode)
                });
            }

            var activeViewer = ModelViewerRegistry.GetActive();
            foreach (var mv in ModelViewerRegistry.GetAll())
            {
                docs.Add(new OpenDocumentInfo
                {
                    Kind = "ModelViewer",
                    Title = mv.AiDisplayName,
                    Path = mv.AiSourcePath,
                    SourceArchivePath = mv.AiSourceArchivePath,
                    IsActive = ReferenceEquals(mv, activeViewer)
                });
            }

            return docs;
        }

        internal ActiveArchiveSnapshot GetBridgeActiveArchiveSnapshot()
        {
            var selectedRows = FileList?.SelectedItems?.OfType<FileRow>().ToList() ?? new List<FileRow>();
            var first = selectedRows.FirstOrDefault();
            return new ActiveArchiveSnapshot
            {
                HasActiveArchive = !string.IsNullOrWhiteSpace(currentArchivePath),
                ArchivePath = currentArchivePath,
                CurrentFolderPath = currentNode?.Path,
                SelectedEntryName = first?.Name,
                SelectedEntryPath = first?.Path,
                SelectedEntryType = first?.Type,
                SelectedEntries = selectedRows.Select(r => r.Path).Where(p => !string.IsNullOrWhiteSpace(p)).Take(100).ToList(),
                OpenRootPaths = rootArchivePaths
                    .Select(kv => !string.IsNullOrEmpty(kv.Value) ? kv.Value : kv.Key?.SourcePath)
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                VisibleRowCount = currentRows?.Count ?? 0
            };
        }

        internal ApplicationSettingsSnapshot GetBridgeSettingsSnapshot()
        {
            return new ApplicationSettingsSnapshot
            {
                GtaPath = settings.GtaPath,
                GtaGen9 = settings.GtaGen9,
                Theme = settings.Theme,
                StartInEditMode = settings.StartInEditMode,
                UseRustEngine = settings.UseRustEngine,
                UseRustRpfWrite = settings.UseRustRpfWrite,
                RustPerformanceProfile = settings.RustPerformanceProfile,
                ConfirmDelete = settings.ConfirmDelete,
                ConfirmNestedRpfMutation = settings.ConfirmNestedRpfMutation,
                CacheLimitMb = settings.CacheLimitMb,
                ModsPath = settings.ModsPath,
                Favorites = new List<string>(settings.Favorites ?? new List<string>()),
                Recent = new List<string>(settings.Recent ?? new List<string>())
            };
        }

        private int bridgeOperationDepth;
        private Exception lastBridgeOperationError;
        private readonly SemaphoreSlim bridgeViewerLoadGate = new SemaphoreSlim(1, 1);

        internal async Task<bool> OpenArchiveFromBridgeAsync(string archivePath)
        {
            if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath)) return false;
            bridgeOperationDepth++;
            lastBridgeOperationError = null;
            try
            {
                await OpenArchiveAsync(archivePath);
            }
            finally
            {
                bridgeOperationDepth--;
            }
            var error = lastBridgeOperationError;
            lastBridgeOperationError = null;
            if (error != null) throw error;
            return string.Equals(currentArchivePath, archivePath, StringComparison.OrdinalIgnoreCase);
        }

        internal bool CloseArchiveFromBridge(string archivePath)
        {
            if (string.IsNullOrWhiteSpace(archivePath)) return false;
            var match = rootArchivePaths.FirstOrDefault(kv =>
                !string.IsNullOrEmpty(kv.Value) &&
                string.Equals(kv.Value, archivePath, StringComparison.OrdinalIgnoreCase));
            if (match.Key == null || ReferenceEquals(match.Key, gtaRootNode)) return false;
            CloseSpecificRoot(match.Key);
            return true;
        }

        internal async Task<bool> RefreshArchiveFromBridgeAsync(string archivePath)
        {
            if (string.IsNullOrWhiteSpace(archivePath)) return false;
            await backend.InvalidateBrowseCacheAsync(archivePath);
            if (string.Equals(currentArchivePath, archivePath, StringComparison.OrdinalIgnoreCase) ||
                rootArchivePaths.Values.Contains(archivePath, StringComparer.OrdinalIgnoreCase))
            {
                await RefreshAfterPhysicalArchiveMutationAsync(archivePath);
                return true;
            }
            return false;
        }

        internal async Task<ViewerStateSnapshot> LoadAssetInViewerFromBridgeAsync(
            string archivePath,
            string entryPath,
            string localFilePath,
            CancellationToken ct)
        {
            // Concurrent loads (now that bridge UI tasks are no longer serialized) each took "the first viewer
            // that was not there before" and could return each other's window/state.
            await bridgeViewerLoadGate.WaitAsync(ct);
            try
            {
                return await LoadAssetInViewerFromBridgeCoreAsync(archivePath, entryPath, localFilePath, ct);
            }
            finally
            {
                bridgeViewerLoadGate.Release();
            }
        }

        private async Task<ViewerStateSnapshot> LoadAssetInViewerFromBridgeCoreAsync(
            string archivePath,
            string entryPath,
            string localFilePath,
            CancellationToken ct)
        {
            ModelViewerWindow targetViewer = null;

            if (!string.IsNullOrWhiteSpace(localFilePath) && File.Exists(localFilePath))
            {
                var name = Path.GetFileName(localFilePath);
                if (!IsModelExtension(name))
                    throw new NotSupportedException($"File '{name}' is not a supported 3D model (.ydr, .ydd, .yft).");

                targetViewer = new ModelViewerWindow(localFilePath, name, localFilePath) { Owner = this };
                targetViewer.Show();
            }
            else if (!string.IsNullOrWhiteSpace(archivePath) && !string.IsNullOrWhiteSpace(entryPath))
            {
                var fileName = Path.GetFileName(entryPath.Replace('/', '\\'));
                if (!IsModelExtension(fileName))
                    throw new NotSupportedException($"Archive entry '{fileName}' is not a supported 3D model (.ydr, .ydd, .yft).");

                var beforeSet = new HashSet<ModelViewerWindow>(ModelViewerRegistry.GetAll());
                await PreviewArchiveEntryAsync(archivePath, entryPath, fileName, resolveYddCompanion: true);
                targetViewer = ModelViewerRegistry.GetAll().FirstOrDefault(w => !beforeSet.Contains(w))
                    ?? ModelViewerRegistry.GetActive();
            }
            else
            {
                throw new ArgumentException("Either localFilePath or archivePath + entryPath must be provided.");
            }

            if (targetViewer != null)
            {
                try { await targetViewer.WaitForAiSceneReadyAsync(ct); }
                catch { }
                return targetViewer.GetAiStateSnapshot();
            }

            return new ViewerStateSnapshot
            {
                IsOpen = false,
                IsSceneLoaded = false,
                StatusText = "Model Viewer failed to launch."
            };
        }
    }
}
