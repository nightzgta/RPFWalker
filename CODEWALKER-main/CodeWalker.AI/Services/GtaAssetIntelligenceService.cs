// CodeWalker.AI/Services/GtaAssetIntelligenceService.cs
using CodeWalker.AI.Security;
using CodeWalker.GameFiles;
using CodeWalker.ModelViewer;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.AI.Services
{
    public sealed class AssetFormatDescriptor
    {
        public string Extension { get; init; }
        public string FormatCode { get; init; }
        public string DisplayName { get; init; }
        public string Category { get; init; }
        public string SupportLevel { get; init; } // Full, PartialHeaderOnly
        public string Purpose { get; init; }
        public string ParserClass { get; init; }
        public string Limitations { get; init; }
    }

    public sealed class AssetIdentificationDto
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public string ArchivePath { get; set; }
        public string FormatCode { get; set; }
        public string DisplayName { get; set; }
        public string Category { get; set; }
        public string SupportLevel { get; set; }
        public string ParserClass { get; set; }
        public string Purpose { get; set; }
        public string Limitations { get; set; }
        public long SizeBytes { get; set; }
        public bool IsRsc7Resource { get; set; }
        public uint? Rsc7Version { get; set; }
        public int? SystemSizeBytes { get; set; }
        public int? GraphicsSizeBytes { get; set; }
        public bool IsEncrypted { get; set; }
        public string DomainHint { get; set; } // vehicle, ped/clothing, weapon, prop, map, script, audio, etc.
    }

    public sealed class TextureDescriptorDto
    {
        public string Name { get; set; }
        public uint NameHash { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int MipLevels { get; set; }
        public string Format { get; set; }
        public long MemoryUsageBytes { get; set; }
        public string Usage { get; set; }
        public string InferredRole { get; set; } // Diffuse, Normal, Specular, Mask/Utility, Unknown
        public string SourceFile { get; set; }
        public string SourceEntryPath { get; set; }
    }

    public sealed class MaterialDescriptorDto
    {
        public string MaterialName { get; set; }
        public string ShaderName { get; set; }
        public string ShaderFileName { get; set; }
        public uint ShaderFileHash { get; set; }
        public byte RenderBucket { get; set; }
        public string ShaderBucket { get; set; }
        public int ParameterCount { get; set; }
        public List<string> TextureReferences { get; set; } = new List<string>();
        public List<string> SamplerNames { get; set; } = new List<string>();
        public List<string> MissingTextures { get; set; } = new List<string>();
        public string SourceEntryPath { get; set; }
    }

    public sealed class AssetAnalysisDto
    {
        public AssetIdentificationDto Identity { get; set; }
        public Dictionary<string, object> Metadata { get; set; } = new Dictionary<string, object>();
        public List<MaterialDescriptorDto> Materials { get; set; } = new List<MaterialDescriptorDto>();
        public List<TextureDescriptorDto> Textures { get; set; } = new List<TextureDescriptorDto>();
        public List<string> ReferencedTextures { get; set; } = new List<string>();
        public List<string> Dependencies { get; set; } = new List<string>();
        public List<string> MissingDependencies { get; set; } = new List<string>();
        public List<string> Warnings { get; set; } = new List<string>();
        public string Explanation { get; set; }
    }

    public sealed class AssetReferenceDto
    {
        public string ReferencingEntryPath { get; set; }
        public string ReferencingFormat { get; set; }
        public string Relationship { get; set; }
        public string Detail { get; set; }
    }

    public sealed class TextureAuditReportDto
    {
        public string ArchivePath { get; set; }
        public int ModelsScanned { get; set; }
        public int YtdFilesScanned { get; set; }
        public int TotalTexturesIndexed { get; set; }
        public List<string> MissingTextureReferences { get; set; } = new List<string>();
        public List<TextureDescriptorDto> UnusedTextures { get; set; } = new List<TextureDescriptorDto>();
        public List<object> ModelTextureMappings { get; set; } = new List<object>();
    }

    /// <summary>
    /// Real GTA V asset intelligence & Texture/Material assistant powered directly by CodeWalker.Core.
    /// Explicitly distinguishes fully parsed formats from partial header-only formats (e.g. YSC).
    /// </summary>
    public sealed class GtaAssetIntelligenceService
    {
        private const uint Rsc7Magic = 0x37435352;
        private readonly RpfWorkspaceService workspace;
        private readonly McpSecurityPolicy security;

        public static readonly IReadOnlyDictionary<string, AssetFormatDescriptor> FormatCatalog =
            new Dictionary<string, AssetFormatDescriptor>(StringComparer.OrdinalIgnoreCase)
            {
                [".ydr"] = new AssetFormatDescriptor
                {
                    Extension = ".ydr", FormatCode = "YDR", DisplayName = "GTA V Drawable Model",
                    Category = "3D Model", SupportLevel = "Full", ParserClass = "CodeWalker.GameFiles.YdrFile",
                    Purpose = "Single 3D mesh drawable with LOD geometry, shader group, materials, optional embedded textures, skeleton, and collision bounds."
                },
                [".ydd"] = new AssetFormatDescriptor
                {
                    Extension = ".ydd", FormatCode = "YDD", DisplayName = "GTA V Drawable Dictionary",
                    Category = "3D Model", SupportLevel = "Full", ParserClass = "CodeWalker.GameFiles.YddFile",
                    Purpose = "Dictionary of multiple named drawables (commonly used for ped components, clothing variations, and grouped props)."
                },
                [".yft"] = new AssetFormatDescriptor
                {
                    Extension = ".yft", FormatCode = "YFT", DisplayName = "GTA V Fragment Model",
                    Category = "3D Model / Physics", SupportLevel = "Full", ParserClass = "CodeWalker.GameFiles.YftFile",
                    Purpose = "Breakable/articulated fragment asset (vehicles, destructible props) containing drawables, skeleton, physics LODs, and fragment children."
                },
                [".ytd"] = new AssetFormatDescriptor
                {
                    Extension = ".ytd", FormatCode = "YTD", DisplayName = "GTA V Texture Dictionary",
                    Category = "Textures", SupportLevel = "Full", ParserClass = "CodeWalker.GameFiles.YtdFile",
                    Purpose = "Container of compressed GPU textures (DXT1/BC1, DXT3/BC2, DXT5/BC3, ATI1/BC4, ATI2/BC5, BC7, A8R8G8B8) with mip chains."
                },
                [".ybn"] = new AssetFormatDescriptor
                {
                    Extension = ".ybn", FormatCode = "YBN", DisplayName = "GTA V Collision Bounds",
                    Category = "Collision", SupportLevel = "Full", ParserClass = "CodeWalker.GameFiles.YbnFile",
                    Purpose = "Static or composite physics collision geometry (BVH, geometry, box/sphere/capsule primitives, surface materials)."
                },
                [".ymap"] = new AssetFormatDescriptor
                {
                    Extension = ".ymap", FormatCode = "YMAP", DisplayName = "GTA V Map Placement Data",
                    Category = "World / Map", SupportLevel = "Full", ParserClass = "CodeWalker.GameFiles.YmapFile",
                    Purpose = "World entity placements (CEntityDef), MLO instances, car generators, occluders, grass/prop batches, and LOD lights."
                },
                [".ytyp"] = new AssetFormatDescriptor
                {
                    Extension = ".ytyp", FormatCode = "YTYP", DisplayName = "GTA V Archetype Definitions",
                    Category = "World / Archetypes", SupportLevel = "Full", ParserClass = "CodeWalker.GameFiles.YtypFile",
                    Purpose = "Archetype definitions linking model names to textureDictionary, drawableDictionary, clipDictionary, physicsDictionary, bounds, and LOD distances."
                },
                [".ymt"] = new AssetFormatDescriptor
                {
                    Extension = ".ymt", FormatCode = "YMT", DisplayName = "GTA V Binary Metadata (Meta/PSO/RBF)",
                    Category = "Metadata", SupportLevel = "Full", ParserClass = "CodeWalker.GameFiles.YmtFile",
                    Purpose = "Structured binary metadata (ped variations, parent texture dictionaries CMapParentTxds, scenario regions, shop apparel)."
                },
                [".ycd"] = new AssetFormatDescriptor
                {
                    Extension = ".ycd", FormatCode = "YCD", DisplayName = "GTA V Animation Clip Dictionary",
                    Category = "Animation", SupportLevel = "Full", ParserClass = "CodeWalker.GameFiles.YcdFile",
                    Purpose = "Collection of skeletal animation clips and animation tracks with frame counts, durations, and bone track IDs."
                },
                [".ysc"] = new AssetFormatDescriptor
                {
                    Extension = ".ysc", FormatCode = "YSC", DisplayName = "GTA V Compiled Script",
                    Category = "Script", SupportLevel = "PartialHeaderOnly", ParserClass = "None (RPF/RSC7 header inspection only)",
                    Purpose = "Compiled RAGE script binary.",
                    Limitations = "CodeWalker.Core does NOT implement a YSC script bytecode parser or decompiler. Only RPF entry metadata, encryption flag, and RSC7 header sizes can be inspected."
                },
                [".rpf"] = new AssetFormatDescriptor
                {
                    Extension = ".rpf", FormatCode = "RPF", DisplayName = "RAGE Package File (RPF7)",
                    Category = "Archive", SupportLevel = "Full", ParserClass = "CodeWalker.GameFiles.RpfFile",
                    Purpose = "Hierarchical game archive storing directories, binary files, RSC7 resources, and nested RPF archives."
                },
                [".ypt"] = new AssetFormatDescriptor
                {
                    Extension = ".ypt", FormatCode = "YPT", DisplayName = "GTA V Particle Effects Dictionary",
                    Category = "VFX / Particles", SupportLevel = "Full", ParserClass = "CodeWalker.GameFiles.YptFile",
                    Purpose = "Particle effect rules, emitters, embedded drawables, and particle texture dictionary."
                },
                [".fxc"] = new AssetFormatDescriptor
                {
                    Extension = ".fxc", FormatCode = "FXC", DisplayName = "GTA V Compiled Shader Effect",
                    Category = "Shader", SupportLevel = "Full", ParserClass = "CodeWalker.GameFiles.FxcFile",
                    Purpose = "Compiled RAGE DirectX shader container (vertex/pixel/compute shaders, techniques, parameters)."
                },
                [".awc"] = new AssetFormatDescriptor
                {
                    Extension = ".awc", FormatCode = "AWC", DisplayName = "GTA V Audio Wave Container",
                    Category = "Audio", SupportLevel = "Full", ParserClass = "CodeWalker.GameFiles.AwcFile",
                    Purpose = "Audio wave container storing PCM/ADPCM/MIDI audio streams."
                }
            };

        public GtaAssetIntelligenceService(RpfWorkspaceService workspace, McpSecurityPolicy security)
        {
            this.workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
            this.security = security ?? throw new ArgumentNullException(nameof(security));
        }

        public async Task<AssetIdentificationDto> IdentifyAssetAsync(string archivePath, string entryPath, string localFilePath, CancellationToken ct = default)
        {
            if (!string.IsNullOrWhiteSpace(localFilePath))
            {
                var fullPath = security.ValidateFileSystemPath(localFilePath, mustExist: true);
                var name = Path.GetFileName(fullPath);
                var fi = new FileInfo(fullPath);
                var header = new byte[Math.Min(16, (int)Math.Min(fi.Length, 16))];
                using (var fs = File.OpenRead(fullPath))
                {
                    _ = await fs.ReadAsync(header, 0, header.Length, ct).ConfigureAwait(false);
                }
                return BuildIdentity(name, fullPath, null, fi.Length, false, header, null);
            }

            var info = await workspace.GetEntryInfoAsync(archivePath, entryPath, ct).ConfigureAwait(false);
            var id = BuildIdentity(info.Name, info.RelativePath, archivePath ?? workspace.ActiveArchivePath, info.SizeBytes, info.IsEncrypted, null, info);
            return id;
        }

        public async Task<AssetAnalysisDto> AnalyzeAssetAsync(string archivePath, string entryPath, string localFilePath, CancellationToken ct = default)
        {
            RpfFileEntry entry;
            byte[] data;
            string effectiveArchive = null;

            if (!string.IsNullOrWhiteSpace(localFilePath))
            {
                var fullPath = security.ValidateFileSystemPath(localFilePath, mustExist: true);
                var fi = new FileInfo(fullPath);
                if (fi.Length > security.MaxInspectionFileBytes)
                    throw new InvalidOperationException($"File exceeds max inspection limit ({security.MaxInspectionFileBytes:N0} bytes).");

                var raw = await File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false);
                (entry, data) = CreateVirtualEntryFromDisk(fullPath, raw);
            }
            else
            {
                var rpf = await workspace.EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);
                effectiveArchive = rpf.GetPhysicalFilePath();
                var ext = Path.GetExtension(entryPath ?? string.Empty).ToLowerInvariant();
                if (ext == ".ysc" && !RpfKeyInitializer.AreKeysLoaded)
                {
                    var info = await workspace.GetEntryInfoAsync(effectiveArchive, entryPath, ct).ConfigureAwait(false);
                    var id = BuildIdentity(info.Name, info.RelativePath, effectiveArchive, info.SizeBytes, info.IsEncrypted, null, info);
                    var yscAnalysis = new AssetAnalysisDto
                    {
                        Identity = id,
                        Explanation = id.Purpose
                    };
                    yscAnalysis.Metadata["parserImplemented"] = false;
                    yscAnalysis.Metadata["rsc7Version"] = info.ResourceVersion;
                    yscAnalysis.Metadata["systemSizeBytes"] = info.SystemSizeBytes;
                    yscAnalysis.Metadata["graphicsSizeBytes"] = info.GraphicsSizeBytes;
                    yscAnalysis.Metadata["isEncrypted"] = info.IsEncrypted;
                    yscAnalysis.Metadata["keysLoaded"] = false;
                    yscAnalysis.Warnings.Add(
                        "YSC bytecode parsing/decompilation is NOT implemented in CodeWalker.Core; container & RSC7 header metadata returned. Load GTA V decryption keys to extract raw encrypted YSC bytes.");
                    return yscAnalysis;
                }

                var loaded = await workspace.ReadEntryBytesAsync(effectiveArchive, entryPath, includeResourceHeader: false, ct).ConfigureAwait(false);
                entry = loaded.Entry;
                data = loaded.RawDecompressedBytes;
            }

            return await Task.Run(() => AnalyzeLoadedEntry(entry, data, effectiveArchive, ct), ct).ConfigureAwait(false);
        }

        public async Task<List<AssetReferenceDto>> FindReferencesAsync(
            string archivePath,
            string targetNameOrAsset,
            int maxScannedEntries = 400,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(targetNameOrAsset))
                throw new ArgumentException("Target asset or texture name is required.");

            var rpf = await workspace.EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);
            var needleStem = Path.GetFileNameWithoutExtension(targetNameOrAsset.Trim()).ToLowerInvariant();
            var needleHash = JenkHash.GenHash(needleStem);
            var results = new List<AssetReferenceDto>();

            return await Task.Run(() =>
            {
                var candidates = RpfWorkspaceService.EnumerateAllFileEntries(rpf)
                    .Where(e =>
                    {
                        var ext = Path.GetExtension(e.Name ?? string.Empty).ToLowerInvariant();
                        return ext is ".ydr" or ".ydd" or ".yft" or ".ytyp" or ".ymap" or ".ymt";
                    })
                    .Take(Math.Clamp(maxScannedEntries, 1, 2000))
                    .ToList();

                foreach (var fe in candidates)
                {
                    ct.ThrowIfCancellationRequested();
                    if (fe.GetFileSize() > 32L * 1024 * 1024) continue;
                    try
                    {
                        var owner = fe.File ?? rpf;
                        var bytes = owner.ExtractFile(fe);
                        if (bytes == null) continue;
                        var analysis = AnalyzeLoadedEntry(fe, bytes, rpf.GetPhysicalFilePath(), ct);
                        var relPath = RpfWorkspaceService.NormalizeRelative(rpf, fe.Path);

                        if (analysis.ReferencedTextures.Any(t => MatchesName(t, needleStem)))
                        {
                            results.Add(new AssetReferenceDto
                            {
                                ReferencingEntryPath = relPath,
                                ReferencingFormat = analysis.Identity.FormatCode,
                                Relationship = "uses_texture",
                                Detail = $"Shader references texture matching '{targetNameOrAsset}'"
                            });
                        }

                        foreach (var dep in analysis.Dependencies)
                        {
                            if (MatchesName(dep, needleStem) || dep.Contains(needleHash.ToString(), StringComparison.OrdinalIgnoreCase))
                            {
                                results.Add(new AssetReferenceDto
                                {
                                    ReferencingEntryPath = relPath,
                                    ReferencingFormat = analysis.Identity.FormatCode,
                                    Relationship = "references_dependency",
                                    Detail = dep
                                });
                            }
                        }
                    }
                    catch
                    {
                        // Skip corrupt/encrypted entries cleanly during broad reference scan.
                    }
                }

                return results;
            }, ct).ConfigureAwait(false);
        }

        public async Task<List<TextureDescriptorDto>> AnalyzeYtdAsync(string archivePath, string entryPath, string localFilePath, CancellationToken ct = default)
        {
            var analysis = await AnalyzeAssetAsync(archivePath, entryPath, localFilePath, ct).ConfigureAwait(false);
            if (!string.Equals(analysis.Identity.FormatCode, "YTD", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Entry '{analysis.Identity.Name}' is {analysis.Identity.FormatCode}, not a YTD texture dictionary.");
            return analysis.Textures;
        }

        public async Task<List<TextureDescriptorDto>> SearchTexturesInArchiveAsync(
            string archivePath,
            string query = null,
            string roleFilter = null,
            string formatFilter = null,
            int? minWidth = null,
            int maxYtds = 120,
            CancellationToken ct = default)
        {
            var rpf = await workspace.EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);

            return await Task.Run(() =>
            {
                var hits = new List<TextureDescriptorDto>();
                var ytdEntries = RpfWorkspaceService.EnumerateAllFileEntries(rpf)
                    .Where(e => e.Name != null && e.Name.EndsWith(".ytd", StringComparison.OrdinalIgnoreCase))
                    .Take(Math.Clamp(maxYtds, 1, 500))
                    .ToList();

                foreach (var ytdEntry in ytdEntries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (ytdEntry.GetFileSize() > 64L * 1024 * 1024) continue;
                    try
                    {
                        var bytes = (ytdEntry.File ?? rpf).ExtractFile(ytdEntry);
                        if (bytes == null) continue;
                        var ytd = RpfFile.GetFile<YtdFile>(ytdEntry, bytes);
                        var rel = RpfWorkspaceService.NormalizeRelative(rpf, ytdEntry.Path);
                        foreach (var tex in ExtractTextureDescriptors(ytd, ytdEntry.Name, rel))
                        {
                            if (!string.IsNullOrWhiteSpace(query) &&
                                tex.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0 &&
                                rel.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
                                continue;
                            if (!string.IsNullOrWhiteSpace(roleFilter) &&
                                !string.Equals(tex.InferredRole, roleFilter, StringComparison.OrdinalIgnoreCase))
                                continue;
                            if (!string.IsNullOrWhiteSpace(formatFilter) &&
                                tex.Format.IndexOf(formatFilter, StringComparison.OrdinalIgnoreCase) < 0)
                                continue;
                            if (minWidth.HasValue && tex.Width < minWidth.Value) continue;
                            hits.Add(tex);
                        }
                    }
                    catch { }
                }

                return hits;
            }, ct).ConfigureAwait(false);
        }

        public async Task<List<MaterialDescriptorDto>> SearchMaterialsInArchiveAsync(
            string archivePath,
            string shaderOrTextureQuery = null,
            int maxModels = 120,
            CancellationToken ct = default)
        {
            var rpf = await workspace.EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);

            return await Task.Run(() =>
            {
                var hits = new List<MaterialDescriptorDto>();
                var modelEntries = RpfWorkspaceService.EnumerateAllFileEntries(rpf)
                    .Where(e =>
                    {
                        var ext = Path.GetExtension(e.Name ?? string.Empty).ToLowerInvariant();
                        return ext is ".ydr" or ".ydd" or ".yft";
                    })
                    .Take(Math.Clamp(maxModels, 1, 400))
                    .ToList();

                foreach (var entry in modelEntries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (entry.GetFileSize() > 32L * 1024 * 1024) continue;
                    try
                    {
                        var bytes = (entry.File ?? rpf).ExtractFile(entry);
                        if (bytes == null) continue;
                        var analysis = AnalyzeLoadedEntry(entry, bytes, rpf.GetPhysicalFilePath(), ct);
                        var rel = RpfWorkspaceService.NormalizeRelative(rpf, entry.Path);
                        foreach (var mat in analysis.Materials)
                        {
                            mat.SourceEntryPath = rel;
                            if (string.IsNullOrWhiteSpace(shaderOrTextureQuery) ||
                                (mat.ShaderName?.IndexOf(shaderOrTextureQuery, StringComparison.OrdinalIgnoreCase) >= 0) ||
                                (mat.ShaderFileName?.IndexOf(shaderOrTextureQuery, StringComparison.OrdinalIgnoreCase) >= 0) ||
                                (mat.MaterialName?.IndexOf(shaderOrTextureQuery, StringComparison.OrdinalIgnoreCase) >= 0) ||
                                mat.TextureReferences.Any(t => t.IndexOf(shaderOrTextureQuery, StringComparison.OrdinalIgnoreCase) >= 0))
                            {
                                hits.Add(mat);
                            }
                        }
                    }
                    catch { }
                }

                return hits;
            }, ct).ConfigureAwait(false);
        }

        public async Task<TextureAuditReportDto> AuditArchiveTexturesAsync(string archivePath, int maxModels = 150, int maxYtds = 150, CancellationToken ct = default)
        {
            var rpf = await workspace.EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);

            return await Task.Run(() =>
            {
                var report = new TextureAuditReportDto { ArchivePath = rpf.GetPhysicalFilePath() };
                var availableByKey = new Dictionary<string, TextureDescriptorDto>(StringComparer.OrdinalIgnoreCase);
                var allYtdTextures = new List<TextureDescriptorDto>();
                var referencedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var missingSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                var ytds = RpfWorkspaceService.EnumerateAllFileEntries(rpf)
                    .Where(e => e.Name?.EndsWith(".ytd", StringComparison.OrdinalIgnoreCase) == true)
                    .Take(Math.Clamp(maxYtds, 1, 500))
                    .ToList();

                foreach (var ytdEntry in ytds)
                {
                    ct.ThrowIfCancellationRequested();
                    if (ytdEntry.GetFileSize() > 64L * 1024 * 1024) continue;
                    try
                    {
                        var bytes = (ytdEntry.File ?? rpf).ExtractFile(ytdEntry);
                        if (bytes == null) continue;
                        var ytd = RpfFile.GetFile<YtdFile>(ytdEntry, bytes);
                        var rel = RpfWorkspaceService.NormalizeRelative(rpf, ytdEntry.Path);
                        report.YtdFilesScanned++;
                        foreach (var tex in ExtractTextureDescriptors(ytd, ytdEntry.Name, rel))
                        {
                            allYtdTextures.Add(tex);
                            var key = NormalizeKey(tex.Name);
                            if (!string.IsNullOrEmpty(key) && !availableByKey.ContainsKey(key))
                                availableByKey[key] = tex;
                        }
                    }
                    catch { }
                }
                report.TotalTexturesIndexed = allYtdTextures.Count;

                var models = RpfWorkspaceService.EnumerateAllFileEntries(rpf)
                    .Where(e =>
                    {
                        var ext = Path.GetExtension(e.Name ?? string.Empty).ToLowerInvariant();
                        return ext is ".ydr" or ".ydd" or ".yft";
                    })
                    .Take(Math.Clamp(maxModels, 1, 500))
                    .ToList();

                foreach (var modelEntry in models)
                {
                    ct.ThrowIfCancellationRequested();
                    if (modelEntry.GetFileSize() > 32L * 1024 * 1024) continue;
                    try
                    {
                        var bytes = (modelEntry.File ?? rpf).ExtractFile(modelEntry);
                        if (bytes == null) continue;
                        var analysis = AnalyzeLoadedEntry(modelEntry, bytes, rpf.GetPhysicalFilePath(), ct);
                        report.ModelsScanned++;

                        var embeddedKeys = new HashSet<string>(
                            analysis.Textures.Select(t => NormalizeKey(t.Name)).Where(k => !string.IsNullOrEmpty(k)),
                            StringComparer.OrdinalIgnoreCase);

                        var modelMissing = new List<string>();
                        var modelResolved = new List<string>();
                        foreach (var texRef in analysis.ReferencedTextures)
                        {
                            var key = NormalizeKey(texRef);
                            if (string.IsNullOrEmpty(key)) continue;
                            referencedKeys.Add(key);
                            if (embeddedKeys.Contains(key) || availableByKey.ContainsKey(key))
                            {
                                modelResolved.Add(texRef);
                            }
                            else
                            {
                                modelMissing.Add(texRef);
                                missingSet.Add($"{RpfWorkspaceService.NormalizeRelative(rpf, modelEntry.Path)} -> {texRef}");
                            }
                        }

                        report.ModelTextureMappings.Add(new
                        {
                            model = RpfWorkspaceService.NormalizeRelative(rpf, modelEntry.Path),
                            format = analysis.Identity.FormatCode,
                            embeddedCount = embeddedKeys.Count,
                            resolvedExternalOrEmbedded = modelResolved,
                            missing = modelMissing
                        });
                    }
                    catch { }
                }

                report.MissingTextureReferences = missingSet.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
                report.UnusedTextures = allYtdTextures
                    .Where(t => !referencedKeys.Contains(NormalizeKey(t.Name)))
                    .ToList();

                return report;
            }, ct).ConfigureAwait(false);
        }

        public async Task<List<object>> FindSimilarTexturesAsync(string archivePath, string targetTextureName, int maxResults = 25, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(targetTextureName))
                throw new ArgumentException("Target texture name is required.");

            var all = await SearchTexturesInArchiveAsync(archivePath, null, null, null, null, 200, ct).ConfigureAwait(false);
            var targetKey = NormalizeKey(targetTextureName);
            var targetRole = InferTextureRole(targetTextureName);
            var targetTokens = TokenizeName(targetTextureName);
            var exact = all.FirstOrDefault(t => string.Equals(NormalizeKey(t.Name), targetKey, StringComparison.OrdinalIgnoreCase));

            var scored = new List<(int Score, TextureDescriptorDto Texture, string Reason)>();
            foreach (var tex in all)
            {
                var key = NormalizeKey(tex.Name);
                if (string.Equals(key, targetKey, StringComparison.OrdinalIgnoreCase)) continue;

                var score = 0;
                var reasons = new List<string>();
                var tokens = TokenizeName(tex.Name);
                var overlap = targetTokens.Intersect(tokens, StringComparer.OrdinalIgnoreCase).Count();
                if (overlap > 0)
                {
                    score += overlap * 30;
                    reasons.Add($"{overlap} shared name tokens");
                }
                if (string.Equals(tex.InferredRole, targetRole, StringComparison.OrdinalIgnoreCase) && targetRole != "Unknown")
                {
                    score += 15;
                    reasons.Add("same role (" + targetRole + ")");
                }
                if (exact != null && tex.Width == exact.Width && tex.Height == exact.Height)
                {
                    score += 20;
                    reasons.Add($"same resolution ({tex.Width}x{tex.Height})");
                }
                if (exact != null && string.Equals(tex.Format, exact.Format, StringComparison.OrdinalIgnoreCase))
                {
                    score += 10;
                    reasons.Add("same format (" + tex.Format + ")");
                }

                if (score >= 25)
                {
                    scored.Add((score, tex, string.Join(", ", reasons)));
                }
            }

            return scored
                .OrderByDescending(x => x.Score)
                .Take(Math.Clamp(maxResults, 1, 100))
                .Select(x => (object)new
                {
                    similarityScore = x.Score,
                    reason = x.Reason,
                    texture = x.Texture
                })
                .ToList();
        }

        private AssetAnalysisDto AnalyzeLoadedEntry(RpfFileEntry entry, byte[] data, string archivePath, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var ext = Path.GetExtension(entry.Name ?? string.Empty).ToLowerInvariant();
            var id = BuildIdentity(entry.Name, entry.Path, archivePath, entry.GetFileSize(), entry.IsEncrypted, null,
                new ArchiveEntryDto
                {
                    Name = entry.Name,
                    Path = entry.Path,
                    RelativePath = entry.Path,
                    SizeBytes = entry.GetFileSize(),
                    IsEncrypted = entry.IsEncrypted,
                    EntryKind = entry is RpfResourceFileEntry ? "resource" : "binary",
                    ResourceVersion = entry is RpfResourceFileEntry rfe ? (uint?)rfe.Version : null,
                    SystemSizeBytes = (entry as RpfResourceFileEntry)?.SystemSize,
                    GraphicsSizeBytes = (entry as RpfResourceFileEntry)?.GraphicsSize
                });

            var analysis = new AssetAnalysisDto
            {
                Identity = id,
                Explanation = id.Purpose
            };

            switch (ext)
            {
                case ".ydr":
                case ".ydd":
                case ".yft":
                    AnalyzeModelAsset(entry, data, analysis);
                    break;
                case ".ytd":
                    AnalyzeYtdAsset(entry, data, analysis);
                    break;
                case ".ybn":
                    AnalyzeYbnAsset(entry, data, analysis);
                    break;
                case ".ymap":
                    AnalyzeYmapAsset(entry, data, analysis);
                    break;
                case ".ytyp":
                    AnalyzeYtypAsset(entry, data, analysis);
                    break;
                case ".ymt":
                    AnalyzeYmtAsset(entry, data, analysis);
                    break;
                case ".ycd":
                    AnalyzeYcdAsset(entry, data, analysis);
                    break;
                case ".ypt":
                    AnalyzeYptAsset(entry, data, analysis);
                    break;
                case ".fxc":
                    AnalyzeFxcAsset(entry, data, analysis);
                    break;
                case ".awc":
                    AnalyzeAwcAsset(entry, data, analysis);
                    break;
                case ".ysc":
                    analysis.Metadata["parserImplemented"] = false;
                    analysis.Metadata["rawByteLength"] = data.LongLength;
                    analysis.Metadata["rsc7Version"] = entry is RpfResourceFileEntry yscRfe ? (uint?)yscRfe.Version : null;
                    analysis.Metadata["isEncrypted"] = entry.IsEncrypted;
                    analysis.Warnings.Add(
                        "YSC bytecode parsing/decompilation is NOT implemented in CodeWalker.Core; only container and RSC7 header metadata are reported.");
                    break;
                case ".rpf":
                    analysis.Metadata["note"] = "Nested RPF archive entry. Use rpf_get_archive_info / rpf_list_directory to inspect its contents.";
                    break;
                default:
                    analysis.Metadata["rawByteLength"] = data.LongLength;
                    analysis.Warnings.Add($"No specialized CodeWalker parser invoked for '{ext}'; raw entry metadata returned.");
                    break;
            }

            return analysis;
        }

        private static void AnalyzeModelAsset(RpfFileEntry entry, byte[] data, AssetAnalysisDto analysis)
        {
            var adapter = new ModelViewerSceneAdapter(null, null, null);
            var session = adapter.Open(entry, data);

            var totalVerts = session.Meshes.Sum(m => (long)m.VerticesCount);
            var totalTris = session.Meshes.Sum(m => (long)m.TrianglesCount);
            var lods = session.Meshes.Select(m => m.LodName).Where(s => !string.IsNullOrEmpty(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var drawables = session.EnumerateDrawables().ToList();
            var totalBones = drawables.Sum(d => d.Skeleton?.Bones?.Count ?? 0);

            analysis.Metadata["documentKind"] = session.Kind.ToString();
            analysis.Metadata["drawableCount"] = drawables.Count;
            analysis.Metadata["meshCount"] = session.Meshes.Count;
            analysis.Metadata["vertexCount"] = totalVerts;
            analysis.Metadata["triangleCount"] = totalTris;
            analysis.Metadata["lodLevels"] = lods;
            analysis.Metadata["boneCount"] = totalBones;
            analysis.Metadata["materialCount"] = session.Materials.Count;
            analysis.Metadata["hasLights"] = session.HasLights;
            if (session.DocumentBounds?.IsValid == true)
            {
                analysis.Metadata["boundingSphereCenter"] = new[] { session.DocumentBounds.Center.X, session.DocumentBounds.Center.Y, session.DocumentBounds.Center.Z };
                analysis.Metadata["boundingSphereRadius"] = session.DocumentBounds.Radius;
            }

            var firstDrawable = drawables.FirstOrDefault();
            if (firstDrawable != null)
            {
                analysis.Metadata["boundingBoxMin"] = new[] { firstDrawable.BoundingBoxMin.X, firstDrawable.BoundingBoxMin.Y, firstDrawable.BoundingBoxMin.Z };
                analysis.Metadata["boundingBoxMax"] = new[] { firstDrawable.BoundingBoxMax.X, firstDrawable.BoundingBoxMax.Y, firstDrawable.BoundingBoxMax.Z };
            }

            // Embedded textures
            foreach (var texSet in session.TextureSets)
            {
                var items = texSet?.TextureDictionary?.Textures?.data_items;
                if (items == null) continue;
                foreach (var tex in items)
                {
                    if (tex == null) continue;
                    analysis.Textures.Add(BuildTextureDto(tex, texSet.DisplayName ?? entry.Name, entry.Path));
                }
            }

            var refSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var missingSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var mat in session.Materials)
            {
                var matDto = new MaterialDescriptorDto
                {
                    MaterialName = mat.DisplayName ?? mat.ShaderName ?? "Material",
                    ShaderName = mat.ShaderName ?? string.Empty,
                    ShaderFileName = mat.ShaderFileName ?? string.Empty,
                    ShaderFileHash = mat.ShaderFileHash,
                    RenderBucket = mat.RenderBucket,
                    ShaderBucket = mat.ShaderBucket ?? string.Empty,
                    ParameterCount = mat.Shader?.ParameterCount ?? 0,
                    SourceEntryPath = entry.Path
                };

                foreach (var tr in mat.TextureReferences)
                {
                    var name = tr.DisplayName ?? tr.TextureRef?.Name ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        matDto.TextureReferences.Add(name);
                        refSet.Add(name);
                    }
                    if (!string.IsNullOrWhiteSpace(tr.SamplerName))
                        matDto.SamplerNames.Add(tr.SamplerName);

                    if (tr.ResolvedTexture == null && !string.IsNullOrWhiteSpace(name))
                    {
                        matDto.MissingTextures.Add(name);
                        missingSet.Add(name);
                    }
                }
                analysis.Materials.Add(matDto);
            }

            analysis.ReferencedTextures.AddRange(refSet.OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
            analysis.Dependencies.AddRange(refSet.Select(t => "texture:" + t));
            analysis.MissingDependencies.AddRange(missingSet.OrderBy(s => s, StringComparer.OrdinalIgnoreCase));

            if (session.Yft?.Fragment != null)
            {
                var frag = session.Yft.Fragment;
                analysis.Metadata["fragmentHasCloth"] = frag.DrawableCloth != null;
                analysis.Metadata["fragmentPhysicsChildren"] = frag.PhysicsLODGroup?.PhysicsLOD1?.Children?.data_items?.Length ?? 0;
            }
        }

        private static void AnalyzeYtdAsset(RpfFileEntry entry, byte[] data, AssetAnalysisDto analysis)
        {
            var ytd = RpfFile.GetFile<YtdFile>(entry, data);
            var textures = ExtractTextureDescriptors(ytd, entry.Name, entry.Path);
            analysis.Textures.AddRange(textures);
            analysis.Metadata["textureCount"] = textures.Count;
            analysis.Metadata["totalMemoryBytes"] = textures.Sum(t => t.MemoryUsageBytes);
            analysis.Metadata["formats"] = textures.Select(t => t.Format).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            analysis.Metadata["maxResolution"] = textures.Count > 0
                ? $"{textures.MaxBy(t => (long)t.Width * t.Height).Width}x{textures.MaxBy(t => (long)t.Width * t.Height).Height}"
                : "0x0";
            analysis.Metadata["roleBreakdown"] = textures
                .GroupBy(t => t.InferredRole)
                .ToDictionary(g => g.Key, g => g.Count());
        }

        private static void AnalyzeYbnAsset(RpfFileEntry entry, byte[] data, AssetAnalysisDto analysis)
        {
            var ybn = RpfFile.GetFile<YbnFile>(entry, data);
            var b = ybn?.Bounds;
            if (b == null)
            {
                analysis.Warnings.Add("YBN bounds block was null.");
                return;
            }
            analysis.Metadata["boundsType"] = b.Type.ToString();
            analysis.Metadata["boxMin"] = new[] { b.BoxMin.X, b.BoxMin.Y, b.BoxMin.Z };
            analysis.Metadata["boxMax"] = new[] { b.BoxMax.X, b.BoxMax.Y, b.BoxMax.Z };
            analysis.Metadata["sphereCenter"] = new[] { b.SphereCenter.X, b.SphereCenter.Y, b.SphereCenter.Z };
            analysis.Metadata["sphereRadius"] = b.SphereRadius;

            if (b is BoundComposite comp)
            {
                var children = comp.Children?.data_items ?? Array.Empty<Bounds>();
                analysis.Metadata["compositeChildCount"] = children.Length;
                analysis.Metadata["childTypes"] = children.Where(c => c != null).GroupBy(c => c.Type.ToString()).ToDictionary(g => g.Key, g => g.Count());
            }
            else if (b is BoundGeometry geom)
            {
                analysis.Metadata["verticesCount"] = geom.VerticesCount;
                analysis.Metadata["polygonsCount"] = geom.PolygonsCount;
                analysis.Metadata["materialsCount"] = geom.MaterialsCount;
            }
        }

        private static void AnalyzeYmapAsset(RpfFileEntry entry, byte[] data, AssetAnalysisDto analysis)
        {
            var ymap = RpfFile.GetFile<YmapFile>(entry, data);
            var entities = ymap?.AllEntities ?? Array.Empty<YmapEntityDef>();
            analysis.Metadata["name"] = ymap?.CMapData.name.ToString() ?? entry.Name;
            analysis.Metadata["parent"] = ymap?.CMapData.parent.ToString() ?? string.Empty;
            analysis.Metadata["flags"] = ymap?.CMapData.flags ?? 0;
            analysis.Metadata["contentFlags"] = ymap?.CMapData.contentFlags ?? 0;
            analysis.Metadata["entityCount"] = entities.Length;
            analysis.Metadata["carGeneratorCount"] = ymap?.CarGenerators?.Length ?? 0;
            analysis.Metadata["boxOccluderCount"] = ymap?.BoxOccluders?.Length ?? 0;
            analysis.Metadata["occludeModelCount"] = ymap?.OccludeModels?.Length ?? 0;
            analysis.Metadata["streamingExtentsMin"] = new[] { ymap.CMapData.streamingExtentsMin.X, ymap.CMapData.streamingExtentsMin.Y, ymap.CMapData.streamingExtentsMin.Z };
            analysis.Metadata["streamingExtentsMax"] = new[] { ymap.CMapData.streamingExtentsMax.X, ymap.CMapData.streamingExtentsMax.Y, ymap.CMapData.streamingExtentsMax.Z };

            var uniqueArchetypes = entities
                .Select(e => e?._CEntityDef.archetypeName.ToString())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            analysis.Metadata["uniqueArchetypeCount"] = uniqueArchetypes.Count;
            analysis.Metadata["sampleArchetypes"] = uniqueArchetypes.Take(30).ToList();

            foreach (var arch in uniqueArchetypes.Take(200))
                analysis.Dependencies.Add("archetype:" + arch);
            if (ymap?.physicsDictionaries != null)
            {
                foreach (var pd in ymap.physicsDictionaries)
                    analysis.Dependencies.Add("ybn:" + pd);
            }
            if (ymap?.CMapData.parent.Hash != 0)
                analysis.Dependencies.Add("ymap_parent:" + ymap.CMapData.parent);
        }

        private static void AnalyzeYtypAsset(RpfFileEntry entry, byte[] data, AssetAnalysisDto analysis)
        {
            var ytyp = RpfFile.GetFile<YtypFile>(entry, data);
            var archetypes = ytyp?.AllArchetypes ?? Array.Empty<Archetype>();
            analysis.Metadata["mapTypesName"] = ytyp?.CMapTypes.name.ToString() ?? entry.Name;
            analysis.Metadata["archetypeCount"] = archetypes.Length;
            analysis.Metadata["mloCount"] = archetypes.OfType<MloArchetype>().Count();
            analysis.Metadata["timeArchetypeCount"] = archetypes.OfType<TimeArchetype>().Count();
            analysis.Metadata["archetypes"] = archetypes.Take(40).Select(a => new
            {
                name = a.Name,
                assetName = a.AssetName,
                type = a.Type.ToString(),
                textureDict = a.TextureDict.ToString(),
                drawableDict = a.DrawableDict.ToString(),
                clipDict = a.ClipDict.ToString(),
                lodDist = a.LodDist
            }).ToList();

            var deps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in archetypes)
            {
                if (a.TextureDict.Hash != 0) deps.Add("ytd:" + a.TextureDict);
                if (a.DrawableDict.Hash != 0) deps.Add("ydd:" + a.DrawableDict);
                if (a.ClipDict.Hash != 0) deps.Add("ycd:" + a.ClipDict);
                if (a._BaseArchetypeDef.physicsDictionary.Hash != 0) deps.Add("ybn:" + a._BaseArchetypeDef.physicsDictionary);
                if (!string.IsNullOrWhiteSpace(a.AssetName)) deps.Add("asset:" + a.AssetName);
            }
            analysis.Dependencies.AddRange(deps.OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
        }

        private static void AnalyzeYmtAsset(RpfFileEntry entry, byte[] data, AssetAnalysisDto analysis)
        {
            var ymt = RpfFile.GetFile<YmtFile>(entry, data);
            analysis.Metadata["ymtFormat"] = ymt?.FileFormat.ToString() ?? "Unknown";
            analysis.Metadata["contentType"] = ymt?.ContentType.ToString() ?? "None";
            analysis.Metadata["hasMeta"] = ymt?.Meta != null;
            analysis.Metadata["hasPso"] = ymt?.Pso != null;
            analysis.Metadata["hasRbf"] = ymt?.Rbf != null;
            if (ymt?.CMapParentTxds != null)
            {
                analysis.Metadata["parentTxdMappingsCount"] = ymt.CMapParentTxds.Count;
                analysis.Metadata["sampleParentTxds"] = ymt.CMapParentTxds.Take(25).ToDictionary(k => k.Key, v => v.Value);
                foreach (var kv in ymt.CMapParentTxds.Take(100))
                    analysis.Dependencies.Add($"parent_txd:{kv.Key}->{kv.Value}");
            }
            if (ymt?.Meta != null)
            {
                var rootBlock = ymt.Meta.GetRootBlock();
                if (rootBlock != null)
                    analysis.Metadata["metaRootStructure"] = rootBlock.StructureNameHash.ToString();
            }
        }

        private static void AnalyzeYcdAsset(RpfFileEntry entry, byte[] data, AssetAnalysisDto analysis)
        {
            var ycd = RpfFile.GetFile<YcdFile>(entry, data);
            var clips = ycd?.ClipMapEntries ?? Array.Empty<ClipMapEntry>();
            var anims = ycd?.AnimMapEntries ?? Array.Empty<AnimationMapEntry>();
            analysis.Metadata["clipCount"] = clips.Length;
            analysis.Metadata["animationCount"] = anims.Length;
            analysis.Metadata["sampleClips"] = clips.Take(25).Select(c => new
            {
                name = c?.Clip?.Name ?? c?.Clip?.ShortName ?? c?.Hash.ToString(),
                shortName = c?.Clip?.ShortName ?? string.Empty
            }).ToList();
            analysis.Metadata["sampleAnimations"] = anims.Take(25).Select(a => new
            {
                hash = a?.Hash.ToString() ?? string.Empty,
                frames = a?.Animation?.Frames ?? 0,
                durationSeconds = a?.Animation?.Duration ?? 0f,
                boneTrackCount = a?.Animation?.BoneIds?.data_items?.Length ?? 0
            }).ToList();
        }

        private static void AnalyzeYptAsset(RpfFileEntry entry, byte[] data, AssetAnalysisDto analysis)
        {
            var ypt = RpfFile.GetFile<YptFile>(entry, data);
            analysis.Metadata["effectCount"] = ypt?.AllEffects?.Length ?? 0;
            analysis.Metadata["drawableCount"] = ypt?.DrawableDict?.Count ?? 0;
            var texItems = ypt?.PtfxList?.TextureDictionary?.Textures?.data_items;
            if (texItems != null)
            {
                foreach (var tex in texItems.Where(t => t != null))
                    analysis.Textures.Add(BuildTextureDto(tex, entry.Name, entry.Path));
            }
            analysis.Metadata["textureCount"] = analysis.Textures.Count;
        }

        private static void AnalyzeFxcAsset(RpfFileEntry entry, byte[] data, AssetAnalysisDto analysis)
        {
            var fxc = RpfFile.GetFile<FxcFile>(entry, data);
            analysis.Metadata["shaderName"] = fxc?.Name ?? entry.Name;
            analysis.Metadata["shaderCount"] = fxc?.Shaders?.Length ?? 0;
            analysis.Metadata["techniqueCount"] = fxc?.Techniques?.Length ?? 0;
        }

        private static void AnalyzeAwcAsset(RpfFileEntry entry, byte[] data, AssetAnalysisDto analysis)
        {
            var awc = RpfFile.GetFile<AwcFile>(entry, data);
            analysis.Metadata["streamCount"] = awc?.Streams?.Length ?? 0;
            analysis.Metadata["multiChannel"] = awc?.MultiChannelFlag ?? false;
        }

        private static List<TextureDescriptorDto> ExtractTextureDescriptors(YtdFile ytd, string sourceFile, string sourceEntryPath)
        {
            var list = new List<TextureDescriptorDto>();
            var items = ytd?.TextureDict?.Textures?.data_items;
            if (items == null) return list;
            foreach (var tex in items)
            {
                if (tex == null) continue;
                list.Add(BuildTextureDto(tex, sourceFile, sourceEntryPath));
            }
            return list;
        }

        private static TextureDescriptorDto BuildTextureDto(Texture tex, string sourceFile, string sourceEntryPath)
        {
            return new TextureDescriptorDto
            {
                Name = tex.Name ?? tex.NameHash.ToString(),
                NameHash = tex.NameHash,
                Width = tex.Width,
                Height = tex.Height,
                MipLevels = tex.Levels,
                Format = tex.Format.ToString(),
                MemoryUsageBytes = tex.MemoryUsage,
                Usage = tex.Usage.ToString(),
                InferredRole = InferTextureRole(tex.Name),
                SourceFile = sourceFile ?? string.Empty,
                SourceEntryPath = sourceEntryPath ?? string.Empty
            };
        }

        public static string InferTextureRole(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "Unknown";
            var stem = Path.GetFileNameWithoutExtension(name.Trim()).ToLowerInvariant();
            if (stem.EndsWith("_n") || stem.EndsWith("_nrm") || stem.EndsWith("_normal") || stem.EndsWith("_bump") || stem.Contains("normal"))
                return "Normal";
            if (stem.EndsWith("_s") || stem.EndsWith("_spec") || stem.EndsWith("_specular") || stem.EndsWith("_rough") || stem.EndsWith("_metal"))
                return "Specular";
            if (stem.EndsWith("_m") || stem.EndsWith("_mask") || stem.EndsWith("_ao") || stem.EndsWith("_e") || stem.EndsWith("_emissive") || stem.EndsWith("_detail") || stem.EndsWith("_env") || stem.Contains("emissive"))
                return "Mask/Utility";
            if (stem.EndsWith("_d") || stem.EndsWith("_diff") || stem.EndsWith("_diffuse") || stem.EndsWith("_albedo") || stem.EndsWith("_col") || stem.Contains("_diff"))
                return "Diffuse";
            return "Diffuse/General";
        }

        private static AssetIdentificationDto BuildIdentity(
            string name,
            string path,
            string archivePath,
            long sizeBytes,
            bool isEncrypted,
            byte[] headerBytes,
            ArchiveEntryDto entryInfo)
        {
            var ext = Path.GetExtension(name ?? string.Empty).ToLowerInvariant();
            FormatCatalog.TryGetValue(ext, out var desc);

            var isRsc7 = entryInfo?.EntryKind == "resource";
            uint? version = entryInfo?.ResourceVersion;
            int? sysSize = entryInfo?.SystemSizeBytes;
            int? gfxSize = entryInfo?.GraphicsSizeBytes;

            if (headerBytes != null && headerBytes.Length >= 16 && BinaryPrimitives.ReadUInt32LittleEndian(headerBytes) == Rsc7Magic)
            {
                isRsc7 = true;
                version = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.AsSpan(4));
                sysSize = RpfResourceFileEntry.GetSizeFromFlags(BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.AsSpan(8)));
                gfxSize = RpfResourceFileEntry.GetSizeFromFlags(BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.AsSpan(12)));
            }

            return new AssetIdentificationDto
            {
                Name = name ?? string.Empty,
                Path = path ?? string.Empty,
                ArchivePath = archivePath,
                FormatCode = desc?.FormatCode ?? ext.TrimStart('.').ToUpperInvariant(),
                DisplayName = desc?.DisplayName ?? $"Unknown/Generic File ({ext})",
                Category = desc?.Category ?? "Generic",
                SupportLevel = desc?.SupportLevel ?? "MetadataOnly",
                ParserClass = desc?.ParserClass ?? "None",
                Purpose = desc?.Purpose ?? "Generic file inside GTA V workspace.",
                Limitations = desc?.Limitations,
                SizeBytes = sizeBytes,
                IsRsc7Resource = isRsc7,
                Rsc7Version = version,
                SystemSizeBytes = sysSize,
                GraphicsSizeBytes = gfxSize,
                IsEncrypted = isEncrypted,
                DomainHint = InferDomainHint(name, path)
            };
        }

        private static string InferDomainHint(string name, string path)
        {
            var combined = ((path ?? string.Empty) + " " + (name ?? string.Empty)).ToLowerInvariant();
            if (combined.Contains("vehicle") || combined.Contains("vehicles.rpf") || combined.Contains("_hi.yft") || combined.Contains("carcols"))
                return "vehicle";
            if (combined.Contains("ped") || combined.Contains("freemode") || combined.Contains("jbib_") || combined.Contains("lowr_") || combined.Contains("head_"))
                return "ped/clothing";
            if (combined.Contains("weapon") || combined.Contains("w_ar_") || combined.Contains("w_pi_") || combined.Contains("w_sr_"))
                return "weapon";
            if (combined.Contains("ymap") || combined.Contains("ytyp") || combined.Contains("levels\\gta5"))
                return "map/world";
            if (combined.Contains("script") || combined.EndsWith(".ysc"))
                return "script";
            if (combined.Contains("sfx") || combined.EndsWith(".awc"))
                return "audio";
            return "prop/general";
        }

        internal static (RpfFileEntry Entry, byte[] Decompressed) CreateVirtualEntryFromDisk(string fullPath, byte[] packed)
        {
            if (packed.Length >= 16 && BinaryPrimitives.ReadUInt32LittleEndian(packed) == Rsc7Magic)
            {
                var buffer = packed;
                var re = RpfFile.CreateResourceFileEntry(ref buffer, 0);
                re.Name = Path.GetFileName(fullPath);
                re.NameLower = re.Name.ToLowerInvariant();
                re.Path = fullPath;
                var decompressed = ResourceBuilder.Decompress(buffer);
                return (re, decompressed);
            }

            var be = new RpfBinaryFileEntry
            {
                Name = Path.GetFileName(fullPath),
                NameLower = Path.GetFileName(fullPath).ToLowerInvariant(),
                Path = fullPath,
                FileSize = (uint)Math.Min(packed.LongLength, uint.MaxValue),
                FileUncompressedSize = (uint)Math.Min(packed.LongLength, uint.MaxValue)
            };
            return (be, packed);
        }

        private static string NormalizeKey(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return string.Empty;
            var stem = Path.GetFileNameWithoutExtension(name.Trim()).ToLowerInvariant();
            return Regex.Replace(stem, @"[^a-z0-9_]+", string.Empty);
        }

        private static bool MatchesName(string candidate, string needleStem)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return false;
            var c = Path.GetFileNameWithoutExtension(candidate).ToLowerInvariant();
            return c == needleStem || c.Contains(needleStem, StringComparison.OrdinalIgnoreCase);
        }

        private static string[] TokenizeName(string name) =>
            Regex.Split(Path.GetFileNameWithoutExtension(name ?? string.Empty).ToLowerInvariant(), @"[^a-z0-9]+")
                .Where(t => t.Length >= 2)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
    }
}
