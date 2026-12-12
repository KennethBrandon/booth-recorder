# Installs or updates the Booth Recorder Windows service (service name SoundRecorder), safely.
# Must run as administrator.
#
# What it does on an update:
#   1. Asks the running recorder whether it is recording, or whether a
#      schedule slot starts within 15 minutes. If so it refuses (use -Force
#      to install anyway). If the recorder does not answer at all it carries
#      on: that is when a repair is needed.
#   2. Keeps the installed version in "<install folder>.previous"
#      (C:\Program Files\SoundRecorder.previous), replacing an older copy.
#   3. Stops the service, copies the new build in, starts it, and waits up
#      to 30 s for it to answer on /api/status.
#   4. If the new version does not answer, it puts the kept version back,
#      starts that and checks it answers ("RESULT: ROLLED BACK - ...").
#
# It never touches recordings (C:\Recordings) or the settings, schedule and
# logs in C:\ProgramData\SoundRecorder, apart from adding to install-log.txt.
#
#   -Source       folder holding the published build (the "publish" folder)
#   -Rollback     put the kept previous version back instead (no -Source)
#   -Force        install even while recording or just before a slot
#   -LogPath      optional file to write a transcript of what happened
#
# For testing against a throwaway copy (defaults are the real recorder):
#   -ServiceName, -InstallDir, -Url, -InstallLog, -HealthTimeoutSec,
#   -SkipPowerSettings (leave Windows power settings alone)
param(
    [string]$Source,
    [string]$LogPath,
    [switch]$Force,
    [switch]$Rollback,
    [string]$ServiceName = 'SoundRecorder',
    [string]$InstallDir = 'C:\Program Files\SoundRecorder',
    [string]$Url = 'http://127.0.0.1:8080',
    [string]$InstallLog = 'C:\ProgramData\SoundRecorder\install-log.txt',
    [int]$HealthTimeoutSec = 30,
    [int]$GuardMinutes = 15,
    [switch]$SkipPowerSettings
)

$ErrorActionPreference = 'Stop'
$name = $ServiceName
$dest = $InstallDir.TrimEnd('\')
$prev = "$dest.previous"
$Url = $Url.TrimEnd('/')
$script:result = $null

function Write-Log([string]$text) {
    $line = '{0}  {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $text
    Write-Host $line
    try {
        $dir = Split-Path -Parent $InstallLog
        if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
        Add-Content -Path $InstallLog -Value $line -Encoding UTF8
    } catch { Write-Host "(could not write to $InstallLog : $_)" }
}

# Asks the recorder a question. Returns @{ Ok; Locked; Data; Error }.
# Locked = the recorder answered but wants a password.
function Get-Api([string]$path) {
    try {
        $data = Invoke-RestMethod -Uri "$Url$path" -TimeoutSec 4 -UseBasicParsing
        return @{ Ok = $true; Locked = $false; Data = $data; Error = $null }
    } catch {
        $code = $null
        if ($_.Exception.Response) { $code = [int]$_.Exception.Response.StatusCode }
        $locked = ($code -eq 401 -or $code -eq 403)
        return @{ Ok = $false; Locked = $locked; Data = $null; Error = $_.Exception.Message }
    }
}

# True if the recorder's status page answers properly.
function Test-Answers {
    $r = Get-Api '/api/status'
    if ($r.Ok) { return ($r.Data -and $r.Data.state) }
    return $r.Locked   # it answered, it just wants a password
}

# Waits for the service to be Running and answering, then checks again 3 s
# later (catches a version that answers once and then falls over).
function Wait-Healthy([int]$seconds) {
    $until = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $until) {
        $svc = Get-Service -Name $name -ErrorAction SilentlyContinue
        if ($svc -and $svc.Status -eq 'Running' -and (Test-Answers)) {
            Start-Sleep -Seconds 3
            $svc = Get-Service -Name $name -ErrorAction SilentlyContinue
            if ($svc -and $svc.Status -eq 'Running' -and (Test-Answers)) { return $true }
        }
        Start-Sleep -Seconds 1
    }
    return $false
}

# The next start of each enabled slot, in this PC's local time.
function Get-SlotStarts($slots, [datetime]$now) {
    foreach ($s in $slots) {
        if (-not $s.enabled -or -not $s.start) { continue }
        $t = [datetime]::MinValue
        if (-not [datetime]::TryParseExact($s.start, 'HH:mm', [Globalization.CultureInfo]::InvariantCulture, 'None', [ref]$t)) { continue }
        foreach ($add in 0, 1) {
            $d = $now.Date.AddDays($add)
            if ($d.DayOfWeek.ToString() -ne $s.day) { continue }
            if (-not $s.repeat -and $s.onceDate -and $s.onceDate -ne $d.ToString('yyyy-MM-dd')) { continue }
            $d.Add($t.TimeOfDay)
        }
    }
}

