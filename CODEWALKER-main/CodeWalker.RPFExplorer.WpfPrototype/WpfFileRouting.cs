using System;
using System.Collections.Generic;
using System.IO;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>
    /// The WPF explorer must make a deliberate choice for every format that had a
    /// WinForms FileTypeAction.  In particular, formats without a typed WPF editor
    /// are routed to the unsupported surface instead of accidentally landing in the
    /// generic text/binary preview.
    /// </summary>
    internal static class WpfFileRouting
    {
        private static readonly IReadOnlyDictionary<string, string> UnsupportedReasons =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [".ymt"] = "Metadata (YMT) editor is not implemented in the WPF port yet.",
                [".ymf"] = "Manifest (YMF) editor is not implemented in the WPF port yet.",
                [".pso"] = "PSO metadata editor is not implemented in the WPF port yet.",
                [".cut"] = "Cutscene editor is not implemented in the WPF port yet.",
                [".ynd"] = "YND path-node editor is not implemented in the WPF port yet.",
                [".yed"] = "YED expression-dictionary editor is not implemented in the WPF port yet.",
                [".yld"] = "YLD cloth-dictionary editor is not implemented in the WPF port yet.",
                [".yfd"] = "YFD frame-filter editor is not implemented in the WPF port yet.",
                [".mrf"] = "MRF motion-network editor is not implemented in the WPF port yet.",
                [".ypdb"] = "YPDB pose-matcher editor is not implemented in the WPF port yet.",
                [".heightmap.dat"] = "Heightmap editor is not implemented in the WPF port yet.",
                [".cache_y.dat"] = "GTA cache-data editor is not implemented in the WPF port yet."
            };

        public static bool IsExplicitlyUnsupported(string fileName)
        {
            return TryGetUnsupportedReason(fileName, out _);
        }

        public static bool TryGetUnsupportedReason(string fileName, out string reason)
        {
            var lower = (fileName ?? string.Empty).Trim().ToLowerInvariant();
            // Core exposes a real XML round-trip for these formats. They are
            // intentionally handled by StructuredViewerWindow, so they must
            // not be reported as unsupported merely because they lack a
            // dedicated WPF visualizer.
            if (IsXmlBackedFormat(lower))
            {
                reason = null;
                return false;
            }
            if (lower.EndsWith("heightmap.dat", StringComparison.OrdinalIgnoreCase) || lower.EndsWith("heightmapheistisland.dat", StringComparison.OrdinalIgnoreCase))
            {
                reason = UnsupportedReasons[".heightmap.dat"];
                return true;
            }
            if (lower.EndsWith("cache_y.dat", StringComparison.OrdinalIgnoreCase))
            {
                reason = UnsupportedReasons[".cache_y.dat"];
                return true;
            }

            var extension = Path.GetExtension(lower);
            if (UnsupportedReasons.TryGetValue(extension, out reason)) return true;
            reason = null;
            return false;
        }

        public static bool IsXmlBackedFormat(string fileName)
        {
            var lower = (fileName ?? string.Empty).Trim().ToLowerInvariant();
            if (lower.EndsWith("heightmap.dat", StringComparison.OrdinalIgnoreCase) ||
                lower.EndsWith("heightmapheistisland.dat", StringComparison.OrdinalIgnoreCase) ||
                lower.EndsWith("cache_y.dat", StringComparison.OrdinalIgnoreCase)) return true;
            switch (Path.GetExtension(lower))
            {
                case ".ymt": case ".ymf": case ".pso": case ".cut": case ".ywr": case ".yvr":
                case ".ynd": case ".yed": case ".yld": case ".yfd": case ".mrf": case ".ypdb":
                    return true;
                default: return false;
            }
        }

        public static string GetLegacyAction(string fileName)
        {
            var extension = Path.GetExtension((fileName ?? string.Empty).ToLowerInvariant());
            switch (extension)
            {
                case ".ymt": return "ViewYmt";
                case ".ymf": return "ViewYmf";
                case ".pso": return "ViewJPso";
                case ".cut": return "ViewCut";
                case ".rel": return "ViewRel";
                case ".fxc": return "ViewFxc";
                case ".ywr": return "ViewYwr";
                case ".yvr": return "ViewYvr";
                case ".ynd": return "ViewYnd";
                case ".yed": return "ViewYed";
                case ".yld": return "ViewYld";
                case ".yfd": return "ViewYfd";
                case ".mrf": return "ViewMrf";
                case ".ypdb": return "ViewYpdb";
                default:
                    if ((fileName ?? string.Empty).EndsWith("heightmap.dat", StringComparison.OrdinalIgnoreCase) || (fileName ?? string.Empty).EndsWith("heightmapheistisland.dat", StringComparison.OrdinalIgnoreCase)) return "ViewHeightmap";
                    if ((fileName ?? string.Empty).EndsWith("cache_y.dat", StringComparison.OrdinalIgnoreCase)) return "ViewCacheDat";
                    return "DoNothing";
            }
        }
    }
}
