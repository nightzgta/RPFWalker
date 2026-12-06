param(
    [string]$BuildDir = "",
    [string]$RealOpenRpf = "C:\Users\night\Desktop\nightzmodz.rpf",
    [string]$GtaFolder = "D:\GTAV"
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
    <TieredCompilation>false</TieredCompilation>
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
                    VerifyPortableResolution(wpfAsm, portableDir);
                    VerifyGamePreviewAssets(wpfAsm, gtaFolder);
                    VerifyRasterConversion(wpfAsm, portableDir, workDir);
                    await VerifyArchiveToolsAsync(wpfAsm, portableDir, workDir);
                    await VerifyFolderArchiveFixAsync(wpfAsm, workDir);
                    await VerifyYptArchiveContextAsync(wpfAsm, workDir);
                    await VerifyRealBloodContextAsync(wpfAsm, gtaFolder);
                    await VerifyGlobalSearchRootAsync(wpfAsm, workDir);
                    await VerifyNativeModelPreviewAsync(wpfAsm, workDir, gtaFolder);
                    await VerifyAutomaticYcdPedAsync(wpfAsm);
                    await VerifyVehicleAnimationAsync(wpfAsm, gtaFolder);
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

    private static async Task VerifyFolderArchiveFixAsync(Assembly wpfAsm, string workDir)
    {
        var root = Path.Combine(workDir, "folder-fix");
        var folder = Path.Combine(root, "selected.rpf");
        var subfolder = Path.Combine(folder, "sub");
        Directory.CreateDirectory(subfolder);
        var outer = RpfFile.CreateNew(folder, "outer.rpf");
        RpfFile.CreateNew(outer.Root, "inner.rpf");
        RpfFile.CreateNew(subfolder, "other.RPF");
        RpfFile.CreateNew(root, "outside.rpf");
        var otherFile = Path.Combine(folder, "ignored.txt");
        File.WriteAllText(otherFile, "untouched");

        var type = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.MainWindow", true);
        var window = (Window)Activator.CreateInstance(type);
        var backend = type.GetField("backend", AllInstance).GetValue(window);
        var info = backend.GetType().GetMethod("ReadInfoAsync", AllInstance,
            new[] { typeof(string), typeof(string), typeof(CancellationToken) });

        async Task AssertEncryption(string path, string selector, string expected)
        {
            var task = (Task)info.Invoke(backend, new object[] { path, selector, CancellationToken.None });
            await task;
            var metadata = task.GetType().GetProperty("Result").GetValue(task);
            if ((string)metadata.GetType().GetProperty("Encryption").GetValue(metadata) != expected)
                throw new InvalidOperationException($"Unexpected encryption after folder Archive Fix: {selector ?? path}");
        }

        async Task ClickArchiveFix(ContextMenu menu, string openedHandler)
        {
            type.GetMethod(openedHandler, AllInstance).Invoke(window, new object[] { menu, new RoutedEventArgs() });
            var command = menu.Items.OfType<MenuItem>().Single(item =>
                (item.Header as TextBlock)?.Text == "Archive Fix для всех RPF…");
            command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var busy = type.GetField("operationRunning", AllInstance);
            var timeout = Stopwatch.StartNew();
            while ((bool)busy.GetValue(window))
            {
                if (timeout.Elapsed > TimeSpan.FromSeconds(15))
                    throw new TimeoutException("Folder Archive Fix did not complete.");
                await Task.Delay(25);
            }
        }

        window.Show();
        try
        {
            await (Task)type.GetMethod("OpenPhysicalFolderAsync", AllInstance).Invoke(window, new object[] { root });
            var list = (ListView)window.FindName("FileList");
            list.SelectedItem = list.Items.Cast<object>().Single(row =>
                (string)row.GetType().GetProperty("Name").GetValue(row) == "selected.rpf");
            await ClickArchiveFix(list.ContextMenu, "FileListContextMenu_Opened");

            var outerPath = Path.Combine(folder, "outer.rpf");
            await AssertEncryption(outerPath, null, "NG");
            await AssertEncryption(outerPath, "outer.rpf\\inner.rpf", "NG");
            await AssertEncryption(Path.Combine(subfolder, "other.RPF"), null, "NG");
            await AssertEncryption(Path.Combine(root, "outside.rpf"), null, "OPEN");
            if (File.ReadAllText(otherFile) != "untouched")
                throw new InvalidOperationException("Folder Archive Fix modified a non-RPF file.");

            var tree = (TreeView)window.FindName("ArchiveTree");
            await WaitForIdleAsync(Dispatcher.CurrentDispatcher);
            var current = type.GetField("currentNode", AllInstance).GetValue(window);
            var treeEntry = tree.Items.Cast<object>().Single(item =>
                ReferenceEquals(item.GetType().GetProperty("Node").GetValue(item), current));
            type.GetMethod("ClearTreeVisualSelection", AllInstance).Invoke(window, null);
            type.GetField("selectedTreeNode", AllInstance).SetValue(window, treeEntry);
            await ClickArchiveFix(tree.ContextMenu, "ArchiveTreeContextMenu_Opened");
            await AssertEncryption(Path.Combine(root, "outside.rpf"), null, "NG");

            if (Directory.EnumerateDirectories(root, ".rpf-tool-*", SearchOption.AllDirectories).Any())
                throw new InvalidOperationException("Folder Archive Fix left a staging directory.");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS WPF Folder Archive Fix menus, subfolders, and nested RPFs.");
    }

    private static async Task VerifyYptArchiveContextAsync(Assembly wpfAsm, string workDir)
    {
        string CreateUpdate(string folderName, string selectedBloodEffect)
        {
            var folder = Path.Combine(workDir, folderName);
            Directory.CreateDirectory(folder);
            var archive = RpfFile.CreateNew(folder, "update.rpf");
            var common = RpfFile.CreateDirectory(archive.Root, "common");
            var data = RpfFile.CreateDirectory(common, "data");
            var configs = RpfFile.CreateDirectory(data, "effects");
            RpfFile.CreateFile(configs, "bloodfx.dat", Encoding.UTF8.GetBytes("001 " + selectedBloodEffect + "\n# comment_only\n"));
            RpfFile.CreateFile(configs, "ptxclipregions.dat", Encoding.UTF8.GetBytes("test_texture 1 1 0 0 1 1\n"));
            var nested = RpfFile.CreateNew(archive.Root, "ptfx_hi.rpf");
            RpfFile.CreateFile(nested.Root, "scriptfx.dat", Encoding.UTF8.GetBytes("entry 1 selected_script_fx\n"));
            return Path.Combine(folder, "update.rpf");
        }

        var first = CreateUpdate("first-context", "first_archive_blood");
        var second = CreateUpdate("second-context", "second_archive_blood");
        var context = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.YptArchiveContext", true);
        var read = context.GetMethod("ReadAsync", AllStatic);
        var names = new[] { "first_archive_blood", "second_archive_blood", "comment_only", "selected_script_fx" };
        async Task<string> Inspect(string path) => await (Task<string>)read.Invoke(null, new object[]
        {
            path, @"update.rpf\ptfx_hi.rpf\core.ypt", names, new[] { "test_texture" }, CancellationToken.None
        });
        var firstReport = await Inspect(first);
        var secondReport = await Inspect(second);
        if (!firstReport.Contains("first_archive_blood") || firstReport.Contains("second_archive_blood") ||
            !secondReport.Contains("second_archive_blood") || secondReport.Contains("first_archive_blood") ||
            firstReport.Contains("comment_only") || !firstReport.Contains("selected_script_fx") ||
            !firstReport.Contains("test_texture"))
            throw new InvalidOperationException("YPT DAT references did not resolve from the selected physical RPF and its nested folder.");
        Console.WriteLine("PASS YPT DAT references use only the selected update.rpf and match effect and texture names.");
    }

    private static async Task VerifyRealBloodContextAsync(Assembly wpfAsm, string gtaFolder)
    {
        const string ns = "CodeWalker.RpfExplorer.WpfPrototype.";
        const string entry = @"update.rpf\x64\patch\data\effects\ptfx_hi.rpf\core.ypt";
        var archive = Path.Combine(gtaFolder, "update", "update.rpf");
        var gameAssets = wpfAsm.GetType(ns + "GamePreviewAssets", true);
        var extracted = (string)gameAssets.GetMethod("Extract", AllStatic).Invoke(null,
            new object[] { gtaFolder, false, @"update\update.rpf", entry, CancellationToken.None });
        if (!File.Exists(extracted)) throw new InvalidOperationException("Could not read real core.ypt.");
        var engineType = wpfAsm.GetType(ns + "PtfxPreviewEngine", true);
        var engine = engineType.GetMethod("TryLoad", AllStatic).Invoke(null, new object[] { extracted });
        var effects = ((IEnumerable)engineType.GetProperty("OrderedEffects").GetValue(engine)).Cast<object>()
            .Select(effect => (string)effect.GetType().GetProperty("Name").GetValue(effect)).ToArray();
        var context = wpfAsm.GetType(ns + "YptArchiveContext", true);
        var report = await (Task<string>)context.GetMethod("ReadAsync", AllStatic).Invoke(null,
            new object[] { archive, entry, effects, Array.Empty<string>(), CancellationToken.None });
        if (!report.Contains("bloodfx.dat") || !report.Contains("blood_entry") || !report.Contains("Зоны попадания"))
            throw new InvalidOperationException("Real bloodfx.dat did not resolve core.ypt effects and body zones.");
        Console.WriteLine("PASS real update.rpf: bloodfx.dat resolves core.ypt effects and body zones");
    }

    private static async Task VerifyGlobalSearchRootAsync(Assembly wpfAsm, string workDir)
    {
        const string ns = "CodeWalker.RpfExplorer.WpfPrototype.";
        var mainType = wpfAsm.GetType(ns + "MainWindow", true);
        var window = (Window)Activator.CreateInstance(mainType);
        var settings = mainType.GetField("settings", AllInstance).GetValue(window);
        var settingsType = settings.GetType();
        var gta = settingsType.GetProperty("GtaPath");
        var originalPath = (string)gta.GetValue(settings);
        var fakeGta = Directory.CreateDirectory(Path.Combine(workDir, "search-gta")).FullName;
        var away = Directory.CreateDirectory(Path.Combine(workDir, "away-from-search")).FullName;
        File.WriteAllBytes(Path.Combine(fakeGta, "PlayGTAV.exe"), Array.Empty<byte>());
        File.WriteAllBytes(Path.Combine(fakeGta, "inline_test_small.txt"), new byte[11]);
        File.WriteAllBytes(Path.Combine(fakeGta, "inline_test_large.dat"), new byte[812]);
        File.WriteAllBytes(Path.Combine(fakeGta, "inline_test_medium.xml"), new byte[140]);
        File.WriteAllBytes(Path.Combine(away, "unrelated.txt"), new byte[13]);
        gta.SetValue(settings, fakeGta);
        var favorites = (IList)settingsType.GetProperty("Favorites").GetValue(settings);
        var savedFavorites = favorites.Cast<object>().ToArray();
        favorites.Clear();
        window.Show();
        try
        {
            var gtaNodeField = mainType.GetField("gtaRootNode", AllInstance);
            var timer = Stopwatch.StartNew();
            while (gtaNodeField.GetValue(window) == null && timer.Elapsed < TimeSpan.FromSeconds(7)) await Task.Delay(30);
            if (gtaNodeField.GetValue(window) == null) throw new InvalidOperationException("Search fixture GTA root was not initialized.");
            await WaitForIdleAsync(window.Dispatcher);
            var searchBox = (TextBox)window.FindName("SearchBox");
            var toggle = (System.Windows.Controls.Primitives.ToggleButton)window.FindName("GlobalSearchToggle");
            var items = (ListView)window.FindName("FileList");
            searchBox.Text = "inline_test_";
            toggle.IsChecked = true;
            await ((Task)mainType.GetMethod("RunGlobalSearchDebouncedAsync", AllInstance).Invoke(window, new object[] { true }))
                .WaitAsync(TimeSpan.FromSeconds(15));
            if (items.Items.Count != 3) throw new InvalidOperationException("Expected 3 global results.");

            var tree = (TreeView)window.FindName("ArchiveTree");
            var searchRoot = tree.Items[1];
            var node = searchRoot.GetType().GetProperty("Node").GetValue(searchRoot);
            if (!Equals(searchRoot.GetType().GetProperty("DisplayName").GetValue(searchRoot), "Глобальный поиск") ||
                searchRoot.GetType().GetProperty("Icon").GetValue(searchRoot) == null ||
                !((Panel)window.FindName("RootTabsPanel")).Children.Cast<FrameworkElement>().Any(tab => ReferenceEquals(tab.Tag, node)))
                throw new InvalidOperationException("Expected a search root with an icon under GTA V and a matching tab.");

            var header = (GridViewColumnHeader)window.FindName("SizeColumnHeader");
            header.RaiseEvent(new RoutedEventArgs(GridViewColumnHeader.ClickEvent, header));
            await WaitForIdleAsync(window.Dispatcher);
            long[] Sizes() => items.Items.Cast<object>().Select(row => (long)row.GetType().GetProperty("SizeBytes").GetValue(row)).ToArray();
            if (!Sizes().SequenceEqual(new long[] { 812, 140, 11 }))
                throw new InvalidOperationException("Sorting by size removed or misordered global results.");
            header.RaiseEvent(new RoutedEventArgs(GridViewColumnHeader.ClickEvent, header));
            await WaitForIdleAsync(window.Dispatcher);
            if (!Sizes().SequenceEqual(new long[] { 11, 140, 812 }))
                throw new InvalidOperationException("Global results did not sort in the opposite direction.");

            await (Task)mainType.GetMethod("OpenPathAsync", AllInstance).Invoke(window, new object[] { away });
            if (toggle.IsChecked == true || items.Items.Count != 1) throw new InvalidOperationException("Search did not yield to folder navigation.");
            await (Task)mainType.GetMethod("NavigateToNodeAsync", AllInstance).Invoke(window, new[] { node, (object)false });
            if (toggle.IsChecked != true || searchBox.Text != "inline_test_" || !Sizes().SequenceEqual(new long[] { 11, 140, 812 }))
                throw new InvalidOperationException("Returning to the search tab lost the saved query or result order.");
            mainType.GetMethod("CloseSpecificRoot", AllInstance).Invoke(window, new[] { node });
            await WaitForIdleAsync(window.Dispatcher);
            if (toggle.IsChecked == true || tree.Items.Contains(searchRoot) || items.Items.Count != 1)
                throw new InvalidOperationException("Closing the global-search tab did not restore the folder.");
            Console.WriteLine("PASS global search root and tab: sort both ways, browse another folder, restore results and close search");
        }
        finally
        {
            gta.SetValue(settings, originalPath);
            favorites.Clear();
            foreach (var item in savedFavorites) favorites.Add(item);
            window.Close();
        }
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

    private static async Task VerifyNativeModelPreviewAsync(Assembly wpfAsm, string workDir, string gtaFolder)
    {
        const string ns = "CodeWalker.RpfExplorer.WpfPrototype.";
        var gameAssets = wpfAsm.GetType(ns + "GamePreviewAssets", true);
        var extract = gameAssets.GetMethod("Extract", AllStatic);
        const string pedFolder = @"x64v.rpf\models\cdimages\streamedpeds_mp.rpf\mp_m_freemode_01";
        var fixture = (string)extract.Invoke(null, new object[] { gtaFolder, false, "x64v.rpf",
            pedFolder + @"\head_000_r.ydd", CancellationToken.None });
        var texture = (string)extract.Invoke(null, new object[] { gtaFolder, false, "x64v.rpf",
            pedFolder + @"\head_diff_000_a_whi.ytd", CancellationToken.None });
        if (!File.Exists(fixture) || !File.Exists(texture)) throw new InvalidOperationException("Missing archive preview fixtures.");

        var root = RpfFile.CreateNew(workDir, "preview.rpf", RpfEncryption.OPEN);
        var inner = RpfFile.CreateNew(root.Root, "ped.rpf", RpfEncryption.OPEN);
        var folder = RpfFile.CreateDirectory(inner.Root, "ped");
        RpfFile.CreateFile(folder, Path.GetFileName(fixture), File.ReadAllBytes(fixture));
        RpfFile.CreateFile(folder, Path.GetFileName(texture), File.ReadAllBytes(texture));
        var viewerType = wpfAsm.GetType(ns + "ModelViewerWindow", true);
        var mainType = wpfAsm.GetType(ns + "MainWindow", true);
        var window = (Window)Activator.CreateInstance(mainType);
        window.Show();
        try
        {
            var preview = mainType.GetMethod("PreviewArchiveEntryAsync", AllInstance);
            var timer = Stopwatch.StartNew();
            await (Task)preview.Invoke(window, new object[]
            {
                Path.Combine(workDir, "preview.rpf"), @"preview.rpf\ped.rpf\ped\head_000_r.ydd", "head_000_r.ydd", true
            });
            var viewer = window.OwnedWindows.Cast<Window>().Single(viewerType.IsInstanceOfType);
            await ((Task)viewerType.GetMethod("WaitForFirstFrameAsync", AllInstance).Invoke(viewer, null)).WaitAsync(TimeSpan.FromSeconds(15));
            var modelPath = (string)viewerType.GetField("extractedPath", AllInstance).GetValue(viewer);
            if (File.Exists(modelPath) || !File.Exists(Path.Combine(Path.GetDirectoryName(modelPath), Path.GetFileName(texture))))
                throw new InvalidOperationException("Expected an in-memory model with a companion texture resolved in the nested RPF.");
            Console.WriteLine($"PASS nested RPF model reaches first frame through Rust without a temporary model file ({timer.ElapsedMilliseconds} ms)");
        }
        finally
        {
            window.Close();
            await WaitForIdleAsync(Dispatcher.CurrentDispatcher);
        }
    }

    private static async Task VerifyAutomaticYcdPedAsync(Assembly wpfAsm)
    {
        const string ns = "CodeWalker.RpfExplorer.WpfPrototype.";
        var assets = (string)wpfAsm.GetType(ns + "PackagedAssets", true).GetProperty("DirectoryPath", AllStatic).GetValue(null);
        var viewerType = wpfAsm.GetType(ns + "AnimationViewerWindow", true);
        foreach (var (file, expectedPed) in new[] { ("move_f@multiplayer.ycd", "female"), ("move_p_m_zero.ycd", "player_zero") })
        {
            var path = Path.Combine(assets, "PedAnims", file);
            var window = (Window)Activator.CreateInstance(viewerType, new object[] { path, file, null, null, null });
            window.Show();
            try
            {
                var pedField = viewerType.GetField("activePed", AllInstance);
                var timer = Stopwatch.StartNew();
                while (pedField.GetValue(window) == null && timer.Elapsed < TimeSpan.FromSeconds(12)) await Task.Delay(50);
                if (!Equals(expectedPed, pedField.GetValue(window)))
                    throw new InvalidOperationException($"{file}: expected {expectedPed}. {((TextBlock)window.FindName("StatusText")).Text}");
                var list = (ListBox)window.FindName("ClipsList");
                var walkClip = list.Items.Cast<object>().FirstOrDefault(row =>
                    ((string)row.GetType().GetProperty("Name").GetValue(row)).Equals("walk", StringComparison.OrdinalIgnoreCase));
                if (walkClip != null) list.SelectedItem = walkClip;
                var readyField = viewerType.GetField("sceneReady", AllInstance);
                while (!(bool)readyField.GetValue(window) && timer.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(50);
                var controller = viewerType.GetField("ped", AllInstance).GetValue(window);
                var meshes = (IList)controller.GetType().GetField("dynamicPedMeshes", AllInstance).GetValue(controller);
                var mesh = meshes.Cast<object>().First(item => ((Array)item.GetType().GetField("Item3").GetValue(item)).Length > 0);
                var vertices = (System.Numerics.Vector3[])mesh.GetType().GetField("Item3").GetValue(mesh);
                var before = vertices.ToArray();
                await Task.Delay(300);
                if (before.Zip(vertices, System.Numerics.Vector3.Distance).All(distance => distance < .001f))
                    throw new InvalidOperationException($"{file}: PED vertices do not move during playback.");
                var timeField = viewerType.GetField("time", AllInstance);
                var time = (double)timeField.GetValue(window);
                var updates = 0;
                void ObserveFrame(object _, EventArgs __)
                {
                    var updated = (double)timeField.GetValue(window);
                    if (updated != time) { updates++; time = updated; }
                }
                var pace = Stopwatch.StartNew();
                CompositionTarget.Rendering += ObserveFrame;
                try { await Task.Delay(1100); }
                finally { CompositionTarget.Rendering -= ObserveFrame; }
                var posesPerSecond = updates / pace.Elapsed.TotalSeconds;
                var timeline = (FrameworkElement)window.FindName("Timeline");
                var duration = (double)timeline.GetType().GetProperty("Duration").GetValue(timeline);
                viewerType.GetMethod("SetPlaying", AllInstance).Invoke(window, new object[] { false });
                viewerType.GetMethod("Seek", AllInstance).Invoke(window, new object[] { duration * .5 });
                await Task.Delay(100);
                if (Math.Abs((double)timeField.GetValue(window) - duration * .5) > .001 ||
                    !((TextBlock)window.FindName("Timecode")).Text.Contains(" / "))
                    throw new InvalidOperationException("YCD timeline did not seek to and hold the requested position.");
                viewerType.GetMethod("ZoomTimeline", AllInstance).Invoke(window, new object[] { 5d, 150d });
                await WaitForIdleAsync(window.Dispatcher);
                var scroll = (ScrollViewer)window.FindName("TimelineScroll");
                if (scroll.ScrollableWidth <= 0) throw new InvalidOperationException("Zoomed timeline could not scroll horizontally.");
                Console.WriteLine($"PASS {file}: {expectedPed} mesh playback, pause/seek and timeline zoom ({posesPerSecond:N1} pose updates/s)");
            }
            finally
            {
                window.Close();
                await WaitForIdleAsync(Dispatcher.CurrentDispatcher);
            }
        }
    }

    private static async Task VerifyVehicleAnimationAsync(Assembly wpfAsm, string gtaFolder)
    {
        const string ns = "CodeWalker.RpfExplorer.WpfPrototype.";
        const string entry = @"x64e.rpf\levels\gta5\vehicles.rpf\va_carbonizzare.ycd";
        const string file = "va_carbonizzare.ycd";
        var archive = Path.Combine(gtaFolder, "x64e.rpf");
        var gameAssets = wpfAsm.GetType(ns + "GamePreviewAssets", true);
        var ycd = (string)gameAssets.GetMethod("Extract", AllStatic).Invoke(null,
            new object[] { gtaFolder, false, "x64e.rpf", entry, CancellationToken.None });
        if (!File.Exists(ycd)) throw new InvalidOperationException("Missing Carbonizzare YCD fixture.");

        var viewerType = wpfAsm.GetType(ns + "AnimationViewerWindow", true);
        var window = (Window)Activator.CreateInstance(viewerType, new object[] { ycd, file, null, archive, entry });
        window.Show();
        try
        {
            var ready = viewerType.GetField("sceneReady", AllInstance);
            var stopwatch = Stopwatch.StartNew();
            while (!(bool)ready.GetValue(window) && stopwatch.Elapsed < TimeSpan.FromSeconds(12)) await Task.Delay(50);
            if (!(bool)ready.GetValue(window) || viewerType.GetField("vehicle", AllInstance).GetValue(window) == null)
                throw new InvalidOperationException("Vehicle YCD could not attach the model in the same RPF folder. " +
                    ((TextBlock)window.FindName("StatusText")).Text);
            await Task.Delay(180);
            if ((double)viewerType.GetField("time", AllInstance).GetValue(window) <= 0)
                throw new InvalidOperationException("Vehicle YCD playback clock did not advance.");
            Console.WriteLine("PASS vehicle YCD auto-loads Carbonizzare from the same archive folder and starts playback");
        }
        finally { window.Close(); }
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

            var fileList = (ListView)mainWindow.FindName("FileList");
            var archiveTree = (TreeView)mainWindow.FindName("ArchiveTree");
            var nameCol = (GridViewColumn)mainWindow.FindName("NameColumn");
            if (ScrollViewer.GetHorizontalScrollBarVisibility(archiveTree) != ScrollBarVisibility.Disabled)
                throw new InvalidOperationException("ArchiveTree must disable horizontal scrolling.");
            if (!double.IsNaN(nameCol.Width))
                throw new InvalidOperationException("FileList must start each listing with automatic column widths.");

            var testFolder = Directory.CreateDirectory(Path.Combine(workDir, "column-test")).FullName;
            for (var index = 0; index < 80; index++)
                File.WriteAllText(Path.Combine(testFolder, $"file-{index:D3}.txt"), "short");
            var longName = "zz-" + new string('W', 150) + ".txt";
            var longPath = Path.Combine(testFolder, longName);
            File.WriteAllText(longPath, "long");
            mainWindow.WindowState = WindowState.Normal;
            mainWindow.Width = mainWindow.MinWidth;
            var openPath = mwType.GetMethod("OpenPathAsync", AllInstance);
            await (Task)openPath.Invoke(mainWindow, new object[] { testFolder });
            await WaitForIdleAsync(mainWindow.Dispatcher);
            var firstWidth = nameCol.ActualWidth;
            var lastRow = fileList.Items.Cast<object>().Single(row =>
                (string)row.GetType().GetProperty("Name").GetValue(row) == longName);
            if (fileList.ItemContainerGenerator.ContainerFromItem(lastRow) != null)
                throw new InvalidOperationException("The long row must initially be below the realized rows.");

            fileList.ScrollIntoView(lastRow);
            await WaitForIdleAsync(mainWindow.Dispatcher);
            var rowContainer = fileList.ItemContainerGenerator.ContainerFromItem(lastRow);
            var text = EnumerateVisuals(rowContainer).OfType<TextBlock>().Single(item => item.Text == longName);
            var naturalTextWidth = new FormattedText(longName, System.Globalization.CultureInfo.CurrentCulture,
                text.FlowDirection, new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch),
                text.FontSize, text.Foreground, VisualTreeHelper.GetDpi(text).PixelsPerDip).Width;
            if (nameCol.ActualWidth <= firstWidth || text.ActualWidth + 1 < naturalTextWidth || text.TextTrimming != TextTrimming.None)
                throw new InvalidOperationException($"Long name clipped: text width {text.ActualWidth:N0}/{naturalTextWidth:N0}, column {firstWidth:N0} -> {nameCol.ActualWidth:N0}.");

            var scroll = EnumerateVisuals(fileList).OfType<ScrollViewer>().First();
            if (scroll.ComputedHorizontalScrollBarVisibility != Visibility.Visible || scroll.ScrollableWidth <= 0)
                throw new InvalidOperationException("Wide file columns must have a horizontal scrollbar.");
            var nameHeader = (GridViewColumnHeader)mainWindow.FindName("NameColumnHeader");
            if (nameHeader.Template.FindName("PART_HeaderGripper", nameHeader) is UIElement { IsHitTestVisible: true })
                throw new InvalidOperationException("Dragging the header must not override automatic sizing.");

            await (Task)openArch.Invoke(mainWindow, new object[] { aesRpf });
            await WaitForIdleAsync(mainWindow.Dispatcher);
            if (!double.IsNaN(nameCol.Width) || nameCol.ActualWidth > firstWidth * 2)
                throw new InvalidOperationException("Column widths did not reset when navigating back to a short listing.");
            Console.WriteLine("PASS FileList auto-sizes after virtualized scrolling and resets on navigation");
        }
        finally
        {
            try { mainWindow.Close(); } catch { }
            await WaitForIdleAsync(Dispatcher.CurrentDispatcher);
        }

        Console.WriteLine("PASS portable OPEN / AES / NG browse, decrypt & MainWindow open (.NET 10)");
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
