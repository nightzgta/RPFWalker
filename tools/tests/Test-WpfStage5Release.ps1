param(
    [string]$BuildDir = "",
    [string]$RealOpenRpf = "C:\Users\night\Desktop\nightzmodz.rpf",
    [string]$GtaFolder = "D:\GTAV",
    [ValidateRange(0, 1000)][int]$PerfRuns = 0,
    [string]$ArchiveFixBenchDir = "",
    [switch]$ColdResources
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
        "CodeWalker.AI.dll",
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
    <Reference Include="SharpDX.Mathematics">
      <HintPath>$portableDir\SharpDX.Mathematics.dll</HintPath>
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
using System.Windows.Media.Imaging;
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
        var perfRuns = int.Parse(args[5]);
        var archiveFixBenchDir = args[6];
        var coldResources = args.Length > 7 && args[7] == "cold";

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
                failure ??= new TimeoutException("Stage 5 portable harness timed out.");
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
            }, null, perfRuns > 0 ? Math.Max(90000, perfRuns * 5000) : 90000, Timeout.Infinite);

            async Task RunSuiteAsync()
            {
                try
                {
                    if (perfRuns > 0)
                    {
                        if (coldResources) await MeasureColdResourceOpenAsync(wpfAsm, gtaFolder, perfRuns);
                        else await MeasureViewersAsync(wpfAsm, workDir, gtaFolder, perfRuns);
                        return;
                    }
                    if (!string.IsNullOrEmpty(archiveFixBenchDir))
                    {
                        await MeasureFolderArchiveFixAsync(wpfAsm, archiveFixBenchDir);
                        return;
                    }
                    VerifyPortableResolution(wpfAsm, portableDir);
                    await VerifyTreeFollowsFileListAsync(wpfAsm, settings, gtaFolder);
                    VerifyGamePreviewAssets(wpfAsm, gtaFolder);
                    VerifyRasterConversion(wpfAsm, portableDir, workDir);
                    await VerifyArchiveToolsAsync(wpfAsm, portableDir, workDir);
                    await VerifyFolderArchiveFixAsync(wpfAsm, workDir);
                    await VerifyContextMenuEditorAsync(wpfAsm, settings, workDir);
                    await VerifyArchiveOpenRecoveryAsync(wpfAsm, workDir);
                    await VerifyRustBatchMoveAndDefragAsync(wpfAsm, workDir);
                    await VerifyYptArchiveContextAsync(wpfAsm, workDir);
                    await VerifyRealBloodContextAsync(wpfAsm, gtaFolder);
                    await VerifyYptModelResolutionAsync(wpfAsm, workDir, gtaFolder);
                    await VerifyFbxRemovedAsync(wpfAsm, workDir);
                    await VerifyGlobalSearchRootAsync(wpfAsm, workDir);
                    await VerifySearchXmlExportAsync(wpfAsm, portableDir, workDir, gtaFolder);
                    await VerifyNativeModelPreviewAsync(wpfAsm, workDir, gtaFolder);
                    await VerifyArchiveTexturePreviewAsync(wpfAsm, workDir);
                    await VerifyYtdThumbnailSizeAsync(wpfAsm, settings, workDir);
                    VerifyAppliedModelVariant(wpfAsm, workDir);
                    await VerifyAutomaticYcdPedAsync(wpfAsm, workDir);
                    await VerifyVehicleAnimationAsync(wpfAsm, gtaFolder, workDir);
                    await VerifyNamedAnimationModelsAsync(wpfAsm, workDir);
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

    private static async Task VerifyArchiveOpenRecoveryAsync(Assembly wpfAsm, string workDir)
    {
        var type = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.MainWindow", true);
        var window = (Window)Activator.CreateInstance(type);
        var backend = type.GetField("backend", AllInstance).GetValue(window);
        var fullFix = backend.GetType().GetMethod("FullFixAsync", AllInstance);
        var openArchive = type.GetMethod("OpenArchiveForBenchmarkAsync", AllInstance);
        var restoreRoots = type.GetMethod("RestoreSavedRootsInBackgroundForTestAsync", AllInstance);
        var source = Path.Combine(workDir, "heal.rpf");
        var renamed = Path.Combine(workDir, "переименован.rpf");
        var journal = Path.Combine(workDir, ".heal.rpf.rpfwalker-fix-journal");
        var fixture = RpfFile.CreateNew(workDir, "heal.rpf");
        RpfFile.CreateFile(fixture.Root, "example.txt", "example"u8.ToArray());
        var original = File.ReadAllBytes(source);
        await (Task)fullFix.Invoke(backend, new object[] { source, CancellationToken.None });
        var encrypted = File.ReadAllBytes(source);
        File.Copy(source, renamed);

        var tableEnd = 16 + 16 * BitConverter.ToInt32(original, 4) + BitConverter.ToInt32(original, 8);
        using (var writer = new BinaryWriter(File.Create(journal)))
        {
            writer.Write("RPFFIX01"u8);
            writer.Write((ulong)encrypted.Length);
            writer.Write((ulong)File.GetCreationTimeUtc(source).ToFileTimeUtc());
            writer.Write(1UL);
            writer.Write(0UL);
            writer.Write((ulong)tableEnd);
            writer.Write(original, 0, tableEnd);
            writer.Write(encrypted, 0, tableEnd);
        }
        using (var partial = File.OpenWrite(source))
            partial.Write(original, 0, 25);

        window.Show();
        try
        {
            await (Task)restoreRoots.Invoke(window, new object[] { new[] { source, renamed }, null, CancellationToken.None });
            if (File.Exists(journal) || !File.ReadAllBytes(source).SequenceEqual(original))
                throw new InvalidOperationException("Restoring saved archives did not repair the interrupted header write.");

            await (Task)openArchive.Invoke(window, new object[] { renamed });
            var rows = (IList)type.GetField("currentRows", AllInstance).GetValue(window);
            if (rows.Count != 1 || (string)rows[0].GetType().GetProperty("Name").GetValue(rows[0]) != "example.txt")
                throw new InvalidOperationException("The renamed NG archive did not open on its current path.");
            await (Task)fullFix.Invoke(backend, new object[] { renamed, CancellationToken.None });
            if (!File.ReadAllBytes(renamed).SequenceEqual(encrypted))
                throw new InvalidOperationException("Opening or fixing the renamed archive changed its bytes.");
            Console.WriteLine("PASS restored saved archive after interrupted ArchiveFix and opened renamed NG without rewriting it");
        }
        finally
        {
            window.Close();
            await WaitForIdleAsync(Dispatcher.CurrentDispatcher);
        }
    }

    private static async Task MeasureFolderArchiveFixAsync(Assembly wpfAsm, string benchDir)
    {
        var archives = Directory.EnumerateFiles(benchDir, "*.rpf", SearchOption.AllDirectories)
            .ToDictionary(file => file, File.GetLastWriteTimeUtc);
        if (archives.Count == 0) throw new InvalidOperationException("ArchiveFix benchmark directory is empty.");
        var type = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.MainWindow", true);
        var window = (Window)Activator.CreateInstance(type);
        window.Show();
        try
        {
            await WaitForIdleAsync(window.Dispatcher);
            var stopwatch = Stopwatch.StartNew();
            await (Task)type.GetMethod("ExecuteFolderArchiveFixAsync", AllInstance).Invoke(window, new object[] { benchDir });
            stopwatch.Stop();
            if (archives.Any(archive => archive.Value != File.GetLastWriteTimeUtc(archive.Key)))
                throw new InvalidOperationException("ArchiveFix changed a fixture expected to be already encrypted.");
            var status = ((TextBlock)window.FindName("StatusText")).Text;
            if (!status.Contains("ошибок: 0", StringComparison.Ordinal))
                throw new InvalidOperationException(status);
            Console.WriteLine($"PERF Folder ArchiveFix {stopwatch.Elapsed.TotalMilliseconds:F0} ms · {status}");
        }
        finally
        {
            window.Close();
            await WaitForIdleAsync(Dispatcher.CurrentDispatcher);
        }
    }

    private static async Task VerifyContextMenuEditorAsync(Assembly wpfAsm, object settings, string workDir)
    {
        const string ns = "CodeWalker.RpfExplorer.WpfPrototype.";
        var archive = RpfFile.CreateNew(workDir, "context-menus.rpf");
        RpfFile.CreateFile(archive.Root, "sample.ytd", "texture"u8.ToArray());
        RpfFile.CreateFile(archive.Root, "sample.ydd", "model"u8.ToArray());
        RpfFile.CreateFile(archive.Root, "sample.txt", "text"u8.ToArray());
        var mainType = wpfAsm.GetType(ns + "MainWindow", true);
        var settingsType = wpfAsm.GetType(ns + "SettingsWindow", true);
        var menuSettings = settings.GetType().GetProperty("ContextMenus");
        var originalSettings = menuSettings.GetValue(settings);
        var main = (Window)Activator.CreateInstance(mainType);
        var editor = (Window)Activator.CreateInstance(settingsType, AllInstance, null, new object[] { settings, null }, null);
        main.Show();
        editor.Owner = main;
        editor.Show();
        try
        {
            await (Task)mainType.GetMethod("OpenArchiveForBenchmarkAsync", AllInstance).Invoke(main,
                new object[] { Path.Combine(workDir, "context-menus.rpf") });
            settingsType.GetMethod("SelectCategoryByKey", AllInstance).Invoke(editor, new object[] { "context-menus" });
            await WaitForIdleAsync(editor.Dispatcher);
            var areaPicker = (ListBox)editor.FindName("ContextMenuAreaPicker");
            var profilePicker = (ListBox)editor.FindName("ContextMenuProfilePicker");
            profilePicker.SelectedItem = profilePicker.Items.Cast<object>().Single(profile =>
                (string)profile.GetType().GetProperty("Id").GetValue(profile) == "file.archive.ytd");
            var commands = (ListBox)editor.FindName("ContextMenuCommandList");
            var preview = (ItemsControl)editor.FindName("ContextMenuPreviewItems");

            object Row(string title) => commands.Items.Cast<object>().Single(row =>
                (string)row.GetType().GetProperty("DefaultTitle").GetValue(row) == title);
            static string Header(MenuItem item) => item.Header is TextBlock text ? text.Text : item.Header?.ToString();
            MenuItem[] FileMenu(string name)
            {
                var fileList = (ListView)main.FindName("FileList");
                fileList.SelectedItem = fileList.Items.Cast<object>().Single(row =>
                    (string)row.GetType().GetProperty("Name").GetValue(row) == name);
                var menu = fileList.ContextMenu;
                mainType.GetMethod("FileListContextMenu_Opened", AllInstance).Invoke(main, new object[] { menu, new RoutedEventArgs() });
                return menu.Items.OfType<MenuItem>().ToArray();
            }

            if (FileMenu("sample.ytd").Any(item => Header(item) == "Информация о файле…") ||
                main.FindName("ArchiveInfoButton") is not Button { ToolTip: "Информация о файле" })
                throw new InvalidOperationException("File information should be available from the bottom-right button by default.");

            var open = Row("Открыть");
            if (areaPicker.Items.Count < 4 || profilePicker.Items.Count < 10)
                throw new InvalidOperationException("The editor did not expose the available contexts and file types.");
            var openPreview = preview.Items.OfType<MenuItem>().Single(item => (string)item.Tag == "Open");
            openPreview.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, openPreview));
            if (!ReferenceEquals(commands.SelectedItem, open))
                throw new InvalidOperationException("Clicking a live preview entry did not select its command.");

            await WaitForIdleAsync(editor.Dispatcher);
            var menuInsertion = settingsType.GetMethod("GetMenuInsertionIndex", AllInstance);
            var move = settingsType.GetMethod("MoveContextMenuRow", AllInstance, null, new[] { typeof(int), typeof(int) }, null);
            var endOfList = (int)menuInsertion.Invoke(editor, new object[] { commands, commands.ActualHeight + 20 });
            var startOfPreview = (int)menuInsertion.Invoke(editor, new object[] { preview, -10d });
            if (endOfList != commands.Items.Count || startOfPreview != 0)
                throw new InvalidOperationException($"Drag insertion: end {endOfList}/{commands.Items.Count}, start {startOfPreview}.");
            move.Invoke(editor, new object[] { commands.Items.IndexOf(open), endOfList - 1 });
            if ((string)preview.Items.OfType<MenuItem>().Last().Tag != "Open")
                throw new InvalidOperationException("Dragging to the bottom did not change the preview order.");
            move.Invoke(editor, new object[] { commands.Items.IndexOf(open), startOfPreview });
            commands.SelectedItem = open;
            settingsType.GetMethod("ContextMenuMoveUp_Click", AllInstance).Invoke(editor, new object[] { null, new RoutedEventArgs() });
            open.GetType().GetProperty("CustomTitle").SetValue(open, "Открыть текстуру");
            var xml = Row("Экспортировать XML");
            xml.GetType().GetProperty("Visible").SetValue(xml, false);
            var info = Row("Информация о файле…");
            info.GetType().GetProperty("Visible").SetValue(info, true);
            var copy = Row("Копировать путь");
            copy.GetType().GetProperty("SeparatorBefore").SetValue(copy, true);

            if (Header(preview.Items.OfType<MenuItem>().First()) != "Открыть текстуру" ||
                preview.Items.OfType<MenuItem>().Any(item => Header(item) == "Экспортировать XML"))
                throw new InvalidOperationException("The YTD preview did not follow edited menu commands.");
            var copyIndex = preview.Items.IndexOf(preview.Items.OfType<MenuItem>().Single(item => (string)item.Tag == "CopyPath"));
            if (preview.Items[copyIndex - 1] is not Separator)
                throw new InvalidOperationException("The preview did not show the configured separator.");
            if (!ReferenceEquals(menuSettings.GetValue(settings), originalSettings) ||
                !FileMenu("sample.ytd").Any(item => Header(item) == "Экспортировать XML"))
                throw new InvalidOperationException("The context menu changed before applying the editor.");

            if (!(bool)settingsType.GetMethod("TryApplyToSettings", AllInstance).Invoke(editor, null))
                throw new InvalidOperationException("The context menu editor did not apply.");
            var active = FileMenu("sample.ytd");
            if (!active.Select(Header).SequenceEqual(preview.Items.OfType<MenuItem>().Select(Header)))
                throw new InvalidOperationException("The YTD file menu differs from its settings preview.");
            if (!FileMenu("sample.ydd").Any(item => Header(item) == "Экспортировать XML"))
                throw new InvalidOperationException("The YTD profile affected the YDD profile.");
            if (FileMenu("sample.txt").Any(item => Header(item) == "Экспортировать XML"))
                throw new InvalidOperationException("A plain file incorrectly gained XML export.");

            var settingsPath = (string)settings.GetType().GetProperty("SettingsFilePath", AllStatic).GetValue(null);
            using (var json = JsonDocument.Parse(File.ReadAllText(settingsPath)))
            {
                var saved = json.RootElement.GetProperty("ContextMenus").GetProperty("file.archive.ytd");
                if (saved[0].GetProperty("Title").GetString() != "Открыть текстуру")
                    throw new InvalidOperationException("The customized menu was not saved to settings.json.");
            }
            settingsType.GetMethod("ContextMenuResetProfile_Click", AllInstance).Invoke(editor, new object[] { null, new RoutedEventArgs() });
            if (Header(preview.Items.OfType<MenuItem>().First()) != "Открыть" ||
                preview.Items.OfType<MenuItem>().Any(item => Header(item) == "Информация о файле…") ||
                !preview.Items.OfType<MenuItem>().Any(item => Header(item) == "Экспортировать XML"))
                throw new InvalidOperationException("Reset did not restore the default YTD menu.");

            Console.WriteLine("PASS context menu editor previews, renames, reorders, hides, separates, saves and resets a type-specific menu");
        }
        finally
        {
            menuSettings.SetValue(settings, originalSettings);
            settings.GetType().GetMethod("Save").Invoke(settings, null);
            editor.Close();
            main.Close();
            await WaitForIdleAsync(Dispatcher.CurrentDispatcher);
        }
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

        var type = wpfAsm.GetType(ns + "StructuredViewerWindow", true);
        var mainType = wpfAsm.GetType(ns + "MainWindow", true);
        var main = (Window)Activator.CreateInstance(mainType);
        main.Show();
        mainType.GetMethod("OpenStructuredViewer", AllInstance).Invoke(main, new object[] { extracted, "core.ypt", null, archive, entry });
        var window = main.OwnedWindows.Cast<Window>().Single(item => item.GetType().Name == "ParticleViewerWindow");
        try
        {
            await ((Task)type.GetMethod("WaitForFirstFrameAsync", AllInstance).Invoke(window, null)).WaitAsync(TimeSpan.FromSeconds(15));
            var surface = (FrameworkElement)window.FindName("NativeViewport");
            var draw = surface.GetType().GetEvent("Draw");
            var playing = type.GetMethod("SetPreviewPlaying", AllInstance);
            var time = type.GetField("previewTime", AllInstance);
            var frames = 0;
            void OnFrame(object _, EventArgs __) => frames++;
            EventHandler countFrame = OnFrame;
            var counter = Delegate.CreateDelegate(draw.EventHandlerType, countFrame.Target, countFrame.Method);
            playing.Invoke(window, new object[] { false });
            await Task.Delay(150);
            var one = GetEffectWithLayers(1, 1);
            var list = (ListBox)window.FindName("ItemsList");
            var timeline = (FrameworkElement)window.FindName("YptTimeline");
            if (((TextBlock)window.FindName("OutlinerTitle")).Text != "ЭФФЕКТЫ" ||
                ((FrameworkElement)window.FindName("ParticleInspector")).Visibility != Visibility.Visible ||
                ((FrameworkElement)window.FindName("LayersSectionBorder")).Visibility != Visibility.Collapsed ||
                Grid.GetColumnSpan((FrameworkElement)window.FindName("YptTimelineArea")) != 5)
                throw new InvalidOperationException("The particle viewer lacks a dedicated outliner, inspector, and full-width timeline.");
            var effectSearch = (System.Windows.Controls.Primitives.ToggleButton)window.FindName("EffectSearchButton");
            var effectHeader = (FrameworkElement)window.FindName("OutlinerTitle");
            if (effectSearch.TranslatePoint(new Point(), window).X <= effectHeader.TranslatePoint(new Point(), window).X + effectHeader.ActualWidth)
                throw new InvalidOperationException("The YPT search button is not on the right of the effect heading.");
            Toggle(effectSearch, true);
            var filter = (TextBox)window.FindName("FilterBox");
            if (!filter.IsVisible) throw new InvalidOperationException("The effect search button did not open the filter.");
            filter.Text = one;
            await GetRowAsync(one);
            if (list.Items.Cast<object>().Any(row => !((string)row.GetType().GetProperty("Name").GetValue(row)).Contains(one, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("The particle filter showed unrelated effects.");
            Toggle(effectSearch, false);
            var tabs = (TabControl)window.FindName("MainTabs");
            var contextButton = (System.Windows.Controls.Primitives.ToggleButton)window.FindName("ParticleContextButton");
            Toggle(contextButton, true);
            if (tabs.SelectedItem != window.FindName("YptArchiveContextTab"))
                throw new InvalidOperationException("The YPT header did not open the archive context.");
            Toggle((System.Windows.Controls.Primitives.ToggleButton)window.FindName("ParticleOverviewButton"), true);
            if (tabs.SelectedItem != window.FindName("OverviewTab"))
                throw new InvalidOperationException("The YPT header did not return to the effect.");
            var scroll = (ScrollViewer)window.FindName("YptTimelineScroll");
            var oneRow = await GetRowAsync(one);
            list.SelectedItem = oneRow;
            await WaitForIdleAsync(window.Dispatcher);
            var viewportHeight = surface.ActualHeight;
            if (timeline.ActualHeight is < 79 or > 81 || scroll.ActualHeight > 105)
                throw new InvalidOperationException("One YPT emitter should take exactly three rows including the two guides.");
            var timelineType = timeline.GetType();
            var tracksProperty = timelineType.GetProperty("Tracks");
            var layerButtons = ((Panel)window.FindName("YptLayerButtons")).Children
                .OfType<System.Windows.Controls.Primitives.ToggleButton>().ToArray();
            if (layerButtons.Length != 3 || layerButtons[0].IsChecked != true || layerButtons[1].IsChecked != false || layerButtons[2].IsChecked != false)
                throw new InvalidOperationException("Expected an enabled emitter plus independent domain and origin switches.");
            var seek = type.GetMethod("SeekYpt", AllInstance);
            var duration = (double)timelineType.GetProperty("Duration").GetValue(timeline);
            var particleCount = (TextBlock)window.FindName("ParticleCountText");
            foreach (var fraction in new[] { .12, .25, .48, .66, .85 })
            {
                seek.Invoke(window, new object[] { duration * fraction });
                if (particleCount.Text != "0") break;
            }
            if (particleCount.Text == "0")
                throw new InvalidOperationException($"The test emitter {one} never rendered any particles.");
            Toggle(layerButtons[0], false);
            if (particleCount.Text != "0" || TrackEnabled(0))
                throw new InvalidOperationException("Switching an emitter layer off did not remove the particles and dim its track.");
            Toggle(layerButtons[0], true);
            Toggle(layerButtons[1], true);
            Toggle(layerButtons[2], true);
            if (!TrackEnabled(0) || !TrackEnabled(1) || !TrackEnabled(2) ||
                !(bool)type.GetField("yptShowDomain", AllInstance).GetValue(window) ||
                !(bool)type.GetField("yptShowOrigin", AllInstance).GetValue(window))
                throw new InvalidOperationException("The guide switches did not activate their corresponding layers.");
            Toggle(layerButtons[1], false);
            Toggle(layerButtons[2], false);
            var layerPosition = layerButtons[0].TranslatePoint(new Point(), window).X;
            scroll.ScrollToHorizontalOffset(scroll.ViewportWidth);
            await WaitForIdleAsync(window.Dispatcher);
            if (scroll.HorizontalOffset < scroll.ViewportWidth * .95 ||
                Math.Abs(layerButtons[0].TranslatePoint(new Point(), window).X - layerPosition) > 2)
                throw new InvalidOperationException("Layer switches did not stay visible while scrolling the long timeline.");
            scroll.ScrollToHorizontalOffset(0);
            await WaitForIdleAsync(window.Dispatcher);
            var originalTracks = tracksProperty.GetValue(timeline);
            var manyTracks = Array.CreateInstance(timelineType.GetNestedType("Track", BindingFlags.NonPublic), 12);
            for (var index = 0; index < manyTracks.Length; index++)
                manyTracks.SetValue(((IList)originalTracks)[0], index);
            tracksProperty.SetValue(timeline, manyTracks);
            timelineType.GetMethod("UpdateExtent").Invoke(timeline, new object[] { scroll.ViewportWidth });
            await WaitForIdleAsync(window.Dispatcher);
            if (scroll.ScrollableHeight <= 0 || surface.ActualHeight >= viewportHeight || scroll.ActualHeight > 180)
                throw new InvalidOperationException("Many YPT emitters do not use a bounded, scrollable timeline.");
            tracksProperty.SetValue(timeline, originalTracks);
            timelineType.GetMethod("UpdateExtent").Invoke(timeline, new object[] { scroll.ViewportWidth });
            await WaitForIdleAsync(window.Dispatcher);
            var beyondEnd = duration + .5;
            if (scroll.ScrollableWidth < scroll.ViewportWidth ||
                (double)timelineType.GetProperty("SeekEnd").GetValue(timeline) < Math.Max(6, duration * 3))
                throw new InvalidOperationException("The particle timeline ends at the effect duration.");
            seek.Invoke(window, new object[] { beyondEnd });
            if (!Equals(beyondEnd, time.GetValue(window)))
                throw new InvalidOperationException("The particle playhead cannot seek beyond the effect.");
            seek.Invoke(window, new object[] { duration * .5 });
            if (!Equals(duration * .5, time.GetValue(window)))
                throw new InvalidOperationException("YPT timeline seek did not set the particle simulation time.");
            await Task.Delay(180);
            draw.AddEventHandler(surface, counter);
            var paused = (double)time.GetValue(window);
            await Task.Delay(350);
            if (frames != 0 || !Equals(paused, time.GetValue(window)))
                throw new InvalidOperationException("A paused YPT viewport continued animating or redrawing.");
            var renderer = type.GetField("renderer", AllInstance).GetValue(window);
            renderer.GetType().GetMethod("SetStandardView", AllInstance).Invoke(renderer, new object[] { "front" });
            await Task.Delay(120);
            if (frames == 0) throw new InvalidOperationException("YPT did not redraw after changing its camera.");
            var beforeResume = (double)time.GetValue(window);
            playing.Invoke(window, new object[] { true });
            var resumeDeadline = Stopwatch.StartNew();
            while ((double)time.GetValue(window) <= beforeResume && resumeDeadline.Elapsed < TimeSpan.FromSeconds(3))
                await Task.Delay(30);
            if ((double)time.GetValue(window) <= beforeResume)
                throw new InvalidOperationException("YPT playback did not resume.");
            draw.RemoveEventHandler(surface, counter);

            var advance = type.GetMethod("AdvanceYptPreview", AllInstance);
            var loop = (System.Windows.Controls.Primitives.ToggleButton)window.FindName("YptLoopToggle");
            var speed = (ComboBox)window.FindName("YptSpeedBox");
            playing.Invoke(window, new object[] { false });
            speed.SelectedIndex = 4;
            seek.Invoke(window, new object[] { duration * .2 });
            advance.Invoke(window, new object[] { duration * .15 });
            if (Math.Abs((double)time.GetValue(window) - duration * .5) > .00001)
                throw new InvalidOperationException("2× playback did not advance at double speed.");
            Toggle(loop, false);
            advance.Invoke(window, new object[] { duration });
            if (!Equals(duration, time.GetValue(window)))
                throw new InvalidOperationException("One-shot play did not stop at the end of the effect.");
            Toggle(loop, true);
            advance.Invoke(window, new object[] { duration * .125 });
            if (Math.Abs((double)time.GetValue(window) - duration * .25) > .00001)
                throw new InvalidOperationException("Loop mode did not wrap the effect.");

            Console.WriteLine("PASS YPT search on the right, long timeline, pinned emitter and guide layers, loop and playback speed");

            bool TrackEnabled(int index)
            {
                var track = ((IList)tracksProperty.GetValue(timeline))[index];
                return (bool)track.GetType().GetProperty("Enabled").GetValue(track);
            }

            static void Toggle(System.Windows.Controls.Primitives.ToggleButton button, bool value)
            {
                button.IsChecked = value;
                button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, button));
            }

            string GetEffectWithLayers(int min, int max)
            {
                var match = ((IEnumerable)engineType.GetProperty("OrderedEffects").GetValue(engine)).Cast<object>()
                    .First(effect =>
                    {
                        var count = ((ICollection)effect.GetType().GetProperty("Emitters").GetValue(effect)).Count;
                        return count >= min && count <= max;
                    });
                return (string)match.GetType().GetProperty("Name").GetValue(match);
            }

            async Task<object> GetRowAsync(string name)
            {
                var deadline = Stopwatch.StartNew();
                while (deadline.Elapsed < TimeSpan.FromSeconds(8))
                {
                    var row = list.Items.Cast<object>().FirstOrDefault(item =>
                        Equals(item.GetType().GetProperty("Name").GetValue(item), name));
                    if (row != null) return row;
                    await Task.Delay(30);
                }
                throw new InvalidOperationException("Effect was not available in the real core.ypt: " + name);
            }
        }
        finally
        {
            window.Close();
            main.Close();
            await WaitForIdleAsync(Dispatcher.CurrentDispatcher);
        }
    }

    private static async Task VerifyYptModelResolutionAsync(Assembly wpfAsm, string workDir, string gtaFolder)
    {
        const string ns = "CodeWalker.RpfExplorer.WpfPrototype.";
        const string name = "prop_roadcone02a";
        const string entry = @"x64f.rpf\levels\gta5\props\roadside\v_construction.rpf\prop_roadcone02a.ydr";
        var assets = wpfAsm.GetType(ns + "GamePreviewAssets", true);
        var path = (string)assets.GetMethod("Extract", AllStatic).Invoke(null,
            new object[] { gtaFolder, false, "x64f.rpf", entry, CancellationToken.None });
        if (!File.Exists(path)) throw new InvalidOperationException("Missing prop fixture.");
        var modelArchive = RpfFile.CreateNew(workDir, "ptfx-companion.rpf", RpfEncryption.OPEN);
        RpfFile.CreateFile(modelArchive.Root, name + ".ydr", File.ReadAllBytes(path));
        var archivePath = Path.Combine(workDir, "ptfx-companion.rpf");
        var ypt = Path.Combine(workDir, "particles-with-model.ypt");
        File.WriteAllBytes(ypt, Array.Empty<byte>());
        var type = wpfAsm.GetType(ns + "StructuredViewerWindow", true);
        var window = (Window)Activator.CreateInstance(type, new object[] { ypt, "fixture", null, archivePath, null });
        var backendType = wpfAsm.GetType(ns + "RpfCliBackend", true);
        using var backend = (IDisposable)Activator.CreateInstance(backendType, new object[] { null });
        try
        {
            var resolve = type.GetMethod("ResolveParticleModelAsync", AllInstance);
            var reference = new ParticleDrawable { Name = new string_r { Value = name }, NameHash = JenkHash.GenHash(name) };
            Task<string> Resolve() => (Task<string>)resolve.Invoke(window, new object[] { reference, backend, CancellationToken.None });
            var externalPath = await Resolve();
            if (!File.Exists(externalPath) || !File.ReadAllBytes(path).SequenceEqual(File.ReadAllBytes(externalPath)))
                throw new InvalidOperationException("YPT did not resolve the exact external prop in the opened archive.");

            var bytes = File.ReadAllBytes(path);
            var resource = RpfFile.CreateResourceFileEntry(ref bytes, 0);
            var drawable = RpfFile.GetFile<YdrFile>(resource, ResourceBuilder.Decompress(bytes)).Drawable;
            reference.Drawable = new DrawablePtfx
            {
                ShaderGroup = drawable.ShaderGroup,
                DrawableModels = drawable.DrawableModels,
                Skeleton = drawable.Skeleton,
                BoundingBoxMin = drawable.BoundingBoxMin,
                BoundingBoxMax = drawable.BoundingBoxMax,
                BoundingCenter = drawable.BoundingCenter,
                BoundingSphereRadius = drawable.BoundingSphereRadius
            };
            var loader = wpfAsm.GetType(ns + "InProcessModelSceneLoader", true).GetMethod("LoadParticleDrawable", AllStatic);
            var scene = loader.Invoke(null, new object[] { ypt, reference, CancellationToken.None });
            if (((ICollection)scene.GetType().GetProperty("Meshes").GetValue(scene)).Count == 0)
                throw new InvalidOperationException("YPT embedded drawable produced no visible geometry.");
            Console.WriteLine("PASS YPT resolves an external prop from its archive and loads an embedded drawable");
        }
        finally { window.Close(); }
    }

    private static async Task VerifyFbxRemovedAsync(Assembly wpfAsm, string workDir)
    {
        const string ns = "CodeWalker.RpfExplorer.WpfPrototype.";
        var type = wpfAsm.GetType(ns + "MainWindow", true);
        if (wpfAsm.GetType(ns + "FbxImportWindow") != null || type.GetMethod("FbxImport_Click", AllInstance) != null)
            throw new InvalidOperationException("The released assembly exposes the FBX importer.");
        var path = Path.Combine(workDir, "sample.fbx");
        var content = Encoding.UTF8.GetBytes("; FBX fixture");
        File.WriteAllBytes(path, content);
        var archive = RpfFile.CreateNew(workDir, "raw-fbx.rpf", RpfEncryption.OPEN);
        RpfFile.CreateFile(archive.Root, "sample.fbx", content);
        var window = (Window)Activator.CreateInstance(type);
        window.Show();
        try
        {
            type.GetMethod("OpenPhysicalFile", AllInstance).Invoke(window, new object[] { path });
            window.OwnedWindows.Cast<Window>().Single(viewer => viewer.GetType().Name == "PreviewWindow").Close();
            await (Task)type.GetMethod("PreviewArchiveEntryAsync", AllInstance).Invoke(window,
                new object[] { Path.Combine(workDir, "raw-fbx.rpf"), @"raw-fbx.rpf\sample.fbx", "sample.fbx", true });
            window.OwnedWindows.Cast<Window>().Single(viewer => viewer.GetType().Name == "PreviewWindow").Close();
            if (Directory.EnumerateFiles(workDir, "sample.ydr", SearchOption.AllDirectories).Any())
                throw new InvalidOperationException("Opening an FBX converted it to YDR.");
            Console.WriteLine("PASS FBX importer removed; physical and archived FBX use the generic file preview");
        }
        finally
        {
            window.Close();
            await WaitForIdleAsync(Dispatcher.CurrentDispatcher);
        }
    }

    private static async Task VerifyTreeFollowsFileListAsync(Assembly wpfAsm, object settings, string gtaFolder)
    {
        var type = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.MainWindow", true);
        var window = (Window)Activator.CreateInstance(type);
        var highlight = settings.GetType().GetProperty("HighlightActiveTreePath");
        var savedHighlight = highlight.GetValue(settings);
        window.Show();
        try
        {
            var fileList = (ListView)window.FindName("FileList");
            var tree = (TreeView)window.FindName("ArchiveTree");
            var currentNodeField = type.GetField("currentNode", AllInstance);
            var openSelection = type.GetMethod("OpenSelectedRowAsync", AllInstance);
            var openArchive = type.GetMethod("OpenArchiveForBenchmarkAsync", AllInstance);
            var archive = Path.Combine(gtaFolder, "x64v.rpf");
            await (Task)openArchive.Invoke(window, new object[] { archive });

            var models = await OpenFromListAsync("models");
            AssertPathExposed(models);
            if (!(bool)highlight.GetValue(settings) || !Equals(tree.SelectedItem, models))
                throw new InvalidOperationException("The tree does not select the active folder with default settings.");

            var cdimages = await OpenFromListAsync("cdimages");
            AssertPathExposed(cdimages);
            if (!Equals(tree.SelectedItem, cdimages))
                throw new InvalidOperationException("The tree selection did not follow cdimages.");

            var nested = await OpenFromListAsync("streamedpeds_mp.rpf");
            AssertPathExposed(nested);
            if (!Equals(tree.SelectedItem, nested))
                throw new InvalidOperationException("The tree selection did not follow the embedded RPF.");

            highlight.SetValue(settings, false);
            var ped = await OpenFromListAsync("mp_m_freemode_01");
            AssertPathExposed(ped);
            if (Equals(tree.SelectedItem, ped))
                throw new InvalidOperationException("The tree highlights the active folder with highlighting disabled.");

            var openFolder = type.GetMethod("OpenPhysicalFolderAsync", AllInstance);
            await (Task)openFolder.Invoke(window, new object[] { gtaFolder });
            highlight.SetValue(settings, true);
            var physicalArchive = await OpenFromListAsync("x64v.rpf");
            AssertPathExposed(physicalArchive);
            var physicalModels = await OpenFromListAsync("models");
            AssertPathExposed(physicalModels);
            if (!Equals(tree.SelectedItem, physicalModels))
                throw new InvalidOperationException("The tree selection did not follow the physical GTA folder into its archive.");
            Console.WriteLine("PASS file-list navigation synchronizes the tree for GTA folders, x64v.rpf, and its nested RPF");

            async Task<object> OpenFromListAsync(string name)
            {
                var row = fileList.Items.Cast<object>().Single(item =>
                    string.Equals((string)item.GetType().GetProperty("Name").GetValue(item), name, StringComparison.OrdinalIgnoreCase));
                var target = row.GetType().GetProperty("Node").GetValue(row);
                fileList.SelectedItem = row;
                await (Task)openSelection.Invoke(window, null);
                var deadline = Stopwatch.StartNew();
                while (!ReferenceEquals(currentNodeField.GetValue(window), target) && deadline.Elapsed < TimeSpan.FromSeconds(5))
                    await Task.Delay(20);
                if (!ReferenceEquals(currentNodeField.GetValue(window), target))
                    throw new InvalidOperationException("File-list navigation did not reach " + name);
                await WaitForIdleAsync(window.Dispatcher);
                var map = (IDictionary)type.GetField("treeNodeMap", AllInstance).GetValue(window);
                return map[target] ?? throw new InvalidOperationException("The archive tree does not contain " + name);
            }

            void AssertPathExposed(object node)
            {
                var nodeType = node.GetType();
                var parent = nodeType.GetProperty("Parent");
                var expanded = nodeType.GetProperty("IsExpanded");
                for (var ancestor = parent.GetValue(node); ancestor != null; ancestor = parent.GetValue(ancestor))
                {
                    if (!(bool)expanded.GetValue(ancestor))
                        throw new InvalidOperationException("The archive tree left an ancestor collapsed.");
                }
            }
        }
        finally
        {
            highlight.SetValue(settings, savedHighlight);
            window.Close();
            await WaitForIdleAsync(Dispatcher.CurrentDispatcher);
        }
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
            await ((Task)mainType.GetProperty("StartupBackgroundRestoreTask", AllInstance).GetValue(window)).WaitAsync(TimeSpan.FromSeconds(7));
            await WaitForIdleAsync(window.Dispatcher);
            var searchBox = (TextBox)window.FindName("SearchBox");
            var toggle = (System.Windows.Controls.Primitives.ToggleButton)window.FindName("GlobalSearchToggle");
            var items = (ListView)window.FindName("FileList");
            var search = mainType.GetMethod("RunGlobalSearchDebouncedAsync", AllInstance);
            var rootsBeforeSearch = ((TreeView)window.FindName("ArchiveTree")).Items.Count;
            toggle.IsChecked = true;
            searchBox.Text = "inline_te";
            await ((Task)search.Invoke(window, new object[] { false })).WaitAsync(TimeSpan.FromSeconds(15));
            searchBox.Text = "inline_test_ ";
            await ((Task)search.Invoke(window, new object[] { false })).WaitAsync(TimeSpan.FromSeconds(15));
            if (((TreeView)window.FindName("ArchiveTree")).Items.Count != rootsBeforeSearch + 1 || searchBox.Text != "inline_test_ ")
                throw new InvalidOperationException($"Draft query had {((TreeView)window.FindName("ArchiveTree")).Items.Count - rootsBeforeSearch} tabs; input ‹{searchBox.Text}›, toggle {toggle.IsChecked}.");
            await ((Task)search.Invoke(window, new object[] { true })).WaitAsync(TimeSpan.FromSeconds(15));
            if (items.Items.Count != 3) throw new InvalidOperationException("Expected 3 global results.");

            var tree = (TreeView)window.FindName("ArchiveTree");
            var searchRoot = tree.Items[tree.Items.Count - 1];
            var node = searchRoot.GetType().GetProperty("Node").GetValue(searchRoot);
            if (!Equals(searchRoot.GetType().GetProperty("DisplayName").GetValue(searchRoot), "inline_test_") ||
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

            searchBox.Text = "inline_test_large";
            await ((Task)mainType.GetMethod("RunGlobalSearchDebouncedAsync", AllInstance).Invoke(window, new object[] { true }))
                .WaitAsync(TimeSpan.FromSeconds(15));
            var otherRoot = tree.Items[tree.Items.Count - 1];
            var otherNode = otherRoot.GetType().GetProperty("Node").GetValue(otherRoot);
            if (!Equals(otherRoot.GetType().GetProperty("DisplayName").GetValue(otherRoot), "inline_test_large") ||
                !ReferenceEquals(tree.Items[tree.Items.Count - 2], searchRoot) ||
                !Sizes().SequenceEqual(new long[] { 812 }) ||
                !((Panel)window.FindName("RootTabsPanel")).Children.Cast<FrameworkElement>().Any(tab => ReferenceEquals(tab.Tag, otherNode)))
                throw new InvalidOperationException("A second query did not get its own named search node, results, and tab.");

            await (Task)mainType.GetMethod("OpenPathAsync", AllInstance).Invoke(window, new object[] { away });
            if (toggle.IsChecked == true || items.Items.Count != 1) throw new InvalidOperationException("Search did not yield to folder navigation.");
            await (Task)mainType.GetMethod("NavigateToNodeAsync", AllInstance).Invoke(window, new[] { node, (object)false });
            if (toggle.IsChecked != true || searchBox.Text != "inline_test_" || !Sizes().SequenceEqual(new long[] { 11, 140, 812 }))
                throw new InvalidOperationException("Returning to the search tab lost the saved query or result order.");
            if (!ReferenceEquals(tree.Items[tree.Items.Count - 1], otherRoot) ||
                !ReferenceEquals(tree.Items[tree.Items.Count - 2], searchRoot))
                throw new InvalidOperationException("Folder navigation did not keep saved queries after regular roots.");
            mainType.GetMethod("CloseSpecificRoot", AllInstance).Invoke(window, new[] { node });
            await WaitForIdleAsync(window.Dispatcher);
            if (toggle.IsChecked != true || searchBox.Text != "inline_test_large" || tree.Items.Contains(searchRoot) ||
                !tree.Items.Contains(otherRoot) || !Sizes().SequenceEqual(new long[] { 812 }))
                throw new InvalidOperationException($"Closing one search affected the other: on={toggle.IsChecked}, query={searchBox.Text}, old={tree.Items.Contains(searchRoot)}, remaining={tree.Items.Contains(otherRoot)}, rows={string.Join(",", Sizes())}.");
            mainType.GetMethod("CloseSpecificRoot", AllInstance).Invoke(window, new[] { otherNode });
            await WaitForIdleAsync(window.Dispatcher);
            if (toggle.IsChecked == true || tree.Items.Contains(otherRoot) || items.Items.Count != 1)
                throw new InvalidOperationException("Closing the last global-search tab did not restore the folder.");
            Console.WriteLine("PASS typing refines the search draft, submitted queries retain independent tabs, and size sorting survives navigation");
        }
        finally
        {
            gta.SetValue(settings, originalPath);
            favorites.Clear();
            foreach (var item in savedFavorites) favorites.Add(item);
            window.Close();
        }
    }

    private static async Task VerifySearchXmlExportAsync(Assembly asm, string portableDir, string workDir, string gtaFolder)
    {
        const string ns = "CodeWalker.RpfExplorer.WpfPrototype.";
        var mainType = asm.GetType(ns + "MainWindow", true);
        var rowType = mainType.GetNestedType("FileRow", BindingFlags.NonPublic);
        var resultType = asm.GetType(ns + "RpfSearchResult", true);
        var makeRow = rowType.GetMethod("FromSearchResult", AllStatic);
        var export = mainType.GetMethod("ExportXmlRowAsync", AllInstance);
        var openMenu = mainType.GetMethod("FileListContextMenu_Opened", AllInstance);
        var window = (Window)Activator.CreateInstance(mainType);
        window.Show();
        try
        {
            await ((Task)mainType.GetProperty("StartupBackgroundRestoreTask", AllInstance).GetValue(window)).WaitAsync(TimeSpan.FromSeconds(15));
            var list = (ListView)window.FindName("FileList");
            var cli = Path.Combine(portableDir, "rpfcli.exe");
            var output = Directory.CreateDirectory(Path.Combine(workDir, "search-xml")).FullName;
            foreach (var (archiveName, name, expectedRoot) in new[]
            {
                ("x64d.rpf", "cut_bigscore.ypt", "ParticleEffectsList"),
                ("x64v.rpf", "a_m_y_skater_01.ydd", "DrawableDictionary"),
                ("x64e.rpf", "va_carbonizzare.ycd", "ClipDictionary")
            })
            {
                var archive = Path.Combine(gtaFolder, archiveName);
                using var results = JsonDocument.Parse(await RunCliAsync(cli, "search", archive, name,
                    "--ext", Path.GetExtension(name), "--gta", gtaFolder, "--json"));
                var hit = results.RootElement.GetProperty("results").EnumerateArray().First(item => item.GetProperty("name").GetString() == name);
                var selector = hit.GetProperty("path").GetString();
                await ExportAsync(name, selector, hit.GetProperty("archive").GetString(), hit.GetProperty("type").GetString());

                var path = Path.Combine(output, Path.GetDirectoryName(selector), name + ".xml");
                AssertRoot(path, expectedRoot);
                Console.WriteLine($"PASS global search exports CodeWalker {Path.GetExtension(name)} from {archiveName} as {expectedRoot}");
            }
            var disk = Directory.EnumerateFiles(Path.Combine(workDir, "thumbnail-source"), "*.ytd", SearchOption.AllDirectories).First();
            await ExportAsync(Path.GetFileName(disk), disk, disk, "physical");
            AssertRoot(Path.Combine(output, Path.GetFileName(disk) + ".xml"), "TextureDictionary");
            var sidecarDir = Path.Combine(output, Path.GetFileNameWithoutExtension(disk));
            if (!Directory.Exists(sidecarDir) || !Directory.EnumerateFiles(sidecarDir, "*.dds").Any())
                throw new InvalidOperationException("Physical YTD export lost CodeWalker DDS sidecars.");
            Console.WriteLine("PASS global search exports physical YTD with canonical XML and DDS sidecars");

            async Task ExportAsync(string name, string path, string archive, string kind)
            {
                var hit = Activator.CreateInstance(resultType);
                resultType.GetProperty("Name").SetValue(hit, name);
                resultType.GetProperty("Path").SetValue(hit, path);
                resultType.GetProperty("Archive").SetValue(hit, archive);
                resultType.GetProperty("Type").SetValue(hit, kind);
                var row = makeRow.Invoke(null, new object[] { hit, false });
                list.ItemsSource = new[] { row };
                list.SelectedItem = row;
                openMenu.Invoke(window, new object[] { list.ContextMenu, new RoutedEventArgs() });
                if (!list.ContextMenu.Items.OfType<MenuItem>().Any(item => Equals(item.Tag, "ExportXml")))
                    throw new InvalidOperationException("Search result does not offer Export XML for " + name);
                await ((Task)export.Invoke(window, new object[] { row, output, CancellationToken.None })).WaitAsync(TimeSpan.FromSeconds(45));
            }

            static void AssertRoot(string path, string expected)
            {
                var root = System.Xml.Linq.XDocument.Load(path).Root?.Name.LocalName;
                if (root != expected) throw new InvalidOperationException($"{path}: expected CodeWalker XML root {expected}, got {root}.");
            }
        }
        finally { window.Close(); }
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

    private static async Task VerifyRustBatchMoveAndDefragAsync(Assembly wpfAsm, string workDir)
    {
        var type = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.RpfCliBackend", true);
        using var backend = (IDisposable)Activator.CreateInstance(type, new object[] { null });
        var move = type.GetMethod("TryMoveManyInProcessAsync", AllInstance);
        var defrag = type.GetMethod("DefragmentAsync", AllInstance);
        var source = RpfFile.CreateNew(workDir, "move-source.rpf", RpfEncryption.OPEN);
        var dest = RpfFile.CreateNew(workDir, "move-destination.rpf", RpfEncryption.OPEN);
        var input = RpfFile.CreateDirectory(source.Root, "input");
        RpfFile.CreateDirectory(source.Root, "local");
        var output = RpfFile.CreateDirectory(dest.Root, "output");
        RpfFile.CreateFile(input, "one.txt", Encoding.UTF8.GetBytes("source-one"));
        RpfFile.CreateFile(input, "two.txt", Encoding.UTF8.GetBytes("source-two"));
        RpfFile.CreateFile(output, "two.txt", Encoding.UTF8.GetBytes("destination-two"));
        RpfFile.CreateDirectory(input, "empty-folder");
        var srcPath = Path.Combine(workDir, "move-source.rpf");
        var dstPath = Path.Combine(workDir, "move-destination.rpf");
        Task<string> Move(string destination, string folder, string[] paths, string policy, CancellationToken token = default)
            => (Task<string>)move.Invoke(backend, new object[] { srcPath, destination, folder, paths, policy, null, token });

        var oldSource = File.ReadAllBytes(srcPath);
        var oldDestination = File.ReadAllBytes(dstPath);
        try
        {
            await Move(dstPath, @"output", new[] { @"input\one.txt", @"input\two.txt" }, "error");
            throw new InvalidOperationException("Expected a cross-archive collision.");
        }
        catch (IOException ex) when (ex.Message.Contains("already contains")) { }
        using (var token = new CancellationTokenSource())
        {
            token.Cancel();
            try
            {
                await Move(dstPath, "output", new[] { @"input\one.txt" }, "replace", token.Token);
                throw new InvalidOperationException("Expected cancellation for the cross-archive move.");
            }
            catch (OperationCanceledException) { }
        }
        if (!oldSource.SequenceEqual(File.ReadAllBytes(srcPath)) || !oldDestination.SequenceEqual(File.ReadAllBytes(dstPath)))
            throw new InvalidOperationException("Failed/cancelled batch move modified an RPF.");

        using var skipped = JsonDocument.Parse(await Move(dstPath, "output",
            new[] { @"input\one.txt", @"input\two.txt", @"input\empty-folder" }, "skip"));
        if (skipped.RootElement.GetProperty("moved").GetInt32() != 2 || skipped.RootElement.GetProperty("skipped").GetInt32() != 1)
            throw new InvalidOperationException("Cross-archive move did not honor skip.");
        using var local = JsonDocument.Parse(await Move(srcPath, "local", new[] { @"input\two.txt" }, "replace"));
        if (local.RootElement.GetProperty("moved").GetInt32() != 1)
            throw new InvalidOperationException("Same-archive move did not relocate the entry.");
        var reopen = new RpfFile(dstPath, "move-destination.rpf");
        reopen.ScanStructure(null, null);
        var movedDir = reopen.Root.Directories.Single(dir => dir.Name == "output");
        var movedFile = movedDir.Files.Single(file => file.Name == "one.txt");
        if (!movedDir.Directories.Any(dir => dir.Name == "empty-folder") ||
            Encoding.UTF8.GetString(reopen.ExtractFile(movedFile)) != "source-one")
            throw new InvalidOperationException("Moved contents or empty directory were lost.");
        var localArchive = new RpfFile(srcPath, "move-source.rpf");
        localArchive.ScanStructure(null, null);
        var nestedArchive = RpfFile.CreateNew(localArchive.Root, "inner.rpf", RpfEncryption.OPEN);
        RpfFile.CreateFile(nestedArchive.Root, "nested.txt", Encoding.UTF8.GetBytes("nested"));
        RpfFile.CreateFile(nestedArchive.Root, "retained.txt", Encoding.UTF8.GetBytes("retained"));
        RpfFile.CreateDirectory(nestedArchive.Root, "target");
        using var nested = JsonDocument.Parse(await Move(srcPath, @"inner.rpf\target", new[] { @"inner.rpf\nested.txt" }, "replace"));
        if (nested.RootElement.GetProperty("moved").GetInt32() != 1)
            throw new InvalidOperationException("Move within a single nested archive did not use Rust.");
        var beforeFallback = File.ReadAllBytes(srcPath);
        if (await Move(dstPath, "output", new[] { @"inner.rpf\retained.txt" }, "replace") != null ||
            !beforeFallback.SequenceEqual(File.ReadAllBytes(srcPath)))
            throw new InvalidOperationException("Move across archive containers did not defer safely.");
        var stagedFile = Path.Combine(workDir, "retained.txt");
        File.WriteAllText(stagedFile, "retained");
        var fallback = type.GetMethod("MoveManyAsync", AllInstance);
        using var fallbackResult = JsonDocument.Parse(await (Task<string>)fallback.Invoke(backend, new object[]
        {
            srcPath, dstPath, "output", new[] { @"inner.rpf\retained.txt" }, new[] { stagedFile },
            "replace", null, CancellationToken.None
        }));
        if (fallbackResult.RootElement.GetProperty("moved").GetArrayLength() != 1)
            throw new InvalidOperationException("CLI failed to move the entry across nested archive containers.");
        Console.WriteLine("PASS batch move: same, cross and nested archive, conflict policies, cancellation, payload, CLI fallback");

        var fixture = RpfFile.CreateNew(workDir, "defrag-toc.rpf", RpfEncryption.OPEN);
        RpfFile.CreateNew(fixture.Root, "broken.rpf", RpfEncryption.OPEN);
        var path = Path.Combine(workDir, "defrag-toc.rpf");
        var oldEntry = (RpfBinaryFileEntry)fixture.Root.Files.Single(file => file.Name == "broken.rpf");
        var broken = new byte[oldEntry.FileUncompressedSize];
        using (var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite))
        {
            long offset = (long)oldEntry.FileOffset * 512;
            stream.Position = offset;
            stream.ReadExactly(broken);
            BitConverter.GetBytes(4096u).CopyTo(broken, 4);
            stream.Position = offset;
            stream.Write(broken);
        }
        using var report = JsonDocument.Parse(await (Task<string>)defrag.Invoke(backend, new object[] { path, null, CancellationToken.None }));
        if (report.RootElement.GetProperty("preservedNested")[0].GetString() != "broken.rpf")
            throw new InvalidOperationException("Defrag did not report the broken nested TOC.");
        var outer = new RpfFile(path, "defrag-toc.rpf");
        outer.ScanStructure(null, null);
        if (!broken.SequenceEqual(outer.ExtractFile(outer.Root.Files.Single(file => file.Name == "broken.rpf"))))
            throw new InvalidOperationException("Defrag changed an opaque nested archive.");
        var topLevel = Path.Combine(workDir, "bad-root-toc.rpf");
        File.WriteAllBytes(topLevel, broken);
        try
        {
            await (Task<string>)defrag.Invoke(backend, new object[] { topLevel, null, CancellationToken.None });
            throw new Exception("Expected top-level defrag to reject an invalid TOC.");
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("bad-root-toc.rpf") && ex.Message.Contains("table ends at byte")) { }
        if (!broken.SequenceEqual(File.ReadAllBytes(topLevel)))
            throw new InvalidOperationException("Root TOC failure modified the archive.");
        Console.WriteLine("PASS defrag preserves broken nested TOC bytes and rejects a broken top-level TOC");
    }

    private static async Task MeasureColdResourceOpenAsync(Assembly wpfAsm, string gtaFolder, int runs)
    {
        const string ns = "CodeWalker.RpfExplorer.WpfPrototype.";
        var archive = Path.Combine(gtaFolder, "x64v.rpf");
        var selections = new[]
        {
            (Path: @"x64v.rpf\models\cdimages\streamedpeds_players.rpf\player_zero\head_000_r.ydd", Type: "ModelViewerWindow", Wait: "WaitForFirstFrameAsync"),
            (Path: @"x64v.rpf\models\cdimages\componentpeds_a_f_o.rpf\a_f_o_soucent_02.ytd", Type: "TextureViewerWindow", Wait: "WaitForInitialPreviewAsync")
        };
        var mainType = wpfAsm.GetType(ns + "MainWindow", true);
        var preview = mainType.GetMethod("PreviewArchiveEntryAsync", AllInstance);
        var clearModels = wpfAsm.GetType(ns + "InProcessModelSceneLoader", true).GetMethod("ClearCache", AllStatic);
        var clearArchives = wpfAsm.GetType(ns + "RpfNativeBridge", true).GetMethod("InvalidateArchiveCache", AllStatic);
        var window = (Window)Activator.CreateInstance(mainType);
        using var process = Process.GetCurrentProcess();
        window.Show();
        try
        {
            foreach (var selection in selections)
            {
                var viewerType = wpfAsm.GetType(ns + selection.Type, true);
                var waitForPreview = viewerType.GetMethod(selection.Wait, AllInstance);
                async Task<double> MeasureOpenAsync()
                {
                    clearArchives.Invoke(null, new object[] { archive });
                    clearModels.Invoke(null, null);
                    var elapsed = Stopwatch.StartNew();
                    await (Task)preview.Invoke(window, new object[] { archive, selection.Path, Path.GetFileName(selection.Path), false });
                    var viewer = window.OwnedWindows.Cast<Window>().Single(viewerType.IsInstanceOfType);
                    await ((Task)waitForPreview.Invoke(viewer, null)).WaitAsync(TimeSpan.FromSeconds(30));
                    elapsed.Stop();
                    viewer.Close();
                    await WaitForIdleAsync(window.Dispatcher);
                    return elapsed.Elapsed.TotalMilliseconds;
                }

                // Warm the graphics driver and JIT while measuring a cold archive and scene cache on each open.
                await MeasureOpenAsync();
                var cpu = process.TotalProcessorTime;
                var times = new double[runs];
                for (var i = 0; i < runs; i++)
                    times[i] = await MeasureOpenAsync();
                Array.Sort(times);
                var median = (times[(runs - 1) / 2] + times[runs / 2]) * 0.5;
                Console.WriteLine($"PERF cold {Path.GetExtension(selection.Path)} opens={runs} p50ms={median:F1} p95ms={times[(int)Math.Ceiling(runs * 0.95) - 1]:F1} cpuMs={(process.TotalProcessorTime - cpu).TotalMilliseconds:F1} file={selection.Path}");
            }
        }
        finally
        {
            window.Close();
            await WaitForIdleAsync(window.Dispatcher);
        }
    }

    private static async Task MeasureViewersAsync(Assembly wpfAsm, string workDir, string gtaFolder, int runs)
    {
        const string ns = "CodeWalker.RpfExplorer.WpfPrototype.";
        const string ped = @"x64v.rpf\models\cdimages\streamedpeds_mp.rpf\mp_m_freemode_01";
        var extract = wpfAsm.GetType(ns + "GamePreviewAssets", true).GetMethod("Extract", AllStatic);
        var models = new[] { "head_000_r.ydd", "head_001_r.ydd", "head_002_r.ydd" };
        var textures = new[] { "head_diff_000_a_whi.ytd", "head_diff_001_a_whi.ytd" };
        var archive = RpfFile.CreateNew(workDir, "bench.rpf", RpfEncryption.OPEN);
        var inner = RpfFile.CreateNew(archive.Root, "ped.rpf", RpfEncryption.OPEN);
        var folders = new[] { "samples-a", "samples-b" };
        var nodes = folders.Select(name => RpfFile.CreateDirectory(inner.Root, name)).ToArray();
        var files = new List<string>();
        foreach (var name in models.Concat(textures))
        {
            var path = (string)extract.Invoke(null, new object[] { gtaFolder, false, "x64v.rpf", ped + @"\" + name, CancellationToken.None });
            if (!File.Exists(path)) continue;
            var bytes = File.ReadAllBytes(path);
            foreach (var node in nodes) RpfFile.CreateFile(node, name, bytes);
            files.Add(name);
        }
        var modelNames = files.Where(name => name.EndsWith(".ydd")).ToArray();
        var textureNames = files.Where(name => name.EndsWith(".ytd")).ToArray();
        if (modelNames.Length == 0 || textureNames.Length == 0)
            throw new InvalidOperationException("Benchmark requires both YDD and YTD fixtures from GTA V.");
        Console.WriteLine("PERF fixtures: " + string.Join(", ", files));

        var mainType = wpfAsm.GetType(ns + "MainWindow", true);
        var modelType = wpfAsm.GetType(ns + "ModelViewerWindow", true);
        var textureType = wpfAsm.GetType(ns + "TextureViewerWindow", true);
        var preview = mainType.GetMethod("PreviewArchiveEntryAsync", AllInstance);
        var window = (Window)Activator.CreateInstance(mainType);
        using var process = Process.GetCurrentProcess();
        var phasePath = Path.Combine(workDir, "perf-phase.txt");
        window.Show();
        async Task<Window> OpenAsync(string name, bool model, string folder)
        {
            await (Task)preview.Invoke(window, new object[] { Path.Combine(workDir, "bench.rpf"),
                @"bench.rpf\ped.rpf\" + folder + @"\" + name, name, true });
            var type = model ? modelType : textureType;
            var viewer = window.OwnedWindows.Cast<Window>().Single(type.IsInstanceOfType);
            var first = type.GetMethod(model ? "WaitForFirstFrameAsync" : "WaitForInitialPreviewAsync", AllInstance);
            await ((Task)first.Invoke(viewer, null)).WaitAsync(TimeSpan.FromSeconds(15));
            return viewer;
        }

        try
        {
            var model = await OpenAsync(modelNames[0], true, folders[0]);
            var surface = (FrameworkElement)modelType.GetField("nativeViewport", AllInstance).GetValue(model);
            if (surface == null) throw new InvalidOperationException("Benchmark model surface was not found.");
            int idleFrames = 0;
            void CountFrame(object sender, EventArgs args) => idleFrames++;
            var draw = surface.GetType().GetEvent("Draw");
            var counter = Delegate.CreateDelegate(draw.EventHandlerType, ((EventHandler)CountFrame).Target, ((EventHandler)CountFrame).Method);
            await Task.Delay(750);
            draw.AddEventHandler(surface, counter);
            File.WriteAllText(phasePath, "idle");
            var startCpu = process.TotalProcessorTime;
            var timer = Stopwatch.StartNew();
            await Task.Delay(4000);
            process.Refresh();
            Console.WriteLine($"PERF idle wallMs={timer.ElapsedMilliseconds} cpuMs={(process.TotalProcessorTime - startCpu).TotalMilliseconds:F1} draws={idleFrames} privateMiB={process.PrivateMemorySize64 / 1048576d:F1} workingMiB={process.WorkingSet64 / 1048576d:F1}");
            draw.RemoveEventHandler(surface, counter);
            model.Close();
            await WaitForIdleAsync(window.Dispatcher);

            var modelMs = new List<double>();
            var textureMs = new List<double>();
            var navigateMs = new List<double>();
            var profiles = new Dictionary<string, List<double>>();
            await (Task)mainType.GetMethod("OpenArchiveForBenchmarkAsync", AllInstance).Invoke(window,
                new object[] { Path.Combine(workDir, "bench.rpf") });
            var navigate = mainType.GetMethod("NavigateToPathAsync", AllInstance);
            long peakPrivate = 0, peakWorking = 0;
            var allocations = GC.GetTotalAllocatedBytes();
            File.WriteAllText(phasePath, "open");
            startCpu = process.TotalProcessorTime;
            timer.Restart();
            for (int i = 0; i < runs; i++)
            {
                var isModel = i % 2 == 0;
                var names = isModel ? modelNames : textureNames;
                var folder = folders[i % folders.Length];
                var frame = Stopwatch.StartNew();
                var navigated = await (Task<bool>)navigate.Invoke(window, new object[] { @"bench.rpf\ped.rpf\" + folder, false });
                if (!navigated) throw new InvalidOperationException("Benchmark navigation failed: " + folder);
                navigateMs.Add(frame.Elapsed.TotalMilliseconds);
                frame.Restart();
                var viewer = await OpenAsync(names[(i / 2) % names.Length], isModel, folder);
                (isModel ? modelMs : textureMs).Add(frame.Elapsed.TotalMilliseconds);
                if (isModel)
                {
                    var profile = modelType.GetProperty("LastLoadProfile", AllInstance).GetValue(viewer);
                    AddProfile(profile, "ArchiveReadMs", "YDD.archiveRead");
                    AddProfile(profile, "CompanionTexturesMs", "YDD.companionTextures");
                    AddProfile(profile, "ConvertMs", "YDD.readParseDecode");
                    AddProfile(profile, "SceneParseMs", "YDD.prepare");
                    AddProfile(profile, "GpuUploadMs", "YDD.gpuUpload");
                    var target = modelType.GetField("nativeViewport", AllInstance).GetValue(viewer);
                    AddProfile(target, "LastD3D11SetupMs", "YDD.d3d11");
                    AddProfile(target, "LastD3D9SetupMs", "YDD.d3d9");
                    AddProfile(target, "LastRenderTargetSetupMs", "YDD.renderTarget");
                }
                else
                {
                    AddProfile(viewer, "LastMetadataMs", "YTD.readParse");
                    AddProfile(viewer, "LastFirstTextureMs", "YTD.firstTexture");
                }
                process.Refresh();
                peakPrivate = Math.Max(peakPrivate, process.PrivateMemorySize64);
                peakWorking = Math.Max(peakWorking, process.WorkingSet64);
                viewer.Close();
                await WaitForIdleAsync(window.Dispatcher);
            }
            process.Refresh();
            Console.WriteLine($"PERF open runs={runs} wallMs={timer.ElapsedMilliseconds} cpuMs={(process.TotalProcessorTime - startCpu).TotalMilliseconds:F1} allocMiB={(GC.GetTotalAllocatedBytes() - allocations) / 1048576d:F1} peakPrivateMiB={peakPrivate / 1048576d:F1} peakWorkingMiB={peakWorking / 1048576d:F1}");
            PrintLatency("YDD", modelMs);
            PrintLatency("YTD", textureMs);
            PrintLatency("navigation", navigateMs);
            foreach (var profile in profiles) PrintLatency(profile.Key, profile.Value);
            await MeasurePedAsync(wpfAsm, process, phasePath);

            void AddProfile(object value, string property, string label)
            {
                if (value?.GetType().GetProperty(property, AllInstance)?.GetValue(value) is not double ms) return;
                if (!profiles.TryGetValue(label, out var results)) profiles.Add(label, results = new List<double>());
                results.Add(ms);
            }
        }
        finally
        {
            File.WriteAllText(phasePath, "done");
            window.Close();
            await WaitForIdleAsync(window.Dispatcher);
        }

        static void PrintLatency(string format, List<double> timings)
        {
            if (timings.Count == 0) return;
            timings.Sort();
            double Percentile(double p) => timings[(int)Math.Ceiling(p * timings.Count) - 1];
            Console.WriteLine($"PERF {format} opens={timings.Count} p50ms={Percentile(0.5):F1} p95ms={Percentile(0.95):F1}");
        }
    }

    private static async Task MeasurePedAsync(Assembly wpfAsm, Process process, string phasePath)
    {
        const string ns = "CodeWalker.RpfExplorer.WpfPrototype.";
        const string file = "move_f@multiplayer.ycd";
        var assets = (string)wpfAsm.GetType(ns + "PackagedAssets", true).GetProperty("DirectoryPath", AllStatic).GetValue(null);
        var type = wpfAsm.GetType(ns + "AnimationViewerWindow", true);
        var window = (Window)Activator.CreateInstance(type, new object[] { Path.Combine(assets, "PedAnims", file), file, null, null, null });
        window.Show();
        try
        {
            var ready = type.GetField("sceneReady", AllInstance);
            var timer = Stopwatch.StartNew();
            while (!(bool)ready.GetValue(window) && timer.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(50);
            if (!(bool)ready.GetValue(window) || type.GetField("ped", AllInstance).GetValue(window) == null)
                throw new InvalidOperationException("PED benchmark fixture could not load.");
            await Task.Delay(750);
            var timeField = type.GetField("time", AllInstance);
            var time = (double)timeField.GetValue(window);
            int poses = 0;
            void Observe(object sender, EventArgs args)
            {
                var sample = (double)timeField.GetValue(window);
                if (time != sample) { poses++; time = sample; }
            }
            CompositionTarget.Rendering += Observe;
            File.WriteAllText(phasePath, "ped");
            var cpu = process.TotalProcessorTime;
            var allocated = GC.GetTotalAllocatedBytes();
            timer.Restart();
            try { await Task.Delay(4500); }
            finally { CompositionTarget.Rendering -= Observe; }
            process.Refresh();
            if (poses < 90) throw new InvalidOperationException("PED benchmark did not sustain playback.");
            Console.WriteLine($"PERF ped wallMs={timer.ElapsedMilliseconds} cpuMs={(process.TotalProcessorTime - cpu).TotalMilliseconds:F1} posesPerSecond={poses / timer.Elapsed.TotalSeconds:F1} allocMiB={(GC.GetTotalAllocatedBytes() - allocated) / 1048576d:F1} privateMiB={process.PrivateMemorySize64 / 1048576d:F1} workingMiB={process.WorkingSet64 / 1048576d:F1}");
        }
        finally
        {
            window.Close();
            await WaitForIdleAsync(Dispatcher.CurrentDispatcher);
        }
    }

    private static async Task VerifyArchiveTexturePreviewAsync(Assembly wpfAsm, string workDir)
    {
        const string ns = "CodeWalker.RpfExplorer.WpfPrototype.";
        const string archiveName = "texture-preview.rpf";
        const string fileName = "sample.ytd";
        const string selector = archiveName + @"\inner.rpf\" + fileName;
        var archivePath = Path.Combine(workDir, archiveName);
        var sample = Directory.EnumerateFiles(Path.Combine(workDir, "thumbnail-source"), "*.ytd", SearchOption.AllDirectories).First();
        var archive = RpfFile.CreateNew(workDir, archiveName);
        var inner = RpfFile.CreateNew(archive.Root, "inner.rpf");
        RpfFile.CreateFile(inner.Root, fileName, File.ReadAllBytes(sample));

        var mainType = wpfAsm.GetType(ns + "MainWindow", true);
        var viewerType = wpfAsm.GetType(ns + "TextureViewerWindow", true);
        var window = (Window)Activator.CreateInstance(mainType);
        window.Show();
        try
        {
            await (Task)mainType.GetMethod("OpenArchiveForBenchmarkAsync", AllInstance).Invoke(window, new object[] { archivePath });
            mainType.GetField("editMode", AllInstance).SetValue(window, true);
            var preview = mainType.GetMethod("PreviewArchiveEntryAsync", AllInstance);

            async Task<Window> OpenAsync()
            {
                await (Task)preview.Invoke(window, new object[] { archivePath, selector, fileName, true });
                var viewer = window.OwnedWindows.Cast<Window>().Single(viewerType.IsInstanceOfType);
                await ((Task)viewerType.GetMethod("WaitForInitialPreviewAsync", AllInstance).Invoke(viewer, null)).WaitAsync(TimeSpan.FromSeconds(15));
                var source = (string)viewerType.GetField("inputPath", AllInstance).GetValue(viewer);
                var workspace = (string)viewerType.GetField("workspaceDirectory", AllInstance).GetValue(viewer);
                if (File.Exists(source) || Directory.Exists(workspace))
                    throw new InvalidOperationException("Opening an archived YTD created a preview file or an edit workspace.");
                if (!(bool)viewerType.GetField("initialInputUnpacked", AllInstance).GetValue(viewer))
                    throw new InvalidOperationException("Archived YTD preview did not use the already unpacked resource.");
                return viewer;
            }

            static string SelectedName(Window viewer)
            {
                var selection = ((ListBox)viewer.FindName("TextureList")).SelectedItem;
                return (string)selection.GetType().GetProperty("Name").GetValue(selection);
            }

            async Task InvokeWriteButtonAsync(Window viewer, string handler)
            {
                viewerType.GetMethod(handler, AllInstance).Invoke(viewer, new object[] { null, new RoutedEventArgs() });
                var watch = Stopwatch.StartNew();
                while ((bool)viewerType.GetField("writing", AllInstance).GetValue(viewer))
                {
                    if (watch.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException(handler);
                    await Task.Delay(20);
                }
            }

            var texture = await OpenAsync();
            var originalName = SelectedName(texture);
            const string renamed = "rpfwalker_preview_test_d";
            var workPath = (string)viewerType.GetField("sourcePath", AllInstance).GetValue(texture);
            var mutateArgs = new object[] { renamed, "--rename-texture", new[] { workPath, originalName, renamed } };
            var mutate = viewerType.GetMethod("MutateAsync", AllInstance);
            await (Task)mutate.Invoke(texture, mutateArgs);
            if (!File.Exists(workPath) || SelectedName(texture) != renamed)
                throw new InvalidOperationException("Editing the archived YTD did not create its working copy or rename the texture.");
            await InvokeWriteButtonAsync(texture, "Undo_Click");
            var names = ((ListBox)texture.FindName("TextureList")).Items.Cast<object>()
                .Select(item => (string)item.GetType().GetProperty("Name").GetValue(item));
            if (!names.Contains(originalName) || names.Contains(renamed))
                throw new InvalidOperationException("Undo did not restore the original YTD texture name.");
            await (Task)mutate.Invoke(texture, mutateArgs);
            await InvokeWriteButtonAsync(texture, "Save_Click");
            if ((bool)viewerType.GetField("modified", AllInstance).GetValue(texture))
                throw new InvalidOperationException("Saving the archived YTD did not commit its pending change.");
            texture.Close();
            if (File.Exists(workPath)) throw new InvalidOperationException("The YTD workspace was left on disk after closing.");

            texture = await OpenAsync();
            var reopened = ((ListBox)texture.FindName("TextureList")).Items.Cast<object>()
                .Select(item => (string)item.GetType().GetProperty("Name").GetValue(item));
            if (!reopened.Contains(renamed)) throw new InvalidOperationException("Saving the YTD did not persist its change in the nested RPF.");
            texture.Close();
            Console.WriteLine("PASS archived YTD preview uses memory and preserves edit, undo, save and reopen");
        }
        finally
        {
            foreach (Window viewer in window.OwnedWindows.Cast<Window>().ToArray())
            {
                if (viewerType.IsInstanceOfType(viewer)) viewerType.GetField("modified", AllInstance).SetValue(viewer, false);
                viewer.Close();
            }
            window.Close();
            await WaitForIdleAsync(Dispatcher.CurrentDispatcher);
        }
    }

    private static async Task VerifyYtdThumbnailSizeAsync(Assembly wpfAsm, object settings, string workDir)
    {
        const string ns = "CodeWalker.RpfExplorer.WpfPrototype.";
        var root = Path.Combine(workDir, "thumbnail-sizes");
        Directory.CreateDirectory(root);
        var fixture = Directory.EnumerateFiles(Path.Combine(workDir, "thumbnail-source"), "*.ytd", SearchOption.AllDirectories).First();
        File.Copy(fixture, Path.Combine(root, "preview.ytd"));
        File.WriteAllText(Path.Combine(root, "regular.txt"), "test");

        var type = wpfAsm.GetType(ns + "MainWindow", true);
        var settingsType = settings.GetType();
        var size = settingsType.GetProperty("YtdThumbnailSize");
        var show = settingsType.GetProperty("ShowThumbnails");
        var originalSize = size.GetValue(settings);
        var originalShow = show.GetValue(settings);
        size.SetValue(settings, 18);
        show.SetValue(settings, true);
        var window = (Window)Activator.CreateInstance(type);
        window.Show();
        try
        {
            await (Task)type.GetMethod("OpenPhysicalFolderAsync", AllInstance).Invoke(window, new object[] { root });
            var list = (ListView)window.FindName("FileList");
            var name = (GridViewColumn)window.FindName("NameColumn");
            await WaitForIdleAsync(window.Dispatcher);
            var normalWidth = name.Width;
            if (SlotWidth("preview.ytd") != 20 || SlotWidth("regular.txt") != 20)
                throw new InvalidOperationException("The default YTD and file icon are not the same size.");
            size.SetValue(settings, 72);
            type.GetMethod("ApplySettingsFromDialog", AllInstance).Invoke(window, null);
            await WaitForIdleAsync(window.Dispatcher);
            if (SlotWidth("preview.ytd") != 74 || SlotWidth("regular.txt") != 20 || name.Width < 105 || name.Width <= normalWidth)
                throw new InvalidOperationException("Large YTD thumbnail did not reserve space while preserving normal rows.");
            Console.WriteLine("PASS YTD thumbnail size applies immediately without enlarging ordinary file rows.");

            double SlotWidth(string fileName)
            {
                var item = list.Items.Cast<object>().Single(row => Equals(row.GetType().GetProperty("Name").GetValue(row), fileName));
                return EnumerateVisuals(list.ItemContainerGenerator.ContainerFromItem(item)).OfType<Grid>()
                    .Single(grid => grid.Name == "FileIconSlot").ActualWidth;
            }
        }
        finally
        {
            size.SetValue(settings, originalSize);
            show.SetValue(settings, originalShow);
            window.Close();
            settingsType.GetMethod("Save").Invoke(settings, null);
        }
    }

    private static void VerifyAppliedModelVariant(Assembly wpfAsm, string workDir)
    {
        const string ns = "CodeWalker.RpfExplorer.WpfPrototype.";
        var assets = (string)wpfAsm.GetType(ns + "PackagedAssets", true).GetProperty("DirectoryPath", AllStatic).GetValue(null);
        var source = Path.Combine(assets, "freemode-ped", "mp_m_freemode_01");
        var root = Directory.CreateDirectory(Path.Combine(workDir, "variant-fixture")).FullName;
        var model = Path.Combine(root, "uppr_000_r.ydd");
        File.Copy(Path.Combine(source, "uppr_000_r.ydd"), model);
        if (!File.Exists(Path.Combine(source, "uppr_diff_000_a_whi.ytd")))
            throw new InvalidOperationException("Missing portable freemode YTD fixture.");
        var gameYtd = Path.Combine(source, "uppr_diff_000_a_whi.ytd");
        var loader = wpfAsm.GetType(ns + "InProcessModelSceneLoader", true).GetMethod("LoadOrGetCached", AllStatic);

        var mismatch = Path.Combine(root, "uppr_diff_000_a_whi.ytd");
        var variantC = Path.Combine(root, "uppr_diff_000_c_whi.ytd");
        WriteVariant(mismatch, "j");
        WriteVariant(variantC, "c");
        AssertApplied(variantC, "c");
        AssertApplied(variantC, "c", explicitlySelect: true, request: mismatch);
        WriteVariant(mismatch, "a");
        AssertApplied(mismatch, "a");
        AssertApplied(variantC, "c", explicitlySelect: true);
        Console.WriteLine("PASS model uses the closest valid variant, prefers A when present, and reports the rendered texture.");

        void WriteVariant(string target, string actualVariant)
        {
            var ytd = new YtdFile();
            ytd.Load(File.ReadAllBytes(gameYtd));
            var texture = ytd.TextureDict.Textures.data_items.First();
            texture.Name = $"uppr_diff_000_{actualVariant}_whi";
            texture.NameHash = JenkHash.GenHash(texture.Name);
            ytd.TextureDict.BuildFromTextureList(new List<Texture> { texture });
            File.WriteAllBytes(target, ytd.Save());
        }

        void AssertApplied(string expected, string letter, bool explicitlySelect = false, string request = null)
        {
            var scene = loader.Invoke(null, new object[] { model, root, false, CancellationToken.None,
                explicitlySelect ? request ?? expected : null, null });
            var sourceName = scene.GetType().GetProperty("AppliedYtdName").GetValue(scene) as string;
            var textureName = scene.GetType().GetProperty("AppliedYtdTextureName").GetValue(scene) as string;
            if (sourceName != Path.GetFileName(expected) || textureName != $"uppr_diff_000_{letter}_whi")
                throw new InvalidOperationException($"Expected variant {letter} from {Path.GetFileName(expected)}, rendered {sourceName} · {textureName}.");
        }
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

        var bridge = wpfAsm.GetType(ns + "RpfNativeBridge", true);
        var readResource = bridge.GetMethod("TryReadPreviewResource", AllStatic);
        foreach (var file in new[] { fixture, texture })
        {
            var packed = File.ReadAllBytes(file);
            var resource = readResource.Invoke(null, new object[] { Path.Combine(gtaFolder, "x64v.rpf"),
                pedFolder + @"\" + Path.GetFileName(file), gtaFolder, CancellationToken.None });
            if (resource == null) throw new InvalidOperationException("Could not read the native resource: " + file);
            var resourceType = resource.GetType();
            if (!( (byte[])resourceType.GetProperty("Data").GetValue(resource)).SequenceEqual(ResourceBuilder.Decompress(packed[16..])) ||
                (uint)resourceType.GetProperty("SystemFlags").GetValue(resource) != BitConverter.ToUInt32(packed, 8) ||
                (uint)resourceType.GetProperty("GraphicsFlags").GetValue(resource) != BitConverter.ToUInt32(packed, 12) ||
                (long)resourceType.GetProperty("PackedSize").GetValue(resource) != packed.LongLength)
                throw new InvalidOperationException("Legacy native resource differs from the packed extraction: " + file);
        }
        Console.WriteLine("PASS Rust preview resource matches Legacy YDD/YTD bytes, page flags and packed size");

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

    private static async Task VerifyAutomaticYcdPedAsync(Assembly wpfAsm, string workDir)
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
                var renderer = viewerType.GetField("renderer", AllInstance).GetValue(window);
                var rendererType = renderer.GetType();
                viewerType.GetMethod("Seek", AllInstance).Invoke(window, new object[] { 0d });
                var meshes = ((IEnumerable)rendererType.GetField("gpuMeshes", AllInstance).GetValue(renderer)).Cast<object>().ToArray();
                if (!meshes.Any(mesh => (bool)mesh.GetType().GetField("UseGpuSkinning", AllInstance).GetValue(mesh)))
                {
                    var ped = viewerType.GetField("ped", AllInstance).GetValue(window);
                    var count = ((Array)ped.GetType().GetField("skinMatricesGta", AllInstance).GetValue(ped)).Length;
                    throw new InvalidOperationException($"{file}: PED skinning did not reach the GPU ({count} bones).");
                }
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
                var capture = rendererType.GetMethod("CaptureOffscreenPng", AllInstance);
                var gpuFrame = Path.Combine(workDir, expectedPed + "-gpu.png");
                var cpuFrame = Path.Combine(workDir, expectedPed + "-cpu.png");
                var otherFrame = Path.Combine(workDir, expectedPed + "-later.png");
                void Capture(string path)
                {
                    if (!(bool)capture.Invoke(renderer, new object[] { path, 512, 512, "Transparent", false }))
                        throw new InvalidOperationException("Could not capture PED pose: " + path);
                }
                Capture(gpuFrame);
                var palette = rendererType.GetField("skinPalette", AllInstance);
                var original = palette.GetValue(renderer);
                palette.SetValue(renderer, null);
                try
                {
                    viewerType.GetMethod("Seek", AllInstance).Invoke(window, new object[] { duration * .5 });
                    Capture(cpuFrame);
                }
                finally { palette.SetValue(renderer, original); }
                viewerType.GetMethod("Seek", AllInstance).Invoke(window, new object[] { duration * .8 });
                Capture(otherFrame);
                var gpu = ReadPixels(gpuFrame);
                var cpu = ReadPixels(cpuFrame);
                var other = ReadPixels(otherFrame);
                if (gpu.Where((value, i) => i % 4 == 3 && value > 0).Count() < 500)
                    throw new InvalidOperationException("PED preview is empty.");
                var meanError = gpu.Zip(cpu, (a, b) => Math.Abs(a - b)).Average();
                if (meanError > 1 || gpu.Zip(other, (a, b) => Math.Abs(a - b)).Average() < .05)
                    throw new InvalidOperationException($"PED GPU geometry differs from CPU or did not animate. Mean error: {meanError:F4}.");
                viewerType.GetMethod("ZoomTimeline", AllInstance).Invoke(window, new object[] { 5d, 150d });
                await WaitForIdleAsync(window.Dispatcher);
                var scroll = (ScrollViewer)window.FindName("TimelineScroll");
                if (scroll.ScrollableWidth <= 0) throw new InvalidOperationException("Zoomed timeline could not scroll horizontally.");
                var existingTracks = (ICollection)timeline.GetType().GetProperty("Tracks").GetValue(timeline);
                if (existingTracks.Count == 1 && (timeline.ActualHeight > 41 || scroll.ActualHeight > 62))
                    throw new InvalidOperationException("A single YCD track reserves space for extra rows.");
                var trackType = timeline.GetType().GetNestedType("Track", BindingFlags.NonPublic);
                var manyTracks = Array.CreateInstance(trackType, 12);
                for (var index = 0; index < manyTracks.Length; index++)
                    manyTracks.SetValue(Activator.CreateInstance(trackType, "Track " + index, duration, 0d), index);
                timeline.GetType().GetProperty("Tracks").SetValue(timeline, manyTracks);
                viewerType.GetMethod("RefreshTimelineExtent", AllInstance).Invoke(window, null);
                await WaitForIdleAsync(window.Dispatcher);
                if (scroll.ScrollableHeight <= 0 || scroll.ActualHeight > 180)
                    throw new InvalidOperationException("The YCD timeline does not limit the space taken by many tracks.");
                Console.WriteLine($"PASS {file}: {expectedPed} GPU poses, CPU/GPU pixel parity (MAE {meanError:F4}), pause/seek and timeline zoom ({posesPerSecond:N1} pose updates/s)");
            }
            finally
            {
                window.Close();
                await WaitForIdleAsync(Dispatcher.CurrentDispatcher);
            }
        }

        static byte[] ReadPixels(string file)
        {
            using var stream = File.OpenRead(file);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var bitmap = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
            var output = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
            bitmap.CopyPixels(output, bitmap.PixelWidth * 4, 0);
            return output;
        }
    }

    private static async Task VerifyNamedAnimationModelsAsync(Assembly wpfAsm, string workDir)
    {
        const string ns = "CodeWalker.RpfExplorer.WpfPrototype.";
        var assets = (string)wpfAsm.GetType(ns + "PackagedAssets", true).GetProperty("DirectoryPath", AllStatic).GetValue(null);
        var ycd = Path.Combine(assets, "PedAnims", "move_p_m_zero.ycd");
        var type = wpfAsm.GetType(ns + "AnimationViewerWindow", true);
        var models = new[]
        {
            ("a_m_y_skater_01", "a_m_y_skater_01_anim_idle", true),
            ("prop_roadcone02a", "prop_roadcone02a_anim_idle", false),
            ("a_m_y_skater_01", "fixture_ped_dictionary", true)
        };
        var fixtureArchive = RpfFile.CreateNew(workDir, "ped-animation-context.rpf", RpfEncryption.OPEN);
        var fixtureArchivePath = Path.Combine(workDir, "ped-animation-context.rpf");
        RpfFile.CreateFile(fixtureArchive.Root, "peds.meta", Encoding.UTF8.GetBytes(
            "<CPedModelInfo__InitDataList><InitDatas><Item><Name>a_m_y_skater_01</Name>" +
            "<ClipDictionaryName>fixture_ped_dictionary</ClipDictionaryName></Item></InitDatas></CPedModelInfo__InitDataList>"));
        foreach (var (stem, dictionary, needsAnimation) in models)
        {
            var sample = Path.Combine(workDir, dictionary + ".ycd");
            File.Copy(ycd, sample);
            var archive = dictionary == "fixture_ped_dictionary" ? fixtureArchivePath : null;
            var selector = archive == null ? null : "ped-animation-context.rpf\\" + Path.GetFileName(sample);
            var window = (Window)Activator.CreateInstance(type, new object[] { sample, Path.GetFileName(sample), null, archive, selector });
            window.Show();
            try
            {
                var ready = type.GetField("sceneReady", AllInstance);
                var watch = Stopwatch.StartNew();
                while (!(bool)ready.GetValue(window) && watch.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(50);
                var preview = type.GetField("clipModel", AllInstance).GetValue(window);
                if (preview == null || !Equals(stem, preview.GetType().GetProperty("ModelName").GetValue(preview)) ||
                    (needsAnimation && !(bool)preview.GetType().GetProperty("HasAnimatedMeshes").GetValue(preview)))
                    throw new InvalidOperationException($"YCD did not auto-pick {stem}: {((TextBlock)window.FindName("StatusText")).Text}");
                Console.WriteLine("PASS YCD automatically finds " + stem + " in installed GTA V");
            }
            finally
            {
                window.Close();
                await WaitForIdleAsync(Dispatcher.CurrentDispatcher);
            }
        }
    }

    private static async Task VerifyVehicleAnimationAsync(Assembly wpfAsm, string gtaFolder, string workDir)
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

        var standalone = Path.Combine(workDir, "va_carbonizzare_door_open.ycd");
        File.Copy(ycd, standalone);
        var outsideArchive = (Window)Activator.CreateInstance(viewerType,
            new object[] { standalone, Path.GetFileName(standalone), null, null, null });
        outsideArchive.Show();
        try
        {
            var ready = viewerType.GetField("sceneReady", AllInstance);
            var stopwatch = Stopwatch.StartNew();
            while (!(bool)ready.GetValue(outsideArchive) && stopwatch.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(50);
            var match = viewerType.GetField("clipModel", AllInstance).GetValue(outsideArchive);
            var modelName = match?.GetType().GetProperty("ModelName").GetValue(match) as string;
            if (modelName is not ("carbonizzare" or "carbonizzare_hi"))
                throw new InvalidOperationException("The standalone vehicle YCD lost the vehicle model. " +
                    ((TextBlock)outsideArchive.FindName("StatusText")).Text);
            Console.WriteLine("PASS standalone vehicle YCD resolves a vehicle in GTA V by the prefixed filename");
        }
        finally { outsideArchive.Close(); }

        var engineType = wpfAsm.GetType(ns + "YcdPreviewEngine", true);
        var engine = engineType.GetMethod("TryLoad", AllStatic, new[] { typeof(string) }).Invoke(null, new object[] { standalone });
        var clip = engineType.GetMethod("BuildAnimationClip", AllInstance, null, new[] { typeof(int) }, null)
            .Invoke(engine, new object[] { 0 });
        var bones = ((IEnumerable)clip.GetType().GetProperty("Bones").GetValue(clip)).Cast<object>().ToList();
        var center = bones.FindIndex(bone => Equals("SKEL_Spine2", bone.GetType().GetProperty("Name").GetValue(bone)));
        var frames = (System.Numerics.Vector3[][])clip.GetType().GetProperty("Frames").GetValue(clip);
        if (center < 0 || frames[0][center].LengthSquared() > .00001f)
            throw new InvalidOperationException("The fallback skeleton did not center its torso at the world origin.");
        Console.WriteLine("PASS YCD fallback torso starts at world origin");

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
            if (!double.IsFinite(nameCol.Width) || nameCol.Width < 96)
                throw new InvalidOperationException("FileList did not assign a measured width before layout.");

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
            var typeColumn = (GridViewColumn)mainWindow.FindName("TypeColumn");
            var sizeColumn = (GridViewColumn)mainWindow.FindName("SizeColumn");
            var firstTypeWidth = typeColumn.ActualWidth;
            var firstSizeWidth = sizeColumn.ActualWidth;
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
            if (Math.Abs(nameCol.ActualWidth - firstWidth) > 1 || text.ActualWidth + 1 < naturalTextWidth ||
                text.TextTrimming != TextTrimming.None || Math.Abs(typeColumn.ActualWidth - firstTypeWidth) > 1 ||
                Math.Abs(sizeColumn.ActualWidth - firstSizeWidth) > 1)
                throw new InvalidOperationException($"Long name clipped: text width {text.ActualWidth:N0}/{naturalTextWidth:N0}, column {firstWidth:N0} -> {nameCol.ActualWidth:N0}.");

            var scroll = EnumerateVisuals(fileList).OfType<ScrollViewer>().First();
            if (scroll.ComputedHorizontalScrollBarVisibility != Visibility.Visible || scroll.ScrollableWidth <= 0)
                throw new InvalidOperationException("Wide file columns must have a horizontal scrollbar.");
            var nameHeader = (GridViewColumnHeader)mainWindow.FindName("NameColumnHeader");
            if (nameHeader.Template.FindName("PART_HeaderGripper", nameHeader) is UIElement { IsHitTestVisible: true })
                throw new InvalidOperationException("Dragging the header must not override automatic sizing.");

            await (Task)openArch.Invoke(mainWindow, new object[] { aesRpf });
            await WaitForIdleAsync(mainWindow.Dispatcher);
            if (!double.IsFinite(nameCol.Width) || nameCol.ActualWidth >= firstWidth * .5)
                throw new InvalidOperationException("Column widths did not reset when navigating back to a short listing.");
            Console.WriteLine("PASS FileList fits unrealized rows before display, keeps widths while scrolling and recalculates on navigation");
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

        var toolHubType = wpfAsm.GetType("CodeWalker.RpfExplorer.WpfPrototype.ToolHubWindow", true);
        var toolHub = (Window)Activator.CreateInstance(toolHubType);
        try
        {
            var tabs = (TabControl)toolHub.FindName("ToolsTabs");
            var headers = tabs.Items.OfType<TabItem>().Select(tab => tab.Header as string);
            if (!headers.SequenceEqual(new[] { "Погода", "Извлечение", "Convert Assets" }) ||
                wpfAsm.GetType("CodeWalker.Tools.ArmorCatalog") != null)
                throw new InvalidOperationException("The tool hub has unexpected tabs or still includes the removed armor catalog.");
            Console.WriteLine("PASS tool hub keeps Weather, Extraction and Convert Assets after armor removal");
        }
        finally { toolHub.Close(); }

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
        var largeViewer = (Window)Activator.CreateInstance(structuredType,
            new object[] { sampleYtyp, "large XML fixture", null, null, null });
        var largeXml = Path.Combine(workDir, "complete-xml.xml");
        var expectedXml = "<fixture>\n<!--\n" + string.Concat(Enumerable.Repeat(new string('x', 500) + "\n", 10500)) +
            "-->\n<tail>конец XML</tail>\n</fixture>";
        File.WriteAllText(largeXml, expectedXml);
        try
        {
            structuredType.GetField("xmlPath", AllInstance).SetValue(largeViewer, largeXml);
            await (Task)structuredType.GetMethod("EnsureXmlLoadedAsync", AllInstance).Invoke(largeViewer, new object[] { false });
            var fullEditor = (TextBox)largeViewer.FindName("XmlEditor");
            if (!string.Equals(fullEditor.Text, expectedXml, StringComparison.Ordinal))
                throw new InvalidOperationException("Large XML was trimmed or changed on opening.");
            Console.WriteLine("PASS the structured editor loads complete 5 MB XML");
        }
        finally { largeViewer.Close(); }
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
            if ($PerfRuns -eq 0) {
                & $harnessExe $portableDir $workDir $RealOpenRpf $ngArchive $GtaFolder 0 $ArchiveFixBenchDir
                if ($LASTEXITCODE -ne 0) { throw "WpfStage5Harness failed with exit code $LASTEXITCODE" }
            }
            else {
                $info = [Diagnostics.ProcessStartInfo]::new($harnessExe)
                $info.UseShellExecute = $false
                $info.WorkingDirectory = $workDir
                foreach ($argument in $portableDir, $workDir, $RealOpenRpf, $ngArchive, $GtaFolder, [string]$PerfRuns, '', $(if ($ColdResources) { 'cold' } else { '' })) {
                    $info.ArgumentList.Add($argument)
                }
                $child = [Diagnostics.Process]::Start($info)
                $phaseFile = Join-Path $workDir "perf-phase.txt"
                $gpuSamples = [Collections.Generic.List[object]]::new()
                try {
                    while (!$child.WaitForExit(1000)) {
                        $phase = Get-Content -LiteralPath $phaseFile -ErrorAction SilentlyContinue
                        if ($phase -notin "idle", "open", "ped") { continue }
                        $filter = "Name LIKE 'pid_$($child.Id)_%'"
                        $engines = @(Get-CimInstance -ClassName Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine -Filter $filter -ErrorAction SilentlyContinue)
                        $memory = @(Get-CimInstance -ClassName Win32_PerfFormattedData_GPUPerformanceCounters_GPUProcessMemory -Filter $filter -ErrorAction SilentlyContinue)
                        if (!$engines.Count -and !$memory.Count) { continue }
                        $gpuSamples.Add([pscustomobject]@{
                            Phase = $phase
                            Busy = ($engines | Measure-Object -Property UtilizationPercentage -Maximum).Maximum
                            DedicatedMiB = ($memory | Measure-Object -Property DedicatedUsage -Sum).Sum / 1MB
                            SharedMiB = ($memory | Measure-Object -Property SharedUsage -Sum).Sum / 1MB
                        })
                    }
                    if ($child.ExitCode -ne 0) { throw "Performance harness failed with exit code $($child.ExitCode)" }
                    foreach ($group in $gpuSamples | Group-Object -Property Phase) {
                        $avg = ($group.Group | Measure-Object -Property Busy -Average).Average
                        $dedicated = ($group.Group | Measure-Object -Property DedicatedMiB -Maximum).Maximum
                        $shared = ($group.Group | Measure-Object -Property SharedMiB -Maximum).Maximum
                        "PERF GPU {0} samples={1} meanBusiestEnginePct={2:F1} peakDedicatedMiB={3:F1} peakSharedMiB={4:F1}" -f $group.Name,$group.Count,$avg,$dedicated,$shared
                    }
                }
                finally { $child.Dispose() }
            }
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
