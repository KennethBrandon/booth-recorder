using SoundRecorder;

// Checks for the schedule arithmetic in src\Recorder\Schedule.cs and the
// clock-sync decision in ClockCheck.cs. Prints each check; exit code 1 if any fail.

var tz = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
int failed = 0, passed = 0;

void Check(string what, bool ok)
{
    if (ok) passed++; else failed++;
    Console.WriteLine((ok ? "  ok    " : "  FAIL  ") + what);
}

void Same(string what, object? expected, object? actual) =>
    Check($"{what}: expected {expected}, got {actual}", Equals(expected, actual));

// Unambiguous wall-clock time in the test zone (US Pacific, chosen for its daylight saving rules) -> UTC instant.
DateTimeOffset L(int y, int mo, int d, int h, int mi, int s = 0) =>
    ScheduleMath.ToUtc(new DateTime(y, mo, d, h, mi, s), tz, firstTime: true);
DateTimeOffset Z(int y, int mo, int d, int h, int mi) => new(y, mo, d, h, mi, 0, TimeSpan.Zero);

ScheduleSlot Slot(string day, string start, string stop, bool repeat = true, string? once = null) =>
    new(true, day, start, stop, repeat, once);
List<ScheduleSlot> Six(params ScheduleSlot[] used)
{
    var list = used.ToList();
    while (list.Count < 6) list.Add(ScheduleSlot.Empty);
    return list;
}
bool Covered(List<ScheduleSlot> s, DateTimeOffset t) => ScheduleMath.Covering(s, tz, t).Count > 0;

Console.WriteLine("Normal Sunday, 10:00 to 11:30 (2026-12-06 is a Sunday)");
var sunday = Six(Slot("Sunday", "10:00", "11:30"));
Check("not at 09:59:59", !Covered(sunday, L(2026, 12, 6, 9, 59, 59)));
Check("starts at 10:00:00", Covered(sunday, L(2026, 12, 6, 10, 0)));
Check("still at 11:29:59", Covered(sunday, L(2026, 12, 6, 11, 29, 59)));
Check("stopped at 11:30:00", !Covered(sunday, L(2026, 12, 6, 11, 30)));
Check("not on Monday", !Covered(sunday, L(2026, 12, 7, 10, 30)));
Check("again a week later", Covered(sunday, L(2026, 12, 13, 10, 30)));
Same("next start, seen on Saturday night", L(2026, 12, 6, 10, 0), ScheduleMath.NextStart(sunday, tz, L(2026, 12, 5, 21, 0))?.Start);
Same("next start, seen just after it ended", L(2026, 12, 13, 10, 0), ScheduleMath.NextStart(sunday, tz, L(2026, 12, 6, 11, 30))?.Start);
Same("next start, seen during it", L(2026, 12, 13, 10, 0), ScheduleMath.NextStart(sunday, tz, L(2026, 12, 6, 10, 30))?.Start);
Same("description", "Sunday 10:00 to 11:30", ScheduleMath.Describe(sunday[0]));
Same("'when' text for tomorrow", "Sunday at 10:00 (tomorrow)", ScheduleMath.When(L(2026, 12, 6, 10, 0), tz, L(2026, 12, 5, 21, 0)));
Same("'when' text for today", "today at 10:00", ScheduleMath.When(L(2026, 12, 6, 10, 0), tz, L(2026, 12, 6, 8, 0)));
Same("'when' text further ahead", "Sunday, Dec 13 at 10:00", ScheduleMath.When(L(2026, 12, 13, 10, 0), tz, L(2026, 12, 6, 12, 0)));
Check("switched-off slot never records", !Covered(Six(sunday[0] with { Enabled = false }), L(2026, 12, 6, 10, 30)));
Same("no next start when all are off", null, ScheduleMath.NextStart(Six(), tz, L(2026, 12, 6, 10, 30)));

Console.WriteLine("Slot crossing midnight: Saturday 23:00 to 01:00");
var late = Six(Slot("Saturday", "23:00", "01:00"));
Check("covers Saturday 23:30", Covered(late, L(2026, 12, 5, 23, 30)));
Check("covers Sunday 00:30", Covered(late, L(2026, 12, 6, 0, 30)));
Check("stopped Sunday 01:00", !Covered(late, L(2026, 12, 6, 1, 0)));
Check("not Saturday 22:59", !Covered(late, L(2026, 12, 5, 22, 59)));
Same("description", "Saturday 23:00 to 01:00 (Sunday)", ScheduleMath.Describe(late[0]));
Same("next start seen at Sunday 00:30", L(2026, 12, 12, 23, 0), ScheduleMath.NextStart(late, tz, L(2026, 12, 6, 0, 30))?.Start);

