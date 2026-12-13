<#
.SYNOPSIS
  Removes what Annex setup added: signs out the Annex desktop, removes the helper hook, shortcut,
  firewall rule and user data, unlocks the Sunshine folder, and restores the Windows settings that
  setup recorded in setup-state.json. Used by the installer's uninstaller; also runnable by hand.
.PARAMETER Admin
  Internal elevated step (firewall rule removal, Sunshine unlock, setup-state.json restore).
.NOTES
  powershell -ExecutionPolicy Bypass -File .\scripts\uninstall.ps1
  One administrator prompt. Files in the Annex folder are left for the uninstaller (or you) to delete.
#>
[CmdletBinding()]
param([switch]$Admin)

# setup.ps1 -RouteAudio gives this Annex.exe its own default output device. Windows keeps that per program
# path; svcl can only reset it while the program runs, so uninstall removes the stored entry directly.
function Remove-AnnexAudioRouting {
    param([Parameter(Mandatory)][string]$Launcher, [string]$Store = 'HKCU:\Software\Microsoft\Multimedia\Audio\DefaultEndpoint')
    if (-not (Test-Path -LiteralPath $Store)) { return 0 }
    # Entries name the program by device path (\Device\HarddiskVolumeN\...), so compare without the drive.
    $suffix = [IO.Path]::GetFullPath($Launcher).Substring(2)
    $removed = 0
    foreach ($entry in @(Get-ChildItem -LiteralPath $Store)) {
        $program = $entry.GetValue('')
        if ($program -is [string] -and $program.StartsWith('\Device\', [StringComparison]::OrdinalIgnoreCase) -and $program.EndsWith($suffix, [StringComparison]::OrdinalIgnoreCase)) {
            Remove-Item -LiteralPath $entry.PSPath -Recurse -Force; $removed++
        }
    }
    return $removed
}

if ($MyInvocation.InvocationName -eq '.') { return }

$root = Split-Path $PSScriptRoot -Parent
if ($Admin) {
    $ErrorActionPreference = 'Stop'
    Start-Transcript -LiteralPath (Join-Path $root 'setup-admin.log') -Force | Out-Null
    $sunshineDir = Join-Path $root 'Sunshine'
    try {
        Get-NetFirewallRule -DisplayName 'Annex Sunshine' -ErrorAction SilentlyContinue |
            Where-Object { $p = ($_ | Get-NetFirewallApplicationFilter).Program; $p -and $p.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase) } |
            Remove-NetFirewallRule
        if (Test-Path -LiteralPath $sunshineDir) {
            & takeown /F $sunshineDir /R /D Y | Out-Null
            & icacls $sunshineDir /reset /T /C /Q | Out-Null
            & icacls $sunshineDir /grant "${env:USERDOMAIN}\${env:USERNAME}:(OI)(CI)F" /T /C /Q | Out-Null
            Write-Host 'Sunshine folder unlocked'
        }
        $statePath = Join-Path $root 'setup-state.json'
        if (Test-Path -LiteralPath $statePath) {
            $state = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json
            if ($null -eq $state) { throw 'setup-state.json is empty.' }
            $failed = New-Object 'Collections.Generic.List[string]'
            function Restore([string]$what, [scriptblock]$step) { try { & $step } catch { Write-Warning "Could not restore ${what}: $_"; $failed.Add($what) } }
            function Set-Dword([string]$key, [string]$name, $value) {
                if (-not (Test-Path -LiteralPath $key)) { New-Item -Path $key -Force | Out-Null }
                Set-ItemProperty -LiteralPath $key -Name $name -Value ([int]$value) -Type DWord
            }
            $ts = 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server'
            Restore 'fDenyTSConnections' { if ($null -ne $state.fDenyTSConnections) { Set-Dword $ts fDenyTSConnections $state.fDenyTSConnections } }
            Restore 'DWMFRAMEINTERVAL' {
                if ($null -ne $state.DWMFRAMEINTERVAL) { Set-Dword "$ts\WinStations" DWMFRAMEINTERVAL $state.DWMFRAMEINTERVAL }
                else { Remove-ItemProperty "$ts\WinStations" -Name DWMFRAMEINTERVAL -ErrorAction SilentlyContinue }
            }
            Restore 'bEnumerateHWBeforeSW' {
                if ($state.PSObject.Properties.Name -contains 'bEnumerateHWBeforeSW') {
                    $policy = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services'
                    if ($null -ne $state.bEnumerateHWBeforeSW) { Set-Dword $policy bEnumerateHWBeforeSW $state.bEnumerateHWBeforeSW }
                    else { Remove-ItemProperty $policy -Name bEnumerateHWBeforeSW -ErrorAction SilentlyContinue }
                }
            }
            Restore 'SuppressWhenMinimized' {
                $client = 'HKCU:\Software\Microsoft\Terminal Server Client'
                if ($null -ne $state.SuppressWhenMinimized) { Set-Dword $client RemoteDesktop_SuppressWhenMinimized $state.SuppressWhenMinimized }
                else { Remove-ItemProperty $client -Name RemoteDesktop_SuppressWhenMinimized -ErrorAction SilentlyContinue }
            }
            Restore 'Remote Desktop firewall rules' {
                $rdpRules = @(Get-NetFirewallRule -Group '@FirewallAPI.dll,-28752' -ErrorAction SilentlyContinue | ForEach-Object Name)
                foreach ($name in @($state.RemoteDesktopRulesEnabled)) { if ($name -and $rdpRules -contains $name) { Enable-NetFirewallRule -Name $name -ErrorAction SilentlyContinue } }
            }
            Restore 'ChildSessions' {
                Add-Type -Namespace AnnexUninstall -Name Wts -MemberDefinition '[DllImport("wtsapi32.dll")] public static extern bool WTSEnableChildSessions(bool enable);'
                [void][AnnexUninstall.Wts]::WTSEnableChildSessions([bool]$state.ChildSessions)
            }
            if ($failed.Count -gt 0) { Write-Warning ('Not restored: ' + ($failed -join ', ')); exit 1 }
            Write-Host 'Windows settings restored to their state before Annex'
        } else { Write-Host 'No setup-state.json: Windows settings left as they are' }
    }
    catch { Write-Error $_; Stop-Transcript | Out-Null; exit 1 }
    finally { Stop-Transcript -ErrorAction SilentlyContinue | Out-Null }
    exit 0
}

