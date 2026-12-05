using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;

namespace CodeWalker.Cli
{
    internal static class ServeCommand
    {
        public static int Run(CliOptions defaults)
        {
            var engine = new BrowseEngine();

            string line;
            while ((line = Console.In.ReadLine()) != null)
            {
                if (line.Length == 0) continue;

                var parts = line.Split('\t');
                var verb = parts[0].ToUpperInvariant();
                if (verb == "QUIT") break;

                var id = parts.Length > 1 ? parts[1] : "0";
                try
                {
                    if (verb == "PING")
                    {
                        WriteOk(id, null);
                        continue;
                    }

                    if (verb == "INVALIDATE")
                    {
                        var targetArchive = parts.Length > 2 ? parts[2] : null;
                        engine.Invalidate(targetArchive);
                        WriteOk(id, null);
                        continue;
                    }

                    if (verb == "BROWSE")
                    {
                        var archivePath = parts.Length > 2 ? parts[2] : string.Empty;
                        var folderPath = parts.Length > 3 ? parts[3] : string.Empty;
                        var gtaPath = parts.Length > 4 ? parts[4] : string.Empty;
                        var gen9Text = parts.Length > 5 ? parts[5] : string.Empty;
                        var keyBase64 = parts.Length > 6 ? parts[6] : string.Empty;

                        var reqOptions = BuildRequestOptions(defaults, gtaPath, gen9Text, keyBase64);
                        var result = engine.Execute(archivePath, folderPath, reqOptions, useCache: true);
                        if (result.Ok) WriteOk(id, result.Payload);
                        else WriteError(id, result.ExitCode, result.Error);
                        continue;
                    }

                    if (verb == "SEARCH")
                    {
                        var rootPath = parts.Length > 2 ? parts[2] : string.Empty;
                        var query = parts.Length > 3 ? parts[3] : string.Empty;
                        var ext = parts.Length > 4 ? parts[4] : string.Empty;
                        var pathFilter = parts.Length > 5 ? parts[5] : string.Empty;
                        var minSizeText = parts.Length > 6 ? parts[6] : string.Empty;
                        var maxSizeText = parts.Length > 7 ? parts[7] : string.Empty;
                        var gtaPath = parts.Length > 8 ? parts[8] : string.Empty;
                        var gen9Text = parts.Length > 9 ? parts[9] : string.Empty;
                        var keyBase64 = parts.Length > 10 ? parts[10] : string.Empty;
                        var batchSizeText = parts.Length > 11 ? parts[11] : string.Empty;

                        var reqOptions = BuildRequestOptions(defaults, gtaPath, gen9Text, keyBase64);
                        reqOptions.Extension = string.IsNullOrWhiteSpace(ext) ? null : ext;
                        reqOptions.PathFilter = string.IsNullOrWhiteSpace(pathFilter) ? null : pathFilter;
                        if (long.TryParse(minSizeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minVal) && minVal >= 0)
                            reqOptions.MinSize = minVal;
                        if (long.TryParse(maxSizeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxVal) && maxVal >= 0)
                            reqOptions.MaxSize = maxVal;
                        var batchSize = int.TryParse(batchSizeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedBatch) && parsedBatch > 0
                            ? parsedBatch
                            : 64;

                        var progressWatch = Stopwatch.StartNew();
                        var exitCode = SearchCommand.RunStreaming(
                            engine,
                            rootPath,
                            query,
                            reqOptions,
                            useCache: true,
                            batchSize: batchSize,
                            onBatch: batch => WriteSearchBatch(id, batch),
                            onProgress: msg =>
                            {
                                if (string.IsNullOrEmpty(msg)) return;
                                if (msg.StartsWith("[search-error]", StringComparison.Ordinal) || progressWatch.ElapsedMilliseconds >= 100)
                                {
                                    WriteSearchProgress(id, msg);
                                    progressWatch.Restart();
                                }
                            },
                            out var totalCount,
                            out var error);

                        WriteSearchDone(id, exitCode == Commands.ExOk, exitCode, totalCount, error);
                        continue;
                    }

                    WriteError(id, Commands.ExUsage, "Unknown serve command: " + verb);
                }
                catch (Exception ex)
                {
                    WriteError(id, Commands.ExFailed, ex.Message);
                }
            }

            return Commands.ExOk;
        }

        private static CliOptions BuildRequestOptions(CliOptions defaults, string gtaPath, string gen9Text, string keyBase64)
        {
            return new CliOptions
            {
                Gta = string.IsNullOrWhiteSpace(gtaPath) ? defaults?.Gta : gtaPath,
                Gen9 = string.IsNullOrWhiteSpace(gen9Text) ? (defaults?.Gen9 ?? false) : gen9Text == "1",
                Key = string.IsNullOrWhiteSpace(keyBase64) ? defaults?.Key : keyBase64,
                Verbose = defaults?.Verbose ?? false
            };
        }

        private static void WriteOk(string id, Dictionary<string, object> data)
        {
            var payload = new Dictionary<string, object>
            {
                ["id"] = id,
                ["ok"] = true
            };
            if (data != null) payload["data"] = data;
            Console.Out.WriteLine(Json.Serialize(payload, indent: false));
            Console.Out.Flush();
        }

        private static void WriteError(string id, int code, string error)
        {
            var payload = new Dictionary<string, object>
            {
                ["id"] = id,
                ["ok"] = false,
                ["code"] = (long)code,
                ["error"] = error ?? "Unknown error"
            };
            Console.Out.WriteLine(Json.Serialize(payload, indent: false));
            Console.Out.Flush();
        }

        private static void WriteSearchBatch(string id, List<object> batch)
        {
            var payload = new Dictionary<string, object>
            {
                ["id"] = id,
                ["kind"] = "batch",
                ["results"] = batch
            };
            Console.Out.WriteLine(Json.Serialize(payload, indent: false));
            Console.Out.Flush();
        }

        private static void WriteSearchProgress(string id, string message)
        {
            var payload = new Dictionary<string, object>
            {
                ["id"] = id,
                ["kind"] = "progress",
                ["message"] = message
            };
            Console.Out.WriteLine(Json.Serialize(payload, indent: false));
            Console.Out.Flush();
        }

        private static void WriteSearchDone(string id, bool ok, int code, int totalCount, string error)
        {
            var payload = new Dictionary<string, object>
            {
                ["id"] = id,
                ["kind"] = "done",
                ["ok"] = ok,
                ["code"] = (long)code,
                ["count"] = (long)totalCount
            };
            if (!ok) payload["error"] = error ?? "Search failed";
            Console.Out.WriteLine(Json.Serialize(payload, indent: false));
            Console.Out.Flush();
        }
    }
}
