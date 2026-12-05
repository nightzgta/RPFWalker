using CodeWalker.GameFiles;
using System;
using System.Collections.Generic;
using System.IO;

namespace CodeWalker.Cli
{
    internal static class BrowseCommand
    {
        public static int Run(CliOptions options)
        {
            var selector = options.Positionals.Count > 1 ? options.Positionals[1] : null;
            var engine = new BrowseEngine();
            var result = engine.Execute(options.Rpf, selector, options, useCache: false);
            if (!result.Ok)
            {
                Console.Error.WriteLine("error: " + result.Error);
                return result.ExitCode;
            }

            Console.WriteLine(Json.Serialize(result.Payload, indent: false));
            return Commands.ExOk;
        }
    }

    internal sealed class BrowseResult
    {
        public bool Ok { get; set; }
        public int ExitCode { get; set; }
        public string Error { get; set; }
        public Dictionary<string, object> Payload { get; set; }

        public static BrowseResult Success(Dictionary<string, object> payload) =>
            new BrowseResult { Ok = true, ExitCode = Commands.ExOk, Payload = payload };

        public static BrowseResult Fail(string error, int exitCode) =>
            new BrowseResult { Ok = false, ExitCode = exitCode, Error = error };
    }

    internal sealed class BrowseEngine
    {
        private const int MaxCachedArchives = 128;
        private readonly Dictionary<string, CachedArchive> cache = new Dictionary<string, CachedArchive>(StringComparer.OrdinalIgnoreCase);
        private long accessCounter;

        public void Invalidate(string archivePath)
        {
            if (string.IsNullOrWhiteSpace(archivePath))
            {
                cache.Clear();
                return;
            }

            try
            {
                var full = Path.GetFullPath(archivePath);
                cache.Remove(full);
            }
            catch
            {
                cache.Remove(archivePath);
            }
        }

        public IEnumerable<RpfFile> EnumerateArchiveMetadata(
            string archivePath,
            CliOptions keyOptions,
            bool useCache,
            Action<string> onError)
        {
            FileStream stream = null;
            BinaryReader reader = null;
            try
            {
                BinaryReader EnsureReader()
                {
                    if (reader != null) return reader;
                    var fullPath = Path.GetFullPath(archivePath);
                    stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    reader = new BinaryReader(stream);
                    return reader;
                }

                if (!TryGetOrLoadArchive(archivePath, keyOptions, useCache, EnsureReader, out var cached, out var failure))
                {
                    onError?.Invoke(failure.Error);
                    yield break;
                }

                yield return cached.Root;

                var stack = new Stack<RpfFile>();
                stack.Push(cached.Root);
                while (stack.Count > 0)
                {
                    var current = stack.Pop();
                    var entries = current.AllEntries;
                    if (entries == null) continue;

                    for (var i = 0; i < entries.Count; i++)
                    {
                        if (!(entries[i] is RpfBinaryFileEntry bin)) continue;
                        var lowerName = bin.NameLower ?? bin.Name ?? string.Empty;
                        if (!lowerName.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) ||
                            !RpfFile.IsValidArchivePath(bin.Path))
                        {
                            continue;
                        }

                        if (TryGetOrLoadNestedArchive(cached, current, bin, keyOptions, EnsureReader, out var childRpf, out var nestedFailure))
                        {
                            yield return childRpf;
                            stack.Push(childRpf);
                        }
                        else if (nestedFailure != null)
                        {
                            onError?.Invoke(nestedFailure.Error);
                        }
                    }
                }
            }
            finally
            {
                reader?.Dispose();
                stream?.Dispose();
            }
        }

