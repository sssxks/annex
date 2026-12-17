<#
.SYNOPSIS
  Sets up Annex: builds Annex.exe, applies the Windows desktop settings and registers the child helper.
.PARAMETER KeepRemoteDesktop
  Leave the Windows "Remote Desktop" inbound firewall rules alone. By default they are
  disabled, because Annex only needs RDP over loopback.
.PARAMETER RouteAudio
  Download NirSoft svcl and route the viewer's audio to the silent Steam Streaming Speakers,
  so child-desktop sound plays only on the client.
.PARAMETER InstallSunshine
  Also download the latest portable Sunshine into .\Sunshine (scripts\install-sunshine.ps1).
.PARAMETER HelperOnly
  Register just this folder's helper at sign-in for the current user.
.PARAMETER Admin
  Internal elevated step (firewall and Sunshine folder protection).
.NOTES
  Run from PowerShell in the repo root:
    powershell -ExecutionPolicy Bypass -File .\scripts\setup.ps1 -InstallSunshine
  Windows asks for administrator approval. Hosts are optional; an existing Sunshine config is kept.
#>
[CmdletBinding()]
param([switch]$KeepRemoteDesktop, [switch]$RouteAudio, [switch]$InstallSunshine,
    # Used by the installer: Annex.exe is prebuilt, and the installer makes its own shortcuts.
    [switch]$NoBuild, [switch]$NoShortcut, [switch]$Admin, [switch]$HelperOnly)
$ErrorActionPreference = 'Stop'

function Register-AnnexHelper {
    $scriptPath = Join-Path $PSScriptRoot 'annex-autostart.ps1'
    if (-not (Test-Path -LiteralPath $scriptPath -PathType Leaf)) { throw 'Missing annex-autostart.ps1' }
    $target = Join-Path ([Environment]::GetFolderPath('Startup')) 'annex-helper.cmd'
    Set-Content -LiteralPath $target -Value "@powershell -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$scriptPath`""
}

function Initialize-SunshineConfiguration {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$ComputerName)
    if (Test-Path -LiteralPath $Path) {
        Write-Host "Preserving existing Sunshine configuration: $Path"
        return
    }
    New-Item -ItemType Directory -Path (Split-Path $Path -Parent) -Force | Out-Null
    $config = "sunshine_name = $ComputerName-Annex`r`nport = 48989`r`ncapture = wgc`r`n"
    [IO.File]::WriteAllText($Path, $config, (New-Object Text.UTF8Encoding($false)))
}

if ($MyInvocation.InvocationName -eq '.') { return }

