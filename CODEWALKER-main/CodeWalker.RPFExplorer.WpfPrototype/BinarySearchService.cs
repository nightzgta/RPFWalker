using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public sealed class BinarySearchResult
    {
        public List<string> Lines { get; } = new List<string>();
        public List<string> Errors { get; } = new List<string>();
        public long Count { get; set; }
        public int FilesScanned { get; set; }
        public int ErrorCount { get; set; }
        public bool Canceled { get; set; }
        public bool Truncated => Count > Lines.Count;
    }

    public static class BinarySearchService
    {
        public static BinarySearchResult Search(string root, byte[] pattern, bool recursive, bool reverse,
            int limit, CancellationToken token, IProgress<string> progress = null)
        {
            if (pattern == null || pattern.Length == 0) throw new ArgumentException("Search pattern is empty.", nameof(pattern));
            if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit));
            if (RpfNativeBridge.TryBinarySearch(root, pattern, recursive, reverse, limit, token, out var nativeResult))
            {
                return nativeResult;
            }
            var result = new BinarySearchResult();
            void RecordError(string path, Exception error)
            {
                result.ErrorCount++;
                if (result.Errors.Count < 50) result.Errors.Add(path + ": " + error.Message);
            }
            try
            {
                foreach (var path in EnumerateFiles(root, recursive, token, RecordError))
                {
                    token.ThrowIfCancellationRequested();
                    progress?.Report(path);
                    try
                    {
                        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                            65536, FileOptions.SequentialScan);
                        Scan(stream, pattern, reverse, token, offset =>
                        {
                            result.Count++;
                            if (result.Lines.Count < limit) result.Lines.Add($"{path} : 0x{offset:X8} ({offset})");
                        });
                        result.FilesScanned++;
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { RecordError(path, ex); }
                }
            }
            catch (OperationCanceledException) { result.Canceled = true; }
            return result;
        }

        private static IEnumerable<string> EnumerateFiles(string root, bool recursive, CancellationToken token, Action<string, Exception> onError)
        {
            if (File.Exists(root)) { yield return root; yield break; }
            if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
            var pending = new Stack<string>(); pending.Push(root);
            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                var directory = pending.Pop();
                string[] files;
                try { files = Directory.GetFiles(directory); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { onError(directory, ex); continue; }
                foreach (var file in files) { token.ThrowIfCancellationRequested(); yield return file; }
                if (!recursive) continue;
                try
                {
                    foreach (var child in Directory.GetDirectories(directory))
                    {
                        // Avoid junction loops and rescanning the same linked tree.
                        if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0) pending.Push(child);
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { onError(directory, ex); }
            }
        }

        // Keeps prefix state across buffers, including overlapping matches. Memory usage
        // depends on the pattern length, never on the file size.
        public static void Scan(Stream stream, byte[] pattern, bool reverse, CancellationToken token, Action<long> match)
        {
            if (pattern == null || pattern.Length == 0) throw new ArgumentException("Search pattern is empty.", nameof(pattern));
            token.ThrowIfCancellationRequested();
            var forward = new Matcher(pattern);
            var reversedPattern = reverse ? pattern.Reverse().ToArray() : null;
            var backward = reversedPattern != null && !reversedPattern.SequenceEqual(pattern) ? new Matcher(reversedPattern) : null;
            var buffer = new byte[65536];
            long position = stream.CanSeek ? stream.Position : 0;
            // Snapshot the original length so an actively growing log terminates.
            var remaining = stream.CanSeek ? stream.Length - stream.Position : long.MaxValue;
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (read == 0) break;
                for (var i = 0; i < read; i++, position++)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    if (forward.Advance(buffer[i])) match(position - pattern.Length + 1);
                    if (backward != null && backward.Advance(buffer[i])) match(position - pattern.Length + 1);
                }
                remaining -= read;
            }
        }

        private sealed class Matcher
        {
            private readonly byte[] pattern;
            private readonly int[] prefix;
            private int matched;
            public Matcher(byte[] value)
            {
                pattern = value; prefix = new int[value.Length];
                for (int i = 1, length = 0; i < value.Length; i++)
                {
                    while (length > 0 && value[i] != value[length]) length = prefix[length - 1];
                    if (value[i] == value[length]) length++;
                    prefix[i] = length;
                }
            }
            public bool Advance(byte value)
            {
                while (matched > 0 && value != pattern[matched]) matched = prefix[matched - 1];
                if (value == pattern[matched]) matched++;
                if (matched != pattern.Length) return false;
                matched = prefix[matched - 1];
                return true;
            }
        }
    }
}
