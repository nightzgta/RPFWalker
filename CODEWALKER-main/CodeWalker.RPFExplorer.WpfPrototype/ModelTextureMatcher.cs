using CodeWalker.GameFiles;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>
    /// GTA V drawable/texture matching and standalone prop orientation helpers,
    /// ported from the reference site (modelTextures.ts / modelViewerCamera.ts).
    /// </summary>
    internal static class ModelTextureMatcher
    {
        private static readonly Regex NonKeyChars = new Regex(@"[^a-z0-9_]+", RegexOptions.Compiled);
        private static readonly Regex NonDiffuseNameRegex = new Regex(@"normal|_norm|nrm|spec|bump|^tag_", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex TrailingThreeDigitIndexRegex = new Regex(@"(?:^|_)(\d{3})(?=_|$)", RegexOptions.Compiled);
        private static readonly Regex ScoreModelRegex = new Regex(@"^([a-z0-9_]+?)_(\d+)(?:_[a-z0-9]+)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex TrailingVariantSuffixRegex = new Regex(@"_[a-z0-9]+$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex LetterATokenRegex = new Regex(@"(?:^|_)a(?:_|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ModelSlotIdRegex = new Regex(@"^(?<slot>p_(?:head|eyes|ears|lwrist|rwrist)|[a-z][a-z0-9_]*?)_(?<id>\d{3})(?:_[a-z0-9]+)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex DiffuseVariant = new(
            @"^(?<family>[a-z0-9_]+?_diff_\d{3})_(?<letter>[a-z])(?:_|$)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

        internal static bool IsVariantDictionary(string name) => DiffuseVariant.IsMatch(NormalizeTextureKey(name));

        internal static Texture SelectVariantDiffuse(string dictionaryName, IReadOnlyList<Texture> textures)
        {
            var key = NormalizeTextureKey(dictionaryName);
            var expected = DiffuseVariant.Match(key);
            if (!expected.Success) return null;
            Texture genericDiffuse = null;
            foreach (var texture in textures)
            {
                if (!IsDiffuseTextureName(texture.Name)) continue;
                var name = NormalizeTextureKey(texture.Name);
                if (name == key) return texture;
                var actual = DiffuseVariant.Match(name);
                if (!actual.Success) genericDiffuse ??= texture;
                else if (actual.Groups["family"].Value == expected.Groups["family"].Value &&
                    actual.Groups["letter"].Value == expected.Groups["letter"].Value)
                    genericDiffuse = texture;
            }
            return genericDiffuse;
        }

        internal static bool IsVariantDiffuseReference(string name, string dictionaryName)
        {
            var actual = DiffuseVariant.Match(NormalizeTextureKey(name));
            if (!actual.Success) return true;
            var expected = DiffuseVariant.Match(NormalizeTextureKey(dictionaryName));
            return expected.Success && actual.Groups["family"].Value == expected.Groups["family"].Value;
        }

        public static string NormalizeTextureKey(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return string.Empty;
            var stem = Path.GetFileNameWithoutExtension(name.Trim()).ToLowerInvariant();
            return NonKeyChars.Replace(stem, string.Empty);
        }

        public static bool IsDiffuseTextureName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return true;
            var prio = YtdTextureDecoder.GetTextureSortPriority(name);
            if (prio >= 2) return false;
            return !NonDiffuseNameRegex.IsMatch(name);
        }

        public static string GetGtaModelTextureIndex(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return null;
            var normalized = fileName.Replace('\\', '/');
            var baseName = Path.GetFileNameWithoutExtension(normalized.Split('/').LastOrDefault() ?? string.Empty).ToLowerInvariant();
            if (string.IsNullOrEmpty(baseName)) return null;
            var matches = TrailingThreeDigitIndexRegex.Matches(baseName);
            return matches.Count > 0 ? matches[matches.Count - 1].Groups[1].Value : null;
        }

        public static bool NeedsPropOrientationCorrection(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return false;
            var stem = Path.GetFileNameWithoutExtension(fileName.Trim()).ToLowerInvariant();
            return stem.StartsWith("p_head_", StringComparison.Ordinal) ||
                   stem.StartsWith("p_eyes_", StringComparison.Ordinal) ||
                   stem.StartsWith("p_ears_", StringComparison.Ordinal);
        }

        private static string StripHiSuffix(string stem)
        {
            if (string.IsNullOrEmpty(stem)) return string.Empty;
            if (stem.EndsWith("_hi", StringComparison.OrdinalIgnoreCase)) return stem.Substring(0, stem.Length - 3);
            if (stem.EndsWith("+hi", StringComparison.OrdinalIgnoreCase)) return stem.Substring(0, stem.Length - 3);
            return stem;
        }

        public static int ScoreTextureCandidate(string modelFileName, string candidateFileName, bool sameDirectory)
        {
            var modelBase = Path.GetFileNameWithoutExtension(modelFileName ?? string.Empty).ToLowerInvariant();
            var modelCore = StripHiSuffix(modelBase);
            var textureBase = Path.GetFileNameWithoutExtension(candidateFileName ?? string.Empty).ToLowerInvariant();
            var textureCore = StripHiSuffix(textureBase);
            var score = sameDirectory ? 500 : 0;

            if (!string.IsNullOrEmpty(modelBase))
            {
                if (string.Equals(textureBase, modelBase, StringComparison.Ordinal)) score += 1200;
                else if (!string.IsNullOrEmpty(modelCore) && string.Equals(textureCore, modelCore, StringComparison.Ordinal))
                {
                    score += textureBase.EndsWith("+hi", StringComparison.Ordinal) ? 1250 : 1180;
                }
                if (textureBase.StartsWith(modelBase + "_", StringComparison.Ordinal) ||
                    textureBase.Contains(modelBase, StringComparison.Ordinal) ||
                    (!string.IsNullOrEmpty(modelCore) && (textureBase.StartsWith(modelCore + "_", StringComparison.Ordinal) || textureBase.StartsWith(modelCore + "+", StringComparison.Ordinal))))
                {
                    score += 500;
                }

                var match = ScoreModelRegex.Match(modelBase);
                if (match.Success)
                {
                    var slot = match.Groups[1].Value.ToLowerInvariant();
                    var id = match.Groups[2].Value;
                    var diffId = slot + "_diff_" + id;
                    var slotId = slot + "_" + id;

                    if (string.Equals(textureBase, diffId, StringComparison.Ordinal)) score += 1100;
                    if (textureBase.StartsWith(diffId + "_", StringComparison.Ordinal)) score += 1000;
                    if (textureBase.Contains(diffId, StringComparison.Ordinal)) score += 900;
                    if (string.Equals(textureBase, slotId, StringComparison.Ordinal) || textureBase.StartsWith(slotId + "_", StringComparison.Ordinal)) score += 650;
                }

                var prefix = TrailingVariantSuffixRegex.Replace(modelBase, string.Empty);
                if (!string.IsNullOrEmpty(prefix) && textureBase.StartsWith(prefix + "_", StringComparison.Ordinal)) score += 300;
            }

            if (textureBase.Contains("diff", StringComparison.Ordinal)) score += 100;
            if (LetterATokenRegex.IsMatch(textureBase) || textureBase.EndsWith("_a", StringComparison.Ordinal)) score += 80;
            if (textureBase.Contains("normal", StringComparison.Ordinal) ||
                textureBase.Contains("spec", StringComparison.Ordinal) ||
                textureBase.Contains("bump", StringComparison.Ordinal))
            {
                score -= 200;
            }

            return score;
        }

        public static List<T> FindMatchingYtdNames<T>(string modelFileName, IEnumerable<T> sameDirYtdCandidates, Func<T, string> nameSelector)
        {
            if (sameDirYtdCandidates == null || nameSelector == null) return new List<T>();

            var candidates = sameDirYtdCandidates
                .Where(item => item != null && !string.IsNullOrWhiteSpace(nameSelector(item)))
                .Where(item => Path.GetFileName(nameSelector(item)).EndsWith(".ytd", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (candidates.Count == 0) return new List<T>();

            var modelName = Path.GetFileName(modelFileName ?? string.Empty);
            var modelBase = Path.GetFileNameWithoutExtension(modelName).ToLowerInvariant();
            var numericId = GetGtaModelTextureIndex(modelName);
            var modelMatch = ModelSlotIdRegex.Match(modelBase);

            var numericMatches = !string.IsNullOrEmpty(numericId)
                ? candidates
                    .Where(item => string.Equals(GetGtaModelTextureIndex(nameSelector(item)), numericId, StringComparison.Ordinal))
                    .OrderByDescending(item => ScoreTextureCandidate(modelName, Path.GetFileName(nameSelector(item)), true))
                    .ThenBy(item => Path.GetFileName(nameSelector(item)).ToLowerInvariant(), NaturalComparer.Instance)
                    .ToList()
                : new List<T>();

            if (modelMatch.Success)
            {
                var slot = modelMatch.Groups["slot"].Value.ToLowerInvariant();
                var id = modelMatch.Groups["id"].Value;

                List<T> CollectByTextureId(string textureId)
                {
                    var pattern = new Regex(
                        "^" + Regex.Escape(slot) + "_diff_" + Regex.Escape(textureId) + @"_(?<variant>[a-z0-9]+)(?:_[a-z0-9]+)*$",
                        RegexOptions.IgnoreCase);
                    return candidates
                        .Select(item => new
                        {
                            Item = item,
                            Name = Path.GetFileName(nameSelector(item)),
                            Match = pattern.Match(Path.GetFileNameWithoutExtension(nameSelector(item)))
                        })
                        .Where(x => x.Match.Success && !string.IsNullOrEmpty(x.Match.Groups["variant"].Value))
                        .OrderBy(x => x.Match.Groups["variant"].Value.Equals("a", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                        .ThenBy(x => x.Match.Groups["variant"].Value.ToLowerInvariant(), NaturalComparer.Instance)
                        .ThenBy(x => x.Name.ToLowerInvariant(), NaturalComparer.Instance)
                        .Select(x => x.Item)
                        .ToList();
                }

                var exact = CollectByTextureId(id);
                if (exact.Count > 0) return exact;

                if (string.Equals(slot, "p_eyes", StringComparison.Ordinal) || string.Equals(slot, "p_ears", StringComparison.Ordinal))
                {
                    var shared = CollectByTextureId("000");
                    if (shared.Count > 0) return shared;
                }
            }

            if (numericMatches.Count > 0) return numericMatches;

            var ranked = candidates
                .Select(item => new
                {
                    Item = item,
                    Name = Path.GetFileName(nameSelector(item)).ToLowerInvariant(),
                    Score = ScoreTextureCandidate(modelName, Path.GetFileName(nameSelector(item)), true)
                })
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Name, NaturalComparer.Instance)
                .ToList();

            var strong = ranked.Where(x => x.Score >= 1000).Select(x => x.Item).ToList();
            if (strong.Count > 0) return strong;

            var best = ranked.FirstOrDefault();
            return best != null && best.Score >= 500 ? new List<T> { best.Item } : new List<T>();
        }

        private sealed class NaturalComparer : IComparer<string>
        {
            public static readonly NaturalComparer Instance = new NaturalComparer();

            public int Compare(string x, string y)
            {
                if (ReferenceEquals(x, y)) return 0;
                if (x == null) return -1;
                if (y == null) return 1;

                var ix = 0;
                var iy = 0;
                while (ix < x.Length && iy < y.Length)
                {
                    if (char.IsDigit(x[ix]) && char.IsDigit(y[iy]))
                    {
                        var nxStart = ix;
                        while (ix < x.Length && char.IsDigit(x[ix])) ix++;
                        var nyStart = iy;
                        while (iy < y.Length && char.IsDigit(y[iy])) iy++;

                        if (long.TryParse(x.Substring(nxStart, ix - nxStart), NumberStyles.None, CultureInfo.InvariantCulture, out var vx) &&
                            long.TryParse(y.Substring(nyStart, iy - nyStart), NumberStyles.None, CultureInfo.InvariantCulture, out var vy) &&
                            vx != vy)
                        {
                            return vx.CompareTo(vy);
                        }
                    }
                    else
                    {
                        var cmp = char.ToLowerInvariant(x[ix]).CompareTo(char.ToLowerInvariant(y[iy]));
                        if (cmp != 0) return cmp;
                        ix++;
                        iy++;
                    }
                }
                return x.Length.CompareTo(y.Length);
            }
        }
    }
}
