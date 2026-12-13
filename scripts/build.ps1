<# Compiles the launcher without enabling child sessions or changing Windows settings. #>
[CmdletBinding()]
param([string]$OutDir)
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
$cliProject = Join-Path $root 'cli\Annex.Cli.csproj'
$targetDir = if ($OutDir) { [IO.Path]::GetFullPath($OutDir) } else { $root }
if ($OutDir) { New-Item -ItemType Directory -Path $targetDir -Force | Out-Null }
$output = Join-Path $targetDir 'Annex.exe'
$shimOutput = Join-Path $targetDir 'Annex.com'
$tempDir = Join-Path ([IO.Path]::GetTempPath()) ('Annex-build-' + [guid]::NewGuid().ToString('N'))
$outDir = Join-Path $tempDir 'out'
$objDir = (Join-Path $tempDir 'obj') + '\'
$cliOutDir = Join-Path $tempDir 'cli-out'
$cliObjDir = (Join-Path $tempDir 'cli-obj') + '\'
$temporary = Join-Path $outDir 'Annex.exe'
$temporaryShim = Join-Path $cliOutDir 'Annex.Cli.exe'
try {
    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
    & $dotnet.Source build $project -c Release --nologo -o $outDir "-p:BaseIntermediateOutputPath=$objDir"
    if ($LASTEXITCODE -ne 0) { throw "Launcher compilation failed (exit code $LASTEXITCODE)." }
    if (-not (Test-Path -LiteralPath $temporary -PathType Leaf)) { throw 'Launcher compilation failed: Annex.exe was not produced.' }
    Move-Item -LiteralPath $temporary -Destination $output -Force
    Write-Host 'Compiled Annex.exe'

    if (Test-Path -LiteralPath $cliProject -PathType Leaf) {
        New-Item -ItemType Directory -Path $cliOutDir -Force | Out-Null
        & $dotnet.Source build $cliProject -c Release --nologo -o $cliOutDir "-p:BaseIntermediateOutputPath=$cliObjDir"
        if ($LASTEXITCODE -ne 0) { throw "CLI shim compilation failed (exit code $LASTEXITCODE)." }
        if (-not (Test-Path -LiteralPath $temporaryShim -PathType Leaf)) { throw 'CLI shim compilation failed: Annex.Cli.exe was not produced.' }
        Move-Item -LiteralPath $temporaryShim -Destination $shimOutput -Force
        Write-Host 'Compiled Annex.com'
    }
}
finally {
    if (Test-Path -LiteralPath $tempDir) { Remove-Item -LiteralPath $tempDir -Recurse -Force }
}
