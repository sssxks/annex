$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('annex-package-' + [guid]::NewGuid().ToString('N'))
$checks = 0
function Assert-True($Condition, [string]$Message) { if (-not $Condition) { throw $Message } }
function Get-Sha256([string]$Path) { $s = [Security.Cryptography.SHA256]::Create(); $f = [IO.File]::OpenRead($Path); try { [BitConverter]::ToString($s.ComputeHash($f)).Replace('-', '').ToLowerInvariant() } finally { $f.Dispose(); $s.Dispose() } }
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
New-Item -ItemType Directory -Path $fixture | Out-Null
try {
    $package = Join-Path $root 'scripts\package.ps1'
    Assert-True (Test-Path -LiteralPath $package) 'Release packaging script is missing'
    & git -C $fixture init -q
    Assert-True ($LASTEXITCODE -eq 0) 'Could not initialize temporary git fixture'
    $tracked = @(& git -C $root -c core.quotepath=false ls-files)
    Assert-True ($LASTEXITCODE -eq 0 -and $tracked.Count -gt 0) 'Could not enumerate tracked repository files'
    foreach ($relative in $tracked) {
        if (-not $relative) { continue }
        $source = Join-Path $root $relative
        if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { continue }
        $target = Join-Path $fixture $relative
        New-Item -ItemType Directory -Path (Split-Path $target -Parent) -Force | Out-Null
        Copy-Item -LiteralPath $source -Destination $target -Force
    }
    & git -C $fixture add -A
    Assert-True ($LASTEXITCODE -eq 0) 'Could not stage fixture repository files'
    # Deliberately place harmless stand-ins at untracked runtime and scratch paths.
    foreach ($relative in @('Annex.exe', 'Annex.com', 'annex.toml', 'annex.state', 'cred.bin', 'launcher.log', 'display.cfg', '.superpowers\scratch.txt', '.impeccable\review\capture.png', 'Sunshine\Sunshine\sunshine.exe', 'src\scratch-secret.cs', 'tests\scratch.txt')) {
        $target = Join-Path $fixture $relative
        New-Item -ItemType Directory -Path (Split-Path $target -Parent) -Force | Out-Null
        [IO.File]::WriteAllText($target, 'harmless fixture; never executed')
    }
    & (Join-Path $fixture 'scripts\package.ps1') -SkipBuild
    foreach ($name in @('Annex-portable.zip', 'Annex-source.zip')) {
        $zip = [IO.Compression.ZipFile]::OpenRead((Join-Path $fixture ('dist\' + $name)))
        try {
            $entries = @($zip.Entries | ForEach-Object FullName)
            if ($name -eq 'Annex-portable.zip') {
                Assert-True ($entries.Count -eq 4 -and $entries -ccontains 'LICENSE' -and $entries -ccontains 'THIRD-PARTY-NOTICES.txt') 'Unexpected portable contents'
            } else {
                foreach ($required in @('README.md', 'LICENSE', 'app.manifest', 'src/App/Annex.cs', 'src/Hud/HudText.cs', 'src/Core/SessionAgent.cs', 'src/Core/SessionExec.cs', 'cli/Annex.Cli.csproj', 'cli/Program.cs', 'tests/LauncherTests.cs', 'src/Core/WindowsSettings.cs', 'src/App/Uninstall.cs', 'scripts/build.ps1')) {
                    Assert-True ($entries -ccontains $required) "Missing $required in $name"
                }
            }
            foreach ($forbidden in @('annex.toml', 'annex.state', 'cred.bin', 'launcher.log', 'display.cfg', '.git/config', '.superpowers/scratch.txt', '.impeccable/review/capture.png', 'Sunshine/Sunshine/sunshine.exe', 'src/scratch-secret.cs', 'tests/scratch.txt')) {
                Assert-True ($entries -cnotcontains $forbidden) "Private/runtime file $forbidden leaked into $name"
            }
            Assert-True (($entries -ccontains 'Annex.exe') -eq ($name -eq 'Annex-portable.zip')) 'Binary included in wrong archive'
            Assert-True (($entries -ccontains 'Annex.com') -eq ($name -eq 'Annex-portable.zip')) 'Console shim included in wrong archive'
        }
        finally { $zip.Dispose() }
    }
    $checks++; Write-Host 'PASS only source ZIP includes source files and both exclude private data'
    $extracted = Join-Path $fixture 'extracted-source'
    [IO.Compression.ZipFile]::ExtractToDirectory((Join-Path $fixture 'dist\Annex-source.zip'), $extracted)
    & (Join-Path $extracted 'scripts\build.ps1') | Out-Null
    Assert-True (Test-Path -LiteralPath (Join-Path $extracted 'Annex.exe') -PathType Leaf) 'Extracted Annex-source.zip did not build Annex.exe'
    Assert-True (Test-Path -LiteralPath (Join-Path $extracted 'Annex.com') -PathType Leaf) 'Extracted Annex-source.zip did not build Annex.com'
    $single = Join-Path $fixture 'single'
    New-Item -ItemType Directory -Path $single | Out-Null
    Copy-Item (Join-Path $extracted 'Annex.exe') $single
    $standalone = (& (Join-Path $single 'Annex.exe') --help | Out-String)
    Assert-True ($LASTEXITCODE -eq 0 -and $standalone -match 'Usage: Annex -exec') 'Standalone Annex.exe --help failed'
    $helpOut = (& (Join-Path $extracted 'Annex.com') --help) -join "`n"
    Assert-True ($LASTEXITCODE -eq 0 -and $helpOut -match 'Usage: Annex -exec') 'Annex.com --help did not stream usage with exit code 0'
    $prevErrorAction = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $errOut = (& (Join-Path $extracted 'Annex.com') -exec --unknown-flag cmd 2>&1 | ForEach-Object { $_.ToString() }) -join "`n"
        $errCode = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $prevErrorAction
    }
    Assert-True ($errCode -eq 2 -and $errOut -match 'Unknown option') "Annex.com -exec did not propagate error exit code 2 (got code=$errCode out=$errOut)"
    $checks++; Write-Host 'PASS extracted Annex-source.zip builds Annex.exe and working Annex.com shim'
    $lines = [IO.File]::ReadAllLines((Join-Path $fixture 'dist\SHA256SUMS.txt'))
    Assert-True ($lines.Length -eq 3) 'Checksums must cover executable and both ZIPs'
    foreach ($line in $lines) {
        Assert-True ($line -match '^([A-Fa-f0-9]{64})  (Annex(?:\.exe|-portable\.zip|-source\.zip))$') 'Unexpected checksum entry'
        $expected = $Matches[1]; $fileName = $Matches[2]
        Assert-True ((Get-Sha256 (Join-Path $fixture ('dist\' + $fileName))) -ceq $expected.ToLowerInvariant()) "Checksum mismatch for $fileName"
    }
    $checks++; Write-Host 'PASS release checksums match every delivered artifact'
    $oldHash = Get-Sha256 (Join-Path $fixture 'dist\Annex-portable.zip')
    Remove-Item -LiteralPath (Join-Path $fixture 'README.md')
    $caught = $false
    try { & (Join-Path $fixture 'scripts\package.ps1') -SkipBuild *> (Join-Path $fixture 'expected-failure.txt') }
    catch { $caught = $_.Exception.Message -match 'README' }
    Assert-True $caught 'Incomplete source package was accepted'
    Assert-True ((Get-Sha256 (Join-Path $fixture 'dist\Annex-portable.zip')) -ceq $oldHash) 'Failed package replaced previous artifact'
    $checks++; Write-Host 'PASS missing release inputs fail before replacing existing artifacts'
}
finally {
    $resolvedFixture = [IO.Path]::GetFullPath($fixture)
    if ((Split-Path $resolvedFixture -Parent) -eq [IO.Path]::GetTempPath().TrimEnd('\')) {
        Remove-Item -LiteralPath $resolvedFixture -Recurse -Force
    }
}
Write-Host "Packaging: $checks/4 passed"
