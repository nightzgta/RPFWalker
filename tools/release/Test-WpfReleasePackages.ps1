param(
    [Parameter(Mandatory)][string]$ReleaseDirectory,
    [Parameter(Mandatory)][string]$GtaFolder,
    [string[]]$AssociationFixtures = @(),
    [string]$PreviousSetup
)

$ErrorActionPreference = 'Stop'
if ($PreviousSetup) { $PreviousSetup = (Resolve-Path -LiteralPath $PreviousSetup).Path }
$directory = (Resolve-Path -LiteralPath $ReleaseDirectory).Path
$setup = @(Get-ChildItem -LiteralPath $directory -Filter '*-Setup.exe' -File)
$portableArchives = @(Get-ChildItem -LiteralPath $directory -File | Where-Object Name -Match '-Portable\.(zip|7z)$')
if ($setup.Count -ne 1 -or $portableArchives.Count -eq 0 -or
    @($portableArchives | Group-Object Extension | Where-Object Count -GT 1).Count) {
    throw 'Expected one Setup EXE and at most one Portable archive per format.'
}
$portable = $portableArchives | Sort-Object { $_.Extension -ne '.zip' } | Select-Object -First 1
$checksums = Get-Content -LiteralPath (Join-Path $directory 'SHA256SUMS.txt')
foreach ($file in @($setup[0]) + $portableArchives) {
    $expected = ((Get-FileHash -LiteralPath $file.FullName).Hash.ToLowerInvariant() + '  ' + $file.Name)
    if ($expected -notin $checksums) { throw "SHA-256 mismatch: $($file.Name)" }
}

$key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\RpfExplorer'
$shortcutDir = Join-Path ([Environment]::GetFolderPath('Programs')) 'RPF Walker'
$desktopShortcut = Join-Path ([Environment]::GetFolderPath('DesktopDirectory')) 'RPF Walker.lnk'
$progId = 'RpfExplorer.GameFile'
$progIdKey = "HKCU:\Software\Classes\$progId"
$capabilities = 'HKCU:\Software\RpfExplorer\Capabilities\FileAssociations'
$checkedExtensions = '.rpf', '.ydd', '.ytd', '.ypt'
if ((Test-Path -LiteralPath $key) -or (Test-Path -LiteralPath $shortcutDir) -or
    (Test-Path -LiteralPath $desktopShortcut) -or
    (Test-Path -LiteralPath $progIdKey) -or (Test-Path -LiteralPath $capabilities)) {
    throw 'This installation test requires a Windows user account without an existing RPF Walker installation.'
}
$previousDefaults = @{}
$previousUserChoices = @{}
foreach ($extension in $checkedExtensions) {
    $previousDefaults[$extension] = (Get-Item -LiteralPath "Registry::HKEY_CLASSES_ROOT\$extension" -ErrorAction SilentlyContinue)?.GetValue('')
    $previousUserChoices[$extension] = (Get-Item -LiteralPath "HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\$extension\UserChoice" -ErrorAction SilentlyContinue)?.GetValue('ProgId')
}

$root = [IO.Directory]::CreateTempSubdirectory('rpf-wpf-package-test-').FullName
$installDir = Join-Path $root 'installed copy'
$portableDir = Join-Path $root 'portable archive'
$portableExeDir = Join-Path $root 'portable from Setup'
$setupCopy = Join-Path $root $setup[0].Name

function Invoke-Uninstaller([string]$AppDirectory = $installDir) {
    $uninstaller = Join-Path $AppDirectory 'uninst.exe'
    if (!(Test-Path -LiteralPath $uninstaller -PathType Leaf)) {
        $uninstaller = Join-Path $AppDirectory 'Uninstall.exe'
    }
    $process = Start-Process -FilePath $uninstaller -ArgumentList '/S' -Wait -PassThru -WindowStyle Hidden
    if ($process.ExitCode -ne 0) { throw "Uninstall failed ($($process.ExitCode))." }
}

