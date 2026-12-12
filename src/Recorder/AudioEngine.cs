using System.Buffers;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace SoundRecorder;

public sealed record RecorderStatus(
    string State,
    bool DeviceOk,
    string DeviceName,
    string? DeviceError,
    string? File,
    double ElapsedSec,
    string? StartedAt,
    string? Reason,
    long DiskFreeBytes,
    double RemainingSec,
    int BitrateKbps,
    bool Stereo,
    string InputMode,
    string? LastError,
    string ServerTime,
    string Format,
    int LowCutHz,
    string AutoLevel,
    double? AutoLevelDb,
    bool HoldToStop);

/// <summary>
/// Owns the M-Track. Keeps the input open all the time (so the meter always
/// works), reopens it if it disappears, and feeds the current recording.
/// </summary>
public sealed class AudioEngine : BackgroundService
{
    public const int SampleRate = 44100;
    private const int LevelsPerSecond = 20;
    private const int FramesPerLevel = SampleRate / LevelsPerSecond;
    private const int RingSize = LevelsPerSecond * 60;
    private const int StallMs = 3000;

    private readonly RecorderOptions _opt;
    private readonly ActivityLog _log;

    // Capture device state (touched by the watchdog loop only, except flags).
    private WasapiCapture? _capture;
    private bool _captureIsFloat;
    private int _captureChannels;
    private volatile bool _captureDead;
    private volatile string? _captureDeadReason;
    private long _lastDataTick;
    private volatile bool _deviceOk;
    private volatile string _deviceName = "";
    private volatile string? _deviceError = "Starting up";

    // Level meter, filled on the capture thread.
    private float _pkL, _pkR;
    private double _sqL, _sqR;
    private int _accFrames;
    private readonly object _ringGate = new();
    private readonly float[][] _ring = new float[RingSize][];
    private long _seq;

    // Recording state.
    private readonly object _recGate = new();
    private volatile RecordingSession? _session;
    private volatile bool _sessionScheduled; // the open file was started by the schedule
    private volatile string? _lastError;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The saved "Record was pressed and Stop has not been" note (see
    // RecordingIntent). All three are only touched while holding _recGate.
    private readonly RecordingIntentFile _intentFile;
    private RecordingIntent? _intent;
    private bool _resumeAfterRestart;
    private bool _resumeFailing;
    private bool _processingProblemLogged;

    public AudioEngine(RecorderOptions opt, ActivityLog log)
    {
        _opt = opt;
        _log = log;
        _intentFile = new RecordingIntentFile(opt);
    }

    // ---------------------------------------------------------------- device

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _log.Write("Recorder started.");
        LoadIntent();
        _ready.TrySetResult();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    WatchDevice();
                }
                catch (Exception ex)
                {
                    SetDeviceError("Audio error: " + ex.Message);
                    CloseCapture();
                }

