// CodeWalker.AI/Mcp/McpProtocolModels.cs
using CodeWalker.AI.Security;
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.AI.Mcp
{
    public sealed class JsonRpcRequest
    {
        [JsonPropertyName("jsonrpc")]
        public string JsonRpc { get; set; } = "2.0";

        [JsonPropertyName("id")]
        public JsonElement? Id { get; set; }

        [JsonPropertyName("method")]
        public string Method { get; set; }

        [JsonPropertyName("params")]
        public JsonElement? Params { get; set; }
    }

    public sealed class JsonRpcResponse
    {
        [JsonPropertyName("jsonrpc")]
        public string JsonRpc { get; set; } = "2.0";

        [JsonPropertyName("id")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public object Id { get; set; }

        [JsonPropertyName("result")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public object Result { get; set; }

        [JsonPropertyName("error")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public JsonRpcError Error { get; set; }
    }

    public sealed class JsonRpcError
    {
        [JsonPropertyName("code")]
        public int Code { get; set; }

        [JsonPropertyName("message")]
        public string Message { get; set; }

        [JsonPropertyName("data")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public object Data { get; set; }
    }

    public sealed class McpToolAnnotations
    {
        [JsonPropertyName("readOnlyHint")]
        public bool ReadOnlyHint { get; set; } = true;

        [JsonPropertyName("destructiveHint")]
        public bool DestructiveHint { get; set; }

        [JsonPropertyName("idempotentHint")]
        public bool IdempotentHint { get; set; } = true;

        [JsonPropertyName("requiresConfirmation")]
        public bool RequiresConfirmation { get; set; }
    }

    public sealed class McpToolDefinition
    {
        [JsonPropertyName("name")]
        public string Name { get; init; }

        [JsonPropertyName("description")]
        public string Description { get; init; }

        [JsonPropertyName("inputSchema")]
        public Dictionary<string, object> InputSchema { get; init; } = new Dictionary<string, object>();

        [JsonPropertyName("annotations")]
        public McpToolAnnotations Annotations { get; init; } = new McpToolAnnotations();

        [JsonIgnore]
        public string Category { get; init; } = "general";

        [JsonIgnore]
        public ToolAccessLevel AccessLevel { get; init; } = ToolAccessLevel.ReadOnly;

        /// <summary>Per-tool execution timeout; 0 = engine default (see McpServerEngine.GetEffectiveTimeoutSeconds).</summary>
        [JsonIgnore]
        public int TimeoutSeconds { get; init; }

        [JsonIgnore]
        public Func<JsonElement, CancellationToken, Task<object>> Handler { get; init; }
    }

    public sealed class McpResourceDefinition
    {
        [JsonPropertyName("uri")]
        public string Uri { get; init; }

        [JsonPropertyName("name")]
        public string Name { get; init; }

        [JsonPropertyName("description")]
        public string Description { get; init; }

        [JsonPropertyName("mimeType")]
        public string MimeType { get; init; } = "application/json";

        [JsonIgnore]
        public Func<CancellationToken, Task<object>> Reader { get; init; }
    }

    public sealed class McpPromptArgument
    {
        [JsonPropertyName("name")]
        public string Name { get; init; }

        [JsonPropertyName("description")]
        public string Description { get; init; }

        [JsonPropertyName("required")]
        public bool Required { get; init; }
    }

    public sealed class McpPromptDefinition
    {
        [JsonPropertyName("name")]
        public string Name { get; init; }

        [JsonPropertyName("title")]
        public string Title { get; init; }

        [JsonPropertyName("description")]
        public string Description { get; init; }

        [JsonPropertyName("arguments")]
        public List<McpPromptArgument> Arguments { get; init; } = new List<McpPromptArgument>();

        [JsonIgnore]
        public Func<IReadOnlyDictionary<string, string>, CancellationToken, Task<string>> Builder { get; init; }
    }

    public sealed class McpToolCallResult
    {
        [JsonPropertyName("content")]
        public List<Dictionary<string, object>> Content { get; set; } = new List<Dictionary<string, object>>();

        [JsonPropertyName("structuredContent")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public object StructuredContent { get; set; }

        [JsonPropertyName("isError")]
        public bool IsError { get; set; }
    }

    public static class McpSchemaBuilder
    {
        public static Dictionary<string, object> Object(
            Dictionary<string, object> properties,
            params string[] required)
        {
            var schema = new Dictionary<string, object>
            {
                ["type"] = "object",
                ["properties"] = properties ?? new Dictionary<string, object>()
            };
            if (required != null && required.Length > 0)
            {
                schema["required"] = required;
            }
            return schema;
        }

        public static Dictionary<string, object> String(string description, string[] enumValues = null)
        {
            var d = new Dictionary<string, object>
            {
                ["type"] = "string",
                ["description"] = description
            };
            if (enumValues != null && enumValues.Length > 0) d["enum"] = enumValues;
            return d;
        }

        public static Dictionary<string, object> Integer(string description, int? minimum = null, int? maximum = null)
        {
            var d = new Dictionary<string, object>
            {
                ["type"] = "integer",
                ["description"] = description
            };
            if (minimum.HasValue) d["minimum"] = minimum.Value;
            if (maximum.HasValue) d["maximum"] = maximum.Value;
            return d;
        }

        public static Dictionary<string, object> Boolean(string description) => new Dictionary<string, object>
        {
            ["type"] = "boolean",
            ["description"] = description
        };

        public static Dictionary<string, object> Array(string description, Dictionary<string, object> itemSchema) => new Dictionary<string, object>
        {
            ["type"] = "array",
            ["description"] = description,
            ["items"] = itemSchema
        };
    }

    public static class JsonArgs
    {
        public static string GetString(JsonElement args, string name, string defaultValue = null)
        {
            if (args.ValueKind != JsonValueKind.Object) return defaultValue;
            if (!args.TryGetProperty(name, out var prop)) return defaultValue;
            return prop.ValueKind == JsonValueKind.String ? prop.GetString() : defaultValue;
        }

        public static string RequireString(JsonElement args, string name)
        {
            var value = GetString(args, name);
            if (string.IsNullOrWhiteSpace(value))
                throw new ArgumentException($"Missing required string argument '{name}'.");
            return value;
        }

        public static int GetInt(JsonElement args, string name, int defaultValue = 0)
        {
            if (args.ValueKind != JsonValueKind.Object) return defaultValue;
            if (!args.TryGetProperty(name, out var prop)) return defaultValue;
            return prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var v) ? v : defaultValue;
        }

        public static long? GetNullableLong(JsonElement args, string name)
        {
            if (args.ValueKind != JsonValueKind.Object) return null;
            if (!args.TryGetProperty(name, out var prop)) return null;
            return prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var v) ? v : null;
        }

        public static int? GetNullableInt(JsonElement args, string name)
        {
            if (args.ValueKind != JsonValueKind.Object) return null;
            if (!args.TryGetProperty(name, out var prop)) return null;
            return prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var v) ? v : null;
        }

        public static bool GetBool(JsonElement args, string name, bool defaultValue = false)
        {
            if (args.ValueKind != JsonValueKind.Object) return defaultValue;
            if (!args.TryGetProperty(name, out var prop)) return defaultValue;
            return TryParseBool(prop, out var value) ? value : defaultValue;
        }

        /// <summary>
        /// Strict boolean for consequential flags (e.g. approve): some LLM clients send "true" as a string, which
        /// used to be read as the default (false) and silently REJECTED the user's plan.
        /// </summary>
        public static bool RequireBool(JsonElement args, string name)
        {
            if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var prop) && TryParseBool(prop, out var value))
                return value;
            throw new ArgumentException($"Argument '{name}' must be a boolean (true/false).");
        }

        private static bool TryParseBool(JsonElement prop, out bool value)
        {
            switch (prop.ValueKind)
            {
                case JsonValueKind.True:
                    value = true;
                    return true;
                case JsonValueKind.False:
                    value = false;
                    return true;
                case JsonValueKind.Number when prop.TryGetInt32(out var n) && (n == 0 || n == 1):
                    value = n == 1;
                    return true;
                case JsonValueKind.String:
                    switch ((prop.GetString() ?? string.Empty).Trim().ToLowerInvariant())
                    {
                        case "true": case "1": case "yes":
                            value = true;
                            return true;
                        case "false": case "0": case "no":
                            value = false;
                            return true;
                    }
                    break;
            }
            value = false;
            return false;
        }
    }
}
