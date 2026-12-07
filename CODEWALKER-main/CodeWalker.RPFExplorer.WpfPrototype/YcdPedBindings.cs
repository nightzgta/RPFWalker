using CodeWalker.GameFiles;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal static class YcdPedBindings
    {
        private static readonly ConcurrentDictionary<(string Path, long Stamp), CPedModelInfo__InitData[]> Definitions = new();

        public static string FindUniqueModel(IEnumerable<string> metadataPaths, string dictionaryName)
        {
            if (string.IsNullOrWhiteSpace(dictionaryName)) return null;
            var peds = metadataPaths.SelectMany(ReadDefinitions).ToArray();
            var explicitModels = Models(peds.Where(ped => Matches(ped.ClipDictionaryName, dictionaryName)));
            if (explicitModels.Length != 0) return explicitModels.Length == 1 ? explicitModels[0] : null;

            var sharedMovement = Models(peds.Where(ped => Matches(ped.MovementClipSet, dictionaryName) ||
                ped.MovementClipSets?.Any(clip => Matches(clip, dictionaryName)) == true));
            return sharedMovement.Length == 1 ? sharedMovement[0] : null;
        }

        private static string[] Models(IEnumerable<CPedModelInfo__InitData> candidates) => candidates
            .Select(ped => ped.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();

        private static bool Matches(string reference, string stem) => !string.IsNullOrWhiteSpace(reference) &&
            (reference.Equals(stem, StringComparison.OrdinalIgnoreCase) || reference.Equals(stem + ".ycd", StringComparison.OrdinalIgnoreCase));

        private static CPedModelInfo__InitData[] ReadDefinitions(string path)
        {
            if (!File.Exists(path)) return Array.Empty<CPedModelInfo__InitData>();
            try
            {
                return Definitions.GetOrAdd((path, File.GetLastWriteTimeUtc(path).Ticks), key =>
                {
                    var file = new PedsFile();
                    file.Load(File.ReadAllBytes(key.Path), new RpfBinaryFileEntry { Name = Path.GetFileName(key.Path) });
                    return file.InitDataList?.InitDatas ?? Array.Empty<CPedModelInfo__InitData>();
                });
            }
            catch (Exception ex) when (YcdVehiclePreview.IsAssetReadError(ex))
            {
                AppLog.Write("YCD ped metadata: " + ex.Message);
                return Array.Empty<CPedModelInfo__InitData>();
            }
        }
    }
}