                // Separate from the device check: carrying on a recording must
                // not wait for the M-Track to be ready.
                try
                {
                    WatchSession();
                }
                catch (Exception ex)
                {
                    _lastError = "Recording error: " + ex.Message;
                }
                await Task.Delay(1000, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            // Close the file cleanly but keep the saved intent: if Windows is
            // restarting mid-recording, the recording carries on afterwards.
            if (_session != null) CloseSession("recorder shutting down");
            CloseCapture();
            _log.Write("Recorder stopped.");
        }
    }

    private void WatchDevice()
    {
        if (_capture != null)
        {
            if (_captureDead)
            {
                SetDeviceError("Audio input stopped: " + (_captureDeadReason ?? "device disconnected"));
                CloseCapture();
            }
            else if (Environment.TickCount64 - Volatile.Read(ref _lastDataTick) > StallMs)
            {
                SetDeviceError("Audio input stopped sending sound");
                CloseCapture();
            }
        }

        if (_capture == null) TryOpenCapture();
    }

    private void TryOpenCapture()
    {
        using var enumerator = new MMDeviceEnumerator();
        MMDevice? device = null;
        string wanted = Normalise(_opt.DeviceMatch);
        foreach (var d in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            if (device == null && Normalise(d.FriendlyName).Contains(wanted, StringComparison.OrdinalIgnoreCase))
                device = d;
            else
                d.Dispose();
        }

        if (device == null)
        {
            SetDeviceError("M-Track not found. Check its USB cable.");
            return;
        }

        // Ask Windows for 44.1 kHz stereo. Float first; 16-bit as a fallback.
        var formats = new[]
        {
            WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2),
            new WaveFormat(SampleRate, 16, 2),
        };

        Exception? last = null;
        foreach (var format in formats)
        {
            WasapiCapture? capture = null;
            try
            {
                capture = new WasapiCapture(device, true, 50) { WaveFormat = format };
                capture.DataAvailable += OnData;
                capture.RecordingStopped += OnStopped;
                _captureIsFloat = format.Encoding == WaveFormatEncoding.IeeeFloat;
                _captureChannels = format.Channels;
                _captureDead = false;
                _captureDeadReason = null;
                Volatile.Write(ref _lastDataTick, Environment.TickCount64);
                capture.StartRecording();

                _capture = capture;
                _deviceName = device.FriendlyName;
                bool wasBad = !_deviceOk;
                _deviceOk = true;
                _deviceError = null;
                if (wasBad)
                    _log.Write($"Audio input ready: {device.FriendlyName} ({(_captureIsFloat ? "float" : "16-bit")}, {SampleRate} Hz).");
                return;
            }
            catch (Exception ex)
            {
                last = ex;
                try { capture?.Dispose(); } catch { }
            }
        }

        SetDeviceError("Could not open the M-Track: " + (last?.Message ?? "unknown error"));
    }

    private void CloseCapture()
    {
        var capture = _capture;
        _capture = null;
        if (capture == null) return;
        try
        {
            capture.DataAvailable -= OnData;
            capture.RecordingStopped -= OnStopped;
            capture.StopRecording();
        }
        catch { }
        try { capture.Dispose(); } catch { }
    }

    private void SetDeviceError(string message)
    {
        bool changed = _deviceOk || _deviceError != message;
        _deviceOk = false;
        _deviceError = message;
        if (changed)
            _log.Write("PROBLEM: " + message + (_session != null ? " (recording is waiting for it to come back)" : ""));
    }

    private void OnStopped(object? sender, StoppedEventArgs e)
    {
        _captureDeadReason = e.Exception?.Message;
        _captureDead = true;
    }

    private static string Normalise(string s) => Regex.Replace(s, @"\s+", " ").Trim();

    // ----------------------------------------------------------------- audio

    private void OnData(object? sender, WaveInEventArgs e)
    {
        Volatile.Write(ref _lastDataTick, Environment.TickCount64);

        int ch = _captureChannels;
        int bytesPerFrame = ch * (_captureIsFloat ? 4 : 2);
        int frames = e.BytesRecorded / bytesPerFrame;
        if (frames <= 0) return;

        // Everything downstream works on interleaved stereo float.
        float[] buf = ArrayPool<float>.Shared.Rent(frames * 2);
        var src = e.Buffer.AsSpan(0, frames * bytesPerFrame);
        if (_captureIsFloat)
        {
            var f = MemoryMarshal.Cast<byte, float>(src);
            for (int i = 0; i < frames; i++)
            {
                buf[i * 2] = f[i * ch];
                buf[i * 2 + 1] = ch > 1 ? f[i * ch + 1] : f[i * ch];
            }
        }
        else
        {
            var s = MemoryMarshal.Cast<byte, short>(src);
            for (int i = 0; i < frames; i++)
            {
                buf[i * 2] = s[i * ch] / 32768f;
                buf[i * 2 + 1] = (ch > 1 ? s[i * ch + 1] : s[i * ch]) / 32768f;
            }
        }

        // Low-cut and auto level on the recorded channel(s) before the meter, so
        // while recording the meter shows what goes into the file. When idle, or
        // for the input that is not recorded, it shows the M-Track as it is.
        var session = _session;
        session?.ProcessInPlace(buf, frames);

        Meter(buf, frames);

        if (session != null) session.Enqueue(buf, frames);
        else ArrayPool<float>.Shared.Return(buf);
    }

    private void Meter(float[] buf, int frames)
    {
        for (int i = 0; i < frames; i++)
        {
            float l = buf[i * 2], r = buf[i * 2 + 1];
            float al = MathF.Abs(l), ar = MathF.Abs(r);
            if (al > _pkL) _pkL = al;
            if (ar > _pkR) _pkR = ar;
            _sqL += l * l;
            _sqR += r * r;
            if (++_accFrames >= FramesPerLevel)
            {
                var level = new[]
                {
                    _pkL, _pkR,
                    (float)Math.Sqrt(_sqL / _accFrames), (float)Math.Sqrt(_sqR / _accFrames),
                    // 1 if this sound went into a file: the page keeps each stretch of
                    // the live waveform in the colour it had when it came in.
                    _session != null ? 1f : 0f,
                };
                lock (_ringGate)
                {
                    _ring[_seq % RingSize] = level;
                    _seq++;
                }
                _pkL = _pkR = 0;
                _sqL = _sqR = 0;
                _accFrames = 0;
            }
        }
    }

    /// <summary>Level readings newer than <paramref name="after"/>: [peak1, peak2, rms1, rms2, recorded (1 or 0)] each.</summary>
    public (float[][] Levels, long Last) GetLevelsSince(long after)
    {
        lock (_ringGate)
        {
            long first = Math.Max(after, _seq - RingSize);
            if (first < 0) first = 0;
            int count = (int)(_seq - first);
            var result = new float[count][];
            for (int i = 0; i < count; i++) result[i] = _ring[(first + i) % RingSize];
            return (result, _seq);
        }
    }

    // ------------------------------------------------------------- recording

    /// <summary>
    /// Somebody asked for a recording (the Record button). As well as opening
    /// the file this saves the intent, so the recording survives a restart.
    /// </summary>
    public (bool Ok, string Message) StartRecording(string reason)
    {
        lock (_recGate)
        {
            var result = StartSession(reason);
            if (result.Ok) SaveIntent(new RecordingIntent(reason, DateTimeOffset.Now));
            return result;
        }
    }

    /// <summary>
    /// Somebody asked for the recording to stop (the Stop button). This is the
    /// only thing that clears the saved intent.
    /// </summary>
    public (bool Ok, string Message) StopRecording(string reason)
    {
        lock (_recGate)
        {
            // Forget the intent first, so a crash while the file is being
            // closed cannot bring back a recording that was stopped on purpose.
            ClearIntent();
            return CloseSession(reason);
        }
    }

    // ------------------------------------------------------------- schedule

    /// <summary>Done once the saved manual-recording intent has been read at startup.</summary>
    public Task Ready => _ready.Task;

    /// <summary>A manual recording is running or waiting to carry on (Record pressed, Stop not).</summary>
    public bool ManualRecordingWanted
    {
        get { lock (_recGate) return _intent != null; }
    }

    public bool IsRecording => _session != null;

    /// <summary>The open file was started by the schedule (not by the Record button).</summary>
    public bool IsScheduledRecording
    {
        get { lock (_recGate) return _session != null && _sessionScheduled; }
    }

    /// <summary>
    /// The schedule wants a recording. Does nothing if anything is already
    /// recording or a manual recording is about to carry on. Never saves the
    /// manual intent: the schedule works out from the clock whether to record.
    /// </summary>
    public (bool Ok, string Message) StartScheduled(string reason, bool logFailure)
    {
        lock (_recGate)
        {
            if (_intent != null) return (false, "A manual recording is in progress.");
            if (_session != null) return (false, "Already recording.");
            return StartSession(reason, logFailure, scheduled: true);
        }
    }

    /// <summary>The schedule's slot is over: close the file, but only if the schedule started it.</summary>
    public (bool Ok, string Message) StopScheduled(string reason)
    {
        lock (_recGate)
        {
            if (_session == null || !_sessionScheduled) return (false, "No scheduled recording is running.");
            return CloseSession(reason);
        }
    }

    /// <summary>Open a new file and start feeding it. Does not touch the saved intent.</summary>
    private (bool Ok, string Message) StartSession(string reason, bool logFailure = true, bool scheduled = false)
    {
        lock (_recGate)
        {
            if (_session != null) return (false, "Already recording.");
            try
            {
                Directory.CreateDirectory(_opt.RecordingsDir);
                // The settings are fixed here for the whole file.
                string format = _opt.Format == "wav" ? "wav" : "mp3";
                string path = NextFilePath(DateTime.Now, "." + format);
                string mode = _opt.InputMode;
                int bitrate = _opt.BitrateKbps;
                var processing = SettingsStore.Processing(_opt);
                _session = new RecordingSession(path, SampleRate, mode, format, bitrate, processing, reason);
                _processingProblemLogged = false;
                _sessionScheduled = scheduled;
                _lastError = null;
                _log.Write($"Recording started ({reason}): {Path.GetFileName(path)}, {SettingsStore.DescribeFormat(format, bitrate)} {SettingsStore.Describe(mode)}, " +
                           $"low-cut {SettingsStore.DescribeLowCut(_opt.LowCutHz)}, auto level {processing.AutoLevel.ToString().ToLowerInvariant()}.");
                if (!_deviceOk)
                    _log.Write("PROBLEM: recording started but the audio input is not available yet.");
                return (true, Path.GetFileName(path));
            }
            catch (Exception ex)
            {
                _lastError = "Could not start recording: " + ex.Message;
                if (logFailure) _log.Write("PROBLEM: " + _lastError);
                return (false, _lastError);
            }
        }
    }

    /// <summary>Finish the current file cleanly. Does not touch the saved intent.</summary>
    private (bool Ok, string Message) CloseSession(string reason)
    {
        lock (_recGate)
        {
            var session = _session;
            if (session == null) return (false, "Not recording.");
            _session = null;
            _sessionScheduled = false;

            int dropped = session.Stop();
            long size = 0;
            try { size = new FileInfo(session.FilePath).Length; } catch { }
            _log.Write($"Recording stopped ({reason}): {session.FileName}, {Format(session.Elapsed)}, {size / 1048576.0:0.0} MB.");
            if (dropped > 0)
                _log.Write($"PROBLEM: {dropped} blocks of audio could not be written to {session.FileName}.");
            if (session.Error != null)
            {
                _lastError = $"Problem writing {session.FileName}: {session.Error.Message}";
                _log.Write("PROBLEM: " + _lastError);
            }
            return (true, session.FileName);
        }
    }

    /// <summary>If the disk write fails, close the broken file and carry on in a new one.</summary>
    private void WatchSession()
    {
        lock (_recGate)
        {
            var session = _session;
            if (session?.ProcessingError is { } perr && !_processingProblemLogged)
            {
                _processingProblemLogged = true;
                _log.Write($"PROBLEM: the low-cut filter and auto level stopped working ({perr.Message}). " +
                           $"{session.FileName} carries on recording the sound as it comes in, without them.");
            }

            if (session?.Error != null)
            {
                string reason = session.Reason;
                bool scheduled = _sessionScheduled;
                CloseSession("write error");
                StartSession(reason + ", restarted after write error", scheduled: scheduled);
            }
            else if (session != null && session.Full)
            {
                // A WAV near its 2 GB limit: carry on in a new file (an hour has
                // gone by at least, so the settings of today are fine to use).
                string reason = session.Reason;
                bool scheduled = _sessionScheduled;
                _log.Write($"{session.FileName} has reached the largest size a WAV file can safely have. The recording carries on in a new file.");
                CloseSession("WAV file full");
                StartSession(reason.EndsWith(", continued after WAV file full") ? reason : reason + ", continued after WAV file full", scheduled: scheduled);
            }
            else if (session == null && _intent != null)
            {
                Resume();
            }
        }
    }

    // ---------------------------------------------------- resume after restart

    /// <summary>
    /// At startup: was a recording in progress when the recorder last stopped?
    /// Nothing in here may stop the recorder from starting.
    /// </summary>
    private void LoadIntent()
    {
        lock (_recGate)
        {
            try
            {
                var intent = _intentFile.Load(out bool damaged);
                if (damaged)
                    _log.Write($"PROBLEM: the file {_intentFile.FileName} could not be read, so the recorder is assuming no recording was in progress.");
                if (intent == null) return;

                // Safety cap, so a recording nobody stopped does not come back for ever.
                if ((DateTimeOffset.Now - intent.StartedAt).TotalHours > _opt.ResumeMaxHours)
                {
                    _log.Write($"Recorder restarted. A recording that began at {When(intent.StartedAt)} was never stopped, " +
                               $"but that is more than {_opt.ResumeMaxHours:0.#} hours ago, so it has NOT been continued. Press Record to start a new one.");
                    ClearIntent();
                    return;
                }

                _intent = intent;
                _resumeAfterRestart = true;
            }
            catch (Exception ex)
            {
                _log.Write("PROBLEM: could not check for an interrupted recording: " + ex.Message);
            }
        }
    }

    /// <summary>
    /// A recording is wanted but no file is open: carry on in a new file. Called
    /// once a second until it works, so it does not matter if the disk or the
    /// M-Track is slow to appear after a restart.
    /// </summary>
    private void Resume()
    {
        var intent = _intent!;
        string how = _resumeAfterRestart ? "continued after restart" : "continued";
        var (ok, file) = StartSession($"{intent.Reason}, {how}", logFailure: !_resumeFailing);
        if (ok)
        {
            _log.Write(_resumeAfterRestart
                ? $"Recorder restarted during a recording that began at {When(intent.StartedAt)}. Continuing in a new file: {file}"
                : $"The recording that began at {When(intent.StartedAt)} is continuing in a new file: {file}");
            _resumeAfterRestart = false;
            _resumeFailing = false;
        }
        else if (!_resumeFailing)
        {
            _resumeFailing = true;
            _log.Write($"PROBLEM: the recording that began at {When(intent.StartedAt)} could not be continued yet. The recorder will keep trying every second.");
        }
    }

    private void SaveIntent(RecordingIntent intent)
    {
        _intent = intent;
        _resumeAfterRestart = false;
        _resumeFailing = false;
        try
        {
            _intentFile.Save(intent);
        }
        catch (Exception ex)
        {
            // The recording itself is fine; only the safety net is missing.
            _log.Write($"PROBLEM: could not save {_intentFile.FileName} ({ex.Message}). If the recorder restarts, this recording will not continue by itself.");
        }
    }

    private void ClearIntent()
    {
        _intent = null;
        _resumeAfterRestart = false;
        _resumeFailing = false;
        try
        {
            _intentFile.Clear();
        }
        catch (Exception ex)
        {
            _log.Write($"PROBLEM: could not remove {_intentFile.FileName} ({ex.Message}). The recorder may start recording again by itself after a restart.");
        }
    }

    /// <summary>Time of day, with the date added if it was not today.</summary>
    private static string When(DateTimeOffset t)
    {
        var local = t.LocalDateTime;
        return local.Date == DateTime.Today ? local.ToString("HH:mm") : local.ToString("HH:mm") + " on " + local.ToString("yyyy-MM-dd");
    }

    private string NextFilePath(DateTime now, string extension)
    {
        string name = string.IsNullOrWhiteSpace(_opt.DefaultName) ? "Recording" : _opt.DefaultName.Trim();
        foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        string stem = $"{name}_{now:yyyy-MM-dd}_{now:HHmm}";
        // A name is used once, whatever the format, so an MP3 and a WAV never share a name.
        bool Taken(string s) => File.Exists(Path.Combine(_opt.RecordingsDir, s + ".mp3")) || File.Exists(Path.Combine(_opt.RecordingsDir, s + ".wav"));
        string chosen = stem;
        for (int n = 2; Taken(chosen); n++) chosen = $"{stem}_{n}";
        return Path.Combine(_opt.RecordingsDir, chosen + extension);
    }

    private static string Format(TimeSpan t) => $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}";

    // ---------------------------------------------------------------- status

    public RecorderStatus GetStatus()
    {
        var session = _session;
        long free = 0;
        try
        {
            string root = Path.GetPathRoot(Path.GetFullPath(_opt.RecordingsDir)) ?? @"C:\";
            free = new DriveInfo(root).AvailableFreeSpace;
        }
        catch { }

        int bitrate = session?.BitrateKbps ?? _opt.BitrateKbps;
        double bytesPerSecond = session?.BytesPerSecond ?? RecordingSession.BytesPerSecondFor(_opt.Format, _opt.BitrateKbps, _opt.Stereo);
        // Keep 2 GB back so Windows never runs out of room.
        double remaining = Math.Max(0, free - 2L * 1024 * 1024 * 1024) / bytesPerSecond;

        return new RecorderStatus(
            State: session != null ? "recording" : "idle",
            DeviceOk: _deviceOk,
            DeviceName: _deviceName,
            DeviceError: _deviceError,
            File: session?.FileName,
            ElapsedSec: session?.Elapsed.TotalSeconds ?? 0,
            StartedAt: session?.StartedLocal.ToString("yyyy-MM-dd HH:mm:ss"),
            Reason: session?.Reason,
            DiskFreeBytes: free,
            RemainingSec: remaining,
            BitrateKbps: bitrate,
            Stereo: session?.Stereo ?? _opt.Stereo,
            InputMode: session?.InputMode ?? _opt.InputMode,
            LastError: _lastError,
            ServerTime: DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            Format: session?.Format ?? _opt.Format,
            LowCutHz: session != null ? (int)session.Processing.LowCut : _opt.LowCutHz,
            AutoLevel: session != null ? session.Processing.AutoLevel.ToString().ToLowerInvariant() : _opt.AutoLevel,
            AutoLevelDb: session?.AutoLevelDb is double db ? Math.Round(db, 1) : null,
            HoldToStop: _opt.HoldToStop);
    }
}
