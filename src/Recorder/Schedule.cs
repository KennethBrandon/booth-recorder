using System.Globalization;

namespace SoundRecorder;

/// <summary>
/// One of the six schedule slots, as saved in schedule.json and shown on the
/// page. Times are wall-clock "HH:mm" (24-hour) in the PC's own time zone.
/// A stop time at or before the start time means the
/// slot runs past midnight into the next day.
/// </summary>
/// <param name="Enabled">The slot's on/off switch.</param>
/// <param name="Day">Day of the week the slot starts on, e.g. "Sunday".</param>
/// <param name="Start">Start time, "HH:mm". May be empty while the slot is off.</param>
/// <param name="Stop">Stop time, "HH:mm". May be empty while the slot is off.</param>
/// <param name="Repeat">True: every week. False: once only, then the slot switches itself off.</param>
/// <param name="OnceDate">
/// For a once-only slot: the date ("yyyy-MM-dd") it is for. Worked out by the
/// recorder when the slot is saved (the next time that day comes round), not
/// typed by anybody.
/// </param>
public sealed record ScheduleSlot(bool Enabled, string Day, string Start, string Stop, bool Repeat, string? OnceDate = null)
{
    public static ScheduleSlot Empty => new(false, "Sunday", "", "", true, null);
}

/// <summary>One real start and stop of a slot, as instants in UTC.</summary>
public readonly record struct Occurrence(int Slot, DateOnly Date, DateTimeOffset Start, DateTimeOffset End)
{
    public bool Covers(DateTimeOffset t) => Start <= t && t < End;
}

/// <summary>
/// The pure schedule arithmetic: which slots cover a given instant, when the
/// next one starts. Takes the time and the time zone as arguments and touches
/// nothing else, so it can be checked for any date, daylight saving included.
///
/// Daylight saving rules:
///  * Spring forward (02:00 to 03:00 does not exist): a start or stop time in
///    the missing hour is taken as 03:00, the first moment after the gap. A
///    slot that lies entirely inside the missing hour does not happen.
///  * Fall back (01:00 to 02:00 happens twice): a start time in the repeated
///    hour means the FIRST time the clock shows it, a stop time means the
///    SECOND time. If in doubt the recorder records longer, never shorter.
/// </summary>
public static class ScheduleMath
{
    public static readonly string[] Days =
        { "Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday" };

    /// <summary>Longest a search needs to look ahead: a week plus the longest slot.</summary>
    private static readonly TimeSpan LookAhead = TimeSpan.FromDays(9);

    public static bool TryParseDay(string? s, out DayOfWeek day)
    {
        int i = Array.FindIndex(Days, d => string.Equals(d, s?.Trim(), StringComparison.OrdinalIgnoreCase));
        day = (DayOfWeek)Math.Max(i, 0);
        return i >= 0;
    }

