using CodeWalker.GameFiles;
using CodeWalker.ModernArchiveTools;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>
    /// High-speed in-process native Win32 bridge powered by Rust (rpf_native.dll).
    /// Uses FindFirstFileExW (FindExInfoBasic + FIND_FIRST_EX_LARGE_FETCH) and
    /// multi-threaded traversal to eliminate managed DirectoryInfo/FileInfo overhead.
    /// Falls back transparently to managed APIs if rpf_native.dll is unavailable.
    /// </summary>
    internal static class RpfNativeBridge
    {
        private const string DllName = "rpf_native.dll";
        private static readonly Lazy<bool> Available = new Lazy<bool>(LoadNativeLibrary, LazyThreadSafetyMode.ExecutionAndPublication);
        private static readonly long MaxFileTime = DateTime.MaxValue.Ticks - DateTime.FromFileTimeUtc(0).Ticks;
        private static volatile bool timestampListingUnavailable;

        internal readonly struct NativeDirEntry
        {
            public NativeDirEntry(string name, DateTime? lastWriteTimeUtc)
            {
                Name = name;
                LastWriteTimeUtc = lastWriteTimeUtc;
            }
            public string Name { get; }
            public DateTime? LastWriteTimeUtc { get; }
        }

        internal readonly struct NativeFileEntry
        {
            public NativeFileEntry(string name, long size, DateTime? lastWriteTimeUtc)
            {
                Name = name;
                Size = size;
                LastWriteTimeUtc = lastWriteTimeUtc;
            }
            public string Name { get; }
            public long Size { get; }
            public DateTime? LastWriteTimeUtc { get; }
        }

        public static bool IsAvailable => Available.Value;

        private static bool LoadNativeLibrary()
        {
            try
            {
                if (NativeLibrary.TryLoad(DllName, typeof(RpfNativeBridge).Assembly, null, out _))
                    return true;

                var cursor = new DirectoryInfo(AppContext.BaseDirectory);
                while (cursor != null)
                {
                    var candidates = new[]
                    {
                        Path.Combine(cursor.FullName, DllName),
                        Path.Combine(cursor.FullName, "native", "rpf_native", "target", "release", DllName),
                        Path.Combine(cursor.FullName, "CODEWALKER-main", "native", "rpf_native", "target", "release", DllName)
                    };
                    foreach (var candidate in candidates)
                    {
                        if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out _))
                            return true;
                    }
                    cursor = cursor.Parent;
                }
            }
            catch
            {
                // Fallback safely to managed enumeration when native DLL cannot be loaded.
            }
            return false;
        }

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern int rpf_native_list_dir_with_timestamps(string path, out IntPtr outPtr, out UIntPtr outLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void rpf_native_free_buffer(IntPtr ptr, UIntPtr len);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern int rpf_native_measure_dir(
            string path,
            ulong maxEntries,
            ulong timeBudgetMs,
            byte skipReparse,
            IntPtr cancelFlag,
            out ulong outBytes,
            out ulong outFiles,
            out ulong outDirs,
            out ulong outRpfs,
            out byte outTruncated);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern int rpf_native_search_physical(
            string root,
            string query,
            string ext,
            string pathFilter,
            long minSize,
            long maxSize,
            IntPtr cancelFlag,
            out IntPtr outPtr,
            out UIntPtr outLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int rpf_native_set_keys(
            byte[] aesKey,
            UIntPtr aesLen,
            byte[] ngKeys,
            UIntPtr ngKeysLen,
            byte[] ngTables,
            UIntPtr ngTablesLen,
            byte[] hashLut,
            UIntPtr hashLutLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int rpf_native_has_keys();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern int rpf_native_rpf_invalidate(string archivePath);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern int rpf_native_rpf_browse(
            string archivePath,
            string selector,
            out IntPtr outPtr,
            out UIntPtr outLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern int rpf_native_archive_fix_recover_pending(
            string archivePath,
            out IntPtr outPtr,
            out UIntPtr outLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern int rpf_native_rpf_info(
            string archivePath,
            out IntPtr outPtr,
            out UIntPtr outLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern int rpf_native_rpf_info_at(
            string archivePath,
            string selector,
            out IntPtr outPtr,
            out UIntPtr outLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern int rpf_native_rpf_extract_entry(
            string archivePath,
            string entryPath,
            byte rawMode,
            out IntPtr outPtr,
            out UIntPtr outLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern int rpf_native_rpf_read_preview_resource(
            string archivePath, string entryPath, out uint systemFlags, out uint graphicsFlags,
            out ulong packedSize, out IntPtr outPtr, out UIntPtr outLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern int rpf_native_rpf_extract_to_dir(
            string archivePath,
            string selector,
            string outDir,
            byte rawMode,
            IntPtr cancelFlag,
            out IntPtr outPtr,
            out UIntPtr outLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern int rpf_native_rpf_search(
            string archivesNewlineDelimited,
            string query,
            string ext,
            string pathFilter,
            long minSize,
            long maxSize,
            int maxResults,
            IntPtr cancelFlag,
            out IntPtr outPtr,
            out UIntPtr outLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int rpf_native_decode_texture_bgra(
            uint format,
            ref byte srcPtr,
            UIntPtr srcLen,
            uint width,
            uint height,
            ref byte dstPtr,
            UIntPtr dstLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int rpf_native_resize_bgra(
            ref byte srcPtr,
            uint srcW,
            uint srcH,
            ref byte dstPtr,
            uint dstW,
            uint dstH);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern int rpf_native_binary_search(
            string rootPath,
            ref byte patPtr,
            UIntPtr patLen,
            byte recursive,
            byte reverse,
            uint limit,
            IntPtr cancelFlag,
            out IntPtr outPtr,
            out UIntPtr outLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int rpf_native_compute_smooth_normals(
            ref float posPtr,
            uint vertCount,
            ref uint idxPtr,
            uint idxCount,
            ref float outNormPtr);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int rpf_native_pack_vertices_and_bounds(
            ref float posPtr,
            ref float normPtr,
            uint normCount,
            ref float uvPtr,
            uint uvCount,
            uint vertCount,
            ref float outInterleavedPtr,
            ref float outMinPtr,
            ref float outMaxPtr);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern int rpf_native_rpf_create(string outputPath);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern int rpf_native_rpf_recover(
            string archivePath, IntPtr cancelFlag, out IntPtr outPtr, out UIntPtr outLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern int rpf_native_rpf_defragment(
            string archivePath,
            IntPtr cancelFlag,
            out IntPtr outPtr,
            out UIntPtr outLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern int rpf_native_rpf_mkdir(
            string archivePath,
            string folderPath,
            string name,
            out IntPtr outPtr,
            out UIntPtr outLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern int rpf_native_rpf_rename(
            string archivePath,
            string entryPath,
            string newName,
            out IntPtr outPtr,
            out UIntPtr outLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern int rpf_native_rpf_delete_cancellable(
            string archivePath,
            string entriesNewlineDelimited,
            IntPtr cancelFlag,
            out IntPtr outPtr,
            out UIntPtr outLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern int rpf_native_rpf_move_many(
            [MarshalAs(UnmanagedType.LPWStr)] string sourceArchive,
            [MarshalAs(UnmanagedType.LPWStr)] string destinationArchive,
            [MarshalAs(UnmanagedType.LPWStr)] string folder,
            [MarshalAs(UnmanagedType.LPWStr)] string entries,
            byte conflictMode,
            IntPtr cancel,
            out IntPtr outPtr,
            out UIntPtr outLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern int rpf_native_rpf_import(
            string archivePath,
            string folderPath,
            string sourcesNewlineDelimited,
            byte conflictMode,
            IntPtr cancelFlag,
            out IntPtr outPtr,
            out UIntPtr outLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern int rpf_native_rpf_replace(
            string archivePath,
            string entryPath,
            string sourcePath,
            IntPtr cancelFlag,
            out IntPtr outPtr,
            out UIntPtr outLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int rpf_native_encode_texture_bgra(
            uint format,
            ref byte srcPtr,
            uint width,
            uint height,
            ref byte dstPtr,
            UIntPtr dstLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int rpf_native_encode_mip_chain_bgra(
            uint format,
            ref byte srcPtr,
            uint width,
            uint height,
            uint maxMips,
            out IntPtr outPtr,
            out UIntPtr outLen,
            out uint outLevels);

        public static bool TryListDirectory(
            string directoryPath,
            out List<NativeDirEntry> directories,
            out List<NativeFileEntry> files)
        {
            directories = null;
            files = null;
            if (timestampListingUnavailable || !IsAvailable || string.IsNullOrWhiteSpace(directoryPath)) return false;

            IntPtr ptr = IntPtr.Zero;
            UIntPtr len = UIntPtr.Zero;
            try
            {
                if (rpf_native_list_dir_with_timestamps(directoryPath, out ptr, out len) != 0)
                    return false;

                var byteLen = checked((int)len.ToUInt64());
                if (byteLen < 4 || ptr == IntPtr.Zero) return false;

                var managed = new byte[byteLen];
                Marshal.Copy(ptr, managed, 0, byteLen);
                return ParseListBuffer(managed, out directories, out files);
            }
            catch (EntryPointNotFoundException)
            {
                timestampListingUnavailable = true;
                return false;
            }
            catch
            {
                directories = null;
                files = null;
                return false;
            }
            finally
            {
                if (ptr != IntPtr.Zero)
                {
                    try { rpf_native_free_buffer(ptr, len); } catch { }
                }
            }
        }

        private static bool ParseListBuffer(
            byte[] buffer,
            out List<NativeDirEntry> directories,
            out List<NativeFileEntry> files)
        {
            directories = new List<NativeDirEntry>();
            files = new List<NativeFileEntry>();
            var span = buffer.AsSpan();
            if (span.Length < 4) return false;
            var count = BinaryPrimitives.ReadUInt32LittleEndian(span);
            var offset = 4;

            for (uint i = 0; i < count; i++)
            {
                if (span.Length - offset < 1 + 8 + 8 + 4) return false;
                var isDir = span[offset] != 0;
                offset += 1;
                var size = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(offset, 8));
                offset += 8;
                var fileTime = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(offset, 8));
                DateTime? lastWriteTimeUtc = fileTime > 0 && fileTime <= MaxFileTime ? DateTime.FromFileTimeUtc(fileTime) : null;
                offset += 8;
                var nameLen = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4)));
                offset += 4;
                if (nameLen > span.Length - offset) return false;
                var name = Encoding.UTF8.GetString(span.Slice(offset, nameLen));
                offset += nameLen;

                if (isDir)
                    directories.Add(new NativeDirEntry(name, lastWriteTimeUtc));
                else
                    files.Add(new NativeFileEntry(name, size > long.MaxValue ? long.MaxValue : (long)size, lastWriteTimeUtc));
            }

            directories.Sort((a, b) => CompareDirectoryEntryNames(a.Name, b.Name));
            files.Sort((a, b) => CompareDirectoryEntryNames(a.Name, b.Name));
            return offset == span.Length;
        }

        private static int CompareDirectoryEntryNames(string left, string right)
        {
            var result = StringComparer.OrdinalIgnoreCase.Compare(left, right);
            return result == 0 ? StringComparer.Ordinal.Compare(left, right) : result;
        }

        public static bool TryMeasureDirectory(
            string directoryPath,
            ulong maxEntries,
            ulong timeBudgetMs,
            bool skipReparse,
            CancellationToken cancellationToken,
            out long bytes,
            out int fileCount,
            out int dirCount,
            out int rpfCount,
            out bool truncated)
        {
            bytes = 0;
            fileCount = 0;
            dirCount = 0;
            rpfCount = 0;
            truncated = false;
            if (!IsAvailable || string.IsNullOrWhiteSpace(directoryPath)) return false;
            cancellationToken.ThrowIfCancellationRequested();

            var cancelPtr = Marshal.AllocHGlobal(1);
            Marshal.WriteByte(cancelPtr, 0);
            try
            {
                using var registration = cancellationToken.Register(() => Marshal.WriteByte(cancelPtr, 1));
                var rc = rpf_native_measure_dir(
                    directoryPath,
                    maxEntries,
                    timeBudgetMs,
                    skipReparse ? (byte)1 : (byte)0,
                    cancelPtr,
                    out var rawBytes,
                    out var rawFiles,
                    out var rawDirs,
                    out var rawRpfs,
                    out var rawTrunc);
                if (rc == 3 || cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(cancellationToken);
                if (rc != 0)
                    return false;

                bytes = rawBytes > long.MaxValue ? long.MaxValue : (long)rawBytes;
                fileCount = rawFiles > int.MaxValue ? int.MaxValue : (int)rawFiles;
                dirCount = rawDirs > int.MaxValue ? int.MaxValue : (int)rawDirs;
                rpfCount = rawRpfs > int.MaxValue ? int.MaxValue : (int)rawRpfs;
                truncated = rawTrunc != 0;
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(cancelPtr);
            }
        }

        public static bool TrySearchPhysical(
            string rootPath,
            string query,
            string extension,
            string pathFilter,
            long? minSize,
            long? maxSize,
            CancellationToken cancellationToken,
            out List<(string Name, string Path, long Size)> hits,
            out List<string> rpfArchives)
        {
            hits = null;
            rpfArchives = null;
            if (!IsAvailable || string.IsNullOrWhiteSpace(rootPath)) return false;
            cancellationToken.ThrowIfCancellationRequested();

            var cancelPtr = Marshal.AllocHGlobal(1);
            Marshal.WriteByte(cancelPtr, 0);
            IntPtr ptr = IntPtr.Zero;
            UIntPtr len = UIntPtr.Zero;
            try
            {
                using var registration = cancellationToken.Register(() => Marshal.WriteByte(cancelPtr, 1));
                var rc = rpf_native_search_physical(
                    rootPath,
                    query ?? string.Empty,
                    extension ?? string.Empty,
                    pathFilter ?? string.Empty,
                    minSize ?? -1L,
                    maxSize ?? -1L,
                    cancelPtr,
                    out ptr,
                    out len);

                if (rc == 3 || cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(cancellationToken);
                if (rc != 0)
                    return false;

                var byteLen = checked((int)len.ToUInt64());
                var managed = byteLen > 0 && ptr != IntPtr.Zero ? new byte[byteLen] : Array.Empty<byte>();
                if (managed.Length > 0) Marshal.Copy(ptr, managed, 0, managed.Length);
                return ParseSearchBuffer(managed, out hits, out rpfArchives);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                hits = null;
                rpfArchives = null;
                return false;
            }
            finally
            {
                if (ptr != IntPtr.Zero)
                {
                    try { rpf_native_free_buffer(ptr, len); } catch { }
                }
                Marshal.FreeHGlobal(cancelPtr);
            }
        }

        private static bool ParseSearchBuffer(
            byte[] buffer,
            out List<(string Name, string Path, long Size)> hits,
            out List<string> rpfArchives)
        {
            hits = new List<(string Name, string Path, long Size)>();
            rpfArchives = new List<string>();
            if (buffer.Length < 8) return false;
            var span = buffer.AsSpan();
            var offset = 0;

            var hitCount = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4));
            offset += 4;
            hits.Capacity = (int)Math.Min(hitCount, 65536u);
            for (uint i = 0; i < hitCount; i++)
            {
                if (offset + 8 + 4 > span.Length) return false;
                var size = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(offset, 8));
                offset += 8;
                var pathLen = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4)));
                offset += 4;
                if (offset + pathLen + 4 > span.Length) return false;
                var path = Encoding.UTF8.GetString(span.Slice(offset, pathLen));
                offset += pathLen;
                var nameLen = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4)));
                offset += 4;
                if (offset + nameLen > span.Length) return false;
                var name = Encoding.UTF8.GetString(span.Slice(offset, nameLen));
                offset += nameLen;
                hits.Add((name, path, size > long.MaxValue ? long.MaxValue : (long)size));
            }

            if (offset + 4 > span.Length) return false;
            var rpfCount = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4));
            offset += 4;
            rpfArchives.Capacity = (int)Math.Min(rpfCount, 8192u);
            for (uint i = 0; i < rpfCount; i++)
            {
                if (offset + 4 > span.Length) return false;
                var pathLen = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4)));
                offset += 4;
                if (offset + pathLen > span.Length) return false;
                var rpfPath = Encoding.UTF8.GetString(span.Slice(offset, pathLen));
                offset += pathLen;
                rpfArchives.Add(rpfPath);
            }

            return true;
        }

        internal const int NativeStatusOk = 0;
        private const int NativeStatusUsage = 1;
        private const int NativeStatusKeysRequired = 2;
        internal const int NativeStatusNotFound = 3;
        internal const int NativeStatusFailed = 4;
        internal const int NativeStatusCancelled = 5;
        internal const int NativeStatusFallbackRequired = 10;

        private static readonly object KeysLock = new object();
        private static string loadedKeysSignature;

        private delegate int NativeBufferCall(out IntPtr outPtr, out UIntPtr outLen);

        public static void InvalidateArchiveCache(string archivePath)
        {
            if (!IsAvailable) return;
            try
            {
                rpf_native_rpf_invalidate(archivePath ?? string.Empty);
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        public static bool TryBrowseArchive(
            string archivePath,
            string selector,
            string gtaPath,
            bool isGen9,
            out RpfNode node,
            out string error)
        {
            node = null;
            error = null;
            if (!IsAvailable) return false;

            if (!InvokeWithKeyRetry(
                gtaPath,
                isGen9,
                CancellationToken.None,
                (out IntPtr ptr, out UIntPtr len) => rpf_native_rpf_browse(archivePath ?? string.Empty, selector, out ptr, out len),
                out var data,
                out _,
                out error))
            {
                return false;
            }

            node = ParseBrowsePayload(data);
            if (node == null)
            {
                error = "Invalid native browse response.";
                return false;
            }
            return true;
        }

        internal static void RecoverPendingArchiveFix(string archivePath, string gtaPath, bool isGen9, CancellationToken token)
        {
            var journal = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(archivePath)),
                $".{Path.GetFileName(archivePath)}.rpfwalker-fix-journal");
            if (!File.Exists(journal)) return;

            if (!InvokeWithKeyRetry(gtaPath, isGen9, token,
                (out IntPtr ptr, out UIntPtr len) => rpf_native_archive_fix_recover_pending(archivePath, out ptr, out len),
                out var result, out _, out var error))
            {
                throw new InvalidDataException("Не удалось автоматически восстановить прерванный Archive Fix. " +
                    (error ?? "Встроенное восстановление RPF недоступно."));
            }
            if (result.Length == 1 && result[0] == 1)
            {
                AppLog.Write("Archive Fix: восстановлены таблицы после прерванной записи: " + archivePath);
            }
        }

        public static bool TryReadArchiveInfo(
            string archivePath,
            string gtaPath,
            bool isGen9,
            out RpfArchiveInfo info,
            out string error) =>
            TryReadArchiveInfo(archivePath, null, gtaPath, isGen9, out info, out error);

        public static bool TryReadArchiveInfo(
            string archivePath,
            string selector,
            string gtaPath,
            bool isGen9,
            out RpfArchiveInfo info,
            out string error)
        {
            info = null;
            error = null;
            if (!IsAvailable) return false;

            var hasSelector = !string.IsNullOrWhiteSpace(selector);
            if (!InvokeWithKeyRetry(
                gtaPath,
                isGen9,
                CancellationToken.None,
                (out IntPtr ptr, out UIntPtr len) => hasSelector
                    ? rpf_native_rpf_info_at(archivePath ?? string.Empty, selector ?? string.Empty, out ptr, out len)
                    : rpf_native_rpf_info(archivePath ?? string.Empty, out ptr, out len),
                out var data,
                out _,
                out error))
            {
                return false;
            }

            info = ParseInfoPayload(data);
            if (info == null)
            {
                error = "Invalid native info response.";
                return false;
            }
            return true;
        }

        internal static RpfPreviewResource TryReadPreviewResource(string archivePath, string entryPath, string gtaPath,
            CancellationToken token)
        {
            if (!IsAvailable) return null;
            uint systemFlags = 0;
            uint graphicsFlags = 0;
            ulong packedSize = 0;
            if (!InvokeWithKeyRetry(gtaPath, false, token,
                (out IntPtr ptr, out UIntPtr len) => rpf_native_rpf_read_preview_resource(archivePath, entryPath,
                    out systemFlags, out graphicsFlags, out packedSize, out ptr, out len),
                out var bytes, out _, out _))
                return null;
            return new RpfPreviewResource(bytes, systemFlags, graphicsFlags, checked((long)packedSize));
        }

        public static bool TryExtractEntryBytes(
            string archivePath,
            string entryPath,
            bool rawMode,
            string gtaPath,
            bool isGen9,
            out byte[] bytes,
            out string error,
            CancellationToken cancellationToken = default)
        {
            bytes = null;
            error = null;
            if (!IsAvailable) return false;

            if (!InvokeWithKeyRetry(
                gtaPath,
                isGen9,
                cancellationToken,
                (out IntPtr ptr, out UIntPtr len) => rpf_native_rpf_extract_entry(
                    archivePath ?? string.Empty,
                    entryPath ?? string.Empty,
                    rawMode ? (byte)1 : (byte)0,
                    out ptr,
                    out len),
                out var data,
                out _,
                out error))
            {
                return false;
            }

            bytes = data;
            return true;
        }

        public static bool TryExtractToDirectory(
            string archivePath,
            string selector,
            string outputDirectory,
            bool rawMode,
            string gtaPath,
            bool isGen9,
            CancellationToken cancellationToken,
            out List<string> writtenFiles,
            out string error)
        {
            writtenFiles = null;
            error = null;
            if (!IsAvailable) return false;

            var cancelPtr = Marshal.AllocHGlobal(1);
            Marshal.WriteByte(cancelPtr, 0);
            try
            {
                using var registration = cancellationToken.Register(() => Marshal.WriteByte(cancelPtr, 1));
                if (!InvokeWithKeyRetry(
                    gtaPath,
                    isGen9,
                    cancellationToken,
                    (out IntPtr ptr, out UIntPtr len) => rpf_native_rpf_extract_to_dir(
                        archivePath ?? string.Empty,
                        selector ?? string.Empty,
                        outputDirectory ?? string.Empty,
                        rawMode ? (byte)1 : (byte)0,
                        cancelPtr,
                        out ptr,
                        out len),
                    out var data,
                    out _,
                    out error))
                {
                    return false;
                }

                writtenFiles = ParseStringListPayload(data);
                if (writtenFiles == null)
                {
                    error = "Invalid native extract response.";
                    return false;
                }
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(cancelPtr);
            }
        }

        public static bool TrySearchArchives(
            IReadOnlyList<string> archivePaths,
            string query,
            string extension,
            string pathFilter,
            long? minSize,
            long? maxSize,
            string gtaPath,
            bool isGen9,
            CancellationToken cancellationToken,
            out List<RpfSearchResult> results,
            out string error,
            int maxResults = 0)
        {
            results = null;
            error = null;
            if (!IsAvailable || archivePaths == null || archivePaths.Count == 0) return false;

            var joined = string.Join("\n", archivePaths);
            var cancelPtr = Marshal.AllocHGlobal(1);
            Marshal.WriteByte(cancelPtr, 0);
            try
            {
                using var registration = cancellationToken.Register(() => Marshal.WriteByte(cancelPtr, 1));
                if (!InvokeWithKeyRetry(
                    gtaPath,
                    isGen9,
                    cancellationToken,
                    (out IntPtr ptr, out UIntPtr len) => rpf_native_rpf_search(
                        joined,
                        query ?? string.Empty,
                        extension ?? string.Empty,
                        pathFilter ?? string.Empty,
                        minSize ?? -1L,
                        maxSize ?? -1L,
                        maxResults,
                        cancelPtr,
                        out ptr,
                        out len),
                    out var data,
                    out _,
                    out error))
                {
                    return false;
                }

                results = ParseSearchResultsPayload(data);
                if (results == null)
                {
                    error = "Invalid native search response.";
                    return false;
                }
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(cancelPtr);
            }
        }

        private static bool InvokeWithKeyRetry(
            string gtaPath,
            bool isGen9,
            CancellationToken cancellationToken,
            NativeBufferCall call,
            out byte[] payload,
            out int status,
            out string error)
        {
            payload = null;
            error = null;
            status = NativeStatusFailed;

            for (var attempt = 0; attempt < 2; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                IntPtr ptr = IntPtr.Zero;
                UIntPtr len = UIntPtr.Zero;
                try
                {
                    status = call(out ptr, out len);
                    if (status == NativeStatusCancelled || cancellationToken.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }

                    var byteLen = checked((int)len);
                    var managed = byteLen > 0 && ptr != IntPtr.Zero ? new byte[byteLen] : Array.Empty<byte>();
                    if (managed.Length > 0) Marshal.Copy(ptr, managed, 0, managed.Length);

                    if (status == NativeStatusOk)
                    {
                        payload = managed;
                        return true;
                    }

                    var nativeError = managed.Length > 0 ? Encoding.UTF8.GetString(managed) : null;
                    if (status == NativeStatusKeysRequired && attempt == 0)
                    {
                        if (!TryEnsureKeysLoaded(gtaPath, isGen9, out var keyError))
                        {
                            error = keyError;
                            return false;
                        }
                        continue;
                    }

                    error = string.IsNullOrWhiteSpace(nativeError)
                        ? "Native RPF operation failed with code " + status
                        : nativeError;
                    return false;
                }
                catch (OperationCanceledException) { throw; }
                catch (DllNotFoundException)
                {
                    error = null;
                    return false;
                }
                catch (EntryPointNotFoundException)
                {
                    error = null;
                    return false;
                }
                finally
                {
                    if (ptr != IntPtr.Zero && len != UIntPtr.Zero)
                    {
                        try { rpf_native_free_buffer(ptr, len); } catch { }
                    }
                }
            }

            return false;
        }

        public static bool TryEnsureKeysLoaded(string gtaPath, bool isGen9, out string error)
        {
            error = null;
            lock (KeysLock)
            {
                var sig = BuildKeysSignature(gtaPath, isGen9);
                var hasNativeKeys = false;
                try { hasNativeKeys = rpf_native_has_keys() == 1; }
                catch (DllNotFoundException) { return false; }
                catch (EntryPointNotFoundException) { return false; }

                if (hasNativeKeys &&
                    string.Equals(loadedKeysSignature, sig, StringComparison.OrdinalIgnoreCase) &&
                    HasManagedKeys())
                {
                    return true;
                }

                try
                {
                    var keySourcePath = ResolveKeySourceFilePath(gtaPath, isGen9);
                    GetFileStamp(keySourcePath, out var sourceLen, out var sourceTicks);

                    byte[] aesKey = null;
                    byte[] flatNgKeys = null;
                    byte[] flatNgTables = null;
                    byte[] hashLut = null;
                    var loadedFromDiskCache = false;

                    if ((!HasManagedKeys() || !string.Equals(loadedKeysSignature, sig, StringComparison.OrdinalIgnoreCase)) &&
                        TryLoadCachedKeys(sig, sourceLen, sourceTicks, out aesKey, out flatNgKeys, out flatNgTables, out hashLut))
                    {
                        PopulateManagedKeysFromFlat(aesKey, flatNgKeys, flatNgTables, hashLut);
                        loadedFromDiskCache = true;
                    }
                    else if (!HasManagedKeys() || !string.Equals(loadedKeysSignature, sig, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.IsNullOrWhiteSpace(gtaPath))
                        {
                            if (!Directory.Exists(gtaPath))
                            {
                                error = "GTA folder not found: " + gtaPath;
                                return false;
                            }
                            GTA5Keys.LoadFromPath(gtaPath, isGen9, null);
                        }
                        else
                        {
                            var bundledDir = FindBundledKeysDirectory();
                            if (bundledDir != null && TryLoadBundledKeyFiles(bundledDir, out aesKey, out flatNgKeys, out flatNgTables, out hashLut))
                            {
                                PopulateManagedKeysFromFlat(aesKey, flatNgKeys, flatNgTables, hashLut);
                                loadedFromDiskCache = true;
                            }
                            else
                            {
                                var bundled = FindBundledAesKey();
                                if (bundled != null)
                                {
                                    var b64 = Convert.ToBase64String(File.ReadAllBytes(bundled));
                                    GTA5Keys.LoadFromPath(string.Empty, false, b64);
                                }
                                else if (!HasManagedKeys())
                                {
                                    error = "Ключи расшифровки GTA V не найдены. Укажите папку GTA V в настройках.";
                                    return false;
                                }
                            }
                        }

                        if (!HasManagedKeys())
                        {
                            var bundledDir = FindBundledKeysDirectory();
                            if (bundledDir != null && TryLoadBundledKeyFiles(bundledDir, out aesKey, out flatNgKeys, out flatNgTables, out hashLut))
                            {
                                PopulateManagedKeysFromFlat(aesKey, flatNgKeys, flatNgTables, hashLut);
                                loadedFromDiskCache = true;
                            }
                        }
                    }

                    if (!HasManagedKeys())
                    {
                        error = "Не удалось загрузить таблицы ключей GTA V.";
                        return false;
                    }

                    GTA5Hash.LUT = GTA5Keys.PC_LUT;
                    if (!loadedFromDiskCache)
                    {
                        FlattenManagedKeys(out aesKey, out flatNgKeys, out flatNgTables, out hashLut);
                        if (sourceLen > 0)
                        {
                            TrySaveCachedKeys(sig, sourceLen, sourceTicks, aesKey, flatNgKeys, flatNgTables, hashLut);
                        }
                    }

                    var rc = rpf_native_set_keys(
                        aesKey, (UIntPtr)aesKey.Length,
                        flatNgKeys, (UIntPtr)flatNgKeys.Length,
                        flatNgTables, (UIntPtr)flatNgTables.Length,
                        hashLut, (UIntPtr)hashLut.Length);
                    if (rc != 0)
                    {
                        error = "Ошибка передачи ключей GTA V в нативный модуль.";
                        return false;
                    }

                    loadedKeysSignature = sig;
                    return true;
                }
                catch (Exception ex)
                {
                    error = "Не удалось загрузить ключи GTA V: " + ex.Message;
                    return false;
                }
            }
        }

        private static string ResolveKeySourceFilePath(string gtaPath, bool isGen9)
        {
            if (!string.IsNullOrWhiteSpace(gtaPath) && Directory.Exists(gtaPath))
            {
                var exeName = isGen9 ? "gta5_enhanced.exe" : "gta5.exe";
                var candidate = Path.Combine(gtaPath, exeName);
                if (File.Exists(candidate)) return candidate;
            }
            return FindBundledAesKey();
        }

        private static void GetFileStamp(string path, out long length, out long ticksUtc)
        {
            length = 0;
            ticksUtc = 0;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
            try
            {
                var fi = new FileInfo(path);
                length = fi.Length;
                ticksUtc = fi.LastWriteTimeUtc.Ticks;
            }
            catch { }
        }

        private static string GetKeyCacheFilePath()
        {
            var overrideDir = Environment.GetEnvironmentVariable("RPF_EXPLORER_SETTINGS_DIR");
            var rootDir = !string.IsNullOrWhiteSpace(overrideDir)
                ? overrideDir
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RpfExplorer", "Cache");
            return Path.Combine(rootDir, "keys_cache_v1.bin");
        }

        private static void FlattenManagedKeys(out byte[] aesKey, out byte[] flatNgKeys, out byte[] flatNgTables, out byte[] hashLut)
        {
            aesKey = GTA5Keys.PC_AES_KEY;
            hashLut = GTA5Keys.PC_LUT;
            flatNgKeys = new byte[101 * 272];
            for (var i = 0; i < 101; i++)
            {
                Buffer.BlockCopy(GTA5Keys.PC_NG_KEYS[i], 0, flatNgKeys, i * 272, 272);
            }
            flatNgTables = new byte[17 * 16 * 256 * 4];
            var tableByteOffset = 0;
            for (var round = 0; round < 17; round++)
            {
                for (var table = 0; table < 16; table++)
                {
                    Buffer.BlockCopy(GTA5Keys.PC_NG_DECRYPT_TABLES[round][table], 0, flatNgTables, tableByteOffset, 256 * 4);
                    tableByteOffset += 256 * 4;
                }
            }
        }

        private static void PopulateManagedKeysFromFlat(byte[] aesKey, byte[] flatNgKeys, byte[] flatNgTables, byte[] hashLut)
        {
            GTA5Keys.PC_AES_KEY = aesKey;
            GTA5Keys.PC_LUT = hashLut;
            GTA5Hash.LUT = hashLut;

            var ngKeys = new byte[101][];
            for (var i = 0; i < 101; i++)
            {
                ngKeys[i] = new byte[272];
                Buffer.BlockCopy(flatNgKeys, i * 272, ngKeys[i], 0, 272);
            }
            GTA5Keys.PC_NG_KEYS = ngKeys;

            var ngTables = new uint[17][][];
            var off = 0;
            for (var round = 0; round < 17; round++)
            {
                ngTables[round] = new uint[16][];
                for (var table = 0; table < 16; table++)
                {
                    ngTables[round][table] = new uint[256];
                    Buffer.BlockCopy(flatNgTables, off, ngTables[round][table], 0, 256 * 4);
                    off += 256 * 4;
                }
            }
            GTA5Keys.PC_NG_DECRYPT_TABLES = ngTables;
        }

        private static bool TryLoadCachedKeys(
            string expectedSig,
            long expectedLen,
            long expectedTicks,
            out byte[] aesKey,
            out byte[] flatNgKeys,
            out byte[] flatNgTables,
            out byte[] hashLut)
        {
            aesKey = null;
            flatNgKeys = null;
            flatNgTables = null;
            hashLut = null;
            if (expectedLen <= 0) return false;

            try
            {
                var cachePath = GetKeyCacheFilePath();
                if (!File.Exists(cachePath)) return false;
                var bytes = File.ReadAllBytes(cachePath);
                var span = bytes.AsSpan();
                var offset = 0;
                const int ngKeysSize = 101 * 272;
                const int ngTablesSize = 17 * 16 * 256 * 4;
                if (span.Length < 8 + 4) return false;
                if (Encoding.ASCII.GetString(span.Slice(offset, 8)) != "CWKC0001") return false;
                offset += 8;
                if (!ReadUtf8LenString(span, ref offset, out var cachedSig)) return false;
                if (!string.Equals(cachedSig, expectedSig, StringComparison.OrdinalIgnoreCase)) return false;
                if (offset + 16 + 32 + ngKeysSize + ngTablesSize + 256 > span.Length) return false;
                var cachedLen = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(offset, 8)); offset += 8;
                var cachedTicks = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(offset, 8)); offset += 8;
                if (cachedLen != expectedLen || cachedTicks != expectedTicks) return false;

                aesKey = span.Slice(offset, 32).ToArray(); offset += 32;
                flatNgKeys = span.Slice(offset, ngKeysSize).ToArray(); offset += ngKeysSize;
                flatNgTables = span.Slice(offset, ngTablesSize).ToArray(); offset += ngTablesSize;
                hashLut = span.Slice(offset, 256).ToArray();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void TrySaveCachedKeys(
            string sig,
            long sourceLen,
            long sourceTicks,
            byte[] aesKey,
            byte[] flatNgKeys,
            byte[] flatNgTables,
            byte[] hashLut)
        {
            try
            {
                var cachePath = GetKeyCacheFilePath();
                var dir = Path.GetDirectoryName(cachePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var tmp = cachePath + ".tmp";
                var sigBytes = Encoding.UTF8.GetBytes(sig ?? string.Empty);
                var total = 8 + 4 + sigBytes.Length + 8 + 8 + 32 + flatNgKeys.Length + flatNgTables.Length + 256;
                var buf = new byte[total];
                var span = buf.AsSpan();
                var off = 0;
                Encoding.ASCII.GetBytes("CWKC0001", span.Slice(off, 8)); off += 8;
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(off, 4), (uint)sigBytes.Length); off += 4;
                sigBytes.CopyTo(span.Slice(off, sigBytes.Length)); off += sigBytes.Length;
                BinaryPrimitives.WriteInt64LittleEndian(span.Slice(off, 8), sourceLen); off += 8;
                BinaryPrimitives.WriteInt64LittleEndian(span.Slice(off, 8), sourceTicks); off += 8;
                aesKey.CopyTo(span.Slice(off, 32)); off += 32;
                flatNgKeys.CopyTo(span.Slice(off, flatNgKeys.Length)); off += flatNgKeys.Length;
                flatNgTables.CopyTo(span.Slice(off, flatNgTables.Length)); off += flatNgTables.Length;
                hashLut.CopyTo(span.Slice(off, 256));
                File.WriteAllBytes(tmp, buf);
                File.Move(tmp, cachePath, overwrite: true);
            }
            catch { }
        }

        private static bool HasManagedKeys() =>
            GTA5Keys.PC_AES_KEY != null && GTA5Keys.PC_AES_KEY.Length == 32 &&
            GTA5Keys.PC_NG_KEYS != null && GTA5Keys.PC_NG_KEYS.Length == 101 &&
            GTA5Keys.PC_NG_DECRYPT_TABLES != null && GTA5Keys.PC_NG_DECRYPT_TABLES.Length == 17 &&
            GTA5Keys.PC_LUT != null && GTA5Keys.PC_LUT.Length == 256;

        private static string BuildKeysSignature(string gtaPath, bool isGen9)
        {
            if (!string.IsNullOrWhiteSpace(gtaPath))
            {
                try { return Path.GetFullPath(gtaPath).TrimEnd('\\') + "|" + (isGen9 ? "gen9" : "gen8"); }
                catch { return gtaPath + "|" + (isGen9 ? "gen9" : "gen8"); }
            }
            return isGen9 ? "bundled|gen9" : "bundled|gen8";
        }

        private static string FindBundledAesKey()
        {
            var relatives = new[]
            {
                Path.Combine("archive-fix-cli", "gtav_aes_key.dat"),
                Path.Combine("onyx-rpf-utility", "keys", "gtav_aes_key.dat"),
                Path.Combine("keys", "gtav_aes_key.dat"),
                Path.Combine("PortableAssets", "gta-v-archive-fix-main", "Cryptokeys", "gtav_aes_key.dat"),
                Path.Combine("PortableAssets", "onyx-rpf-utility", "keys", "gtav_aes_key.dat"),
                Path.Combine("CODEWALKER-main", "PortableAssets", "onyx-rpf-utility", "keys", "gtav_aes_key.dat"),
            };
            var cursor = new DirectoryInfo(AppContext.BaseDirectory);
            while (cursor != null)
            {
                foreach (var rel in relatives)
                {
                    var candidate = Path.Combine(cursor.FullName, rel);
                    if (File.Exists(candidate)) return candidate;
                }
                cursor = cursor.Parent;
            }
            const string sourceDat = @"D:\Files\ArchiveFix\gtav_aes_key.dat";
            return File.Exists(sourceDat) ? sourceDat : null;
        }

        private static string FindBundledKeysDirectory()
        {
            static bool HasAllDecryptFiles(string dir) =>
                !string.IsNullOrWhiteSpace(dir) &&
                File.Exists(Path.Combine(dir, "gtav_aes_key.dat")) &&
                File.Exists(Path.Combine(dir, "gtav_ng_key.dat")) &&
                File.Exists(Path.Combine(dir, "gtav_ng_decrypt_tables.dat")) &&
                File.Exists(Path.Combine(dir, "gtav_hash_lut.dat"));

            var relatives = new[]
            {
                "archive-fix-cli",
                Path.Combine("onyx-rpf-utility", "keys"),
                "keys",
                Path.Combine("PortableAssets", "gta-v-archive-fix-main", "Cryptokeys"),
                Path.Combine("PortableAssets", "onyx-rpf-utility", "keys"),
                Path.Combine("CODEWALKER-main", "PortableAssets", "gta-v-archive-fix-main", "Cryptokeys"),
                Path.Combine("CODEWALKER-main", "PortableAssets", "onyx-rpf-utility", "keys"),
            };
            var cursor = new DirectoryInfo(AppContext.BaseDirectory);
            while (cursor != null)
            {
                foreach (var rel in relatives)
                {
                    var dir = Path.Combine(cursor.FullName, rel);
                    if (HasAllDecryptFiles(dir)) return dir;
                }
                cursor = cursor.Parent;
            }
            const string fallbackDir = @"D:\Files\ArchiveFix";
            return HasAllDecryptFiles(fallbackDir) ? fallbackDir : null;
        }

        private static bool TryLoadBundledKeyFiles(
            string dir,
            out byte[] aesKey,
            out byte[] flatNgKeys,
            out byte[] flatNgTables,
            out byte[] hashLut)
        {
            aesKey = null;
            flatNgKeys = null;
            flatNgTables = null;
            hashLut = null;
            try
            {
                aesKey = File.ReadAllBytes(Path.Combine(dir, "gtav_aes_key.dat"));
                flatNgKeys = File.ReadAllBytes(Path.Combine(dir, "gtav_ng_key.dat"));
                flatNgTables = File.ReadAllBytes(Path.Combine(dir, "gtav_ng_decrypt_tables.dat"));
                hashLut = File.ReadAllBytes(Path.Combine(dir, "gtav_hash_lut.dat"));
                return aesKey.Length == 32 &&
                       flatNgKeys.Length == 101 * 272 &&
                       flatNgTables.Length == 17 * 16 * 256 * 4 &&
                       hashLut.Length == 256;
            }
            catch
            {
                return false;
            }
        }

        private static bool ReadUtf8LenString(ReadOnlySpan<byte> span, ref int offset, out string value)
        {
            value = string.Empty;
            if (offset + 4 > span.Length) return false;
            var len = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4));
            offset += 4;
            if (len > int.MaxValue || offset + (int)len > span.Length) return false;
            value = Encoding.UTF8.GetString(span.Slice(offset, (int)len));
            offset += (int)len;
            return true;
        }

        private static RpfNode ParseBrowsePayload(byte[] data)
        {
            var span = data.AsSpan();
            var offset = 0;
            if (!ReadUtf8LenString(span, ref offset, out var rootName)) return null;
            if (!ReadUtf8LenString(span, ref offset, out var rootPath)) return null;
            if (offset + 9 > span.Length) return null;
            var rootSize = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(offset, 8));
            offset += 8;
            var rootHasChildren = span[offset++] != 0;

            var node = new RpfNode
            {
                Name = rootName,
                Path = rootPath,
                Type = "dir",
                Size = rootSize > long.MaxValue ? long.MaxValue : (long)rootSize,
                HasChildren = rootHasChildren,
                IsLoaded = true
            };

            if (offset + 4 > span.Length) return null;
            var dirCount = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4));
            offset += 4;
            node.Directories.Capacity = (int)Math.Min(dirCount, 65536u);
            for (uint i = 0; i < dirCount; i++)
            {
                if (!ReadUtf8LenString(span, ref offset, out var dName)) return null;
                if (!ReadUtf8LenString(span, ref offset, out var dPath)) return null;
                if (offset + 9 > span.Length) return null;
                var dSize = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(offset, 8));
                offset += 8;
                var dHasChildren = span[offset++] != 0;
                node.Directories.Add(new RpfNode
                {
                    Name = dName,
                    Path = dPath,
                    Type = "dir",
                    Size = dSize > long.MaxValue ? long.MaxValue : (long)dSize,
                    HasChildren = dHasChildren,
                    IsLoaded = false,
                    Parent = node
                });
            }

            if (offset + 4 > span.Length) return null;
            var fileCount = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4));
            offset += 4;
            node.Files.Capacity = (int)Math.Min(fileCount, 65536u);
            for (uint i = 0; i < fileCount; i++)
            {
                if (offset + 1 > span.Length) return null;
                var kind = span[offset++];
                if (!ReadUtf8LenString(span, ref offset, out var fName)) return null;
                if (!ReadUtf8LenString(span, ref offset, out var fPath)) return null;
                if (offset + 9 > span.Length) return null;
                var fSize = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(offset, 8));
                offset += 8;
                var fHasChildren = span[offset++] != 0;
                node.Files.Add(new RpfNode
                {
                    Name = fName,
                    Path = fPath,
                    Type = kind == 2 ? "rpf" : kind == 1 ? "resource" : "binary",
                    Size = fSize > long.MaxValue ? long.MaxValue : (long)fSize,
                    HasChildren = fHasChildren,
                    IsLoaded = false,
                    Parent = node
                });
            }

            if (!node.HasChildren) node.HasChildren = node.Directories.Count > 0 || node.Files.Count > 0;
            return node;
        }

        private static RpfArchiveInfo ParseInfoPayload(byte[] data)
        {
            var span = data.AsSpan();
            if (span.Length < 44) return null;
            var offset = 0;
            var fileSize = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(offset, 8)); offset += 8;
            var version = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4)); offset += 4;
            var entryCount = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4)); offset += 4;
            var fileCount = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4)); offset += 4;
            var folderCount = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4)); offset += 4;
            var resourceCount = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4)); offset += 4;
            offset += 4; // binaryCount
            var grandRpf = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4)); offset += 4;
            var grandFiles = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4)); offset += 4;
            var grandFolders = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4)); offset += 4;

            if (!ReadUtf8LenString(span, ref offset, out var name)) return null;
            if (!ReadUtf8LenString(span, ref offset, out var path)) return null;
            if (!ReadUtf8LenString(span, ref offset, out var encryption)) return null;

            return new RpfArchiveInfo
            {
                Name = name,
                Path = path,
                FileSize = fileSize,
                Version = version,
                Encryption = encryption,
                EntryCount = entryCount,
                FileCount = fileCount,
                FolderCount = folderCount,
                ResourceCount = resourceCount,
                GrandTotalRpf = grandRpf,
                GrandTotalFiles = grandFiles,
                GrandTotalFolders = grandFolders
            };
        }

        private static List<string> ParseStringListPayload(byte[] data)
        {
            var span = data.AsSpan();
            var offset = 0;
            if (offset + 4 > span.Length) return null;
            var count = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4));
            offset += 4;
            var list = new List<string>((int)Math.Min(count, 65536u));
            for (uint i = 0; i < count; i++)
            {
                if (!ReadUtf8LenString(span, ref offset, out var item)) return null;
                list.Add(item);
            }
            return list;
        }

        private static List<RpfSearchResult> ParseSearchResultsPayload(byte[] data)
        {
            var span = data.AsSpan();
            var offset = 0;
            if (offset + 4 > span.Length) return null;
            var count = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4));
            offset += 4;
            var list = new List<RpfSearchResult>((int)Math.Min(count, 131072u));
            for (uint i = 0; i < count; i++)
            {
                if (offset + 9 > span.Length) return null;
                var kind = span[offset++];
                var size = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(offset, 8));
                offset += 8;
                if (!ReadUtf8LenString(span, ref offset, out var name)) return null;
                if (!ReadUtf8LenString(span, ref offset, out var path)) return null;
                if (!ReadUtf8LenString(span, ref offset, out var archive)) return null;
                list.Add(new RpfSearchResult
                {
                    Type = kind == 0 ? "directory" : kind == 1 ? "resource" : "file",
                    Name = name,
                    Path = path,
                    Archive = archive,
                    Size = size > long.MaxValue ? long.MaxValue : (long)size
                });
            }
            return list;
        }

        internal static void EmitBatches(
            IReadOnlyList<RpfSearchResult> items,
            int batchSize,
            Action<IReadOnlyList<RpfSearchResult>> onBatch,
            CancellationToken cancellationToken)
        {
            if (onBatch == null || items == null || items.Count == 0) return;
            var chunk = batchSize <= 0 ? 64 : batchSize;
            var buffer = new List<RpfSearchResult>(chunk);
            for (var i = 0; i < items.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                buffer.Add(items[i]);
                if (buffer.Count >= chunk)
                {
                    onBatch(buffer);
                    buffer = new List<RpfSearchResult>(chunk);
                }
            }
            if (buffer.Count > 0) onBatch(buffer);
        }

        private static bool AllowRustTexture => IsAvailable && ExplorerSettings.Current.UseRustEngine && ExplorerSettings.Current.UseRustTextureCodec;
        private static bool AllowRustBinarySearch => IsAvailable && ExplorerSettings.Current.UseRustEngine && ExplorerSettings.Current.UseRustBinarySearch;
        private static bool AllowRustMesh => IsAvailable && ExplorerSettings.Current.UseRustEngine && ExplorerSettings.Current.UseRustMeshProc;
        private static bool AllowRustWrite => IsAvailable && ExplorerSettings.Current.UseRustEngine && ExplorerSettings.Current.UseRustRpfWrite;

        internal static bool TryDecodeTextureBgra(
            uint format,
            ReadOnlySpan<byte> src,
            int width,
            int height,
            byte[] dst)
        {
            if (!AllowRustTexture || src.IsEmpty || dst == null || width <= 0 || height <= 0) return false;
            var requiredDst = (long)width * height * 4L;
            if (dst.LongLength < requiredDst) return false;
            try
            {
                return rpf_native_decode_texture_bgra(
                    format,
                    ref MemoryMarshal.GetReference(src),
                    (UIntPtr)src.Length,
                    (uint)width,
                    (uint)height,
                    ref dst[0],
                    (UIntPtr)dst.Length) == NativeStatusOk;
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
            catch { return false; }
        }

        internal static bool TryResizeBgra(
            ReadOnlySpan<byte> src,
            int srcWidth,
            int srcHeight,
            byte[] dst,
            int dstWidth,
            int dstHeight)
        {
            if (!AllowRustTexture || src.IsEmpty || dst == null || srcWidth <= 0 || srcHeight <= 0 || dstWidth <= 0 || dstHeight <= 0) return false;
            if (src.Length < (long)srcWidth * srcHeight * 4L || dst.LongLength < (long)dstWidth * dstHeight * 4L) return false;
            try
            {
                return rpf_native_resize_bgra(
                    ref MemoryMarshal.GetReference(src),
                    (uint)srcWidth,
                    (uint)srcHeight,
                    ref dst[0],
                    (uint)dstWidth,
                    (uint)dstHeight) == NativeStatusOk;
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
            catch { return false; }
        }

        internal static bool TryBinarySearch(
            string rootPath,
            byte[] pattern,
            bool recursive,
            bool reverse,
            int limit,
            CancellationToken cancellationToken,
            out BinarySearchResult result)
        {
            result = null;
            if (!AllowRustBinarySearch || string.IsNullOrWhiteSpace(rootPath) || pattern == null || pattern.Length == 0 || limit <= 0)
                return false;
            if (!File.Exists(rootPath) && !Directory.Exists(rootPath))
                return false;

            var cancelPtr = Marshal.AllocHGlobal(1);
            Marshal.WriteByte(cancelPtr, 0);
            IntPtr outPtr = IntPtr.Zero;
            UIntPtr outLen = UIntPtr.Zero;
            try
            {
                using var registration = cancellationToken.Register(() => Marshal.WriteByte(cancelPtr, 1));
                var rc = rpf_native_binary_search(
                    rootPath,
                    ref pattern[0],
                    (UIntPtr)pattern.Length,
                    recursive ? (byte)1 : (byte)0,
                    reverse ? (byte)1 : (byte)0,
                    (uint)limit,
                    cancelPtr,
                    out outPtr,
                    out outLen);
                if (rc != NativeStatusOk || outPtr == IntPtr.Zero) return false;

                var byteLen = checked((int)outLen.ToUInt64());
                var managed = byteLen > 0 ? new byte[byteLen] : Array.Empty<byte>();
                if (byteLen > 0) Marshal.Copy(outPtr, managed, 0, byteLen);
                result = ParseBinarySearchPayload(managed);
                return result != null;
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
            catch { return false; }
            finally
            {
                if (outPtr != IntPtr.Zero && outLen != UIntPtr.Zero)
                {
                    try { rpf_native_free_buffer(outPtr, outLen); } catch { }
                }
                Marshal.FreeHGlobal(cancelPtr);
            }
        }

        private static BinarySearchResult ParseBinarySearchPayload(byte[] data)
        {
            if (data == null || data.Length < 21) return null;
            var span = data.AsSpan();
            var offset = 0;

            var totalCount = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(offset, 8)); offset += 8;
            var filesScanned = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4)); offset += 4;
            var errorCount = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4)); offset += 4;
            var canceled = span[offset++] != 0;

            if (offset + 4 > span.Length) return null;
            var matchCount = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4)); offset += 4;

            var result = new BinarySearchResult
            {
                Count = totalCount > long.MaxValue ? long.MaxValue : (long)totalCount,
                FilesScanned = filesScanned > int.MaxValue ? int.MaxValue : (int)filesScanned,
                ErrorCount = errorCount > int.MaxValue ? int.MaxValue : (int)errorCount,
                Canceled = canceled
            };

            for (uint i = 0; i < matchCount; i++)
            {
                if (!ReadUtf8LenString(span, ref offset, out var path)) return null;
                if (offset + 8 > span.Length) return null;
                var matchOffset = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(offset, 8));
                offset += 8;
                result.Lines.Add($"{path} : 0x{matchOffset:X8} ({matchOffset})");
            }

            if (offset + 4 > span.Length) return null;
            var errLen = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4)); offset += 4;
            for (uint i = 0; i < errLen; i++)
            {
                if (!ReadUtf8LenString(span, ref offset, out var errMsg)) return null;
                result.Errors.Add(errMsg);
            }

            return result;
        }

        internal static bool TryComputeSmoothNormals(Vector3[] positions, uint[] indices, out Vector3[] normals)
        {
            normals = null;
            if (!AllowRustMesh || positions == null || positions.Length == 0) return false;
            try
            {
                normals = new Vector3[positions.Length];
                var posFloats = MemoryMarshal.Cast<Vector3, float>(positions.AsSpan());
                var normFloats = MemoryMarshal.Cast<Vector3, float>(normals.AsSpan());
                uint emptyIdx = 0;
                ref uint idxRef = ref (indices != null && indices.Length > 0 ? ref indices[0] : ref emptyIdx);
                uint idxCount = indices != null ? (uint)indices.Length : 0u;

                var rc = rpf_native_compute_smooth_normals(
                    ref MemoryMarshal.GetReference(posFloats),
                    (uint)positions.Length,
                    ref idxRef,
                    idxCount,
                    ref MemoryMarshal.GetReference(normFloats));
                if (rc != NativeStatusOk)
                {
                    normals = null;
                    return false;
                }
                return true;
            }
            catch (DllNotFoundException) { normals = null; return false; }
            catch (EntryPointNotFoundException) { normals = null; return false; }
            catch { normals = null; return false; }
        }

        internal static bool TryPackVerticesAndBounds(
            Vector3[] positions,
            Vector3[] normals,
            Vector2[] uvs,
            NativeModelRenderer.NativeVertex[] verticesOut,
            out Vector3 min,
            out Vector3 max)
        {
            min = Vector3.Zero;
            max = Vector3.Zero;
            if (!AllowRustMesh || positions == null || positions.Length == 0 || verticesOut == null || verticesOut.Length < positions.Length)
                return false;
            try
            {
                var posFloats = MemoryMarshal.Cast<Vector3, float>(positions.AsSpan());
                float dummyNorm = 0f;
                ref float normRef = ref (normals != null && normals.Length > 0
                    ? ref MemoryMarshal.GetReference(MemoryMarshal.Cast<Vector3, float>(normals.AsSpan()))
                    : ref dummyNorm);
                float dummyUv = 0f;
                ref float uvRef = ref (uvs != null && uvs.Length > 0
                    ? ref MemoryMarshal.GetReference(MemoryMarshal.Cast<Vector2, float>(uvs.AsSpan()))
                    : ref dummyUv);

                var interleavedFloats = MemoryMarshal.Cast<NativeModelRenderer.NativeVertex, float>(verticesOut.AsSpan());
                Span<float> minArr = stackalloc float[3];
                Span<float> maxArr = stackalloc float[3];

                var rc = rpf_native_pack_vertices_and_bounds(
                    ref MemoryMarshal.GetReference(posFloats),
                    ref normRef,
                    normals != null ? (uint)normals.Length : 0u,
                    ref uvRef,
                    uvs != null ? (uint)uvs.Length : 0u,
                    (uint)positions.Length,
                    ref MemoryMarshal.GetReference(interleavedFloats),
                    ref minArr[0],
                    ref maxArr[0]);
                if (rc != NativeStatusOk) return false;

                min = new Vector3(minArr[0], minArr[1], minArr[2]);
                max = new Vector3(maxArr[0], maxArr[1], maxArr[2]);
                return true;
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
            catch { return false; }
        }

        private delegate int NativeWriteBufferCall(out IntPtr outPtr, out UIntPtr outLen);

        private static bool InvokeNativeWrite(
            NativeWriteBufferCall call,
            CancellationToken cancellationToken,
            out byte[] payload,
            out int status,
            out string error,
            bool reportCommittedResult = false,
            bool explicitRecovery = false)
        {
            payload = Array.Empty<byte>();
            error = null;
            status = NativeStatusFailed;
            if (!(explicitRecovery ? IsAvailable : AllowRustWrite))
            {
                status = NativeStatusFallbackRequired;
                return false;
            }

            TryEnsureKeysLoaded(ExplorerSettings.Current?.GtaPath, ExplorerSettings.Current?.GtaGen9 == true, out _);

            IntPtr ptr = IntPtr.Zero;
            UIntPtr len = UIntPtr.Zero;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                status = call(out ptr, out len);
                if (status == NativeStatusCancelled || (cancellationToken.IsCancellationRequested &&
                    !(reportCommittedResult && status == NativeStatusOk)))
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                var byteLen = checked((int)len.ToUInt64());
                var managed = byteLen > 0 && ptr != IntPtr.Zero ? new byte[byteLen] : Array.Empty<byte>();
                if (byteLen > 0) Marshal.Copy(ptr, managed, 0, byteLen);

                if (status == NativeStatusOk)
                {
                    payload = managed;
                    return true;
                }

                if (status == NativeStatusKeysRequired)
                {
                    status = NativeStatusFallbackRequired;
                    error = null;
                    return false;
                }

                error = managed.Length > 0 ? Encoding.UTF8.GetString(managed) : null;
                return false;
            }
            catch (OperationCanceledException) { throw; }
            catch (DllNotFoundException)
            {
                status = NativeStatusFallbackRequired;
                error = null;
                return false;
            }
            catch (EntryPointNotFoundException)
            {
                status = NativeStatusFallbackRequired;
                error = null;
                return false;
            }
            finally
            {
                if (ptr != IntPtr.Zero && len != UIntPtr.Zero)
                {
                    try { rpf_native_free_buffer(ptr, len); } catch { }
                }
            }
        }

        internal static bool TryRpfCreate(string outputPath, out int status, out string error)
        {
            error = null;
            if (!AllowRustWrite || string.IsNullOrWhiteSpace(outputPath))
            {
                status = NativeStatusFallbackRequired;
                return false;
            }
            try
            {
                status = rpf_native_rpf_create(outputPath);
                if (status == NativeStatusOk) return true;
                error = status == NativeStatusFailed ? $"Cannot create RPF archive at '{outputPath}'." : null;
                return false;
            }
            catch (DllNotFoundException) { status = NativeStatusFallbackRequired; return false; }
            catch (EntryPointNotFoundException) { status = NativeStatusFallbackRequired; return false; }
        }

        internal static int RecoverArchive(string archivePath, CancellationToken token)
        {
            var cancelFlag = Marshal.AllocHGlobal(1);
            try
            {
                Marshal.WriteByte(cancelFlag, 0);
                using var registration = token.Register(() => Marshal.WriteByte(cancelFlag, 1));
                if (!InvokeNativeWrite(
                    (out IntPtr ptr, out UIntPtr len) => rpf_native_rpf_recover(archivePath, cancelFlag, out ptr, out len),
                    token, out var data, out var status, out var error, explicitRecovery: true))
                {
                    throw new InvalidDataException(error ?? $"Встроенное восстановление RPF недоступно (код {status}).");
                }
                return BinaryPrimitives.ReadInt32LittleEndian(data);
            }
            finally { Marshal.FreeHGlobal(cancelFlag); }
        }

        internal static bool TryRpfDefragment(
            string archivePath,
            CancellationToken cancellationToken,
            out int status,
            out long origLen,
            out long newLen,
            out long filesWritten,
            out string[] preservedNested,
            out string error)
        {
            origLen = 0; newLen = 0; filesWritten = 0;
            preservedNested = Array.Empty<string>();
            if (!IsAvailable || string.IsNullOrWhiteSpace(archivePath))
            {
                status = NativeStatusFallbackRequired;
                error = null;
                return false;
            }
            var cancelPtr = Marshal.AllocHGlobal(1);
            Marshal.WriteByte(cancelPtr, 0);
            try
            {
                using var reg = cancellationToken.Register(() => Marshal.WriteByte(cancelPtr, 1));
                if (!InvokeNativeWrite(
                    (out IntPtr ptr, out UIntPtr len) => rpf_native_rpf_defragment(archivePath, cancelPtr, out ptr, out len),
                    cancellationToken,
                    out var data,
                    out status,
                    out error))
                {
                    return false;
                }
                if (data.Length < 24)
                {
                    status = NativeStatusFallbackRequired;
                    return false;
                }
                origLen = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(0, 8)));
                newLen = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(8, 8)));
                filesWritten = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(16, 8)));
                preservedNested = Encoding.UTF8.GetString(data.AsSpan(24)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(cancelPtr);
            }
        }

        internal static bool TryRpfMkdir(string archivePath, string folderPath, string name, CancellationToken ct, out int status, out string error) =>
            InvokeNativeWrite(
                (out IntPtr ptr, out UIntPtr len) => rpf_native_rpf_mkdir(archivePath, folderPath ?? string.Empty, name, out ptr, out len),
                ct,
                out _,
                out status,
                out error);

        internal static bool TryRpfRename(string archivePath, string entryPath, string newName, CancellationToken ct, out int status, out string error) =>
            InvokeNativeWrite(
                (out IntPtr ptr, out UIntPtr len) => rpf_native_rpf_rename(archivePath, entryPath, newName, out ptr, out len),
                ct,
                out _,
                out status,
                out error);

        internal static bool TryRpfDeleteMany(string archivePath, IEnumerable<string> entryPaths, CancellationToken ct, out int status, out int deletedCount, out string error)
        {
            deletedCount = 0;
            var joined = entryPaths != null ? string.Join("\n", entryPaths) : string.Empty;
            if (string.IsNullOrWhiteSpace(joined))
            {
                status = NativeStatusUsage;
                error = "No entry paths provided.";
                return false;
            }
            ct.ThrowIfCancellationRequested();
            var cancelFlag = Marshal.AllocHGlobal(1);
            try
            {
                Marshal.WriteByte(cancelFlag, 0);
                using var registration = ct.Register(() => Marshal.WriteByte(cancelFlag, 1));
                if (!InvokeNativeWrite(
                    (out IntPtr ptr, out UIntPtr len) => rpf_native_rpf_delete_cancellable(archivePath, joined, cancelFlag, out ptr, out len),
                    ct, out var data, out status, out error, reportCommittedResult: true))
                {
                    return false;
                }
                deletedCount = data.Length >= 4 ? (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0, 4)) : 0;
                return true;
            }
            finally { Marshal.FreeHGlobal(cancelFlag); }
        }

        internal static bool TryRpfMoveMany(string source, string destination, string folder,
            IReadOnlyList<string> entries, byte conflictMode, CancellationToken token,
            out int status, out int moved, out int skipped, out string error)
        {
            moved = 0;
            skipped = 0;
            var joined = string.Join("\n", entries);
            token.ThrowIfCancellationRequested();
            var cancel = Marshal.AllocHGlobal(1);
            try
            {
                Marshal.WriteByte(cancel, 0);
                using var registration = token.Register(() => Marshal.WriteByte(cancel, 1));
                if (!InvokeNativeWrite(
                    (out IntPtr ptr, out UIntPtr len) =>
                        rpf_native_rpf_move_many(source, destination, folder, joined, conflictMode, cancel, out ptr, out len),
                    token, out var data, out status, out error, reportCommittedResult: true))
                    return false;
                if (data.Length != 8) throw new InvalidDataException("Invalid Rust RPF batch move response.");
                moved = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0, 4));
                skipped = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4, 4));
                return true;
            }
            finally { Marshal.FreeHGlobal(cancel); }
        }

        internal static bool TryRpfImportMany(
            string archivePath,
            string folderPath,
            IEnumerable<string> sources,
            string conflict,
            CancellationToken ct,
            out int status,
            out int importedCount,
            out int skippedCount,
            out long importedBytes,
            out string error)
        {
            importedCount = 0; skippedCount = 0; importedBytes = 0;
            var joined = sources != null ? string.Join("\n", sources) : string.Empty;
            if (!IsAvailable || string.IsNullOrWhiteSpace(joined))
            {
                status = NativeStatusFallbackRequired;
                error = null;
                return false;
            }
            byte mode = string.Equals(conflict, "skip", StringComparison.OrdinalIgnoreCase) ? (byte)1
                : string.Equals(conflict, "error", StringComparison.OrdinalIgnoreCase) ? (byte)2
                : (byte)0;

            var cancelPtr = Marshal.AllocHGlobal(1);
            Marshal.WriteByte(cancelPtr, 0);
            try
            {
                using var reg = ct.Register(() => Marshal.WriteByte(cancelPtr, 1));
                if (!InvokeNativeWrite(
                    (out IntPtr ptr, out UIntPtr len) => rpf_native_rpf_import(archivePath, folderPath ?? string.Empty, joined, mode, cancelPtr, out ptr, out len),
                    ct,
                    out var data,
                    out status,
                    out error))
                {
                    return false;
                }
                if (data.Length < 16)
                {
                    status = NativeStatusFallbackRequired;
                    return false;
                }
                importedCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0, 4));
                skippedCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4, 4));
                importedBytes = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(8, 8)));
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(cancelPtr);
            }
        }

        internal static bool TryRpfReplace(
            string archivePath,
            string entryPath,
            string sourceFile,
            CancellationToken ct,
            out int status,
            out string error)
        {
            if (!IsAvailable || string.IsNullOrWhiteSpace(archivePath) || string.IsNullOrWhiteSpace(entryPath) || string.IsNullOrWhiteSpace(sourceFile))
            {
                status = NativeStatusFallbackRequired;
                error = null;
                return false;
            }
            var cancelPtr = Marshal.AllocHGlobal(1);
            Marshal.WriteByte(cancelPtr, 0);
            try
            {
                using var reg = ct.Register(() => Marshal.WriteByte(cancelPtr, 1));
                return InvokeNativeWrite(
                    (out IntPtr ptr, out UIntPtr len) => rpf_native_rpf_replace(archivePath, entryPath, sourceFile, cancelPtr, out ptr, out len),
                    ct,
                    out _,
                    out status,
                    out error);
            }
            finally
            {
                Marshal.FreeHGlobal(cancelPtr);
            }
        }

        internal static bool TryNativeArchiveFullFix(
            string archivePath,
            CancellationToken token,
            out int scanned,
            out int fixedCount,
            out int alreadyEncrypted,
            out string error)
        {
            scanned = 0;
            fixedCount = 0;
            alreadyEncrypted = 0;
            error = null;
            if (!IsAvailable || !(ExplorerSettings.Current?.UseRustEngine ?? true) || string.IsNullOrWhiteSpace(archivePath))
            {
                return false;
            }
            try
            {
                (scanned, fixedCount, alreadyEncrypted) = NativeArchiveFix.FixCancellable(archivePath, token);
                return true;
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
            catch (IOException ex) { error = ex.Message; return false; }
        }

        internal static bool TryEncodeTextureBgra(
            uint format,
            ReadOnlySpan<byte> srcBgra,
            int width,
            int height,
            byte[] dst)
        {
            if (!AllowRustTexture || srcBgra.IsEmpty || dst == null || width <= 0 || height <= 0) return false;
            if (srcBgra.Length < (long)width * height * 4L) return false;
            try
            {
                return rpf_native_encode_texture_bgra(
                    format,
                    ref MemoryMarshal.GetReference(srcBgra),
                    (uint)width,
                    (uint)height,
                    ref dst[0],
                    (UIntPtr)dst.Length) == NativeStatusOk;
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
            catch { return false; }
        }

        internal static bool TryEncodeMipChainBgra(
            uint format,
            ReadOnlySpan<byte> srcBgra,
            int width,
            int height,
            int maxMips,
            out byte[] payload,
            out int actualLevels)
        {
            payload = null;
            actualLevels = 0;
            if (!AllowRustTexture || srcBgra.IsEmpty || width <= 0 || height <= 0 || maxMips <= 0) return false;
            if (srcBgra.Length < (long)width * height * 4L) return false;

            IntPtr ptr = IntPtr.Zero;
            UIntPtr len = UIntPtr.Zero;
            try
            {
                var rc = rpf_native_encode_mip_chain_bgra(
                    format,
                    ref MemoryMarshal.GetReference(srcBgra),
                    (uint)width,
                    (uint)height,
                    (uint)maxMips,
                    out ptr,
                    out len,
                    out var levels);
                if (rc != NativeStatusOk || ptr == IntPtr.Zero) return false;
                var byteLen = checked((int)len.ToUInt64());
                payload = byteLen > 0 ? new byte[byteLen] : Array.Empty<byte>();
                if (byteLen > 0) Marshal.Copy(ptr, payload, 0, byteLen);
                actualLevels = (int)levels;
                return true;
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
            catch { return false; }
            finally
            {
                if (ptr != IntPtr.Zero && len != UIntPtr.Zero)
                {
                    try { rpf_native_free_buffer(ptr, len); } catch { }
                }
            }
        }
    }
}
