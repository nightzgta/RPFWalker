// CodeWalker.AI/MultiAgent/MultiAgentModels.cs
using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace CodeWalker.AI.MultiAgent
{
    public enum AgentExecutionStatus
    {
        Idle,
        Running,
        Completed,
        Failed,
        TimedOut,
        Cancelled
    }

    /// <summary>
    /// Standardized structured result format required for all inter-agent communication (Phase 16.3).
    /// </summary>
    public sealed class AgentTaskResult
    {
        [JsonPropertyName("agent_id")]
        public string AgentId { get; set; } = string.Empty;

        [JsonPropertyName("task_id")]
        public string TaskId { get; set; } = string.Empty;

        [JsonPropertyName("status")]
        public string Status { get; set; } = "completed"; // completed, partial, failed, cancelled, blocked

        [JsonPropertyName("summary")]
        public string Summary { get; set; } = string.Empty;

        [JsonPropertyName("findings")]
        public List<string> Findings { get; set; } = new List<string>();

        [JsonPropertyName("evidence")]
        public List<string> Evidence { get; set; } = new List<string>();

        [JsonPropertyName("warnings")]
        public List<string> Warnings { get; set; } = new List<string>();

        [JsonPropertyName("recommended_next_steps")]
        public List<string> RecommendedNextSteps { get; set; } = new List<string>();

        [JsonIgnore]
        public long DurationMs { get; set; }

        [JsonIgnore]
        public List<string> ToolsInvoked { get; set; } = new List<string>();
    }

    public sealed class AgentDefinition
    {
        public string AgentId { get; init; }
        public string Name { get; init; }
        public string Specialization { get; init; }
        public string SystemInstructions { get; init; }
        public List<string> AllowedTools { get; init; } = new List<string>();
        public List<string> AllowedResources { get; init; } = new List<string>();
        public List<string> RequiredContextLayers { get; init; } = new List<string>();
        public int TimeoutSeconds { get; init; } = 60;
        public int MaxToolCalls { get; init; } = 8;
        public int TokenBudget { get; init; } = 16000;
        public int MaxConcurrentTasks { get; init; } = 2;
        public bool AllowWriteTools { get; init; }
        /// <summary>
        /// Strictly false for all subagents: only the Master Orchestrator may delegate subtasks.
        /// </summary>
        public bool CanDelegate { get; init; }
        public List<string> CapabilityTags { get; init; } = new List<string>();
    }

    public sealed class AgentTaskHistoryEntry
    {
        public string TaskId { get; init; }
        public string Goal { get; init; }
        public string Status { get; init; }
        public DateTime StartedUtc { get; init; }
        public DateTime CompletedUtc { get; init; }
        public long DurationMs { get; init; }
        public string Summary { get; init; }
    }

    public sealed class AgentStatusSnapshot
    {
        public string AgentId { get; set; }
        public string Name { get; set; }
        public string Specialization { get; set; }
        public string Status { get; set; }
        public bool Available { get; set; }
        public int ActiveTasks { get; set; }
        public int MaxConcurrentTasks { get; set; }
        public int CompletedTasks { get; set; }
        public int FailedTasks { get; set; }
        public int AllowedToolCount { get; set; }
        public List<string> AllowedTools { get; set; } = new List<string>();
        public bool AllowWriteTools { get; set; }
        public bool CanDelegate { get; set; }
        public int TimeoutSeconds { get; set; }
        public int TokenBudget { get; set; }
        public List<AgentTaskHistoryEntry> RecentHistory { get; set; } = new List<AgentTaskHistoryEntry>();
    }

    public sealed class PlannedAgentExtensionSlot
    {
        public string SlotId { get; init; }
        public string Name { get; init; }
        public string Domain { get; init; }
        public bool Implemented { get; init; } = false;
        public string RegistrationHint { get; init; }
    }

    public sealed class DelegatedSubtask
    {
        public string TaskId { get; init; } = "task-" + Guid.NewGuid().ToString("N")[..8];
        public string AgentId { get; init; }
        public string Objective { get; init; }
        public string ArchivePath { get; init; }
        public string EntryPath { get; init; }
        public bool RequiresWriteLock { get; init; }
        public int ExecutionWave { get; init; } // 0 = parallel read wave, 1 = sequential/write, 2 = QA verification
    }

    public sealed class OrchestratorRunReport
    {
        public string MasterTaskId { get; init; } = "master-" + Guid.NewGuid().ToString("N")[..8];
        public string UserRequest { get; init; }
        public string Mode { get; set; } // GeminiOrchestrated or LocalMcpOrchestrated
        public string Status { get; set; } = "completed";
        public long ElapsedMs { get; set; }
        public List<DelegatedSubtask> PlannedSubtasks { get; } = new List<DelegatedSubtask>();
        public List<AgentTaskResult> SubagentResults { get; } = new List<AgentTaskResult>();
        public List<string> ContradictionsDetected { get; } = new List<string>();
        public AgentTaskResult QaVerification { get; set; }
        public string FinalAnswer { get; set; } = string.Empty;
    }
}
