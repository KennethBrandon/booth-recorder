# Booth Recorder

A dedicated audio recorder for a sound booth, replacing a dead
hardware recorder. This PC lives in the rack and does nothing else.
**Reliability beats features: a missed recording is the failure to
avoid.**

**Name** (renamed 2026-12-11 from "Sound Recorder", which clashes with the
Windows app): what people see says **Booth Recorder** (page title and header,
README, desktop icon, sign-in task, the service's display name, the firewall
rule's display name). Everything internal keeps `SoundRecorder`: the service
name, `C:\Program Files\SoundRecorder`, `C:\ProgramData\SoundRecorder`, the
`SoundRecorder` namespace and exe, the firewall rule's internal name. Do not
rename those: the installed PC and the scripts find things by them.

## People

- **The developer** builds and maintains it. Explain choices briefly and
  plainly.
- **The sound team** run sound and are not programmers. Volunteers press
  Record and Stop. All UI text and the log must be plain English.
- Names, the PC's network name and other details of the real installation
  are in `CLAUDE.local.md` (not in git). **Keep them out of every tracked
  file and commit message**: this repository is public.

## Working rules

- Ask the developer before changing any Windows system setting, and before rebooting.
- Tell them anything that must be done by hand (BIOS, cables, knobs).
- Build in stages and test each on the real M-Track before moving on.
- Commit as you go. Ask before pushing anywhere.
- Never open ports to the internet or set up port forwarding. Outside access
  is through Tailscale, which the developer sets up themself.
- Do not build: silence skip, auto track splitting, network archive, CD features.
- Elevated steps raise a UAC prompt that the developer must click. When launched from
  a background shell the prompt hides as a shield button on the taskbar, so
  tell them to look there.

- **AppData is a trap.** The Claude desktop app is a packaged app, so
  anything an agent writes under `%LOCALAPPDATA%` or `%APPDATA%` (including
  the Startup folder) is silently redirected to
  `...\AppData\Local\Packages\Claude_pzs8sxrjxfjjc\LocalCache\...`. Agents see
  the files; the rest of Windows does not. Tests run from inside the app pass
  while the real thing fails. Put anything Windows itself must find in
  `C:\ProgramData\SoundRecorder`, `C:\Program Files\SoundRecorder` or the
  desktop, and verify through something that runs outside the app (the
  service, Task Scheduler).
  The same goes for the **HKCU registry**: an agent's reads and writes there
  (even from an elevated child process) can hit a private copy. Check and
  change the real hive through WMI (`StdRegProv` on `HKU\<SID>`,
  `Win32_StartupCommand`), which runs outside the app.

## Hardware and machine

- Mini PC, Ryzen 5 3500U, 16 GB RAM, 256 GB SSD, Windows 11 Pro 25H2.
- Input: M-Audio M-Track Duo over USB. Windows names the capture endpoint
  `Line (USB AUDIO  CODEC)` (two spaces). The code matches on "USB AUDIO CODEC"
  with whitespace collapsed. The mixer feeds a mono line signal into input 1.
- The PC has no speakers. Headphones go in the PC's 3.5 mm jack. The M-Track
  headphone jack is 1/4 inch.
- The code uses the PC's own time zone. Network is Wi-Fi, DHCP, profile
  "Public" (Ethernet with a reserved IP is recommended; not yet decided).
- The booth Windows account is a local administrator account WITH a
  password (the developer types it at sign-in; Windows reports "password not
  required", which is misleading). Agents must never ask for, type or store
  that password: anything needing it (automatic sign-in) is done by the developer
  by hand with `netplwiz` or Sysinternals Autologon.

## Stack

- .NET 10 SDK (10.0.404), C#, one ASP.NET Core project: `src/Recorder`.
- Runs as Windows service `SoundRecorder` (LocalSystem) from
  `C:\Program Files\SoundRecorder`. Published self-contained, win-x64.
- NAudio.Wasapi 3.3.0 for capture (`WasapiCapture`, marked obsolete in 3.x in
  favour of `WasapiRecorderBuilder`; works, switch is under consideration).
- NAudio.Lame 2.1.0 encodes MP3 in-process. Do **not** call
  `LameMP3FileWriter.Flush()` mid-recording: it finalises the stream. Flush the
  underlying `FileStream` instead.
- Web UI is plain HTML/JS in `src/Recorder/wwwroot` (no Node, no build step).
  Live levels come over a WebSocket at `/ws`.
- Paths: recordings in `C:\Recordings`; log at
  `C:\ProgramData\SoundRecorder\recorder-log.txt`.
- The web server listens on `http://127.0.0.1:8080` only until a page
  password has been set (Settings, at the booth PC); then on every address,
  port 8080 (Kestrel reloads, no restart). The Windows firewall rule from
  `scripts\open-to-tailscale.ps1` lets in Tailscale addresses
  (`100.64.0.0/10`, `fd7a:115c:a1e0::/48`) and nothing else, so the page is
  `http://<pc-name>:8080` on Tailscale devices; the local LAN and
  Wi-Fi stay blocked. Binding to every address means the service starts and
  records even if Tailscale comes up later.
- **Plain HTTP is acceptable only because Tailscale encrypts the traffic.**
  Never open port 8080 to the LAN or internet as it is, and never put the
  page behind `tailscale serve` or `funnel`: they proxy from 127.0.0.1, which
  the recorder trusts as the booth.
- **Who needs a password** (`Access.cs`): a connection from a real loopback
  address to a loopback name (`127.0.0.1`, `localhost`, `[::1]`; never judged
  from a header) is the booth and needs none. Everything else needs a
  session for all of `/api` and `/ws`; the page itself is open and shows the
  sign-in screen on 401. Every POST/PUT must carry `X-Recorder: 1` and any
  `Origin` must match the page (blocks other websites), so curl tests need
  `-H "X-Recorder: 1"`.

## Code map

- `Program.cs`: host, service setup, HTTP endpoints, WebSocket feed.
- `AudioEngine.cs`: keeps the M-Track open, reopens it if it vanishes, level
  meter ring buffer, start/stop recording, status.
- `RecordingSession.cs`: one file (MP3 or WAV); low-cut and auto level on
  the capture thread (`ProcessInPlace`); queue plus writer thread; flushes
  to disk every 2 s (WAV header sizes too).
- `LowCutFilter.cs`, `AutoLevel.cs` (with the limiter and the Gentle and
  Stronger numbers), `AudioProcessor.cs`: the sound processing.
  `tests/AudioProcessingCheck` checks them alone; `tests/RecordingPathCheck`
  sends known signals through `RecordingSession` into real files.
- `RecorderOptions.cs`: settings and their defaults; addresses and folders
  come from here (environment variables `Recorder__...` override them).
  `SettingsStore.cs` saves the ones the page can change in `settings.json`.
- `RecordingFiles.cs`: the Files section: list, open for playing, rename,
  delete, with the name checks and refusals.
- `wwwroot/index.html`: the whole page (Record, Files, Schedule, Settings,
  and the file viewer at `#file/<name>`).
- `wwwroot/scrub.js`: scrub audio for the file viewer (browser only, no
  server part).
- `Waveforms.cs`: waveform values per recording (13 ms each, decoded with
  Windows Media Foundation through NAudio, one lowest-priority thread,
  cached in `<DataDir>\waveforms`); `GET /api/files/{name}/waveform`, with
  `?from=&to=` for the fine values of a stretch.
- `Sections.cs`: the sections of a master (`GET`/`PUT /api/sections/{name}`,
  `POST .../save`), checks and refusals, cutting with `Mp3Cutter.cs`.
- `tests/Mp3CutterCheck`, `tests/WaveformCheck`: console checks like
  ScheduleCheck (`WaveformCheck --long 70` times a 70-minute file).
- `ActivityLog.cs`: the plain-text log.
- `Schedule.cs`: pure schedule arithmetic (which slots cover an instant, next
  start, daylight saving rules). `ScheduleStore.cs`: `schedule.json` and
  `schedule-state.json`. `Scheduler.cs`: the once-a-second check and the
  manual-versus-schedule rules. `ClockCheck.cs`: reads `w32tm /query /status`.
- `tests/ScheduleCheck`: console checks for the schedule maths, run with
  `dotnet run --project tests\ScheduleCheck` (prints ok/FAIL, exit 1 on failure).
- `scripts/install-service.ps1`: install or update the service (needs admin).
- `Access.cs`: page password (PBKDF2 in `password.json`), sessions
  (`sessions.json`, token hashes only), wrong-password pauses, who counts as
  the booth, and `ListenConfig` (loopback until a password exists).
- `scripts/make-screenshots.ps1`: retakes the README's Record screenshot
  with headless Edge from a copy of `wwwroot` and fake data in
  `scripts/screenshot-stub.js` (no recorder or admin). Rerun it after a
  change to the Record screen. The file viewer shots were taken by hand.
- `scripts/open-to-tailscale.ps1`: the firewall rule for port 8080 from
  Tailscale only (admin; `-Remove`, `-DryRun`; log `firewall-log.txt`).

## Build and deploy

```powershell
& "C:\Program Files\dotnet\dotnet.exe" publish src\Recorder\Recorder.csproj -c Release -o publish --nologo -v q -p:NoWarn=CS0618
```

Then run `scripts\install-service.ps1 -Source <repo>\publish` elevated
(`Start-Process powershell -Verb RunAs`). It stops the service, mirrors the
build into Program Files, and starts it again. Git and dotnet are not on PATH
in already-open shells: use `C:\Program Files\Git\cmd\git.exe` and
`C:\Program Files\dotnet\dotnet.exe`.

The install script is safe for remote updates: it refuses while recording or
within 15 minutes of a slot's start (`-Force` overrides; a recorder that does
not answer is updated anyway, as a repair), keeps the installed version in
`C:\Program Files\SoundRecorder.previous`, and if the new version does not
answer `/api/status` within 30 s it puts that back (`RESULT: ROLLED BACK -
...`). `-Rollback` restores the kept version by hand. Every run is logged in
`C:\ProgramData\SoundRecorder\install-log.txt`. `tests\install-rollback-test.ps1`
(elevated) exercises it on a throwaway `SoundRecorderTest` service on port
8082 using builds in `C:\SRTest`, then removes it. If `/api/status` ever needs
a login from 127.0.0.1, the script cannot tell whether it is recording and
refuses unless `-Force`. (It does not: 127.0.0.1 is the booth and needs no
password.)

## Requirements (from the sound team)

1. Runs all the time; starts on boot and after a power cut with no login.
2. MP3 192 kbps mono by default; 256 and 320 selectable; WAV 16-bit 44.1 kHz
   optional; mono/stereo selectable.
3. Gentle automatic level control, on by default, with an off switch. No
   audible pumping. The M-Track gain knob is set once by hand.
4. Manual Record and Stop.
5. Six schedule slots: day of week, start, stop, weekly repeat, on/off.
   Correct across daylight saving; clock synced to network time.
6. File names like `Recording_2026-12-06_1000.mp3`; the default name is editable.
7. File management: list, play, download, rename, delete one or several.
8. While recording: live meter, waveform, elapsed time, remaining disk space.
9. Record lock: a confirm step or PIN to stop.
10. Full remote control from a browser on another computer.
11. Windows must not interrupt a recording: no sleep, update restarts or popups.

Design points: write audio to disk continuously; if the PC reboots mid-slot,
resume into a new file; if the M-Track is missing, show a loud error and keep
retrying; password-protect the web UI.

## Design decisions already made

- The scheduler will ask "should I be recording right now?" every second
  rather than firing start/stop events. That makes resume-after-reboot and
  daylight saving fall out naturally. Slots are stored as local wall-clock times.
- Auto level will be a slow gain rider plus a peak limiter. The setting is
  three choices, not numbers: **Off / Gentle (default) / Stronger**. Target
  loudness and timing stay fixed in the code. The Record page shows a small
  readout of what it is doing ("auto level: +4 dB").
- **Low-cut filter** (agreed 2026-12-05): Off / 80 Hz / 120 Hz, applied
  before auto level so rumble does not fool the gain rider. No full EQ: the
  mixer has one. Both settings live in `SettingsStore`, apply from the next
  recording, and need tuning with real sound from the mixer. Low-cut is Off
  by default (see stage e).
- If the M-Track vanishes mid-recording, the same file stays open and resumes
  when it returns. If a disk write fails, the file is closed and a new one starts.
- Mono means input 1 only, not a mix of inputs 1 and 2.
- The M-Track's knobs (gain 1, gain 2, headphones, monitor mix) and switches
  are analog: they cannot be read or set over USB, so the UI never shows them.
  The booth guide must say where they belong.
- The booth monitor will auto-logon and open Edge full screen on the UI.
  Recording never depends on that login.

## UI direction (agreed 2026-12-05)

- One responsive page with four sections: **Record, Files, Schedule,
  Settings**. On a phone they are bottom tabs, one section per screen, with
  large touch targets. On the booth screen they sit side by side: recorder on
  the left, latest recordings and the next scheduled slot on the right.
- **Light and dark modes.** Follow the device setting by default, with a
  System / Light / Dark choice in Settings that is remembered per browser.
- Record is home: timer and meters get the most room, plus a line on what
  happens next ("Scheduled until 11:30", "Next: Wednesday 19:00").
- Record lock shows as "Hold to stop" rather than a PIN.
- The Record button is a red outline while waiting and solid red, reading
  "● Recording", only while recording or pressed (asked by the sound team
  2026-12-11: a solid red Record looked like it was recording).
- Files lists recordings by day and time in plain words. **Tapping a
  recording opens the file viewer** (2026-12-05, replacing the
  small player at the bottom): waveform, play, zoom, Download, Rename,
  Delete, and for a full MP3 recording its sections. A saved section opens
  there too, without the section tools, with "Open the full recording".
  **Leaving the viewer stops playback**; nothing plays anywhere else.
  Ticks in the list still delete several at once.
- **Master and sections** (stage d.5, agreed 2026-12-05;
  replaces the earlier "two handles and one split marker" idea). Each event
  keeps its full recording, the **master**, which is never changed. The
  file viewer shows the master as a waveform that zooms in down to
  single words (buttons, mouse wheel, pinch; a strip below shows where you
  are). Each section has **its own start and end** (2026-12-05:
  gaps are fine, they need not cover the whole master; 2026-12-06:
  **sections may overlap or nest**, e.g. the whole event, a talk in
  it, a clip in the talk; each is cut from the master on its own;
  "Start section here" inside a section begins a new one, and only moves
  a start it lands within 10 s before or 1 s after; "End section here"
  ends the latest open section, else corrects the nearest end; the
  right-click menu offers each section that could end there), set with "Start
  section here" / "End section here" at the play head, the S/E keys, a
  right-click menu or a long press; the numbered tabs drag, and each section
  can play from 3 s before its start or the last 5 s up to its end. Each
  section gets a name (from the list in Settings, or typed; the list is
  `SectionNames` in `settings.json`, default Intro, Talk, Music, Q&A in
  `RecorderOptions.DefaultSectionNames`, at most 12, no commas; installed 2026-12-11 18:48 and the booth's own list set in its settings.json); a
  repeated name is numbered (Talk 1, Talk 2). Ticked
  sections are saved as their own files (`<master name> - Talk.mp3`) with
  `Mp3Cutter`, on frame boundaries (about 26 ms), without re-encoding;
  replacing an earlier save needs a confirm. Starts, ends and names are
  remembered beside the master (hidden `.<master>.sections.json`, follows a
  rename) so a section can be fixed and saved again. The Files page
  shows a master with its sections underneath. Deleting a master does not
  delete its sections. This is manual; "no auto track splitting" still
  stands. Marking sections live during an event is a possible later addition.
- **Waveform** (part of d.5): the file viewer shows the recording's
  waveform, and the play head can be dragged to scrub, by mouse or finger.
- **Live waveform colours** (2026-12-05): on the Record page each
  stretch keeps the colour it had when the sound came in, red if it was
  recorded and green if not; starting or stopping never recolours it.
- Phone use needs the page on the LAN, so the password comes before that.
- Agreed order: c schedules; d files and player, built in the new layout;
  d.5 master and sections with the waveform player; Windows settings for
  drop-off; password plus opening to the LAN; rest of e; f.
- The redesign is done as part of stage d, after stage c lands, so two
  pieces of work never edit `index.html` at once.

## Stages and status

- [x] **a. Manual record to MP3 with live meter.** Tested on the M-Track:
  clean stop, hard kill mid-recording keeps the audio, capture works from the
  LocalSystem service, gain knob moves the meter.
  **Open:** nobody has listened to a recording of real programme yet (no
  sound source was available). Do this when the box is on the mixer.
- [x] **b. Auto start on boot and crash recovery.** A manual recording's
  intent is saved in `C:\ProgramData\SoundRecorder\recording-state.json`
  (`RecordingIntent.cs`); only an explicit Stop clears it; resume is capped at
  12 hours (`ResumeMaxHours`). Tested with a real Windows restart
  mid-recording: service up 9 s after boot, recording resumed in a new file
  2 s later, first file intact. Hard kill and resume tested on a spare port.
  **Open:** (1) killing the installed service to watch Windows restart it was
  blocked by the app's permission check, so restart-on-failure is configured
  but unproven; (2) the disk-write-error restart path is untested.
  **Real power cut tested** (plug pulled 4 s into a recording, Windows logged
  event 41): the first file kept its 4 s, Windows booted, the service started
  and recording resumed in a new file 38 s after the last audio was written,
  and the page opened by itself. That first time the developer had to press the
  power button; they then set the BIOS to power on after AC loss and repeated
  the test: plug pulled 8 s into a recording, PC switched itself on, recording
  resumed in a new file 31 s after the last audio was written, page open 19 s
  later, nobody touching anything. **Power-cut recovery is fully proven.**
  The scheduler (stage c) must start and stop files through a path that does
  not save the manual intent (`StartSession` / `CloseSession`, private today).
- [x] **Both inputs and saved settings** (pulled forward from e).
  `SettingsStore.cs` keeps `settings.json` in the data folder: input mode
  (`input1`, `input2`, `stereo`), bitrate (192/256/320) and the file-name
  prefix, edited from the Settings panel on the page (`GET`/`PUT
  /api/settings`). Changes apply from the next recording. Both meters always
  show; the unrecorded input is dimmed. Tested for bitrates, validation and
  persistence. **Open:** not yet confirmed with sound that "input 2" is the
  second jack (both inputs were silent).
- [x] **Page opens at sign-in.** `scripts\install-open-ui.ps1` (no admin)
  copies `open-ui.ps1` to `C:\ProgramData\SoundRecorder`, registers the
  scheduled task "Booth Recorder - open page at sign-in" (at logon of this
  user) and puts a "Booth Recorder" icon on the desktop. The script waits for
  the service to answer, then opens Edge in app mode, maximised (not kiosk:
  that is stage f), and logs to `C:\ProgramData\SoundRecorder\open-ui.log`.
  Proven at a real sign-in: page open and maximised 12 s after signing in.
  The page has its own icon (`wwwroot\favicon.ico` / `.svg`, generated by
  `scripts\make-icon.ps1`), also used by the desktop shortcut.
  **Automatic sign-in is on** (the developer set it by hand with `netplwiz`;
  Winlogon `AutoAdminLogon=1`). Proven with a hands-off restart: desktop 12 s
  after boot, recorder page open and maximised 27 s after boot. The service
  starts before sign-in (proven earlier: up 13 s before the desktop). If the
  account password is ever changed, `netplwiz` must be redone.
- [x] **App cleanup** (pulled forward from f). `scripts\remove-bloat.ps1`
  (admin; `-DryRun` to look) removed OneDrive, Teams, Logitech Download
  Assistant and 27 Store apps that can pop up during a recording; log in
  `C:\ProgramData\SoundRecorder\cleanup-log.txt`. Re-run it after a big
  Windows update. Blocking the apps for new accounts failed ("Access is
  denied" from `Get-AppxProvisionedPackage`, even elevated). Left for f:
  Edge's auto-launch entry, Print Spooler, telemetry, search indexing. When
  development ends, remove Claude, Git, the .NET SDK and the NuGet cache.
- [x] **c. Schedules.** Six slots (day, start, stop, every week, on/off) in
  `schedule.json`, edited from the Schedule panel (`GET`/`PUT /api/schedule`,
  plain-English refusals). Once a second the `Scheduler` asks whether any slot
  covers now; scheduled files never touch `recording-state.json`. Stop time at
  or before start runs past midnight; start = stop is refused.
  Daylight saving: a time in the missing spring hour means 03:00 (a slot wholly
  inside it does not happen); in the repeated autumn hour a start means the
  first 01:xx and a stop the second (records longer, never shorter).
  Manual-versus-schedule rules (defaults, **not yet confirmed with the sound
  team**): Stop during a slot holds until that slot ends, also across a
  restart (`schedule-state.json`), and is forgotten as soon as no slot covers
  the moment (so moving a slot later still records); Record is always a manual
  recording that only Stop ends, so a manual recording running when a slot
  starts carries on past the slot's stop time; once-only slots get a date on
  save and switch themselves off afterwards; overlapping or back-to-back slots
  are one file. After a restart the log names slots missed while the recorder
  was off (heartbeat every 30 s). The page shows "Next recording", what the
  schedule is doing now, and an amber warning if Windows has not set the clock
  from the internet for 24 h (checked every 15 min; Windows syncs with
  time.windows.com about every 4.5 h and was fine on 2026-12-05).
  Tested: 59 pure checks including 2027-03-14 and 2027-11-07; on a spare port
  with the M-Track: start/stop on the second, back-to-back hand-over in one
  file, once-only switch-off, hard kill mid-slot resumes in a new file 2 s
  later, Stop held across a hard kill, manual recording carried past a slot's
  end, missed-slot log line, page save and refusals. In the installed service:
  start and stop on time, service restart mid-slot resumed 1 s later, Stop
  held across a service restart.
  **Open:** (1) a real Windows restart mid-slot in the service (needs
  the developer's go-ahead); (2) the rules above need the sound team's OK; (3) the
  AM/PM time inputs were replaced in stage d by 24-hour hour and minute
  pickers (5-minute steps; an odd saved minute stays selectable).
- [x] **d. File management and playback, and the new page layout.**
  `RecordingFiles.cs` plus `GET /api/files`, `GET /api/files/{name}` (range
  requests for seeking; `?download=1` sends it as an attachment), `POST
  /api/files/rename` and `POST /api/files/delete`. Only .mp3/.wav directly in
  the recordings folder; names starting with a dot (cutter work files) are
  hidden. Rename keeps the extension and never overwrites; delete checks
  every name first and deletes nothing if one is refused; the file being
  recorded can be played (what is on disk so far) and downloaded but not
  renamed or deleted. Renames and deletes go in the log. Lengths come from
  the first MP3 frame and the size (constant bitrate), cached per size, so
  the list never reads whole files. A file's day and time come from its name,
  else from when the file was created (so a renamed recording keeps its date).
  Delete is permanent (no recycle bin: the service runs as LocalSystem).
  The page is rebuilt as agreed: four sections, bottom tabs below 1000 px
  wide, recorder beside schedule and latest five recordings on wider
  screens, light/dark (System/Light/Dark kept per browser in `localStorage`),
  a player that stays at the bottom, Download/Rename/Delete under the chosen
  row (a comment in `actionBox` marks where Trim goes), ticks plus a confirm
  dialog that lists the files for deleting several. No CDN or web fonts.
  Tested on a spare port with scratch folders at 375 px and 1400 px, light
  and dark: list, play, seek, download headers, rename (existing name, bad
  characters, `..`, reserved names, file being recorded all refused), delete
  one (also the file in the player) and two at once, record/stop with the
  list following, schedule save and refusal, settings save and refusal,
  device-missing banner (wrong device name). Text contrast checked: all at
  least 4.5:1 in both modes. Installed 2026-12-05 21:58 with the install
  script as it was before d9cd567 (so `powercfg` was NOT run); a 13 s
  recording on the M-Track in the installed service then played back and
  seeked in the page.
  **Open:** (1) meters and waveform only seen with silence (no sound source),
  as in stage a; (2) the Download button was checked by its HTTP headers,
  not by saving a file in a browser; (3) not tried on a real phone (needs the
  LAN, after the password); (4) once in a run of tests, playing the file
  being recorded ended a few KB early (curl exit 18) while the writer was
  flushing; repeats were fine; (5) whether delete should go to a "Deleted"
  folder for a while instead of being permanent: ask the sound team.
- [x] **d.5. Master and sections, and the waveform player** (see "UI
  direction"). Waveforms are decoded by Windows Media Foundation (already
  there through NAudio, no new package) on one lowest-priority thread, read
  in 1 MB pieces, cached in `C:\ProgramData\SoundRecorder\waveforms`; the
  file being recorded is read as far as it goes and refreshed. Section
  files hang under their master in the Files list; deleting a master keeps
  them (the confirm says so); a recording in progress cannot be cut; saves,
  replaces and refusals go in the log. Cuts land on the nearest MP3 frame
  (about 26 ms).
  Tested on a spare port with scratch folders: a 70-minute file (waveform
  12 s the first time, 18 ms after); three 70-minute decodes during a
  recording lost no audio (file length matched the elapsed time); scrub by
  mouse, touch and arrow keys; zoom by buttons, wheel and a simulated pinch,
  with the 13 ms values loading when zoomed in; start/end by buttons, S/E
  keys, right-click menu and a simulated long press; tab drags; "hear the
  end" stops on the end; two sections with a gap saved with lengths
  matching the marks (start within 12 ms); replace confirm; refusals
  (overlap, since allowed; under a second, no end, whole recording, bad name, same name
  twice); reopen after reload; rename moves marks and cache; 375 px and
  wide, light and dark; live waveform red/green kept after a reload.
  Installed 2026-12-05 22:58 (with the install script minus its `powercfg`
  lines, which the developer has not approved); on the installed page a section
  of the real 43 s recording `Recording_2026-12-05_2233.mp3` was cut (15.4 s,
  as marked), listed under its master, and played.
  **Open:** (1) not tried on a real phone or with a real finger (touch was
  simulated); (2) only test tones and silence, no real programme; (3) the
  test recordings and a saved section file are still in
  `C:\Recordings` for the developer to delete; (4) the `powercfg` lines in
  `install-service.ps1` have still never run.
  **File viewer** (2026-12-05, after d.5): the bottom player is gone; tapping
  a recording opens `#file/<name>` (`#sections/<name>` still works). Tested
  on the spare port: open from Files and from the latest list, play, leave
  (by the back link, another tab, or moving to another file) stops and lets
  go of the file, browser Back reopens it paused, section file without
  section tools, rename (refusal and success, address follows), delete from
  the viewer returns to the list, tick-two delete, replace confirm; 375 px
  and wide. The delete and replace confirms act on the button pressed: in
  one long-used browser tab the dialog's close event never fired, so
  Delete did nothing until this change. Installed 23:15 and checked on the
  real page: open, play, switch to Record stops it.
  **Scrub audio** (asked 2026-12-06): dragging the play head or
  a section mark plays ~90 ms faded bits of the sound under it, about every
  0.1 s, silent when held still; playback pauses for the drag and carries
  on from the new place; an arrow-key step while paused plays one bit.
  `scrub.js` reads the file's layout once (constant-bitrate MP3 or 16-bit
  WAV), fetches 0.5 s pieces by range request and decodes them in the
  browser. Variable-bitrate MP3s (only from elsewhere) and any failure stay
  silent. Tested on a spare port in Edge with a 38-minute talk (pieces
  match the waveform within 13 ms), an own MP3 and a WAV: mouse drag,
  simulated touch drag, arrow keys, leaving the viewer. **Open:** nobody
  has listened to it; not tried in Safari (iPhone/Mac), with a real finger,
  or on a section-mark drag. Installed 2026-12-06 00:58 (with
  `-SkipPowerSettings`); a drag on the installed page played bits. Seen in passing: an MP3
  with a large ID3 tag (the imported talk) lists as "0 s" in Files.
- [x] **Add time to a scheduled recording** (asked 2026-12-05).
  While the schedule is recording, the Record screen shows "+10 min" and
  "+30 min" buttons (`POST /api/schedule/extend`, `Scheduler.AddTime`). Each
  press moves this one recording's stop later; the total is capped at
  `Scheduler.MaxExtraMinutes` (180) so it can never run forever. The added
  time lives in `schedule-state.json`, so it survives a restart, and is
  forgotten when the recording ends or Stop is pressed. Tested on a spare
  port: refusals (not a scheduled recording, bad minutes, over the cap),
  recording carried on past the slot's end, a hard kill during the added
  time resumed in a new file, and Stop ended it for good; and (2026-12-06,
  with the stop countdown) a recording with a minute added ran to the new
  end and stopped by itself on the second. **Open:** no cases for it in
  `tests/ScheduleCheck` (that project has only the pure arithmetic;
  `Scheduler` needs the audio engine).
- [x] **Countdown to a scheduled start** (asked 2026-12-06).
  In the last 15 minutes before a slot starts, the Record screen shows
  "Recording starts by itself in 4:32", the start time and slot, and "No
  need to press Record"; red in the last 10 s, then "Starting now...".
  The count comes from the recorder's clock, never the browser's: every
  live update (`/ws`, 20 a second) carries `startsInMs`, measured when it
  is sent, from `ScheduleStatus.NextStart`. If the M-Track is missing it
  says so in the box (amber); if a manual recording is running it says
  the slot will not stop it. Hidden while the feed is lost (a frozen count
  would mislead) and while the schedule is recording. Tested on a spare
  port: count matched the recorder's seconds exactly and recording began
  at :00; phone and wide, light and dark. Installed 2026-12-06 00:32; the
  real feed's count to the 10:55 slot was exact.
  **Countdown to the stop** (same day): in the last 10 minutes of a
  scheduled recording the box around "+10 min" / "+30 min" reads
  "Recording stops by itself in 9:45" (amber; red in the last minute, then
  "Stopping now..."), from `stopsInMs` in the live feed
  (`ScheduleStatus.StopsAtTime`, added time included). Adding time moves
  the count at once (above 10 minutes it hides until it is back under).
  Not shown for manual recordings (no end). Tested on a spare port: count
  matched the recorder's seconds, stop at :00 exactly with a minute added,
  a real click on +10 min (stop 00:49 to 00:59, count back at 9:59);
  phone dark and wide light. Installed 2026-12-06 00:50.
  **Open:** neither countdown yet seen on the booth screen at a real slot.
  **Overlapping sections** (2026-12-06): tested on a spare port with a
  copy of the 43 s recording: three nested sections (2-40 s, 10-30 s,
  15-18.5 s) saved through the API as 38 s, 20 s and 3.5 s files; on the
  page the S/E flow, start correction, end correction, a real mouse drag
  of a start past another (list renumbers), the menu's end choices,
  "inside section N", and the marks kept after reload. Installed
  2026-12-06 00:38 (with `-SkipPowerSettings`, together with the
  countdown); the installed page serves the new code and the M-Track is
  found. Not yet used on a real recording, or with a finger.
- [ ] **e. Auto level (Off / Gentle / Stronger), low-cut filter (Off / 80 /
  120 Hz), record lock, password** (also WAV as a format; add these to
  `SettingsStore`).
  **Password part done** (2026-12-05, commits 2b4b91f, eff4b90, 1536c84).
  Booth needs none; other devices get a sign-in screen (one box, "Stay
  signed in on this device" ticked = 30 days, else 12 h and until the
  browser closes). Set and changed only at the booth, in Settings (at least
  8 characters); a change signs every other device out and ends their live
  feed. Wrong passwords cost 1 s each; after 5 in a row sign-in pauses for
  1, 2, 4, 8, then 15 minutes (all devices; the booth is never affected);
  each is logged with the device's address. Sessions survive a restart.
  Tested on a spare port with scratch folders (`Recorder__OpenUrl=
  http://localhost:18080`, `Recorder__RemoteTestAddress=127.0.0.2` to act as
  another device, `curl --interface 127.0.0.2`): 401 on all 16 API routes
  and `/ws` without a session; booth 200 with none; other-website Origin,
  missing header and a look-alike Host refused; sign-in, wrong password,
  pause after 5, right password refused while paused; sign out; password
  change signs others out (an open page went to the sign-in screen by
  itself); sessions kept across a hard kill; first password switches
  listening without a restart; sign-in screen and Settings panel in the
  browser pane. The developer set the password and ran the firewall script themself
  (2026-12-06 00:07; rule read back, Tailscale addresses only), then opened
  `http://<pc-name>:8080` from a Mac over Tailscale and signed in.
  **Open:** (1) not yet tried from a real phone, and not yet shown from a
  device WITHOUT Tailscale that the Wi-Fi address is refused;
  (2) anyone on the tailnet can make sign-in pause for everyone by guessing
  (the booth is unaffected); (3) the password panel is only at the booth.
  **Sound part done** (2026-12-06, commits 6f9074d, 88c8ac7). Settings:
  File type (MP3 192/256/320 or WAV 16-bit 44.1 kHz), Low-cut (**Off by
  default**: the feed is a finished mix from a desk with its own low-cuts,
  and this 24 dB/octave filter at 80 Hz takes 10 dB off 60 Hz, so bass and
  kick get lighter; turn it on if rumble shows up), Auto level (Gentle by
  default), Hold to stop (**on by default**: a missed recording is the failure
  to avoid; it costs two seconds). All fixed when a recording starts.
  `RecordingSession` runs a fresh `AudioProcessor` per file on the capture
  thread, on the recorded input only (a one-channel processor on input 1 or
  2; stereo gets one linked gain), through a preallocated buffer; if it ever
  throws, that block stays raw, the rest of the file is unprocessed and the
  log says so once. Meters: the recorded input shows the processed sound
  while recording (what goes into the file); the unrecorded input, and
  everything when idle, shows the M-Track as it is (what the gain knob sets).
  Auto level starts at 0 dB in each file (it does not run between
  recordings). The Record page shows "Sound: low-cut off, auto level: +4
  dB". WAV keeps its header current: after each 2 s flush the audio is on
  disk first, then the two sizes, so a power cut leaves a WAV that opens
  (at most 2 s short); near 2 GB (6 h 45 min mono) it carries on in a new
  file. Waveforms read WAV directly; sections stay MP3-only with a plain
  message. Hold to stop: 2 s with a red fill; mouse and finger by pointer
  events, keyboard by holding Space or Enter; a screen reader's click asks
  "Stop the recording now?"; `/api/record/stop` itself is unchanged.
  Tested: `tests/RecordingPathCheck` (new, 44 checks: Off/Off is
  sample-exact for input 1, input 2 and stereo; 80/120 Hz take 24/38 dB
  off 40 Hz and leave 1 kHz alone; Gentle lifts -32 dB to -24.8, Stronger
  to -21.8, readout matches the file; peaks stay under -1 dBFS; stereo
  gain linked; the unrecorded input untouched; MP3 the same; an unfinished
  WAV opens in NAudio and Windows; WAV waveform; old settings.json loads)
  plus the four existing checks. On a spare port (no live sound, see
  below): settings save, refusals and survive a restart; hold by real
  click and Space/Enter taps (hint, no stop), simulated mouse, touch and
  key holds (stop), short holds (no stop), confirm no/yes; hard kill
  mid-WAV resumed in a new WAV; WAV list, play, download, range, waveform;
  375 px and wide, light and dark. Installed 2026-12-06 00:01 (with
  `-SkipPowerSettings`); on the M-Track a 15 s MP3 and a 10 s WAV (80 Hz,
  Stronger): WAV header 1.4 s behind mid-recording, exact at the end, 10.12
  s on disk for 10.11 s elapsed. Settings put back to the defaults.
  **Open:** (1) **nobody has heard it**: with no sound source, pumping, the
  filter and the targets are unjudged; when on the mixer, listen for the
  level swelling up in pauses or after applause, a quiet reader being
  lifted too much (hiss, room noise), a loud song being held down, the
  limiter flattening drum hits, and thin bass with the low-cut on; watch
  the "auto level" readout while doing it; (2) processes started from the
  Claude app cannot see the M-Track any more (no capture devices at all),
  so spare-port tests had no live audio; the real capture path was checked
  only in the installed service; (3) the processing-failure fallback and
  the 2 GB WAV roll-over are untested; (4) hold to stop not tried with a
  real finger or a screen reader.
- [x] **Windows settings for drop-off** (part of f, pulled forward,
  2026-12-05). `scripts\harden-windows.ps1` (admin; `-DryRun` to look; log in
  `C:\ProgramData\SoundRecorder\hardening-log.txt`), from the developer's answers:
  Windows Update stays automatic but installs Tuesdays 03:00, no automatic
  restart while someone is signed in, active hours 06:00 to midnight; power
  button and sleep key do nothing; booth screen never turns off; Remote
  Desktop on with its firewall rules limited to Tailscale addresses
  (`100.64.0.0/10`, `fd7a:115c:a1e0::/48`). All read back correctly.
  **Open:** Remote Desktop is on but was not yet listening on 3389 (no
  restart since); check after the next restart, then test over Tailscale
  once the developer has installed it (key expiry off for this PC). Also applied,
  with the switches `-NoDriverUpdates -HideSleep -NoFastStartup` (use all
  three if the script is ever re-run): no driver updates through Windows
  Update, Sleep hidden from the Start menu, hibernate and fast startup off.
  **Tailscale** 1.106.4 is installed and signed in by the developer (key
  expiry disabled, "Run unattended" on; name and address in
  `CLAUDE.local.md`). The PC was renamed; Winlogon `DefaultDomainName` was
  updated to match so automatic sign-in keeps working (redo this after any
  rename). **Proven at the restart of 2026-12-05 23:20:** the PC came up
  with its new name, signed in by itself 9 s after boot, the service was up
  11 s after boot and the page was open and maximised 28 s after boot;
  Remote Desktop is now listening on 3389 with its firewall rules still
  limited to Tailscale; Tailscale came back online with the same address.
  **Remote access proven (2026-12-05 23:34):** the developer connected from
  a Mac (Microsoft's "Windows App", by the PC's name) over Tailscale on a
  phone hotspot, ticked "Run unattended" in Tailscale, then unplugged the
  monitor and pulled the power. Windows logged event 41, the PC switched
  itself on, the service was up 10 s after boot, automatic sign-in and the
  page 29 s after boot, and the Mac connected again over the hotspot. No
  recording was running at the time (resume after a power cut was proven
  earlier). **Open:** getting the booth screen back after a remote session
  without a restart: before disconnecting, hand the session back from an
  elevated prompt in the remote session with
  `tscon $((Get-Process -Id $PID).SessionId) /dest:console` (untested); the
  site's own network has not been tried.
  **No port forwarding**, including for Remote Desktop: if anyone else
  needs access, share the PC with them through Tailscale instead. The
  machine-specific readiness audit is kept locally in `docs/private/` (not
  in git).
- [ ] **f. Windows hardening** (sleep, updates, power, firewall rule for LAN,
  network profile, kiosk browser, and a **Windows level guard**: the service
  checks the M-Track endpoint's Windows recording level and mute and puts them
  back if anything changes them).
- [ ] Multi-hour soak recording before f.
- [ ] One-page booth guide for the sound team (draft in `docs/private/booth-guide.md`, not in git; `README.md` is the public description of the project).

By hand, for the developer: set the M-Track gain once; Tailscale. BIOS "restore on
AC power loss" is set to Power On and proven (2026-12-05). Recheck it if the
BIOS is ever reset or the CMOS battery dies: the booth guide should say so.

Keep this status section current when a stage is finished or a decision changes.