        public BrowseResult Execute(string archivePath, string selector, CliOptions keyOptions, bool useCache)
        {
            FileStream stream = null;
            BinaryReader reader = null;
            try
            {
                BinaryReader EnsureReader()
                {
                    if (reader != null) return reader;
                    var fullPath = Path.GetFullPath(archivePath);
                    stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    reader = new BinaryReader(stream);
                    return reader;
                }

                if (!TryGetOrLoadArchive(archivePath, keyOptions, useCache, EnsureReader, out var cached, out var failure))
                    return failure;

                var currentArchive = cached.Root;
                var currentDir = cached.Root.Root;

                if (!string.IsNullOrWhiteSpace(selector))
                {
                    var normalized = Normalize(selector);
                    var rootPath = Normalize(cached.Root.Root.Path);
                    if (normalized != rootPath)
                    {
                        var relative = normalized.StartsWith(rootPath + "\\", StringComparison.Ordinal)
                            ? normalized.Substring(rootPath.Length + 1)
                            : normalized;

                        var segments = relative.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
                        foreach (var segment in segments)
                        {
                            RpfDirectoryEntry nextDir = null;
                            for (var i = 0; i < currentDir.Directories.Count; i++)
                            {
                                var dir = currentDir.Directories[i];
                                if (string.Equals(dir.NameLower ?? dir.Name, segment, StringComparison.OrdinalIgnoreCase))
                                {
                                    nextDir = dir;
                                    break;
                                }
                            }

                            if (nextDir != null)
                            {
                                currentDir = nextDir;
                                continue;
                            }

                            RpfBinaryFileEntry nestedBin = null;
                            for (var i = 0; i < currentDir.Files.Count; i++)
                            {
                                if (currentDir.Files[i] is RpfBinaryFileEntry bin &&
                                    string.Equals(bin.NameLower ?? bin.Name, segment, StringComparison.OrdinalIgnoreCase) &&
                                    (bin.NameLower ?? bin.Name ?? string.Empty).EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) &&
                                    RpfFile.IsValidArchivePath(bin.Path))
                                {
                                    nestedBin = bin;
                                    break;
                                }
                            }

                            if (nestedBin == null)
                                return BrowseResult.Fail("RPF folder not found: " + selector, Commands.ExNotFound);

                            if (!TryGetOrLoadNestedArchive(cached, currentArchive, nestedBin, keyOptions, EnsureReader, out var childRpf, out var nestedFailure))
                                return nestedFailure;

                            currentArchive = childRpf;
                            currentDir = childRpf.Root;
                        }
                    }
                }

                long totalSize = 0;
                var directories = new List<object>(currentDir.Directories.Count);
                foreach (var child in currentDir.Directories)
                {
                    var childSize = GetDirectorySize(child);
                    totalSize += childSize;
                    directories.Add(new Dictionary<string, object>
                    {
                        ["name"] = child.Name,
                        ["path"] = child.Path,
                        ["type"] = "dir",
                        ["size"] = childSize,
                        ["hasChildren"] = child.Directories.Count > 0 || child.Files.Count > 0
                    });
                }

                var files = new List<object>(currentDir.Files.Count);
                foreach (var child in currentDir.Files)
                {
                    var fileSize = child.GetFileSize();
                    totalSize += Math.Max(0L, fileSize);

                    var isNestedRpf = child is RpfBinaryFileEntry bin &&
                        (bin.NameLower ?? bin.Name ?? string.Empty).EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) &&
                        RpfFile.IsValidArchivePath(bin.Path);

                    var hasChildren = false;
                    if (isNestedRpf)
                    {
                        var binEntry = (RpfBinaryFileEntry)child;
                        var nestedKey = Normalize(binEntry.Path);
                        if (cached.LoadedNestedArchives.TryGetValue(nestedKey, out var loadedNested))
                        {
                            hasChildren = loadedNested.Root != null &&
                                (loadedNested.Root.Directories.Count > 0 || loadedNested.Root.Files.Count > 0);
                        }
                        else
                        {
                            var childOffset = currentArchive.StartPos + ((long)binEntry.FileOffset * 512);
                            if (!cached.NestedHasChildrenByOffset.TryGetValue(childOffset, out hasChildren))
                            {
                                var br = EnsureReader();
                                if (fileSize >= 16 && childOffset >= 0 && childOffset + 16 <= br.BaseStream.Length)
                                {
                                    br.BaseStream.Position = childOffset;
                                    hasChildren = RpfFile.TryPeekHeader(br, out var nv, out var nCount, out _, out _) &&
                                        nv == 0x52504637 && nCount > 1;
                                }
                                cached.NestedHasChildrenByOffset[childOffset] = hasChildren;
                            }
                        }
                    }

                    files.Add(new Dictionary<string, object>
                    {
                        ["name"] = child.Name,
                        ["path"] = child.Path,
                        ["type"] = isNestedRpf ? "rpf" : child is RpfResourceFileEntry ? "resource" : "binary",
                        ["size"] = fileSize,
                        ["hasChildren"] = hasChildren
                    });
                }

