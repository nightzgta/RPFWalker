using CodeWalker.GameFiles;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace CodeWalker.Cli
{
    internal static class SearchCommand
    {
        public static int Run(CliOptions options)
        {
            if (options.Positionals.Count < 2) return Error("usage: rpfcli search <gta-folder|rpf> <query>", Commands.ExUsage);
            var root = Path.GetFullPath(options.Positionals[0]);
            var query = options.Positionals[1] ?? string.Empty;
            var results = new List<object>();

            var engine = new BrowseEngine();
            var exitCode = RunStreaming(
                engine,
                root,
                query,
                options,
                useCache: false,
                batchSize: 256,
                onBatch: batch => results.AddRange(batch),
                onProgress: message => Console.Error.WriteLine(message),
                out var totalCount,
                out var error);

            if (exitCode != Commands.ExOk) return Error(error, exitCode);

            Console.WriteLine(Json.Serialize(new Dictionary<string, object>
            {
                ["ok"] = true,
                ["count"] = totalCount,
                ["results"] = results
            }, indent: false));
            return Commands.ExOk;
        }

        public static int RunStreaming(
            BrowseEngine engine,
            string rootPath,
            string query,
            CliOptions options,
            bool useCache,
            int batchSize,
            Action<List<object>> onBatch,
            Action<string> onProgress,
            out int totalCount,
            out string error)
        {
            totalCount = 0;
            error = null;

            if (string.IsNullOrWhiteSpace(rootPath))
            {
                error = "usage: rpfcli search <gta-folder|rpf> <query>";
                return Commands.ExUsage;
            }

            string fullRoot;
            try { fullRoot = Path.GetFullPath(rootPath); }
            catch (Exception ex)
            {
                error = "Invalid path: " + ex.Message;
                return Commands.ExUsage;
            }

            var isFile = File.Exists(fullRoot);
            var isDirectory = !isFile && Directory.Exists(fullRoot);
            if (!isFile && !isDirectory)
            {
                error = "Search root not found: " + fullRoot;
                return Commands.ExNotFound;
            }

            batchSize = batchSize <= 0 ? 64 : batchSize;
            var batch = new List<object>(batchSize);
            var flushWatch = Stopwatch.StartNew();
            var count = 0;

            void Emit(object row)
            {
                batch.Add(row);
                count++;
                if (batch.Count >= batchSize || (batch.Count > 0 && flushWatch.ElapsedMilliseconds >= 120))
                {
                    onBatch?.Invoke(batch);
                    batch = new List<object>(batchSize);
                    flushWatch.Restart();
                }
            }

            var normalizedExt = NormalizeExtension(options?.Extension);
            var pathFilter = options?.PathFilter;
            var minSize = options?.MinSize;
            var maxSize = options?.MaxSize;

            if (isFile)
            {
                SearchArchive(engine, fullRoot, query ?? string.Empty, normalizedExt, pathFilter, minSize, maxSize, options, useCache, Emit, onProgress);
            }
            else
            {
                SearchPhysicalRoot(engine, fullRoot, query ?? string.Empty, normalizedExt, pathFilter, minSize, maxSize, options, useCache, Emit, onProgress);
            }

            if (batch.Count > 0)
            {
                onBatch?.Invoke(batch);
            }

            totalCount = count;
            return Commands.ExOk;
        }

        private static void SearchPhysicalRoot(
            BrowseEngine engine,
            string root,
            string query,
            string normalizedExt,
            string pathFilter,
            long? minSize,
            long? maxSize,
            CliOptions options,
            bool useCache,
            Action<object> emit,
            Action<string> onProgress)
        {
            var pending = new Stack<string>();
            pending.Push(root);
            var archiveCount = 0;

            while (pending.Count > 0)
            {
                var directory = pending.Pop();
                try
                {
                    var dirInfo = new DirectoryInfo(directory);
                    foreach (var child in dirInfo.EnumerateDirectories())
                    {
                        pending.Push(child.FullName);
                    }

                    foreach (var fileInfo in dirInfo.EnumerateFiles())
                    {
                        var fileName = fileInfo.Name;
                        var filePath = fileInfo.FullName;
                        var fileLength = fileInfo.Length;

                        if (Matches(fileName, filePath, fileLength, query, normalizedExt, pathFilter, minSize, maxSize))
                        {
                            emit(Row("physical", fileName, filePath, filePath, fileLength));
                        }

                        if (!fileName.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase)) continue;
                        onProgress?.Invoke("[search] archive " + (++archiveCount) + ": " + filePath);
                        try
                        {
                            SearchArchive(engine, filePath, query, normalizedExt, pathFilter, minSize, maxSize, options, useCache, emit, onProgress);
                        }
                        catch (Exception ex)
                        {
                            onProgress?.Invoke("[search-error] " + filePath + ": " + ex.Message);
                        }
                    }
                }
                catch (UnauthorizedAccessException) { }
                catch (IOException) { }
            }
        }

        private static void SearchArchive(
            BrowseEngine engine,
            string archivePath,
            string query,
            string normalizedExt,
            string pathFilter,
            long? minSize,
            long? maxSize,
            CliOptions options,
            bool useCache,
            Action<object> emit,
            Action<string> onProgress)
        {
            onProgress?.Invoke("[search] scanning " + archivePath);
            foreach (var archive in engine.EnumerateArchiveMetadata(
                archivePath,
                options,
                useCache,
                err => onProgress?.Invoke("[search-error] " + archivePath + ": " + err)))
            {
                var entries = archive.AllEntries;
                if (entries == null) continue;
                for (var i = 0; i < entries.Count; i++)
                {
                    var entry = entries[i];
                    var size = entry is RpfFileEntry file ? file.GetFileSize() : 0;
                    if (!Matches(entry.Name, entry.Path, size, query, normalizedExt, pathFilter, minSize, maxSize)) continue;
                    emit(Row(
                        entry is RpfDirectoryEntry ? "directory" : entry is RpfResourceFileEntry ? "resource" : "file",
                        entry.Name,
                        entry.Path,
                        archivePath,
                        size));
                }
            }
        }

        private static string NormalizeExtension(string extension)
        {
            if (string.IsNullOrWhiteSpace(extension)) return null;
            var trimmed = extension.Trim();
            return trimmed.StartsWith(".", StringComparison.Ordinal) ? trimmed : "." + trimmed;
        }

        private static bool Matches(
            string name,
            string path,
            long size,
            string query,
            string normalizedExt,
            string pathFilter,
            long? minSize,
            long? maxSize)
        {
            if (!string.IsNullOrEmpty(query) &&
                (name ?? string.Empty).IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0 &&
                (path ?? string.Empty).IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
                return false;

            if (normalizedExt != null &&
                !(name ?? string.Empty).EndsWith(normalizedExt, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!string.IsNullOrWhiteSpace(pathFilter) &&
                (path ?? string.Empty).IndexOf(pathFilter, StringComparison.OrdinalIgnoreCase) < 0)
                return false;

            if (minSize.HasValue && size < minSize.Value) return false;
            if (maxSize.HasValue && size > maxSize.Value) return false;
            return true;
        }

        private static object Row(string type, string name, string path, string archive, long size) => new Dictionary<string, object>
        {
            ["type"] = type,
            ["name"] = name,
            ["path"] = path,
            ["archive"] = archive,
            ["size"] = size
        };

        private static int Error(string message, int code)
        {
            Console.Error.WriteLine("error: " + message);
            return code;
        }
    }
}
