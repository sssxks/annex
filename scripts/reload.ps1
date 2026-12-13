<#
.SYNOPSIS
  Dev-only hot reload: rebuilds and restarts Annex without signing out the child session.
.PARAMETER NoBuild
  Skip compilation and restart only the parent launcher (leaves the child -agent untouched).
.PARAMETER NoStart
  Detach the parent launcher (and hot-swap binaries unless -NoBuild) without relaunching the UI.
.PARAMETER AllowReclaim
  Do not set ANNEX_NO_RECLAIM=1 on the restarted launcher.
.NOTES
  Run from PowerShell in the main desktop session (not inside the child session):
    powershell -ExecutionPolicy Bypass -File .\scripts\reload.ps1
    powershell -ExecutionPolicy Bypass -File .\scripts\reload.ps1 -NoBuild
#>
[CmdletBinding()]
param([switch]$NoBuild, [switch]$NoStart, [switch]$AllowReclaim)
$ErrorActionPreference = 'Stop'

function Split-AnnexProcesses {
    param(
        [object[]]$Processes,
        [Parameter(Mandatory)][string]$ExePath,
        [Parameter(Mandatory)][int]$CurrentSession
    )
    $expected = [IO.Path]::GetFullPath($ExePath)
    $launchers = New-Object 'Collections.Generic.List[object]'
    $agents = New-Object 'Collections.Generic.List[object]'
    $otherLocks = New-Object 'Collections.Generic.List[object]'
    foreach ($proc in @($Processes)) {
        if ($null -eq $proc -or -not $proc.ExecutablePath) { continue }
        try { $candidate = [IO.Path]::GetFullPath([string]$proc.ExecutablePath) } catch { continue }
        if ($candidate -ine $expected) { continue }
        $cmd = if ($null -ne $proc.CommandLine) { [string]$proc.CommandLine } else { '' }
        $argTail = if ($cmd -match '^\s*(?:"[^"]*"|\S+)\s*(.*)$') { $Matches[1] } else { '' }
        $firstArg = if ($argTail -match '^\s*(?:"([^"]*)"|(\S+))') { if ($Matches[1]) { $Matches[1] } else { $Matches[2] } } else { '' }
        $session = [int]$proc.SessionId
        if ($firstArg -ieq '-agent') {
            if ($session -eq $CurrentSession) {
                throw 'Refusing to reload from inside the child session. Run scripts\reload.ps1 from the main desktop session.'
            }
            $agents.Add($proc)
            continue
        }
        if ($session -ne $CurrentSession -or $firstArg.Length -gt 0) {
            $otherLocks.Add($proc)
            continue
        }
        $launchers.Add($proc)
    }
    return [pscustomobject]@{
        Launchers  = $launchers.ToArray()
        Agents     = $agents.ToArray()
        OtherLocks = $otherLocks.ToArray()
    }
}

function Wait-ProcessIdsExit {
    param([int[]]$Ids, [int]$TimeoutMs = 5000)
    $remaining = New-Object 'Collections.Generic.List[int]'
    foreach ($id in @($Ids)) { if ($id -gt 0) { $remaining.Add($id) } }
    if ($remaining.Count -eq 0) { return @() }
    $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
    while ($remaining.Count -gt 0) {
        for ($i = $remaining.Count - 1; $i -ge 0; $i--) {
            if (-not (Get-Process -Id $remaining[$i] -ErrorAction SilentlyContinue)) {
                $remaining.RemoveAt($i)
            }
        }
        if ($remaining.Count -eq 0 -or [DateTime]::UtcNow -ge $deadline) { break }
        Start-Sleep -Milliseconds 50
    }
    return $remaining.ToArray()
}

function Move-FileWithRetry {
    param(
        [Parameter(Mandatory)][string]$Source,
        [Parameter(Mandatory)][string]$Destination,
        [int]$TimeoutMs = 3000
    )
    $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
    while ($true) {
        try {
            Move-Item -LiteralPath $Source -Destination $Destination -Force
            return
        }
        catch {
            if ([DateTime]::UtcNow -ge $deadline) { throw }
            Start-Sleep -Milliseconds 100
        }
    }
}

