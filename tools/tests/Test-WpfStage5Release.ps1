param(
    [string]$BuildDir = "",
    [Parameter(Mandatory)][string]$RealOpenRpf,
    [Parameter(Mandatory)][string]$GtaFolder
)

$ErrorActionPreference = "Stop"
$repo = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
if ([string]::IsNullOrWhiteSpace($BuildDir)) {
    $BuildDir = Join-Path $repo "BUILD-WPF"
}
if (-not (Test-Path -LiteralPath $BuildDir)) { throw "Portable build folder not found: $BuildDir" }
if (-not (Test-Path -LiteralPath $RealOpenRpf)) { throw "OPEN RPF fixture not found: $RealOpenRpf" }
if (-not (Test-Path -LiteralPath $GtaFolder)) { throw "GTA V folder not found: $GtaFolder" }

$testRoot = Join-Path ([IO.Path]::GetTempPath()) ("rpf-wpf-stage5-" + [Guid]::NewGuid().ToString("N"))
$portableDir = Join-Path $testRoot "portable"
$settingsDir = Join-Path $testRoot "settings"
$workDir = Join-Path $testRoot "work"
$harnessDir = Join-Path $testRoot "harness"
New-Item -ItemType Directory -Path $portableDir, $settingsDir, $workDir, $harnessDir -Force | Out-Null

try {
    Copy-Item -Path (Join-Path $BuildDir "*") -Destination $portableDir -Recurse -Force
    $packageDir = $portableDir
    if (Test-Path -LiteralPath (Join-Path $packageDir 'System\RPF Walker.dll') -PathType Leaf) {
        $portableDir = Join-Path $packageDir 'System'
    }

    # 1. Verify bundled portable layout and .NET 10 runtimeconfigs
    $requiredRelative = @(
        "RPF Walker.dll",
        "RPF Walker.runtimeconfig.json",
        "rpf_native.dll",
        "rpfcli.exe",
        "rpfcli.dll",
        "rpfcli.runtimeconfig.json",
        "CodeWalker.ModelConverter.exe",
        "CodeWalker.ModelConverter.runtimeconfig.json",
        "hostfxr.dll",
        "coreclr.dll"
    )
    foreach ($rel in $requiredRelative) {
        $full = Join-Path $portableDir $rel
        if (-not (Test-Path -LiteralPath $full)) { throw "Missing portable release payload: $full" }
    }
    foreach ($rel in @("RPF Walker.exe", "Keys\gtav_ng_encrypt_luts.dat")) {
        if (!(Test-Path -LiteralPath (Join-Path $packageDir $rel) -PathType Leaf)) {
            throw "Missing portable release file: $rel"
        }
    }
    foreach ($rel in @("ModelViewerHost", "archive-fix-cli", "onyx-rpf-utility", "Legacy-WinForms", "backpack-data", "PortableAssets")) {
        if (Test-Path -LiteralPath (Join-Path $packageDir $rel)) {
            throw "Unexpected legacy payload in the WPF build: $rel"
        }
    }
    foreach ($rcRel in @("RPF Walker.runtimeconfig.json", "rpfcli.runtimeconfig.json", "CodeWalker.ModelConverter.runtimeconfig.json")) {
        $rc = Get-Content (Join-Path $portableDir $rcRel) -Raw | ConvertFrom-Json
        if ($rc.runtimeOptions.tfm -ne "net10.0") {
            throw "Expected net10.0 tfm in $rcRel, got $($rc.runtimeOptions.tfm)"
        }
    }
    Write-Host "PASS self-contained WPF layout: $packageDir"

    # 1b. Verify headless DLC merge analyze runs via portable ModelConverter (without ModelViewerHost)
    $portableConverter = Join-Path $portableDir "CodeWalker.ModelConverter.exe"
    $dlcManifest = Join-Path $workDir "dlc_analyze.manifest"
    $dlcLog = Join-Path $workDir "dlc_analyze.log"
    & $portableConverter --dlc-merge-analyze $RealOpenRpf $RealOpenRpf $dlcManifest $dlcLog | Out-Null
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $dlcManifest)) {
        $errDetail = if (Test-Path -LiteralPath $dlcLog) { Get-Content $dlcLog -Raw } else { "no log" }
        throw "Portable ModelConverter --dlc-merge-analyze failed ($LASTEXITCODE): $errDetail"
    }
    $manifestLines = Get-Content $dlcManifest
    $groupLines = @($manifestLines | Where-Object { $_ -like "GROUP|*" })
    if (-not ($manifestLines | Where-Object { $_ -like "META|*" }) -or $groupLines.Count -lt 1) {
        throw "Unexpected --dlc-merge-analyze manifest output: $($manifestLines -join '; ')"
    }
    Write-Host "PASS portable ModelConverter --dlc-merge-analyze: groups=$($groupLines.Count)"

    # 2. Verify portable rpfcli info on OPEN & NG archives
    $portableCli = Join-Path $portableDir "rpfcli.exe"
    $openInfo = (& $portableCli info $RealOpenRpf --json | Out-String) | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or $openInfo.encryption -ne "OPEN") {
        throw "Portable rpfcli OPEN info check failed: $($openInfo | ConvertTo-Json -Compress)"
    }
    $ngArchive = Join-Path $GtaFolder "x64a.rpf"
    if (-not (Test-Path -LiteralPath $ngArchive)) { throw "NG archive not found: $ngArchive" }
    $ngInfo = (& $portableCli info $ngArchive --gta $GtaFolder --json | Out-String) | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or $ngInfo.encryption -ne "NG") {
        throw "Portable rpfcli NG info check failed: $($ngInfo | ConvertTo-Json -Compress)"
    }
    Write-Host "PASS portable rpfcli info: OPEN=$($openInfo.name), NG=$($ngInfo.name)"

    # Exercise System.Drawing in the converter after the WPF publish lays down the shared runtime.
    $textureSearch = & $portableCli search $RealOpenRpf ytd --ext .ytd --json | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0) { throw "Portable rpfcli texture search failed." }
    $textureEntry = $textureSearch.results | Sort-Object size -Descending | Select-Object -First 1
    if (-not $textureEntry) { throw "OPEN RPF fixture contains no YTD to test portable thumbnail export." }
    $textureDir = Join-Path $workDir "thumbnail-source"
    & $portableCli extract $RealOpenRpf $textureEntry.path --out $textureDir --json | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Portable rpfcli could not extract the YTD fixture." }
    $textureFile = Get-ChildItem -LiteralPath $textureDir -Filter "*.ytd" -File -Recurse | Select-Object -First 1
    if (-not $textureFile) { throw "Expected an extracted YTD fixture." }
    $thumbnail = Join-Path $workDir "release-thumbnail.png"
    & $portableConverter --export-thumbnail $textureFile.FullName $thumbnail | Out-Null
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $thumbnail -PathType Leaf)) {
        throw "Portable ModelConverter --export-thumbnail failed ($LASTEXITCODE)."
    }
    $signature = [IO.File]::ReadAllBytes($thumbnail)
    if ($signature.Length -lt 8 -or [Convert]::ToHexString($signature, 0, 8) -ne "89504E470D0A1A0A") {
        throw "Portable ModelConverter returned an invalid PNG thumbnail."
    }
    Write-Host "PASS portable ModelConverter --export-thumbnail"

    # 3. Compile & run net10.0-windows STA harness directly out of isolated portable directory
    $csprojPath = Join-Path $harnessDir "WpfStage5Harness.csproj"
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
    <OutputPath>$portableDir\</OutputPath>
    <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
    <AppendRuntimeIdentifierToOutputPath>false</AppendRuntimeIdentifierToOutputPath>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="CodeWalker.Core">
      <HintPath>$portableDir\CodeWalker.Core.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="RPF Explorer">
      <HintPath>$portableDir\RPF Walker.dll</HintPath>
      <Private>false</Private>
    </Reference>
  </ItemGroup>