$root = Split-Path $PSScriptRoot -Parent
if ($HelperOnly) { Register-AnnexHelper; return }
if ($Admin) {
    Start-Transcript -LiteralPath (Join-Path $root 'setup-admin.log') -Force | Out-Null
    $sunshineDir = Join-Path $root 'Sunshine'
    $sunshineExe = Join-Path $sunshineDir 'Sunshine\sunshine.exe'
    try {
        # RDP stays loopback-only: loopback traffic bypasses the firewall, so disabling the
        # inbound Remote Desktop rules keeps RDP closed to the network.
        if (-not $KeepRemoteDesktop) {
            Get-NetFirewallRule -Group '@FirewallAPI.dll,-28752' -ErrorAction SilentlyContinue | Disable-NetFirewallRule
            Write-Host 'Remote Desktop inbound firewall rules disabled (RDP is loopback-only)'
        }

        if (Test-Path -LiteralPath $sunshineExe) {
            # Write the starting config before locking the folder; an existing config is kept.
            Initialize-SunshineConfiguration -Path (Join-Path $sunshineDir 'Sunshine\config\sunshine.conf') -ComputerName $env:COMPUTERNAME

            # The child host runs elevated only when users cannot change its files (see ElevationPolicy.cs).
            & icacls $sunshineDir /setowner '*S-1-5-32-544' /T /C /Q | Out-Null
            if ($LASTEXITCODE -ne 0) { throw 'Taking ownership of the Sunshine folder failed.' }
            & icacls $sunshineDir /inheritance:r /grant:r '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F' "${env:USERDOMAIN}\${env:USERNAME}:(OI)(CI)RX" /C /Q | Out-Null
            if ($LASTEXITCODE -ne 0) { throw 'Locking down the Sunshine folder failed.' }
            & icacls "$sunshineDir\*" /reset /T /C /Q | Out-Null
            if ($LASTEXITCODE -ne 0) { throw 'Resetting Sunshine file permissions failed.' }
            Write-Host 'Sunshine folder is admin-write only'

            Get-NetFirewallRule -DisplayName 'ChildStream Sunshine' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
            $ownRules = Get-NetFirewallRule -DisplayName 'Annex Sunshine' -ErrorAction SilentlyContinue |
                Where-Object { $p = ($_ | Get-NetFirewallApplicationFilter).Program; $p -and $p.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase) }
            if (-not ($ownRules | Where-Object { ($_ | Get-NetFirewallApplicationFilter).Program -eq $sunshineExe })) {
                New-NetFirewallRule -DisplayName 'Annex Sunshine' -Direction Inbound -Program $sunshineExe -Action Allow -Profile Any | Out-Null
            }
        }

        $common = [Environment]::GetFolderPath('CommonStartup')
        foreach ($old in 'childstream-sunshine.cmd', 'annex-sunshine.cmd') { Remove-Item -LiteralPath (Join-Path $common $old) -ErrorAction SilentlyContinue }
    }
    catch { Write-Error $_; Stop-Transcript | Out-Null; exit 1 }
    finally { Stop-Transcript -ErrorAction SilentlyContinue | Out-Null }
    exit 0
}

$launcher = Join-Path $root 'Annex.exe'
if (-not ($NoBuild -and (Test-Path -LiteralPath $launcher -PathType Leaf))) { & (Join-Path $PSScriptRoot 'build.ps1') }
if (-not (Test-Path -LiteralPath $launcher -PathType Leaf)) { throw 'Annex.exe is missing after build.' }

