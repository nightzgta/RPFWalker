// CodeWalker.RPFExplorer.WpfPrototype/EmbeddedMcpCliHost.cs
using CodeWalker.AI.Bridge;
using CodeWalker.AI.Mcp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>
    /// Built-in STDIO MCP entry mode directly inside RPF Walker.exe (`RPF Walker.exe --mcp`).
    /// Eliminates the need for any separate executable while strictly enforcing headless = false.
    /// </summary>
    internal static class EmbeddedMcpCliHost
    {
        public static bool ShouldHandle(string[] args)
        {
            if (args == null || args.Length == 0) return false;
            foreach (var a in args)
            {
                if (string.Equals(a, "--mcp", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a, "--print-photocraft-config", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a, "--print-mcp-config", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a, "--print-gemini-config", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        public static string BuildConfig(bool includePhotoCraft = false)
        {
            var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "RPF Walker.exe");
            var servers = new Dictionary<string, object>
            {
                ["rpfwalker"] = new { command = exe, args = new[] { "--mcp" } }
            };
            if (includePhotoCraft)
            {
                var pc = PhotoCraftTools.ServerConfig();
                servers.Add("photocraft", new { command = pc.Command, args = pc.Args });
            }
            var config = new { mcpServers = servers };
            return JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
        }

        public static string BuildPhotoCraftToml()
        {
            // JSON strings and string arrays are also valid TOML basic strings and arrays.
            var pc = PhotoCraftTools.ServerConfig();
            return $"[mcp_servers.rpfwalker]\ncommand = {JsonSerializer.Serialize(Environment.ProcessPath)}\nargs = [\"--mcp\"]\n\n" +
                $"[mcp_servers.photocraft]\ncommand = {JsonSerializer.Serialize(pc.Command)}\nargs = {JsonSerializer.Serialize(pc.Args)}\n";
        }

        public static int Run(string[] args)
        {
            return RunAsync(args).GetAwaiter().GetResult();
        }

        private static async Task<int> RunAsync(string[] args)
        {
            try
            {
                Console.InputEncoding = Encoding.UTF8;
                Console.OutputEncoding = new UTF8Encoding(false);
            }
            catch { }

            bool Has(string flag) => Array.Exists(args, a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));
            var readOnly = Has("--read-only");
            var printConfig = Has("--print-photocraft-config") || Has("--print-mcp-config") || Has("--print-gemini-config");
            var launchGui = Has("--launch-gui");
            var waitGuiSeconds = launchGui ? 15 : 3;
            var waitIndex = Array.IndexOf(args, "--wait-gui");
            if (waitIndex >= 0 && waitIndex + 1 < args.Length && int.TryParse(args[waitIndex + 1], out var sec))
                waitGuiSeconds = Math.Clamp(sec, 1, 120);

            if (printConfig)
            {
                try
                {
                    Console.Out.WriteLine(BuildConfig(Has("--print-photocraft-config")));
                    return 0;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(ex.Message);
                    return 2;
                }
            }

            if (Has("--allow-write") || Has("--allow-root"))
            {
                Console.Error.WriteLine("Configure write access and allowed directories in the MCP panel of RPF Walker.");
                return 2;
            }

            var bridgeClient = new NamedPipeApplicationBridgeClient(connectTimeoutMs: 750);
            var guiConnected = await bridgeClient.ProbeAsync().ConfigureAwait(false);

            if (!guiConnected && launchGui)
            {
                var selfExe = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(selfExe) && File.Exists(selfExe))
                {
                    try { Process.Start(new ProcessStartInfo { FileName = selfExe, UseShellExecute = true }); } catch { }
                }
            }

            if (!guiConnected && waitGuiSeconds > 0)
            {
                var deadline = DateTime.UtcNow.AddSeconds(waitGuiSeconds);
                while (!guiConnected && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(250).ConfigureAwait(false);
                    guiConnected = await bridgeClient.ProbeAsync().ConfigureAwait(false);
                }
            }

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };

            if (!guiConnected)
                Console.Error.WriteLine("[rpfwalker-mcp] Open RPF Walker or use --launch-gui. " + bridgeClient.LastProbeError);

            var transport = new StdioMcpTransport((payload, ct) => bridgeClient.ForwardAsync(payload, readOnly, ct));
            await transport.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), Console.Error, cts.Token).ConfigureAwait(false);
            return 0;
        }
    }
}
