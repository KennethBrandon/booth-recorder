using System.Text;
using System.Text.Json;

namespace SoundRecorder;

/// <summary>What schedule.json holds: always exactly six slots.</summary>
public sealed record ScheduleFile(List<ScheduleSlot> Slots);

/// <summary>
/// The scheduler's own memory, kept in schedule-state.json:
/// <list type="bullet">
/// <item>StoppedUntil: Stop was pressed during a scheduled slot, so the
/// schedule must not start recording again before this instant (the end of
/// that slot). Kept on disk so a restart does not undo the Stop.</item>
/// <item>LastSeen: the recorder was running at this instant. Written every
/// half minute, so after a restart the recorder can tell which slots it missed.</item>
/// </list>
/// </summary>
public sealed record ScheduleState(DateTimeOffset? StoppedUntil, DateTimeOffset? LastSeen,
    // Extra time added by hand to the scheduled recording in progress:
    // record until this instant, how many minutes were added in total, and
    // the slot's description for the log.
    DateTimeOffset? ExtendedUntil = null, int ExtraMinutes = 0, string? ExtendedLabel = null);

/// <summary>
/// Keeps the six slots in schedule.json in the data folder. A missing or
/// damaged file means "no schedules" and never stops the recorder starting.
/// </summary>
public sealed class ScheduleStore
{
    public const int SlotCount = 6;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly object _gate = new();
    private readonly ActivityLog _log;
    private readonly string _path;
    private readonly string _statePath;
    private List<ScheduleSlot> _slots;

    public ScheduleStore(RecorderOptions opt, ActivityLog log)
    {
        _log = log;
        _path = Path.Combine(opt.DataDir, "schedule.json");
        _statePath = Path.Combine(opt.DataDir, "schedule-state.json");
        _slots = Load();
    }

    /// <summary>A copy of the six slots.</summary>
    public List<ScheduleSlot> Slots
    {
        get { lock (_gate) return new List<ScheduleSlot>(_slots); }
    }

    private List<ScheduleSlot> Load()
    {
        try
        {
            if (!File.Exists(_path)) return Blank();
            var saved = JsonSerializer.Deserialize<ScheduleFile>(File.ReadAllText(_path), Json);
            if (saved?.Slots == null || Validate(saved.Slots, out var clean) != null)
            {
                _log.Write("PROBLEM: the saved schedule could not be understood, so NO recordings are scheduled. Please set the schedule again on the recorder page.");
                return Blank();
            }
            return clean;
        }
        catch (Exception ex)
        {
            _log.Write($"PROBLEM: the saved schedule could not be read ({ex.Message}), so NO recordings are scheduled. Please set the schedule again on the recorder page.");
            return Blank();
        }
    }

    private static List<ScheduleSlot> Blank() => Enumerable.Range(0, SlotCount).Select(_ => ScheduleSlot.Empty).ToList();

    /// <summary>
    /// Check and save six slots from the page. Once-only slots get their date
    /// here. Returns an error message for the page, or null if all is well.
    /// </summary>
    public string? Update(List<ScheduleSlot>? wanted, TimeZoneInfo tz, DateTimeOffset now)
    {
        if (wanted == null) return "The schedule was not sent.";
        string? error = Validate(wanted, out var clean);
        if (error != null) return error;

        lock (_gate)
        {
            for (int i = 0; i < SlotCount; i++)
            {
                var s = clean[i];
                if (s.Repeat || !s.Enabled)
                {
                    clean[i] = s with { OnceDate = null };
                    continue;
                }
                // Keep the date of an unchanged once-only slot that has not run yet.
                var old = _slots[i];
                if (old.Enabled && !old.Repeat && old.OnceDate != null &&
                    old with { OnceDate = null } == s with { OnceDate = null } &&
                    ScheduleMath.TryParseDate(old.OnceDate, out var d) &&
                    ScheduleMath.OccurrenceOn(s, i, d, tz) is { } o && o.End > now)
                {
                    clean[i] = s with { OnceDate = old.OnceDate };
                    continue;
                }
                var date = ScheduleMath.NextOnceDate(s, tz, now);
                if (date == null) return $"Slot {i + 1}: those times do not happen in the next week (daylight saving change). Please choose other times.";
                clean[i] = s with { OnceDate = date.Value.ToString("yyyy-MM-dd") };
            }

            if (clean.SequenceEqual(_slots)) return null;
            try
            {
                Save(clean);
            }
            catch (Exception ex)
            {
                return "The schedule could not be saved: " + ex.Message;
            }

            var before = _slots;
            _slots = clean;
            LogChanges(before, clean);
            return null;
        }
    }