# Returns a reason to refuse, or $null if it is fine to go ahead.
# Also sets $script:wasHealthy.
function Get-RefusalReason {
    $script:wasHealthy = $false
    $st = Get-Api '/api/status'
    if (-not $st.Ok) {
        if ($st.Locked) {
            $script:wasHealthy = $true
            return 'the recorder asks for a password, so this script cannot tell whether it is recording'
        }
        Write-Log "The recorder is not answering ($($st.Error)). Carrying on: this may be a repair."
        return $null
    }
    $script:wasHealthy = [bool]$st.Data.state
    Write-Log "The recorder answers: state '$($st.Data.state)'."
    if ($st.Data.state -eq 'recording') {
        return "a recording is running ($($st.Data.file))"
    }
    $sc = Get-Api '/api/schedule'
    if (-not $sc.Ok) {
        Write-Log "WARNING: could not read the schedule ($($sc.Error)). Carrying on."
        return $null
    }
    if ($sc.Data.status -and @($sc.Data.status.activeSlots).Count -gt 0) {
        return 'a scheduled slot covers this moment'
    }
    $now = Get-Date
    foreach ($start in (Get-SlotStarts $sc.Data.slots $now)) {
        $mins = ($start - $now).TotalMinutes
        if ($mins -ge 0 -and $mins -le $GuardMinutes) {
            return ('a scheduled recording starts at {0:HH:mm}, in {1:N0} minutes' -f $start, [math]::Ceiling($mins))
        }
    }
    return $null
}

function Stop-Recorder {
    $svc = Get-Service -Name $name -ErrorAction SilentlyContinue
    if (-not $svc) { return }
    if ($svc.Status -ne 'Stopped') {
        Write-Log "Stopping service $name."
        Stop-Service -Name $name -Force
        $svc.WaitForStatus('Stopped', '00:00:30')
    }
}

function Set-RestartOnFailure([bool]$on) {
    if ($on) {
        # If the service ever crashes, Windows restarts it: after 5 s, 5 s, then every 30 s.
        sc.exe failure $name reset= 86400 actions= restart/5000/restart/5000/restart/30000 | Out-Null
        sc.exe failureflag $name 1 | Out-Null
    } else {
        # Off while files are swapped, so a crashing build is not restarted mid-copy.
        sc.exe failure $name reset= 0 actions= '""' | Out-Null
    }
}

function Copy-Folder([string]$from, [string]$to) {
    New-Item -ItemType Directory -Force -Path $to | Out-Null
    robocopy $from $to /MIR /R:10 /W:3 /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "copying $from to $to failed (robocopy exit $LASTEXITCODE)" }
}

# Puts the kept version back and checks it answers. Returns $true if it does.
function Restore-Previous {
    Write-Log "Putting the previous version back from $prev."
    Set-RestartOnFailure $false
    Stop-Recorder
    Copy-Folder $prev $dest
    Stop-Recorder   # in case Windows restarted the bad one during the copy
    Set-RestartOnFailure $true
    try { Start-Service -Name $name } catch { Write-Log "Starting the previous version failed: $($_.Exception.Message)" }
    if (Wait-Healthy $HealthTimeoutSec) {
        Write-Log 'The previous version is running and answering.'
        return $true
    }
    Write-Log '!!! THE PREVIOUS VERSION DOES NOT ANSWER EITHER. THE RECORDER IS NOT WORKING. !!!'
    return $false
}