function Test-RegisteredFileLaunch([string]$ExePath, [string]$Fixture) {
    $path = (Resolve-Path -LiteralPath $Fixture).Path
    $start = [Diagnostics.ProcessStartInfo]::new($ExePath)
    $start.WorkingDirectory = $root
    $start.ArgumentList.Add($path)
    $start.Environment['RPF_EXPLORER_SETTINGS_DIR'] = $root
    $start.Environment['PATH'] = "$env:SystemRoot\System32;$env:SystemRoot"
    $start.Environment['DOTNET_ROOT'] = (Join-Path $root 'no-dotnet')
    $start.Environment['DOTNET_ROOT_X64'] = (Join-Path $root 'no-dotnet')
    $start.Environment['DOTNET_MULTILEVEL_LOOKUP'] = '0'
    $app = [Diagnostics.Process]::Start($start)
    try {
        $name = [IO.Path]::GetFileName($path)
        $viewerTitle = if ([IO.Path]::GetExtension($path) -eq '.ytd') { 'Texture Viewer' } else { $name }
        $until = [DateTime]::UtcNow.AddSeconds(15)
        do {
            $app.Refresh()
            if ($app.HasExited) { throw "The registered application exited while opening $name ($($app.ExitCode))." }
            if ([RpfReleaseWindows]::HasWindow($app.Id, $viewerTitle)) {
                Write-Host "PASS registered executable opens $name without dotnet on PATH."
                return
            }
            Start-Sleep -Milliseconds 100
        } while ([DateTime]::UtcNow -lt $until)
        throw "The registered application did not show a viewer for $name."
    } finally {
        if (!$app.HasExited) {
            [void]$app.CloseMainWindow()
            if (!$app.WaitForExit(3000)) { $app.Kill(); $app.WaitForExit() }
        }
        $app.Dispose()
    }
}