function Wait-FileCreated {
    param(
        [Parameter(Mandatory)][string]$Path,
        [string]$ErrorPath,
        [int]$TimeoutMs = 5000
    )
    $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
    while ($true) {
        if ($ErrorPath -and (Test-Path -LiteralPath $ErrorPath -PathType Leaf)) {
            throw ([IO.File]::ReadAllText($ErrorPath).Trim())
        }
        if (Test-Path -LiteralPath $Path -PathType Leaf) { return $true }
        if ([DateTime]::UtcNow -ge $deadline) { return $false }
        Start-Sleep -Milliseconds 50
    }
}

function Format-NativeArg {
    param([string]$Value)
    if ($null -eq $Value -or $Value.Length -eq 0) { return '""' }
    if ($Value -notmatch '[\s"]') { return $Value }
    $escaped = [regex]::Replace($Value, '(\\*)"', '$1$1\"')
    $escaped = [regex]::Replace($escaped, '(\\+)$', '$1$1')
    return '"' + $escaped + '"'
}

function Stop-AnnexLaunchers {
    param([int[]]$LauncherIds, [string]$ExePath)
    if (-not $LauncherIds -or $LauncherIds.Count -eq 0) { return }
    $pending = @($LauncherIds)
    if (Test-Path -LiteralPath $ExePath -PathType Leaf) {
        try {
            $sig = Start-Process -FilePath $ExePath -ArgumentList '-detach' -Wait -PassThru -WindowStyle Hidden
            if ($sig -and $sig.ExitCode -eq 0) {
                $pending = @(Wait-ProcessIdsExit -Ids $pending -TimeoutMs 3500)
                if ($pending.Count -eq 0) {
                    Write-Host "Detached Annex launcher cleanly (PID $($LauncherIds -join ', '))"
                    return
                }
            }
        }
        catch {
            Write-Warning "Graceful detach signal failed, falling back to force stop: $_"
        }
    }
    foreach ($id in $pending) { Stop-Process -Id $id -Force -ErrorAction SilentlyContinue }
    $left = @(Wait-ProcessIdsExit -Ids $pending -TimeoutMs 5000)
    if ($left.Count -gt 0) { throw "Annex launcher did not exit in time (PID $($left -join ', '))." }
    Write-Host "Stopped Annex launcher without signing out child session (PID $($pending -join ', '))"
}

function Start-DetachedLauncher {
    param(
        [Parameter(Mandatory)][string]$ExePath,
        [Parameter(Mandatory)][string]$WorkingDir,
        [switch]$AllowReclaim
    )
    $psi = New-Object Diagnostics.ProcessStartInfo
    $psi.FileName = $ExePath
    $psi.WorkingDirectory = $WorkingDir
    $psi.UseShellExecute = $false
    if (-not $AllowReclaim) { $psi.EnvironmentVariables['ANNEX_NO_RECLAIM'] = '1' }
    else { [void]$psi.EnvironmentVariables.Remove('ANNEX_NO_RECLAIM') }
    $proc = [Diagnostics.Process]::Start($psi)
    if ($null -eq $proc) { throw "Windows did not start $ExePath." }
    try { return $proc.Id }
    finally { $proc.Dispose() }
}

if ($MyInvocation.InvocationName -eq '.') { return }

$root = [IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent)).TrimEnd('\')
$exe = Join-Path $root 'Annex.exe'
$com = Join-Path $root 'Annex.com'
$currentSession = (Get-Process -Id $PID).SessionId

function Get-RepoAnnexState {
    $raw = @(Get-CimInstance Win32_Process -Filter "Name = 'Annex.exe'" -ErrorAction SilentlyContinue)
    return Split-AnnexProcesses -Processes $raw -ExePath $exe -CurrentSession $currentSession
}

if ($NoBuild) {
    if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw "Annex.exe is missing in $root. Run without -NoBuild first." }
    $state = Get-RepoAnnexState
    $launcherIds = @($state.Launchers | ForEach-Object { [int]$_.ProcessId })
    if ($launcherIds.Count -gt 0) {
        Stop-AnnexLaunchers -LauncherIds $launcherIds -ExePath $exe
        Start-Sleep -Milliseconds 350
    }
    if (-not $NoStart) {
        $newPid = Start-DetachedLauncher -ExePath $exe -WorkingDir $root -AllowReclaim:$AllowReclaim
        Write-Host "Started Annex launcher (PID $newPid); child session untouched"
    }
    return
}