</Project>
"@

    $program = @'
using CodeWalker.GameFiles;
using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

internal static class Program
{
    private const BindingFlags AllInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags AllStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    [STAThread]
    private static int Main(string[] args)
    {
        var portableDir = args[0];
        var workDir = args[1];
        var openRpf = args[2];
        var ngRpf = args[3];
        var gtaFolder = args[4];

        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            var candidate = Path.Combine(portableDir, name.Name + ".dll");
            return File.Exists(candidate) ? ctx.LoadFromAssemblyPath(candidate) : null;
        };

        try
        {
            var wpfAsm = Assembly.LoadFrom(Path.Combine(portableDir, "RPF Walker.dll"));
            var appType = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.App");
            var app = Application.Current ?? (Application)Activator.CreateInstance(appType);
            appType.GetMethod("InitializeComponent").Invoke(app, null);
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            var settingsType = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.ExplorerSettings");
            var settings = settingsType.GetProperty("Current", AllStatic).GetValue(null);
            settingsType.GetProperty("GtaPath").SetValue(settings, gtaFolder);
            settingsType.GetProperty("GtaGen9").SetValue(settings, false);

            var dispatcher = Dispatcher.CurrentDispatcher;
            Exception failure = null;
            using var watchdog = new System.Threading.Timer(_ =>
            {
                failure ??= new TimeoutException("Stage 5 portable harness timed out after 90s.");
                try
                {
                    dispatcher.BeginInvoke((Action)(() =>
                    {
                        foreach (Window w in Application.Current.Windows.Cast<Window>().ToArray())
                        {
                            try { w.Close(); } catch { }
                        }
                        dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                    }));
                }
                catch { }
            }, null, 90000, Timeout.Infinite);

            async Task RunSuiteAsync()
            {
                try
                {
                    await VerifyFirstNgArchiveOpenAsync(wpfAsm, ngRpf);
                    VerifyPortableResolution(wpfAsm, portableDir);
                    VerifyGamePreviewAssets(wpfAsm, gtaFolder);
                    VerifyRasterConversion(wpfAsm, portableDir, workDir);
                    await VerifyArchiveToolsAsync(wpfAsm, portableDir, workDir);
                    await VerifyOpenAesNgAsync(wpfAsm, portableDir, workDir, openRpf, ngRpf, gtaFolder);
                    await VerifyImportCancelRollbackReopenAsync(wpfAsm, workDir);
                    await VerifyFluentThemesAndViewersAsync(wpfAsm, portableDir, workDir, openRpf);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            }

            dispatcher.BeginInvoke((Action)(() => _ = RunSuiteAsync()), DispatcherPriority.Loaded);
            Dispatcher.Run();

            if (failure != null)
            {
                Console.Error.WriteLine("FAIL: " + failure);
                return 1;
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL: " + ex);
            return 1;
        }
    }

    private static void VerifyGamePreviewAssets(Assembly wpfAsm, string gtaFolder)
    {
        const string prefix = "CodeWalker.RpfExplorer.WpfPrototype.";
        var model = wpfAsm.GetType(prefix + "FreemodePedService", true);
        var skeleton = model.GetMethod("GetPedSkeletonClone", AllStatic);
        foreach (var gender in new[] { "male", "female" })
        {
            var result = (Skeleton)skeleton.Invoke(null, new object[] { gender, CancellationToken.None });
            if (result?.Bones?.Items?.Length < 100 || result?.Bones?.Items == null)
                throw new InvalidOperationException($"Could not decode the {gender} freemode skeleton from GTA V.");
        }

        var animation = wpfAsm.GetType(prefix + "WeaponPedAnimationController", true);
        var clips = animation.GetMethod("GetYcdClipMap", AllStatic);
        foreach (var (group, file) in new[] {
            ("PedAnims", "move_p_m_zero.ycd"),
            ("PedAnims", "misschinese1crazydance.ycd"),
            ("PedAnims", "amb@world_human_smoking@female@idle_a.ycd"),
            ("WeaponAnims", "weapons@pistol@.ycd"),
            ("WeaponAnims", "weapons@melee_2h.ycd")
        })
        {
            var map = (IDictionary)clips.Invoke(null, new object[] { group, file, gtaFolder, false, CancellationToken.None });
            if (map.Count == 0) throw new InvalidOperationException($"No animation clips decoded: {file}");
        }

        var assets = wpfAsm.GetType(prefix + "GamePreviewAssets", true);
        var findAttachment = assets.GetMethod("FindWeaponAttachment", AllStatic);
        foreach (var stem in new[] { "w_at_ar_supp", "w_at_muzzle_1", "w_at_scope_macro_2_mk2" })
        {
            var path = (string)findAttachment.Invoke(null, new object[] { stem, CancellationToken.None });
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || !File.Exists(Path.ChangeExtension(path, ".ytd")))
                throw new InvalidOperationException($"GTA V attachment model or texture missing: {stem}");
        }
        Console.WriteLine("PASS GTA V Legacy supplies both PED skeletons, PED/weapon animations and base/DLC attachments");
    }
    private static async Task VerifyArchiveToolsAsync(Assembly wpfAsm, string portableDir, string workDir)
    {
        var cli = Path.Combine(portableDir, "rpfcli.exe");
        var fixedArchive = Path.Combine(workDir, "fullfix.rpf");
        await RunCliAsync(cli, "create-rpf", fixedArchive);
        await RunCliAsync(cli, "fullfix", fixedArchive);
        using var info = JsonDocument.Parse(await RunCliAsync(cli, "info", fixedArchive, "--json"));
        if (info.RootElement.GetProperty("encryption").GetString() != "NG")
            throw new InvalidDataException("Built-in CLI ArchiveFix did not produce an NG archive.");
        Console.WriteLine("PASS modern CLI FullFix uses bundled Rust and keys");

        var protectedArchive = Path.Combine(workDir, "onyx-ng.rpf");
        await RunCliAsync(cli, "create-rpf", protectedArchive);
        using (var stream = File.Open(protectedArchive, FileMode.Append))
            stream.Write(new byte[16]);
        await RunCliAsync(cli, "fullfix", protectedArchive);
        var original = File.ReadAllBytes(protectedArchive);
        original.AsSpan(4, 12).CopyTo(original.AsSpan(original.Length - 16, 12));
        BinaryPrimitives.WriteUInt32LittleEndian(original.AsSpan(original.Length - 4), 0x4F4E5958);
        var wrapped = (byte[])original.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(wrapped, 0x4F4E5958);
        wrapped.AsSpan(4, 12).Fill(0xff);
        File.WriteAllBytes(protectedArchive, wrapped);
        var bridge = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.RpfNativeBridge", true);
        var changed = (int)bridge.GetMethod("RecoverArchive", AllStatic)
            .Invoke(null, new object[] { protectedArchive, CancellationToken.None });
        if (changed != 1 || !File.ReadAllBytes(protectedArchive).AsSpan().SequenceEqual(original))
            throw new InvalidDataException("The built-in recovery did not restore the encrypted ONYX header.");
        await RunCliAsync(cli, "info", protectedArchive, "--json");
        Console.WriteLine("PASS WPF restores an NG ONYX footer byte-for-byte and reopens the archive");
    }

