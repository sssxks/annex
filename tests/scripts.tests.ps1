$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$script:checks = 0
$script:failures = 0

function Assert-True($Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}
function Test-Case([string]$Name, [scriptblock]$Test) {
    $script:checks++
    try { & $Test; Write-Host "PASS $Name" }
    catch { $script:failures++; Write-Host "FAIL ${Name}: $_" }
}

. (Join-Path $root 'scripts\reload.ps1')
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('annex-tests-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture | Out-Null
try {
    Test-Case 'build rejects compiler errors and does not replace existing launcher' {
        $build = Join-Path $root 'scripts\build.ps1'
        Assert-True (Test-Path -LiteralPath $build) 'non-admin build script is missing'
        $copy = Join-Path $fixture 'broken project'
        New-Item -ItemType Directory -Path (Join-Path $copy 'scripts'), (Join-Path $copy 'src') | Out-Null
        Copy-Item -LiteralPath $build -Destination (Join-Path $copy 'scripts\build.ps1')
        foreach ($projFile in @('Annex.csproj', 'Directory.Build.props', '.editorconfig')) {
            $srcFile = Join-Path $root $projFile
            if (Test-Path -LiteralPath $srcFile -PathType Leaf) { Copy-Item -LiteralPath $srcFile -Destination (Join-Path $copy $projFile) }
        }
        Set-Content -LiteralPath (Join-Path $copy 'src\Broken.cs') -Value 'this is not valid C#;'
        $output = Join-Path $copy 'Annex.exe'
        [IO.File]::WriteAllText($output, 'previous working launcher')
        $caught = $false
        try { & (Join-Path $copy 'scripts\build.ps1') *> (Join-Path $fixture 'compiler-output.txt') }
        catch { $caught = $_.Exception.Message -match 'compil' }
        Assert-True $caught 'compiler failure did not stop the build'
        Assert-True ([IO.File]::ReadAllText($output) -eq 'previous working launcher') 'failed build replaced previous launcher'
    }
    Test-Case 'reload process classifier separates launchers, child agents, locks, and rejects child session execution' {
        $exe = Join-Path $fixture 'my exec dir\Annex.exe'
        $otherExe = Join-Path $fixture 'other\Annex.exe'
        $items = @(
            [pscustomobject]@{ ProcessId = 10; SessionId = 1; ExecutablePath = $exe; CommandLine = "`"$exe`"" }
            [pscustomobject]@{ ProcessId = 20; SessionId = 55; ExecutablePath = $exe; CommandLine = "`"$exe`" -agent" }
            [pscustomobject]@{ ProcessId = 30; SessionId = 1; ExecutablePath = $exe; CommandLine = "`"$exe`" -exec -- whoami" }
            [pscustomobject]@{ ProcessId = 40; SessionId = 1; ExecutablePath = $otherExe; CommandLine = "`"$otherExe`"" }
        )
        $split = Split-AnnexProcesses -Processes $items -ExePath $exe -CurrentSession 1
        Assert-True ($split.Launchers.Count -eq 1 -and $split.Launchers[0].ProcessId -eq 10) 'launcher misclassified'
        Assert-True ($split.Agents.Count -eq 1 -and $split.Agents[0].ProcessId -eq 20) 'agent misclassified'
        Assert-True ($split.OtherLocks.Count -eq 1 -and $split.OtherLocks[0].ProcessId -eq 30) 'subcommand lock misclassified'
        $rejected = $false
        try { [void](Split-AnnexProcesses -Processes $items -ExePath $exe -CurrentSession 55) }
        catch { $rejected = $_.Exception.Message -match 'child session' }
        Assert-True $rejected 'reload did not refuse running inside the child session'
    }
}
finally {
    # The path was created above under the OS temp directory with a random name.
    if ((Split-Path $fixture -Parent) -eq [IO.Path]::GetTempPath().TrimEnd('\')) {
        Remove-Item -LiteralPath $fixture -Recurse -Force
    }
}
Write-Host "PowerShell: $($script:checks - $script:failures)/$script:checks passed"
if ($script:failures) { throw "$script:failures PowerShell regression test(s) failed." }