    public static bool TryParseTime(string? s, out TimeSpan time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        if (!TimeOnly.TryParseExact(s.Trim(), new[] { "HH:mm", "H:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
            return false;
        time = t.ToTimeSpan();
        return true;
    }

    public static bool TryParseDate(string? s, out DateOnly date) =>
        DateOnly.TryParseExact(s ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    /// <summary>
    /// The occurrence of slot <paramref name="index"/> that starts on the local
    /// date <paramref name="date"/>, or null if the slot cannot run that day.
    /// Ignores the on/off switch and once-only date: callers decide that.
    /// </summary>
    public static Occurrence? OccurrenceOn(ScheduleSlot slot, int index, DateOnly date, TimeZoneInfo tz)
    {
        if (!TryParseDay(slot.Day, out var day) || date.DayOfWeek != day) return null;
        if (!TryParseTime(slot.Start, out var start) || !TryParseTime(slot.Stop, out var stop)) return null;

        var localStart = date.ToDateTime(TimeOnly.MinValue) + start;
        var localEnd = (stop <= start ? date.AddDays(1) : date).ToDateTime(TimeOnly.MinValue) + stop;
        var s = ToUtc(localStart, tz, firstTime: true);
        var e = ToUtc(localEnd, tz, firstTime: false);
        if (e <= s) return null; // entirely inside the spring-forward gap
        return new Occurrence(index, date, s, e);
    }

    /// <summary>
    /// A wall-clock time to a real instant, following the daylight saving
    /// rules in the class comment.
    /// </summary>
    public static DateTimeOffset ToUtc(DateTime local, TimeZoneInfo tz, bool firstTime)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        // Spring forward: move to the first minute that exists.
        for (int guard = 0; tz.IsInvalidTime(local) && guard < 24 * 60; guard++)
            local = local.AddMinutes(1);

        TimeSpan offset;
        if (tz.IsAmbiguousTime(local))
        {
            var offsets = tz.GetAmbiguousTimeOffsets(local);
            // The larger offset (e.g. -7 h, daylight time) is the earlier instant.
            offset = firstTime ? offsets.Max() : offsets.Min();
        }
        else
        {
            offset = tz.GetUtcOffset(local);
        }
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    /// <summary>
    /// Every occurrence of an enabled slot that overlaps [from, to). Repeating
    /// slots happen every week; once-only slots only on their own date.
    /// </summary>
    public static List<Occurrence> Occurrences(IReadOnlyList<ScheduleSlot> slots, TimeZoneInfo tz, DateTimeOffset from, DateTimeOffset to)
    {
        var result = new List<Occurrence>();
        // A slot that started up to a day (plus a DST hour) before 'from' may still be running.
        var first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(from, tz).DateTime).AddDays(-2);
        var last = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(to, tz).DateTime).AddDays(1);
        for (int i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            if (!slot.Enabled) continue;
            DateOnly? once = null;
            if (!slot.Repeat)
            {
                if (!TryParseDate(slot.OnceDate, out var d)) continue;
                once = d;
            }
            for (var date = first; date <= last; date = date.AddDays(1))
            {
                if (once != null && date != once) continue;
                var occ = OccurrenceOn(slot, i, date, tz);
                if (occ is { } o && o.End > from && o.Start < to) result.Add(o);
            }
        }
        result.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.Slot.CompareTo(b.Slot));
        return result;
    }

    /// <summary>The occurrences that cover the instant <paramref name="now"/>.</summary>
    public static List<Occurrence> Covering(IReadOnlyList<ScheduleSlot> slots, TimeZoneInfo tz, DateTimeOffset now) =>
        Occurrences(slots, tz, now, now.AddTicks(1)).Where(o => o.Covers(now)).ToList();

    /// <summary>
    /// Overlapping or back-to-back slots make one continuous recording. If
    /// anything covers <paramref name="now"/>, returns the start of that
    /// continuous run and the instant it ends; otherwise null.
    /// </summary>
    public static (DateTimeOffset Start, DateTimeOffset End, List<Occurrence> Parts)? RunAt(
        IReadOnlyList<ScheduleSlot> slots, TimeZoneInfo tz, DateTimeOffset now)
    {
        var all = Occurrences(slots, tz, now - LookAhead, now + LookAhead);
        var covering = all.Where(o => o.Covers(now)).ToList();
        if (covering.Count == 0) return null;

        var start = covering.Min(o => o.Start);
        var end = covering.Max(o => o.End);
        var parts = new List<Occurrence>(covering);
        bool grew = true;
        while (grew)
        {
            grew = false;
            foreach (var o in all)
            {
                if (parts.Contains(o)) continue;
                if (o.Start <= end && o.End >= start)
                {
                    parts.Add(o);
                    if (o.End > end) end = o.End;
                    if (o.Start < start) start = o.Start;
                    grew = true;
                }
            }
        }
        parts.Sort((a, b) => a.Start.CompareTo(b.Start));
        return (start, end, parts);
    }

    /// <summary>
    /// When the next recording will start: the first occurrence that starts
    /// after <paramref name="now"/> and after the end of any run in progress
    /// (a slot that joins on to the current run is not a new start).
    /// </summary>
    public static Occurrence? NextStart(IReadOnlyList<ScheduleSlot> slots, TimeZoneInfo tz, DateTimeOffset now)
    {
        var after = RunAt(slots, tz, now)?.End ?? now;
        foreach (var o in Occurrences(slots, tz, after, after + LookAhead))
            if (o.Start > after) return o;
        return null;
    }

    /// <summary>
    /// For a once-only slot: the date of the first occurrence that has not
    /// finished yet (it may be running now). Null if the times are not valid.
    /// </summary>
    public static DateOnly? NextOnceDate(ScheduleSlot slot, TimeZoneInfo tz, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, tz).DateTime);
        for (var date = today.AddDays(-1); date <= today.AddDays(8); date = date.AddDays(1))
            if (OccurrenceOn(slot, 0, date, tz) is { } o && o.End > now)
                return date;
        return null;
    }

    // ------------------------------------------------------------ plain words

    /// <summary>"Sunday 10:00 to 11:30", or "Saturday 22:00 to 01:00 (Sunday)" past midnight.</summary>
    public static string Describe(ScheduleSlot slot)
    {
        TryParseDay(slot.Day, out var day);
        string text = $"{Days[(int)day]} {Hm(slot.Start)} to {Hm(slot.Stop)}";
        if (TryParseTime(slot.Start, out var s) && TryParseTime(slot.Stop, out var e) && e <= s)
            text += $" ({Days[((int)day + 1) % 7]})";
        return text;
    }

    private static string Hm(string s) => TryParseTime(s, out var t) ? $"{t.Hours:00}:{t.Minutes:00}" : s;

    /// <summary>"today at 10:00", "Sunday at 10:00 (tomorrow)" or "Sunday, Dec 13 at 10:00".</summary>
    public static string When(DateTimeOffset instant, TimeZoneInfo tz, DateTimeOffset now)
    {
        var local = TimeZoneInfo.ConvertTime(instant, tz).DateTime;
        var today = TimeZoneInfo.ConvertTime(now, tz).Date;
        string time = local.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (local.Date == today) return "today at " + time;
        if (local.Date == today.AddDays(1)) return local.ToString("dddd", CultureInfo.InvariantCulture) + " at " + time + " (tomorrow)";
        return local.ToString("dddd, MMM d", CultureInfo.InvariantCulture) + " at " + time;
    }

    /// <summary>Just the time, with the day added if it is not today.</summary>
    public static string Until(DateTimeOffset instant, TimeZoneInfo tz, DateTimeOffset now)
    {
        var w = When(instant, tz, now);
        return w.StartsWith("today at ") ? w["today at ".Length..] : w;
    }
}