    private static async Task<string> RunCliAsync(string exe, params string[] arguments)
    {
        var start = new ProcessStartInfo(exe) {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException(await error);
        return await output;
    }

    private static void VerifyRasterConversion(Assembly wpfAsm, string portableDir, string workDir)
    {
        var imageType = wpfAsm.GetType("CodeWalker.ModernImaging.RasterImage", true);
        var spriteType = wpfAsm.GetType("CodeWalker.Tools.SpriteSheetTool", true);
        var load = imageType.GetMethod("Load", AllStatic);
        var sheet = Path.Combine(workDir, "raster-sheet.png");
        var gif = Path.Combine(workDir, "raster-animation.gif");
        var webp = Path.Combine(workDir, "raster-conversion.webp");

        var bmp = System.Windows.Media.Imaging.BitmapSource.Create(4, 2, 96, 96, PixelFormats.Bgra32, null,
            new byte[] {
                0,0,255,255, 0,0,0,0, 0,255,0,255, 0,0,0,0,
                0,0,0,0, 0,0,255,255, 0,0,0,0, 0,255,0,255
            }, 16);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using (var stream = File.Create(sheet)) encoder.Save(stream);

        using var source = (IDisposable)load.Invoke(null, new object[] { sheet, false });
        using var animation = (IDisposable)spriteType.GetMethod("ToAnimatedGif", AllStatic)
            .Invoke(null, new object[] { source, 2, 1, new[] { 0, 1 }, 12 });
        imageType.GetMethod("SaveGif").Invoke(animation, new object[] { gif });
        using var decoded = (IDisposable)load.Invoke(null, new object[] { gif, true });
        var frames = (System.Collections.IList)imageType.GetProperty("Frames").GetValue(decoded);
        if (frames.Count != 2) throw new InvalidOperationException("GIF animation did not preserve both frames.");
        var frameType = frames[0].GetType();
        var delay = frameType.GetProperty("GifDelay");
        if ((uint)delay.GetValue(frames[0]) != 8 || (uint)delay.GetValue(frames[1]) != 9)
            throw new InvalidOperationException("GIF animation did not preserve frame delays.");
        var pixel = frameType.GetProperty("Item").GetValue(frames[1], new object[] { 1, 0 });
        if ((byte)pixel.GetType().GetProperty("A").GetValue(pixel) != 0)
            throw new InvalidOperationException("GIF animation did not preserve transparency.");

        var command = new ProcessStartInfo(Path.Combine(portableDir, "CodeWalker.ModelConverter.exe"))
            { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "--texture-lab", sheet, webp, "resize", "8", "4", "0", "0", "DXT5" })
            command.ArgumentList.Add(arg);
        using var converter = Process.Start(command);
        if (!converter.WaitForExit(20000) || converter.ExitCode != 0 || !File.Exists(webp))
            throw new InvalidOperationException("Portable texture conversion failed.");
        using var converted = (IDisposable)load.Invoke(null, new object[] { webp, false });
        if ((int)imageType.GetProperty("Width").GetValue(converted) != 8 ||
            (int)imageType.GetProperty("Height").GetValue(converted) != 4)
            throw new InvalidOperationException("Portable WebP conversion returned the wrong dimensions.");
        Console.WriteLine("PASS portable GIF transparency, frame delays, and WebP texture conversion");
    }

