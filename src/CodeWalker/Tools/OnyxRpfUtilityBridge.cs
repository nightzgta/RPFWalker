using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;

namespace CodeWalker.Tools
{
    internal sealed class OnyxProtectionAnalysisResult
    {
        public bool IsProtected { get; set; }
        public string ProtectionType { get; set; }
        public string ProtectionTypeName { get; set; }
        public List<string> LogMessages { get; } = new List<string>();
        public List<string> InvalidDirectoryNames { get; } = new List<string>();
        public List<string> InvalidFileNames { get; } = new List<string>();
    }

    internal static class OnyxRpfUtilityBridge
    {
        private static readonly object SyncRoot = new object();
        private static Assembly onyxAssembly;
        private static string onyxRoot;
        private static bool resolveHookInstalled;

        public static bool IsAvailable(out string reason)
        {
            try
            {
                var root = ResolveOnyxRoot();
                var exePath = Path.Combine(root, "ONYX RPF UTILITY.exe");
                var keysPath = Path.Combine(root, "keys", "gtav_aes_key.dat");
                var lockPath = Path.Combine(root, "lock1337");
                var libPath = Path.Combine(root, "lib");

                if (!File.Exists(exePath))
                {
                    reason = "ONYX RPF UTILITY.exe not found.";
                    return false;
                }

                if (!Directory.Exists(libPath))
                {
                    reason = "ONYX lib folder not found.";
                    return false;
                }

                if (!File.Exists(keysPath))
                {
                    reason = "ONYX keys not found.";
                    return false;
                }

                if (!Directory.Exists(lockPath))
                {
                    reason = "ONYX lock1337 folder not found.";
                    return false;
                }

                reason = null;
                return true;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                return false;
            }
        }

        public static OnyxProtectionAnalysisResult Analyze(string archivePath)
        {
            ValidateArchivePath(archivePath);

            return ExecuteWithModel((modelType, modelInstance) =>
            {
                var method = modelType.GetMethod("AnalyzeProtection", BindingFlags.Public | BindingFlags.Instance);
                if (method == null) throw new MissingMethodException(modelType.FullName, "AnalyzeProtection");
                var result = method.Invoke(modelInstance, new object[] { archivePath });
                return MapAnalysisResult(result);
            });
        }

        public static void Unlock(string archivePath)
        {
            ValidateArchivePath(archivePath);

            ExecuteWithModel<object>((modelType, modelInstance) =>
            {
                var method = modelType.GetMethod("UnlockArchive", BindingFlags.Public | BindingFlags.Instance);
                if (method == null) throw new MissingMethodException(modelType.FullName, "UnlockArchive");
                method.Invoke(modelInstance, new object[] { archivePath });
                return null;
            });
        }

        public static void ForceUnlockMirz(string archivePath)
        {
            ValidateArchivePath(archivePath);

            ExecuteWithModel<object>((modelType, modelInstance) =>
            {
                var method = modelType.GetMethod("UnlockArchiveLockByMirz", BindingFlags.NonPublic | BindingFlags.Instance);
                if (method == null) throw new MissingMethodException(modelType.FullName, "UnlockArchiveLockByMirz");
                method.Invoke(modelInstance, new object[] { archivePath });
                return null;
            });
        }

        public static void ForceUnlockNg(string archivePath)
        {
            ValidateArchivePath(archivePath);

            ExecuteWithModel<object>((modelType, modelInstance) =>
            {
                var method = modelType.GetMethod("UnlockArchiveLockByNg", BindingFlags.NonPublic | BindingFlags.Instance);
                if (method == null) throw new MissingMethodException(modelType.FullName, "UnlockArchiveLockByNg");
                method.Invoke(modelInstance, new object[] { archivePath });
                return null;
            });
        }

        private static T ExecuteWithModel<T>(Func<Type, object, T> action)
        {
            lock (SyncRoot)
            {
                EnsureLoaded();
                using (new CurrentDirectoryScope(onyxRoot))
                {
                    var modelType = onyxAssembly.GetType("ArchiveTool.Models.MainModel", throwOnError: true);
                    var modelInstance = Activator.CreateInstance(modelType);
                    return action(modelType, modelInstance);
                }
            }
        }

