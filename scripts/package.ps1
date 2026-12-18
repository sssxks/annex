<# Creates release artifacts from git-tracked repository files, or builds the Inno Setup installer (-Installer). Never runs setup. #>
[CmdletBinding()]
param([switch]$SkipBuild, [switch]$Installer, [string]$Version = '1.0.1')
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent)).TrimEnd('\')
if ($Installer) {
    if (-not $SkipBuild) { & (Join-Path $PSScriptRoot 'build.ps1') }
    $iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") |
        Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (-not $iscc) { throw 'Inno Setup 6 is not installed (winget install JRSoftware.InnoSetup).' }
    & $iscc /Q "/DAppVersion=$Version" (Join-Path $root 'installer\annex.iss')
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed (exit code $LASTEXITCODE)." }
    Get-Item (Join-Path $root "dist\AnnexSetup-$Version.exe") | Select-Object Name, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB, 2) } }
    return
}
$gitTop = (& git -C $root rev-parse --show-toplevel 2>$null)
if ($LASTEXITCODE -ne 0 -or -not $gitTop -or [IO.Path]::GetFullPath($gitTop.Trim()).TrimEnd('\') -ine $root) {
    throw "Release packaging requires a git checkout rooted at $root."
}
$tracked = @(& git -C $root -c core.quotepath=false ls-files)
if ($LASTEXITCODE -ne 0) { throw 'git ls-files failed.' }
$files = @()
foreach ($line in $tracked) {
    $relative = $line.Trim().Replace('\', '/')
    if (-not $relative) { continue }
    if ([IO.Path]::IsPathRooted($relative) -or $relative.Split('/') -contains '..') { throw "Invalid release path: $relative" }
    $source = [IO.Path]::GetFullPath((Join-Path $root $relative))
    if (-not $source.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase) -or -not (Test-Path -LiteralPath $source -PathType Leaf)) { throw "Missing release input: $relative" }
    $item = Get-Item -LiteralPath $source -Force
    while ($item.FullName -ne $root) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Release input must not be a link: $relative" }
        $item = Get-Item -LiteralPath (Split-Path $item.FullName -Parent) -Force
    }
    if ($files -contains $relative) { throw "Duplicate release input: $relative" }
    $files += $relative
}
if (-not $files.Count) { throw 'Release file list is empty.' }
if (-not $SkipBuild) { & (Join-Path $PSScriptRoot 'build.ps1') }
$executable = Join-Path $root 'Annex.exe'
if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) { throw 'Annex.exe is missing. Build before using -SkipBuild.' }
$shim = Join-Path $root 'Annex.com'
if (-not (Test-Path -LiteralPath $shim -PathType Leaf)) { throw 'Annex.com is missing. Build before using -SkipBuild.' }
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$output = Join-Path $root 'dist'
New-Item -ItemType Directory -Path $output -Force | Out-Null
$temporaryFiles = @()
try {
    $tag = [guid]::NewGuid().ToString('N')
    $artifacts = @('Annex.exe', 'Annex-portable.zip', 'Annex-source.zip')
    foreach ($name in $artifacts) {
        $temporary = Join-Path $output ($tag + '-' + $name)
        $temporaryFiles += $temporary
        if ($name -eq 'Annex.exe') { Copy-Item -LiteralPath $executable -Destination $temporary; continue }
        $archive = [IO.Compression.ZipFile]::Open($temporary, [IO.Compression.ZipArchiveMode]::Create)
        try {
            $contents = if ($name -eq 'Annex-source.zip') { $files } else { @('LICENSE', 'THIRD-PARTY-NOTICES.txt') }
            foreach ($relative in $contents) {
                [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, (Join-Path $root $relative), $relative, [IO.Compression.CompressionLevel]::Optimal) | Out-Null
            }
            if ($name -eq 'Annex-portable.zip') {
                [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $executable, 'Annex.exe', [IO.Compression.CompressionLevel]::Optimal) | Out-Null
                [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $shim, 'Annex.com', [IO.Compression.CompressionLevel]::Optimal) | Out-Null
            }
        }
        finally { $archive.Dispose() }
    }
    $sums = @()
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        for ($i = 0; $i -lt $artifacts.Count; $i++) {
            $fs = [IO.File]::OpenRead($temporaryFiles[$i])
            try { $sums += ([BitConverter]::ToString($sha.ComputeHash($fs)).Replace('-', '').ToLowerInvariant()) + '  ' + $artifacts[$i] }
            finally { $fs.Dispose() }
        }
    } finally { $sha.Dispose() }
    $temporarySums = Join-Path $output ($tag + '-SHA256SUMS.txt')
    $temporaryFiles += $temporarySums
    [IO.File]::WriteAllLines($temporarySums, $sums, [Text.Encoding]::ASCII)
    for ($i = 0; $i -lt $artifacts.Count; $i++) { Move-Item -LiteralPath $temporaryFiles[$i] -Destination (Join-Path $output $artifacts[$i]) -Force }
    Move-Item -LiteralPath $temporarySums -Destination (Join-Path $output 'SHA256SUMS.txt') -Force
    Write-Host "Release executable, portable/source ZIPs and SHA256SUMS.txt written to $output"
}
finally {
    foreach ($temporary in $temporaryFiles) { if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -Force -ErrorAction SilentlyContinue } }
}
