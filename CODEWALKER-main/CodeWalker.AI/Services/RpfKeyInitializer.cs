// CodeWalker.AI/Services/RpfKeyInitializer.cs
using CodeWalker.GameFiles;
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace CodeWalker.AI.Services
{
    /// <summary>
    /// Thread-safe loader for GTA V AES/NG decryption keys used by CodeWalker.Core.
    /// Mirrors CodeWalker.CLI KeyLoader resolution order without duplicating key material.
    /// </summary>
    public static class RpfKeyInitializer
    {
        private static readonly object Sync = new object();
        private static string loadedSignature;
        private static string loadedSource;

        public static bool AreKeysLoaded =>
            GTA5Keys.PC_AES_KEY != null &&
            GTA5Keys.PC_NG_KEYS != null &&
            GTA5Keys.PC_NG_DECRYPT_TABLES != null;

        public static string LoadedSource => loadedSource;

        public static bool EnsureLoaded(string gtaPath, bool isGen9, out string source, out string error)
        {
            lock (Sync)
            {
                var sig = (gtaPath?.Trim() ?? string.Empty) + "|" + (isGen9 ? "1" : "0");
                if (AreKeysLoaded && string.Equals(loadedSignature, sig, StringComparison.OrdinalIgnoreCase))
                {
                    source = loadedSource ?? "cached";
                    error = null;
                    return true;
                }

                // A caller without a GTA folder (e.g. a service created before the GUI passed its settings) must not
                // swap the process-wide keys loaded from GTA5.exe / GTA5_Enhanced.exe for the bundled legacy ones
                // while other threads are decrypting archives with them.
                if (AreKeysLoaded && string.IsNullOrWhiteSpace(gtaPath) && loadedSignature != null)
                {
                    if (isGen9) RpfManager.IsGen9 = true;
                    source = loadedSource ?? "cached";
                    error = null;
                    return true;
                }

                if (TryLoadInternal(gtaPath, isGen9, out source, out error))
                {
                    loadedSignature = sig;
                    loadedSource = source;
                    return true;
                }

                return false;
            }
        }

        private static bool TryLoadInternal(string gtaPath, bool isGen9, out string source, out string error)
        {
            source = null;
            error = null;
            string gtaError = null;

            if (!string.IsNullOrWhiteSpace(gtaPath) && Directory.Exists(gtaPath))
            {
                var hasLegacy = File.Exists(Path.Combine(gtaPath, "GTA5.exe"));
                var hasEnhanced = File.Exists(Path.Combine(gtaPath, "GTA5_Enhanced.exe"));
                if (hasLegacy || hasEnhanced)
                {
                    // Never ask for an exe that is not there (GtaGen9=true on a Legacy folder used to throw
                    // FileNotFoundException and never fall back to the bundled keys).
                    var useEnhanced = hasEnhanced && (isGen9 || !hasLegacy);
                    var snapshot = KeySnapshot.Capture();
                    try
                    {
                        GTA5Keys.LoadFromPath(gtaPath, useEnhanced, null);
                        if (AreKeysLoaded)
                        {
                            RpfManager.IsGen9 = useEnhanced;
                            if (GTA5Keys.PC_LUT != null) GTA5Hash.LUT = GTA5Keys.PC_LUT;
                            source = "gta:" + gtaPath;
                            return true;
                        }
                        gtaError = "the AES key was not found in " + (useEnhanced ? "GTA5_Enhanced.exe" : "GTA5.exe");
                    }
                    catch (Exception ex)
                    {
                        gtaError = ex.Message;
                    }
                    // A patched/stub exe nulls PC_AES_KEY half-way through UseMagicData: put back the keys other
                    // threads may be decrypting with, then try the bundled key files below.
                    snapshot.Restore();
                }
            }

            try
            {
                var bundledDir = FindBundledKeysDirectory();
                if (bundledDir != null && TryLoadFromBundledDatFiles(bundledDir))
                {
                    // Keep resource parsing in step with the requested game generation (GTA V Enhanced resources
                    // use Gen9 layouts, e.g. YTD version 5); previously only the GTA-folder branch set this.
                    RpfManager.IsGen9 = isGen9;
                    source = "bundled-dat:" + bundledDir;
                    return true;
                }

                var aesKeyPath = FindBundledAesKey();
                if (aesKeyPath != null)
                {
                    var snapshot = KeySnapshot.Capture();
                    var b64 = Convert.ToBase64String(File.ReadAllBytes(aesKeyPath));
                    GTA5Keys.LoadFromPath(string.Empty, false, b64);
                    if (AreKeysLoaded)
                    {
                        RpfManager.IsGen9 = isGen9;
                        source = "bundled-aes:" + aesKeyPath;
                        return true;
                    }
                    snapshot.Restore();
                }
            }
            catch (Exception ex)
            {
                error = "Failed to load GTA V keys: " + ex.Message + (gtaError != null ? " (GTA folder: " + gtaError + ")" : string.Empty);
                return false;
            }

            error = gtaError != null
                ? "Failed to load GTA V keys from the GTA folder (" + gtaError + ") and no bundled keys were found."
                : "GTA V decryption keys not found (OPEN archives still work without keys).";
            return false;
        }

        private readonly struct KeySnapshot
        {
            private readonly byte[] aes;
            private readonly byte[][] ngKeys;
            private readonly uint[][][] ngTables;
            private readonly byte[] lut;

            private KeySnapshot(byte[] aes, byte[][] ngKeys, uint[][][] ngTables, byte[] lut)
            {
                this.aes = aes;
                this.ngKeys = ngKeys;
                this.ngTables = ngTables;
                this.lut = lut;
            }

            public static KeySnapshot Capture() =>
                new KeySnapshot(GTA5Keys.PC_AES_KEY, GTA5Keys.PC_NG_KEYS, GTA5Keys.PC_NG_DECRYPT_TABLES, GTA5Keys.PC_LUT);

            public void Restore()
            {
                GTA5Keys.PC_AES_KEY = aes;
                GTA5Keys.PC_NG_KEYS = ngKeys;
                GTA5Keys.PC_NG_DECRYPT_TABLES = ngTables;
                GTA5Keys.PC_LUT = lut;
                if (lut != null) GTA5Hash.LUT = lut;
            }
        }

        [DllImport("rpf_native", CallingConvention = CallingConvention.Cdecl)]
        private static extern int rpf_native_set_keys(
            byte[] aesKey, UIntPtr aesLen,
            byte[] ngKeys, UIntPtr ngKeysLen,
            byte[] ngTables, UIntPtr ngTablesLen,
            byte[] hashLut, UIntPtr hashLutLen);

        [DllImport("rpf_native", CallingConvention = CallingConvention.Cdecl)]
        private static extern int rpf_native_has_keys();

        /// <summary>
        /// Native ArchiveFix has to DECRYPT every NG/AES nested archive it recurses into. Its Cryptokeys folder
        /// normally only holds the encrypt tables, and only the GUI's RpfNativeBridge used to hand the managed
        /// keys to rpf_native.dll, so in the STDIO MCP host (and any process that never browsed natively)
        /// ArchiveFix failed on the first NG sibling archive. Pushes the loaded managed keys once per process.
        /// </summary>
        public static void EnsureNativeKeys()
        {
            lock (Sync)
            {
                try
                {
                    if (rpf_native_has_keys() == 1) return;
                    if (!AreKeysLoaded || GTA5Keys.PC_LUT == null) return;

                    var aes = GTA5Keys.PC_AES_KEY;
                    var ngKeys = GTA5Keys.PC_NG_KEYS;
                    var tables = GTA5Keys.PC_NG_DECRYPT_TABLES;
                    if (aes.Length != 32 || ngKeys.Length < 101 || tables.Length < 17) return;

                    var flatNgKeys = new byte[101 * 272];
                    for (var i = 0; i < 101; i++)
                        Buffer.BlockCopy(ngKeys[i], 0, flatNgKeys, i * 272, 272);

                    var flatTables = new byte[17 * 16 * 256 * 4];
                    var offset = 0;
                    for (var round = 0; round < 17; round++)
                    {
                        for (var table = 0; table < 16; table++)
                        {
                            Buffer.BlockCopy(tables[round][table], 0, flatTables, offset, 256 * 4);
                            offset += 256 * 4;
                        }
                    }

                    var lut = GTA5Keys.PC_LUT;
                    rpf_native_set_keys(
                        aes, (UIntPtr)aes.Length,
                        flatNgKeys, (UIntPtr)flatNgKeys.Length,
                        flatTables, (UIntPtr)flatTables.Length,
                        lut, (UIntPtr)lut.Length);
                }
                catch (DllNotFoundException)
                {
                }
                catch (EntryPointNotFoundException)
                {
                }
                catch (BadImageFormatException)
                {
                }
            }
        }

        private static string FindBundledKeysDirectory()
        {
            var relatives = new[]
            {
                "Keys",
                "keys",
                Path.Combine("onyx-rpf-utility", "keys"),
                Path.Combine("PortableAssets", "gta-v-archive-fix-main", "Cryptokeys"),
                Path.Combine("PortableAssets", "onyx-rpf-utility", "keys"),
                Path.Combine("CODEWALKER-main", "PortableAssets", "gta-v-archive-fix-main", "Cryptokeys"),
                Path.Combine("CODEWALKER-main", "PortableAssets", "onyx-rpf-utility", "keys")
            };

            for (var cursor = new DirectoryInfo(AppContext.BaseDirectory); cursor != null; cursor = cursor.Parent)
            {
                foreach (var rel in relatives)
                {
                    var dir = Path.Combine(cursor.FullName, rel);
                    if (File.Exists(Path.Combine(dir, "gtav_aes_key.dat")) &&
                        File.Exists(Path.Combine(dir, "gtav_ng_key.dat")) &&
                        File.Exists(Path.Combine(dir, "gtav_ng_decrypt_tables.dat")) &&
                        File.Exists(Path.Combine(dir, "gtav_hash_lut.dat")))
                    {
                        return dir;
                    }
                }
            }
            return null;
        }

        private static bool TryLoadFromBundledDatFiles(string directory)
        {
            var aes = File.ReadAllBytes(Path.Combine(directory, "gtav_aes_key.dat"));
            if (aes.Length != 32) return false;

            var b64 = Convert.ToBase64String(aes);
            GTA5Keys.LoadFromPath(string.Empty, false, b64);
            return AreKeysLoaded;
        }

        private static string FindBundledAesKey()
        {
            var relatives = new[]
            {
                Path.Combine("Keys", "gtav_aes_key.dat"),
                Path.Combine("keys", "gtav_aes_key.dat"),
                Path.Combine("onyx-rpf-utility", "keys", "gtav_aes_key.dat"),
                Path.Combine("PortableAssets", "gta-v-archive-fix-main", "Cryptokeys", "gtav_aes_key.dat"),
                Path.Combine("PortableAssets", "onyx-rpf-utility", "keys", "gtav_aes_key.dat"),
                Path.Combine("CODEWALKER-main", "PortableAssets", "gta-v-archive-fix-main", "Cryptokeys", "gtav_aes_key.dat")
            };

            for (var cursor = new DirectoryInfo(AppContext.BaseDirectory); cursor != null; cursor = cursor.Parent)
            {
                foreach (var rel in relatives)
                {
                    var candidate = Path.Combine(cursor.FullName, rel);
                    if (File.Exists(candidate)) return candidate;
                }
            }
            return null;
        }
    }
}
