param(
    [string]$Configuration = "Release",
    [string]$OutputRoot = "$env:USERPROFILE\Desktop"
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$srcRoot = Join-Path $repoRoot "src"
$projectPath = Join-Path $srcRoot "CodeWalker.RPFExplorer\CodeWalker.RPFExplorer.csproj"
$shaderProject = Join-Path $srcRoot "CodeWalker.Shaders\CodeWalker.Shaders.vcxproj"
$shadersDir = Join-Path $srcRoot "Shaders"
$stagingDir = Join-Path $env:TEMP "RPFExplorer-Staging-$([Guid]::NewGuid().ToString('N'))"
$portableDir = Join-Path $OutputRoot "RPFExplorer"
$libDir = Join-Path $portableDir "lib"

function Invoke-ShadersBuild {
    if (-not (Test-Path $shaderProject)) {
        Write-Warning "Shader project not found: $shaderProject"
        return
    }

    $existing = @(Get-ChildItem $shadersDir -Filter "*.cso" -ErrorAction SilentlyContinue)
    if ($existing.Count -gt 0) {
        Write-Host "Shaders: using $($existing.Count) existing .cso file(s)."
        return
    }

    $msbuildCandidates = @()
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (Test-Path $vswhere) {
        $found = & $vswhere -latest -requires Microsoft.Component.MSBuild -find "MSBuild\**\Bin\MSBuild.exe" 2>$null
        if ($found) { $msbuildCandidates += $found }
    }
    $msbuildCandidates += @(
        "D:\VisualStudio\MSBuild\Current\Bin\MSBuild.exe",
        "${env:ProgramFiles}\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe",
        "${env:ProgramFiles}\Microsoft Visual Studio\2022\Professional\MSBuild\Current\Bin\MSBuild.exe",
        "${env:ProgramFiles}\Microsoft Visual Studio\2022\Enterprise\MSBuild\Current\Bin\MSBuild.exe",
        "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe"
    )
    $msbuild = $msbuildCandidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1

    if (-not $msbuild) {
        Write-Warning "MSBuild not found. Model Viewer shaders may be missing. Install VS 2022 Build Tools or commit .cso files to src/Shaders."
        return
    }

    New-Item -ItemType Directory -Path $shadersDir -Force | Out-Null
    Write-Host "Building shaders..."
    & $msbuild $shaderProject /p:Configuration=Release /p:Platform=x64 /v:minimal | Out-Host
    $built = @(Get-ChildItem $shadersDir -Filter "*.cso" -ErrorAction SilentlyContinue)
    if ($built.Count -eq 0) {
        Write-Warning "Shader build produced no .cso files. Model Viewer may not render correctly."
    }
}

Invoke-ShadersBuild

if (Test-Path $portableDir) { Remove-Item $portableDir -Recurse -Force }
New-Item -ItemType Directory -Path $stagingDir -Force | Out-Null
New-Item -ItemType Directory -Path $portableDir -Force | Out-Null
New-Item -ItemType Directory -Path $libDir -Force | Out-Null

Write-Host "Building RPF Explorer ($Configuration)..."
dotnet build $projectPath -c $Configuration -o $stagingDir | Out-Host
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$rootKeep = @(
    "CodeWalker RPF Explorer.exe",
    "CodeWalker RPF Explorer.exe.config",
    "CW.ico",
    "strings.txt",
    "ShadersGen9Conversion.xml"
)

foreach ($name in $rootKeep) {
    $source = Join-Path $stagingDir $name
    if (Test-Path $source) {
        Copy-Item $source $portableDir -Force
    }
}

$rootFolders = @("Shaders", "icons", "archive-fix", "onyx", "localization")
foreach ($folder in $rootFolders) {
    $source = Join-Path $stagingDir $folder
    if (Test-Path $source) {
        Copy-Item $source $portableDir -Recurse -Force
    }
}

$libFiles = Get-ChildItem $stagingDir -File | Where-Object {
    ($_.Extension -in ".dll", ".exe", ".config", ".json") `
        -and ($_.Name -notin @("CodeWalker RPF Explorer.exe", "CodeWalker RPF Explorer.exe.config")) `
        -and ($_.Name -notlike "*.pdb")
}

foreach ($file in $libFiles) {
    Copy-Item $file.FullName (Join-Path $libDir $file.Name) -Force
}

$extraFiles = Get-ChildItem $stagingDir -File | Where-Object {
    $_.Extension -notin ".pdb"
} | Where-Object {
    $_.Name -notin $rootKeep
} | Where-Object {
    $_.Name -notin @("CodeWalker RPF Explorer.exe", "CodeWalker RPF Explorer.exe.config")
} | Where-Object {
    $_.Name -notin ($libFiles.Name)
}

foreach ($file in $extraFiles) {
    Copy-Item $file.FullName $portableDir -Force
}

Get-ChildItem $portableDir -Recurse -Filter *.pdb -ErrorAction SilentlyContinue | Remove-Item -Force
Remove-Item $stagingDir -Recurse -Force -ErrorAction SilentlyContinue

Write-Host ""
Write-Host "Portable build ready:" -ForegroundColor Green
Write-Host $portableDir
