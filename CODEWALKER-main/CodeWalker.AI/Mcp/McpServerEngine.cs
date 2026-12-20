// CodeWalker.AI/Mcp/McpServerEngine.cs
using CodeWalker.AI.Bridge;
using CodeWalker.AI.Security;
using CodeWalker.AI.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.AI.Mcp
{
    /// <summary>
    /// Full JSON-RPC 2.0 Model Context Protocol (MCP) server engine.
    /// Supports STDIO transport, in-process calls from Gemini & Multi-Agent specialists,
    /// strict permission enforcement, argument validation, cancellation, and structured logging.
    /// </summary>
    public sealed class McpServerEngine
    {
        public const string ProtocolVersion = "2024-11-05";
        public const string ServerName = "rpfwalker-mcp";
        public const string ServerVersion = "1.0.3";

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = false
        };

        private static readonly JsonElement EmptyArguments = JsonDocument.Parse("{}").RootElement.Clone();

        private static readonly JsonSerializerOptions PrettyJsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true
        };

        private readonly ConcurrentDictionary<string, McpToolDefinition> tools = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, McpResourceDefinition> resources = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, McpPromptDefinition> prompts = new(StringComparer.OrdinalIgnoreCase);
        private readonly McpSecurityPolicy security;
        private readonly OperationLogService opLog;
        private readonly Func<bool> liveGuiCheck;
        private readonly Func<CancellationToken, Task<bool>> liveGuiProbe;
        private readonly ConcurrentDictionary<string, CancellationTokenSource> inFlightRequests = new(StringComparer.Ordinal);
        private bool initialized;
        private string logLevel = "info";

        public McpSecurityPolicy Security => security;
        public OperationLogService OperationLog => opLog;
        public bool IsInitialized => initialized;
        public event Action<McpActivityEvent> ToolActivityChanged;

        public McpServerEngine(
            McpSecurityPolicy security,
            OperationLogService opLog,
            Func<bool> liveGuiCheck = null,
            Func<CancellationToken, Task<bool>> liveGuiProbe = null)
        {
            this.security = security ?? throw new ArgumentNullException(nameof(security));
            this.opLog = opLog ?? throw new ArgumentNullException(nameof(opLog));
            this.liveGuiCheck = liveGuiCheck;
            this.liveGuiProbe = liveGuiProbe;
        }

        /// <summary>
        /// The cached "connected" flag goes false after any transient pipe hiccup (GUI busy, restart, a lost
        /// fire-and-forget activity report). Re-probe instead of rejecting every following tool call with
        /// "GUI is not connected" while the GUI is alive.
        /// </summary>
        private async Task<bool> IsGuiAliveAsync(CancellationToken ct)
        {
            if (liveGuiCheck == null && liveGuiProbe == null) return true;
            if (liveGuiCheck != null && liveGuiCheck()) return true;
            if (liveGuiProbe == null) return false;
            try
            {
                return await liveGuiProbe(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return false;
            }
        }

        public void RegisterTool(McpToolDefinition tool)
        {
            if (tool == null || string.IsNullOrWhiteSpace(tool.Name))
                throw new ArgumentException("Tool name is required.");
            tools[tool.Name] = tool;
        }

        public void RegisterResource(McpResourceDefinition resource)
        {
            if (resource == null || string.IsNullOrWhiteSpace(resource.Uri))
                throw new ArgumentException("Resource URI is required.");
            resources[resource.Uri] = resource;
        }

        public void RegisterPrompt(McpPromptDefinition prompt)
        {
            if (prompt == null || string.IsNullOrWhiteSpace(prompt.Name))
                throw new ArgumentException("Prompt name is required.");
            prompts[prompt.Name] = prompt;
        }

        public IReadOnlyList<McpToolDefinition> GetTools(IReadOnlyCollection<string> allowlist = null)
        {
            IEnumerable<McpToolDefinition> seq = tools.Values;
            if (allowlist != null)
            {
                var set = new HashSet<string>(allowlist, StringComparer.OrdinalIgnoreCase);
                seq = seq.Where(t => set.Contains(t.Name));
            }
            return seq.OrderBy(t => t.Category, StringComparer.OrdinalIgnoreCase)
                .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public IReadOnlyList<McpResourceDefinition> GetResources() =>
            resources.Values.OrderBy(r => r.Uri, StringComparer.OrdinalIgnoreCase).ToList();

        public IReadOnlyList<McpPromptDefinition> GetPrompts() =>
            prompts.Values.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();

        public bool TryGetTool(string name, out McpToolDefinition definition) =>
            tools.TryGetValue(name ?? string.Empty, out definition);

        /// <summary>
        /// Direct programmatic tool invocation used by Gemini Agent and Multi-Agent subagents.
        /// Enforces the exact same security policy, allowlist, validation, timeout, and audit logging as JSON-RPC.
        /// </summary>
        public async Task<McpToolCallResult> ExecuteToolAsync(
            string toolName,
            JsonElement arguments,
            string actor = "mcp",
            IReadOnlyCollection<string> allowedTools = null,
            CancellationToken ct = default)
        {
            var sw = Stopwatch.StartNew();
            if (allowedTools != null && !allowedTools.Contains(toolName, StringComparer.OrdinalIgnoreCase))
            {
                var deniedMsg = $"Actor '{actor}' is not permitted to invoke tool '{toolName}'.";
                opLog.Record("mcp", toolName, actor, false, sw.ElapsedMilliseconds, "Tool denied by agent allowlist", deniedMsg);
                return BuildToolError(deniedMsg);
            }

            if (!tools.TryGetValue(toolName ?? string.Empty, out var tool))
            {
                var msg = $"Unknown MCP tool: '{toolName}'.";
                opLog.Record("mcp", toolName ?? "<null>", actor, false, sw.ElapsedMilliseconds, "Unknown tool", msg);
                return BuildToolError(msg);
            }

            try
            {
                if (!await IsGuiAliveAsync(ct).ConfigureAwait(false))
                {
                    throw new InvalidOperationException(
                        "RPF Walker GUI is not connected. MCP requires an active RPF Walker.exe GUI session (headless=false).");
                }
                security.EnsureAccessAllowed(tool.AccessLevel, tool.Name);
                ValidateRequiredArguments(tool, arguments);

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(GetEffectiveTimeoutSeconds(tool)));

                var detail = ExtractActivityDetail(arguments);
                NotifyActivity(new McpActivityEvent
                {
                    ToolName = tool.Name,
                    Phase = "started",
                    Detail = detail,
                    Success = true,
                    Source = actor
                });

                var data = await tool.Handler(arguments, timeoutCts.Token).ConfigureAwait(false);
                sw.Stop();

                var jsonText = JsonSerializer.Serialize(data, PrettyJsonOptions);
                opLog.Record("mcp", tool.Name, actor, true, sw.ElapsedMilliseconds, $"OK ({jsonText.Length} chars)");
                NotifyActivity(new McpActivityEvent
                {
                    ToolName = tool.Name,
                    Phase = "completed",
                    Detail = detail,
                    Success = true,
                    DurationMs = sw.ElapsedMilliseconds,
                    Source = actor
                });

                return new McpToolCallResult
                {
                    IsError = false,
                    // MCP structuredContent is an object. Preserve lists and scalars in the text content.
                    StructuredContent = jsonText.StartsWith("{", StringComparison.Ordinal) ? data : null,
                    Content = new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object>
                        {
                            ["type"] = "text",
                            ["text"] = jsonText
                        }
                    }
                };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                sw.Stop();
                opLog.Record("mcp", tool.Name, actor, false, sw.ElapsedMilliseconds, "Cancelled by caller", "Operation cancelled");
                // Without a terminal event the GUI activity banner stayed on "running ..." forever.
                NotifyActivity(new McpActivityEvent { ToolName = tool.Name, Phase = "error", Detail = "cancelled", Success = false, DurationMs = sw.ElapsedMilliseconds, Source = actor });
                throw;
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                var msg = $"Tool '{tool.Name}' timed out after {GetEffectiveTimeoutSeconds(tool)}s.";
                opLog.Record("mcp", tool.Name, actor, false, sw.ElapsedMilliseconds, "Timed out", msg);
                NotifyActivity(new McpActivityEvent { ToolName = tool.Name, Phase = "error", Detail = msg, Success = false, DurationMs = sw.ElapsedMilliseconds, Source = actor });
                return BuildToolError(msg);
            }
            catch (Exception ex)
            {
                sw.Stop();
                opLog.Record("mcp", tool.Name, actor, false, sw.ElapsedMilliseconds, "Execution failed", ex.Message);
                NotifyActivity(new McpActivityEvent
                {
                    ToolName = tool.Name,
                    Phase = "error",
                    Detail = ex.Message,
                    Success = false,
                    DurationMs = sw.ElapsedMilliseconds,
                    Source = actor
                });
                return BuildToolError(ex.Message);
            }
        }

        /// <summary>
        /// Tools that stream whole archives (2+ GB x64e.rpf: backup copy + SHA-256, ArchiveFix, re-validation,
        /// mods\ copies) or drive Blender cannot finish inside the 60 s interactive default; hitting that
        /// timeout used to cancel archive_apply_plan half-way and roll a successful edit back.
        /// </summary>
        public const int LongRunningToolTimeoutSeconds = 30 * 60;

        private static readonly HashSet<string> LongRunningTools = new(StringComparer.OrdinalIgnoreCase)
        {
            "archive_apply_plan", "archive_create_backup", "archive_restore_backup", "archive_repair_execute",
            "archive_convert_encryption", "archive_diagnose", "archive_validate", "archive_get_errors",
            "archive_create_recovery_plan", "archive_repair_preview", "archive_create_change_plan",
            "mods_prepare_archive", "rpf_open_archive", "rpf_validate_archive", "rpf_analyze_archive",
            "rpf_extract_directory", "rpf_export_metadata", "rpf_compare_entries", "agent_delegate_task",
            "model_export_for_blender", "model_import_from_xml", "texture_find_unused", "texture_find_missing",
            "texture_find_similar", "gta_find_references", "gta_find_dependencies"
        };

        public int GetEffectiveTimeoutSeconds(McpToolDefinition tool)
        {
            var baseline = Math.Max(5, security.DefaultToolTimeoutSeconds);
            if (tool == null) return baseline;
            if (tool.TimeoutSeconds > 0) return Math.Max(5, tool.TimeoutSeconds);
            if (tool.AccessLevel >= ToolAccessLevel.WriteArchive || LongRunningTools.Contains(tool.Name))
                return Math.Max(baseline, LongRunningToolTimeoutSeconds);
            return baseline;
        }

        private void NotifyActivity(McpActivityEvent ev)
        {
            try { ToolActivityChanged?.Invoke(ev); } catch { }
        }

        private static string ExtractActivityDetail(JsonElement args)
        {
            if (args.ValueKind != JsonValueKind.Object) return string.Empty;
            foreach (var key in new[] { "entry_path", "query", "model_name", "archive_path", "local_file_path", "source_xml_path", "file_path", "plan_id" })
            {
                if (args.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String)
                {
                    var s = val.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                        return s.Length > 64 ? "…" + s[^60..] : s;
                }
            }
            return string.Empty;
        }

        public async Task<object> ReadResourceAsync(string uri, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(uri) || !resources.TryGetValue(uri, out var res))
                throw new KeyNotFoundException("Unknown MCP resource URI: " + uri);
            return await res.Reader(ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Handles one JSON-RPC message. <paramref name="cancellationScope"/> (e.g. "stdio") enables
        /// notifications/cancelled for requests from that single client; HTTP passes null because request ids are
        /// only unique per client and several HTTP clients may share the endpoint.
        /// </summary>
        public async Task<string> HandleRawJsonRpcAsync(string rawJson, string transportAuthToken = null, CancellationToken ct = default, string cancellationScope = null, bool forceReadOnly = false)
        {
            JsonRpcRequest req;
            try
            {
                req = JsonSerializer.Deserialize<JsonRpcRequest>(rawJson, JsonOptions);
            }
            catch (JsonException ex)
            {
                return SerializeResponse(new JsonRpcResponse
                {
                    Id = null,
                    Error = new JsonRpcError { Code = -32700, Message = "Parse error: " + ex.Message }
                });
            }

            if (req == null || req.JsonRpc != "2.0" || string.IsNullOrWhiteSpace(req.Method))
            {
                return SerializeResponse(new JsonRpcResponse
                {
                    Id = ExtractId(req?.Id),
                    Error = new JsonRpcError { Code = -32600, Message = "Invalid JSON-RPC 2.0 request." }
                });
            }

            // JSON-RPC notifications have no "id" and expect no response.
            var isNotification = !req.Id.HasValue || req.Id.Value.ValueKind == JsonValueKind.Null;
            var idObj = ExtractId(req.Id);

            // Validate local auth token if policy requires it (via transport token or params._meta.authToken)
            var effectiveToken = transportAuthToken ?? ExtractMetaAuthToken(req.Params);
            if (security.RequireLocalAuthToken && !security.ValidateAuthToken(effectiveToken))
            {
                if (isNotification) return null;
                return SerializeResponse(new JsonRpcResponse
                {
                    Id = idObj,
                    Error = new JsonRpcError { Code = -32001, Message = "Unauthorized: invalid or missing MCP local authentication token." }
                });
            }

            CancellationTokenSource requestCts = null;
            string inFlightKey = null;
            if (!isNotification && cancellationScope != null && req.Method is "tools/call" or "resources/read" or "prompts/get")
            {
                requestCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                inFlightKey = cancellationScope + "|" + req.Id.Value.GetRawText();
                inFlightRequests[inFlightKey] = requestCts;
                ct = requestCts.Token;
            }

            try
            {
                object result = null;
                switch (req.Method)
                {
                    case "initialize":
                        initialized = true;
                        result = new
                        {
                            protocolVersion = ProtocolVersion,
                            capabilities = new
                            {
                                tools = new { listChanged = false },
                                resources = new { subscribe = false, listChanged = false },
                                prompts = new { listChanged = false },
                                logging = new { }
                            },
                            serverInfo = new
                            {
                                name = ServerName,
                                version = ServerVersion
                            },
                            instructions = "RPFWalker MCP Server: inspect GTA V RPF archives, analyze GTA V assets (YDR/YDD/YFT/YTD/YBN/YMAP/YTYP/YMT/YCD), control live Model Viewer, diagnose/repair archives, and delegate to specialized subagents. Server operates READ-ONLY by default."
                        };
                        break;

                    case "notifications/initialized":
                        initialized = true;
                        return null;

                    case "notifications/cancelled":
                        if (cancellationScope != null &&
                            req.Params.HasValue && req.Params.Value.ValueKind == JsonValueKind.Object &&
                            req.Params.Value.TryGetProperty("requestId", out var cancelledId) &&
                            inFlightRequests.TryGetValue(cancellationScope + "|" + cancelledId.GetRawText(), out var cancelCts))
                        {
                            try { cancelCts.Cancel(); } catch (ObjectDisposedException) { }
                        }
                        return null;

                    case "ping":
                        result = new { status = "ok", server = ServerName, version = ServerVersion, readOnly = security.ReadOnlyMode };
                        break;

                    case "logging/setLevel":
                        if (req.Params.HasValue && req.Params.Value.TryGetProperty("level", out var lvl) && lvl.ValueKind == JsonValueKind.String)
                            logLevel = lvl.GetString() ?? "info";
                        result = new { level = logLevel };
                        break;

                    case "tools/list":
                        result = new
                        {
                            tools = GetTools().Select(t => new
                            {
                                name = t.Name,
                                description = t.Description,
                                inputSchema = t.InputSchema,
                                annotations = t.Annotations
                            }).ToList()
                        };
                        break;

                    case "tools/call":
                    {
                        if (!req.Params.HasValue || req.Params.Value.ValueKind != JsonValueKind.Object)
                            throw new ArgumentException("tools/call requires params object.");
                        var p = req.Params.Value;
                        var toolName = JsonArgs.RequireString(p, "name");
                        if (!tools.ContainsKey(toolName))
                        {
                            return SerializeResponse(new JsonRpcResponse
                            {
                                Id = idObj,
                                Error = new JsonRpcError { Code = -32602, Message = $"Unknown tool: '{toolName}'." }
                            });
                        }

                        var argsEl = p.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object
                            ? a
                            : EmptyArguments;
                        // A client may restrict itself further, never override the window's policy.
                        if (forceReadOnly && (tools[toolName].AccessLevel > ToolAccessLevel.UiAction ||
                            toolName.Equals("agent_delegate_task", StringComparison.OrdinalIgnoreCase)))
                            result = BuildToolError("This STDIO client is in READ-ONLY mode.");
                        else
                            result = await ExecuteToolAsync(toolName, argsEl, "mcp-client", null, ct).ConfigureAwait(false);
                        break;
                    }

                    case "resources/list":
                        result = new
                        {
                            resources = GetResources().Select(r => new
                            {
                                uri = r.Uri,
                                name = r.Name,
                                description = r.Description,
                                mimeType = r.MimeType
                            }).ToList()
                        };
                        break;

                    case "resources/read":
                    {
                        if (!req.Params.HasValue || req.Params.Value.ValueKind != JsonValueKind.Object)
                            throw new ArgumentException("resources/read requires params object.");
                        var uri = JsonArgs.RequireString(req.Params.Value, "uri");
                        if (!resources.TryGetValue(uri, out var res))
                        {
                            return SerializeResponse(new JsonRpcResponse
                            {
                                Id = idObj,
                                Error = new JsonRpcError { Code = -32602, Message = $"Resource not found: '{uri}'." }
                            });
                        }
                        object data;
                        using (var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                        {
                            // Resource readers call into the GUI bridge (status, active archive, viewer state); a busy
                            // UI thread must not block the caller for the pipe's 10-minute response timeout.
                            readTimeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, security.DefaultToolTimeoutSeconds)));
                            data = await res.Reader(readTimeout.Token).ConfigureAwait(false);
                        }
                        var serialized = data is string s ? s : JsonSerializer.Serialize(data, PrettyJsonOptions);
                        result = new
                        {
                            contents = new[]
                            {
                                new
                                {
                                    uri = res.Uri,
                                    mimeType = res.MimeType,
                                    text = serialized
                                }
                            }
                        };
                        break;
                    }

                    case "prompts/list":
                        result = new
                        {
                            prompts = GetPrompts().Select(pr => new
                            {
                                name = pr.Name,
                                title = pr.Title,
                                description = pr.Description,
                                arguments = pr.Arguments
                            }).ToList()
                        };
                        break;

                    case "prompts/get":
                    {
                        if (!req.Params.HasValue || req.Params.Value.ValueKind != JsonValueKind.Object)
                            throw new ArgumentException("prompts/get requires params object.");
                        var promptName = JsonArgs.RequireString(req.Params.Value, "name");
                        if (!prompts.TryGetValue(promptName, out var prompt))
                        {
                            return SerializeResponse(new JsonRpcResponse
                            {
                                Id = idObj,
                                Error = new JsonRpcError { Code = -32602, Message = $"Prompt not found: '{promptName}'." }
                            });
                        }
                        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        if (req.Params.Value.TryGetProperty("arguments", out var argObj) && argObj.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var prop in argObj.EnumerateObject())
                            {
                                dict[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                                    ? prop.Value.GetString()
                                    : prop.Value.GetRawText();
                            }
                        }
                        string text;
                        using (var buildTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                        {
                            buildTimeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, security.DefaultToolTimeoutSeconds)));
                            text = await prompt.Builder(dict, buildTimeout.Token).ConfigureAwait(false);
                        }
                        result = new
                        {
                            description = prompt.Description,
                            messages = new[]
                            {
                                new
                                {
                                    role = "user",
                                    content = new
                                    {
                                        type = "text",
                                        text
                                    }
                                }
                            }
                        };
                        break;
                    }

                    default:
                        if (isNotification) return null;
                        return SerializeResponse(new JsonRpcResponse
                        {
                            Id = idObj,
                            Error = new JsonRpcError { Code = -32601, Message = $"Method not found: '{req.Method}'." }
                        });
                }

                if (isNotification) return null;
                return SerializeResponse(new JsonRpcResponse { Id = idObj, Result = result });
            }
            catch (ArgumentException ex)
            {
                if (isNotification) return null;
                return SerializeResponse(new JsonRpcResponse
                {
                    Id = idObj,
                    Error = new JsonRpcError { Code = -32602, Message = ex.Message }
                });
            }
            catch (UnauthorizedAccessException ex)
            {
                if (isNotification) return null;
                return SerializeResponse(new JsonRpcResponse
                {
                    Id = idObj,
                    Error = new JsonRpcError { Code = -32002, Message = ex.Message }
                });
            }
            catch (OperationCanceledException) when (requestCts != null && requestCts.IsCancellationRequested)
            {
                // Cancelled by the client (notifications/cancelled) or transport shutdown: per MCP the server
                // does not answer a cancelled request.
                return null;
            }
            catch (Exception ex)
            {
                if (isNotification) return null;
                return SerializeResponse(new JsonRpcResponse
                {
                    Id = idObj,
                    Error = new JsonRpcError { Code = -32603, Message = ex.Message }
                });
            }
            finally
            {
                if (inFlightKey != null)
                {
                    inFlightRequests.TryRemove(new KeyValuePair<string, CancellationTokenSource>(inFlightKey, requestCts));
                    requestCts.Dispose();
                }
            }
        }

        /// <summary>Methods that may run for a long time and are dispatched concurrently by the STDIO transport.</summary>
        internal static bool IsConcurrentMethod(string method) =>
            method is "tools/call" or "resources/read" or "prompts/get";

        private static void ValidateRequiredArguments(McpToolDefinition tool, JsonElement arguments)
        {
            if (tool.InputSchema == null) return;
            if (!tool.InputSchema.TryGetValue("required", out var reqObj)) return;
            if (reqObj is not IEnumerable<string> required) return;

            foreach (var req in required)
            {
                if (arguments.ValueKind != JsonValueKind.Object ||
                    !arguments.TryGetProperty(req, out var val) ||
                    val.ValueKind == JsonValueKind.Null ||
                    (val.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(val.GetString())))
                {
                    throw new ArgumentException($"Missing required argument '{req}' for tool '{tool.Name}'.");
                }
            }
        }

        private static string ExtractMetaAuthToken(JsonElement? paramsEl)
        {
            if (!paramsEl.HasValue || paramsEl.Value.ValueKind != JsonValueKind.Object) return null;
            if (paramsEl.Value.TryGetProperty("_meta", out var meta) &&
                meta.ValueKind == JsonValueKind.Object &&
                meta.TryGetProperty("authToken", out var tok) &&
                tok.ValueKind == JsonValueKind.String)
            {
                return tok.GetString();
            }
            return null;
        }

        private static object ExtractId(JsonElement? id)
        {
            if (!id.HasValue) return null;
            return id.Value.ValueKind switch
            {
                JsonValueKind.Number => id.Value.TryGetInt64(out var l) ? l : id.Value.GetDouble(),
                JsonValueKind.String => id.Value.GetString(),
                _ => null
            };
        }

        private static McpToolCallResult BuildToolError(string message) => new McpToolCallResult
        {
            IsError = true,
            Content = new List<Dictionary<string, object>>
            {
                new Dictionary<string, object>
                {
                    ["type"] = "text",
                    ["text"] = JsonSerializer.Serialize(new { error = message })
                }
            }
        };

        private static string SerializeResponse(JsonRpcResponse response) =>
            JsonSerializer.Serialize(response, JsonOptions);
    }

    /// <summary>
    /// STDIO MCP Transport supporting standard newline-delimited JSON-RPC AND Content-Length framing.
    /// Diagnostics go strictly to stderr so stdout remains pure JSON-RPC frames.
    /// </summary>
    public sealed class StdioMcpTransport
    {
        private readonly Func<string, CancellationToken, Task<string>> forward;

        public StdioMcpTransport(Func<string, CancellationToken, Task<string>> forward)
        {
            this.forward = forward ?? throw new ArgumentNullException(nameof(forward));
        }

        public async Task RunAsync(Stream input, Stream output, TextWriter stderr, CancellationToken ct = default)
        {
            // Byte-level framing: Content-Length is a BYTE count. Reading it as chars through a StreamReader
            // over-read into the next frame whenever the JSON contained non-ASCII text (e.g. Cyrillic paths),
            // corrupting the stream and hanging the client.
            var frames = new McpStdioFrameReader(input);
            using var writer = new StreamWriter(output, new UTF8Encoding(false), 65536, leaveOpen: true) { AutoFlush = true };
            var utf8 = new UTF8Encoding(false);
            var writeLock = new SemaphoreSlim(1, 1);
            var pending = new ConcurrentDictionary<Task, byte>();

            stderr?.WriteLine($"[rpfwalker-mcp] STDIO transport listening (protocol {McpServerEngine.ProtocolVersion})");

            while (!ct.IsCancellationRequested)
            {
                string payload;
                bool useContentLength = false;
                try
                {
                    var line = await frames.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line == null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    {
                        useContentLength = true;
                        var lenStr = line["Content-Length:".Length..].Trim();
                        if (!int.TryParse(lenStr, out var contentLength) || contentLength <= 0 || contentLength > McpStdioFrameReader.MaxFrameBytes)
                        {
                            stderr?.WriteLine("[rpfwalker-mcp] Invalid Content-Length header: " + line);
                            continue;
                        }

                        // Consume remaining headers until empty line
                        while (true)
                        {
                            var headerLine = await frames.ReadLineAsync(ct).ConfigureAwait(false);
                            if (headerLine == null || headerLine.Length == 0) break;
                        }

                        var body = await frames.ReadExactlyAsync(contentLength, ct).ConfigureAwait(false);
                        if (body == null) break;
                        payload = utf8.GetString(body);
                    }
                    else
                    {
                        payload = line;
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (InvalidDataException ex)
                {
                    stderr?.WriteLine("[rpfwalker-mcp] " + ex.Message);
                    continue;
                }

                // Long calls (tools/call, resources/read, prompts/get) run concurrently so that ping, further
                // tool calls and notifications/cancelled are still read while e.g. a 2 GB archive_apply_plan runs.
                // Everything else is answered inline, in order.
                var framed = useContentLength;
                var message = payload;
                if (McpServerEngine.IsConcurrentMethod(PeekMethod(message)))
                {
                    var task = Task.Run(() => HandleAndWriteAsync(message, framed, writer, writeLock, utf8, stderr, ct));
                    pending[task] = 0;
                    _ = task.ContinueWith(t => pending.TryRemove(t, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
                else
                {
                    await HandleAndWriteAsync(message, framed, writer, writeLock, utf8, stderr, ct).ConfigureAwait(false);
                }
            }

            // stdin closed: let in-flight calls finish writing their answers (bounded, the client may be gone).
            var inFlight = pending.Keys.ToArray();
            if (inFlight.Length > 0)
            {
                await Task.WhenAny(Task.WhenAll(inFlight), Task.Delay(TimeSpan.FromSeconds(ct.IsCancellationRequested ? 2 : 30))).ConfigureAwait(false);
            }
        }

        private async Task HandleAndWriteAsync(string payload, bool useContentLength, StreamWriter writer, SemaphoreSlim writeLock, UTF8Encoding utf8, TextWriter stderr, CancellationToken ct)
        {
            string responseJson;
            try
            {
                responseJson = await forward(payload, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                stderr?.WriteLine("[rpfwalker-mcp] Request failed: " + ex.Message);
                // Keep the transport alive across GUI restarts. Never replay a failed write.
                JsonElement? id = null;
                try
                {
                    using var doc = JsonDocument.Parse(payload);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("method", out _) &&
                        !doc.RootElement.TryGetProperty("id", out _)) return;
                    if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("id", out var value))
                        id = value.Clone();
                }
                catch (JsonException) { }
                responseJson = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code = -32000, message = ex.Message } });
            }
            if (string.IsNullOrEmpty(responseJson)) return;

            await writeLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (useContentLength)
                {
                    var byteLen = utf8.GetByteCount(responseJson);
                    await writer.WriteAsync($"Content-Length: {byteLen}\r\n\r\n{responseJson}").ConfigureAwait(false);
                }
                else
                {
                    await writer.WriteLineAsync(responseJson).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException)
            {
                stderr?.WriteLine("[rpfwalker-mcp] Could not write response: " + ex.Message);
            }
            finally
            {
                writeLock.Release();
            }
        }

        private static string PeekMethod(string payload)
        {
            try
            {
                using var doc = JsonDocument.Parse(payload);
                return doc.RootElement.ValueKind == JsonValueKind.Object &&
                       doc.RootElement.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString()
                    : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    /// <summary>Minimal buffered byte reader for STDIO MCP frames (newline-delimited JSON or Content-Length).</summary>
    internal sealed class McpStdioFrameReader
    {
        public const int MaxFrameBytes = 16 * 1024 * 1024;

        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        private readonly Stream input;
        private readonly byte[] buffer = new byte[65536];
        private int pos;
        private int len;

        public McpStdioFrameReader(Stream input)
        {
            this.input = input ?? throw new ArgumentNullException(nameof(input));
        }

        private async Task<bool> FillAsync(CancellationToken ct)
        {
            pos = 0;
            len = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            return len > 0;
        }

        /// <summary>Reads one LF-terminated line (CR stripped) as UTF-8; null at end of stream.</summary>
        public async Task<string> ReadLineAsync(CancellationToken ct)
        {
            MemoryStream acc = null;
            while (true)
            {
                if (pos >= len && !await FillAsync(ct).ConfigureAwait(false))
                {
                    return acc == null || acc.Length == 0 ? null : Decode(acc.ToArray());
                }

                var idx = Array.IndexOf(buffer, (byte)'\n', pos, len - pos);
                if (idx >= 0)
                {
                    string line;
                    if (acc == null)
                    {
                        line = Decode(buffer.AsSpan(pos, idx - pos).ToArray());
                    }
                    else
                    {
                        acc.Write(buffer, pos, idx - pos);
                        line = Decode(acc.ToArray());
                    }
                    pos = idx + 1;
                    return line;
                }

                acc ??= new MemoryStream();
                acc.Write(buffer, pos, len - pos);
                pos = len;
                if (acc.Length > MaxFrameBytes)
                {
                    // Drop the oversized line entirely instead of growing without bound.
                    while (true)
                    {
                        if (pos >= len && !await FillAsync(ct).ConfigureAwait(false)) return null;
                        var nl = Array.IndexOf(buffer, (byte)'\n', pos, len - pos);
                        if (nl >= 0) { pos = nl + 1; break; }
                        pos = len;
                    }
                    throw new InvalidDataException($"STDIO frame exceeds {MaxFrameBytes} bytes and was dropped.");
                }
            }
        }

        /// <summary>Reads exactly <paramref name="count"/> bytes; null if the stream ends first.</summary>
        public async Task<byte[]> ReadExactlyAsync(int count, CancellationToken ct)
        {
            var result = new byte[count];
            var written = 0;
            while (written < count)
            {
                if (pos >= len && !await FillAsync(ct).ConfigureAwait(false)) return null;
                var take = Math.Min(count - written, len - pos);
                Buffer.BlockCopy(buffer, pos, result, written, take);
                pos += take;
                written += take;
            }
            return result;
        }

        private static string Decode(byte[] bytes)
        {
            var n = bytes.Length;
            if (n > 0 && bytes[n - 1] == (byte)'\r') n--;
            var start = n >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0; // tolerate a UTF-8 BOM
            return Utf8.GetString(bytes, start, n - start);
        }
    }
}
