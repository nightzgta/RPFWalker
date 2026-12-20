// CodeWalker.AI/Services/OperationLogService.cs
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodeWalker.AI.Services
{
    public sealed class OperationRecord
    {
        public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
        public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
        public string Category { get; init; } = "mcp"; // mcp, bridge, agent, archive, repair
        public string Name { get; init; } = string.Empty;
        public string Actor { get; init; } = "system";
        public bool Success { get; init; }
        public long DurationMs { get; init; }
        public string Summary { get; init; } = string.Empty;
        public string Error { get; init; }
    }

    public sealed class OperationLogService
    {
        private readonly object sync = new object();
        private readonly LinkedList<OperationRecord> records = new LinkedList<OperationRecord>();
        private readonly int maxEntries;
        private readonly string logFilePath;

        private static readonly Regex SecretPattern = new Regex(
            @"(AIza[0-9A-Za-z\-_]{20,}|Bearer\s+[0-9A-Za-z\.\-_]+|""api[_-]?key""\s*:\s*""[^""]+""|""authToken""\s*:\s*""[^""]+"")",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public event Action<OperationRecord> OperationRecorded;

        public OperationLogService(int maxEntries = 500, string logFilePath = null)
        {
            this.maxEntries = Math.Max(32, maxEntries);
            this.logFilePath = logFilePath ?? Path.Combine(
                Path.GetTempPath(), "RpfExplorerWpf", "logs", "rpfwalker-ai-audit.jsonl");
        }

        public OperationRecord Record(
            string category,
            string name,
            string actor,
            bool success,
            long durationMs,
            string summary,
            string error = null)
        {
            var item = new OperationRecord
            {
                Category = category ?? "mcp",
                Name = name ?? string.Empty,
                Actor = actor ?? "system",
                Success = success,
                DurationMs = durationMs,
                Summary = ScrubSecrets(summary ?? string.Empty),
                Error = string.IsNullOrWhiteSpace(error) ? null : ScrubSecrets(error)
            };

            lock (sync)
            {
                records.AddFirst(item);
                while (records.Count > maxEntries)
                {
                    records.RemoveLast();
                }

                try
                {
                    var dir = Path.GetDirectoryName(logFilePath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.AppendAllText(logFilePath, JsonSerializer.Serialize(item) + Environment.NewLine);
                }
                catch
                {
                    // Logging failure must never crash MCP/UI operations.
                }
            }

            OperationRecorded?.Invoke(item);
            return item;
        }

        public IReadOnlyList<OperationRecord> GetRecent(int limit = 50, string category = null)
        {
            lock (sync)
            {
                IEnumerable<OperationRecord> query = records;
                if (!string.IsNullOrWhiteSpace(category))
                {
                    query = query.Where(r => string.Equals(r.Category, category, StringComparison.OrdinalIgnoreCase));
                }
                return query.Take(Math.Clamp(limit, 1, maxEntries)).ToList();
            }
        }

        public static string ScrubSecrets(string input)
        {
            if (string.IsNullOrEmpty(input)) return string.Empty;
            return SecretPattern.Replace(input, "[REDACTED]");
        }
    }
}
