// CodeWalker.AI/Gemini/GeminiAgentSession.cs
using CodeWalker.AI.Mcp;
using CodeWalker.AI.MultiAgent;
using CodeWalker.AI.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.AI.Gemini
{
    public sealed class ToolExecutionTrace
    {
        public string ToolName { get; init; }
        public string ArgumentsJson { get; init; }
        public bool IsError { get; init; }
        public long DurationMs { get; init; }
        public string ResultPreview { get; init; }
    }

    public sealed class GeminiExecutionReport
    {
        public string ResponseText { get; set; } = string.Empty;
        public bool Completed { get; set; }
        public bool UsedGeminiApi { get; set; }
        public long ElapsedMs { get; set; }
        public int PromptTokens { get; set; }
        public int OutputTokens { get; set; }
        public List<ToolExecutionTrace> ToolTraces { get; } = new List<ToolExecutionTrace>();
        public List<string> Warnings { get; } = new List<string>();
    }

    /// <summary>
    /// Phase 10: Intelligent layer connecting Google Gemini with RPFWalker MCP Tools and live 5-layer context.
    /// Supports dynamic tool discovery, multi-step sequential tool calls, time budgets, and strict permission control.
    /// </summary>
    public sealed class GeminiAgentSession
    {
        private readonly IGeminiClient gemini;
        private readonly McpServerEngine mcp;
        private readonly SharedContextStore sharedContext;
        private readonly List<GeminiMessage> conversation = new List<GeminiMessage>();

        public GeminiAgentSession(IGeminiClient gemini, McpServerEngine mcp, SharedContextStore sharedContext)
        {
            this.gemini = gemini ?? throw new ArgumentNullException(nameof(gemini));
            this.mcp = mcp ?? throw new ArgumentNullException(nameof(mcp));
            this.sharedContext = sharedContext ?? throw new ArgumentNullException(nameof(sharedContext));
        }

        public void ResetConversation() => conversation.Clear();

        public async Task<GeminiExecutionReport> SendAsync(
            string userMessage,
            string actor = "gemini-agent",
            IReadOnlyCollection<string> allowedTools = null,
            string systemInstructionsOverride = null,
            int maxToolTurns = 10,
            int timeoutSeconds = 120,
            bool stateless = false,
            string responseMimeType = null,
            Action<string> progressCallback = null,
            CancellationToken ct = default)
        {
            var sw = Stopwatch.StartNew();
            var report = new GeminiExecutionReport();

            if (string.IsNullOrWhiteSpace(userMessage))
                throw new ArgumentException("User prompt cannot be empty.");

            if (!gemini.IsConfigured)
            {
                report.Completed = false;
                report.UsedGeminiApi = false;
                report.ResponseText = "Gemini API key is not configured. Add GEMINI_API_KEY or configure it in AI Settings to run live Gemini reasoning.";
                report.Warnings.Add("Gemini API key missing.");
                report.ElapsedMs = sw.ElapsedMilliseconds;
                return report;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 15, CodeWalker.AI.Mcp.McpServerEngine.LongRunningToolTimeoutSeconds)));
            var token = timeoutCts.Token;

            var tools = mcp.GetTools(allowedTools);
            var contextJson = sharedContext.BuildCompactLiveContextJson();
            var sysPrompt = (systemInstructionsOverride ?? DefaultSystemPrompt) +
                            "\n\nLIVE RPFWALKER CONTEXT (JSON):\n" + contextJson;

            var messages = stateless ? new List<GeminiMessage>() : new List<GeminiMessage>(conversation);
            messages.Add(new GeminiMessage
            {
                Role = "user",
                Parts = new List<GeminiPart> { new GeminiPart { Text = userMessage } }
            });

            report.UsedGeminiApi = true;
            for (var step = 0; step < Math.Clamp(maxToolTurns, 1, 20); step++)
            {
                token.ThrowIfCancellationRequested();
                progressCallback?.Invoke($"[{actor}] Calling Gemini (turn {step + 1})...");

                var response = await gemini.GenerateAsync(new GeminiGenerationRequest
                {
                    SystemInstruction = sysPrompt,
                    Messages = messages,
                    Tools = tools,
                    Temperature = 0.2f,
                    MaxOutputTokens = 4096,
                    ResponseMimeType = step == 0 && tools.Count == 0 ? responseMimeType : null
                }, token).ConfigureAwait(false);

                report.PromptTokens += response.PromptTokens;
                report.OutputTokens += response.OutputTokens;

                if (response.FunctionCalls.Count == 0)
                {
                    report.ResponseText = response.Text;
                    report.Completed = true;
                    messages.Add(new GeminiMessage
                    {
                        Role = "model",
                        Parts = new List<GeminiPart> { new GeminiPart { Text = response.Text } }
                    });
                    if (!stateless)
                    {
                        conversation.Clear();
                        conversation.AddRange(messages.TakeLast(24));
                    }
                    report.ElapsedMs = sw.ElapsedMilliseconds;
                    return report;
                }

                // Append model function calls turn
                var modelParts = new List<GeminiPart>();
                if (!string.IsNullOrWhiteSpace(response.Text))
                    modelParts.Add(new GeminiPart { Text = response.Text });
                foreach (var fc in response.FunctionCalls)
                    modelParts.Add(new GeminiPart { FunctionCall = fc });
                messages.Add(new GeminiMessage { Role = "model", Parts = modelParts });

                // Execute requested MCP tools under strict allowlist & security policy
                var toolResponseParts = new List<GeminiPart>();
                foreach (var fc in response.FunctionCalls)
                {
                    token.ThrowIfCancellationRequested();
                    progressCallback?.Invoke($"[{actor}] Tool: {fc.Name}");
                    var toolSw = Stopwatch.StartNew();
                    var callResult = await mcp.ExecuteToolAsync(fc.Name, fc.Args, actor, allowedTools, token).ConfigureAwait(false);
                    toolSw.Stop();

                    var resultText = callResult.Content.FirstOrDefault()?.TryGetValue("text", out var tObj) == true
                        ? tObj?.ToString() ?? "{}"
                        : "{}";
                    var truncated = resultText.Length > 14000 ? resultText[..14000] + "\n... [truncated]" : resultText;

                    report.ToolTraces.Add(new ToolExecutionTrace
                    {
                        ToolName = fc.Name,
                        ArgumentsJson = OperationLogService.ScrubSecrets(fc.Args.GetRawText()),
                        IsError = callResult.IsError,
                        DurationMs = toolSw.ElapsedMilliseconds,
                        ResultPreview = truncated.Length > 400 ? truncated[..400] + "..." : truncated
                    });

                    toolResponseParts.Add(new GeminiPart
                    {
                        FunctionResponse = new GeminiFunctionResponse
                        {
                            Name = fc.Name,
                            Response = new
                            {
                                isError = callResult.IsError,
                                output = truncated
                            }
                        }
                    });
                }

                messages.Add(new GeminiMessage { Role = "user", Parts = toolResponseParts });
            }

            report.Warnings.Add($"Reached max tool call turns ({maxToolTurns}) before final response.");
            report.ResponseText = "Tool execution budget reached; partial findings recorded in tool trace.";
            report.Completed = false;
            report.ElapsedMs = sw.ElapsedMilliseconds;
            return report;
        }

        private const string DefaultSystemPrompt =
            "You are the RPFWalker AI Assistant integrated with a real GTA V RPF Explorer, CodeWalker.Core asset engine, and live 3D Model Viewer via MCP.\n" +
            "Rules:\n" +
            "- Always ground claims in real MCP tool outputs. Never fabricate file names, texture dimensions, shader names, or archive errors.\n" +
            "- Respect READ-ONLY defaults. Never bypass confirmation gates: to modify or repair an archive, create a plan first, show affected files, require backup + explicit user confirmation.\n" +
            "- If no model is open in Model Viewer when asked to analyze the open model, report that clearly and offer to search/open a model.\n" +
            "- For YSC scripts, state honestly that CodeWalker.Core provides container/RSC7 header inspection only (no bytecode decompilation).\n" +
            "- Respond in the same language as the user's request.";
    }
}
