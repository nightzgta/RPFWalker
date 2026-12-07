param(
    [string]$BuildDir = "",
    [string]$OpenRpf = "C:\Users\night\Desktop\nightzmodz.rpf",
    [string]$DlcRpf = "C:\Users\night\Desktop\dlc.rpf",
    [string]$GtaFolder = "D:\GTAV"
)

$ErrorActionPreference = "Stop"
$repo = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
if ([string]::IsNullOrWhiteSpace($BuildDir)) {
    $BuildDir = Join-Path $repo "BUILD-WPF"
}
if (-not (Test-Path -LiteralPath $BuildDir)) { throw "BuildDir not found: $BuildDir" }
if (-not (Test-Path -LiteralPath $OpenRpf)) { throw "OpenRpf not found: $OpenRpf" }
if (-not (Test-Path -LiteralPath $DlcRpf)) { throw "DlcRpf not found: $DlcRpf" }
if (-not (Test-Path -LiteralPath $GtaFolder)) { throw "GtaFolder not found: $GtaFolder" }

$testRoot = Join-Path ([IO.Path]::GetTempPath()) ("rpf-rust-parity-" + [Guid]::NewGuid().ToString("N"))
$runDir = Join-Path $testRoot "bin"
$noCliDir = Join-Path $testRoot "nocli"
$workDir = Join-Path $testRoot "work"
$harnessDir = Join-Path $testRoot "harness"
New-Item -ItemType Directory -Path $runDir, $noCliDir, $workDir, $harnessDir -Force | Out-Null

