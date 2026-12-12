namespace SoundRecorder;

/// <summary>What the page shows about the schedule. Every text is ready to display.</summary>
public sealed record ScheduleStatus(
    string? Now,          // what the schedule is doing right now, or null
    bool NowIsProblem,    // Now needs attention (manual recording will not stop by itself, or start failed)
    string Next,          // "Next recording: Sunday at 10:00 (tomorrow)" or "No recordings are scheduled."
    int[] ActiveSlots,    // slot numbers (1-6) whose time is now
    string? ClockWarning,
    string? StopsAt = null,      // "12:20": when the scheduled recording in progress stops, or null
    int ExtraMinutes = 0,        // minutes added by hand to this scheduled recording so far
    int CanAddMinutes = 0,       // how many more may be added (0: the buttons are not offered)
    string? NextAt = null,       // "10:00 (slot 1, Sunday 10:00 to 11:30)": for the countdown
    [property: System.Text.Json.Serialization.JsonIgnore]
    // When the next recording starts. The live feed turns it into milliseconds
    // to go on this PC's clock, so no browser clock is involved.
    DateTimeOffset? NextStart = null,
    [property: System.Text.Json.Serialization.JsonIgnore]
    // When the scheduled recording in progress stops (added time included);
    // the live feed turns it into milliseconds to go, like NextStart.
    DateTimeOffset? StopsAtTime = null);

/// <summary>
/// The scheduler. Once a second it asks "should a slot be recording right
/// now?" and starts or stops the recording to match. Because it works from
/// the clock rather than from start and stop events, carrying on after a
/// restart and daylight saving need no special handling.
///
/// Manual versus schedule (defaults, easy to change; see the README):
///  * Stop pressed during a slot: stays stopped until that slot (and any slot
///    joined on to it) ends, even across a restart.
///  * A manual recording already running when a slot starts carries on in
///    the same file; the slot's stop time does not end it.
///  * A once-only slot runs once, then switches itself off.
///  * Overlapping or back-to-back slots make one continuous recording.
///  * Extra time can be added by hand to a scheduled recording in progress
///    ("+10 min"). It moves the stop of this one recording later, never more
///    than MaxExtraMinutes in total, is remembered across a restart, and is
///    forgotten when the recording ends or Stop is pressed.
/// </summary>
public sealed class Scheduler : BackgroundService
{
    private static readonly TimeSpan HeartbeatEvery = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ClockCheckEvery = TimeSpan.FromMinutes(15);

    private readonly AudioEngine _engine;
    private readonly ScheduleStore _store;
    private readonly ActivityLog _log;
    private readonly ClockCheck _clock;
    private readonly TimeZoneInfo _tz = TimeZoneInfo.Local;

    private readonly object _gate = new();
    private DateTimeOffset? _stoppedUntil;
    /// <summary>The most extra time that can be added to one scheduled recording, so it can never run on forever.</summary>
    public const int MaxExtraMinutes = 180;
    private DateTimeOffset? _extendedUntil;
    private int _extraMinutes;
    private string? _extendedLabel;
    private DateTimeOffset _lastHeartbeat = DateTimeOffset.MinValue;
    private bool _started;
    private bool _firstTick = true;
    private bool _startFailing;
    private bool _manualNoted;
    private HashSet<string> _covering = new();
    private string? _runLabel;
    private volatile ScheduleStatus _status = new(null, false, "Checking the schedule...", Array.Empty<int>(), null);

    public Scheduler(AudioEngine engine, ScheduleStore store, ActivityLog log, ClockCheck clock)
    {
        _engine = engine;
        _store = store;
        _log = log;
        _clock = clock;
    }

    public ScheduleStatus Status => _status;

