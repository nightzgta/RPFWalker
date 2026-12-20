// CodeWalker.AI/RpfWalkerAiRuntime.cs
using CodeWalker.AI.Bridge;
using CodeWalker.AI.Gemini;
using CodeWalker.AI.Mcp;
using CodeWalker.AI.MultiAgent;
using CodeWalker.AI.Security;
using CodeWalker.AI.Services;
using System;
using System.Threading.Tasks;

namespace CodeWalker.AI
{
    /// <summary>
    /// Unified composition root for RPFWalker AI, MCP Server, Gemini Agent, and Multi-Agent Orchestrator.
    /// Both transports use this single instance in the WPF window.
    /// </summary>
    public sealed class RpfWalkerAiRuntime : IDisposable
    {
        public McpSecurityPolicy Security { get; }
        public PendingConfirmationManager Confirmations { get; }
        public OperationLogService OperationLog { get; }
        public ArchiveWriteCoordinator WriteCoordinator { get; }
        public RpfWorkspaceService Workspace { get; }
        public GtaAssetIntelligenceService AssetIntelligence { get; }
        public ArchiveDiagnosticsService Diagnostics { get; }
        public ModelWorkshopService ModelWorkshop { get; }
        public ModsWorkspaceService ModsWorkspace { get; }
        public IApplicationBridge Bridge { get; }
        public McpServerEngine Mcp { get; }
        public SharedContextStore SharedContext { get; }
        public AgentRegistry AgentRegistry { get; }
        public IGeminiClient GeminiClient { get; }
        public GeminiAgentSession SingleAgentSession { get; }
        public SpecialistAgentRunner SpecialistRunner { get; }
        public MasterOrchestrator MasterOrchestrator { get; }

        public RpfWalkerAiRuntime(
            IApplicationBridge bridge,
            McpSecurityPolicy security = null,
            IGeminiClient geminiClient = null,
            string gtaPath = null,
            bool gtaGen9 = false,
            string auditLogPath = null)
        {
            Bridge = bridge ?? throw new ArgumentNullException(nameof(bridge),
                "RPFWalker AI/MCP requires an active GUI Application Bridge (headless=false).");

            Security = security ?? new McpSecurityPolicy { ReadOnlyMode = true };
            Confirmations = new PendingConfirmationManager();
            OperationLog = new OperationLogService(500, auditLogPath);
            WriteCoordinator = new ArchiveWriteCoordinator();
            Workspace = new RpfWorkspaceService(Security, Confirmations, OperationLog, WriteCoordinator);

            // Key loading reads and SHA-1-searches the whole GTA executable (tens of MB, seconds). The runtime is
            // built in the GUI's MainWindow constructor, so do it in the background; every archive operation calls
            // RpfKeyInitializer.EnsureLoaded itself (under its lock) and simply waits for/joins this load.
            Workspace.SetGtaContext(gtaPath, gtaGen9);
            _ = Task.Run(() =>
            {
                try { RpfKeyInitializer.EnsureLoaded(string.IsNullOrWhiteSpace(gtaPath) ? null : gtaPath, gtaGen9, out _, out _); }
                catch { }
            });

            AssetIntelligence = new GtaAssetIntelligenceService(Workspace, Security);
            Diagnostics = new ArchiveDiagnosticsService(Workspace, Security, Confirmations);
            ModelWorkshop = new ModelWorkshopService(Workspace, AssetIntelligence, Security);
            ModsWorkspace = new ModsWorkspaceService(Workspace, Security);

            Mcp = new McpServerEngine(Security, OperationLog, () => Bridge.IsGuiConnected, ct => Bridge.EnsureGuiConnectedAsync(ct));
            SharedContext = new SharedContextStore();
            AgentRegistry = new AgentRegistry();
            AgentRegistry.RegisterDefaultRpfWalkerAgents();

            if (geminiClient != null)
            {
                GeminiClient = geminiClient;
            }
            else
            {
                // Only use a key explicitly supplied for this application.
                GeminiClient = new GeminiHttpClient(new GeminiClientOptions
                {
                    ApiKey = Environment.GetEnvironmentVariable("RPFWALKER_GEMINI_API_KEY"),
                    Model = Environment.GetEnvironmentVariable("RPFWALKER_GEMINI_MODEL") ?? "gemini-2.5-flash"
                });
            }

            SingleAgentSession = new GeminiAgentSession(GeminiClient, Mcp, SharedContext);
            SpecialistRunner = new SpecialistAgentRunner(AgentRegistry, Mcp, SharedContext, GeminiClient, OperationLog);
            MasterOrchestrator = new MasterOrchestrator(AgentRegistry, SpecialistRunner, SharedContext, Bridge, Workspace, GeminiClient, OperationLog);

            RpfWalkerToolCatalog.RegisterAll(
                Mcp,
                Bridge,
                Workspace,
                AssetIntelligence,
                Diagnostics,
                ModelWorkshop,
                ModsWorkspace,
                Confirmations,
                OperationLog,
                () => AgentRegistry,
                () => MasterOrchestrator);

            McpResourcesAndPrompts.RegisterAll(
                Mcp,
                Bridge,
                Workspace,
                AssetIntelligence,
                Confirmations,
                OperationLog,
                () => AgentRegistry.GetAllAgents().Count);
        }

        public void Dispose()
        {
            (GeminiClient as IDisposable)?.Dispose();
        }
    }
}
