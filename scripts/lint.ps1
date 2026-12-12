<# Runs static lint checks across C#, PowerShell, Python, and config files. #>
[CmdletBinding()]
param(
    [switch]$Strict,
    [switch]$BuiltinOnly
)
$ErrorActionPreference = 'Stop'
if ($Strict -and $BuiltinOnly) {
    throw 'Cannot combine -Strict and -BuiltinOnly.'
}
$root = [IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent)).TrimEnd('\')

function Get-RelativePath([string]$FullPath) {
    return $FullPath.Substring($root.Length + 1).Replace('\', '/')
}

# 1. File hygiene checks (UTF-8 without BOM, CRLF, spaces only, no trailing whitespace, final newline).
$hygieneFiles = New-Object 'Collections.Generic.List[string]'
foreach ($rootConfig in @('.editorconfig', 'PSScriptAnalyzerSettings.psd1', 'ruff.toml')) {
    $candidate = Join-Path $root $rootConfig
    if (Test-Path -LiteralPath $candidate -PathType Leaf) { $hygieneFiles.Add($candidate) }
}
$hygieneDirs = @('src', 'tests', 'scripts', 'assets', 'installer', '.github\workflows')
$hygieneExts = @('.cs', '.ps1', '.psd1', '.py', '.iss', '.yml', '.yaml')
foreach ($dir in $hygieneDirs) {
    $fullDir = Join-Path $root $dir
    if (-not (Test-Path -LiteralPath $fullDir -PathType Container)) { continue }
    foreach ($file in @(Get-ChildItem -LiteralPath $fullDir -Recurse -File | Sort-Object FullName)) {
        if ($hygieneExts -contains $file.Extension.ToLowerInvariant()) {
            $hygieneFiles.Add($file.FullName)
        }
    }
}
$hygieneViolations = New-Object 'Collections.Generic.List[string]'
$utf8Strict = New-Object 'Text.UTF8Encoding' ($false, $true)
foreach ($path in $hygieneFiles) {
    $rel = Get-RelativePath $path
    $bytes = [IO.File]::ReadAllBytes($path)
    if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) {
        $hygieneViolations.Add("${rel}: contains UTF-8 BOM")
    }
    try { $text = $utf8Strict.GetString($bytes) }
    catch { $hygieneViolations.Add("${rel}: invalid UTF-8"); continue }
    if ($text.Length -eq 0) { continue }
    $hasCrLf = $text.Contains("`r`n")
    $withoutCrLf = $text -replace "`r`n", ''
    if ($withoutCrLf.Contains("`r")) {
        $hygieneViolations.Add("${rel}: contains bare CR line endings")
    }
    elseif ($hasCrLf -and $withoutCrLf.Contains("`n")) {
        $hygieneViolations.Add("${rel}: contains mixed CRLF and LF line endings")
    }
    if ($text.Contains("`t")) {
        $hygieneViolations.Add("${rel}: contains tab character(s) (expected spaces)")
    }
    if ([regex]::IsMatch($text, '[ \t]+(?=\r?\n|$)')) {
        $hygieneViolations.Add("${rel}: contains trailing whitespace")
    }
    if (-not $text.EndsWith("`n")) {
        $hygieneViolations.Add("${rel}: missing trailing newline")
    }
}
if ($hygieneViolations.Count) {
    throw ("File hygiene violations:`n" + ($hygieneViolations -join "`n"))
}
Write-Host "File hygiene checks passed ($($hygieneFiles.Count) files)"

# 2. PowerShell syntax & pitfall checks.
$psErrors = @()
$psPitfalls = New-Object 'Collections.Generic.List[string]'
foreach ($file in @(Get-ChildItem -LiteralPath (Join-Path $root 'scripts'), (Join-Path $root 'tests') -Filter '*.ps1' | Sort-Object FullName)) {
    $tokens = $null
    $parseErrors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile($file.FullName, [ref]$tokens, [ref]$parseErrors)
    $psErrors += $parseErrors
    if ($file.DirectoryName -ieq (Join-Path $root 'scripts')) {
        $rel = Get-RelativePath $file.FullName
        $commands = $ast.FindAll({ param($node) $node -is [Management.Automation.Language.CommandAst] }, $true)
        foreach ($cmd in $commands) {
            if ($cmd.GetCommandName() -ieq 'Get-FileHash') {
                $psPitfalls.Add("${rel}:$($cmd.Extent.StartLineNumber): avoid Get-FileHash (breaks under inherited PS 7 PSModulePath); use Get-FileSha256 from setup-common.ps1")
            }
        }
    }
}
if ($psErrors.Count) { throw ($psErrors | Out-String) }
if ($psPitfalls.Count) { throw ("PowerShell lint violations:`n" + ($psPitfalls -join "`n")) }
Write-Host 'PowerShell syntax checks passed'

# 3. C# layered namespace DAG & pitfall checks: Platform <- {Core, Hud} <- App.
$layerDag = @{
    Platform = @()
    Core     = @('Platform')
    Hud      = @('Platform')
    App      = @('Platform', 'Core', 'Hud')
}
$srcRoot = [IO.Path]::GetFullPath((Join-Path $root 'src')).TrimEnd('\')
$layerViolations = New-Object 'Collections.Generic.List[string]'
$csharpPitfalls = New-Object 'Collections.Generic.List[string]'
$stripPattern = '(?s)@"(?:""|[^"])*"|"(?:\\.|[^"\\])*"|''(?:\\.|[^''\\])*''|/\*.*?\*/|//[^\r\n]*'
foreach ($file in @(Get-ChildItem -LiteralPath $srcRoot -Recurse -File -Filter '*.cs' | Sort-Object FullName)) {
    $rel = $file.FullName.Substring($srcRoot.Length + 1).Replace('\', '/')
    $parts = $rel.Split('/')
    if ($parts.Length -ne 2 -or -not $layerDag.ContainsKey($parts[0])) {
        $layerViolations.Add("${rel}: must reside directly under a known layer folder ($($layerDag.Keys -join ', '))")
        continue
    }
    $layer = $parts[0]
    $allowed = $layerDag[$layer]
    $code = [IO.File]::ReadAllText($file.FullName)
    $stripped = [regex]::Replace($code, $stripPattern, ' ')
    $nsMatches = @([regex]::Matches($stripped, '\bnamespace\s+([A-Za-z_][\w.]*)') | ForEach-Object { $_.Groups[1].Value })
    if ($nsMatches.Count -ne 1 -or $nsMatches[0] -cne "Annex.$layer") {
        $layerViolations.Add("${rel}: must declare only 'namespace Annex.$layer' (found: $($nsMatches -join ', '))")
    }
    foreach ($m in [regex]::Matches($stripped, '\bAnnex\.([A-Za-z_]\w*)\b')) {
        $target = $m.Groups[1].Value
        if ($target -cne $layer -and $allowed -cnotcontains $target) {
            $layerViolations.Add("${rel}: layer '$layer' cannot reference 'Annex.$target' (allowed: $($allowed -join ', '))")
        }
    }
    if ([regex]::IsMatch($stripped, '(?<!BitConverter\.|Convert\.)\bToInt32\s*\(')) {
        $csharpPitfalls.Add("src/${rel}: avoid IntPtr.ToInt32() on x64 (can throw OverflowException); use ToInt64() or Win32.PointFromLParam")
    }
    if ([regex]::IsMatch($stripped, '\bEnvironment\.TickCount\b')) {
        $csharpPitfalls.Add("src/${rel}: avoid Environment.TickCount (49.7-day wraparound); use System.Diagnostics.Stopwatch")
    }
    if ([regex]::IsMatch($stripped, '\bCallingConvention\.Cdecl\b')) {
        $csharpPitfalls.Add("src/${rel}: Win32 P/Invokes use StdCall, not CallingConvention.Cdecl")
    }
}
if ($layerViolations.Count) {
    throw ("Layer DAG violation:`n" + (($layerViolations | Select-Object -Unique) -join "`n"))
}
if ($csharpPitfalls.Count) {
    throw ("C# lint violations:`n" + (($csharpPitfalls | Select-Object -Unique) -join "`n"))
}
Write-Host 'Layer DAG and C# pitfall checks passed'

if ($BuiltinOnly) { return }

# 4. PSScriptAnalyzer (PowerShell static analysis + PS 5.1 / 7.0 syntax compatibility).
$pssaModule = Get-Module -ListAvailable -Name PSScriptAnalyzer | Sort-Object Version -Descending | Select-Object -First 1
if (-not $pssaModule) {
    if ($Strict) { throw 'PSScriptAnalyzer is not installed. Run: Install-Module PSScriptAnalyzer -Scope CurrentUser' }
    Write-Host 'PSScriptAnalyzer skipped (not installed)'
}
else {
    Import-Module $pssaModule.Path -ErrorAction Stop
    $settingsPath = Join-Path $root 'PSScriptAnalyzerSettings.psd1'
    $settingsTokens = $null
    $settingsErrors = $null
    $settingsAst = [Management.Automation.Language.Parser]::ParseFile($settingsPath, [ref]$settingsTokens, [ref]$settingsErrors)
    if ($settingsErrors.Count) { throw ($settingsErrors | Out-String) }
    $baseSettings = $settingsAst.Find({ param($node) $node -is [Management.Automation.Language.HashtableAst] }, $false).SafeGetValue()
    $testSettings = @{
        Severity     = $baseSettings.Severity
        ExcludeRules = @($baseSettings.ExcludeRules) + @(
            # Tests intentionally stub built-in cmdlets with partial parameter mocks and fixture computer names.
            'PSAvoidOverwritingBuiltInCmdlets'
            'PSReviewUnusedParameter'
            'PSAvoidUsingComputerNameHardcoded'
        )
        Rules        = $baseSettings.Rules
    }
    $findings = @()
    $findings += @(Invoke-ScriptAnalyzer -Path (Join-Path $root 'scripts') -Recurse -Settings $baseSettings)
    $findings += @(Invoke-ScriptAnalyzer -Path (Join-Path $root 'tests') -Recurse -Settings $testSettings)
    if ($findings.Count) {
        $report = $findings | ForEach-Object {
            "$($_.ScriptName):$($_.Line): [$($_.Severity)] $($_.RuleName): $($_.Message)"
        }
        throw ("PSScriptAnalyzer violations:`n" + ($report -join "`n"))
    }
    Write-Host 'PSScriptAnalyzer checks passed'
}

# 5. Ruff (Python helper scripts in assets/ and installer/).
$ruffCmd = Get-Command ruff -ErrorAction SilentlyContinue
$uvxCmd = Get-Command uvx -ErrorAction SilentlyContinue
$ruffConfig = Join-Path $root 'ruff.toml'
$pyTargets = @((Join-Path $root 'assets'), (Join-Path $root 'installer'))
if ($ruffCmd) {
    & $ruffCmd.Source check --config $ruffConfig @pyTargets
    if ($LASTEXITCODE -ne 0) { throw "Ruff checks failed (exit code $LASTEXITCODE)." }
    Write-Host 'Ruff checks passed'
}
elseif ($uvxCmd) {
    & $uvxCmd.Source ruff check --config $ruffConfig @pyTargets
    if ($LASTEXITCODE -ne 0) { throw "Ruff checks failed (exit code $LASTEXITCODE)." }
    Write-Host 'Ruff checks passed'
}
else {
    if ($Strict) { throw 'Ruff is not available (install ruff or uv).' }
    Write-Host 'Ruff skipped (neither ruff nor uvx found)'
}