    private static void VerifyPortableResolution(Assembly wpfAsm, string portableDir)
    {
        var assetsType = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.PackagedAssets", true);
        var assetRoot = (string)assetsType.GetProperty("DirectoryPath", AllStatic).GetValue(null);
        var expectedAssets = Path.Combine(Path.GetFileName(portableDir).Equals("System", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(portableDir) : portableDir, "Assets");
        if (!string.Equals(assetRoot, expectedAssets, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Assets resolved outside the package: {assetRoot}");
        var icons = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.ExplorerIconCache", true);
        if (icons.GetMethod("Get", AllStatic).Invoke(null, new object[] { "folder" }) == null)
            throw new InvalidOperationException("Explorer did not load its folder icon from Assets.");
        var textures = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.SharedVehicleTextureStore", true);
        var texturePath = (string)textures.GetMethod("LocatePackFile", AllStatic).Invoke(null, null);
        if (!string.Equals(texturePath, Path.Combine(assetRoot, "SharedVehicleTextures", "vehshare_portable.rpfpack"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Shared vehicle textures did not resolve from Assets.");
        Console.WriteLine("PASS icons and vehicle textures resolve from Assets");

        var converterType = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.ConverterExecutable");
        var modernPath = (string)converterType.GetProperty("Modern", AllStatic).GetValue(null);
        var cliPath = (string)converterType.GetProperty("Cli", AllStatic).GetValue(null);
        var expectedConverter = Path.GetFullPath(Path.Combine(portableDir, "CodeWalker.ModelConverter.exe"));
        var expectedCli = Path.GetFullPath(Path.Combine(portableDir, "rpfcli.exe"));
        if (!string.Equals(Path.GetFullPath(modernPath), expectedConverter, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Converter did not resolve from portable folder: {modernPath} != {expectedConverter}");
        if (!string.Equals(Path.GetFullPath(cliPath), expectedCli, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"CLI did not resolve from portable folder: {cliPath} != {expectedCli}");

        var backendType = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.RpfCliBackend");
        var nativeType = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.RpfNativeBridge");
        var nativeAvail = (bool)nativeType.GetProperty("IsAvailable", AllStatic).GetValue(null);
        if (!nativeAvail)
            throw new InvalidOperationException("RpfNativeBridge (rpf_native.dll) did not load in portable release.");
        using var backend = (IDisposable)Activator.CreateInstance(backendType, new object[] { null });
        var resolvedBackendCli = (string)backendType.GetProperty("ExecutablePath", AllInstance).GetValue(backend);
        if (!string.Equals(Path.GetFullPath(resolvedBackendCli), expectedCli, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Backend CLI did not resolve from portable folder: {resolvedBackendCli}");

        Console.WriteLine("PASS portable executable resolution (rpfcli.exe + ModelConverter.exe inside isolated copy)");
    }

    private static async Task VerifyOpenAesNgAsync(Assembly wpfAsm, string portableDir, string workDir, string openRpf, string ngRpf, string gtaFolder)
    {
        var backendType = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.RpfCliBackend");
        var nodeType = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.RpfNode");
        var infoType = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.RpfArchiveInfo");

        // Build real AES-encrypted archive using CodeWalker.Core + GTA V keys
        GTA5Keys.LoadFromPath(gtaFolder, false, null);
        var aesRpf = Path.Combine(workDir, "aes_sample.rpf");
        var rpf = RpfFile.CreateNew(workDir, "aes_sample.rpf", RpfEncryption.AES);
        var payload = Encoding.UTF8.GetBytes("AES payload verification " + DateTime.UtcNow.ToString("O"));
        RpfFile.CreateFile(rpf.Root, "aes_entry.txt", payload);
        // Verify portable CLI sees AES
        var portableCli = Path.Combine(portableDir, "rpfcli.exe");
        var aesCliInfo = RunCliInfo(portableCli, aesRpf, gtaFolder);
        if (!aesCliInfo.Contains("\"AES\"", StringComparison.Ordinal))
            throw new InvalidOperationException("Portable rpfcli did not report AES encryption: " + aesCliInfo);

        using var backend = (IDisposable)Activator.CreateInstance(backendType, new object[] { null });
        var readInfoMethod = backendType.GetMethod("ReadInfoAsync", AllInstance, new[] { typeof(string), typeof(CancellationToken) });
        var browseMethod = backendType.GetMethod("BrowseAsync", AllInstance);
        var extractRawMethod = backendType.GetMethod("ExtractRawAsync", AllInstance);

        async Task CheckArchiveAsync(string label, string archivePath, string expectedEncryption, string expectedChildName)
        {
            var infoTask = (Task)readInfoMethod.Invoke(backend, new object[] { archivePath, CancellationToken.None });
            await infoTask;
            var info = infoTask.GetType().GetProperty("Result").GetValue(infoTask);
            var enc = (string)infoType.GetProperty("Encryption").GetValue(info);
            if (!string.Equals(enc, expectedEncryption, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"{label} expected encryption {expectedEncryption}, got {enc}");

            var browseTask = (Task)browseMethod.Invoke(backend, new object[] { archivePath, null, null, CancellationToken.None });
            await browseTask;
            var root = browseTask.GetType().GetProperty("Result").GetValue(browseTask);
            var dirs = ((IEnumerable)nodeType.GetProperty("Directories").GetValue(root)).Cast<object>().ToList();
            var files = ((IEnumerable)nodeType.GetProperty("Files").GetValue(root)).Cast<object>().ToList();
            var allNames = dirs.Concat(files).Select(n => (string)nodeType.GetProperty("Name").GetValue(n)).ToList();
            if (!allNames.Any(n => string.Equals(n, expectedChildName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"{label} root browse missing expected entry '{expectedChildName}'");
        }

        await CheckArchiveAsync("OPEN", openRpf, "OPEN", "66");
        await CheckArchiveAsync("AES", aesRpf, "AES", "aes_entry.txt");
        await CheckArchiveAsync("NG", ngRpf, "NG", "textures");

        // Also extract and verify AES entry bytes round-trip
        var aesOut = Path.Combine(workDir, "aes-extract");
        var extTask = (Task)extractRawMethod.Invoke(backend, new object[] { aesRpf, "aes_sample.rpf\\aes_entry.txt", aesOut, CancellationToken.None });
        await extTask;
        var extractedPath = FirstExtractedFile((string)extTask.GetType().GetProperty("Result").GetValue(extTask));
        if (!File.ReadAllBytes(extractedPath).SequenceEqual(payload))
            throw new InvalidOperationException("AES extracted payload mismatch.");

        // Also open MainWindow against AES archive to verify full WPF UI pipeline on .NET 10
        var mwType = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.MainWindow");
        var mainWindow = (Window)Activator.CreateInstance(mwType);
        mainWindow.Show();
        try
        {
            var openArch = mwType.GetMethod("OpenArchiveForBenchmarkAsync", AllInstance);
            await (Task)openArch.Invoke(mainWindow, new object[] { aesRpf });
            await WaitForIdleAsync(Dispatcher.CurrentDispatcher);
            var rows = (IList)mwType.GetField("currentRows", AllInstance).GetValue(mainWindow);
            if (rows.Count != 1)
                throw new InvalidOperationException($"Expected 1 row in AES MainWindow view, got {rows.Count}");

            // Verify fixed horizontal width (no horizontal scrollbar, columns fit inside FileList viewport)
            var fileList = (ListView)mainWindow.FindName("FileList");
            var archiveTree = (TreeView)mainWindow.FindName("ArchiveTree");
            var nameCol = (GridViewColumn)mainWindow.FindName("NameColumn");
            var typeCol = (GridViewColumn)mainWindow.FindName("TypeColumn");
            var sizeCol = (GridViewColumn)mainWindow.FindName("SizeColumn");
            var pathCol = (GridViewColumn)mainWindow.FindName("PathColumn");
            if (ScrollViewer.GetHorizontalScrollBarVisibility(archiveTree) != ScrollBarVisibility.Disabled)
                throw new InvalidOperationException("ArchiveTree must disable horizontal scrolling.");
            if (ScrollViewer.GetHorizontalScrollBarVisibility(fileList) != ScrollBarVisibility.Disabled)
                throw new InvalidOperationException("FileList must disable horizontal scrolling.");
            var colSum = nameCol.Width + typeCol.Width + sizeCol.Width + pathCol.Width;
            if (fileList.ActualWidth > 0 && colSum > fileList.ActualWidth)
                throw new InvalidOperationException($"GridView columns ({colSum}) exceed FileList viewport ({fileList.ActualWidth})!");
        }
        finally
        {
            try { mainWindow.Close(); } catch { }
            await WaitForIdleAsync(Dispatcher.CurrentDispatcher);
        }

        Console.WriteLine("PASS portable OPEN / AES / NG browse, decrypt & MainWindow open (.NET 10)");
    }

    private static async Task VerifyFirstNgArchiveOpenAsync(Assembly wpfAsm, string ngRpf)
    {
        var windowType = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.MainWindow");
        var window = (Window)Activator.CreateInstance(windowType);
        window.Show();
        try
        {
            var openArchive = windowType.GetMethod("OpenArchiveForBenchmarkAsync", AllInstance);
            await (Task)openArchive.Invoke(window, new object[] { ngRpf });
            await WaitForIdleAsync(Dispatcher.CurrentDispatcher);
            var archiveContents = (ListView)window.FindName("FileList");
            if (!archiveContents.Items.Cast<object>().Any(row =>
                string.Equals((string)row.GetType().GetProperty("Name").GetValue(row), "textures", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("The first NG archive open did not show the textures folder.");
        }
        finally
        {
            window.Close();
        }
        Console.WriteLine("PASS WPF opens an NG archive from a fresh settings directory.");
    }

    private static async Task VerifyImportCancelRollbackReopenAsync(Assembly wpfAsm, string workDir)
    {
        var backendType = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.RpfCliBackend");
        var nodeType = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.RpfNode");
        var createRpfMethod = backendType.GetMethod("CreateRpfAsync", AllInstance);
        var importManyMethod = backendType.GetMethod("ImportManyAsync", AllInstance);
        var browseMethod = backendType.GetMethod("BrowseAsync", AllInstance);
        var extractRawMethod = backendType.GetMethod("ExtractRawAsync", AllInstance);

        var targetRpf = Path.Combine(workDir, "write_verify.rpf");
        var srcA = Path.Combine(workDir, "alpha.txt");
        var srcB = Path.Combine(workDir, "beta.bin");
        var bytesA = Encoding.UTF8.GetBytes("Stage 5 portable write verify payload A\r\n");
        var bytesB = Enumerable.Range(0, 8192).Select(i => (byte)(i % 251)).ToArray();
        File.WriteAllBytes(srcA, bytesA);
        File.WriteAllBytes(srcB, bytesB);

        // 1. Create -> Import -> Dispose backend -> Reopen in fresh backend
        using (var writerBackend = (IDisposable)Activator.CreateInstance(backendType, new object[] { null }))
        {
            await (Task)createRpfMethod.Invoke(writerBackend, new object[] { targetRpf, CancellationToken.None });
            await (Task)importManyMethod.Invoke(writerBackend, new object[]
            {
                targetRpf,
                "write_verify.rpf",
                new[] { srcA, srcB },
                "replace",
                null,
                CancellationToken.None
            });
        }

        using (var readerBackend = (IDisposable)Activator.CreateInstance(backendType, new object[] { null }))
        {
            var browseTask = (Task)browseMethod.Invoke(readerBackend, new object[] { targetRpf, null, null, CancellationToken.None });
            await browseTask;
            var root = browseTask.GetType().GetProperty("Result").GetValue(browseTask);
            var files = ((IEnumerable)nodeType.GetProperty("Files").GetValue(root)).Cast<object>().ToList();
            if (files.Count != 2)
                throw new InvalidOperationException($"Expected 2 imported files after reopen, got {files.Count}");

            var extTaskA = (Task)extractRawMethod.Invoke(readerBackend, new object[] { targetRpf, "write_verify.rpf\\alpha.txt", Path.Combine(workDir, "out-a"), CancellationToken.None });
            await extTaskA;
            var outA = FirstExtractedFile((string)extTaskA.GetType().GetProperty("Result").GetValue(extTaskA));
            if (!File.ReadAllBytes(outA).SequenceEqual(bytesA))
                throw new InvalidOperationException("Imported alpha.txt bytes mismatch after reopen.");

            var extTaskB = (Task)extractRawMethod.Invoke(readerBackend, new object[] { targetRpf, "write_verify.rpf\\beta.bin", Path.Combine(workDir, "out-b"), CancellationToken.None });
            await extTaskB;
            var outB = FirstExtractedFile((string)extTaskB.GetType().GetProperty("Result").GetValue(extTaskB));
            if (!File.ReadAllBytes(outB).SequenceEqual(bytesB))
                throw new InvalidOperationException("Imported beta.bin bytes mismatch after reopen.");
        }

        // 2. Rollback test: import 1 valid file + 1 missing file -> transaction must fail cleanly without committing staged file
        var stagedFailFile = Path.Combine(workDir, "should_rollback.txt");
        File.WriteAllText(stagedFailFile, "this file should be rolled back");
        var missingFile = Path.Combine(workDir, "does_not_exist.bin");
        using (var rollbackBackend = (IDisposable)Activator.CreateInstance(backendType, new object[] { null }))
        {
            var failed = false;
            try
            {
                await (Task)importManyMethod.Invoke(rollbackBackend, new object[]
                {
                    targetRpf,
                    "write_verify.rpf",
                    new[] { stagedFailFile, missingFile },
                    "replace",
                    null,
                    CancellationToken.None
                });
            }
            catch
            {
                failed = true;
            }
            if (!failed) throw new InvalidOperationException("ImportManyAsync with missing file should have failed.");
        }

        using (var verifyAfterRollback = (IDisposable)Activator.CreateInstance(backendType, new object[] { null }))
        {
            var browseTask = (Task)browseMethod.Invoke(verifyAfterRollback, new object[] { targetRpf, null, null, CancellationToken.None });
            await browseTask;
            var root = browseTask.GetType().GetProperty("Result").GetValue(browseTask);
            var names = ((IEnumerable)nodeType.GetProperty("Files").GetValue(root))
                .Cast<object>()
                .Select(n => (string)nodeType.GetProperty("Name").GetValue(n))
                .ToList();
            if (names.Contains("should_rollback.txt", StringComparer.OrdinalIgnoreCase) || names.Count != 2)
                throw new InvalidOperationException("Import transaction rollback leaked changes: " + string.Join(", ", names));
        }

        // 3. Cancellation test: cancel mid-flight import batch and verify archive stays intact & readable on reopen
        var cancelDir = Path.Combine(workDir, "cancel-batch");
        Directory.CreateDirectory(cancelDir);
        var cancelFiles = new List<string>();
        var rng = new Random(42);
        var buf = new byte[256 * 1024];
        for (var i = 0; i < 24; i++)
        {
            rng.NextBytes(buf);
            var f = Path.Combine(cancelDir, $"bulk_{i:D2}.bin");
            File.WriteAllBytes(f, buf);
            cancelFiles.Add(f);
        }

        using (var cancelBackend = (IDisposable)Activator.CreateInstance(backendType, new object[] { null }))
        using (var cts = new CancellationTokenSource())
        {
            cts.CancelAfter(15);
            var canceled = false;
            try
            {
                await (Task)importManyMethod.Invoke(cancelBackend, new object[]
                {
                    targetRpf,
                    "write_verify.rpf",
                    cancelFiles,
                    "replace",
                    null,
                    cts.Token
                });
            }
            catch (OperationCanceledException)
            {
                canceled = true;
            }
            if (!canceled)
            {
                // Pre-canceled fallback assertion so cancellation path is always exercised
                using var ctsPre = new CancellationTokenSource();
                ctsPre.Cancel();
                try
                {
                    await (Task)importManyMethod.Invoke(cancelBackend, new object[]
                    {
                        targetRpf,
                        "write_verify.rpf",
                        new[] { cancelFiles[0] },
                        "replace",
                        null,
                        ctsPre.Token
                    });
                    throw new InvalidOperationException("Pre-canceled ImportManyAsync did not throw OperationCanceledException.");
                }
                catch (OperationCanceledException)
                {
                    canceled = true;
                }
            }
            if (!canceled) throw new InvalidOperationException("Cancellation did not trigger.");
        }

        using (var reopenAfterCancel = (IDisposable)Activator.CreateInstance(backendType, new object[] { null }))
        {
            var browseTask = (Task)browseMethod.Invoke(reopenAfterCancel, new object[] { targetRpf, null, null, CancellationToken.None });
            await browseTask;
            var root = browseTask.GetType().GetProperty("Result").GetValue(browseTask);
            var names = ((IEnumerable)nodeType.GetProperty("Files").GetValue(root))
                .Cast<object>()
                .Select(n => (string)nodeType.GetProperty("Name").GetValue(n))
                .ToList();
            if (!names.Contains("alpha.txt", StringComparer.OrdinalIgnoreCase) || !names.Contains("beta.bin", StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("Archive corrupted after cancel: " + string.Join(", ", names));
        }

        Console.WriteLine("PASS portable write / rollback / cancel / reopen verification");
    }

    private static async Task VerifyFluentThemesAndViewersAsync(Assembly wpfAsm, string portableDir, string workDir, string openRpf)
    {
        var themeType = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.ThemeManager");
        var applyTheme = themeType.GetMethod("Apply", AllStatic, new[] { typeof(string) });
        var isDarkProp = themeType.GetProperty("IsDarkTheme", AllStatic);

        var appType = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.App");
        var fitViewer = appType.GetMethod("FitViewerToWorkArea", AllStatic);
        var smallArea = new Rect(0, 0, 800, 540);
        var smallViewer = new Window { MinWidth = 920, MinHeight = 580 };
        fitViewer.Invoke(null, new object[] { smallViewer, smallArea });
        if (smallViewer.Width > smallArea.Width || smallViewer.Height > smallArea.Height ||
            smallViewer.MinWidth > smallViewer.Width || smallViewer.MinHeight > smallViewer.Height)
            throw new InvalidOperationException("Viewer does not fit in a small monitor work area.");
        smallViewer.Close();
        Console.WriteLine("PASS viewer sizing on a small monitor work area");

        // Verify shared Fluent resources exist in Application.Current.Resources
        foreach (var key in new[] { "Canvas", "Panel", "Card", "Accent", "Text", "FluentHeaderBar", "FluentStatusBar", "FluentSectionLabel", "FluentFieldLabel", "FluentInspectorCard", "FluentBadgeBorder", "FluentEditorTextBox", "TextureCheckerBrush", "TextureCheckerLargeBrush" })
        {
            if (Application.Current.TryFindResource(key) == null)
                throw new InvalidOperationException("Missing shared Fluent resource: " + key);
        }

        // Prepare sample files for PreviewWindow & StructuredViewerWindow
        var sampleTxt = Path.Combine(workDir, "fluent_preview.txt");
        File.WriteAllText(sampleTxt, "Fluent theme check\nLine 2");
        var sampleXml = Path.Combine(workDir, "fluent_struct.ytyp.xml");
        File.WriteAllText(sampleXml, "<?xml version=\"1.0\"?><CMapTypes><extensions/><archetypes/><name>fixture</name><dependencies/><compositeEntityTypes/></CMapTypes>");
        var fixtureCommand = new ProcessStartInfo
        {
            FileName = Path.Combine(portableDir, "rpfcli.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "convert-xml", sampleXml, workDir }
        };
        using (var fixtureProcess = Process.Start(fixtureCommand))
        {
            await fixtureProcess.WaitForExitAsync();
            if (fixtureProcess.ExitCode != 0)
                throw new InvalidOperationException("Could not build the standalone viewer's YTYP fixture.");
        }
        var sampleYtyp = Path.Combine(workDir, "fluent_struct.ytyp");

        var mwType = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.MainWindow");
        var previewType = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.PreviewWindow");
        var structuredType = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.StructuredViewerWindow");

        var mw = (Window)Activator.CreateInstance(mwType);
        var previewWin = (Window)Activator.CreateInstance(previewType, new object[] { sampleTxt, "fluent_preview.txt", null });
        var structuredWin = (Window)Activator.CreateInstance(structuredType, new object[] { sampleYtyp, "fluent_struct.ytyp", null, null, null });

        mw.Show();
        previewWin.Show();
        structuredWin.Show();
        try
        {
            var openArch = mwType.GetMethod("OpenArchiveForBenchmarkAsync", AllInstance);
            await (Task)openArch.Invoke(mw, new object[] { openRpf });
            await Task.Delay(260);
            await WaitForIdleAsync(Dispatcher.CurrentDispatcher);
            var busyOverlay = (FrameworkElement)mw.FindName("BusyOverlay");
            if (busyOverlay.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("BusyOverlay remained visible after fast archive open completed.");

            var inspectorPanel = (FrameworkElement)mw.FindName("InspectorPanel");
            if (inspectorPanel.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("The legacy inspector must stay hidden with standalone viewers.");

            var textContent = (TextBox)previewWin.FindName("ContentBox");
            var documentTree = (TreeView)structuredWin.FindName("DocumentTree");
            var viewerDeadline = Stopwatch.StartNew();
            while ((!textContent.Text.Contains("Line 2", StringComparison.Ordinal) || documentTree.Items.Count == 0) &&
                   viewerDeadline.ElapsedMilliseconds < 10000)
            {
                await Task.Delay(25);
            }
            if (!textContent.Text.Contains("Line 2", StringComparison.Ordinal) || documentTree.Items.Count == 0)
                throw new InvalidOperationException($"Standalone fixture load failed: text length={textContent.Text.Length}, XML roots={documentTree.Items.Count}, status='{((TextBlock)structuredWin.FindName("StatusText")).Text}'.");

            // Test live Light <-> Dark theme switching while all windows are open
            applyTheme.Invoke(null, new object[] { "Light" });
            await WaitForIdleAsync(Dispatcher.CurrentDispatcher);
            if ((bool)isDarkProp.GetValue(null))
                throw new InvalidOperationException("ThemeManager.IsDarkTheme remained true after switching to Light.");
            var lightCanvas = ((SolidColorBrush)Application.Current.Resources["Canvas"]).Color;
            if (lightCanvas.R < 200 || lightCanvas.G < 200 || lightCanvas.B < 200)
                throw new InvalidOperationException("Light Canvas token did not switch to light color: " + lightCanvas);
            var mwBgLight = ((SolidColorBrush)mw.Background).Color;
            if (mwBgLight != lightCanvas)
                throw new InvalidOperationException("MainWindow.Background DynamicResource did not update live to Light theme.");

            applyTheme.Invoke(null, new object[] { "Dark" });
            await WaitForIdleAsync(Dispatcher.CurrentDispatcher);
            if (!(bool)isDarkProp.GetValue(null))
                throw new InvalidOperationException("ThemeManager.IsDarkTheme remained false after switching back to Dark.");
            var darkCanvas = ((SolidColorBrush)Application.Current.Resources["Canvas"]).Color;
            if (darkCanvas.R > 40)
                throw new InvalidOperationException("Dark Canvas token did not switch back to dark color: " + darkCanvas);
            var darkAccent = ((SolidColorBrush)Application.Current.Resources["Accent"]).Color;
            if (darkAccent.B <= darkAccent.R)
                throw new InvalidOperationException("Expected Swiss Grid dark graphite + restrained blue accent, got " + darkAccent);
            if (((SolidColorBrush)previewWin.Background).Color != darkCanvas ||
                ((SolidColorBrush)structuredWin.Background).Color != darkCanvas)
                throw new InvalidOperationException("Standalone viewers did not update live to Dark theme.");

            Console.WriteLine("PASS shared Fluent XAML resources, live Dark/Light theme switching, and standalone viewers");
            await VerifyArchiveBadgesAsync(mw, workDir, applyTheme);
        }
        finally
        {
            try { structuredWin.Close(); } catch { }
            try { previewWin.Close(); } catch { }
            try { mw.Close(); } catch { }
            await WaitForIdleAsync(Dispatcher.CurrentDispatcher);
        }
    }

    private static async Task VerifyArchiveBadgesAsync(Window window, string workDir, MethodInfo applyTheme)
    {
        var fixture = Directory.CreateDirectory(Path.Combine(workDir, "archive-badges")).FullName;
        var modes = new[] { RpfEncryption.AES, RpfEncryption.NG, RpfEncryption.OPEN };
        foreach (var mode in modes)
        {
            using var writer = new BinaryWriter(File.Create(Path.Combine(fixture, mode + ".rpf")));
            writer.Write(0x52504637u);
            writer.Write(0UL);
            writer.Write((uint)mode);
        }
        File.WriteAllText(Path.Combine(fixture, "plain-file.txt"), "No archive badge");
        await (Task)window.GetType().GetMethod("OpenPhysicalFolderAsync", AllInstance).Invoke(window, new object[] { fixture });

        Border[] FindBadges() => EnumerateVisuals(window).OfType<Border>()
            .Where(item => item.Name == "ArchiveEncryptionBadge" && item.IsVisible).ToArray();
        var deadline = Stopwatch.StartNew();
        while (FindBadges().Length < modes.Length && deadline.ElapsedMilliseconds < 5000) await Task.Delay(25);

        foreach (var theme in new[] { "Dark", "Light" })
        {
            applyTheme.Invoke(null, new object[] { theme });
            if (theme == "Light") ((GridViewColumn)window.FindName("TypeColumn")).Width = 75;
            await WaitForIdleAsync(Dispatcher.CurrentDispatcher);
            var badges = FindBadges();
            if (badges.Length != modes.Length) throw new InvalidOperationException("Expected exactly three visible archive badges.");
            foreach (var mode in modes)
            {
                var badge = badges.Single(item => item.Child is TextBlock text && text.Text == mode.ToString());
                var label = (TextBlock)badge.Child;
                var prefix = mode == RpfEncryption.OPEN ? "ArchiveEncryptionRed" : "ArchiveEncryptionBlue";
                Color ResourceColor(string key) => ((SolidColorBrush)Application.Current.Resources[key]).Color;
                if (badge.Parent is not Grid { Name: "ArchiveTypeCell" } cell ||
                    badge.ActualWidth is < 29 or > 31 || badge.ActualHeight is < 13 or > 15 ||
                    badge.TranslatePoint(new Point(badge.ActualWidth, 0), cell).X > cell.ActualWidth + 0.5 ||
                    label.FontFamily.Source != "Consolas" || badge.CornerRadius.TopLeft is <= 0 or > 3 || badge.BorderThickness.Top <= 0 ||
                    ((SolidColorBrush)badge.Background).Color != ResourceColor(prefix + "Fill") ||
                    ((SolidColorBrush)badge.BorderBrush).Color != ResourceColor(prefix + "Border") ||
                    ((SolidColorBrush)label.Foreground).Color != ResourceColor(prefix))
                    throw new InvalidOperationException($"{mode} badge style did not apply in {theme}.");
            }
        }
        Console.WriteLine("PASS compact monospace archive badges in the Type column and live Dark/Light colors");
    }

    private static IEnumerable<DependencyObject> EnumerateVisuals(DependencyObject root)
    {
        yield return root;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in EnumerateVisuals(VisualTreeHelper.GetChild(root, i)))
                yield return child;
    }

    private static string FirstExtractedFile(string extractJson)
    {
        using var doc = JsonDocument.Parse(extractJson);
        return doc.RootElement.GetProperty("files")[0].GetString();
    }

    private static string RunCliInfo(string cliExe, string archivePath, string gtaFolder)
    {
        var psi = new ProcessStartInfo
        {
            FileName = cliExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "info", archivePath, "--gta", gtaFolder, "--json" }
        };
        using var proc = Process.Start(psi);
        var stdout = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0) throw new InvalidOperationException("CLI info failed: " + stdout);
        return stdout;
    }

    private static Task WaitForIdleAsync(Dispatcher dispatcher)
    {
        return dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task;
    }
}
'@

    [IO.File]::WriteAllText($csprojPath, $csproj)
    [IO.File]::WriteAllText($programPath, $program)

    dotnet build $csprojPath -c Release | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Stage 5 harness build failed with exit code $LASTEXITCODE" }

    $prevCliEnv = $env:RPFCLI_PATH
    $prevSettingsEnv = $env:RPF_EXPLORER_SETTINGS_DIR
    Remove-Item Env:\RPFCLI_PATH -ErrorAction SilentlyContinue
    $env:RPF_EXPLORER_SETTINGS_DIR = $settingsDir
    try {
        $harnessExe = Join-Path $portableDir "WpfStage5Harness.exe"
        Push-Location $workDir
        try {
            & $harnessExe $portableDir $workDir $RealOpenRpf $ngArchive $GtaFolder
            if ($LASTEXITCODE -ne 0) { throw "WpfStage5Harness failed with exit code $LASTEXITCODE" }
        }
        finally {
            Pop-Location
        }
    }
    finally {
        if ($null -ne $prevCliEnv) { $env:RPFCLI_PATH = $prevCliEnv } else { Remove-Item Env:\RPFCLI_PATH -ErrorAction SilentlyContinue }
        $env:RPF_EXPLORER_SETTINGS_DIR = $prevSettingsEnv
    }
}
finally {
    if (Test-Path -LiteralPath $testRoot) {
        Remove-Item -LiteralPath $testRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
