# Opens the Booth Recorder web page in Microsoft Edge on the booth monitor.
# Runs by itself when the booth user signs in (see install-open-ui.ps1).
# Needs no administrator rights.
#
# The recorder service takes about 10 seconds to answer after boot, so this
# waits until it does before opening the browser. That way the page never
# opens on a "can't reach this page" error. If the service still has not
# answered after the timeout, the page is opened anyway so that somebody
# sees something is wrong.
#
#   -Url             the recorder page (default http://127.0.0.1:8080/)
#   -TimeoutSeconds  how long to wait for the service (default 180)
param(
    [string]$Url = 'http://127.0.0.1:8080/',
    [int]$TimeoutSeconds = 180
)

$ErrorActionPreference = 'Stop'

# Keep a small log next to this script, so it is possible to tell afterwards
# whether Windows ran it at sign-in and what happened.
$logFile = Join-Path $PSScriptRoot 'open-ui.log'
function Note([string]$message) {
    $message
    try { Add-Content -LiteralPath $logFile -Value "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')  $message" } catch { }
}
trap { Note "FAILED: $_"; break }
Note 'Started.'

$statusUrl = $Url.TrimEnd('/') + '/api/status'

# Ask once a second until the service answers. Any answer from the web server
# counts, even an error such as "password needed": it means the page will load.
$clock = [System.Diagnostics.Stopwatch]::StartNew()
$answered = $false
while (-not $answered -and $clock.Elapsed.TotalSeconds -lt $TimeoutSeconds) {
    try {
        Invoke-WebRequest -Uri $statusUrl -UseBasicParsing -TimeoutSec 2 | Out-Null
        $answered = $true
    }
    catch {
        if ($_.Exception.Response) { $answered = $true }
        else { Start-Sleep -Seconds 1 }
    }
}

if ($answered) { Note "Recorder answered after $([int]$clock.Elapsed.TotalSeconds) s." }
else { Note "Recorder did not answer within $TimeoutSeconds s. Opening the page anyway." }

# Edge normally lives under "Program Files (x86)", but check both places.
$edge = @(
    "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe",
    "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe",
    'C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe',
    'C:\Program Files\Microsoft\Edge\Application\msedge.exe'
) | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1

if ($edge) {
    # Edge is usually already running unseen in the background by the time
    # this runs (its "startup boost"). In that case it ignores
    # --start-maximized and reopens the window at its last size. So note which
    # Edge windows exist now, and maximise the new one ourselves afterwards.
    Add-Type -Namespace SoundRecorder -Name Win -MemberDefinition @'
delegate bool EnumProc(System.IntPtr h, System.IntPtr l);
[DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, System.IntPtr l);
[DllImport("user32.dll")] static extern bool IsWindowVisible(System.IntPtr h);
[DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(System.IntPtr h, out uint pid);
[DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(System.IntPtr h, System.Text.StringBuilder s, int n);
[DllImport("user32.dll")] public static extern bool ShowWindow(System.IntPtr h, int cmd);
// Visible main windows (window class Chrome_WidgetWin_1) of the given processes.
public static System.Collections.Generic.List<System.IntPtr> Windows(int[] pids) {
    var found = new System.Collections.Generic.List<System.IntPtr>();
    EnumWindows((h, l) => {
        uint pid; GetWindowThreadProcessId(h, out pid);
        var name = new System.Text.StringBuilder(64); GetClassName(h, name, 64);
        if (IsWindowVisible(h) && name.ToString() == "Chrome_WidgetWin_1" && System.Array.IndexOf(pids, (int)pid) >= 0) found.Add(h);
        return true;
    }, System.IntPtr.Zero);
    return found;
}
'@
    function Get-EdgeWindows {
        $ids = [int[]]@(Get-Process -Name msedge -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
        [SoundRecorder.Win]::Windows($ids) | ForEach-Object { $_.ToInt64() }
    }
    $before = @(Get-EdgeWindows)

    # App mode: a plain window with no tabs or address bar, maximised.
    # Not full-screen kiosk mode: the desktop stays reachable.
    Start-Process -FilePath $edge -ArgumentList "--app=$Url", '--start-maximized'
    Note "Opened $Url in Edge."

    # Wait up to 20 s for the new window to appear, then maximise it.
    $new = $null
    for ($i = 0; $i -lt 80 -and -not $new; $i++) {
        Start-Sleep -Milliseconds 250
        $new = Get-EdgeWindows | Where-Object { $before -notcontains $_ } | Select-Object -First 1
    }
    if ($new) {
        [SoundRecorder.Win]::ShowWindow([IntPtr]$new, 3) | Out-Null   # 3 = maximise
        Note 'Maximised the window.'
    }
    else { Note 'Could not find the new Edge window to maximise it.' }
}
else {
    # No Edge on this PC: use whatever the default browser is.
    Start-Process $Url
    Note "Edge not found. Opened $Url in the default browser."
}