$initial = Get-RepoAnnexState
if ($initial.OtherLocks.Count -gt 0) {
    $lockIds = ($initial.OtherLocks | ForEach-Object { [int]$_.ProcessId }) -join ', '
    throw "Cannot replace Annex.exe while another Annex command is running (PID $lockIds). Wait for it to finish or use -NoBuild."
}

$stageDir = Join-Path ([IO.Path]::GetTempPath()) ('annex-reload-stage-' + [guid]::NewGuid().ToString('N'))
$handoffDir = $null
$readyFile = $null
$goFile = $null
$doneFile = $null
$errFile = $null
$trampolinePid = 0
$trampolineArmed = $false
$agentsStopped = $false
$goSignaled = $false
try {
    & (Join-Path $PSScriptRoot 'build.ps1') -OutDir $stageDir
    $stagedExe = Join-Path $stageDir 'Annex.exe'
    $stagedCom = Join-Path $stageDir 'Annex.com'
    if (-not (Test-Path -LiteralPath $stagedExe -PathType Leaf)) { throw 'Build did not produce staged Annex.exe.' }

    $state = Get-RepoAnnexState
    if ($state.OtherLocks.Count -gt 0) {
        $lockIds = ($state.OtherLocks | ForEach-Object { [int]$_.ProcessId }) -join ', '
        throw "Cannot replace Annex.exe while another Annex command is running (PID $lockIds). Running processes were left untouched."
    }
    $launcherIds = @($state.Launchers | ForEach-Object { [int]$_.ProcessId })
    $agentIds = @($state.Agents | ForEach-Object { [int]$_.ProcessId })

    if ($agentIds.Count -gt 0) {
        if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Cannot stage child helper restart because Annex.exe is missing.' }
        $handoffDir = Join-Path ([IO.Path]::GetTempPath()) ('annex-reload-handoff-' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $handoffDir -Force | Out-Null
        $trampolineScript = Join-Path $handoffDir 'restart-agent.ps1'
        $readyFile = Join-Path $handoffDir 'ready'
        $goFile = Join-Path $handoffDir 'go'
        $doneFile = Join-Path $handoffDir 'done'
        $errFile = Join-Path $handoffDir 'error.txt'
        $trampolineBody = @'
param(
    [Parameter(Mandatory)][string]$ExePath,
    [Parameter(Mandatory)][string]$WorkingDir,
    [Parameter(Mandatory)][string]$ReadyFile,
    [Parameter(Mandatory)][string]$GoFile,
    [Parameter(Mandatory)][string]$DoneFile,
    [Parameter(Mandatory)][string]$ErrorFile,
    [int]$TimeoutSeconds = 30
)
$ErrorActionPreference = 'Stop'
try {
    [IO.File]::WriteAllText($ReadyFile, "$PID")
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    while (-not (Test-Path -LiteralPath $GoFile -PathType Leaf)) {
        if (-not (Test-Path -LiteralPath $ReadyFile -PathType Leaf)) { exit 0 }
        if ([DateTime]::UtcNow -ge $deadline) { throw 'Timed out waiting for reload signal.' }
        Start-Sleep -Milliseconds 50
    }
    $proc = Start-Process -FilePath $ExePath -ArgumentList '-agent' -WorkingDirectory $WorkingDir -WindowStyle Hidden -PassThru
    [IO.File]::WriteAllText($DoneFile, "$($proc.Id)")
}
catch {
    try { [IO.File]::WriteAllText($ErrorFile, $_.ToString()) } catch { }
    exit 1
}
'@
        [IO.File]::WriteAllText($trampolineScript, $trampolineBody, (New-Object Text.UTF8Encoding($false)))

        $psExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
        $execArgs = @(
            '-exec', '-d', '--',
            $psExe, '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
            '-File', $trampolineScript,
            '-ExePath', $exe,
            '-WorkingDir', $root,
            '-ReadyFile', $readyFile,
            '-GoFile', $goFile,
            '-DoneFile', $doneFile,
            '-ErrorFile', $errFile
        )
        if (Test-Path -LiteralPath $com -PathType Leaf) {
            & $com @execArgs
            $execExit = $LASTEXITCODE
        } else {
            $argLine = ($execArgs | ForEach-Object { Format-NativeArg $_ }) -join ' '
            $execProc = Start-Process -FilePath $exe -ArgumentList $argLine -Wait -PassThru -WindowStyle Hidden
            $execExit = if ($execProc) { $execProc.ExitCode } else { 1 }
        }
        if ($execExit -ne 0) {
            throw "Could not stage child helper reload via Annex -exec -d (exit code $execExit). Running processes were left untouched."
        }
        if (-not (Wait-FileCreated -Path $readyFile -ErrorPath $errFile -TimeoutMs 5000)) {
            throw 'Child session reload trampoline did not report ready in time. Running processes were left untouched.'
        }
        $trampolinePid = [int]([IO.File]::ReadAllText($readyFile).Trim())
        $trampolineProc = Get-Process -Id $trampolinePid -ErrorAction SilentlyContinue
        if (-not $trampolineProc -or $trampolineProc.SessionId -eq $currentSession) {
            throw 'Reload trampoline did not stay active inside the child session. Running processes were left untouched.'
        }
        $trampolineArmed = $true
    }

    $detachedAt = [DateTime]::MinValue
    if ($launcherIds.Count -gt 0) {
        Stop-AnnexLaunchers -LauncherIds $launcherIds -ExePath $exe
        $detachedAt = [DateTime]::UtcNow
    }

    if ($agentIds.Count -gt 0) {
        $agentsStopped = $true
        foreach ($id in $agentIds) { Stop-Process -Id $id -Force -ErrorAction SilentlyContinue }
        $leftAgents = @(Wait-ProcessIdsExit -Ids $agentIds -TimeoutMs 5000)
        if ($leftAgents.Count -gt 0) { throw "Child helper did not exit in time (PID $($leftAgents -join ', '))." }
    }

    Move-FileWithRetry -Source $stagedExe -Destination $exe
    if (Test-Path -LiteralPath $stagedCom -PathType Leaf) {
        Move-FileWithRetry -Source $stagedCom -Destination $com
    }
    Write-Host 'Installed updated Annex binaries'

    if ($trampolineArmed) {
        [IO.File]::WriteAllText($goFile, 'go')
        $goSignaled = $true
        if (-not (Wait-FileCreated -Path $doneFile -ErrorPath $errFile -TimeoutMs 5000)) {
            throw 'Child helper did not confirm restart in time.'
        }
        $newAgentPid = [IO.File]::ReadAllText($doneFile).Trim()
        Write-Host "Reloaded child helper (PID $newAgentPid) without signing out child session"
    }

    if (-not $NoStart) {
        if ($detachedAt -ne [DateTime]::MinValue) {
            $elapsedMs = ([DateTime]::UtcNow - $detachedAt).TotalMilliseconds
            if ($elapsedMs -lt 350) { Start-Sleep -Milliseconds ([int][Math]::Ceiling(350 - $elapsedMs)) }
        }
        $newPid = Start-DetachedLauncher -ExePath $exe -WorkingDir $root -AllowReclaim:$AllowReclaim
        Write-Host "Started Annex launcher (PID $newPid); child session preserved"
    }
}
finally {
    if ($trampolineArmed -and -not $goSignaled) {
        if ($agentsStopped -and $goFile) {
            try {
                [IO.File]::WriteAllText($goFile, 'go')
                [void](Wait-FileCreated -Path $doneFile -ErrorPath $errFile -TimeoutMs 3000)
            } catch { Write-Warning "Recovery restart of child helper failed: $_" }
        } elseif ($readyFile -and (Test-Path -LiteralPath $readyFile -PathType Leaf)) {
            Remove-Item -LiteralPath $readyFile -Force -ErrorAction SilentlyContinue
        }
    }
    if ($trampolinePid -gt 0) {
        [void](Wait-ProcessIdsExit -Ids @($trampolinePid) -TimeoutMs 2000)
    }
    if ($handoffDir -and (Test-Path -LiteralPath $handoffDir)) {
        Remove-Item -LiteralPath $handoffDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    if (Test-Path -LiteralPath $stageDir) {
        Remove-Item -LiteralPath $stageDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
