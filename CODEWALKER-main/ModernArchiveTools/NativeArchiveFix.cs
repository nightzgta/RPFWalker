using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace CodeWalker.ModernArchiveTools
{
    internal static class NativeArchiveFix
    {
        private const string DllName = "rpf_native";

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern int rpf_native_archive_fix_full(
            string archivePath, string dataDirectory, out int scanned, out int fixedCount,
            out int alreadyEncrypted, out IntPtr errorPointer, out UIntPtr errorLength);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private static extern int rpf_native_archive_fix_full_cancellable(
            string archivePath, string dataDirectory, IntPtr cancel, out int scanned, out int fixedCount,
            out int alreadyEncrypted, out IntPtr errorPointer, out UIntPtr errorLength);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void rpf_native_free_buffer(IntPtr pointer, UIntPtr length);

        internal static (int Scanned, int Fixed, int AlreadyEncrypted) Fix(string archivePath)
        {
            var dataDirectory = FindDataDirectory()
                ?? throw new FileNotFoundException("ArchiveFix encryption tables were not found.");
            var result = rpf_native_archive_fix_full(archivePath, dataDirectory, out var scanned,
                out var fixedCount, out var alreadyEncrypted, out var pointer, out var length);
            return ReadResult(result, scanned, fixedCount, alreadyEncrypted, pointer, length, CancellationToken.None);
        }

        internal static (int Scanned, int Fixed, int AlreadyEncrypted) FixCancellable(string archivePath, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var dataDirectory = FindDataDirectory()
                ?? throw new FileNotFoundException("ArchiveFix encryption tables were not found.");
            var cancel = Marshal.AllocHGlobal(1);
            try
            {
                Marshal.WriteByte(cancel, 0);
                using var registration = token.Register(() => Marshal.WriteByte(cancel, 1));
                var result = rpf_native_archive_fix_full_cancellable(archivePath, dataDirectory, cancel, out var scanned,
                    out var fixedCount, out var alreadyEncrypted, out var pointer, out var length);
                return ReadResult(result, scanned, fixedCount, alreadyEncrypted, pointer, length, token);
            }
            finally { Marshal.FreeHGlobal(cancel); }
        }

        private static (int Scanned, int Fixed, int AlreadyEncrypted) ReadResult(
            int result, int scanned, int fixedCount, int alreadyEncrypted, IntPtr pointer, UIntPtr length, CancellationToken token)
        {
            try
            {
                if (result == 0) return (scanned, fixedCount, alreadyEncrypted);
                if (result == 5) throw new OperationCanceledException(token);
                var detail = pointer == IntPtr.Zero
                    ? null
                    : Marshal.PtrToStringUTF8(pointer, checked((int)length.ToUInt64()));
                throw new InvalidDataException(detail ?? $"Native ArchiveFix failed with status {result}.");
            }
            finally
            {
                if (pointer != IntPtr.Zero) rpf_native_free_buffer(pointer, length);
            }
        }

        internal static string FindDataDirectory()
        {
            var relatives = new[]
            {
                "Keys",
                "keys",
                Path.Combine("onyx-rpf-utility", "keys"),
                "archive-fix-cli",
                Path.Combine("PortableAssets", "gta-v-archive-fix-main", "Cryptokeys"),
                Path.Combine("PortableAssets", "onyx-rpf-utility", "keys"),
                Path.Combine("CODEWALKER-main", "PortableAssets", "gta-v-archive-fix-main", "Cryptokeys")
            };
            static bool HasTables(string path) =>
                File.Exists(Path.Combine(path, "gtav_ng_key.dat")) &&
                File.Exists(Path.Combine(path, "gtav_hash_lut.dat")) &&
                File.Exists(Path.Combine(path, "gtav_ng_encrypt_tables.dat")) &&
                File.Exists(Path.Combine(path, "gtav_ng_encrypt_luts.dat"));

            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            {
                foreach (var relative in relatives)
                {
                    var path = Path.Combine(directory.FullName, relative);
                    if (HasTables(path)) return path;
                }
            }
            return null;
        }
    }
}
