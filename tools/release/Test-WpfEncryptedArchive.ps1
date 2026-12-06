param(
    [Parameter(Mandatory)][string]$RuntimeDirectory,
    [Parameter(Mandatory)][string]$GtaFolder
)

$ErrorActionPreference = 'Stop'
$GtaFolder = (Resolve-Path -LiteralPath $GtaFolder).Path
$archive = Join-Path $GtaFolder 'x64a.rpf'
$gameExe = Join-Path $GtaFolder 'GTA5.exe'
foreach ($file in $archive, $gameExe) {
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing GTA V Legacy test fixture: $file" }
}

$cli = Join-Path $RuntimeDirectory 'rpfcli.exe'
$json = & $cli info $archive --gta $GtaFolder --json
if ($LASTEXITCODE -ne 0 -or ($json | ConvertFrom-Json).encryption -ne 'NG') {
    throw "Cannot read the NG-encrypted test archive with $cli."
}

$json = & $cli browse $archive --gta $GtaFolder --json
if ($LASTEXITCODE -ne 0 -or !(($json | ConvertFrom-Json).hasChildren)) {
    throw "Cannot browse the NG-encrypted test archive with $cli."
}
Write-Host "PASS browsed NG-encrypted x64a.rpf with keys loaded from GTA V Legacy ($cli)."
