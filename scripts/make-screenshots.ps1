# Retakes the README's Record screenshot (docs\images\record-phone-dark.png):
# a phone in dark mode during a scheduled recording, with demo levels.
# No recorder, M-Track or admin needed: the page is copied to a temporary
# folder with scripts\screenshot-stub.js, which fakes /api and /ws, and Edge
# photographs it headless at 500 x 1080, 2x (headless Edge will not go
# narrower than 500).
# Run:  powershell -ExecutionPolicy Bypass -File scripts\make-screenshots.ps1
# The file viewer screenshots are not covered: they were taken by hand.

param(
    [string]$OutFile = (Join-Path $PSScriptRoot '..\docs\images\record-phone-dark.png')
)

$ErrorActionPreference = 'Stop'

$edge = @(
    "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe",
    "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $edge) { throw 'Microsoft Edge was not found.' }

$work = Join-Path ([IO.Path]::GetTempPath()) ('recorder-shot-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $work | Out-Null
try {
    Copy-Item (Join-Path $PSScriptRoot '..\src\Recorder\wwwroot\*') $work -Recurse
    Copy-Item (Join-Path $PSScriptRoot 'screenshot-stub.js') (Join-Path $work 'stub.js')

    # The stub must run before the page's own script.
    $page = Join-Path $work 'index.html'
    $html = [IO.File]::ReadAllText($page)
    if (-not $html.Contains('<head>')) { throw 'index.html has no <head> to put the stub in.' }
    $html = $html.Replace('<head>', '<head><script src="stub.js"></script>')
    [IO.File]::WriteAllText($page, $html, (New-Object System.Text.UTF8Encoding $false))

    $shot = Join-Path $work 'shot.png'
    $url = 'file:///' + ($page -replace '\\', '/')
    $edgeArgs = @(
        '--headless', '--disable-gpu', '--hide-scrollbars',
        '--window-size=500,1080', '--force-device-scale-factor=2',
        '--virtual-time-budget=6000', '--force-dark-mode',
        '--blink-settings=preferredColorScheme=0',
        "`"--user-data-dir=$work\profile`"", "`"--screenshot=$shot`"", "`"$url`""
    )
    Start-Process -FilePath $edge -ArgumentList $edgeArgs -Wait -WindowStyle Hidden
    if (-not (Test-Path $shot)) { throw 'Edge did not write a screenshot.' }

    $OutFile = [IO.Path]::GetFullPath($OutFile)
    Copy-Item $shot $OutFile -Force
    Write-Host "Written: $OutFile"
}
finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
