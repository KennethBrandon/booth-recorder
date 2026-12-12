# Makes the Booth Recorder web page open by itself when this Windows user
# signs in. Needs NO administrator rights: it only touches this user's own
# folders. Safe to run again: it simply overwrites what is there.
#
# It does three things:
#   1. copies open-ui.ps1 to C:\ProgramData\SoundRecorder, so it keeps
#      working if the development folder is moved or deleted;
#   2. adds a scheduled task that runs that copy when this user signs in;
#   3. puts a "Booth Recorder" icon on the desktop.
# It also removes the task and icon under the app's old name, Sound Recorder.
#
# Why ProgramData and not the user's AppData: when this is run from inside
# the Claude desktop app, Windows quietly redirects anything written under
# AppData into the app's private store, where the rest of Windows cannot see
# it. The first version did that, and the page never opened at sign-in.
#
#   -Remove   take the task, the icon and the copied script away again
param(
    [switch]$Remove
)

$ErrorActionPreference = 'Stop'
$destDir  = Join-Path $env:ProgramData 'SoundRecorder'
$script   = Join-Path $destDir 'open-ui.ps1'
$shortcut = Join-Path ([Environment]::GetFolderPath('Startup')) 'Sound Recorder.lnk'
$taskName = 'Booth Recorder - open page at sign-in'
$desktop  = Join-Path ([Environment]::GetFolderPath('Desktop')) 'Booth Recorder.lnk'
# The same things under the app's old name, taken away so nothing opens twice.
$oldTask    = 'Sound Recorder - open page at sign-in'
$oldDesktop = Join-Path ([Environment]::GetFolderPath('Desktop')) 'Sound Recorder.lnk'

try {
    Unregister-ScheduledTask -TaskName $oldTask -Confirm:$false -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $oldDesktop -Force -ErrorAction SilentlyContinue

    if ($Remove) {
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $shortcut -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $desktop -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $script -Force -ErrorAction SilentlyContinue
        # The folder itself stays: the recorder keeps its log and settings there.
        'Removed the sign-in task, the desktop icon and the copied script.'
        'RESULT: OK'
        return
    }

    New-Item -ItemType Directory -Force -Path $destDir | Out-Null
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'open-ui.ps1') -Destination $script -Force

    # A scheduled task that runs the copy when this user signs in. A shortcut
    # in the Startup folder was tried first, but Windows 11 on this PC did not
    # run it for minutes after sign-in, if at all. A task starts straight away.
    $me = [Security.Principal.WindowsIdentity]::GetCurrent().Name
    $action = New-ScheduledTaskAction `
        -Execute "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" `
        -Argument "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$script`""
    $trigger   = New-ScheduledTaskTrigger -AtLogOn -User $me
    $principal = New-ScheduledTaskPrincipal -UserId $me -LogonType Interactive -RunLevel Limited
    $settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
        -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Minutes 10)
    Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal `
        -Settings $settings -Description 'Opens the Booth Recorder page in Edge at sign-in.' -Force | Out-Null

    # The old Startup-folder shortcut must go, or the page could open twice.
    Remove-Item -LiteralPath $shortcut -Force -ErrorAction SilentlyContinue

    $shell = New-Object -ComObject WScript.Shell

    # A "Booth Recorder" icon on the desktop that opens the page straight in
    # Edge. It points at Edge itself (not PowerShell), so it can also be
    # pinned to the taskbar by hand: right-click it, "Pin to taskbar".
    $edge = @(
        "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe",
        "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe"
    ) | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
    if ($edge) {
        $d = $shell.CreateShortcut($desktop)
        $d.TargetPath  = $edge
        $d.Arguments   = '--app=http://127.0.0.1:8080/ --start-maximized'
        $d.Description = 'Opens the Booth Recorder page.'
        # Use the recorder's own icon (installed with the service) rather
        # than the Edge logo, so the two are easy to tell apart.
        $icon = 'C:\Program Files\SoundRecorder\wwwroot\favicon.ico'
        if (Test-Path -LiteralPath $icon) { $d.IconLocation = "$icon,0" }
        $d.Save()
        "Desktop:  $desktop"
    }
    else { 'Edge not found, so no desktop icon was made.' }

    "Script:   $script"
    "Task:     $taskName (runs at sign-in of $me)"
    'RESULT: OK'
}
catch {
    "RESULT: FAILED - $_"
}