    public TimeZoneInfo TimeZone => _tz;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // The manual-recording note must be read first, so a manual
            // recording that is carrying on after a restart wins over a slot.
            await _engine.Ready.WaitAsync(stoppingToken);
            StartUp();
            _ = Task.Run(() => ClockLoop(stoppingToken), stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    Tick(DateTimeOffset.UtcNow);
                }
                catch (Exception ex)
                {
                    _log.Write("PROBLEM: schedule check failed: " + ex.Message);
                }
                // Wake just after each whole second, so slots start on time.
                int ms = 1000 - DateTime.UtcNow.Millisecond + 20;
                await Task.Delay(ms, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            lock (_gate)
                if (_started) SaveState(DateTimeOffset.UtcNow);
        }
    }

    private async Task ClockLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { _clock.Run(); } catch { }
            try { await Task.Delay(ClockCheckEvery, ct); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Read the saved state and say in the log which slots were missed while the recorder was off.</summary>
    private void StartUp()
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            var state = _store.LoadState(out bool damaged);
            if (damaged)
                _log.Write($"PROBLEM: the file {_store.StateFileName} could not be read. If Stop had been pressed during a scheduled slot, the slot may record again.");
            _stoppedUntil = state.StoppedUntil > now ? state.StoppedUntil : null;
            if (state.ExtendedUntil > now && _stoppedUntil == null)
            {
                _extendedUntil = state.ExtendedUntil;
                _extraMinutes = Math.Clamp(state.ExtraMinutes, 0, MaxExtraMinutes);
                _extendedLabel = state.ExtendedLabel;
            }

            if (state.LastSeen is { } seen && seen < now)
            {
                var from = seen < now.AddDays(-8) ? now.AddDays(-8) : seen;
                var slots = _store.Slots;
                foreach (var o in ScheduleMath.Occurrences(slots, _tz, from, now))
                {
                    if (o.End > now) continue; // still running: picked up below
                    _log.Write($"PROBLEM: slot {o.Slot + 1} ({ScheduleMath.Describe(slots[o.Slot])}, {o.Date:MMM d}) was missed or cut short, " +
                               $"because the recorder was not running between {Local(seen)} and {Local(now)}.");
                }
            }
            _started = true;
        }
    }

    /// <summary>One look at the clock. Public so it can be driven with any time in a check.</summary>
    public void Tick(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!_started) return; // not before the saved state has been read
            var slots = SwitchOffFinishedOnceSlots(_store.Slots, now);
            var run = ScheduleMath.RunAt(slots, _tz, now);

            // Added time that has run out is forgotten; the recording then
            // stops below like any slot that has ended.
            if (_extendedUntil <= now) ClearExtension(now);

            if (run is { } r)
            {
                var covering = r.Parts.Where(o => o.Covers(now)).ToList();
                var keys = covering.Select(o => $"{o.Slot}@{o.Start.UtcTicks}").ToHashSet();
                var joining = covering.Where(o => _covering.Count > 0 && !_covering.Contains($"{o.Slot}@{o.Start.UtcTicks}")).ToList();
                string label = string.Join(" and ", covering.Select(o => ScheduleMath.Describe(slots[o.Slot])));

                if (_stoppedUntil > now)
                {
                    // Stop was pressed during this slot: leave it stopped.
                }
                else if (_engine.ManualRecordingWanted)
                {
                    if (!_manualNoted)
                        _log.Write($"Scheduled time {label} has started while a manual recording is running. " +
                                   "That recording carries on in the same file and will NOT stop by itself: press Stop when finished.");
                    _manualNoted = true;
                }
                else if (!_engine.IsRecording)
                {
                    bool late = now - covering.Min(o => o.Start) > TimeSpan.FromSeconds(10);
                    if (late && _firstTick)
                        _log.Write($"The recorder started during the scheduled time {label}. Recording the rest of it in a new file.");
                    string reason = "schedule: " + label + (late ? ", started late" : "");
                    var (ok, _) = _engine.StartScheduled(reason, logFailure: !_startFailing);
                    if (ok)
                    {
                        _startFailing = false;
                    }
                    else if (!_startFailing && !_engine.IsRecording && !_engine.ManualRecordingWanted)
                    {
                        _startFailing = true;
                        _log.Write($"PROBLEM: the scheduled recording ({label}) could not start. The recorder will keep trying every second.");
                    }
                }
                else if (_engine.IsScheduledRecording)
                {
                    foreach (var o in joining)
                        _log.Write($"Scheduled time {ScheduleMath.Describe(slots[o.Slot])} starts while the schedule is already recording: carrying on in the same file.");
                }

                _covering = keys;
                _runLabel = label;
            }
            else if (_extendedUntil > now)
            {
                // The slot's own time is over, but time was added by hand:
                // keep recording. After a restart, carry on in a new file.
                string label = _extendedLabel ?? _runLabel ?? "slot";
                if (!_engine.IsRecording && !_engine.ManualRecordingWanted)
                {
                    if (_firstTick)
                        _log.Write($"The recorder started during the extra time added to {label}. Recording the rest of it in a new file.");
                    var (ok, _) = _engine.StartScheduled($"schedule: {label}, extra time, started late", logFailure: !_startFailing);
                    if (ok) _startFailing = false;
                    else if (!_startFailing && !_engine.IsRecording && !_engine.ManualRecordingWanted)
                    {
                        _startFailing = true;
                        _log.Write($"PROBLEM: the scheduled recording ({label}, extra time) could not start. The recorder will keep trying every second.");
                    }
                }
                _covering = new();
                _runLabel = label;
            }
            else
            {
                if (_engine.IsScheduledRecording)
                    _engine.StopScheduled($"schedule: {_runLabel ?? "slot"} has ended");
                _covering = new();
                _runLabel = null;
                _manualNoted = false;
                _startFailing = false;
                // The stopped slot is over (or was removed from the schedule):
                // forget the Stop, so a later or newly added slot records.
                if (_stoppedUntil != null)
                {
                    _stoppedUntil = null;
                    SaveState(now);
                }
            }

            _firstTick = false;
            if (now - _lastHeartbeat >= HeartbeatEvery) SaveState(now);
            _status = BuildStatus(slots, run, now);
        }
    }

    /// <summary>
    /// The Stop button. If a slot's time is now, the schedule leaves the
    /// recording stopped until that slot ends, and remembers this on disk.
    /// </summary>
    public (bool Ok, string Message) StopPressed()
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            var slots = _store.Slots;
            string reason = "manual";
            // Stop ends any added time too: the recording must not start again.
            bool hadExtra = _extendedUntil != null;
            _extendedUntil = null;
            _extraMinutes = 0;
            _extendedLabel = null;
            if (hadExtra) SaveState(now);
            if (ScheduleMath.RunAt(slots, _tz, now) is { } run)
            {
                _stoppedUntil = run.End;
                SaveState(now);
                reason = $"Stop pressed during a scheduled time; the schedule will not start recording again before {ScheduleMath.Until(run.End, _tz, now)}";
            }
            var result = _engine.StopRecording(reason);
            _status = BuildStatus(slots, ScheduleMath.RunAt(slots, _tz, now), now);
            return result;
        }
    }

    /// <summary>
    /// The "+10 min" button: move the stop of the scheduled recording in
    /// progress later. Only while the schedule itself is recording, and never
    /// more than MaxExtraMinutes in total for one recording.
    /// </summary>
    public (bool Ok, string Message) AddTime(int minutes) => AddTime(minutes, DateTimeOffset.UtcNow);

    public (bool Ok, string Message) AddTime(int minutes, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (minutes < 1 || minutes > 60)
                return (false, "Time can be added 1 to 60 minutes at a time.");
            if (!_started || !_engine.IsScheduledRecording)
                return (false, "Time can only be added while a scheduled recording is running.");

            var slots = _store.Slots;
            var run = ScheduleMath.RunAt(slots, _tz, now);
            if (_extendedUntil <= now) ClearExtension(now);
            if (run == null && _extendedUntil == null)
                return (false, "The scheduled recording is just ending, so no time can be added.");
            if (_extraMinutes + minutes > MaxExtraMinutes)
                return (false, $"No more time can be added: this recording already has {_extraMinutes} extra minutes, " +
                               $"and the most allowed is {MaxExtraMinutes}. Press Record after it stops to carry on by hand.");

            // Add to whichever is later: the slot's own end or the time added so far.
            var from = run?.End ?? now;
            if (_extendedUntil > from) from = _extendedUntil.Value;
            _extendedUntil = from.AddMinutes(minutes);
            _extraMinutes += minutes;
            if (run is { } r)
                _extendedLabel = string.Join(" and ", r.Parts.Where(o => o.Covers(now)).Select(o => ScheduleMath.Describe(slots[o.Slot])));
            _extendedLabel ??= _runLabel ?? "slot";
            SaveState(now);

            string until = ScheduleMath.Until(_extendedUntil.Value, _tz, now);
            _log.Write($"Added {minutes} minutes to the scheduled recording ({_extendedLabel}). It now stops at {until} " +
                       $"({_extraMinutes} extra minutes in total).");
            _status = BuildStatus(slots, run, now);
            return (true, until);
        }
    }

    private void ClearExtension(DateTimeOffset now)
    {
        if (_extendedUntil == null) return;
        _extendedUntil = null;
        _extraMinutes = 0;
        _extendedLabel = null;
        SaveState(now);
    }

    private List<ScheduleSlot> SwitchOffFinishedOnceSlots(List<ScheduleSlot> slots, DateTimeOffset now)
    {
        bool changed = false;
        for (int i = 0; i < slots.Count; i++)
        {
            var s = slots[i];
            if (!s.Enabled || s.Repeat) continue;
            bool finished = !ScheduleMath.TryParseDate(s.OnceDate, out var d) ||
                            ScheduleMath.OccurrenceOn(s, i, d, _tz) is not { } o || o.End <= now;
            if (finished && _store.SwitchOff(i, s.OnceDate!))
            {
                _log.Write($"Slot {i + 1} ({ScheduleMath.Describe(s)}) was a once-only recording and its time is over, so it has been switched off.");
                changed = true;
            }
        }
        return changed ? _store.Slots : slots;
    }

    private ScheduleStatus BuildStatus(List<ScheduleSlot> slots,
        (DateTimeOffset Start, DateTimeOffset End, List<Occurrence> Parts)? run, DateTimeOffset now)
    {
        string? text = null;
        bool problem = false;
        int[] active = Array.Empty<int>();
        string? stopsAt = null;
        DateTimeOffset? stopsAtTime = null;
        if (run is { } r)
        {
            var covering = r.Parts.Where(o => o.Covers(now)).ToList();
            active = covering.Select(o => o.Slot + 1).Distinct().ToArray();
            string label = string.Join(" and ", covering.Select(o => ScheduleMath.Describe(slots[o.Slot])));
            string until = ScheduleMath.Until(r.End, _tz, now);
            if (_stoppedUntil > now)
                text = $"Scheduled time {label}: stopped by hand. The schedule will not start recording again before {until}.";
            else if (_engine.ManualRecordingWanted)
            {
                text = $"Scheduled time {label} is now, but a manual recording is running: it will NOT stop by itself. Press Stop when finished.";
                problem = true;
            }
            else if (_engine.IsScheduledRecording)
            {
                var end = _extendedUntil > r.End ? _extendedUntil.Value : r.End;
                stopsAtTime = end;
                stopsAt = ScheduleMath.Until(end, _tz, now);
                text = $"Recording for the schedule ({label}). Stops by itself at {stopsAt}{ExtraNote()}.";
            }
            else
            {
                text = $"Scheduled time {label} is now, but the recording has not started. See the message above.";
                problem = true;
            }
        }
        else if (_extendedUntil > now)
        {
            string label = _extendedLabel ?? "slot";
            if (_engine.IsScheduledRecording)
            {
                stopsAtTime = _extendedUntil.Value;
                stopsAt = ScheduleMath.Until(_extendedUntil.Value, _tz, now);
                text = $"Recording for the schedule ({label}). Stops by itself at {stopsAt}{ExtraNote()}.";
            }
            else if (!_engine.ManualRecordingWanted)
            {
                text = $"Extra time was added to {label}, but the recording has not started. See the message above.";
                problem = true;
            }
        }
        int canAdd = stopsAt != null ? MaxExtraMinutes - _extraMinutes : 0;

        var next = ScheduleMath.NextStart(slots, _tz, now);
        string nextText = next is { } n
            ? $"Next recording: {ScheduleMath.When(n.Start, _tz, now)} (slot {n.Slot + 1}, {ScheduleMath.Describe(slots[n.Slot])})"
            : "No recordings are scheduled.";
        string? nextAt = next is { } m
            ? $"{ScheduleMath.Until(m.Start, _tz, now)} (slot {m.Slot + 1}, {ScheduleMath.Describe(slots[m.Slot])})"
            : null;

        return new ScheduleStatus(text, problem, nextText, active, _clock.Warning, stopsAt, _extendedUntil != null ? _extraMinutes : 0, canAdd,
            nextAt, next?.Start, stopsAtTime);
    }

    private string ExtraNote() => _extendedUntil != null && _extraMinutes > 0 ? $" ({_extraMinutes} minutes added)" : "";

    private void SaveState(DateTimeOffset now)
    {
        try
        {
            _store.SaveState(new ScheduleState(_stoppedUntil, now, _extendedUntil, _extraMinutes, _extendedLabel));
            _lastHeartbeat = now;
        }
        catch (Exception ex)
        {
            // Retry at the next heartbeat; only worth a log line if a Stop is at stake.
            _lastHeartbeat = now;
            if (_stoppedUntil != null)
                _log.Write($"PROBLEM: could not save {_store.StateFileName} ({ex.Message}). If the recorder restarts, the stopped slot may record again.");
        }
    }

    private string Local(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, _tz).ToString("yyyy-MM-dd HH:mm");
}
