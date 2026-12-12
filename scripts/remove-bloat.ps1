# Removes apps this recorder PC does not need, mostly ones that can pop up,
# sync or nag during a recording. It never touches the Booth Recorder service,
# Edge, Defender, the Store, audio drivers or the small built-in tools.
#
# Safe to run again (for example after a big Windows update brings apps back):
# anything already gone is skipped.
#
#   -DryRun   only list what would be removed; changes nothing, no admin needed
#   -LogPath  where to keep a record of the run
#             (default C:\ProgramData\SoundRecorder\cleanup-log.txt)
#
# A real run must be started as administrator, e.g.
#   Start-Process powershell -Verb RunAs -ArgumentList '-ExecutionPolicy Bypass -File "<repo>\scripts\remove-bloat.ps1"'
# It does not restart the PC.
param(
    [switch]$DryRun,
    [string]$LogPath = 'C:\ProgramData\SoundRecorder\cleanup-log.txt'
)

$ErrorActionPreference = 'Continue'

# Store apps to remove, by exact package name.
$storeApps = [ordered]@{
    'MSTeams'                                = 'Microsoft Teams'
    'Microsoft.OutlookForWindows'            = 'Outlook (new)'
    'Microsoft.MicrosoftOfficeHub'           = 'Microsoft 365 (Office) hub'
    'Microsoft.WindowsSoundRecorder'         = "Windows' own Sound Recorder app (easily confused with ours)"
    'Clipchamp.Clipchamp'                    = 'Clipchamp video editor'
    'Microsoft.BingNews'                     = 'News'
    'Microsoft.BingWeather'                  = 'Weather'
    'Microsoft.BingSearch'                   = 'Bing search'
    'MicrosoftWindows.Client.WebExperience'  = 'Widgets'
    'Microsoft.WidgetsPlatformRuntime'       = 'Widgets runtime'
    'Microsoft.MicrosoftSolitaireCollection' = 'Solitaire'
    'Microsoft.GamingApp'                    = 'Xbox app'
    'Microsoft.XboxGamingOverlay'            = 'Xbox Game Bar'
    'Microsoft.XboxSpeechToTextOverlay'      = 'Xbox speech overlay'
    'Microsoft.XboxIdentityProvider'         = 'Xbox sign-in'
    'Microsoft.Xbox.TCUI'                    = 'Xbox UI'
    'Microsoft.YourPhone'                    = 'Phone Link'
    'MicrosoftWindows.CrossDevice'           = 'Cross Device'
    'Microsoft.Todos'                        = 'Microsoft To Do'
    'Microsoft.PowerAutomateDesktop'         = 'Power Automate'
    'Microsoft.Windows.DevHome'              = 'Dev Home'
    'Microsoft.WindowsFeedbackHub'           = 'Feedback Hub'
    'Microsoft.GetHelp'                      = 'Get Help'
    'MicrosoftCorporationII.QuickAssist'     = 'Quick Assist'
    'Microsoft.MicrosoftStickyNotes'         = 'Sticky Notes'
    'Microsoft.WindowsAlarms'                = 'Clock and alarms'
    'Microsoft.WindowsCamera'                = 'Camera'
}

