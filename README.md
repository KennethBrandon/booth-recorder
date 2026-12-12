<p align="center">
  <img src="src/Recorder/wwwroot/favicon.svg" alt="Booth Recorder icon: a red record dot beside three green level bars" width="112">
</p>

<h1 align="center">Booth Recorder</h1>

<p align="center"><b>Turn a small Windows PC and a USB audio interface into a recorder that
records every scheduled event by itself and never needs a button pressed.</b></p>

![The file viewer: a recording's waveform with four named sections marked on it, ready to save as separate files](docs/images/file-viewer.png)

Hardware recorders get old, eat SD cards, and depend on someone remembering to
press Record. Booth Recorder runs as a Windows service on a small PC in the
rack. It records the mixer's output on a schedule, keeps going through power
cuts and unplugged cables, and lets anyone on the team find, trim and download
recordings from a web page, at the desk or from home.

It was built for one job and built to be boring: **a missed recording is the
failure it exists to prevent.**

<p align="center">
  <img src="docs/images/record-phone-dark.png" alt="The Record screen on a phone during a scheduled recording: a red RECORDING badge, the running time, the file name, when it will stop by itself, buttons to add 10 or 30 minutes, the input meters, a live waveform, a solid red Recording button and a Hold to stop button" width="280">
  &nbsp;&nbsp;
  <img src="docs/images/viewer-phone-dark.png" alt="The file viewer on a phone in dark mode: a recording's waveform with numbered section marks, play controls, and Start section here and End section here buttons" width="280">
</p>
<p align="center"><i>Left: a scheduled recording in progress (demo levels). Right: marking sections of a finished recording. Both on a phone, in dark mode.</i></p>

## Who it's for

Any place with a mixing desk and regular events that someone wants recorded:

- **Community halls and venues**: weekly talks, meetings and concerts.
- **Schools and colleges**: lectures, assemblies, debates, performances.
- **Clubs and societies**: speaker evenings, AGMs, open-mic nights.
- **Councils and boards**: public meetings that must be minuted or published.
- **Theatres and rehearsal spaces**: a safety recording of every show.
- **Small studios and podcasts**: a recorder that is always on and always ready.

It works especially well where the people at the desk are **volunteers, not
engineers**. Every screen and every line in the log is plain English, and the
page needs no training beyond "it's already recording".

## Why it's useful

- **It records by itself.** Six weekly schedule slots, correct across daylight
  saving changes, on a clock synced to internet time. A countdown shows when the
  next recording starts, and a stop countdown lets anyone add 10 or 30 minutes
  if an event overruns.
- **It survives the things that go wrong.** Audio is written to disk
  continuously. After a power cut or crash the PC boots, the service starts
  with nobody signed in, and recording resumes in a new file. Proven by pulling
  the plug mid-recording: recording again about 30 seconds later, with nobody
  touching anything. If
  the interface is unplugged it says so loudly, keeps trying, and carries on in
  the same file when it returns.
- **Nobody stops it by accident.** "Hold to stop" needs a two-second press, and a
  manual recording only ends when someone presses Stop.
- **It sounds right without fiddling.** Gentle automatic level control (Off /
  Gentle / Stronger) evens out quiet and loud speakers with a limiter against
  clipping, plus an optional low-cut filter for rumble. MP3 at 192, 256 or
  320 kbps, or WAV; mono or stereo.
- **Finding and sharing recordings is easy.** Recordings are listed by day and
  time. Tap one to see its waveform, zoom in to single words, scrub, and play.
  Mark **sections** (the talk, a performance, a short clip), name them, and
  save each as its own MP3, cut cleanly without re-encoding. The full
  recording is never changed. Download, rename or delete one or several.
- **It works from anywhere, safely.** The same page works on the booth screen,
  a laptop or a phone (light and dark modes). Other devices sign in with a
  password, and remote access goes over [Tailscale](https://tailscale.com),
  with no ports opened to the internet.
- **It keeps Windows out of the way.** Scripts stop update restarts during the
  day, disable sleep and the power button, remove pop-up apps, and open the
  page full screen at sign-in.

## What you need

- A small Windows 11 PC that can stay on (a mini PC is plenty: it was
  developed on a Ryzen 5 with 16 GB of RAM, Windows 11 Pro).
- A USB audio interface fed from the mixer. Developed and tested with an
  M-Audio M-Track Duo. Others should work: set `Recorder:DeviceMatch` to part
  of the device's Windows name.
- The [.NET 10 SDK](https://dotnet.microsoft.com/download) to build it.
- Optional: Tailscale, for access from outside the building.

## Getting started

Build and install (from an elevated PowerShell in the repository folder):

```powershell
dotnet publish src\Recorder\Recorder.csproj -c Release -o publish
.\scripts\install-service.ps1 -Source .\publish
```

Then open <http://127.0.0.1:8080> on the PC. Recordings go to `C:\Recordings`
and the plain-English log to `C:\ProgramData\SoundRecorder\recorder-log.txt`.
The install script is safe to re-run for updates: it refuses while a
recording is running or about to start, and rolls back if the new version
does not come up. (The project was first called Sound Recorder, so the
service and its folders are still named `SoundRecorder`.)

Optional scripts in `scripts\`:

| Script | What it does |
|---|---|
| `install-open-ui.ps1` | Opens the page full screen when the booth user signs in |
| `harden-windows.ps1` | Update hours, no sleep, power button off, Remote Desktop over Tailscale only (`-DryRun` to preview) |
| `remove-bloat.ps1` | Removes apps that pop up over the page (`-DryRun` to preview) |
| `open-to-tailscale.ps1` | Lets Tailscale devices reach the page, and nothing else |

Set a page password in Settings at the PC before opening it to other devices.

## How it's built

One ASP.NET Core project in C#, running as a Windows service, using
[NAudio](https://github.com/naudio/NAudio) for capture and LAME for MP3. The
web page is plain HTML and JavaScript with no build step and nothing loaded
from the internet. Console checks in `tests\` cover the schedule maths,
daylight saving, the sound processing, the MP3 cutter and the waveforms. See
`CLAUDE.md` for the design decisions and how each part was tested.

## Status

Installed and running at one site. The features above have been tested on
the real hardware, including real power cuts. Not yet done: tuning the
automatic level control and low-cut by ear with live programme material,
and trying the page on a range of phones.

## Licence

MIT: see [LICENSE](LICENSE). Use it, change it and share it, including
commercially; keep the copyright notice.

A built copy also contains third-party libraries under their own licences:
[NAudio](https://github.com/naudio/NAudio) and
[NAudio.Lame](https://github.com/Corey-M/NAudio.Lame) (MIT), and the LAME MP3
encoder (`libmp3lame.*.dll`, [LGPL](https://lame.sourceforge.io/license.txt)).
If you hand out a built copy, include those notices.
