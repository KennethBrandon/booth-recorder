# Lets other devices on the private network (Tailscale) reach the recorder
# page on port 8080, and nothing else. Needs administrator rights. Safe to
# run again. Writes what it did to C:\ProgramData\SoundRecorder\firewall-log.txt.
#
# What it does: adds ONE Windows firewall rule, "Sound Recorder page
# (Tailscale only)": inbound TCP port 8080, to the recorder service's program
# only, from Tailscale addresses only (100.64.0.0/10 and fd7a:115c:a1e0::/48).
# The local network, the Wi-Fi and the internet stay blocked by Windows'
# normal "block what is not allowed" rule.
#
# The recorder itself only listens beyond this PC once a page password has
# been set (Settings on the booth PC), so this rule does nothing until then.
#
# The page is plain HTTP. That is acceptable only because Tailscale encrypts
# the connection. Never widen this rule to other addresses, never forward the
# port on a router.
#
#   -Remove   take the rule away again (the page then only works on this PC)
#   -DryRun   show what would happen, change nothing
param(
    [switch]$Remove,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$ruleName = 'SoundRecorder-Page-Tailscale'      # internal name, used to find it again
$display  = 'Sound Recorder page (Tailscale only)'
$program  = 'C:\Program Files\SoundRecorder\SoundRecorder.exe'
$port     = 8080
$tailscale = @('100.64.0.0/10', 'fd7a:115c:a1e0::/48')
$logDir  = Join-Path $env:ProgramData 'SoundRecorder'
$logFile = Join-Path $logDir 'firewall-log.txt'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null

function Note([string]$message) {
    $message
    Add-Content -LiteralPath $logFile -Value "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')  $message"
}

try {
    $admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
             ).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $admin -and -not $DryRun) { throw 'This script must be run as administrator.' }

    $existing = @(Get-NetFirewallRule -Name $ruleName -ErrorAction SilentlyContinue)

    if ($Remove) {
        if ($existing.Count -eq 0) { Note 'The rule is not there: nothing to remove.' }
        elseif ($DryRun) { Note "WOULD REMOVE firewall rule '$display'" }
        else { Remove-NetFirewallRule -Name $ruleName; Note "Removed firewall rule '$display'. The recorder page now only works on this PC." }
    }
    else {
        if ($existing.Count -gt 0) {
            if ($DryRun) { Note "WOULD REPLACE firewall rule '$display'" }
            else { Remove-NetFirewallRule -Name $ruleName }
        }
        if ($DryRun) {
            Note "WOULD ADD firewall rule '$display': allow inbound TCP $port to $program from $($tailscale -join ', ') on all network profiles"
        }
        else {
            New-NetFirewallRule -Name $ruleName -DisplayName $display `
                -Description 'Lets Tailscale devices open the recorder page. Added by scripts\open-to-tailscale.ps1. Never widen it.' `
                -Direction Inbound -Action Allow -Protocol TCP -LocalPort $port `
                -Program $program -RemoteAddress $tailscale -Profile Any -Enabled True | Out-Null
            Note "Added firewall rule '$display': inbound TCP $port to the recorder, from $($tailscale -join ', ') only."
        }
    }

    # Read back: the rule, and anything else that would let port 8080 or the
    # recorder in (which would make the local network able to reach it).
    $r = Get-NetFirewallRule -Name $ruleName -ErrorAction SilentlyContinue
    if ($r) {
        $a = $r | Get-NetFirewallAddressFilter
        $p = $r | Get-NetFirewallPortFilter
        $app = $r | Get-NetFirewallApplicationFilter
        Note "Now: '$($r.DisplayName)' enabled=$($r.Enabled) action=$($r.Action) port=$($p.LocalPort) from=$($a.RemoteAddress -join ', ') program=$($app.Program)"
    }
    else { Note 'Now: no Sound Recorder page rule.' }

    $others = Get-NetFirewallRule -Direction Inbound -Action Allow -Enabled True | Where-Object { $_.Name -ne $ruleName } | Where-Object {
        $pf = $_ | Get-NetFirewallPortFilter
        $af = $_ | Get-NetFirewallApplicationFilter
        ($pf.LocalPort -contains "$port") -or ($af.Program -like '*SoundRecorder*')
    }
    foreach ($o in $others) { Note "WARNING: another rule also lets things in on port $port or to the recorder: '$($o.DisplayName)'. Check it." }

    foreach ($prof in Get-NetFirewallProfile) {
        if ($prof.DefaultInboundAction -eq 'Allow' -or -not $prof.Enabled) {
            Note "WARNING: the $($prof.Name) firewall profile does not block by default (enabled=$($prof.Enabled), inbound=$($prof.DefaultInboundAction))."
        }
    }
    'RESULT: OK'
}
catch {
    Note "FAILED: $_"
    'RESULT: FAILED'
}
