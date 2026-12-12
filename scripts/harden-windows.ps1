# Windows settings that keep the recorder PC from interrupting a recording
# and make it reachable for remote maintenance. Needs administrator rights.
# Safe to run again: it only sets values, and writes what it did to
# C:\ProgramData\SoundRecorder\hardening-log.txt.
#
# What it sets:
#   1. Windows Update stays automatic, but installs on Tuesdays at 03:00,
#      never restarts by itself while someone is signed in (the booth user
#      always is), and has the widest "active hours" Windows allows
#      (06:00 to midnight).
#   2. The PC's power button and the keyboard sleep key do nothing on a
#      short press, so nobody can put the PC to sleep by accident.
#   3. The booth screen never turns off.
#   4. Remote Desktop is turned on, but the firewall only lets it in from
#      Tailscale addresses, never from the local network or the internet.
#
# Optional extras, off unless asked for:
#   -NoDriverUpdates   stop Windows Update installing drivers (a driver
#                      update can reset the audio during a recording)
#   -HideSleep         take "Sleep" out of the Start menu power menu
#   -NoFastStartup     turn off hibernate and fast startup
#
#   -DryRun            show what would be set, change nothing
param(
    [switch]$DryRun,
    [switch]$NoDriverUpdates,
    [switch]$HideSleep,
    [switch]$NoFastStartup
)

$ErrorActionPreference = 'Stop'
$logDir  = Join-Path $env:ProgramData 'SoundRecorder'
$logFile = Join-Path $logDir 'hardening-log.txt'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null

function Note([string]$message) {
    $message
    Add-Content -LiteralPath $logFile -Value "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')  $message"
}

# Sets one registry value and says what it was before.
function Set-Reg([string]$path, [string]$name, $value, [string]$type = 'DWord') {
    $old = (Get-ItemProperty -Path $path -Name $name -ErrorAction SilentlyContinue).$name
    if ($null -eq $old) { $old = '(not set)' }
    if ($DryRun) { Note "WOULD SET $path\$name = $value (now $old)"; return }
    if (-not (Test-Path $path)) { New-Item -Path $path -Force | Out-Null }
    Set-ItemProperty -Path $path -Name $name -Value $value -Type $type
    Note "set $path\$name = $value (was $old)"
}

# Runs one powercfg command and stops the script if it fails.
function Set-Power([string[]]$powerArgs, [string]$what) {
    if ($DryRun) { Note "WOULD RUN powercfg $($powerArgs -join ' ')  ($what)"; return }
    & powercfg.exe @powerArgs
    if ($LASTEXITCODE -ne 0) { throw "powercfg $($powerArgs -join ' ') failed (exit $LASTEXITCODE)" }
    Note "powercfg $($powerArgs -join ' ')  ($what)"
}

try {
    $admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
             ).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $admin -and -not $DryRun) { throw 'This script needs to be run as administrator.' }

    Note "---- harden-windows.ps1 started$(if ($DryRun) { ' (dry run)' }) ----"

    # 1. Windows Update: automatic, but no surprise restarts.
    $wu = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'
    Set-Reg "$wu\AU" 'NoAutoUpdate' 0
    Set-Reg "$wu\AU" 'AUOptions' 4                      # download and install on a schedule
    Set-Reg "$wu\AU" 'ScheduledInstallDay' 3            # 3 = Tuesday
    Set-Reg "$wu\AU" 'ScheduledInstallTime' 3           # 03:00
    Set-Reg "$wu\AU" 'NoAutoRebootWithLoggedOnUsers' 1
    Set-Reg $wu 'SetActiveHours' 1
    Set-Reg $wu 'ActiveHoursStart' 6
    Set-Reg $wu 'ActiveHoursEnd' 0                      # midnight: 18 hours, the most allowed
    if ($NoDriverUpdates) { Set-Reg $wu 'ExcludeWUDriversInQualityUpdate' 1 }

    # 2. Power button and sleep key: do nothing (0) on mains power.
    Set-Power @('/setacvalueindex', 'SCHEME_CURRENT', 'SUB_BUTTONS', 'PBUTTONACTION', '0') 'power button does nothing'
    Set-Power @('/setacvalueindex', 'SCHEME_CURRENT', 'SUB_BUTTONS', 'SBUTTONACTION', '0') 'sleep key does nothing'

    # 3. Booth screen never turns off on mains power.
    Set-Power @('/change', 'monitor-timeout-ac', '0') 'screen stays on'
    Set-Power @('/setactive', 'SCHEME_CURRENT') 'apply the power settings'

    if ($HideSleep) {
        Set-Reg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Explorer' 'ShowSleepOption' 0
    }
    if ($NoFastStartup) { Set-Power @('/h', 'off') 'hibernate and fast startup off' }

    # 4. Remote Desktop: on, sign-in checked before the screen is shown (NLA),
    #    and reachable from Tailscale addresses only.
    $ts = 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server'
    Set-Reg "$ts\WinStations\RDP-Tcp" 'UserAuthentication' 1
    $tailscale = @('100.64.0.0/10', 'fd7a:115c:a1e0::/48')
    $rules = @(Get-NetFirewallRule -Group '@FirewallAPI.dll,-28752' -ErrorAction SilentlyContinue)
    if ($rules.Count -eq 0) { throw 'Could not find the Windows firewall rules for Remote Desktop.' }
    if ($DryRun) {
        Note "WOULD LIMIT $($rules.Count) Remote Desktop firewall rules to $($tailscale -join ', ') and enable them"
    }
    else {
        # Narrow the firewall first, then switch Remote Desktop on, so it is
        # never open to the local network even for a moment.
        $rules | Set-NetFirewallRule -RemoteAddress $tailscale -Enabled True
        Note "limited $($rules.Count) Remote Desktop firewall rules to $($tailscale -join ', ') and enabled them"
    }
    # Switch it on the way the Settings app does. Writing the registry value
    # alone is not enough: the service does not start listening until told.
    $rd = Get-CimInstance -Namespace root\cimv2\TerminalServices -ClassName Win32_TerminalServiceSetting
    if ($DryRun) { Note "WOULD TURN ON Remote Desktop (AllowTSConnections now $($rd.AllowTSConnections))" }
    else {
        $r = $rd | Invoke-CimMethod -MethodName SetAllowTSConnections -Arguments @{ AllowTSConnections = [uint32]1; ModifyFirewallException = [uint32]0 }
        if ($r.ReturnValue -ne 0) { throw "Turning on Remote Desktop failed (code $($r.ReturnValue))." }
        Note "turned on Remote Desktop (was $($rd.AllowTSConnections))"
        # The call above must not have widened the firewall rules again.
        $rules | Set-NetFirewallRule -RemoteAddress $tailscale -Enabled True
    }

    Note 'RESULT: OK'
}
catch {
    Note "RESULT: FAILED - $_"
}