                return BrowseResult.Success(new Dictionary<string, object>
                {
                    ["name"] = currentDir.Name,
                    ["path"] = currentDir.Path,
                    ["type"] = "dir",
                    ["size"] = totalSize,
                    ["hasChildren"] = directories.Count + files.Count > 0,
                    ["directories"] = directories,
                    ["files"] = files
                });
            }
            finally
            {
                reader?.Dispose();
                stream?.Dispose();
            }
        }

        private bool TryGetOrLoadArchive(
            string archivePath,
            CliOptions keyOptions,
            bool useCache,
            Func<BinaryReader> ensureReader,
            out CachedArchive cached,
            out BrowseResult failure)
        {
            cached = null;
            failure = null;

            if (string.IsNullOrWhiteSpace(archivePath))
            {
                failure = BrowseResult.Fail("No .rpf path provided.", Commands.ExUsage);
                return false;
            }

            string full;
            try { full = Path.GetFullPath(archivePath); }
            catch (Exception ex)
            {
                failure = BrowseResult.Fail("Invalid path: " + ex.Message, Commands.ExUsage);
                return false;
            }

            if (!File.Exists(full))
            {
                failure = BrowseResult.Fail("File not found: " + full, Commands.ExNotFound);
                return false;
            }

            var info = new FileInfo(full);
            var fileLength = info.Length;
            var lastWriteTicks = info.LastWriteTimeUtc.Ticks;

            if (useCache && cache.TryGetValue(full, out var existing))
            {
                if (existing.FileLength == fileLength && existing.LastWriteTimeUtcTicks == lastWriteTicks)
                {
                    existing.LastAccess = ++accessCounter;
                    cached = existing;
                    return true;
                }
                cache.Remove(full);
            }

            var br = ensureReader();
            br.BaseStream.Position = 0;
            if (!RpfFile.TryPeekHeader(br, out var version, out _, out _, out var encryption) || version != 0x52504637)
            {
                failure = BrowseResult.Fail("Invalid RPF7 archive header.", Commands.ExFailed);
                return false;
            }

            if (encryption != RpfEncryption.NONE && encryption != RpfEncryption.OPEN)
            {
                if (!KeyLoader.EnsureLoaded(keyOptions, out var keyError, out var keySource))
                {
                    failure = BrowseResult.Fail(keyError, Commands.ExKeys);
                    return false;
                }
                if (keyOptions?.Verbose == true)
                    Console.Error.WriteLine("[keys] loaded via " + keySource);
            }

            var root = new RpfFile(full, Path.GetFileName(full));
            try
            {
                root.ReadHeaderOnly(br);
            }
            catch (Exception ex)
            {
                var isEncrypted = encryption != RpfEncryption.NONE && encryption != RpfEncryption.OPEN;
                failure = BrowseResult.Fail("Failed to read archive structure. " + ex.Message,
                    isEncrypted ? Commands.ExKeys : Commands.ExFailed);
                return false;
            }

            if (root.AllEntries == null || root.Root == null)
            {
                failure = BrowseResult.Fail("Failed to read archive structure. " + root.LastError, Commands.ExKeys);
                return false;
            }

            cached = new CachedArchive
            {
                FullPath = full,
                FileLength = fileLength,
                LastWriteTimeUtcTicks = lastWriteTicks,
                Root = root,
                LastAccess = ++accessCounter
            };

            if (useCache)
            {
                StoreInCache(full, cached);
            }

            return true;
        }

        private bool TryGetOrLoadNestedArchive(
            CachedArchive cached,
            RpfFile currentArchive,
            RpfBinaryFileEntry nestedBin,
            CliOptions keyOptions,
            Func<BinaryReader> ensureReader,
            out RpfFile childRpf,
            out BrowseResult failure)
        {
            failure = null;
            var nestedKey = Normalize(nestedBin.Path);
            if (cached.LoadedNestedArchives.TryGetValue(nestedKey, out childRpf))
                return true;

            var childOffset = currentArchive.StartPos + ((long)nestedBin.FileOffset * 512);
            var br = ensureReader();
            if (nestedBin.GetFileSize() < 16 || childOffset < 0 || childOffset + 16 > br.BaseStream.Length)
            {
                failure = BrowseResult.Fail("Nested RPF archive header is unreadable: " + nestedBin.Path, Commands.ExFailed);
                return false;
            }

            br.BaseStream.Position = childOffset;
            if (!RpfFile.TryPeekHeader(br, out var childVersion, out _, out _, out var childEnc) || childVersion != 0x52504637)
            {
                failure = BrowseResult.Fail("Invalid nested RPF7 header: " + nestedBin.Path, Commands.ExFailed);
                return false;
            }

            if (childEnc != RpfEncryption.NONE && childEnc != RpfEncryption.OPEN)
            {
                if (!KeyLoader.EnsureLoaded(keyOptions, out var keyError, out var keySource))
                {
                    failure = BrowseResult.Fail(keyError, Commands.ExKeys);
                    return false;
                }
                if (keyOptions?.Verbose == true)
                    Console.Error.WriteLine("[keys] loaded via " + keySource);
            }

            childRpf = new RpfFile(nestedBin.Name, nestedBin.Path, nestedBin.GetFileSize())
            {
                Parent = currentArchive,
                ParentFileEntry = nestedBin
            };
            try
            {
                childRpf.ReadHeaderOnly(br);
            }
            catch (Exception ex)
            {
                var isEncrypted = childEnc != RpfEncryption.NONE && childEnc != RpfEncryption.OPEN;
                failure = BrowseResult.Fail("Failed to read nested archive structure: " + ex.Message,
                    isEncrypted ? Commands.ExKeys : Commands.ExFailed);
                childRpf = null;
                return false;
            }

            if (childRpf.AllEntries == null || childRpf.Root == null)
            {
                failure = BrowseResult.Fail("Failed to read nested archive structure: " + childRpf.LastError, Commands.ExKeys);
                childRpf = null;
                return false;
            }

            cached.LoadedNestedArchives[nestedKey] = childRpf;
            return true;
        }

        private void StoreInCache(string fullPath, CachedArchive cached)
        {
            if (cache.Count >= MaxCachedArchives && !cache.ContainsKey(fullPath))
            {
                string oldestKey = null;
                var oldestAccess = long.MaxValue;
                foreach (var kv in cache)
                {
                    if (kv.Value.LastAccess < oldestAccess)
                    {
                        oldestAccess = kv.Value.LastAccess;
                        oldestKey = kv.Key;
                    }
                }
                if (oldestKey != null) cache.Remove(oldestKey);
            }
            cache[fullPath] = cached;
        }

        private static long GetDirectorySize(RpfDirectoryEntry directory)
        {
            long size = 0;
            var stack = new Stack<RpfDirectoryEntry>();
            stack.Push(directory);
            while (stack.Count > 0)
            {
                var current = stack.Pop();
                foreach (var file in current.Files) size += Math.Max(0L, file.GetFileSize());
                foreach (var child in current.Directories) stack.Push(child);
            }
            return size;
        }

        private static string Normalize(string value) =>
            (value ?? string.Empty).Replace('/', '\\').Trim('\\').ToLowerInvariant();

        private sealed class CachedArchive
        {
            public string FullPath { get; set; }
            public long FileLength { get; set; }
            public long LastWriteTimeUtcTicks { get; set; }
            public RpfFile Root { get; set; }
            public long LastAccess { get; set; }
            public Dictionary<string, RpfFile> LoadedNestedArchives { get; } =
                new Dictionary<string, RpfFile>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<long, bool> NestedHasChildrenByOffset { get; } =
                new Dictionary<long, bool>();
        }
    }
}
