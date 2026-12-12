// Checks the waveform overviews on MP3 files made here with the recorder's
// own encoder (NAudio.Lame): levels come out where they should, a file that
// grows while it is read (a recording in progress) ends with the same
// overview as one read in one go, and rename/delete move or drop the cache.
//
// Run from the repository folder:
//   & "C:\Program Files\dotnet\dotnet.exe" run --project tests\WaveformCheck
// Optional: a scratch folder as the first argument. Default:
// %TEMP%\SoundRecorderWaveCheck (wiped at the start). Never C:\Recordings.
// "--long <minutes>" also makes a long file (default 70 min) and times it;
// "--keep" leaves the files there (the long one is handy for page tests).
// Exit code 0 means every check passed.

using System.Diagnostics;
using NAudio.Lame;
using NAudio.Wave;
using SoundRecorder;

int longMinutes = 0;
int li = Array.IndexOf(args, "--long");
if (li >= 0) longMinutes = li + 1 < args.Length && int.TryParse(args[li + 1], out int m) ? m : 70;
string scratch = args.FirstOrDefault(a => !a.StartsWith("--") && !int.TryParse(a, out _))
    ?? Path.Combine(Path.GetTempPath(), "SoundRecorderWaveCheck");
if (Path.GetFullPath(scratch).StartsWith(@"C:\Recordings", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine("Refusing to use C:\\Recordings as a scratch folder.");
    return 2;
}
if (Directory.Exists(scratch)) Directory.Delete(scratch, true);
string recDir = Path.Combine(scratch, "recordings"), dataDir = Path.Combine(scratch, "data");
Directory.CreateDirectory(recDir);
Console.WriteLine($"Scratch folder: {scratch}");

int failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}");
    if (!ok) failures++;
}

var opt = new RecorderOptions { RecordingsDir = recDir, DataDir = dataDir };
var log = new ActivityLog(opt);
using var waves = new Waveforms(opt, log) { GrowingRefresh = TimeSpan.Zero };

const int Rate = 44100;
double bucket = Waveforms.FramesPerBucket * 1152.0 / Rate;
static int Expect(double db) => (int)Math.Round((db + 60) / 60 * 255);

// Levels in 10-second blocks: -6 dB, -30 dB, silence, -12 dB.
var blocks = new (double Seconds, double Db)[] { (10, -6), (10, -30), (10, double.NegativeInfinity), (10, -12) };

