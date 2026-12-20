// CodeWalker.AI/Mcp/LocalHttpMcpServer.cs
using System;
using System.IO;
using CodeWalker.AI.Security;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.AI.Mcp
{
    /// <summary>
    /// Built-in localhost Streamable HTTP MCP endpoint hosted directly inside RPF Walker.exe.
    /// Allows Claude Code, Cursor, Gemini CLI, and any HTTP-capable MCP client to talk directly
    /// to the live RPF Walker GUI process without any extra executable.
    /// </summary>
    public sealed class LocalHttpMcpServer : IDisposable
    {
        public const int DefaultPort = 38451;

        private readonly McpServerEngine engine;
        private readonly McpSecurityPolicy httpAuth = new() { RequireLocalAuthToken = true };
        public string AccessToken => httpAuth.LocalAuthToken;
        private readonly CancellationTokenSource cts = new CancellationTokenSource();
        private HttpListener listener;
        private Task listenTask;
        private bool disposed;

        public int Port { get; private set; }
        public string EndpointUrl => Port > 0 ? $"http://127.0.0.1:{Port}/mcp" : string.Empty;
        public bool IsRunning => listener != null && listener.IsListening && !disposed;

        public LocalHttpMcpServer(McpServerEngine engine)
        {
            this.engine = engine ?? throw new ArgumentNullException(nameof(engine));
        }

        public bool Start(int preferredPort = DefaultPort)
        {
            if (IsRunning) return true;

            if (disposed) return false;
            var settingsDir = Environment.GetEnvironmentVariable("RPF_EXPLORER_SETTINGS_DIR");
            if (string.IsNullOrWhiteSpace(settingsDir))
                settingsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RPF Walker");
            httpAuth.LocalAuthToken = McpSecurityPolicy.GetOrCreateLocalTokenFile(Path.Combine(settingsDir, "McpHttp"));
            var envPort = Environment.GetEnvironmentVariable("RPFWALKER_MCP_PORT");
            if (int.TryParse(envPort, out var parsed) && parsed >= 1024 && parsed <= 65535)
                preferredPort = parsed;

            for (var offset = 0; offset < 16; offset++)
            {
                var candidate = preferredPort + offset;
                // Only IP-bound loopback prefixes. A host-name prefix such as http://localhost:port/ makes HTTP.sys
                // listen on EVERY interface and route by Host header, so any machine that can reach the port
                // (LAN, VPN adapter) could drive the endpoint by sending "Host: localhost". IP-bound prefixes
                // ignore the Host header, so http://localhost:38451/mcp clients still work over 127.0.0.1/[::1].
                var l = TryStartListener(candidate, $"http://127.0.0.1:{candidate}/", $"http://[::1]:{candidate}/")
                        ?? TryStartListener(candidate, $"http://127.0.0.1:{candidate}/");
                if (l == null) continue;

                listener = l;
                Port = candidate;
                listenTask = Task.Run(() => ListenLoopAsync(l, cts.Token));
                return true;
            }

            return false;
        }

        private static HttpListener TryStartListener(int port, params string[] prefixes)
        {
            var l = new HttpListener();
            try
            {
                foreach (var p in prefixes) l.Prefixes.Add(p);
                l.Start();
                return l;
            }
            catch
            {
                try { l.Close(); } catch { }
                return null;
            }
        }

        private async Task ListenLoopAsync(HttpListener l, CancellationToken ct)
        {
            var consecutiveErrors = 0;
            while (!ct.IsCancellationRequested && !disposed && l.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await l.GetContextAsync().ConfigureAwait(false);
                    consecutiveErrors = 0;
                }
                catch (ObjectDisposedException)
                {
                    break; // listener closed (Dispose)
                }
                catch (Exception) when (!ct.IsCancellationRequested && !disposed && l.IsListening)
                {
                    // Transient HTTP.sys failures (client reset mid-handshake, ERROR_NETNAME_DELETED, ...) used to
                    // `break` here, silently killing the accept loop while IsRunning still reported true.
                    consecutiveErrors++;
                    try { await Task.Delay(Math.Min(1000, 25 * consecutiveErrors), ct).ConfigureAwait(false); } catch { break; }
                    continue;
                }
                catch
                {
                    break;
                }

                _ = Task.Run(() => HandleContextAsync(ctx, ct));
            }
        }

        private static bool IsAllowedOrigin(string origin)
        {
            // Browsers attach Origin to cross-site requests. Any web page could otherwise drive the local MCP
            // endpoint (DNS rebinding / CSRF with text/plain bodies). Non-browser MCP clients send no Origin.
            if (string.IsNullOrWhiteSpace(origin) || origin == "null") return string.IsNullOrWhiteSpace(origin);
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
            return uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsAllowedHost(string host)
        {
            // Defence in depth against DNS rebinding: a rebound name (evil.example -> 127.0.0.1) still carries
            // its own Host header. Non-browser MCP clients always use a loopback spelling.
            if (string.IsNullOrWhiteSpace(host)) return true; // HTTP/1.0 clients may omit Host
            host = host.Trim();
            string name;
            if (host.StartsWith("[", StringComparison.Ordinal))
            {
                var end = host.IndexOf(']');
                if (end < 0) return false;
                name = host.Substring(1, end - 1);
            }
            else
            {
                var colon = host.LastIndexOf(':');
                name = colon >= 0 ? host.Substring(0, colon) : host;
            }
            if (string.Equals(name, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
            return IPAddress.TryParse(name, out var ip) && IPAddress.IsLoopback(ip);
        }

        private async Task HandleContextAsync(HttpListenerContext ctx, CancellationToken ct)
        {
            var req = ctx.Request;
            var resp = ctx.Response;
            try
            {
                if (req.RemoteEndPoint == null || !IPAddress.IsLoopback(req.RemoteEndPoint.Address) || !IsAllowedHost(req.Headers["Host"]))
                {
                    await WriteJsonAsync(resp, 403, "{\"error\":\"Forbidden. The RPF Walker MCP endpoint only accepts loopback clients (Host 127.0.0.1, localhost or [::1]).\"}").ConfigureAwait(false);
                    return;
                }

                if (!IsAllowedOrigin(req.Headers["Origin"]))
                {
                    await WriteJsonAsync(resp, 403, "{\"error\":\"Forbidden origin. The RPF Walker MCP endpoint only accepts local (non-browser or loopback-origin) clients.\"}").ConfigureAwait(false);
                    return;
                }

                if (!httpAuth.ValidateAuthToken(ExtractToken(req)))
                {
                    resp.Headers["WWW-Authenticate"] = "Bearer";
                    await WriteJsonAsync(resp, 401, "{\"error\":\"MCP access token required.\"}").ConfigureAwait(false);
                    return;
                }

                var path = (req.Url?.AbsolutePath ?? "/").TrimEnd('/');
                if (string.IsNullOrEmpty(path)) path = "/";

                if (req.HttpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                    (path.Equals("/health", StringComparison.OrdinalIgnoreCase) || path.Equals("/mcp/health", StringComparison.OrdinalIgnoreCase)))
                {
                    var health = JsonSerializer.Serialize(new
                    {
                        status = "ok",
                        server = McpServerEngine.ServerName,
                        version = McpServerEngine.ServerVersion,
                        protocol = McpServerEngine.ProtocolVersion,
                        endpoint = EndpointUrl,
                        headless = false,
                        readOnly = engine.Security.ReadOnlyMode,
                        tools = engine.GetTools().Count
                    });
                    await WriteJsonAsync(resp, 200, health).ConfigureAwait(false);
                    return;
                }

                if (!path.Equals("/mcp", StringComparison.OrdinalIgnoreCase) && !path.Equals("/", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteJsonAsync(resp, 404, "{\"error\":\"Not found. POST JSON-RPC 2.0 to /mcp\"}").ConfigureAwait(false);
                    return;
                }

                if (!req.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
                {
                    resp.Headers["Allow"] = "POST, GET";
                    await WriteJsonAsync(resp, 405, "{\"error\":\"Use POST for MCP JSON-RPC requests.\"}").ConfigureAwait(false);
                    return;
                }

                const int limit = McpStdioFrameReader.MaxFrameBytes;
                using var buffer = new MemoryStream();
                var chunk = new byte[8192];
                int count;
                while ((count = await req.InputStream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
                {
                    if (buffer.Length + count > limit)
                    {
                        await WriteJsonAsync(resp, 413, "{\"error\":\"Request too large.\"}").ConfigureAwait(false);
                        return;
                    }
                    buffer.Write(chunk, 0, count);
                }
                var body = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
                var responseJson = await engine.HandleRawJsonRpcAsync(body, ct: ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(responseJson))
                {
                    resp.StatusCode = 202;
                    resp.Close();
                    return;
                }

                await WriteJsonAsync(resp, 200, responseJson).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { resp.StatusCode = 503; resp.Close(); } catch { }
            }
            catch (Exception ex)
            {
                try
                {
                    var err = JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0",
                        id = (object)null,
                        error = new { code = -32603, message = ex.Message }
                    });
                    await WriteJsonAsync(resp, 500, err).ConfigureAwait(false);
                }
                catch { }
            }
        }

        private static string ExtractToken(HttpListenerRequest req)
        {
            var auth = req.Headers["Authorization"];
            if (!string.IsNullOrWhiteSpace(auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                return auth["Bearer ".Length..].Trim();
            var custom = req.Headers["X-MCP-Token"];
            return string.IsNullOrWhiteSpace(custom) ? null : custom.Trim();
        }

        private static async Task WriteJsonAsync(HttpListenerResponse resp, int statusCode, string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            resp.StatusCode = statusCode;
            resp.ContentType = "application/json; charset=utf-8";
            resp.ContentLength64 = bytes.Length;
            await resp.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            resp.Close();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { cts.Cancel(); } catch { }
            try { listener?.Stop(); } catch { }
            try { listener?.Close(); } catch { }
            // Give the accept loop a moment to observe the close so the port is released before the
            // process (or a restarted runtime) tries to bind it again. The CTS is intentionally not
            // disposed: in-flight request handlers still hold its token.
            try { listenTask?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        }
    }
}
