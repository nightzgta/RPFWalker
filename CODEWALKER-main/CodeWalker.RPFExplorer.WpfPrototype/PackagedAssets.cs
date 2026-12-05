using System;
using System.IO;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal static class PackagedAssets
    {
        internal static string DirectoryPath { get; } = FindDirectory();

        private static string FindDirectory()
        {
            var applicationDirectory = new DirectoryInfo(
                Path.GetDirectoryName(typeof(PackagedAssets).Assembly.Location) ?? AppContext.BaseDirectory);
            if (applicationDirectory.Name.Equals("System", StringComparison.OrdinalIgnoreCase) &&
                applicationDirectory.Parent is { } packageRoot)
            {
                return Path.Combine(packageRoot.FullName, "Assets");
            }
            return Path.Combine(applicationDirectory.FullName, "Assets");
        }
    }
}