# Startup entries (Run keys) to delete.
$runEntries = @(
    @{ Key = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'; Name = 'Logitech Download Assistant' }
    @{ Key = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'; Name = 'Logi Download Assistant' }
    @{ Key = 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'; Name = 'OneDrive' }
)

$uninstallKeys = 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*',
                 'HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*',
                 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*'
function Find-Program([string]$displayName) {
    Get-ItemProperty $uninstallKeys -ErrorAction SilentlyContinue |
        Where-Object { $_.DisplayName -eq $displayName } | Select-Object -First 1
}

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).
    IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $DryRun -and -not $isAdmin) {
    Write-Host 'This must be run as administrator (or use -DryRun to just look).' -ForegroundColor Red
    exit 1
}

if (-not $DryRun) {
    New-Item -ItemType Directory -Force -Path (Split-Path $LogPath) | Out-Null
    Start-Transcript -Path $LogPath -Append | Out-Null
}

$done = 0; $failed = 0; $skipped = 0
function Report([string]$what, [scriptblock]$action) {
    if ($DryRun) { Write-Host "Would remove: $what"; return }
    try {
        & $action
        Write-Host "Removed: $what" -ForegroundColor Green
        $script:done++
    } catch {
        Write-Host "Could not remove: $what ($($_.Exception.Message))" -ForegroundColor Yellow
        $script:failed++
    }
}

Write-Host ("Cleanup {0} at {1}" -f ($(if ($DryRun) { 'dry run' } else { 'run' })), (Get-Date))

# --- Desktop programs ---------------------------------------------------------

$p = Find-Program 'Logi Download Assistant'
if ($p) {
    Report 'Logi Download Assistant (pops up when a Logitech device is plugged in)' {
        $exe = $p.UninstallString.Trim('"', ' ')
        $proc = Start-Process -FilePath $exe -ArgumentList '/S' -Wait -PassThru
        if ($proc.ExitCode -ne 0) { throw "uninstaller exit code $($proc.ExitCode)" }
    }
} else { $skipped++ }

$p = Find-Program 'Microsoft Teams Meeting Add-in for Microsoft Office'
if ($p) {
    Report 'Teams Meeting Add-in for Office' {
        $proc = Start-Process msiexec.exe -ArgumentList "/x $($p.PSChildName) /qn /norestart" -Wait -PassThru
        if ($proc.ExitCode -notin 0, 3010) { throw "msiexec exit code $($proc.ExitCode)" }
    }
} else { $skipped++ }

$p = Find-Program 'Microsoft OneDrive'
if ($p) {
    Report 'OneDrive (background sync and sign-in prompts)' {
        Get-Process OneDrive -ErrorAction SilentlyContinue | Stop-Process -Force
        $exe = ($p.UninstallString -replace '\s*/uninstall\s*$', '').Trim('"', ' ')
        $proc = Start-Process -FilePath $exe -ArgumentList '/uninstall' -Wait -PassThru
        if ($proc.ExitCode -ne 0) { throw "uninstaller exit code $($proc.ExitCode)" }
    }
} else { $skipped++ }

# OneDrive's own scheduled tasks (the uninstaller usually removes them; this catches leftovers).
foreach ($t in Get-ScheduledTask -TaskPath '\' -ErrorAction SilentlyContinue | Where-Object TaskName -like 'OneDrive *') {
    Report "scheduled task '$($t.TaskName)'" { Unregister-ScheduledTask -TaskName $t.TaskName -TaskPath '\' -Confirm:$false -ErrorAction Stop }
}

# --- Startup entries left behind ---------------------------------------------

foreach ($e in $runEntries) {
    if (Get-ItemProperty -Path $e.Key -Name $e.Name -ErrorAction SilentlyContinue) {
        Report "startup entry '$($e.Name)'" { Remove-ItemProperty -Path $e.Key -Name $e.Name -ErrorAction Stop }
    }
}

# --- Store apps ---------------------------------------------------------------

# The list of apps Windows gives to new accounts. Reading it can fail ("Access
# is denied") even as administrator; then only that step is skipped.
$provisioned = $null
if ($isAdmin) {
    try { $provisioned = @(Get-AppxProvisionedPackage -Online -ErrorAction Stop) }
    catch { Write-Host "Could not check apps for new accounts ($($_.Exception.Message.Trim())). Skipping that step." -ForegroundColor Yellow }
}

foreach ($name in $storeApps.Keys) {
    $label = "$($storeApps[$name]) [$name]"
    $installed = if ($isAdmin) { Get-AppxPackage -AllUsers -Name $name -ErrorAction SilentlyContinue }
                 else { Get-AppxPackage -Name $name -ErrorAction SilentlyContinue }
    if ($installed) {
        Report $label { $installed | Remove-AppxPackage -AllUsers -ErrorAction Stop }
    } else { $skipped++ }

    # Also stop Windows putting it back for new accounts.
    if ($provisioned) {
        $prov = $provisioned | Where-Object DisplayName -eq $name
        if ($prov) {
            Report "$label for new accounts" { $prov | Remove-AppxProvisionedPackage -Online -AllUsers -ErrorAction Stop | Out-Null }
        }
    }
}

if ($DryRun) {
    Write-Host 'Dry run only: nothing was changed.'
} else {
    Write-Host "Finished. Removed $done, could not remove $failed, already gone $skipped."
    Write-Host 'No restart was done. A few items may finish removing at the next restart.'
    Stop-Transcript | Out-Null
}