$ErrorActionPreference = 'Continue'
$me = (Get-Process -Id $PID).SessionId

# Sign out this user's Annex desktop (the child session Windows reports, never another session of this user)
# and close Annex, so no file stays in use.
try {
    Add-Type -Namespace AnnexUninstall -Name Child -MemberDefinition '[DllImport("wtsapi32.dll", SetLastError = true)] public static extern bool WTSGetChildSessionId(out uint sessionId);'
    $child = [uint32]0
    if ([AnnexUninstall.Child]::WTSGetChildSessionId([ref]$child) -and $child -ne 0 -and $child -ne [uint32]::MaxValue -and $child -ne $me) {
        Write-Host "Signing out the Annex desktop (session $child)"; logoff $child
    }
} catch { Write-Warning "Could not sign out the Annex desktop: $_" }
# Audio routing (setup -RouteAudio): svcl resets it only while this Annex.exe runs, so do it before closing it.
$svcl = Join-Path $root 'tools\svcl.exe'
if ((Test-Path -LiteralPath $svcl) -and (Get-Process Annex -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq (Join-Path $root 'Annex.exe') })) {
    try { & $svcl /SetAppDefault DefaultRenderDevice all (Join-Path $root 'Annex.exe') } catch { Write-Warning "Could not reset the Annex audio routing: $_" }
}
Get-Process Annex -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($root + '\',[StringComparison]::OrdinalIgnoreCase) } | Stop-Process -Force
Start-Sleep -Seconds 2

try {
    if ((Remove-AnnexAudioRouting -Launcher (Join-Path $root 'Annex.exe')) -gt 0) { Write-Host 'Annex audio routing removed' }
} catch { Write-Warning "Could not remove the Annex audio routing: $_" }

$startup = [Environment]::GetFolderPath('Startup')
$desktop = [Environment]::GetFolderPath('Desktop')
foreach ($item in (Join-Path $startup 'annex-helper.cmd'), (Join-Path $desktop 'Annex.lnk'), (Join-Path $env:LOCALAPPDATA 'Annex')) {
    if (Test-Path -LiteralPath $item) { Remove-Item -LiteralPath $item -Recurse -Force -ErrorAction SilentlyContinue }
}

$admin = Start-Process powershell.exe -Verb RunAs -Wait -PassThru -WindowStyle Hidden -ArgumentList @(
    '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-Admin')
if ($admin.ExitCode -ne 0) { Write-Warning "The administrator part did not finish (exit $($admin.ExitCode)). See setup-admin.log." }
Write-Host 'Annex setup removed.'
