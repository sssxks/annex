<# Compiles the launcher without enabling child sessions or changing Windows settings. #>
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $dotnet) {
    throw 'The .NET SDK (dotnet) is required to build Annex.'
}
$project = Join-Path $root 'Annex.csproj'
if (-not (Test-Path -LiteralPath $project -PathType Leaf)) {
    throw "Project file is missing: $project"
}
$output = Join-Path $root 'Annex.exe'
$tempDir = Join-Path ([IO.Path]::GetTempPath()) ('Annex-build-' + [guid]::NewGuid().ToString('N'))
$outDir = Join-Path $tempDir 'out'
$objDir = (Join-Path $tempDir 'obj') + '\'
$temporary = Join-Path $outDir 'Annex.exe'
try {
    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
    & $dotnet.Source build $project -c Release --nologo -o $outDir "-p:BaseIntermediateOutputPath=$objDir"
    if ($LASTEXITCODE -ne 0) { throw "Launcher compilation failed (exit code $LASTEXITCODE)." }
    if (-not (Test-Path -LiteralPath $temporary -PathType Leaf)) { throw 'Launcher compilation failed: Annex.exe was not produced.' }
    Move-Item -LiteralPath $temporary -Destination $output -Force
    Write-Host 'Compiled Annex.exe'
}
finally {
    if (Test-Path -LiteralPath $tempDir) { Remove-Item -LiteralPath $tempDir -Recurse -Force }
}