function Invoke-Install {
    Write-Log ('---- ' + $(if ($Rollback) { 'Rollback' } else { "Update from $Source" }) + " (service $name, folder $dest)")

    if (-not $Rollback) {
        if (-not $Source) { throw 'no -Source folder given' }
        $srcFull = (Resolve-Path $Source).Path.TrimEnd('\')
        if ($srcFull -eq $dest -or $srcFull -eq $prev) { throw "the source folder cannot be $srcFull itself" }
        if (-not (Test-Path (Join-Path $srcFull 'SoundRecorder.exe'))) {
            throw "$srcFull has no SoundRecorder.exe, so it does not look like a build"
        }
    } elseif (-not (Test-Path (Join-Path $prev 'SoundRecorder.exe'))) {
        throw "there is no kept previous version in $prev"
    }

    $reason = Get-RefusalReason
    if ($reason) {
        if (-not $Force) {
            $script:result = "RESULT: REFUSED - not installing because $reason. Try again later, or use -Force."
            return
        }
        Write-Log "Going ahead anyway (-Force), although $reason."
    }

    $svc = Get-Service -Name $name -ErrorAction SilentlyContinue

    if ($Rollback) {
        if (-not $svc) { throw "service $name is not installed" }
        if (Restore-Previous) { $script:result = 'RESULT: OK - the previous version is back and answering.' }
        else { $script:result = 'RESULT: FAILED - the previous version was put back but does not answer. THE RECORDER IS NOT WORKING.' }
        return
    }

    # Keep what is installed now, but only if it was working (or nothing is kept yet):
    # a broken install must never replace a good kept copy.
    $canRollBack = $false
    if (Test-Path (Join-Path $dest 'SoundRecorder.exe')) {
        if ($script:wasHealthy -or -not (Test-Path (Join-Path $prev 'SoundRecorder.exe'))) {
            Write-Log "Keeping the installed version in $prev."
            Copy-Folder $dest $prev
        } else {
            Write-Log "The installed version was not answering, so the older kept copy in $prev is left as it is."
        }
    }
    $canRollBack = Test-Path (Join-Path $prev 'SoundRecorder.exe')

    if ($svc) { Set-RestartOnFailure $false }
    Stop-Recorder
    Write-Log "Copying the new build into $dest."
    Copy-Folder $srcFull $dest

    if (-not $svc) {
        Write-Log "Creating service $name."
        New-Service -Name $name `
            -BinaryPathName "`"$dest\SoundRecorder.exe`"" `
            -DisplayName 'Booth Recorder' `
            -Description 'Records audio from the M-Track and serves the recorder web page.' `
            -StartupType Automatic | Out-Null
    }
    else {
        # The name shown in Windows' Services list (it was "Sound Recorder"
        # before the rename). The service's own name stays SoundRecorder.
        Set-Service -Name $name -DisplayName 'Booth Recorder'
    }
    Set-RestartOnFailure $true

    if (-not $SkipPowerSettings) {
        # Keep the PC and the M-Track awake on mains power: never sleep (the web
        # page must stay reachable), never cut power to idle USB devices, never
        # spin down the disk. The display may still turn off.
        powercfg /change standby-timeout-ac 0
        powercfg /change disk-timeout-ac 0
        powercfg /setacvalueindex SCHEME_CURRENT 2a737441-1930-4402-8d77-b2bebba308a3 48e6b7a6-50f5-4782-a5d4-53bb8f07e226 0
        powercfg /setactive SCHEME_CURRENT
        # A failure here must not stop the install: the service still has to start.
        if ($LASTEXITCODE -ne 0) { Write-Log "WARNING: power settings were not applied (powercfg exit $LASTEXITCODE)" }
    }

    Write-Log 'Starting the new version.'
    $why = $null
    try { Start-Service -Name $name } catch { $why = "it would not start ($($_.Exception.Message))" }
    if (-not $why -and -not (Wait-Healthy $HealthTimeoutSec)) {
        $why = "it did not answer on $Url/api/status within $HealthTimeoutSec seconds"
    }

    if (-not $why) {
        Write-Log 'The new version is running and answering.'
        Get-CimInstance Win32_Service -Filter "Name='$name'" |
            Format-List Name, State, StartMode, StartName, PathName | Out-String | Write-Host
        $script:result = 'RESULT: OK'
        return
    }

    Write-Log "The new version failed: $why."
    if (-not $canRollBack) {
        Stop-Recorder
        $script:result = "RESULT: FAILED - the new version failed ($why) and there is no previous version to go back to. THE RECORDER IS NOT WORKING."
        return
    }
    if (Restore-Previous) {
        $script:result = "RESULT: ROLLED BACK - the update was undone because $why. The previous version is running."
    } else {
        $script:result = "RESULT: FAILED - the update failed because $why, and the previous version does not answer either. THE RECORDER IS NOT WORKING."
    }
}

if ($LogPath) { Start-Transcript -Path $LogPath -Force | Out-Null }
try {
    Invoke-Install
}
catch {
    $script:result = "RESULT: FAILED - $($_.Exception.Message)"
}
finally {
    if (-not $script:result) { $script:result = 'RESULT: FAILED - stopped before finishing' }
    Write-Log $script:result
    if ($LogPath) { Stop-Transcript | Out-Null }
}
$script:result
if ($script:result -like 'RESULT: OK*') { exit 0 } else { exit 1 }
