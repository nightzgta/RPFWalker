// CodeWalker.AI/Gemini/GeminiClient.cs
using CodeWalker.AI.Mcp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.AI.Gemini
{
    public sealed class GeminiMessage
    {
        public string Role { get; set; } = "user"; // user or model
        public List<GeminiPart> Parts { get; set; } = new List<GeminiPart>();
    }

    public sealed class GeminiPart
    {
        public string Text { get; set; }
        public GeminiFunctionCall FunctionCall { get; set; }
        public GeminiFunctionResponse FunctionResponse { get; set; }
    }

    public sealed class GeminiFunctionCall
    {
        public string Name { get; set; }
        public JsonElement Args { get; set; }
    }

    public sealed class GeminiFunctionResponse
    {
        public string Name { get; set; }
        public object Response { get; set; }
    }

    public sealed class GeminiGenerationRequest
    {
        public string Model { get; set; }
        public string SystemInstruction { get; set; }
        public List<GeminiMessage> Messages { get; set; } = new List<GeminiMessage>();
        public IReadOnlyList<McpToolDefinition> Tools { get; set; } = Array.Empty<McpToolDefinition>();
        public float Temperature { get; set; } = 0.2f;
        public int MaxOutputTokens { get; set; } = 4096;
        public string ResponseMimeType { get; set; }
    }

    public sealed class GeminiGenerationResponse
    {
        public string Text { get; set; } = string.Empty;
        public List<GeminiFunctionCall> FunctionCalls { get; set; } = new List<GeminiFunctionCall>();
        public string FinishReason { get; set; } = string.Empty;
        public int PromptTokens { get; set; }
        public int OutputTokens { get; set; }
    }

    public interface IGeminiClient
    {
        bool IsConfigured { get; }
        string DefaultModel { get; set; }
        Task<GeminiGenerationResponse> GenerateAsync(GeminiGenerationRequest request, CancellationToken ct = default);
    }

    public sealed class GeminiClientOptions
    {
        public string ApiKey { get; set; }
        public string Model { get; set; } = "gemini-2.5-flash";
        public string EndpointBase { get; set; } = "https://generativelanguage.googleapis.com/v1beta";
        public int RequestTimeoutSeconds { get; set; } = 90;
        public int MaxRetries { get; set; } = 3;
    }

    /// <summary>
    /// Real Google Gemini REST API client supporting dynamic MCP function declarations,
    /// tool-calling rounds, retries with backoff on transient errors, and strict timeouts.
    /// </summary>
    public sealed class GeminiHttpClient : IGeminiClient, IDisposable
    {
        private readonly HttpClient httpClient;
        private readonly GeminiClientOptions options;
        private readonly bool ownsHttpClient;

        public GeminiHttpClient(GeminiClientOptions options, HttpClient httpClient = null)
        {
            this.options = options ?? new GeminiClientOptions();
            if (httpClient != null)
            {
                this.httpClient = httpClient;
                ownsHttpClient = false;
            }
            else
            {
                this.httpClient = new HttpClient
                {
                    Timeout = TimeSpan.FromSeconds(Math.Clamp(this.options.RequestTimeoutSeconds, 10, 300))
                };
                ownsHttpClient = true;
            }
        }

        public bool IsConfigured => !string.IsNullOrWhiteSpace(options.ApiKey);

        public string DefaultModel
        {
            get => options.Model;
            set => options.Model = string.IsNullOrWhiteSpace(value) ? "gemini-2.5-flash" : value.Trim();
        }

        public void SetApiKey(string apiKey) => options.ApiKey = apiKey?.Trim();

        public async Task<GeminiGenerationResponse> GenerateAsync(GeminiGenerationRequest request, CancellationToken ct = default)
        {
            if (!IsConfigured)
                throw new InvalidOperationException("Gemini API key is not configured. Set RPFWALKER_GEMINI_API_KEY to opt in.");

            var model = string.IsNullOrWhiteSpace(request.Model) ? options.Model : request.Model;
            var url = $"{options.EndpointBase.TrimEnd('/')}/models/{Uri.EscapeDataString(model)}:generateContent";
            var payload = BuildPayload(request);
            var jsonBody = JsonSerializer.Serialize(payload);

            Exception lastError = null;
            var maxAttempts = Math.Clamp(options.MaxRetries, 1, 5);

            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var httpReq = new HttpRequestMessage(HttpMethod.Post, url)
                    {
                        Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
                    };
                    httpReq.Headers.Add("x-goog-api-key", options.ApiKey);
                    using var resp = await httpClient.SendAsync(httpReq, ct).ConfigureAwait(false);
                    var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

                    if (resp.IsSuccessStatusCode)
                    {
                        return ParseResponse(body);
                    }

                    var isTransient = resp.StatusCode == HttpStatusCode.TooManyRequests ||
                                      (int)resp.StatusCode >= 500;
                    lastError = new HttpRequestException($"Gemini API error HTTP {(int)resp.StatusCode}: {Truncate(body, 600)}");
                    if (!isTransient || attempt == maxAttempts)
                        throw lastError;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (HttpRequestException ex) when (attempt < maxAttempts)
                {
                    lastError = ex;
                }

                var delayMs = (int)Math.Min(8000, 500 * Math.Pow(2, attempt - 1));
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }

            throw lastError ?? new InvalidOperationException("Gemini request failed after retries.");
        }

        private static Dictionary<string, object> BuildPayload(GeminiGenerationRequest request)
        {
            var payload = new Dictionary<string, object>();

            if (!string.IsNullOrWhiteSpace(request.SystemInstruction))
            {
                payload["systemInstruction"] = new
                {
                    parts = new[] { new { text = request.SystemInstruction } }
                };
            }

            var contents = new List<object>();
            foreach (var msg in request.Messages)
            {
                var parts = new List<object>();
                foreach (var part in msg.Parts)
                {
                    if (!string.IsNullOrEmpty(part.Text))
                    {
                        parts.Add(new { text = part.Text });
                    }
                    else if (part.FunctionCall != null)
                    {
                        var argsObj = part.FunctionCall.Args.ValueKind == JsonValueKind.Object
                            ? (object)part.FunctionCall.Args
                            : new Dictionary<string, object>();
                        parts.Add(new
                        {
                            functionCall = new
                            {
                                name = part.FunctionCall.Name,
                                args = argsObj
                            }
                        });
                    }
                    else if (part.FunctionResponse != null)
                    {
                        parts.Add(new
                        {
                            functionResponse = new
                            {
                                name = part.FunctionResponse.Name,
                                response = part.FunctionResponse.Response
                            }
                        });
                    }
                }
                if (parts.Count > 0)
                {
                    contents.Add(new { role = msg.Role, parts });
                }
            }
            payload["contents"] = contents;

            if (request.Tools != null && request.Tools.Count > 0)
            {
                var declarations = request.Tools.Select(t => new
                {
                    name = t.Name,
                    description = Truncate(t.Description ?? t.Name, 512),
                    parameters = SanitizeSchemaForGemini(t.InputSchema)
                }).ToList();

                payload["tools"] = new[]
                {
                    new { functionDeclarations = declarations }
                };
            }

            var genCfg = new Dictionary<string, object>
            {
                ["temperature"] = request.Temperature,
                ["maxOutputTokens"] = Math.Clamp(request.MaxOutputTokens, 256, 8192)
            };
            if (!string.IsNullOrWhiteSpace(request.ResponseMimeType))
                genCfg["responseMimeType"] = request.ResponseMimeType;

            payload["generationConfig"] = genCfg;
            return payload;
        }

        private static Dictionary<string, object> SanitizeSchemaForGemini(Dictionary<string, object> schema)
        {
            if (schema == null || schema.Count == 0)
            {
                return new Dictionary<string, object>
                {
                    ["type"] = "OBJECT",
                    ["properties"] = new Dictionary<string, object>()
                };
            }

            var output = new Dictionary<string, object>();
            if (schema.TryGetValue("type", out var tObj) && tObj is string typeStr)
            {
                output["type"] = typeStr.ToUpperInvariant();
            }
            else
            {
                output["type"] = "OBJECT";
            }

            if (schema.TryGetValue("description", out var descObj) && descObj is string desc)
                output["description"] = desc;

            if (schema.TryGetValue("enum", out var enumObj) && enumObj is IEnumerable<string> enums)
                output["enum"] = enums.ToArray();

            if (schema.TryGetValue("properties", out var propsObj) && propsObj is Dictionary<string, object> props)
            {
                var cleanProps = new Dictionary<string, object>();
                foreach (var kv in props)
                {
                    if (kv.Value is Dictionary<string, object> child)
                        cleanProps[kv.Key] = SanitizeSchemaForGemini(child);
                }
                output["properties"] = cleanProps;
            }

            if (schema.TryGetValue("items", out var itemsObj) && itemsObj is Dictionary<string, object> itemSchema)
                output["items"] = SanitizeSchemaForGemini(itemSchema);

            if (schema.TryGetValue("required", out var reqObj) && reqObj is IEnumerable<string> reqs)
                output["required"] = reqs.ToArray();

            return output;
        }

        private static GeminiGenerationResponse ParseResponse(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var result = new GeminiGenerationResponse();

            if (root.TryGetProperty("usageMetadata", out var usage))
            {
                if (usage.TryGetProperty("promptTokenCount", out var pt) && pt.TryGetInt32(out var ptv))
                    result.PromptTokens = ptv;
                if (usage.TryGetProperty("candidatesTokenCount", out var ct) && ct.TryGetInt32(out var ctv))
                    result.OutputTokens = ctv;
            }

            if (!root.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() == 0)
                return result;

            var first = candidates[0];
            if (first.TryGetProperty("finishReason", out var fr) && fr.ValueKind == JsonValueKind.String)
                result.FinishReason = fr.GetString();

            var textParts = new List<string>();
            if (first.TryGetProperty("content", out var content) &&
                content.TryGetProperty("parts", out var parts) &&
                parts.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.TryGetProperty("text", out var textEl) && textEl.ValueKind == JsonValueKind.String)
                    {
                        textParts.Add(textEl.GetString());
                    }
                    if (part.TryGetProperty("functionCall", out var fc) && fc.ValueKind == JsonValueKind.Object)
                    {
                        var name = fc.TryGetProperty("name", out var nEl) ? nEl.GetString() : string.Empty;
                        var args = fc.TryGetProperty("args", out var aEl) ? aEl.Clone() : JsonDocument.Parse("{}").RootElement;
                        if (!string.IsNullOrWhiteSpace(name))
                        {
                            result.FunctionCalls.Add(new GeminiFunctionCall { Name = name, Args = args });
                        }
                    }
                }
            }

            result.Text = string.Join(Environment.NewLine, textParts).Trim();
            return result;
        }

        private static string Truncate(string s, int max) =>
            string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "...";

        public void Dispose()
        {
            if (ownsHttpClient) httpClient.Dispose();
        }
    }
}