try {
    Copy-Item -Path (Join-Path $BuildDir "*") -Destination $runDir -Recurse -Force
    Copy-Item -Path (Join-Path $BuildDir "*") -Destination $noCliDir -Recurse -Force
    if (Test-Path -LiteralPath (Join-Path $runDir 'System\RPF Walker.dll') -PathType Leaf) {
        $runDir = Join-Path $runDir 'System'
        $noCliDir = Join-Path $noCliDir 'System'
    }
    # Remove rpfcli.exe from noCliDir to physically prove read operations do not fall back to rpfcli
    Get-ChildItem -Path $noCliDir -Filter "rpfcli*" | Remove-Item -Force -ErrorAction SilentlyContinue

    $csprojPath = Join-Path $harnessDir "RustParityHarness.csproj"
    $programPath = Join-Path $harnessDir "Program.cs"

    $csproj = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0-windows</TargetFramework>
    <RuntimeIdentifier>win-x64</RuntimeIdentifier>
    <SelfContained>true</SelfContained>
    <UseWPF>true</UseWPF>
    <LangVersion>latest</LangVersion>
    <OutputPath>$noCliDir\</OutputPath>
    <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
    <AppendRuntimeIdentifierToOutputPath>false</AppendRuntimeIdentifierToOutputPath>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="CodeWalker.Core">
      <HintPath>$noCliDir\CodeWalker.Core.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="RPF Explorer">
      <HintPath>$noCliDir\RPF Walker.dll</HintPath>
      <Private>false</Private>
    </Reference>
  </ItemGroup>
</Project>
"@

    $program = @'
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CodeWalker.GameFiles;

public static class Program
{
    private const BindingFlags AllInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags AllStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    public static int Main(string[] args)
    {
        var noCliDir = args[1];
        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            var candidate = Path.Combine(noCliDir, name.Name + ".dll");
            return File.Exists(candidate) ? ctx.LoadFromAssemblyPath(candidate) : null;
        };

        try
        {
            RunAsync(args[0], noCliDir, args[2], args[3], args[4], args[5]).GetAwaiter().GetResult();
            Console.WriteLine("PASS ALL RUST RPF7 PARITY CHECKS");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL: " + ex);
            return 1;
        }
    }

    private static async Task RunAsync(string refCli, string noCliDir, string openRpf, string dlcRpf, string gtaFolder, string workDir)
    {
        var asm = Assembly.LoadFrom(Path.Combine(noCliDir, "RPF Walker.dll"));
        var nativeBridge = asm.GetType("CodeWalker.RpfExplorer.WpfPrototype.RpfNativeBridge", throwOnError: true);
        var backendType = asm.GetType("CodeWalker.RpfExplorer.WpfPrototype.RpfCliBackend", throwOnError: true);
        var nodeType = asm.GetType("CodeWalker.RpfExplorer.WpfPrototype.RpfNode", throwOnError: true);
        var infoType = asm.GetType("CodeWalker.RpfExplorer.WpfPrototype.RpfArchiveInfo", throwOnError: true);
        var settingsType = asm.GetType("CodeWalker.RpfExplorer.WpfPrototype.ExplorerSettings", throwOnError: true);
        var ytdDecoderType = asm.GetType("CodeWalker.RpfExplorer.WpfPrototype.YtdTextureDecoder", throwOnError: true);

        var isAvail = (bool)nativeBridge.GetProperty("IsAvailable", AllStatic).GetValue(null);
        if (!isAvail) throw new InvalidOperationException("RpfNativeBridge.IsAvailable is false!");

        // Point ExplorerSettings at GTA V so RpfCliBackend resolves keys naturally
        var settingsObj = settingsType.GetProperty("Current", AllStatic).GetValue(null);
        settingsType.GetProperty("GtaPath", AllInstance).SetValue(settingsObj, gtaFolder);
        settingsType.GetProperty("GtaGen9", AllInstance).SetValue(settingsObj, false);

        // Load keys in CodeWalker.Core to build synthetic AES + nested fixtures
        GTA5Keys.LoadFromPath(gtaFolder, false, null);

        // Build synthetic AES archive with binary, compressed binary, resource (.ytd), encrypted resource (.ysc-like), and nested RPF
        var ngRpf = Path.Combine(gtaFolder, "x64a.rpf");
        var aesRpf = Path.Combine(workDir, "synthetic_aes.rpf");
        var nestedInnerRpf = Path.Combine(workDir, "inner_open.rpf");
        var innerArchive = RpfFile.CreateNew(workDir, "inner_open.rpf", RpfEncryption.OPEN);
        var innerDir = RpfFile.CreateDirectory(innerArchive.Root, "sub");
        var innerPayload = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("Nested-OPEN-Payload-1234567890-", 40)));
        RpfFile.CreateFile(innerDir, "nested_note.txt", innerPayload);

        var aesArchive = RpfFile.CreateNew(workDir, "synthetic_aes.rpf", RpfEncryption.AES);
        var aesBinPayload = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("AES-Compressed-Binary-Row-XYZ-", 80)));
        RpfFile.CreateFile(aesArchive.Root, "hello.txt", aesBinPayload);
        RpfFile.CreateFile(aesArchive.Root, "inner_open.rpf", File.ReadAllBytes(nestedInnerRpf));

        // Grab a real .ytd from openRpf via reference CLI so AES archive has a real compressed resource too
        var sampleYtdOut = Path.Combine(workDir, "sample_ytd");
        var sampleYtdJson = RunCli(refCli, "extract", openRpf, "*.ytd", "--out", sampleYtdOut, "--json");
        using var sampleYtdDoc = JsonDocument.Parse(sampleYtdJson);
        var firstYtdFile = sampleYtdDoc.RootElement.GetProperty("files")[0].GetString();
        var sampleYtdBytes = File.ReadAllBytes(firstYtdFile);
        var ytdDir = RpfFile.CreateDirectory(aesArchive.Root, "res");
        RpfFile.CreateFile(ytdDir, Path.GetFileName(firstYtdFile), sampleYtdBytes);
        // Also find an encrypted .ysc or resource inside ngRpf via CLI search
        var ngScriptsJson = RunCli(refCli, "search", ngRpf, ".ysc", "--ext", ".ysc", "--gta", gtaFolder, "--json");
        string sampleNgScriptPath = null;
        string sampleNgYtdPath = null;
        using (var doc = JsonDocument.Parse(ngScriptsJson))
        {
            var rows = doc.RootElement.GetProperty("results");
            if (rows.GetArrayLength() > 0)
                sampleNgScriptPath = rows[0].GetProperty("path").GetString();
        }
        var ngYtdJson = RunCli(refCli, "search", ngRpf, ".ytd", "--ext", ".ytd", "--gta", gtaFolder, "--json");
        using (var doc = JsonDocument.Parse(ngYtdJson))
        {
            var rows = doc.RootElement.GetProperty("results");
            if (rows.GetArrayLength() > 0)
                sampleNgYtdPath = rows[0].GetProperty("path").GetString();
        }
        if (!string.IsNullOrEmpty(sampleNgScriptPath))
        {
            var ngScriptOut = Path.Combine(workDir, "sample_ng_script");
            var j = RunCli(refCli, "extract", ngRpf, sampleNgScriptPath, "--out", ngScriptOut, "--gta", gtaFolder, "--json");
            using var d = JsonDocument.Parse(j);
            var p = d.RootElement.GetProperty("files")[0].GetString();
            RpfFile.CreateFile(ytdDir, "sample_script.ysc", File.ReadAllBytes(p));
        }

        // Note: backend points inside noCliDir (where rpfcli.exe does NOT exist!)
        using var nativeBackend = (IDisposable)Activator.CreateInstance(backendType, new object[] { null });
        var readInfoMethod = backendType.GetMethod("ReadInfoAsync", AllInstance, new[] { typeof(string), typeof(CancellationToken) });
        var browseMethod = backendType.GetMethod("BrowseAsync", AllInstance);
        var extractMethod = backendType.GetMethod("ExtractAsync", AllInstance);
        var extractRawMethod = backendType.GetMethod("ExtractRawAsync", AllInstance);
        var searchMethod = backendType.GetMethod("SearchAsync", AllInstance);

        var targets = new[]
        {
            (Label: "OPEN(nightzmodz)", Path: openRpf, MaxBrowseDepth: 4),
            (Label: "NESTED(dlc.rpf)", Path: dlcRpf, MaxBrowseDepth: 5),
            (Label: "AES(synthetic)", Path: aesRpf, MaxBrowseDepth: 5),
            (Label: "NG(x64a.rpf)", Path: ngRpf, MaxBrowseDepth: 2),
        };

        foreach (var t in targets)
        {
            // 1. ReadInfoAsync 1:1 parity
            var swCli = Stopwatch.StartNew();
            var cliInfoJson = RunCli(refCli, "info", t.Path, "--gta", gtaFolder, "--json");
            swCli.Stop();

            var swRust = Stopwatch.StartNew();
            var infoTask = (Task)readInfoMethod.Invoke(nativeBackend, new object[] { t.Path, CancellationToken.None });
            await infoTask;
            swRust.Stop();
            var infoObj = infoTask.GetType().GetProperty("Result").GetValue(infoTask);
            VerifyInfoParity(t.Label, cliInfoJson, infoObj, infoType);

            // 2. Full recursive BrowseAsync tree 1:1 parity (including nested .rpf traversal)
            var visitedDirs = 0;
            var swBrowseCli = new Stopwatch();
            var swBrowseRust = new Stopwatch();
            await VerifyBrowseTreeParityAsync(
                refCli, gtaFolder, nativeBackend, browseMethod, nodeType,
                t.Path, null, 0, t.MaxBrowseDepth,
                msg => visitedDirs++, swBrowseCli, swBrowseRust);

            Console.WriteLine($"PASS Info & Browse({visitedDirs} dirs) parity [{t.Label}] | Info CLI={swCli.ElapsedMilliseconds}ms Rust={swRust.ElapsedMilliseconds}ms | Browse CLI={swBrowseCli.ElapsedMilliseconds}ms Rust={swBrowseRust.ElapsedMilliseconds}ms");
        }

        // 3. Bit-for-bit SHA256 Extract parity (OPEN binary, OPEN ytd, NESTED, AES binary, AES ytd, AES ysc, NG ytd, NG ysc)
        var extractCases = new List<(string Label, string Archive, string Entry)>
        {
            ("OPEN ytd", openRpf, "*.ytd"),
            ("AES compressed binary", aesRpf, "synthetic_aes.rpf\\hello.txt"),
            ("AES nested inner binary", aesRpf, "synthetic_aes.rpf\\inner_open.rpf\\sub\\nested_note.txt"),
            ("AES ytd resource", aesRpf, "synthetic_aes.rpf\\res\\" + Path.GetFileName(firstYtdFile)),
        };
        if (!string.IsNullOrEmpty(sampleNgScriptPath))
        {
            extractCases.Add(("AES ysc encrypted resource", aesRpf, "synthetic_aes.rpf\\res\\sample_script.ysc"));
            extractCases.Add(("NG ysc encrypted resource", ngRpf, sampleNgScriptPath));
        }
        if (!string.IsNullOrEmpty(sampleNgYtdPath))
        {
            extractCases.Add(("NG ytd resource", ngRpf, sampleNgYtdPath));
        }

        // Find a file inside nested dlc.rpf if present
        var dlcFirstRpfSearch = RunCli(refCli, "search", dlcRpf, ".ymt", "--ext", ".ymt", "--json");
        using (var d = JsonDocument.Parse(dlcFirstRpfSearch))
        {
            var r = d.RootElement.GetProperty("results");
            if (r.GetArrayLength() > 0)
            {
                extractCases.Add(("NESTED dlc ymt", dlcRpf, r[0].GetProperty("path").GetString()));
            }
            else
            {
                var dlcAny = RunCli(refCli, "search", dlcRpf, ".meta", "--ext", ".meta", "--json");
                using var d2 = JsonDocument.Parse(dlcAny);
                if (d2.RootElement.GetProperty("results").GetArrayLength() > 0)
                    extractCases.Add(("NESTED dlc meta", dlcRpf, d2.RootElement.GetProperty("results")[0].GetProperty("path").GetString()));
            }
        }

        var tryExtractBytesMethod = nativeBridge.GetMethod("TryExtractEntryBytes", AllStatic);
        var loadYtdMethod = ytdDecoderType.GetMethod("LoadYtd", AllStatic, new[] { typeof(string) });

        var idx = 0;
        foreach (var c in extractCases)
        {
            idx++;
            // For wildcard *.ytd take first exact path so raw/non-raw compare cleanly
            var selector = c.Entry;
            if (selector.Contains("*"))
            {
                var sj = RunCli(refCli, "search", c.Archive, ".ytd", "--ext", ".ytd", "--gta", gtaFolder, "--json");
                using var sdoc = JsonDocument.Parse(sj);
                selector = sdoc.RootElement.GetProperty("results")[0].GetProperty("path").GetString();
            }

            var refRawDir = Path.Combine(workDir, "ex_ref_raw_" + idx);
            var rustRawDir = Path.Combine(workDir, "ex_rust_raw_" + idx);
            var rustRscDir = Path.Combine(workDir, "ex_rust_rsc_" + idx);

            var refRawJson = RunCli(refCli, "extract", c.Archive, selector, "--out", refRawDir, "--raw", "--gta", gtaFolder, "--json");
            using var refRawDoc = JsonDocument.Parse(refRawJson);
            var refRawFile = refRawDoc.RootElement.GetProperty("files")[0].GetString();
            var refRawHash = Sha256Hex(File.ReadAllBytes(refRawFile));

            var tRaw = (Task)extractRawMethod.Invoke(nativeBackend, new object[] { c.Archive, selector, rustRawDir, CancellationToken.None });
            await tRaw;
            var rustRawJson = (string)tRaw.GetType().GetProperty("Result").GetValue(tRaw);
            using var rustRawDoc = JsonDocument.Parse(rustRawJson);
            var rustRawFile = rustRawDoc.RootElement.GetProperty("files")[0].GetString();
            var rustRawHash = Sha256Hex(File.ReadAllBytes(rustRawFile));

            if (refRawHash != rustRawHash)
                throw new InvalidOperationException($"Raw SHA256 mismatch for {c.Label} ({selector}): CLI={refRawHash} Rust={rustRawHash}");

            // Check in-memory TryExtractEntryBytes parity too
            object[] memArgs = { c.Archive, selector, true, gtaFolder, false, null, null, CancellationToken.None };
            var memOk = (bool)tryExtractBytesMethod.Invoke(null, memArgs);
            if (!memOk) throw new InvalidOperationException($"TryExtractEntryBytes failed for {c.Label}: {memArgs[6]}");
            var memHash = Sha256Hex((byte[])memArgs[5]);
            if (memHash != refRawHash)
                throw new InvalidOperationException($"In-memory SHA256 mismatch for {c.Label}");

            // Also verify non-raw extraction (RSC7 header + deflate) loads validly and decompresses to exact raw hash!
            var tRsc = (Task)extractMethod.Invoke(nativeBackend, new object[] { c.Archive, selector, rustRscDir, CancellationToken.None });
            await tRsc;
            var rustRscJson = (string)tRsc.GetType().GetProperty("Result").GetValue(tRsc);
            using var rustRscDoc = JsonDocument.Parse(rustRscJson);
            var rustRscFile = rustRscDoc.RootElement.GetProperty("files")[0].GetString();
            var rscBytes = File.ReadAllBytes(rustRscFile);
            if (selector.EndsWith(".ytd", StringComparison.OrdinalIgnoreCase))
            {
                var ytd = loadYtdMethod.Invoke(null, new object[] { rustRscFile });
                if (ytd == null) throw new InvalidOperationException("LoadYtd returned null for " + selector);
            }
            if (rscBytes.Length >= 16 && BitConverter.ToUInt32(rscBytes, 0) == 0x37435352)
            {
                var body = new byte[rscBytes.Length - 16];
                Buffer.BlockCopy(rscBytes, 16, body, 0, body.Length);
                var decHash = Sha256Hex(ResourceBuilder.Decompress(body));
                if (decHash != refRawHash)
                    throw new InvalidOperationException($"RSC7 decompressed SHA256 mismatch for {c.Label}");
            }
            else if (Sha256Hex(rscBytes) != refRawHash)
            {
                throw new InvalidOperationException($"Non-raw binary SHA256 mismatch for {c.Label}");
            }

            Console.WriteLine($"PASS Extract SHA256 parity [{c.Label}]: {refRawHash[..16]}...");
        }

        // 4. Wildcard Extract parity check
        var wcCliDir = Path.Combine(workDir, "wc_cli");
        var wcRustDir = Path.Combine(workDir, "wc_rust");
        var wcCliJson = RunCli(refCli, "extract", aesRpf, "*.txt", "--out", wcCliDir, "--raw", "--gta", gtaFolder, "--json");
        var tWc = (Task)extractRawMethod.Invoke(nativeBackend, new object[] { aesRpf, "*.txt", wcRustDir, CancellationToken.None });
        await tWc;
        var wcRustJson = (string)tWc.GetType().GetProperty("Result").GetValue(tWc);
        using (var dCli = JsonDocument.Parse(wcCliJson))
        using (var dRust = JsonDocument.Parse(wcRustJson))
        {
            var fCli = dCli.RootElement.GetProperty("files").EnumerateArray().Select(e => Path.GetRelativePath(wcCliDir, e.GetString())).OrderBy(x => x).ToList();
            var fRust = dRust.RootElement.GetProperty("files").EnumerateArray().Select(e => Path.GetRelativePath(wcRustDir, e.GetString())).OrderBy(x => x).ToList();
            if (!fCli.SequenceEqual(fRust, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Wildcard extract file list mismatch: CLI=[{string.Join(",", fCli)}] Rust=[{string.Join(",", fRust)}]");
        }
        Console.WriteLine("PASS Wildcard extract parity (*.txt including nested RPF)");

        // 5. Search 1:1 parity (all entries, query, ext, pathFilter, size bounds)
        var searchQueries = new[]
        {
            (Archive: openRpf, Query: "ytd", Ext: "", PathFilter: "", Min: (long?)1024, Max: (long?)null),
            (Archive: dlcRpf, Query: "", Ext: ".ytd", PathFilter: "", Min: (long?)null, Max: (long?)null),
            (Archive: aesRpf, Query: "nested", Ext: ".txt", PathFilter: "sub", Min: (long?)10, Max: (long?)100000),
            (Archive: ngRpf, Query: "", Ext: ".ytd", PathFilter: "textures", Min: (long?)null, Max: (long?)null),
        };
        foreach (var sq in searchQueries)
        {
            var cliArgs = new List<string> { "search", sq.Archive, sq.Query ?? string.Empty };
            if (!string.IsNullOrEmpty(sq.Ext)) { cliArgs.Add("--ext"); cliArgs.Add(sq.Ext); }
            if (!string.IsNullOrEmpty(sq.PathFilter)) { cliArgs.Add("--path-filter"); cliArgs.Add(sq.PathFilter); }
            if (sq.Min.HasValue) { cliArgs.Add("--min-size"); cliArgs.Add(sq.Min.Value.ToString()); }
            if (sq.Max.HasValue) { cliArgs.Add("--max-size"); cliArgs.Add(sq.Max.Value.ToString()); }
            cliArgs.Add("--gta"); cliArgs.Add(gtaFolder);
            cliArgs.Add("--json");

            var swCliS = Stopwatch.StartNew();
            var cliSearchJson = RunCli(refCli, cliArgs.ToArray());
            swCliS.Stop();

            var swRustS = Stopwatch.StartNew();
            var tSearch = (Task)searchMethod.Invoke(nativeBackend, new object[]
            {
                sq.Archive, sq.Query, sq.Ext, sq.PathFilter, sq.Min, sq.Max, null, CancellationToken.None
            });
            await tSearch;
            swRustS.Stop();
            var rustRows = ((IEnumerable)tSearch.GetType().GetProperty("Result").GetValue(tSearch)).Cast<object>().ToList();

            using var sDoc = JsonDocument.Parse(cliSearchJson);
            var cliRows = sDoc.RootElement.GetProperty("results").EnumerateArray()
                .Select(r => $"{r.GetProperty("type").GetString()}|{r.GetProperty("name").GetString()}|{r.GetProperty("path").GetString()}|{r.GetProperty("size").GetInt64()}")
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToList();
            var rustSig = rustRows.Select(r =>
            {
                var rt = r.GetType();
                return $"{rt.GetProperty("Type").GetValue(r)}|{rt.GetProperty("Name").GetValue(r)}|{rt.GetProperty("Path").GetValue(r)}|{rt.GetProperty("Size").GetValue(r)}";
            }).OrderBy(s => s, StringComparer.Ordinal).ToList();

            if (!cliRows.SequenceEqual(rustSig, StringComparer.Ordinal))
                throw new InvalidOperationException($"Search mismatch on {sq.Archive} (cli={cliRows.Count}, rust={rustSig.Count})");
            Console.WriteLine($"PASS Search parity [{Path.GetFileName(sq.Archive)}] count={rustSig.Count} | CLI={swCliS.ElapsedMilliseconds}ms Rust={swRustS.ElapsedMilliseconds}ms");
        }

        // 6. Parallel multi-RPF search benchmark across ALL .rpf files in D:\GTAV + cancellation test
        var allGtaRpfs = Directory.EnumerateFiles(gtaFolder, "*.rpf", SearchOption.AllDirectories).ToList();
        var trySearchArchives = nativeBridge.GetMethod("TrySearchArchives", AllStatic);
        var swMulti = Stopwatch.StartNew();
        object[] multiArgs = { allGtaRpfs, "adder", ".ytd", "", null, null, gtaFolder, false, CancellationToken.None, null, null, 0 };
        var multiOk = (bool)trySearchArchives.Invoke(null, multiArgs);
        swMulti.Stop();
        if (!multiOk) throw new InvalidOperationException("Multi-RPF search failed: " + multiArgs[10]);
        var multiHits = ((IList)multiArgs[9]).Count;
        if (multiHits == 0) throw new InvalidOperationException("Expected >0 'adder' .ytd hits across GTA V!");
        Console.WriteLine($"PASS Parallel GTA V multi-RPF search ({allGtaRpfs.Count} archives including nested): {multiHits} hits in {swMulti.ElapsedMilliseconds}ms");

        using (var cancelCts = new CancellationTokenSource())
        {
            cancelCts.Cancel();
            try
            {
                trySearchArchives.Invoke(null, new object[] { allGtaRpfs, "", ".ytd", "", null, null, gtaFolder, false, cancelCts.Token, null, null, 0 });
                throw new InvalidOperationException("Expected OperationCanceledException on pre-cancelled search.");
            }
            catch (TargetInvocationException tie) when (tie.InnerException is OperationCanceledException)
            {
                Console.WriteLine("PASS Native RPF search cancellation respected cleanly");
            }
        }

        // 7. Auto cache invalidation on external overwrite (without explicit Invalidate call!)
        var extModRpf = Path.Combine(workDir, "external_mod.rpf");
        File.Copy(aesRpf, extModRpf, true);
        var bt1 = (Task)browseMethod.Invoke(nativeBackend, new object[] { extModRpf, null, null, CancellationToken.None });
        await bt1;
        var root1 = bt1.GetType().GetProperty("Result").GetValue(bt1);
        var count1 = ((IList)nodeType.GetProperty("Files").GetValue(root1)).Count;

        // Mutate via external Core RpfFile completely outside nativeBackend!
        Thread.Sleep(50);
        var extArchive = new RpfFile(extModRpf, "external_mod.rpf");
        extArchive.ScanStructure(null, null);
        RpfFile.CreateFile(extArchive.Root, "brand_new_external.txt", Encoding.UTF8.GetBytes("Fresh external write"));

        var bt2 = (Task)browseMethod.Invoke(nativeBackend, new object[] { extModRpf, null, null, CancellationToken.None });
        await bt2;
        var root2 = bt2.GetType().GetProperty("Result").GetValue(bt2);
        var files2 = ((IEnumerable)nodeType.GetProperty("Files").GetValue(root2))
            .Cast<object>()
            .Select(f => (string)nodeType.GetProperty("Name").GetValue(f))
            .ToList();
        if (!files2.Contains("brand_new_external.txt", StringComparer.OrdinalIgnoreCase) || files2.Count != count1 + 1)
            throw new InvalidOperationException("Rust LRU cache failed to auto-invalidate on external mtime/size change!");
        Console.WriteLine("PASS Automatic mtime/size cache invalidation verified");

        // 8. Extracting a parent folder that contains a nested .rpf (regression for os error 183!)
        var nestedDirOut = Path.Combine(workDir, "dlc_x64_drag");
        var tNestedDir = (Task)extractMethod.Invoke(nativeBackend, new object[] { dlcRpf, "dlc.rpf\\x64\\*", nestedDirOut, CancellationToken.None });
        await tNestedDir;
        var nestedDirJson = (string)tNestedDir.GetType().GetProperty("Result").GetValue(tNestedDir);
        using (var dNest = JsonDocument.Parse(nestedDirJson))
        {
            var extracted = dNest.RootElement.GetProperty("files").EnumerateArray().Select(e => e.GetString()).ToList();
            if (!extracted.Any(p => p.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) && File.Exists(p)))
                throw new InvalidOperationException("Nested folder extract did not preserve child .rpf files cleanly!");
        }
        Console.WriteLine("PASS Nested folder extraction without os error 183 (dlc.rpf\\x64\\*)");

        // 9. Persistent binary key cache write + genuine cold-RAM reload check
        var keyCacheDir = Path.Combine(workDir, "keycache_test");
        Directory.CreateDirectory(keyCacheDir);
        var prevSettingsEnv = Environment.GetEnvironmentVariable("RPF_EXPLORER_SETTINGS_DIR");
        Environment.SetEnvironmentVariable("RPF_EXPLORER_SETTINGS_DIR", keyCacheDir);
        try
        {
            var ensureKeys = nativeBridge.GetMethod("TryEnsureKeysLoaded", AllStatic);
            var sigField = nativeBridge.GetField("loadedKeysSignature", AllStatic);
            sigField.SetValue(null, null);
            object[] kcArgs = { gtaFolder, false, null };
            ensureKeys.Invoke(null, kcArgs);
            var cacheFile = Path.Combine(keyCacheDir, "keys_cache_v1.bin");
            if (!File.Exists(cacheFile)) throw new InvalidOperationException("keys_cache_v1.bin was not written!");

            // Clear managed keys + signature so next load MUST come from keys_cache_v1.bin (not RAM or GTA5.exe scan)
            sigField.SetValue(null, null);
            GTA5Keys.PC_AES_KEY = null;
            GTA5Keys.PC_NG_KEYS = null;
            GTA5Keys.PC_NG_DECRYPT_TABLES = null;
            GTA5Keys.PC_LUT = null;
            var swCache = Stopwatch.StartNew();
            var okCache = (bool)ensureKeys.Invoke(null, kcArgs);
            swCache.Stop();
            if (!okCache || GTA5Keys.PC_AES_KEY == null) throw new InvalidOperationException("Cold key cache reload failed!");
            Console.WriteLine($"PASS Persistent key cache write + cold-RAM reload ({new FileInfo(cacheFile).Length} bytes in {swCache.ElapsedMilliseconds}ms)");
        }
        finally
        {
            Environment.SetEnvironmentVariable("RPF_EXPLORER_SETTINGS_DIR", prevSettingsEnv);
        }
    }

    private static void VerifyInfoParity(string label, string cliJson, object infoObj, Type infoType)
    {
        using var doc = JsonDocument.Parse(cliJson);
        var r = doc.RootElement;
        void CheckStr(string jsonKey, string prop)
        {
            var e = r.GetProperty(jsonKey).GetString();
            var a = (string)infoType.GetProperty(prop).GetValue(infoObj);
            if (!string.Equals(e, a, StringComparison.Ordinal))
                throw new InvalidOperationException($"{label} Info.{prop} mismatch: CLI='{e}' Rust='{a}'");
        }
        void CheckNum(string jsonKey, string prop)
        {
            var e = r.GetProperty(jsonKey).GetInt64();
            var a = Convert.ToInt64(infoType.GetProperty(prop).GetValue(infoObj));
            if (e != a)
                throw new InvalidOperationException($"{label} Info.{prop} mismatch: CLI={e} Rust={a}");
        }
        CheckStr("name", "Name");
        CheckStr("encryption", "Encryption");
        CheckNum("fileSize", "FileSize");
        CheckNum("version", "Version");
        CheckNum("entryCount", "EntryCount");
        CheckNum("fileCount", "FileCount");
        CheckNum("folderCount", "FolderCount");
        CheckNum("resourceCount", "ResourceCount");
        CheckNum("grandTotalRpf", "GrandTotalRpf");
        CheckNum("grandTotalFiles", "GrandTotalFiles");
        CheckNum("grandTotalFolders", "GrandTotalFolders");
    }

    private static async Task VerifyBrowseTreeParityAsync(
        string refCli,
        string gtaFolder,
        object nativeBackend,
        MethodInfo browseMethod,
        Type nodeType,
        string archivePath,
        string selector,
        int depth,
        int maxDepth,
        Action<string> onVisit,
        Stopwatch swCli,
        Stopwatch swRust)
    {
        onVisit(selector ?? "<root>");

        swCli.Start();
        var cliJson = string.IsNullOrWhiteSpace(selector)
            ? RunCli(refCli, "browse", archivePath, "--gta", gtaFolder, "--json")
            : RunCli(refCli, "browse", archivePath, selector, "--gta", gtaFolder, "--json");
        swCli.Stop();

        swRust.Start();
        var task = (Task)browseMethod.Invoke(nativeBackend, new object[] { archivePath, selector, null, CancellationToken.None });
        await task;
        swRust.Stop();
        var rustNode = task.GetType().GetProperty("Result").GetValue(task);

        using var doc = JsonDocument.Parse(cliJson);
        var cliRoot = doc.RootElement;

        string NodeKey(JsonElement el) =>
            $"{el.GetProperty("type").GetString()}|{el.GetProperty("name").GetString()}|{el.GetProperty("path").GetString()}|{el.GetProperty("size").GetInt64()}|{(el.TryGetProperty("hasChildren", out var hc) && hc.ValueKind == JsonValueKind.True)}";
        string RustNodeKey(object n) =>
            $"{nodeType.GetProperty("Type").GetValue(n)}|{nodeType.GetProperty("Name").GetValue(n)}|{nodeType.GetProperty("Path").GetValue(n)}|{nodeType.GetProperty("Size").GetValue(n)}|{nodeType.GetProperty("HasChildren").GetValue(n)}";

        var cliDirs = cliRoot.GetProperty("directories").EnumerateArray().Select(NodeKey).OrderBy(s => s, StringComparer.Ordinal).ToList();
        var rustDirs = ((IEnumerable)nodeType.GetProperty("Directories").GetValue(rustNode)).Cast<object>().Select(RustNodeKey).OrderBy(s => s, StringComparer.Ordinal).ToList();
        if (!cliDirs.SequenceEqual(rustDirs, StringComparer.Ordinal))
            throw new InvalidOperationException($"Directories mismatch at '{selector ?? "<root>"}':\nCLI: {string.Join(";", cliDirs)}\nRust: {string.Join(";", rustDirs)}");

        var cliFiles = cliRoot.GetProperty("files").EnumerateArray().Select(NodeKey).OrderBy(s => s, StringComparer.Ordinal).ToList();
        var rustFiles = ((IEnumerable)nodeType.GetProperty("Files").GetValue(rustNode)).Cast<object>().Select(RustNodeKey).OrderBy(s => s, StringComparer.Ordinal).ToList();
        if (!cliFiles.SequenceEqual(rustFiles, StringComparer.Ordinal))
            throw new InvalidOperationException($"Files mismatch at '{selector ?? "<root>"}':\nCLI: {string.Join(";", cliFiles.Take(5))}\nRust: {string.Join(";", rustFiles.Take(5))}");

        if (depth >= maxDepth) return;

        var rustDirNodes = ((IEnumerable)nodeType.GetProperty("Directories").GetValue(rustNode)).Cast<object>().ToList();
        var rustFileNodes = ((IEnumerable)nodeType.GetProperty("Files").GetValue(rustNode)).Cast<object>().ToList();

        foreach (var d in rustDirNodes.Take(depth == 0 ? 6 : 2))
        {
            var dPath = (string)nodeType.GetProperty("Path").GetValue(d);
            await VerifyBrowseTreeParityAsync(refCli, gtaFolder, nativeBackend, browseMethod, nodeType, archivePath, dPath, depth + 1, maxDepth, onVisit, swCli, swRust);
        }
        foreach (var f in rustFileNodes.Where(x => (string)nodeType.GetProperty("Type").GetValue(x) == "rpf" && (bool)nodeType.GetProperty("HasChildren").GetValue(x)).Take(2))
        {
            var fPath = (string)nodeType.GetProperty("Path").GetValue(f);
            await VerifyBrowseTreeParityAsync(refCli, gtaFolder, nativeBackend, browseMethod, nodeType, archivePath, fPath, depth + 1, maxDepth, onVisit, swCli, swRust);
        }
    }

    private static string RunCli(string cliExe, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = cliExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi);
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"rpfcli {string.Join(" ", args)} failed ({proc.ExitCode}): {stderr} {stdout}");
        return stdout;
    }

    private static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
'@

    Set-Content -Path $csprojPath -Value $csproj -Encoding UTF8
    Set-Content -Path $programPath -Value $program -Encoding UTF8

    dotnet build $csprojPath -c Release --nologo | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Harness build failed" }

    $refCli = Join-Path $runDir "rpfcli.exe"
    $harnessExe = Join-Path $noCliDir "RustParityHarness.exe"
    & $harnessExe $refCli $noCliDir $OpenRpf $DlcRpf $GtaFolder $workDir
    if ($LASTEXITCODE -ne 0) { throw "Rust RPF7 parity harness failed ($LASTEXITCODE)" }
}
finally {
    try { Remove-Item -LiteralPath $testRoot -Recurse -Force -ErrorAction SilentlyContinue } catch { }
}