foreach (int channels in new[] { 1, 2 })
{
    Console.WriteLine($"\n=== {(channels == 1 ? "mono" : "stereo")} 192k ===");
    string name = $"Levels_{channels}.mp3";
    string path = Path.Combine(recDir, name);
    byte[] mp3 = EncodeBlocks(blocks, channels, 192);
    File.WriteAllBytes(path, mp3);

    var w = await waves.GetAsync(name, path, growing: false);
    var p = Convert.FromBase64String(w.Peaks);
    Check(w.Complete, "finished file gives a complete overview");
    Check(Math.Abs(w.DurationSec - 40) < 0.1, $"length {w.DurationSec:F2} s is about 40 s");
    Check(Math.Abs(w.BucketSeconds - bucket) < 1e-9 && Math.Abs(p.Length * bucket - w.DurationSec) < bucket, $"{p.Length} values of {bucket * 1000:F1} ms cover the length");
    double t = 0;
    foreach (var (sec, db) in blocks)
    {
        // Look at the middle of each block, away from the edges.
        var mid = p.Skip((int)((t + 2) / bucket)).Take((int)((sec - 4) / bucket)).Select(x => (int)x).ToArray();
        int want = double.IsFinite(db) ? Expect(db) : 0;
        Check(mid.All(v => Math.Abs(v - want) <= 6), $"{(double.IsFinite(db) ? db + " dB" : "silence")} block reads {mid.Min()}-{mid.Max()} (expected about {want})");
        t += sec;
    }

    // ---- growing file: written in pieces, cut mid-frame, read in between
    string gname = $"Growing_{channels}.mp3";
    string gpath = Path.Combine(recDir, gname);
    int lastCount = 0;
    bool grew = true, prefixStable = true;
    byte[]? previous = null;
    using (var fs = new FileStream(gpath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
    {
        int written = 0;
        foreach (double share in new[] { 0.0004, 0.13, 0.37, 0.61, 0.88 })
        {
            int upto = (int)(mp3.Length * share) + 333;
            fs.Write(mp3, written, upto - written);
            fs.Flush();
            written = upto;
            var g = await waves.GetAsync(gname, gpath, growing: true);
            var gp = Convert.FromBase64String(g.Peaks);
            if (g.Complete || gp.Length < lastCount) grew = false;
            if (previous != null && !gp.AsSpan(0, previous.Length).SequenceEqual(previous)) prefixStable = false;
            previous = gp;
            lastCount = gp.Length;
            Console.WriteLine($"  (at {upto} bytes: {gp.Length} values, {g.DurationSec:F2} s, complete {g.Complete})");
        }
        fs.Write(mp3, written, mp3.Length - written);
    }
    Check(grew, "partial overviews only ever grow and are never marked complete");
    Check(prefixStable, "values already given never change as the file grows");
    var final = await waves.GetAsync(gname, gpath, growing: false);
    var fp = Convert.FromBase64String(final.Peaks);
    int maxDiff = fp.Length == p.Length ? fp.Zip(p, (a, b) => Math.Abs(a - b)).Max() : 999;
    Check(final.Complete && fp.Length == p.Length && maxDiff <= 3,
        $"after the recording ends: {fp.Length} values, largest difference from a one-go read {maxDiff} (allowed 3)");

    // ---- cache: second read comes from disk, rename and delete
    var sw = Stopwatch.StartNew();
    var again = await waves.GetAsync(name, path, growing: false);
    Check(again.Peaks == w.Peaks && sw.ElapsedMilliseconds < 200, $"second request served from the cache in {sw.ElapsedMilliseconds} ms");
    string renamed = Path.Combine(recDir, "Renamed_" + name);
    File.Move(path, renamed);
    waves.Renamed(name, "Renamed_" + name);
    Check(File.Exists(Path.Combine(dataDir, "waveforms", "Renamed_" + name + ".peaks")) && !File.Exists(Path.Combine(dataDir, "waveforms", name + ".peaks")),
        "rename moves the cached overview");
    File.Delete(renamed);
    waves.Deleted("Renamed_" + name);
    Check(!File.Exists(Path.Combine(dataDir, "waveforms", "Renamed_" + name + ".peaks")), "delete removes the cached overview");
}

// ---- fine values for a stretch (zoomed-in view)
{
    string name = "Detail.mp3", path = Path.Combine(recDir, name);
    File.WriteAllBytes(path, EncodeBlocks(blocks, 1, 192));
    var d = await waves.GetAsync(name, path, growing: false, from: 9.5, to: 10.5);
    var p = Convert.FromBase64String(d.Peaks);
    double fine = 576.0 / Rate;
    Check(Math.Abs(d.BucketSeconds - fine) < 1e-9 && Math.Abs(d.From - 9.5) <= fine && Math.Abs(p.Length - 1.0 / fine) <= 2,
        $"1 s from 9.5 s: {p.Length} values of {fine * 1000:F1} ms starting at {d.From:F3} s");
    // The step from -6 dB to -30 dB at 10 s shows within a value or two.
    int edge = Array.FindIndex(p, v => v < 180);
    double at = d.From + edge * fine;
    Check(edge > 0 && Math.Abs(at - 10) < 0.05, $"level change found at {at:F3} s (made at 10.000 s)");
}

// ---- a file that is not MP3 audio
{
    string junk = Path.Combine(recDir, "Junk.mp3");
    File.WriteAllBytes(junk, new byte[50000]);
    var j = await waves.GetAsync("Junk.mp3", junk, growing: false);
    Check(j.Complete && j.Peaks.Length == 0, "a file with no MP3 audio gives an empty overview, no crash");
}

// ---- long file: time it
if (longMinutes > 0)
{
    Console.WriteLine($"\n=== {longMinutes}-minute file ===");
    string name = $"Long_{longMinutes}min.mp3";
    string path = Path.Combine(recDir, name);
    var sw = Stopwatch.StartNew();
    EncodeLong(path, longMinutes);
    Console.WriteLine($"  (encoded in {sw.Elapsed.TotalSeconds:F0} s, {new FileInfo(path).Length / 1048576.0:F0} MB)");
    sw.Restart();
    var w = await waves.GetAsync(name, path, growing: false);
    double first = sw.Elapsed.TotalSeconds;
    sw.Restart();
    await waves.GetAsync(name, path, growing: false);
    double second = sw.Elapsed.TotalSeconds;
    int bytes = Convert.FromBase64String(w.Peaks).Length;
    Check(Math.Abs(w.DurationSec - longMinutes * 60) < 1, $"length {w.DurationSec / 60:F2} min");
    Check(first < 120, $"first overview took {first:F1} s at lowest priority ({bytes / 1024} KB of values, {w.Peaks.Length / 1024} KB as sent)");
    Check(second < 0.5, $"second request {second * 1000:F0} ms (cache)");
}

Console.WriteLine(failures == 0 ? "\nAll checks passed." : $"\n{failures} check(s) FAILED.");
if (!args.Contains("--keep")) { waves.Dispose(); try { Directory.Delete(scratch, true); } catch { } }
return failures == 0 ? 0 : 1;

static byte[] EncodeBlocks((double Seconds, double Db)[] blocks, int channels, int kbps)
{
    using var ms = new MemoryStream();
    using (var writer = new LameMP3FileWriter(ms, new WaveFormat(Rate, 16, channels), kbps))
    {
        double phase = 0;
        var buf = new List<byte>();
        foreach (var (sec, db) in blocks)
        {
            double amp = double.IsFinite(db) ? Math.Pow(10, db / 20) : 0;
            int n = (int)(sec * Rate);
            var block = new byte[n * 2 * channels];
            int o = 0;
            for (int i = 0; i < n; i++)
            {
                phase += 2 * Math.PI * 440 / Rate;
                short s = (short)Math.Round(amp * Math.Sin(phase) * 32767);
                for (int c = 0; c < channels; c++) { block[o++] = (byte)s; block[o++] = (byte)(s >> 8); }
            }
            writer.Write(block, 0, o);
        }
    }
    return ms.ToArray();
}

// A long "service": blocks of a few minutes at different levels (speech-like
// pulsing tone, music-like louder chords, quiet gaps), mono 192k like the recorder.
static void EncodeLong(string path, int minutes)
{
    using var writer = new LameMP3FileWriter(path, new WaveFormat(Rate, 16, 1), 192);
    var rng = new Random(7);
    long total = (long)minutes * 60 * Rate;
    var block = new byte[Rate * 2];
    double phase = 0, phase2 = 0;
    for (long n = 0; n < total;)
    {
        int count = (int)Math.Min(Rate, total - n), o = 0;
        for (int i = 0; i < count; i++, n++)
        {
            double t = n / (double)Rate;
            int part = (int)(t / 300) % 4;            // a new "section" every 5 minutes
            double env = part switch
            {
                0 => 0.25 * (0.5 + 0.5 * Math.Abs(Math.Sin(t * 3.1))),   // speech-like
                1 => 0.6,                                                // music-like
                2 => 0.02,                                               // quiet
                _ => 0.35 * Math.Abs(Math.Sin(t * 0.7)),
            };
            phase += 2 * Math.PI * (220 + 30 * part) / Rate;
            phase2 += 2 * Math.PI * 330 / Rate;
            double v = env * (0.7 * Math.Sin(phase) + 0.3 * Math.Sin(phase2)) + 0.01 * (rng.NextDouble() * 2 - 1);
            short s = (short)Math.Clamp(Math.Round(v * 32767), short.MinValue, short.MaxValue);
            block[o++] = (byte)s; block[o++] = (byte)(s >> 8);
        }
        writer.Write(block, 0, o);
    }
}
