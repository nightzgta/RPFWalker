using CodeWalker.GameFiles;
using System;
using System.IO;

namespace CodeWalker.Cli
{
    /// <summary>
    /// Резолвит и загружает ключи расшифровки GTA V для CodeWalker.Core.
    /// Приоритет: --key (base64 AES) → --gta (папка с gta5.exe) → bundled gtav_aes_key.dat.
    /// NG-таблицы/LUT восстанавливаются из встроенного Resources.magic внутри Core.
    /// </summary>
    internal static class KeyLoader
    {
        private static string loadedSignature;

        public static bool EnsureLoaded(CliOptions o, out string error, out string source)
        {
            var signature = BuildSignature(o);
            if (GTA5Keys.PC_AES_KEY != null &&
                GTA5Keys.PC_NG_KEYS != null &&
                GTA5Keys.PC_NG_DECRYPT_TABLES != null &&
                string.Equals(loadedSignature, signature, StringComparison.OrdinalIgnoreCase))
            {
                error = null;
                source = "cached";
                return true;
            }

            if (TryLoad(o ?? new CliOptions(), out error, out source))
            {
                loadedSignature = signature;
                return true;
            }

            loadedSignature = null;
            return false;
        }

        private static string BuildSignature(CliOptions o)
        {
            return (o?.Key?.Trim() ?? string.Empty) + "|" +
                   (o?.Gta?.Trim() ?? string.Empty) + "|" +
                   (o?.Gen9 == true ? "1" : "0");
        }

        public static bool TryLoad(CliOptions o, out string error, out string source)
        {
            error = null;
            source = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(o.Key))
                {
                    GTA5Keys.LoadFromPath(string.Empty, o.Gen9, o.Key.Trim());
                    source = "--key";
                    return true;
                }

                if (!string.IsNullOrWhiteSpace(o.Gta))
                {
                    if (!Directory.Exists(o.Gta))
                    {
                        error = "GTA folder not found: " + o.Gta;
                        return false;
                    }
                    GTA5Keys.LoadFromPath(o.Gta, o.Gen9, null);
                    source = "--gta";
                    return true;
                }

                var bundledDir = FindBundledKeysDirectory();
                if (bundledDir != null && TryLoadFromBundledDatFiles(bundledDir))
                {
                    source = "bundled-dat:" + bundledDir;
                    return true;
                }

                var bundled = FindBundledAesKey();
                if (bundled != null)
                {
                    var b64 = Convert.ToBase64String(File.ReadAllBytes(bundled));
                    GTA5Keys.LoadFromPath(string.Empty, false, b64);
                    source = "bundled:" + bundled;
                    return true;
                }

                error = "No decryption keys found. Provide --key <base64> or --gta <folder>, " +
                        "or place gtav_aes_key.dat under a bundled onyx-rpf-utility/keys folder.";
                return false;
            }
            catch (Exception ex)
            {
                error = "Failed to load keys: " + ex.Message;
                return false;
            }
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

            var cursor = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (cursor != null)
            {
                foreach (var rel in relatives)
                {
                    var candidate = Path.Combine(cursor.FullName, rel);
                    if (File.Exists(candidate)) return candidate;
                }
                cursor = cursor.Parent;
            }

            return null;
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

            var cursor = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (cursor != null)
            {
                foreach (var rel in relatives)
                {
                    var candidate = Path.Combine(cursor.FullName, rel);
                    if (HasAllDecryptFiles(candidate)) return candidate;
                }
                cursor = cursor.Parent;
            }

            const string fallback = @"D:\Files\ArchiveFix";
            return HasAllDecryptFiles(fallback) ? fallback : null;
        }

        private static bool TryLoadFromBundledDatFiles(string dir)
        {
            try
            {
                var aesKey = File.ReadAllBytes(Path.Combine(dir, "gtav_aes_key.dat"));
                var flatNgKeys = File.ReadAllBytes(Path.Combine(dir, "gtav_ng_key.dat"));
                var flatNgTables = File.ReadAllBytes(Path.Combine(dir, "gtav_ng_decrypt_tables.dat"));
                var hashLut = File.ReadAllBytes(Path.Combine(dir, "gtav_hash_lut.dat"));
                if (aesKey.Length != 32 ||
                    flatNgKeys.Length != 101 * 272 ||
                    flatNgTables.Length != 17 * 16 * 256 * 4 ||
                    hashLut.Length != 256)
                {
                    return false;
                }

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
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