Console.WriteLine("Overlapping and back-to-back slots make one recording");
var overlap = Six(Slot("Sunday", "10:00", "11:30"), Slot("Sunday", "11:00", "12:00"), Slot("Sunday", "12:00", "13:00"));
var run = ScheduleMath.RunAt(overlap, tz, L(2026, 12, 6, 10, 15));
Same("run starts", L(2026, 12, 6, 10, 0), run?.Start);
Same("run ends after the back-to-back slot", L(2026, 12, 6, 13, 0), run?.End);
Same("two slots cover 11:15", 2, ScheduleMath.Covering(overlap, tz, L(2026, 12, 6, 11, 15)).Count);
Check("covered at exactly 12:00 (hand-over)", Covered(overlap, L(2026, 12, 6, 12, 0)));
Same("next start skips the joined slots", L(2026, 12, 13, 10, 0), ScheduleMath.NextStart(overlap, tz, L(2026, 12, 6, 10, 15))?.Start);
var gap = Six(Slot("Sunday", "10:00", "11:00"), Slot("Sunday", "11:01", "12:00"));
Same("a one-minute gap is a new start", L(2026, 12, 6, 11, 1), ScheduleMath.NextStart(gap, tz, L(2026, 12, 6, 10, 15))?.Start);

Console.WriteLine("Once-only slot");
var oneSlot = Slot("Sunday", "10:00", "11:30", repeat: false);
Same("date picked on Saturday", new DateOnly(2026, 12, 6), ScheduleMath.NextOnceDate(oneSlot, tz, L(2026, 12, 5, 21, 0)));
Same("date picked during it is today's", new DateOnly(2026, 12, 6), ScheduleMath.NextOnceDate(oneSlot, tz, L(2026, 12, 6, 10, 30)));
Same("date picked after it is next week's", new DateOnly(2026, 12, 13), ScheduleMath.NextOnceDate(oneSlot, tz, L(2026, 12, 6, 11, 30)));
Same("past midnight, picked at Sunday 00:30, is Saturday's", new DateOnly(2026, 12, 5),
    ScheduleMath.NextOnceDate(Slot("Saturday", "23:00", "01:00", repeat: false), tz, L(2026, 12, 6, 0, 30)));
var once = Six(oneSlot with { OnceDate = "2026-12-06" });
Check("records on its date", Covered(once, L(2026, 12, 6, 10, 30)));
Check("not the week after", !Covered(once, L(2026, 12, 13, 10, 30)));
Same("no next start after it", null, ScheduleMath.NextStart(once, tz, L(2026, 12, 6, 12, 0)));
Check("once-only slot without a date never records", !Covered(Six(oneSlot), L(2026, 12, 6, 10, 30)));

Console.WriteLine("Spring forward, Sunday 2027-03-14 (02:00 to 03:00 does not exist)");
Same("10:00 to 11:30 is in daylight time (UTC 17:00)", Z(2027, 3, 14, 17, 0), ScheduleMath.OccurrenceOn(Slot("Sunday", "10:00", "11:30"), 0, new DateOnly(2027, 3, 14), tz)?.Start);
var sf = ScheduleMath.OccurrenceOn(Slot("Sunday", "01:30", "03:30"), 0, new DateOnly(2027, 3, 14), tz);
Same("01:30 to 03:30 starts 01:30 PST", Z(2027, 3, 14, 9, 30), sf?.Start);
Same("... and is one real hour long", TimeSpan.FromHours(1), sf?.End - sf?.Start);
var inGap = ScheduleMath.OccurrenceOn(Slot("Sunday", "02:30", "04:00"), 0, new DateOnly(2027, 3, 14), tz);
Same("a start of 02:30 (missing) starts at 03:00 PDT", Z(2027, 3, 14, 10, 0), inGap?.Start);
Same("a slot entirely in the missing hour does not happen", null, ScheduleMath.OccurrenceOn(Slot("Sunday", "02:00", "02:45"), 0, new DateOnly(2027, 3, 14), tz));
Same("... but happens normally a week later", Z(2027, 3, 21, 9, 0), ScheduleMath.OccurrenceOn(Slot("Sunday", "02:00", "02:45"), 0, new DateOnly(2027, 3, 21), tz)?.Start);
var sfNight = ScheduleMath.OccurrenceOn(Slot("Saturday", "23:00", "03:00"), 0, new DateOnly(2027, 3, 13), tz);
Same("Saturday 23:00 to 03:00 across the change is 3 real hours", TimeSpan.FromHours(3), sfNight?.End - sfNight?.Start);
Same("next start seen on Saturday is Sunday 10:00 PDT", Z(2027, 3, 14, 17, 0),
    ScheduleMath.NextStart(Six(Slot("Sunday", "10:00", "11:30")), tz, L(2027, 3, 13, 12, 0))?.Start);