    /// <summary>Switch off a once-only slot that has had its turn.</summary>
    public bool SwitchOff(int index, string expectedOnceDate)
    {
        lock (_gate)
        {
            var s = _slots[index];
            if (!s.Enabled || s.Repeat || s.OnceDate != expectedOnceDate) return false;
            var next = new List<ScheduleSlot>(_slots) { [index] = s with { Enabled = false } };
            try
            {
                Save(next);
            }
            catch (Exception ex)
            {
                _log.Write($"PROBLEM: could not save the schedule after switching off slot {index + 1} ({ex.Message}).");
            }
            // Switch it off in memory even if saving failed: it must not run again.
            _slots = next;
            return true;
        }
    }

    private void LogChanges(List<ScheduleSlot> before, List<ScheduleSlot> after)
    {
        for (int i = 0; i < SlotCount; i++)
        {
            if (before[i] == after[i]) continue;
            _log.Write($"Schedule changed: slot {i + 1} is now {Describe(after[i])}.");
        }
    }

    /// <summary>Plain words for one slot, e.g. "on, every Sunday 10:00 to 11:30".</summary>
    public static string Describe(ScheduleSlot s)
    {
        if (!s.Enabled) return "off";
        if (s.Repeat) return "on, every " + ScheduleMath.Describe(s);
        string when = ScheduleMath.TryParseDate(s.OnceDate, out var d)
            ? d.ToString("MMM d", System.Globalization.CultureInfo.InvariantCulture)
            : "the next one";
        return $"on, once only: {ScheduleMath.Describe(s)} ({when})";
    }

    private static string? Validate(List<ScheduleSlot> slots, out List<ScheduleSlot> clean)
    {
        clean = new List<ScheduleSlot>();
        if (slots.Count != SlotCount) return $"The schedule must have exactly {SlotCount} slots.";
        for (int i = 0; i < SlotCount; i++)
        {
            var s = slots[i];
            if (s == null) return $"Slot {i + 1} is missing.";
            string n = $"Slot {i + 1}";
            if (!ScheduleMath.TryParseDay(s.Day, out var day)) return $"{n}: choose a day of the week.";
            string start = (s.Start ?? "").Trim(), stop = (s.Stop ?? "").Trim();

            bool hasStart = ScheduleMath.TryParseTime(start, out var st);
            bool hasStop = ScheduleMath.TryParseTime(stop, out var sp);
            if (start.Length > 0 && !hasStart) return $"{n}: the start time must look like 10:00 (24-hour clock).";
            if (stop.Length > 0 && !hasStop) return $"{n}: the stop time must look like 11:30 (24-hour clock).";
            if (s.Enabled)
            {
                if (!hasStart) return $"{n}: fill in the start time, or switch the slot off.";
                if (!hasStop) return $"{n}: fill in the stop time, or switch the slot off.";
                if (st == sp) return $"{n}: the start and stop times are the same. A recording needs a stop time.";
            }
            if (hasStart) start = $"{st.Hours:00}:{st.Minutes:00}";
            if (hasStop) stop = $"{sp.Hours:00}:{sp.Minutes:00}";
            clean.Add(new ScheduleSlot(s.Enabled, ScheduleMath.Days[(int)day], start, stop, s.Repeat,
                s.Repeat ? null : s.OnceDate));
        }
        return null;
    }

    private void Save(List<ScheduleSlot> slots) =>
        WriteAtomically(_path, JsonSerializer.Serialize(new ScheduleFile(slots), Json));

    // ------------------------------------------------------------ state file

    /// <summary>The saved scheduler state. Missing or damaged means "nothing remembered".</summary>
    public ScheduleState LoadState(out bool damaged)
    {
        damaged = false;
        try
        {
            if (!File.Exists(_statePath)) return new ScheduleState(null, null);
            var s = JsonSerializer.Deserialize<ScheduleState>(File.ReadAllText(_statePath), Json);
            if (s != null) return s;
        }
        catch
        {
        }
        damaged = true;
        return new ScheduleState(null, null);
    }

    public void SaveState(ScheduleState state) =>
        WriteAtomically(_statePath, JsonSerializer.Serialize(state, Json));

    public string StateFileName => Path.GetFileName(_statePath);

    /// <summary>
    /// New contents go to a temporary file that is forced to disk and then
    /// swapped in, so a power cut leaves either the old file or the new one.
    /// </summary>
    private static void WriteAtomically(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        string temp = path + ".tmp";
        using (var f = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            f.Write(bytes, 0, bytes.Length);
            f.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }
}
