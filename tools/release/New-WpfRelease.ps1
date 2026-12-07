param(
    [Parameter(Mandatory)][string]$MakeNsis,
    [Parameter(Mandatory)][string]$Obfuscar,
    [Parameter(Mandatory)][string]$GtaFolder,
    [string]$SevenZip,
    [string]$OutputDirectory,
    [switch]$IncludeZip,
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$projectPath = Join-Path $repo 'CODEWALKER-main\CodeWalker.RPFExplorer.WpfPrototype\CodeWalker.RPFExplorer.WpfPrototype.csproj'
$version = ([xml][IO.File]::ReadAllText($projectPath)).Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid release version: $version" }
$MakeNsis = (Resolve-Path -LiteralPath $MakeNsis).Path
$Obfuscar = (Resolve-Path -LiteralPath $Obfuscar).Path
if ($SevenZip) { $SevenZip = (Resolve-Path -LiteralPath $SevenZip).Path }
if (!$OutputDirectory) { $OutputDirectory = Join-Path $repo "portable\$version" }
$output = [IO.Directory]::CreateDirectory($OutputDirectory).FullName
$baseName = "RPF-Walker-$version-win-x64"

$build = Join-Path $repo 'BUILD-WPF'
if (!$SkipBuild) {
    if ((Test-Path -LiteralPath $build) -and (Resolve-Path -LiteralPath $build).Path -ne $build) {
        throw "Unexpected build directory: $build"
    }
    if (Get-Process -Name 'RPF Walker' -ErrorAction SilentlyContinue | Where-Object Path -EQ (Join-Path $build 'RPF Walker.exe')) {
        throw "Close the BUILD-WPF copy before rebuilding."
    }
    Push-Location $repo
    try {
        & cmd.exe /d /c build_wpf.bat
        if ($LASTEXITCODE -ne 0) { throw "Portable publish failed ($LASTEXITCODE)." }
    } finally { Pop-Location }
}

$stage = [IO.Directory]::CreateTempSubdirectory('rpf-wpf-release-').FullName
$payload = [IO.Directory]::CreateDirectory((Join-Path $stage 'payload')).FullName
$previewAssets = [IO.Directory]::CreateDirectory((Join-Path $stage 'preview-assets')).FullName
$system = [IO.Directory]::CreateDirectory((Join-Path $payload 'System')).FullName
$protected = [IO.Directory]::CreateDirectory((Join-Path $stage 'protected')).FullName
$oldLayoutFiles = [Collections.Generic.List[string]]::new()
$oldLayoutFiles.AddRange([string[]]@('createdump.exe', 'Uninstall.exe',
    'backpack-data\dlc-template.rpf', 'backpack-data\majestic-backpacks.json',
    'RPF Explorer.exe', 'RPF Explorer.dll', 'RPF Explorer.deps.json', 'RPF Explorer.runtimeconfig.json',
    'System\RPF Explorer.dll', 'System\RPF Explorer.deps.json', 'System\RPF Explorer.runtimeconfig.json'))
$fileTypesToOmit = @('.cs', '.fs', '.vb', '.rs', '.cpp', '.c', '.h', '.hpp', '.py', '.xaml', '.pdb', '.map',
    '.log', '.tmp', '.bak', '.sln', '.csproj', '.fsproj', '.iss', '.nsi', '.nsh', '.user', '.suo')
foreach ($file in Get-ChildItem -LiteralPath $build -Recurse -File) {
    $relative = [IO.Path]::GetRelativePath($build, $file.FullName)
    if ($relative -match '^(archive-fix-cli|onyx-rpf-utility|Legacy-WinForms|backpack-data|backpack-templates)\\' -or
        $relative -in @('RPF Walker.exe', 'createdump.exe', 'Uninstall.exe', 'uninst.exe')) { continue }
    if ($file.Extension -in $fileTypesToOmit -or $file.Name -match '^(SharpDX.*|HtmlAgilityPack)\.xml$') { continue }
    if ($relative -match '^(?!ru\\|en\\)[a-z]{2}(?:-[a-z]{2,8})?\\[^\\]+\.resources\.dll$') { continue }
    $targetRelative = switch -Regex ($relative) {
        '^Assets\\freemode-ped\\' { $oldLayoutFiles.Add($relative.Substring('Assets\'.Length)); $relative; break }
        '^Assets\\(PedAnims|WeaponAnims|WeaponAttachments|SharedVehicleTextures)\\' {
            $oldLayoutFiles.Add('PortableAssets\' + $relative.Substring('Assets\'.Length))
            $relative
            break
        }
        '^(Assets|Keys)\\' { $relative; break }
        '^ThirdPartyNotices\\' { $oldLayoutFiles.Add($relative); "Assets\$relative"; break }
        default { $oldLayoutFiles.Add($relative); "System\$relative" }
    }
    $target = if ($relative -match '^Assets\\(freemode-ped|PedAnims|WeaponAnims|WeaponAttachments)\\') {
        Join-Path $previewAssets $targetRelative
    } else {
        Join-Path $payload $targetRelative
    }
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
    [IO.File]::Copy($file.FullName, $target)
}

# The 1.0.3 installer bundled this DLL before the WPF interop code moved into Walker.
$retiredWpfInterop = 'System\Vortice.Wpf.dll'
if (!(Test-Path -LiteralPath (Join-Path $payload $retiredWpfInterop) -PathType Leaf)) {
    $oldLayoutFiles.Add($retiredWpfInterop)
}

foreach ($name in @('System\RPF Walker.dll', 'System\rpfcli.exe', 'System\rpfcli.dll',
    'System\CodeWalker.ModelConverter.exe', 'System\CodeWalker.ModelConverter.dll', 'System\rpf_native.dll', 'System\coreclr.dll',
    'Keys\gtav_ng_encrypt_luts.dat', 'Assets\ThirdPartyNotices\Magick.NET.txt')) {
    if (!(Test-Path -LiteralPath (Join-Path $payload $name) -PathType Leaf)) { throw "Missing $name in publish output." }
}
if (Get-ChildItem -LiteralPath $payload -Filter 'SixLabors.ImageSharp.dll' -Recurse -File) {
    throw 'The retired ImageSharp dependency was found in the release payload.'
}

$configPath = Join-Path $stage 'obfuscar.xml'
$config = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Obfuscar.xml'))
$config = $config.Replace('__INPUT__', [Security.SecurityElement]::Escape($system)).
    Replace('__OUTPUT__', [Security.SecurityElement]::Escape($protected))
[IO.File]::WriteAllText($configPath, $config)
& $Obfuscar $configPath
if ($LASTEXITCODE -ne 0) { throw "Obfuscation failed ($LASTEXITCODE)." }
foreach ($name in @('RPF Walker.dll', 'rpfcli.dll', 'CodeWalker.ModelConverter.dll')) {
    $before = Join-Path $system $name
    $after = Join-Path $protected $name
    if (!(Test-Path -LiteralPath $after -PathType Leaf) -or
        (Get-FileHash -LiteralPath $before).Hash -eq (Get-FileHash -LiteralPath $after).Hash) {
        throw "Obfuscation did not rewrite $name."
    }
    [IO.File]::Copy($after, $before, $true)
}

& (Join-Path $PSScriptRoot 'Test-WpfEncryptedArchive.ps1') -RuntimeDirectory $system -GtaFolder $GtaFolder

$hostArgs = @('msbuild', $projectPath, '-nologo', '-p:RuntimeIdentifier=win-x64', '-p:SelfContained=true',
    '-t:_GetAppHostPaths', '-getProperty:AppHostSourcePath,MSBuildSDKsPath')
$hostJson = & dotnet @hostArgs
if ($LASTEXITCODE -ne 0) { throw "Could not resolve the .NET app host ($LASTEXITCODE)." }
$hostProperties = ($hostJson -join [Environment]::NewLine | ConvertFrom-Json).Properties
$hostModel = Join-Path (Split-Path -Parent $hostProperties.MSBuildSDKsPath) 'Microsoft.NET.HostModel.dll'
[Reflection.Assembly]::LoadFrom($hostModel) | Out-Null
[Microsoft.NET.HostModel.AppHost.HostWriter]::CreateAppHost(
    $hostProperties.AppHostSourcePath, (Join-Path $payload 'RPF Walker.exe'), 'System\RPF Walker.dll',
    $true, (Join-Path $system 'RPF Walker.dll'), $false, $false, $null)

function Get-DirectoryRemovalCommands([string[]]$paths) {
    $directories = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($path in $paths) {
        for ($parent = [IO.Path]::GetDirectoryName($path); $parent; $parent = [IO.Path]::GetDirectoryName($parent)) {
            [void]$directories.Add($parent)
        }
    }
    $directories | Sort-Object Length -Descending | ForEach-Object {
        '    RMDir "$INSTDIR\' + $_.Replace('$', '$$') + '"'
    }
}

$legacyLayoutFile = Join-Path $stage 'old-layout-files.nsh'
$oldPaths = @($oldLayoutFiles | Sort-Object -Unique)
$oldDelete = $oldPaths | ForEach-Object { '    Delete "$INSTDIR\' + $_.Replace('$', '$$') + '"' }
[IO.File]::WriteAllLines($legacyLayoutFile, [string[]]($oldDelete + @(Get-DirectoryRemovalCommands $oldPaths)), [Text.UTF8Encoding]::new($true))

$previewFiles = @(Get-ChildItem -LiteralPath $previewAssets -File -Recurse | ForEach-Object {
    [IO.Path]::GetRelativePath($previewAssets, $_.FullName)
})
if ($previewFiles.Count -eq 0) { throw 'Optional preview assets were not staged.' }
$previewManifest = Join-Path $stage 'uninstall-preview-assets.nsh'
$previewDelete = foreach ($path in $previewFiles) {
    $entry = '$INSTDIR\' + $path.Replace('$', '$$')
    '    ${If} ${FileExists} "' + $entry + '"'
    '        Delete "' + $entry + '"'
    '    ${EndIf}'
}
[IO.File]::WriteAllLines($previewManifest,
    [string[]]($previewDelete + '    !insertmacro VerifyRemoval' + @(Get-DirectoryRemovalCommands $previewFiles)),
    [Text.UTF8Encoding]::new($true))

$uninstallFile = Join-Path $stage 'uninstall-files.nsh'
$deleteFiles = Get-ChildItem -LiteralPath $payload -File -Recurse | ForEach-Object {
    $relative = [IO.Path]::GetRelativePath($payload, $_.FullName).Replace('$', '$$')
    '    Delete "$INSTDIR\' + $relative + '"'
}
$removeDirectories = Get-ChildItem -LiteralPath $payload -Directory -Recurse |
    Sort-Object { $_.FullName.Length } -Descending | ForEach-Object {
        $relative = [IO.Path]::GetRelativePath($payload, $_.FullName).Replace('$', '$$')
        '    RMDir "$INSTDIR\' + $relative + '"'
    }
[IO.File]::WriteAllLines($uninstallFile, [string[]]($deleteFiles + '    !insertmacro VerifyRemoval' + $removeDirectories), [Text.UTF8Encoding]::new($true))

$setupFile = Join-Path $stage "$baseName-Setup.exe"
$icon = Join-Path (Split-Path -Parent $projectPath) 'Assets\AppIcon.ico'
$nsisArgs = @('/V2', "/DVERSION=$version", "/DAPP_ICON=$icon", "/DPAYLOAD_DIR=$payload",
    "/DSETUP_FILE=$setupFile", "/DUNINSTALL_FILES=$uninstallFile", "/DOLD_LAYOUT_FILES=$legacyLayoutFile",
    "/DPREVIEW_ASSETS=$previewAssets", "/DUNINSTALL_PREVIEW_ASSETS=$previewManifest",
    (Join-Path $PSScriptRoot 'RpfExplorer.nsi'))
& $MakeNsis @nsisArgs
if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $setupFile)) { throw "Setup build failed ($LASTEXITCODE)." }

$portableStage = Join-Path $stage 'portable-from-setup'
$process = Start-Process -FilePath $setupFile -ArgumentList @('/S', '/PORTABLE', "/D=$portableStage") -Wait -PassThru -WindowStyle Hidden
$uninstaller = Join-Path $portableStage 'uninst.exe'
if ($process.ExitCode -ne 0 -or !(Test-Path -LiteralPath $uninstaller -PathType Leaf)) {
    throw "Portable uninstaller could not be generated ($($process.ExitCode))."
}
[IO.File]::Copy($uninstaller, (Join-Path $payload 'uninst.exe'))

$formats = if ($SevenZip) {
    '7z'
    if ($IncludeZip) { 'zip' }
} else {
    'zip'
}
$files = @(Get-ChildItem -LiteralPath $payload -File -Recurse)
$portableFiles = foreach ($format in $formats) {
    $portableFile = Join-Path $stage "$baseName-Portable.$format"
    $expanded = Join-Path $stage "portable-check-$format"
    if ($format -eq '7z') {
        Push-Location $payload
        try {
            & $SevenZip a -t7z -m0=LZMA2 -mx=7 -md=32m -mqs=on -mmt=2 -bb0 -bso0 -bsp0 $portableFile '*'
            if ($LASTEXITCODE -ne 0) { throw "Portable 7z compression failed ($LASTEXITCODE)." }
        } finally { Pop-Location }
        & $SevenZip x -y -bb0 -bso0 -bsp0 "-o$expanded" $portableFile
        if ($LASTEXITCODE -ne 0) { throw "Portable 7z extraction failed ($LASTEXITCODE)." }
    } else {
        [IO.Compression.ZipFile]::CreateFromDirectory($payload, $portableFile, [IO.Compression.CompressionLevel]::Optimal, $false)
        [IO.Compression.ZipFile]::ExtractToDirectory($portableFile, $expanded)
    }
    if (@(Get-ChildItem -LiteralPath $expanded -File -Recurse).Count -ne $files.Count) { throw "Portable $format file count differs from its payload." }
    foreach ($file in $files) {
        $relative = [IO.Path]::GetRelativePath($payload, $file.FullName)
        $restored = Join-Path $expanded $relative
        if (!(Test-Path -LiteralPath $restored -PathType Leaf) -or
            (Get-FileHash -LiteralPath $restored).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) {
            throw "Portable $format integrity mismatch: $relative"
        }
    }
    Write-Host "Extracted portable for verification: $expanded"
    $portableFile
}

$filesToPublish = @($setupFile) + @($portableFiles)
$checksums = foreach ($file in $filesToPublish) {
    $name = [IO.Path]::GetFileName($file)
    $hash = (Get-FileHash -LiteralPath $file).Hash.ToLowerInvariant()
    "$hash  $name"
    [IO.File]::Move($file, (Join-Path $output $name), $true)
}
[IO.File]::WriteAllLines((Join-Path $output 'SHA256SUMS.txt'), [string[]]$checksums, [Text.Encoding]::ASCII)
$notes = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'RELEASE-NOTES.md')).Replace('{{VERSION}}', $version)
[IO.File]::WriteAllText((Join-Path $output 'RELEASE-NOTES.md'), $notes)
Write-Host "Release files: $output"
Write-Host "Staged runtime for verification: $payload"
Write-Host "Private build diagnostics: $protected"
