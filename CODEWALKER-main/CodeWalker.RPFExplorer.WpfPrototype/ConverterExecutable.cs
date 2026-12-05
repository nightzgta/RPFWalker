using System;
using System.IO;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal static class ConverterExecutable
    {
        public static string Modern => ResolveFirst(
            new[]
            {
                "CodeWalker.ModelConverter.exe",
                Path.Combine("ModelConverter", "CodeWalker.ModelConverter.exe")
            },
            "CodeWalker.ModelConverter", "net10.0-windows", "CodeWalker.ModelConverter.exe");

        public static string Cli => ResolveFirst(
            new[] { "rpfcli.exe" },
            "CodeWalker.CLI", "net10.0-windows", "rpfcli.exe");

        public static string ForStructuredFile(string sourcePath) => Modern;

        private static string ResolveFirst(string[] packagedRelativePaths, string projectDirectory, string framework, string executableName)
        {
            var asmDir = Path.GetDirectoryName(typeof(ConverterExecutable).Assembly.Location);
            foreach (var root in new[] { asmDir, AppContext.BaseDirectory, Environment.CurrentDirectory })
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                foreach (var packagedRelativePath in packagedRelativePaths)
                {
                    var packaged = Path.Combine(root, packagedRelativePath);
                    if (File.Exists(packaged)) return packaged;
                }
            }
            foreach (var startDir in new[] { asmDir, AppContext.BaseDirectory })
            {
                if (string.IsNullOrWhiteSpace(startDir)) continue;
                for (var cursor = new DirectoryInfo(startDir); cursor != null; cursor = cursor.Parent)
                {
                    var candidate = Path.Combine(cursor.FullName, projectDirectory, "bin", "Release", framework, executableName);
                    if (File.Exists(candidate)) return candidate;
                    candidate = Path.Combine(cursor.FullName, projectDirectory, "bin", "Debug", framework, executableName);
                    if (File.Exists(candidate)) return candidate;
                    candidate = Path.Combine(cursor.FullName, "CODEWALKER-main", projectDirectory, "bin", "Release", framework, executableName);
                    if (File.Exists(candidate)) return candidate;
                    candidate = Path.Combine(cursor.FullName, "CODEWALKER-main", projectDirectory, "bin", "Debug", framework, executableName);
                    if (File.Exists(candidate)) return candidate;
                }
            }
            return Path.Combine(asmDir ?? AppContext.BaseDirectory, packagedRelativePaths[0]);
        }
    }
}