# Remember the Windows settings as they were before Annex, so uninstall.ps1 can put them back. Each value is
# recorded once: a value already in setup-state.json (including settings recorded by Troubleshoot) is kept.
$statePath = Join-Path $root 'setup-state.json'
try {
    $state = if (Test-Path -LiteralPath $statePath) { Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json } else { New-Object psobject }
    $ts = 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server'
    $original = [ordered]@{
        fDenyTSConnections = { (Get-ItemProperty $ts -ErrorAction SilentlyContinue).fDenyTSConnections }
        DWMFRAMEINTERVAL = { (Get-ItemProperty "$ts\WinStations" -ErrorAction SilentlyContinue).DWMFRAMEINTERVAL }
        SuppressWhenMinimized = { (Get-ItemProperty 'HKCU:\Software\Microsoft\Terminal Server Client' -ErrorAction SilentlyContinue).RemoteDesktop_SuppressWhenMinimized }
        ChildSessions = {
            Add-Type -Namespace AnnexSetup -Name Wts -MemberDefinition '[DllImport("wtsapi32.dll")] public static extern bool WTSIsChildSessionsEnabled(out bool enabled);'
            $enabled = $false; [void][AnnexSetup.Wts]::WTSIsChildSessionsEnabled([ref]$enabled); $enabled
        }
        RemoteDesktopRulesEnabled = { ,@(Get-NetFirewallRule -Group '@FirewallAPI.dll,-28752' -ErrorAction SilentlyContinue | Where-Object Enabled -eq 'True' | ForEach-Object Name) }
        bEnumerateHWBeforeSW = { (Get-ItemProperty 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services' -ErrorAction SilentlyContinue).bEnumerateHWBeforeSW }
    }
    $changed = $false
    foreach ($name in $original.Keys) {
        if ($state.PSObject.Properties.Name -contains $name) { continue }
        # One unreadable setting must not cost the others their record.
        try { $value = & $original[$name] } catch { Write-Warning "Could not record the original ${name}: $_"; continue }
        $state | Add-Member -NotePropertyName $name -NotePropertyValue $value; $changed = $true
    }
    if ($changed) { $state | ConvertTo-Json | Set-Content -LiteralPath $statePath }
} catch { Write-Warning "Could not record the original Windows settings: $_" }
$process = Start-Process -FilePath $launcher -ArgumentList '-setup' -WorkingDirectory $root -Wait -PassThru -WindowStyle Hidden
if ($process.ExitCode -ne 0) { throw "Desktop setup failed (exit code $($process.ExitCode))." }

if ($InstallSunshine) {
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'install-sunshine.ps1') -SkipAdmin
    if ($LASTEXITCODE -ne 0) { Write-Warning 'Sunshine was not installed; Annex works without it. Use Install > Sunshine in the app later.' }
}

# Firewall, Sunshine folder protection (admin)
$adminArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-Admin')
if ($KeepRemoteDesktop) { $adminArgs += '-KeepRemoteDesktop' }
$admin = Start-Process -FilePath 'powershell.exe' -ArgumentList $adminArgs -Verb RunAs -Wait -PassThru -WindowStyle Hidden
if ($admin.ExitCode -ne 0) { throw "Firewall/Sunshine protection step failed (exit code $($admin.ExitCode)). See setup-admin.log." }

# Child helper: a per-user Startup hook runs scripts\annex-autostart.ps1 at every logon.
# Written from here rather than by Annex.exe, so the executable never registers itself.
$startup = [Environment]::GetFolderPath('Startup')
foreach ($old in 'Annex helper.lnk', 'ChildStream helper.lnk') { Remove-Item -LiteralPath (Join-Path $startup $old) -ErrorAction SilentlyContinue }
Register-AnnexHelper
Write-Host 'Child helper registered (Startup\annex-helper.cmd)'

# Desktop shortcut
$ws = New-Object -ComObject WScript.Shell
$oldLnk = Join-Path ([Environment]::GetFolderPath('Desktop')) 'Child Session.lnk'
if ((Test-Path -LiteralPath $oldLnk) -and $ws.CreateShortcut($oldLnk).TargetPath -like '*\ChildStream.exe') { Remove-Item -LiteralPath $oldLnk }
if (-not $NoShortcut) {
    $lnk = $ws.CreateShortcut((Join-Path ([Environment]::GetFolderPath('Desktop')) 'Annex.lnk'))
    $lnk.TargetPath = $launcher
    $lnk.WorkingDirectory = $root
    $lnk.Description = 'Second desktop for game streaming'
    $lnk.Save()
}

if ($RouteAudio) {
    # Route the viewer to the silent "Steam Streaming Speakers" so audio plays only on the client.
    $svcl = "$root\tools\svcl.exe"
    if (-not (Test-Path $svcl)) {
        New-Item -ItemType Directory -Path "$root\tools" -Force | Out-Null
        Invoke-WebRequest 'https://www.nirsoft.net/utils/svcl-x64.zip' -OutFile "$root\tools\svcl.zip" -UseBasicParsing
        Expand-Archive "$root\tools\svcl.zip" "$root\tools" -Force
        Remove-Item "$root\tools\svcl.zip"
    }
    $csv = Join-Path $env:TEMP 'annex-audio.csv'
    & $svcl /scomma $csv /Columns 'Type,Direction,Device Name'
    $hasSteamSpeakers = (Test-Path $csv) -and (Import-Csv $csv | Where-Object { $_.Type -eq 'Device' -and $_.Direction -eq 'Render' -and $_.'Device Name' -eq 'Steam Streaming Speakers' })
    Remove-Item $csv -ErrorAction SilentlyContinue
    if ($hasSteamSpeakers) {
        & $svcl /SetAppDefault 'Steam Streaming Speakers\Device\Speakers\Render' all 'Annex.exe'
        Write-Host 'Annex audio routed to Steam Streaming Speakers (client only)'
    } else {
        Write-Warning 'Steam Streaming Speakers not found (install Steam or the Sunshine Steam audio driver); Annex audio will also play on host speakers.'
    }
}

Write-Host 'Annex setup complete. Launch "Annex" from the desktop. Install a streaming host separately when needed.'