try {
    if ($AssociationFixtures.Count -gt 0) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;

public static class RpfReleaseWindows
{
    private delegate bool WindowVisitor(IntPtr hwnd, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowVisitor visitor, IntPtr data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder title, int capacity);

    public static bool HasWindow(int processId, string name)
    {
        bool found = false;
        var title = new StringBuilder(512);
        EnumWindows((window, unused) =>
        {
            GetWindowThreadProcessId(window, out uint pid);
            if (pid != processId || !IsWindowVisible(window)) return true;
            title.Clear();
            GetWindowText(window, title, title.Capacity);
            found = title.ToString().Contains(name, StringComparison.OrdinalIgnoreCase);
            return !found;
        }, IntPtr.Zero);
        return found;
    }
}
'@
    }
    if ($portable.Extension -eq '.7z') {
        [IO.Directory]::CreateDirectory($portableDir) | Out-Null
        & tar.exe -xf $portable.FullName -C $portableDir
        if ($LASTEXITCODE -ne 0) { throw "Portable 7z extraction failed ($LASTEXITCODE)." }
    } else {
        [IO.Compression.ZipFile]::ExtractToDirectory($portable.FullName, $portableDir)
    }
    [IO.File]::Copy($setup[0].FullName, $setupCopy)
    $process = Start-Process -FilePath $setupCopy -ArgumentList @('/S', '/PORTABLE', "/D=$portableExeDir") -Wait -PassThru -WindowStyle Hidden
    if ($process.ExitCode -ne 0 -or !(Test-Path -LiteralPath (Join-Path $portableExeDir 'RPF Walker.exe')) -or
        !(Test-Path -LiteralPath (Join-Path $portableExeDir 'uninst.exe')) -or (Test-Path -LiteralPath $key) -or
        (Test-Path -LiteralPath $shortcutDir) -or (Test-Path -LiteralPath $desktopShortcut) -or
        (Test-Path -LiteralPath $progIdKey)) {
        throw 'Portable mode failed to extract with an uninstaller and without registration.'
    }

    $repository = [IO.Directory]::CreateDirectory((Join-Path $root 'repository')).FullName
    $marker = Join-Path $repository '.git'
    [IO.Directory]::CreateDirectory($marker) | Out-Null
    foreach ($arguments in @(@('/S', "/D=$repository"), @('/S', '/PORTABLE', "/D=$repository"))) {
        $process = Start-Process -FilePath $setupCopy -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
        if ($process.ExitCode -eq 0 -or @(Get-ChildItem -LiteralPath $repository -Force).Count -ne 1) {
            throw 'Setup did not refuse to write into a project folder.'
        }
    }
    Write-Host 'PASS both Setup modes refuse a Git project folder.'

    $misplacedUninstaller = Join-Path $repository 'uninst.exe'
    $projectFile = Join-Path $repository 'RPF Walker.exe'
    [IO.File]::Copy((Join-Path $portableDir 'uninst.exe'), $misplacedUninstaller)
    [IO.File]::WriteAllText($projectFile, 'Project file with the same name as a packaged file.')
    Start-Process -FilePath $misplacedUninstaller -ArgumentList '/S' -Wait -WindowStyle Hidden
    if (!(Test-Path -LiteralPath $projectFile -PathType Leaf) -or !(Test-Path -LiteralPath $marker -PathType Container)) {
        throw 'A misplaced uninstaller removed files from a project folder.'
    }
    Write-Host 'PASS a misplaced uninstaller leaves a Git project intact.'

    $initialSetup = $setupCopy
    if ($PreviousSetup) {
        $initialSetup = Join-Path $root 'previous-setup.exe'
        [IO.File]::Copy($PreviousSetup, $initialSetup)
    }
    $process = Start-Process -FilePath $initialSetup -ArgumentList @('/S', "/D=$installDir") -Wait -PassThru -WindowStyle Hidden
    if ($process.ExitCode -ne 0) { throw "Setup failed ($($process.ExitCode))." }

    $userFile = Join-Path $installDir 'user-file.txt'
    [IO.File]::WriteAllText($userFile, 'Must survive upgrade and uninstall.')
    if ($PreviousSetup) {
        # A stale application file must be replaced even when testing two builds with the same version.
        $previousCli = Join-Path $installDir 'System\rpfcli.dll'
        if (!(Test-Path -LiteralPath $previousCli -PathType Leaf)) {
            $previousCli = Join-Path $installDir 'rpfcli.dll'
        }
        [IO.File]::WriteAllText($previousCli, 'Stale application file')
        $process = Start-Process -FilePath $setupCopy -ArgumentList '/S' -Wait -PassThru -WindowStyle Hidden
        $newVersion = $setup[0].VersionInfo.ProductVersion
        if ($process.ExitCode -ne 0 -or
            (Get-ItemPropertyValue -LiteralPath $key -Name DisplayVersion) -ne $newVersion -or
            [IO.File]::ReadAllText($userFile) -ne 'Must survive upgrade and uninstall.') {
            throw 'The upgrade did not retain the user file or register the new version.'
        }
        Write-Host "PASS Setup upgrades in the registered folder and preserves user files."
    }
    $shell = New-Object -ComObject WScript.Shell
    $expectedTarget = Join-Path $installDir 'RPF Walker.exe'
    foreach ($shortcut in @($desktopShortcut, (Join-Path $shortcutDir 'RPF Walker.lnk'))) {
        if (!(Test-Path -LiteralPath $shortcut -PathType Leaf) -or
            $shell.CreateShortcut($shortcut).TargetPath -ne $expectedTarget) {
            throw "Setup did not create an Explorer shortcut at $shortcut."
        }
    }
    if ((Get-ItemPropertyValue -LiteralPath $key -Name InstallLocation) -ne $installDir) {
        throw 'Setup did not register the test installation.'
    }
    Write-Host 'PASS Setup creates Desktop and Start menu shortcuts automatically.'
    $registeredCommand = (Get-Item -LiteralPath "$progIdKey\shell\open\command").GetValue('')
    if ($registeredCommand -ne ('"' + (Join-Path $installDir 'RPF Walker.exe') + '" "%1"')) {
        throw 'The file association command does not quote the executable and document paths.'
    }
    foreach ($extension in $checkedExtensions) {
        $openWith = Get-Item -LiteralPath "HKCU:\Software\Classes\$extension\OpenWithProgids"
        if ($progId -notin $openWith.GetValueNames() -or
            (Get-ItemPropertyValue -LiteralPath $capabilities -Name $extension) -ne $progId) {
            throw "Setup did not register $extension with RPF Walker."
        }
        $defaultNow = (Get-Item -LiteralPath "Registry::HKEY_CLASSES_ROOT\$extension").GetValue('')
        $choiceNow = (Get-Item -LiteralPath "HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\$extension\UserChoice" -ErrorAction SilentlyContinue)?.GetValue('ProgId')
        $expectedDefault = if ($previousDefaults[$extension] -or $previousUserChoices[$extension]) { $previousDefaults[$extension] } else { $progId }
        if ($defaultNow -ne $expectedDefault -or $choiceNow -ne $previousUserChoices[$extension]) {
            throw "Setup did not set a fallback or preserve an existing association for $extension."
        }
    }
    Write-Host "PASS Setup file registration for $($checkedExtensions -join ', ')."
    foreach ($fixture in $AssociationFixtures) {
        Test-RegisteredFileLaunch (Join-Path $installDir 'RPF Walker.exe') $fixture
    }
    if ($AssociationFixtures.Count -gt 0) {
        Test-RegisteredFileLaunch (Join-Path $portableExeDir 'RPF Walker.exe') $AssociationFixtures[0]
    }

    $files = @(Get-ChildItem -LiteralPath $portableDir -File -Recurse)
    $rootFiles = @(Get-ChildItem -LiteralPath $portableDir -File | Select-Object -ExpandProperty Name | Sort-Object)
    if (($rootFiles -join '|') -ne 'RPF Walker.exe|uninst.exe') {
        throw "Unexpected Portable root files: $($rootFiles -join ', ')"
    }
    foreach ($dir in 'Assets', 'Keys', 'System') {
        if (!(Test-Path -LiteralPath (Join-Path $portableDir $dir) -PathType Container)) {
            throw "Missing Portable directory: $dir"
        }
    }
    $optionalFolders = 'freemode-ped', 'PedAnims', 'WeaponAnims', 'WeaponAttachments'
    foreach ($appDir in $installDir, $portableDir, $portableExeDir) {
        foreach ($asset in $optionalFolders) {
            if (Test-Path -LiteralPath (Join-Path $appDir "Assets\$asset")) {
                throw "Optional asset $asset was included without opting in: $appDir"
            }
        }
    }
    Write-Host 'PASS Portable root contains only Explorer and its uninstaller, without optional assets.'
    foreach ($file in $files) {
        $relative = [IO.Path]::GetRelativePath($portableDir, $file.FullName)
        $expectedHash = (Get-FileHash -LiteralPath $file.FullName).Hash
        foreach ($appDir in $installDir, $portableExeDir) {
            $counterpart = Join-Path $appDir $relative
            if (!(Test-Path -LiteralPath $counterpart -PathType Leaf) -or
                (Get-FileHash -LiteralPath $counterpart).Hash -ne $expectedHash) {
                throw "Setup and Portable payload differ: $relative"
            }
        }
    }
    if (@(Get-ChildItem -LiteralPath $installDir -File -Recurse).Count -ne $files.Count + 1) {
        throw 'Setup installed unexpected files.'
    }
    if ($files | Where-Object { $_.Extension -in '.cs','.xaml','.pdb','.map','.rs','.py','.log' -or
        $_.Name -in 'Mapping.txt','SixLabors.ImageSharp.dll','ArchiveFix.exe','ONYX RPF UTILITY.exe','CodeWalker.exe','createdump.exe','majestic-backpacks.json' }) {
        throw 'A source file, obfuscation map, debug file or retired dependency is present.'
    }
    foreach ($appDir in $portableDir, $portableExeDir, $installDir) {
        $exe = Join-Path $appDir 'System\rpfcli.exe'
        $fixture = Join-Path $root ((Split-Path -Leaf $appDir) + '.rpf')
        & $exe create-rpf $fixture --json | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Cannot create a test archive with $exe." }
        $info = & $exe info $fixture --json | ConvertFrom-Json
        if ($LASTEXITCODE -ne 0 -or $info.encryption -ne 'OPEN') { throw "Cannot reopen the test archive with $exe." }
        & (Join-Path $PSScriptRoot 'Test-WpfEncryptedArchive.ps1') -RuntimeDirectory (Split-Path -Parent $exe) -GtaFolder $GtaFolder
    }
    Write-Host "PASS installed, extracted and archived builds have $($files.Count) identical runtime files and can create and reopen RPF."

    foreach ($appDir in $portableDir, $portableExeDir) {
        $portableUserFile = Join-Path $appDir 'user-file.txt'
        [IO.File]::WriteAllText($portableUserFile, 'Must survive portable uninstall.')
        Invoke-Uninstaller $appDir
        $remaining = @(Get-ChildItem -LiteralPath $appDir -Recurse -File)
        if ($remaining.Count -ne 1 -or $remaining[0].FullName -ne $portableUserFile -or
            (Get-ItemPropertyValue -LiteralPath $key -Name InstallLocation) -ne $installDir -or
            !(Test-Path -LiteralPath $desktopShortcut -PathType Leaf) -or
            !(Test-Path -LiteralPath (Join-Path $shortcutDir 'RPF Walker.lnk') -PathType Leaf) -or
            !(Test-Path -LiteralPath $progIdKey)) {
            throw 'Portable uninstall left package files or affected the separate installation.'
        }
    }
    Write-Host 'PASS both Portable uninstallers remove only their own package files.'

    $process = Start-Process -FilePath $setupCopy -ArgumentList @('/S', '/PREVIEWASSETS') -Wait -PassThru -WindowStyle Hidden
    foreach ($asset in $optionalFolders) {
        if ($process.ExitCode -ne 0 -or !(Test-Path -LiteralPath (Join-Path $installDir "Assets\$asset") -PathType Container)) {
            throw "Setup did not install the optional preview assets: $asset"
        }
    }
    Write-Host 'PASS Setup installs preview assets only when explicitly selected.'

    Invoke-Uninstaller
    if ((Test-Path -LiteralPath $key) -or (Test-Path -LiteralPath $shortcutDir) -or
        (Test-Path -LiteralPath $desktopShortcut) -or
        (Test-Path -LiteralPath $progIdKey) -or (Test-Path -LiteralPath $capabilities) -or
        (Test-Path -LiteralPath (Join-Path $installDir 'RPF Walker.exe')) -or
        !(Test-Path -LiteralPath $userFile -PathType Leaf)) {
        throw 'Uninstall did not remove the application cleanly or preserve the user file.'
    }
    foreach ($asset in $optionalFolders) {
        if (Test-Path -LiteralPath (Join-Path $installDir "Assets\$asset")) {
            throw "Uninstall left optional preview assets: $asset"
        }
    }
    Write-Host 'PASS Uninstall removes the application and optional assets and preserves unowned files.'
} finally {
    if ((Test-Path -LiteralPath $key) -and
        (Get-ItemPropertyValue -LiteralPath $key -Name InstallLocation) -eq $installDir -and
        ((Test-Path -LiteralPath (Join-Path $installDir 'uninst.exe')) -or
         (Test-Path -LiteralPath (Join-Path $installDir 'Uninstall.exe')))) {
        Invoke-Uninstaller
    }
    $tempPath = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    $resolvedRoot = (Resolve-Path -LiteralPath $root).Path
    if ($resolvedRoot.StartsWith($tempPath, [StringComparison]::OrdinalIgnoreCase) -and
        [IO.Path]::GetFileName($resolvedRoot).StartsWith('rpf-wpf-package-test-')) {
        Remove-Item -LiteralPath $resolvedRoot -Recurse -Force
    }
}