Check("the Sunday slot is covered at 10:30 that day", Covered(Six(Slot("Sunday", "10:00", "11:30")), Z(2027, 3, 14, 17, 30)));
Check("... and not an hour early by mistake (09:30 PDT)", !Covered(Six(Slot("Sunday", "10:00", "11:30")), Z(2027, 3, 14, 16, 30)));

Console.WriteLine("Fall back, Sunday 2027-11-07 (01:00 to 02:00 happens twice)");
Same("10:00 to 11:30 is in standard time (UTC 18:00)", Z(2027, 11, 7, 18, 0), ScheduleMath.OccurrenceOn(Slot("Sunday", "10:00", "11:30"), 0, new DateOnly(2027, 11, 7), tz)?.Start);
var fb = ScheduleMath.OccurrenceOn(Slot("Sunday", "01:30", "02:30"), 0, new DateOnly(2027, 11, 7), tz);
Same("01:30 to 02:30 starts at the FIRST 01:30 (PDT)", Z(2027, 11, 7, 8, 30), fb?.Start);
Same("... and runs 2 real hours", TimeSpan.FromHours(2), fb?.End - fb?.Start);
var fb2 = ScheduleMath.OccurrenceOn(Slot("Sunday", "01:00", "01:30"), 0, new DateOnly(2027, 11, 7), tz);
Same("01:00 to 01:30 stops at the SECOND 01:30 (PST), 1.5 real hours", TimeSpan.FromMinutes(90), fb2?.End - fb2?.Start);
Check("01:00 to 01:30 still records during the second 01:15", Covered(Six(Slot("Sunday", "01:00", "01:30")), Z(2027, 11, 7, 9, 15)));
var fbNight = ScheduleMath.OccurrenceOn(Slot("Saturday", "22:00", "02:00"), 0, new DateOnly(2027, 11, 6), tz);
Same("Saturday 22:00 to 02:00 across the change is 5 real hours", TimeSpan.FromHours(5), fbNight?.End - fbNight?.Start);
Same("next start seen on Saturday is Sunday 10:00 PST", Z(2027, 11, 7, 18, 0),
    ScheduleMath.NextStart(Six(Slot("Sunday", "10:00", "11:30")), tz, L(2027, 11, 6, 12, 0))?.Start);
Check("the Sunday slot is not covered an hour late by mistake (11:45 PST)", !Covered(Six(Slot("Sunday", "10:00", "11:30")), Z(2027, 11, 7, 19, 45)));

Console.WriteLine("Clock check decision");
var now = new DateTime(2026, 12, 5, 21, 30, 0);
var up = TimeSpan.FromHours(5);
string good = "Leap Indicator: 3(not synchronized)\nLast Successful Sync Time: 12/5/2026 9:04:49 PM\nSource: time.windows.com,0x9\n";
Same("synced 25 minutes ago: no warning", null, ClockCheck.Evaluate(good, now, up, out var when));
Same("... and the time was read", new DateTime(2026, 12, 5, 21, 4, 49), when);
Check("synced two days ago: warning", ClockCheck.Evaluate(good, now.AddDays(2), up, out _) != null);
string cmos = "Last Successful Sync Time: unspecified\nSource: Local CMOS Clock\n";
Check("clock not set from the internet: warning", ClockCheck.Evaluate(cmos, now, up, out _) != null);
Check("... but not in the first minutes after a restart", ClockCheck.Evaluate(cmos, now, TimeSpan.FromMinutes(5), out _) == null);
Check("w32tm said nothing useful: warning", ClockCheck.Evaluate("The service has not been started.", now, up, out _) != null);
Check("after a restart, a remembered check 3 hours old is good enough", ClockCheck.UseRemembered(now.AddHours(-3), now));
Check("... but not one from two days ago", !ClockCheck.UseRemembered(now.AddDays(-2), now));
Check("... nor one from the future (clock jumped back)", !ClockCheck.UseRemembered(now.AddHours(2), now));
Check("... nor when nothing is remembered", !ClockCheck.UseRemembered(null, now));

Console.WriteLine();
Console.WriteLine($"{passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
