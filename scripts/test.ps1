<# Runs non-destructive checks. No admin rights, downloads, or Windows setting changes. #>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$output = Join-Path ([IO.Path]::GetTempPath()) ('annex-checks-' + [guid]::NewGuid().ToString('N') + '.exe')
$errors = @()
Get-ChildItem -LiteralPath (Join-Path $root 'scripts'), (Join-Path $root 'tests') -Filter '*.ps1' | ForEach-Object {
    $tokens = $null
    $parseErrors = $null
    [Management.Automation.Language.Parser]::ParseFile($_.FullName, [ref]$tokens, [ref]$parseErrors) | Out-Null
    $errors += $parseErrors
}
if ($errors.Count) { throw ($errors | Out-String) }
Write-Host 'PowerShell syntax checks passed'

# Enforce layered namespace DAG: Platform <- {Core, Hud} <- App (no upward or Core<->Hud edges).
$layerDag = @{
    Platform = @()
    Core     = @('Platform')
    Hud      = @('Platform')
    App      = @('Platform', 'Core', 'Hud')
}
$srcRoot = [IO.Path]::GetFullPath((Join-Path $root 'src')).TrimEnd('\')
$layerViolations = @()
foreach ($file in @(Get-ChildItem -LiteralPath $srcRoot -Recurse -File -Filter '*.cs' | Sort-Object FullName)) {
    $rel = $file.FullName.Substring($srcRoot.Length + 1).Replace('\', '/')
    $parts = $rel.Split('/')
    if ($parts.Length -ne 2 -or -not $layerDag.ContainsKey($parts[0])) {
        $layerViolations += "${rel}: must reside directly under a known layer folder ($($layerDag.Keys -join ', '))"
        continue
    }
    $layer = $parts[0]
    $allowed = $layerDag[$layer]
    $code = [IO.File]::ReadAllText($file.FullName)
    # Strip comments and string literals before scanning namespaces and Annex.<Layer> references.
    $stripped = [regex]::Replace($code, '(?s)@"(?:""|[^"])*"|"(?:\\.|[^"\\])*"|''(?:\\.|[^''\\])*''|/\*.*?\*/|//[^\r\n]*', ' ')
    $nsMatches = @([regex]::Matches($stripped, '\bnamespace\s+([A-Za-z_][\w.]*)') | ForEach-Object { $_.Groups[1].Value })
    if ($nsMatches.Count -ne 1 -or $nsMatches[0] -cne "Annex.$layer") {
        $layerViolations += "${rel}: must declare only 'namespace Annex.$layer' (found: $($nsMatches -join ', '))"
    }
    foreach ($m in [regex]::Matches($stripped, '\bAnnex\.([A-Za-z_]\w*)\b')) {
        $target = $m.Groups[1].Value
        if ($target -cne $layer -and $allowed -cnotcontains $target) {
            $layerViolations += "${rel}: layer '$layer' cannot reference 'Annex.$target' (allowed: $($allowed -join ', '))"
        }
    }
}
if ($layerViolations.Count) { throw ("Layer DAG violation:`n" + (($layerViolations | Select-Object -Unique) -join "`n")) }
Write-Host 'Layer DAG checks passed'

try {
    $sources = @(Get-ChildItem -LiteralPath (Join-Path $root 'src') -Recurse -File -Filter '*.cs' | Sort-Object FullName | ForEach-Object FullName)
    $testSources = @(Get-ChildItem -LiteralPath (Join-Path $root 'tests') -File -Filter '*.cs' | Sort-Object FullName | ForEach-Object FullName)
    & $csc /nologo /warnaserror /target:exe /platform:x64 /main:RegressionTests "/out:$output" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Security.dll /r:Microsoft.CSharp.dll /r:System.Web.Extensions.dll @sources @testSources
    if ($LASTEXITCODE -ne 0) { throw 'Regression test compilation failed.' }
    & $output
    $csharpExitCode = $LASTEXITCODE
    # Isolate native-boundary test doubles from a caller's interactive session.
    $testShell = (Get-Process -Id $PID).Path
    foreach ($scriptTest in @('scripts.tests.ps1', 'package.tests.ps1')) {
        & $testShell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root ('tests\' + $scriptTest))
        if ($LASTEXITCODE -ne 0) { throw "PowerShell regression tests failed: $scriptTest" }
    }
    if ($csharpExitCode -ne 0) { throw 'C# regression tests failed.' }
}
finally {
    if (Test-Path -LiteralPath $output) { Remove-Item -LiteralPath $output -Force }
}