        private static void EnsureLoaded()
        {
            if (!IsAvailable(out var reason))
            {
                throw new InvalidOperationException(reason);
            }

            onyxRoot = ResolveOnyxRoot();

            if (!resolveHookInstalled)
            {
                AppDomain.CurrentDomain.AssemblyResolve += CurrentDomain_AssemblyResolve;
                resolveHookInstalled = true;
            }

            var libPath = Path.Combine(onyxRoot, "lib");
            SetDllDirectory(libPath);

            if (onyxAssembly != null)
            {
                return;
            }

            var exePath = Path.Combine(onyxRoot, "ONYX RPF UTILITY.exe");
            onyxAssembly = Assembly.LoadFrom(exePath);
            CrashLogger.Log("[ONYX] Loaded backend from " + exePath);
        }

        private static Assembly CurrentDomain_AssemblyResolve(object sender, ResolveEventArgs args)
        {
            try
            {
                if (string.IsNullOrEmpty(onyxRoot))
                {
                    return null;
                }

                var assemblyName = new AssemblyName(args.Name).Name;
                if (string.IsNullOrEmpty(assemblyName))
                {
                    return null;
                }

                var loaded = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => string.Equals(a.GetName().Name, assemblyName, StringComparison.OrdinalIgnoreCase));
                if (loaded != null)
                {
                    return loaded;
                }

                var rootCandidate = Path.Combine(onyxRoot, assemblyName + ".dll");
                if (File.Exists(rootCandidate))
                {
                    return Assembly.LoadFrom(rootCandidate);
                }

                var libCandidate = Path.Combine(onyxRoot, "lib", assemblyName + ".dll");
                if (File.Exists(libCandidate))
                {
                    return Assembly.LoadFrom(libCandidate);
                }
            }
            catch (Exception ex)
            {
                CrashLogger.Log("[ONYX] AssemblyResolve failed: " + ex.Message);
            }

            return null;
        }

        private static string ResolveOnyxRoot()
        {
            var cursor = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (cursor != null)
            {
                var candidate = Path.Combine(cursor.FullName, "onyx");
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
                cursor = cursor.Parent;
            }

            var workCandidate = Path.Combine(Directory.GetCurrentDirectory(), "onyx");
            if (Directory.Exists(workCandidate))
            {
                return workCandidate;
            }

            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "onyx");
        }

        private static OnyxProtectionAnalysisResult MapAnalysisResult(object result)
        {
            var mapped = new OnyxProtectionAnalysisResult();
            if (result == null)
            {
                return mapped;
            }

            mapped.IsProtected = ReadProperty<bool>(result, "IsProtected");
            mapped.ProtectionTypeName = ReadProperty<string>(result, "ProtectionTypeName");
            mapped.ProtectionType = ReadPropertyAsString(result, "ProtectionType");

            mapped.LogMessages.AddRange(ReadStringList(result, "LogMessages"));
            mapped.InvalidDirectoryNames.AddRange(ReadStringList(result, "InvalidDirectoryNames"));
            mapped.InvalidFileNames.AddRange(ReadStringList(result, "InvalidFileNames"));
            return mapped;
        }

        private static List<string> ReadStringList(object source, string propertyName)
        {
            var value = ReadPropertyObject(source, propertyName);
            if (value is IEnumerable enumerable)
            {
                var list = new List<string>();
                foreach (var item in enumerable)
                {
                    if (item != null)
                    {
                        list.Add(item.ToString());
                    }
                }
                return list;
            }

            return new List<string>();
        }

        private static T ReadProperty<T>(object source, string propertyName)
        {
            var value = ReadPropertyObject(source, propertyName);
            if (value == null)
            {
                return default(T);
            }

            if (value is T typed)
            {
                return typed;
            }

            return (T)Convert.ChangeType(value, typeof(T));
        }

        private static string ReadPropertyAsString(object source, string propertyName)
        {
            var value = ReadPropertyObject(source, propertyName);
            return value?.ToString() ?? string.Empty;
        }

        private static object ReadPropertyObject(object source, string propertyName)
        {
            var property = source.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
            return property?.GetValue(source);
        }

        private static void ValidateArchivePath(string archivePath)
        {
            if (string.IsNullOrWhiteSpace(archivePath))
            {
                throw new ArgumentException("Archive path is empty.", nameof(archivePath));
            }

            if (!archivePath.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("RPF Unlocker works only with .rpf files.");
            }

            if (!File.Exists(archivePath))
            {
                throw new FileNotFoundException("RPF archive not found.", archivePath);
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern bool SetDllDirectory(string lpPathName);

        private sealed class CurrentDirectoryScope : IDisposable
        {
            private readonly string previous;

            public CurrentDirectoryScope(string next)
            {
                previous = Directory.GetCurrentDirectory();
                Directory.SetCurrentDirectory(next);
            }

            public void Dispose()
            {
                Directory.SetCurrentDirectory(previous);
            }
        }
    }
}
