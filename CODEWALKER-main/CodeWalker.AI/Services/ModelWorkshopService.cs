// CodeWalker.AI/Services/ModelWorkshopService.cs
using CodeWalker.AI.Security;
using CodeWalker.GameFiles;
using CodeWalker.ModelViewer;
using Microsoft.Win32;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace CodeWalker.AI.Services
{
    public sealed class BlenderEnvironmentDto
    {
        public bool Installed { get; set; }
        public string ExecutablePath { get; set; }
        public string DetectedVersion { get; set; }
        public bool SollumzInstalled { get; set; }
        public string SollumzPath { get; set; }
        public List<string> DiscoveredInstallations { get; set; } = new List<string>();
        public string SetupGuidance { get; set; }
    }

    public sealed class BlenderExportResultDto
    {
        public string SourceArchivePath { get; set; }
        public string SourceEntryPath { get; set; }
        public string OutputDirectory { get; set; }
        public string XmlFilePath { get; set; }
        public string ObjFilePath { get; set; }
        public string BlenderHelperScriptPath { get; set; }
        public List<string> CompanionFiles { get; set; } = new List<string>();
        public string Format { get; set; }
    }

    public sealed class XmlImportResultDto
    {
        public string SourceXmlPath { get; set; }
        public string CompiledBinaryPath { get; set; }
        public string TargetFormat { get; set; }
        public long BinarySizeBytes { get; set; }
        public bool ValidatedByCodeWalker { get; set; }
        public string ValidationSummary { get; set; }
    }

    public sealed class BlenderScriptResultDto
    {
        public string Template { get; set; }
        public string ScriptPath { get; set; }
        public string LaunchCommand { get; set; }
        public string PreviewSnippet { get; set; }
    }

    public sealed class GtaModelBudgetReportDto
    {
        public string AssetPath { get; set; }
        public string Format { get; set; }
        public bool Passed { get; set; }
        public int TotalMeshes { get; set; }
        public long TotalVertices { get; set; }
        public long TotalTriangles { get; set; }
        public int BoneCount { get; set; }
        public List<string> LodLevels { get; set; } = new List<string>();
        public List<string> Errors { get; set; } = new List<string>();
        public List<string> Warnings { get; set; } = new List<string>();
        public List<string> Recommendations { get; set; } = new List<string>();
    }

    /// <summary>
    /// Real GTA V 3D model creation & editing bridge between RPFWalker (CodeWalker XML / OBJ / binary RSC7)
    /// and Blender (+ Sollumz addon).
    /// </summary>
    public sealed class ModelWorkshopService
    {
        private readonly RpfWorkspaceService workspace;
        private readonly GtaAssetIntelligenceService assetIntel;
        private readonly McpSecurityPolicy security;

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        /// <summary>
        /// Full path -> SHA-256 of every Python script this process generated. model_open_in_blender only runs
        /// scripts listed here (and unmodified), so a read-only MCP client cannot use Blender --python to execute
        /// arbitrary code (e.g. a .py extracted from a downloaded mod).
        /// </summary>
        private static readonly ConcurrentDictionary<string, string> GeneratedScripts =
            new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Extensions model_import_from_xml may write (never .rpf/.exe/.dll/.asi or other host files).</summary>
        private static readonly HashSet<string> CompiledAssetExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".ydr", ".ydd", ".yft", ".ybn", ".ytd", ".ycd", ".ypt", ".ynd", ".ynv", ".yld", ".yed", ".ywr", ".yvr",
            ".awc", ".fxc", ".ypdb", ".yfd", ".mrf", ".rel", ".ymt", ".ymap", ".ytyp", ".ymf", ".cut", ".meta", ".dat"
        };

        /// <summary>Optional user-configured path to blender.exe (or folder containing it).</summary>
        public string CustomBlenderPath { get; set; }

        public ModelWorkshopService(
            RpfWorkspaceService workspace,
            GtaAssetIntelligenceService assetIntel,
            McpSecurityPolicy security)
        {
            this.workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
            this.assetIntel = assetIntel ?? throw new ArgumentNullException(nameof(assetIntel));
            this.security = security ?? throw new ArgumentNullException(nameof(security));
        }

        public BlenderEnvironmentDto DetectBlenderEnvironment()
        {
            var found = new List<string>();

            static void TryAddCandidate(List<string> list, string rawPath)
            {
                if (string.IsNullOrWhiteSpace(rawPath)) return;
                try
                {
                    var cleaned = rawPath.Trim().Trim('"').Trim();
                    if (cleaned.Length == 0) return;

                    // Only ever accept a real blender.exe: an MSI DisplayIcon (.ico under C:\Windows\Installer),
                    // "Blender Launcher.exe", blender-launcher.exe or an uninstaller is mapped to a sibling blender.exe.
                    string exe;
                    if (Directory.Exists(cleaned))
                    {
                        exe = Path.Combine(cleaned, "blender.exe");
                    }
                    else if (string.Equals(Path.GetFileName(cleaned), "blender.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        exe = cleaned;
                    }
                    else
                    {
                        var parent = Path.GetDirectoryName(cleaned);
                        exe = string.IsNullOrEmpty(parent) ? null : Path.Combine(parent, "blender.exe");
                    }

                    if (exe != null && File.Exists(exe)) list.Add(Path.GetFullPath(exe));
                }
                catch { }
            }

            // 0. User-configured path in RPF Walker settings or BLENDER_EXECUTABLE env var
            TryAddCandidate(found, CustomBlenderPath);
            TryAddCandidate(found, Environment.GetEnvironmentVariable("BLENDER_EXECUTABLE"));

            // 1. Windows Registry (installed Blender in any custom folder, e.g. E:\blemder\)
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
                    {
                        using var uninstall = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                        if (uninstall == null) continue;
                        foreach (var subName in uninstall.GetSubKeyNames())
                        {
                            try
                            {
                                using var sub = uninstall.OpenSubKey(subName);
                                var name = sub?.GetValue("DisplayName") as string;
                                if (string.IsNullOrWhiteSpace(name) ||
                                    !name.TrimStart().StartsWith("Blender", StringComparison.OrdinalIgnoreCase) ||
                                    name.Contains("Launcher", StringComparison.OrdinalIgnoreCase))
                                    continue;
                                TryAddCandidate(found, sub.GetValue("InstallLocation") as string);
                                var icon = sub.GetValue("DisplayIcon") as string;
                                if (!string.IsNullOrWhiteSpace(icon))
                                {
                                    var comma = icon.IndexOf(',');
                                    TryAddCandidate(found, comma > 0 ? icon[..comma] : icon);
                                }
                            }
                            catch { }
                        }
                    }

                    using var blendCmd = Registry.ClassesRoot.OpenSubKey(@"blendfile\shell\open\command");
                    var cmd = blendCmd?.GetValue(null) as string;
                    if (!string.IsNullOrWhiteSpace(cmd))
                    {
                        var exeEnd = cmd.IndexOf("blender.exe", StringComparison.OrdinalIgnoreCase);
                        if (exeEnd >= 0)
                        {
                            var slice = cmd[..(exeEnd + "blender.exe".Length)].Trim().Trim('"');
                            TryAddCandidate(found, slice);
                        }
                    }
                }
                catch { }
            }

            // 2. Check standard Windows Program Files install folders
            foreach (var root in new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Blender Foundation"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Blender Foundation"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Blender Foundation")
            })
            {
                if (!Directory.Exists(root)) continue;
                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(root, "Blender*").OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                    {
                        TryAddCandidate(found, Path.Combine(dir, "blender.exe"));
                    }
                }
                catch { }
            }

            // 3. Check Steam default Blender install
            TryAddCandidate(found, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam", "steamapps", "common", "Blender", "blender.exe"));

            // 4. Check PATH
            var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                TryAddCandidate(found, Path.Combine(dir.Trim(), "blender.exe"));
            }

            found = found.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var primary = found.FirstOrDefault();

            // Check Sollumz addon under %APPDATA%\Blender Foundation\Blender\<ver>\scripts\addons or extensions
            string sollumzPath = null;
            var appDataBlender = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Blender Foundation", "Blender");
            if (Directory.Exists(appDataBlender))
            {
                try
                {
                    foreach (var verDir in Directory.EnumerateDirectories(appDataBlender).OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                    {
                        foreach (var sub in new[]
                        {
                            Path.Combine(verDir, "scripts", "addons", "Sollumz"),
                            Path.Combine(verDir, "scripts", "addons", "sollumz"),
                            Path.Combine(verDir, "extensions", "user_default", "sollumz")
                        })
                        {
                            if (Directory.Exists(sub))
                            {
                                sollumzPath = sub;
                                break;
                            }
                        }
                        if (sollumzPath != null) break;
                    }
                }
                catch { }
            }

            string version = null;
            if (primary != null)
            {
                try
                {
                    var fvi = FileVersionInfo.GetVersionInfo(primary);
                    if (!string.IsNullOrWhiteSpace(fvi.ProductVersion))
                        version = "Blender " + fvi.ProductVersion.Trim();
                    else if (!string.IsNullOrWhiteSpace(fvi.FileVersion))
                        version = "Blender " + fvi.FileVersion.Trim();
                }
                catch { }
                version ??= Path.GetFileName(Path.GetDirectoryName(primary));
            }

            return new BlenderEnvironmentDto
            {
                Installed = primary != null,
                ExecutablePath = primary,
                DetectedVersion = version,
                SollumzInstalled = sollumzPath != null,
                SollumzPath = sollumzPath,
                DiscoveredInstallations = found,
                SetupGuidance = primary == null
                    ? "Blender not detected. Install Blender 4.x (https://www.blender.org/download/) and the Sollumz addon (https://github.com/Skylumz/Sollumz) to edit/create GTA V .ydr/.ydd/.yft/.ybn models."
                    : sollumzPath == null
                        ? "Blender detected, but Sollumz addon was not found in %APPDATA%\\Blender Foundation\\Blender. Install Sollumz to import/export CodeWalker XML (.ydr.xml/.yft.xml) directly."
                        : "Blender + Sollumz ready for direct CodeWalker XML round-trip modeling."
            };
        }

        /// <summary>
        /// Exports a GTA V model/asset from an RPF archive or local file into CodeWalker XML (+ DDS textures)
        /// and optionally Wavefront OBJ + a ready-to-run Blender import script.
        /// </summary>
        public async Task<BlenderExportResultDto> ExportForBlenderAsync(
            string archivePath,
            string entryPath,
            string localFilePath,
            string outputDirectory,
            bool exportObj = true,
            CancellationToken ct = default)
        {
            var safeOutDir = security.ValidateFileSystemPath(outputDirectory, mustExist: false, expectDirectory: true);
            Directory.CreateDirectory(safeOutDir);

            RpfFileEntry entry;
            byte[] decompressedData;
            string effectiveArchive = null;

            if (!string.IsNullOrWhiteSpace(localFilePath))
            {
                var fullLocal = security.ValidateFileSystemPath(localFilePath, mustExist: true);
                var localLength = new FileInfo(fullLocal).Length;
                if (localLength > security.MaxInspectionFileBytes)
                    throw new InvalidOperationException($"File '{Path.GetFileName(fullLocal)}' is {localLength:N0} bytes, which exceeds the max inspection limit ({security.MaxInspectionFileBytes:N0} bytes).");
                if (localLength < 16)
                    throw new InvalidDataException($"File '{Path.GetFileName(fullLocal)}' is only {localLength} bytes and cannot be a GTA V asset.");

                var packed = await File.ReadAllBytesAsync(fullLocal, ct).ConfigureAwait(false);
                // RSC7 resources are decompressed; headerless files (raw extracts, loose PSO .ymt, ...) become
                // binary entries instead of being fed to the deflate decompressor.
                (entry, decompressedData) = GtaAssetIntelligenceService.CreateVirtualEntryFromDisk(fullLocal, packed);
            }
            else
            {
                var rpf = await workspace.EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);
                effectiveArchive = rpf.GetPhysicalFilePath();
                var loaded = await workspace.ReadEntryBytesAsync(effectiveArchive, entryPath, includeResourceHeader: false, ct).ConfigureAwait(false);
                entry = loaded.Entry;
                decompressedData = loaded.RawDecompressedBytes;
            }

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var xml = MetaXml.GetXml(entry, decompressedData, out var newFileName, safeOutDir);
                if (string.IsNullOrWhiteSpace(xml))
                    throw new NotSupportedException($"Asset '{entry.Name}' could not be converted to CodeWalker XML.");

                var xmlName = string.IsNullOrWhiteSpace(newFileName) ? entry.Name + ".xml" : newFileName;
                var xmlPath = Path.Combine(safeOutDir, Path.GetFileName(xmlName));
                File.WriteAllText(xmlPath, xml, new UTF8Encoding(false));

                string objPath = null;
                var ext = Path.GetExtension(entry.Name ?? string.Empty).ToLowerInvariant();
                if (exportObj && ext is ".ydr" or ".ydd" or ".yft")
                {
                    objPath = Path.Combine(safeOutDir, Path.GetFileNameWithoutExtension(entry.Name) + ".obj");
                    ExportDrawablesToObj(entry, decompressedData, objPath);
                }

                // Generate ready-to-run Blender helper script
                var scriptPath = Path.Combine(safeOutDir, "open_in_blender.py");
                WriteGeneratedScript(scriptPath, BuildBlenderImportScript(xmlPath, objPath));

                var companions = Directory.EnumerateFiles(safeOutDir, "*", SearchOption.AllDirectories)
                    .Where(f => !string.Equals(f, xmlPath, StringComparison.OrdinalIgnoreCase) &&
                                !string.Equals(f, objPath, StringComparison.OrdinalIgnoreCase) &&
                                !string.Equals(f, scriptPath, StringComparison.OrdinalIgnoreCase))
                    .Take(200)
                    .ToList();

                return new BlenderExportResultDto
                {
                    SourceArchivePath = effectiveArchive,
                    SourceEntryPath = entryPath ?? localFilePath,
                    OutputDirectory = safeOutDir,
                    XmlFilePath = xmlPath,
                    ObjFilePath = objPath,
                    BlenderHelperScriptPath = scriptPath,
                    CompanionFiles = companions,
                    Format = ext.TrimStart('.').ToUpperInvariant()
                };
            }, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Compiles an edited CodeWalker XML (.ydr.xml / .ydd.xml / .yft.xml / .ybn.xml / .ytd.xml)
        /// back into a binary GTA V RSC7 asset and validates it by re-parsing via CodeWalker.Core.
        /// </summary>
        public async Task<XmlImportResultDto> CompileFromXmlAsync(
            string sourceXmlPath,
            string outputDirectory,
            CancellationToken ct = default)
        {
            var safeXml = security.ValidateFileSystemPath(sourceXmlPath, mustExist: true);
            var safeOutDir = security.ValidateFileSystemPath(outputDirectory, mustExist: false, expectDirectory: true);
            Directory.CreateDirectory(safeOutDir);

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var fileName = Path.GetFileName(safeXml);
                var lowerName = fileName.ToLowerInvariant();
                if (!lowerName.EndsWith(".xml", StringComparison.Ordinal))
                    throw new ArgumentException("Source file must have .xml extension (e.g., model.ydr.xml or textures.ytd.xml).");

                var format = XmlMeta.GetXMLFormat(lowerName, out var trimLength);
                if (trimLength <= 0 || trimLength >= fileName.Length)
                    throw new NotSupportedException($"Unsupported CodeWalker XML filename '{fileName}'. Expected suffix like .ydr.xml, .ydd.xml, .yft.xml, .ybn.xml, or .ytd.xml.");

                var targetName = fileName[..^trimLength];
                var targetExt = Path.GetExtension(targetName);
                if (!CompiledAssetExtensions.Contains(targetExt) ||
                    (string.Equals(targetExt, ".dat", StringComparison.OrdinalIgnoreCase) && format is not (MetaFormat.Heightmap or MetaFormat.CacheFile)))
                {
                    throw new NotSupportedException(
                        $"Refusing to compile '{fileName}' into '{targetName}': '{targetExt}' is not a GTA V asset type this tool writes " +
                        "(expected e.g. .ydr/.ydd/.yft/.ybn/.ytd/.ymt/.ymap/.ytyp). Archives, executables and DLLs are never written.");
                }
                var inputStem = safeXml[..^trimLength];
                inputStem = Path.Combine(
                    Path.GetDirectoryName(inputStem) ?? string.Empty,
                    Path.GetFileNameWithoutExtension(inputStem) ?? string.Empty);

                var doc = new XmlDocument { XmlResolver = null };
                doc.LoadXml(File.ReadAllText(safeXml));
                var compiledBytes = XmlMeta.GetData(doc, format, inputStem);
                if (compiledBytes == null || compiledBytes.Length == 0)
                    throw new InvalidDataException($"CodeWalker XmlMeta failed to compile '{fileName}' ({XmlMeta.GetXMLFormatName(format)}).");

                var outputPath = Path.Combine(safeOutDir, targetName);
                File.WriteAllBytes(outputPath, compiledBytes);

                // Validate compiled binary by re-parsing through CodeWalker.Core
                var validated = false;
                string summary;
                try
                {
                    var probe = assetIntel.AnalyzeAssetAsync(null, null, outputPath, ct).GetAwaiter().GetResult();
                    if (probe?.Identity == null)
                    {
                        summary = $"Compiled ({compiledBytes.Length:N0} bytes), but CodeWalker.Core could not identify the result.";
                    }
                    else
                    {
                        // Release builds of CodeWalker.Core swallow parse errors (Drawable/TextureDictionary == null),
                        // so a successful AnalyzeAssetAsync alone proves nothing: check the parsed content too.
                        var problems = FindCompiledContentProblems(probe);
                        validated = problems.Count == 0;
                        summary = validated
                            ? $"Compiled & verified {probe.Identity.FormatCode} ({compiledBytes.Length:N0} bytes)."
                            : $"Compiled {probe.Identity.FormatCode} ({compiledBytes.Length:N0} bytes), but re-parsing it with CodeWalker.Core found: {string.Join("; ", problems)}. Fix the XML before packing this file into an archive.";
                    }
                }
                catch (Exception ex)
                {
                    summary = $"Compiled ({compiledBytes.Length:N0} bytes), validation warning: {ex.Message}";
                }

                return new XmlImportResultDto
                {
                    SourceXmlPath = safeXml,
                    CompiledBinaryPath = outputPath,
                    TargetFormat = XmlMeta.GetXMLFormatName(format),
                    BinarySizeBytes = compiledBytes.LongLength,
                    ValidatedByCodeWalker = validated,
                    ValidationSummary = summary
                };
            }, ct).ConfigureAwait(false);
        }

        public async Task<BlenderScriptResultDto> GenerateBlenderScriptAsync(
            string template,
            string outputScriptPath,
            string modelName = "custom_gta_prop",
            string sourcePath = null,
            CancellationToken ct = default)
        {
            EnsureScriptSafePath(outputScriptPath, "output_script_path");
            var safeOut = security.ValidateFileSystemPath(outputScriptPath, mustExist: false);
            if (!string.Equals(Path.GetExtension(safeOut), ".py", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"output_script_path must be a .py file (got '{Path.GetFileName(safeOut)}'). Blender scripts are never written over archives, executables or DLLs.");

            string safeSource = null;
            if (!string.IsNullOrWhiteSpace(sourcePath))
            {
                EnsureScriptSafePath(sourcePath, "source_path");
                safeSource = security.ValidateFileSystemPath(sourcePath, mustExist: false);
            }

            var dir = Path.GetDirectoryName(safeOut);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var cleanName = new string((modelName ?? "custom_gta_prop").Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_').ToArray());
            var key = (template ?? "create_gta_prop_template").Trim().ToLowerInvariant();
            string code = key switch
            {
                "import_sollumz_xml" => BuildBlenderImportScript(safeSource ?? "model.ydr.xml", null),
                "create_lod_decimate" => BuildLodDecimateScript(cleanName),
                "export_sollumz_xml" => BuildExportScript(cleanName, Path.GetDirectoryName(safeOut) ?? "."),
                _ => BuildGtaPropTemplateScript(cleanName)
            };

            await WriteGeneratedScriptAsync(safeOut, code, ct).ConfigureAwait(false);
            var env = DetectBlenderEnvironment();
            var blenderBin = env.Installed ? $"\"{env.ExecutablePath}\"" : "blender";

            return new BlenderScriptResultDto
            {
                Template = key,
                ScriptPath = safeOut,
                LaunchCommand = $"{blenderBin} --python \"{safeOut}\"",
                PreviewSnippet = code.Length > 700 ? code[..700] + "\n# ..." : code
            };
        }

        public object OpenInBlender(string scriptOrBlendOrObjPath)
        {
            var env = DetectBlenderEnvironment();
            if (!env.Installed)
            {
                return new
                {
                    launched = false,
                    blenderInstalled = false,
                    message = env.SetupGuidance
                };
            }

            var safePath = !string.IsNullOrWhiteSpace(scriptOrBlendOrObjPath)
                ? security.ValidateFileSystemPath(scriptOrBlendOrObjPath, mustExist: true)
                : null;

            var psi = new ProcessStartInfo
            {
                FileName = env.ExecutablePath,
                UseShellExecute = false
            };

            if (!string.IsNullOrWhiteSpace(safePath))
            {
                var ext = Path.GetExtension(safePath).ToLowerInvariant();
                switch (ext)
                {
                    case ".py":
                        // Run a private copy of the verified bytes, so the file cannot be swapped between the
                        // hash check and Blender reading it.
                        psi.ArgumentList.Add("--python");
                        psi.ArgumentList.Add(WriteTempScript("rpfwalker_run_", ReadVerifiedGeneratedScript(safePath)));
                        break;
                    case ".blend":
                        psi.ArgumentList.Add(safePath);
                        break;
                    case ".obj":
                        psi.ArgumentList.Add("--python");
                        psi.ArgumentList.Add(WriteTempScript("rpfwalker_open_obj_", Utf8NoBom.GetBytes(BuildBlenderImportScript(null, safePath))));
                        break;
                    case ".xml":
                        psi.ArgumentList.Add("--python");
                        psi.ArgumentList.Add(WriteTempScript("rpfwalker_open_xml_", Utf8NoBom.GetBytes(BuildBlenderImportScript(safePath, null))));
                        break;
                    default:
                        throw new NotSupportedException(
                            $"model_open_in_blender opens .blend, .obj, CodeWalker/Sollumz .xml and Python scripts generated by RPF Walker; " +
                            $"'{Path.GetFileName(safePath)}' is not supported. Convert binary assets with model_export_for_blender first.");
                }
            }

            using var proc = Process.Start(psi);
            int? pid = null;
            if (proc != null)
            {
                try { pid = proc.Id; } catch (InvalidOperationException) { }
            }

            return new
            {
                launched = proc != null,
                pid,
                blenderPath = env.ExecutablePath,
                sollumzInstalled = env.SollumzInstalled,
                openedFile = proc != null ? safePath : null
            };
        }

        private static List<string> FindCompiledContentProblems(AssetAnalysisDto probe)
        {
            var problems = new List<string>();
            static bool TryGetCount(Dictionary<string, object> meta, string key, out long value)
            {
                value = 0;
                if (meta == null || !meta.TryGetValue(key, out var raw) || raw == null) return false;
                try
                {
                    value = Convert.ToInt64(raw, CultureInfo.InvariantCulture);
                    return true;
                }
                catch
                {
                    return false;
                }
            }

            switch (probe.Identity.FormatCode)
            {
                case "YDR":
                case "YDD":
                case "YFT":
                    if (TryGetCount(probe.Metadata, "meshCount", out var meshes) && meshes <= 0) problems.Add("0 meshes");
                    if (TryGetCount(probe.Metadata, "vertexCount", out var verts) && verts <= 0) problems.Add("0 vertices");
                    break;
                case "YTD":
                    if (TryGetCount(probe.Metadata, "textureCount", out var textures) && textures <= 0) problems.Add("0 textures");
                    break;
            }
            return problems;
        }

        /// <summary>Rejects path characters that would let a value break out of a generated Python string.</summary>
        private static void EnsureScriptSafePath(string path, string argumentName)
        {
            if (path != null && path.IndexOfAny(new[] { '"', '\r', '\n', '\0' }) >= 0)
                throw new ArgumentException($"{argumentName} contains a quote or line break, which is not allowed in paths used by generated Blender scripts.", argumentName);
        }

        /// <summary>
        /// Emits a Python 3 string literal (ASCII-only, every quote/backslash/control/non-ASCII character escaped),
        /// so no path or name can terminate the literal and inject code into a generated script.
        /// </summary>
        internal static string PyStr(string value)
        {
            var sb = new StringBuilder("\"");
            foreach (var rune in (value ?? string.Empty).EnumerateRunes())
            {
                var v = rune.Value;
                if (v == '\\') sb.Append("\\\\");
                else if (v == '"') sb.Append("\\\"");
                else if (v < 0x20 || v == 0x7F) sb.Append("\\x").Append(v.ToString("x2", CultureInfo.InvariantCulture));
                else if (v > 0xFFFF) sb.Append("\\U").Append(v.ToString("x8", CultureInfo.InvariantCulture));
                else if (v > 0x7E) sb.Append("\\u").Append(v.ToString("x4", CultureInfo.InvariantCulture));
                else sb.Append((char)v);
            }
            return sb.Append('"').ToString();
        }

        private static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

        private static void WriteGeneratedScript(string path, string code)
        {
            var bytes = Utf8NoBom.GetBytes(code);
            File.WriteAllBytes(path, bytes);
            GeneratedScripts[Path.GetFullPath(path)] = Sha256Hex(bytes);
        }

        private static async Task WriteGeneratedScriptAsync(string path, string code, CancellationToken ct)
        {
            var bytes = Utf8NoBom.GetBytes(code);
            await File.WriteAllBytesAsync(path, bytes, ct).ConfigureAwait(false);
            GeneratedScripts[Path.GetFullPath(path)] = Sha256Hex(bytes);
        }

        private static byte[] ReadVerifiedGeneratedScript(string fullPath)
        {
            var key = Path.GetFullPath(fullPath);
            if (!GeneratedScripts.TryGetValue(key, out var expected))
            {
                throw new UnauthorizedAccessException(
                    $"Refusing to run '{key}' in Blender: model_open_in_blender only runs Python scripts generated in this session by " +
                    "model_generate_blender_script or model_export_for_blender. Open the script manually in Blender if you trust it.");
            }

            var bytes = File.ReadAllBytes(key);
            if (!string.Equals(Sha256Hex(bytes), expected, StringComparison.Ordinal))
            {
                throw new UnauthorizedAccessException(
                    $"Refusing to run '{key}' in Blender: the script was modified after RPF Walker generated it. " +
                    "Regenerate it with model_generate_blender_script, or open it manually in Blender if you trust the changes.");
            }
            return bytes;
        }

        private static string GetTempScriptDirectory()
        {
            var dir = Path.Combine(Path.GetTempPath(), "RPFWalker", "blender-scripts");
            Directory.CreateDirectory(dir);
            try
            {
                var cutoff = DateTime.UtcNow.AddDays(-1);
                foreach (var file in Directory.EnumerateFiles(dir, "*.py"))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file);
                    }
                    catch { }
                }
            }
            catch { }
            return dir;
        }

        private static string WriteTempScript(string prefix, byte[] bytes)
        {
            var path = Path.Combine(GetTempScriptDirectory(), prefix + Guid.NewGuid().ToString("N")[..8] + ".py");
            File.WriteAllBytes(path, bytes);
            return path;
        }

        public async Task<GtaModelBudgetReportDto> ValidateGtaModelBudgetAsync(
            string archivePath,
            string entryPath,
            string localFilePath,
            CancellationToken ct = default)
        {
            var analysis = await assetIntel.AnalyzeAssetAsync(archivePath, entryPath, localFilePath, ct).ConfigureAwait(false);
            var report = new GtaModelBudgetReportDto
            {
                AssetPath = analysis.Identity.Path,
                Format = analysis.Identity.FormatCode
            };

            if (analysis.Identity.FormatCode is not ("YDR" or "YDD" or "YFT"))
            {
                report.Errors.Add($"Format '{analysis.Identity.FormatCode}' is not a 3D drawable/fragment model (expected YDR, YDD, or YFT).");
                report.Passed = false;
                return report;
            }

            report.TotalMeshes = analysis.Metadata.TryGetValue("meshCount", out var mc) ? Convert.ToInt32(mc, CultureInfo.InvariantCulture) : 0;
            report.TotalVertices = analysis.Metadata.TryGetValue("vertexCount", out var vc) ? Convert.ToInt64(vc, CultureInfo.InvariantCulture) : 0;
            report.TotalTriangles = analysis.Metadata.TryGetValue("triangleCount", out var tc) ? Convert.ToInt64(tc, CultureInfo.InvariantCulture) : 0;
            report.BoneCount = analysis.Metadata.TryGetValue("boneCount", out var bc) ? Convert.ToInt32(bc, CultureInfo.InvariantCulture) : 0;
            if (analysis.Metadata.TryGetValue("lodLevels", out var lodsObj) && lodsObj is List<string> lods)
                report.LodLevels.AddRange(lods);

            if (report.TotalMeshes == 0 || report.TotalVertices == 0)
                report.Errors.Add("Model contains 0 meshes or 0 vertices.");

            if (report.TotalVertices > 65535 && report.TotalMeshes == 1)
                report.Errors.Add($"Single geometry has {report.TotalVertices:N0} vertices (exceeds 16-bit index buffer limit of 65,535 per DrawableGeometry). Split mesh by material or part.");

            if (report.BoneCount > 128)
                report.Warnings.Add($"Skeleton has {report.BoneCount} bones; GTA V skinned drawables typically cap at 128 bones per geometry.");

            if (report.LodLevels.Count <= 1 && report.TotalTriangles > 8000)
                report.Warnings.Add($"High triangle count ({report.TotalTriangles:N0}) with only {report.LodLevels.Count} LOD level(s). Add Med/Low LODs for GTA V streaming performance.");

            if (analysis.MissingDependencies.Count > 0)
                report.Warnings.Add($"{analysis.MissingDependencies.Count} unresolved external texture reference(s): {string.Join(", ", analysis.MissingDependencies.Take(8))}");

            if (analysis.Materials.Count == 0)
                report.Warnings.Add("No shaders/materials detected on model.");

            report.Recommendations.Add("Keep each GTA V DrawableGeometry <= 65,535 vertices and <= 21,845 triangles.");
            report.Recommendations.Add("Provide High -> Med -> Low LOD tiers and matching .ybn collision bounds for world props/vehicles.");
            report.Passed = report.Errors.Count == 0;
            return report;
        }

        private static void ExportDrawablesToObj(RpfFileEntry entry, byte[] decompressedData, string objPath)
        {
            var adapter = new ModelViewerSceneAdapter(null, null, null);
            var session = adapter.Open(entry, decompressedData);
            using var writer = new StreamWriter(objPath, false, new UTF8Encoding(false));
            writer.WriteLine("# RPFWalker Model Workshop OBJ export: " + entry.Name);

            var vOffset = 1;
            var meshIdx = 0;
            foreach (var mesh in session.Meshes)
            {
                var geom = mesh.Geometry;
                var vb = geom?.VertexData?.VertexBytes;
                var ib = geom?.IndexBuffer?.Indices;
                var vInfo = geom?.VertexData?.Info;
                if (vb == null || ib == null || vInfo == null || geom.VerticesCount <= 0 || ib.Length < 3) continue;

                var stride = vInfo.Stride;
                if (stride < 12) continue;

                meshIdx++;
                writer.WriteLine($"o {SanitizeObjId(mesh.DisplayName ?? ("mesh_" + meshIdx))}_{SanitizeObjId(mesh.LodName)}");
                writer.WriteLine($"usemtl {SanitizeObjId(mesh.MaterialName ?? "default")}");

                for (var i = 0; i < geom.VerticesCount; i++)
                {
                    var off = i * stride;
                    if (off + 12 > vb.Length) break;
                    var x = BitConverter.ToSingle(vb, off);
                    var y = BitConverter.ToSingle(vb, off + 4);
                    var z = BitConverter.ToSingle(vb, off + 8);
                    writer.WriteLine(FormattableString.Invariant($"v {x:R} {y:R} {z:R}"));
                }

                for (var i = 0; i + 2 < ib.Length; i += 3)
                {
                    var a = vOffset + ib[i];
                    var b = vOffset + ib[i + 1];
                    var c = vOffset + ib[i + 2];
                    writer.WriteLine($"f {a} {b} {c}");
                }

                vOffset += geom.VerticesCount;
            }
        }

        private static string SanitizeObjId(string s) =>
            string.IsNullOrWhiteSpace(s) ? "unnamed" : new string(s.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_').ToArray());

        private const string PyHasOpHelper =
@"def _has_op(mod, name):
    # bpy.ops.<anything> is a lazy proxy, so hasattr() is always True; dir() lists only registered operators.
    try:
        return name in dir(getattr(bpy.ops, mod))
    except Exception:
        return False
";

        private static string BuildBlenderImportScript(string xmlPath, string objPath)
        {
            return
$@"# Generated by RPFWalker Model Workshop
import bpy, os

xml_path = {PyStr(xmlPath)}
obj_path = {PyStr(objPath)}

{PyHasOpHelper}
def _rpfwalker_focus_viewport(label):
    try:
        if bpy.context.workspace:
            bpy.context.workspace.status_text_set(f""RPF Walker AI: {{label}}"")
        bpy.context.view_layer.update()
        meshes = [o for o in bpy.context.scene.objects if o.type == 'MESH']
        if meshes:
            bpy.ops.object.select_all(action='DESELECT')
            for m in meshes:
                m.select_set(True)
            bpy.context.view_layer.objects.active = meshes[0]
        for area in bpy.context.screen.areas:
            if area.type == 'VIEW_3D':
                for space in area.spaces:
                    if space.type == 'VIEW_3D':
                        space.shading.type = 'MATERIAL'
                for region in area.regions:
                    if region.type == 'WINDOW':
                        with bpy.context.temp_override(area=area, region=region):
                            bpy.ops.view3d.view_selected()
                        break
        bpy.ops.wm.redraw_timer(type='DRAW_WIN_SWAP', iterations=1)
    except Exception as ex:
        print(""[RPFWalker] Viewport focus notice:"", ex)

_imported = False
if xml_path and os.path.exists(xml_path) and _has_op(""sollumz"", ""import_assets""):
    try:
        _rpfwalker_focus_viewport(f""импорт {{os.path.basename(xml_path)}} через Sollumz..."")
        bpy.ops.sollumz.import_assets(directory=os.path.dirname(xml_path), files=[{{""name"": os.path.basename(xml_path)}}])
        _rpfwalker_focus_viewport(f""импортировано {{os.path.basename(xml_path)}} (Sollumz)"")
        print(""[RPFWalker] Imported CodeWalker XML via Sollumz:"", xml_path)
        _imported = True
    except (AttributeError, RuntimeError) as ex:
        print(""[RPFWalker] Sollumz import failed, trying OBJ fallback:"", ex)
elif xml_path and os.path.exists(xml_path):
    print(""[RPFWalker] Sollumz addon is not installed/enabled; cannot import CodeWalker XML directly:"", xml_path)

if not _imported:
    if obj_path and os.path.exists(obj_path):
        _rpfwalker_focus_viewport(f""импорт {{os.path.basename(obj_path)}}..."")
        if _has_op(""wm"", ""obj_import""):
            bpy.ops.wm.obj_import(filepath=obj_path)
        else:
            bpy.ops.import_scene.obj(filepath=obj_path)
        _rpfwalker_focus_viewport(f""импортировано {{os.path.basename(obj_path)}}"")
        print(""[RPFWalker] Imported Wavefront OBJ (install Sollumz for native .ydr.xml/.yft.xml support):"", obj_path)
    else:
        print(""[RPFWalker] Neither Sollumz XML nor OBJ file could be imported."")
";
        }

        private static string BuildGtaPropTemplateScript(string propName) =>
$@"# Generated by RPFWalker Model Workshop — GTA V Prop Starter Template
import bpy

{PyHasOpHelper}
# Clear default scene objects
bpy.ops.object.select_all(action='SELECT')
bpy.ops.object.delete(use_global=False)

# Create starter mesh at GTA V metric scale (1 Blender unit = 1 GTA V meter)
bpy.ops.mesh.primitive_cube_add(size=1.0, location=(0.0, 0.0, 0.5))
obj = bpy.context.active_object
obj.name = {PyStr(propName)}

# Ensure UV map and vertex color attribute required by GTA V shaders
mesh = obj.data
if not mesh.uv_layers:
    mesh.uv_layers.new(name=""UVMap"")
if not mesh.color_attributes:
    mesh.color_attributes.new(name=""Color 1"", type='BYTE_COLOR', domain='CORNER')

# Create base material
mat = bpy.data.materials.new(name={PyStr(propName + "_default_mat")})
mat.use_nodes = True
obj.data.materials.append(mat)

# If Sollumz is installed, convert directly to a GTA V Drawable (.ydr)
_converted = False
if _has_op(""sollumz"", ""converttodrawable""):
    try:
        bpy.ops.sollumz.converttodrawable()
        print(""[RPFWalker] Created Sollumz GTA V Drawable template:"", obj.name)
        _converted = True
    except (AttributeError, RuntimeError) as ex:
        print(""[RPFWalker] Sollumz drawable conversion failed:"", ex)
if not _converted:
    print(""[RPFWalker] Created starter GTA V prop mesh. Install Sollumz to convert & export as .ydr.xml."")
";

        private static string BuildLodDecimateScript(string modelName) =>
$@"# Generated by RPFWalker Model Workshop — Automatic GTA V LOD Generator
import bpy

src = bpy.context.active_object
if not src or src.type != 'MESH':
    raise RuntimeError(""Select a MESH object in Blender before running LOD generation."")

for suffix, ratio in [(""med"", 0.50), (""low"", 0.25), (""vlow"", 0.10)]:
    dup = src.copy()
    dup.data = src.data.copy()
    dup.name = {PyStr(modelName)} + ""_"" + suffix
    bpy.context.collection.objects.link(dup)
    mod = dup.modifiers.new(name=""Decimate_"" + suffix, type='DECIMATE')
    mod.ratio = ratio
    bpy.context.view_layer.objects.active = dup
    bpy.ops.object.modifier_apply(modifier=mod.name)
    print(f""[RPFWalker] Generated LOD {{dup.name}}: {{len(dup.data.polygons)}} polys"")
";

        private static string BuildExportScript(string modelName, string outDir)
        {
            return
$@"# Generated by RPFWalker Model Workshop — Export for RPFWalker
import bpy, os

{PyHasOpHelper}
out_dir = {PyStr(outDir ?? ".")}
os.makedirs(out_dir, exist_ok=True)
_exported = False
if _has_op(""sollumz"", ""export_assets""):
    try:
        bpy.ops.sollumz.export_assets(directory=out_dir)
        print(""[RPFWalker] Exported Sollumz XML to:"", out_dir)
        _exported = True
    except (AttributeError, RuntimeError) as ex:
        print(""[RPFWalker] Sollumz export failed, falling back to OBJ:"", ex)
if not _exported:
    out_obj = os.path.join(out_dir, {PyStr((modelName ?? "model") + ".obj")})
    if _has_op(""wm"", ""obj_export""):
        bpy.ops.wm.obj_export(filepath=out_obj)
        print(""[RPFWalker] Exported OBJ to:"", out_obj)
    elif _has_op(""export_scene"", ""obj""):
        bpy.ops.export_scene.obj(filepath=out_obj)
        print(""[RPFWalker] Exported OBJ to:"", out_obj)
    else:
        print(""[RPFWalker] No OBJ exporter is available in this Blender build."")
";
        }
    }
}
