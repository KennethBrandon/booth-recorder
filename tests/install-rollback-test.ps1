# Exercises scripts\install-service.ps1 against a throwaway service, never the
# real recorder. Run elevated. It creates service "SoundRecorderTest" from
# builds in C:\SRTest (port 8082, scratch recordings and data), runs:
#   first install, good update, -Rollback, update again, broken build (will
#   not start), silent build (runs but never answers), refusal while recording
# and then removes the test service and its install folders.
# Builds: C:\SRTest\build-a, build-b, build-broken, build-silent, each a copy
# of publish with an appsettings.json pointing at 8082 (8083 for silent) and a
# TEST-VERSION.txt naming it. They are made from -Publish if missing; delete
# C:\SRTest afterwards if you like.
param(
    [string]$Out = 'C:\SRTest\test-output.txt',
    [string]$Publish = (Join-Path $PSScriptRoot '..\publish')
)

foreach ($b in 'build-a', 'build-b', 'build-broken', 'build-silent') {
    $dir = "C:\SRTest\$b"
    if (Test-Path "$dir\TEST-VERSION.txt") { continue }
    robocopy $Publish $dir /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
    $port = if ($b -eq 'build-silent') { 8083 } else { 8082 }
    @{ Recorder = @{ Url = "http://127.0.0.1:$port"; RecordingsDir = 'C:\SRTest\rec'; DataDir = 'C:\SRTest\data' } } |
        ConvertTo-Json -Depth 3 | Set-Content "$dir\appsettings.json" -Encoding UTF8
    Set-Content "$dir\TEST-VERSION.txt" $b
    if ($b -eq 'build-broken') { Remove-Item "$dir\SoundRecorder.dll" }
}

$ErrorActionPreference = 'Continue'
$script = Join-Path $PSScriptRoot '..\scripts\install-service.ps1'
$t = 'C:\SRTest'
$svcName = 'SoundRecorderTest'
$inst = "$t\install"
$common = @('-ServiceName', $svcName, '-InstallDir', $inst, '-Url', 'http://127.0.0.1:8082',
            '-InstallLog', "$t\install-log.txt", '-SkipPowerSettings', '-HealthTimeoutSec', '20')
$fails = 0

Start-Transcript -Path $Out -Force | Out-Null

function Invoke-Script([string]$label, [string[]]$more) {
    Write-Host "`n===== $label"
    $out = & powershell -NoProfile -ExecutionPolicy Bypass -File $script @common @more
    $out | ForEach-Object { Write-Host "  > $_" }
    return ($out | Where-Object { $_ -like 'RESULT:*' } | Select-Object -Last 1)
}
function Get-Version([string]$dir) {
    $f = Join-Path $dir 'TEST-VERSION.txt'
    if (Test-Path $f) { (Get-Content $f -Raw).Trim() } else { '(none)' }
}
function Check([string]$what, [bool]$ok) {
    if ($ok) { Write-Host "ok    $what" } else { Write-Host "FAIL  $what"; $script:fails++ }
}
function Get-Answer { try { (Invoke-RestMethod http://127.0.0.1:8082/api/status -TimeoutSec 4).state } catch { 'no answer' } }

try {
    $r = Invoke-Script 'first install of build-a' @('-Source', "$t\build-a")
    Check 'first install OK' ($r -eq 'RESULT: OK')
    Check 'installed is build-a' ((Get-Version $inst) -eq 'build-a')

    $r = Invoke-Script 'good update to build-b (slot ~40 min away, not refused)' @('-Source', "$t\build-b")
    Check 'update OK' ($r -eq 'RESULT: OK')
    Check 'installed is build-b' ((Get-Version $inst) -eq 'build-b')
    Check 'kept copy is build-a' ((Get-Version "$inst.previous") -eq 'build-a')
    Check 'answers' ((Get-Answer) -eq 'idle')

    $r = Invoke-Script '-Rollback' @('-Rollback')
    Check 'rollback OK' ($r -like 'RESULT: OK*')
    Check 'installed is build-a again' ((Get-Version $inst) -eq 'build-a')
    Check 'answers' ((Get-Answer) -eq 'idle')

    $r = Invoke-Script 'update to build-b again' @('-Source', "$t\build-b")
    Check 'update OK' ($r -eq 'RESULT: OK')

    $r = Invoke-Script 'broken build (SoundRecorder.dll missing)' @('-Source', "$t\build-broken")
    Check 'rolled back' ($r -like 'RESULT: ROLLED BACK*')
    Check 'installed is build-b' ((Get-Version $inst) -eq 'build-b')
    Check 'kept copy still build-b' ((Get-Version "$inst.previous") -eq 'build-b')
    Check 'answers' ((Get-Answer) -eq 'idle')

    $r = Invoke-Script 'silent build (runs, listens on 8083, never answers 8082)' @('-Source', "$t\build-silent")
    Check 'rolled back' ($r -like 'RESULT: ROLLED BACK*')
    Check 'installed is build-b' ((Get-Version $inst) -eq 'build-b')
    Check 'answers' ((Get-Answer) -eq 'idle')

    Write-Host "`n===== restart-on-failure after all that:"
    sc.exe qfailure $svcName | ForEach-Object { Write-Host "  $_" }
    Check 'restart actions present' ((sc.exe qfailure $svcName | Out-String) -match 'RESTART')

    Invoke-RestMethod -Method Post -Headers @{ 'X-Recorder' = '1' } http://127.0.0.1:8082/api/record/start | Out-Null
    Start-Sleep 2
    $r = Invoke-Script 'update while the test service is recording' @('-Source', "$t\build-a")
    Check 'refused' ($r -like 'RESULT: REFUSED*')
    Check 'still recording' ((Get-Answer) -eq 'recording')
    Check 'installed still build-b' ((Get-Version $inst) -eq 'build-b')
    Invoke-RestMethod -Method Post -Headers @{ 'X-Recorder' = '1' } http://127.0.0.1:8082/api/record/stop | Out-Null
}
finally {
    Write-Host "`n===== cleanup"
    Stop-Service $svcName -Force -ErrorAction SilentlyContinue
    sc.exe delete $svcName | ForEach-Object { Write-Host "  $_" }
    Start-Sleep 2
    Remove-Item $inst, "$inst.previous" -Recurse -Force -ErrorAction SilentlyContinue
    Check 'test service removed' (-not (Get-Service $svcName -ErrorAction SilentlyContinue))
    Write-Host "`n$fails failure(s)"
    Stop-Transcript | Out-Null
}
