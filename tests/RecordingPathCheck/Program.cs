// Feeds known signals through the recorder's own recording path
// (RecordingSession: low-cut and auto level on the capture side, then the MP3
// or WAV writer) and measures the files that come out. The M-Track input is
// silent at the moment, so this is how we know the processing really reaches
// the file, that Off/Off leaves the sound untouched, and that a WAV that was
// never closed still opens.
//
// Run from the repository folder:
//   & "C:\Program Files\dotnet\dotnet.exe" run -c Release --project tests\RecordingPathCheck
// Optional: a scratch folder as the first argument. Default:
// %TEMP%\SoundRecorderPathCheck (wiped at the start). Never C:\Recordings.
// Exit code 0 means every check passed.

using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;
using NAudio.Wave;
using SoundRecorder;

const int SR = 44100;
const int Block = 2205; // 50 ms, like the M-Track's blocks

string scratch = args.FirstOrDefault() ?? Path.Combine(Path.GetTempPath(), "SoundRecorderPathCheck");
if (Path.GetFullPath(scratch).StartsWith(@"C:\Recordings", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine("Refusing to use C:\\Recordings as a scratch folder.");
    return 2;
}
if (Directory.Exists(scratch)) Directory.Delete(scratch, true);
Directory.CreateDirectory(scratch);
Console.WriteLine($"Scratch folder: {scratch}");

int failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}");
    if (!ok) failures++;
}

static double Db(double x) => 20 * Math.Log10(Math.Max(x, 1e-12));
static double AmpForRms(double db) => Math.Pow(10, db / 20) * Math.Sqrt(2);
static float Sine(double amp, double hz, int i) => (float)(amp * Math.Sin(2 * Math.PI * hz * i / SR));

int fileNo = 0;

// Records `seconds` of the signal from gen(frame) -> (input 1, input 2).
// realTime: hand blocks over at the M-Track's pace (needed for the 2 s flushes).
(string Path, int Dropped, double? GainDb, RecordingSession S) Record(
    string format, string input, LowCut lowCut, AutoLevelMode auto, Func<int, (float L, float R)> gen,
    double seconds, bool realTime = false, Action<RecordingSession, int>? during = null,
    Action<float[], float[], int>? inspect = null)
{
    string path = Path.Combine(scratch, $"test{++fileNo}.{format}");
    var processing = new ProcessingSettings(lowCut, auto, input == "stereo" ? LevelSource.Both : LevelSource.Left);
    var s = new RecordingSession(path, SR, input, format, 192, processing, "check");
    int total = (int)(seconds * SR);
    var before = new float[Block * 2];
    for (int start = 0; start < total; start += Block)
    {
        int n = Math.Min(Block, total - start);
        float[] buf = ArrayPool<float>.Shared.Rent(n * 2);
        for (int i = 0; i < n; i++)
        {
            var (l, r) = gen(start + i);
            buf[i * 2] = l;
            buf[i * 2 + 1] = r;
        }
        if (inspect != null) Array.Copy(buf, before, n * 2);
        s.ProcessInPlace(buf, n);
        inspect?.Invoke(before, buf, n);
        s.Enqueue(buf, n);
        during?.Invoke(s, start + n);
        if (realTime) Thread.Sleep(50);
    }
    double? gain = s.AutoLevelDb;
    int dropped = s.Stop();
    return (path, dropped, gain, s);
}

// 16-bit WAV as floats per channel (reads the header written by the recorder).
static (int Channels, float[][] Ch, uint HeaderData, long FileData) ReadWav(string path)
{
    byte[] b;
    using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
    {
        b = new byte[f.Length];
        f.ReadExactly(b);
    }
    int ch = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(22));
    uint dataSize = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(40));
    long fileData = b.Length - 44;
    int frames = (int)(fileData / (2 * ch));
    var chans = new float[ch][];
    for (int c = 0; c < ch; c++) chans[c] = new float[frames];
    for (int i = 0; i < frames; i++)
        for (int c = 0; c < ch; c++)
            chans[c][i] = BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(44 + (i * ch + c) * 2)) / 32768f;
    return (ch, chans, dataSize, fileData);
}

static float[] ReadMp3Mono(string path)
{
    using var r = new MediaFoundationReader(path);
    var sp = r.ToSampleProvider();
    var all = new List<float>();
    var buf = new float[8192];
    int ch = sp.WaveFormat.Channels;
    int got;
    while ((got = sp.Read(buf.AsSpan())) > 0)
        for (int i = 0; i < got; i += ch) all.Add(buf[i]);
    return all.ToArray();
}

static double RmsDb(float[] x, double fromSec, double toSec)
{
    int a = (int)(fromSec * SR), b = Math.Min(x.Length, (int)(toSec * SR));
    double sum = 0;
    for (int i = a; i < b; i++) sum += x[i] * (double)x[i];
    return 10 * Math.Log10(sum / Math.Max(1, b - a) + 1e-24);
}

// Amplitude of one frequency (Goertzel), as dB re full-scale sine.
static double ToneDb(float[] x, double hz, double fromSec, double toSec)
{
    int a = (int)(fromSec * SR), b = Math.Min(x.Length, (int)(toSec * SR));
    double w = 2 * Math.PI * hz / SR, coeff = 2 * Math.Cos(w), s1 = 0, s2 = 0;
    for (int i = a; i < b; i++) { double s0 = x[i] + coeff * s1 - s2; s2 = s1; s1 = s0; }
    double power = s1 * s1 + s2 * s2 - coeff * s1 * s2;
    return Db(2 * Math.Sqrt(power) / (b - a));
}

static float Peak(float[] x) => x.Length == 0 ? 0 : x.Max(MathF.Abs);

var rng = new Random(5);
float[] noiseR = Enumerable.Range(0, SR * 70).Select(_ => (float)(rng.NextDouble() * 0.4 - 0.2)).ToArray();
(float, float) Mix(int i) => (Sine(0.3, 1000, i) + Sine(0.05, 40, i), noiseR[i % noiseR.Length]);

// ---------------------------------------------------------------- Off / Off
Console.WriteLine("Both off: the file holds exactly what came in");
{
    foreach (var input in new[] { "input1", "input2", "stereo" })
    {
        var r = Record("wav", input, LowCut.Off, AutoLevelMode.Off, Mix, 3);
        var w = ReadWav(r.Path);
        int frames = 3 * SR;
        bool exact = w.Ch[0].Length == frames;
        for (int i = 0; exact && i < frames; i++)
        {
            var (l, rr) = Mix(i);
            float want0 = input == "input2" ? rr : l;
            if (MathF.Abs(w.Ch[0][i] - MathF.Round(want0 * 32767f) / 32768f) > 1e-6f) exact = false;
            if (input == "stereo" && MathF.Abs(w.Ch[1][i] - MathF.Round(rr * 32767f) / 32768f) > 1e-6f) exact = false;
        }
        Check(exact, $"{input}: every sample matches the input ({w.Ch[0].Length} of {frames} frames, {w.Channels} channel(s))");
        Check(r.GainDb == null, $"{input}: no auto level readout when auto level is off");
    }
    var m = Record("mp3", "input1", LowCut.Off, AutoLevelMode.Off, i => (Sine(AmpForRms(-26), 1000, i), 0), 4);
    var x = ReadMp3Mono(m.Path);
    Check(Math.Abs(RmsDb(x, 1, 3.5) - -26) < 0.3, $"MP3: level unchanged ({RmsDb(x, 1, 3.5):0.00} dB, input -26 dB)");
}

// ---------------------------------------------------------------- low-cut
Console.WriteLine("Low-cut filter");
{
    Func<int, (float, float)> lowAndMid = i => (Sine(0.1, 40, i) + Sine(0.1, 1000, i) + Sine(0.1, 100, i), 0);
    var r80 = ReadWav(Record("wav", "input1", LowCut.Hz80, AutoLevelMode.Off, lowAndMid, 4).Path).Ch[0];
    var r120 = ReadWav(Record("wav", "input1", LowCut.Hz120, AutoLevelMode.Off, lowAndMid, 4).Path).Ch[0];
    double in40 = Db(0.1);
    Check(ToneDb(r80, 40, 2, 4) - in40 < -20, $"80 Hz: 40 Hz rumble down {in40 - ToneDb(r80, 40, 2, 4):0.0} dB (want more than 20)");
    Check(Math.Abs(ToneDb(r80, 1000, 2, 4) - in40) < 0.2, $"80 Hz: 1 kHz untouched ({ToneDb(r80, 1000, 2, 4) - in40:+0.00;-0.00} dB)");
    Check(ToneDb(r120, 40, 2, 4) - in40 < -30, $"120 Hz: 40 Hz rumble down {in40 - ToneDb(r120, 40, 2, 4):0.0} dB (want more than 30)");
    Check(ToneDb(r120, 100, 2, 4) < ToneDb(r80, 100, 2, 4) - 3, $"100 Hz: 120 Hz cuts more than 80 Hz ({ToneDb(r120, 100, 2, 4) - in40:0.0} vs {ToneDb(r80, 100, 2, 4) - in40:0.0} dB)");

    var mp3 = ReadMp3Mono(Record("mp3", "input1", LowCut.Hz80, AutoLevelMode.Off, lowAndMid, 4).Path);
    Check(ToneDb(mp3, 40, 2, 3.5) - in40 < -20, $"MP3, 80 Hz: 40 Hz down {in40 - ToneDb(mp3, 40, 2, 3.5):0.0} dB");

    var r2 = Record("wav", "input2", LowCut.Hz80, AutoLevelMode.Off, i => (0, Sine(0.1, 40, i) + Sine(0.1, 1000, i)), 4);
    var c2 = ReadWav(r2.Path).Ch[0];
    Check(ToneDb(c2, 40, 2, 4) - in40 < -20, "input 2: the filter works on input 2 when that is recorded");
}

// ---------------------------------------------------------------- auto level
Console.WriteLine("Auto level (60 s of steady tone)");
{
    Func<int, (float, float)> quiet = i => (Sine(AmpForRms(-32), 1000, i), 0);
    var g = Record("wav", "input1", LowCut.Off, AutoLevelMode.Gentle, quiet, 60);
    var gx = ReadWav(g.Path).Ch[0];
    double gOut = RmsDb(gx, 57, 60);
    Check(Math.Abs(gOut - -24.8) < 1.0, $"Gentle lifts a -32 dB input to {gOut:0.0} dB (expected about -24.8)");
    Check(g.GainDb is double gd && Math.Abs(gd - (gOut + 32)) < 0.5, $"Gentle readout {g.GainDb:+0.0} dB matches the file");

    var s = Record("wav", "input1", LowCut.Off, AutoLevelMode.Stronger, quiet, 60);
    double sOut = RmsDb(ReadWav(s.Path).Ch[0], 57, 60);
    Check(Math.Abs(sOut - -21.8) < 1.0, $"Stronger lifts it to {sOut:0.0} dB (expected about -21.8)");

    var loud = Record("wav", "input1", LowCut.Off, AutoLevelMode.Gentle, i => (Sine(AmpForRms(-6), 1000, i), 0), 30);
    var lx = ReadWav(loud.Path).Ch[0];
    Check(RmsDb(lx, 27, 30) < -10, $"Gentle turns a -6 dB input down to {RmsDb(lx, 27, 30):0.0} dB");
    Check(Db(Peak(lx)) <= -0.95, $"no peak above -1 dBFS (highest {Db(Peak(lx)):0.00} dBFS)");

    var both = Record("wav", "input1", LowCut.Hz80, AutoLevelMode.Gentle, i => (Sine(AmpForRms(-32), 1000, i) + Sine(0.1, 40, i), 0), 60);
    var bx = ReadWav(both.Path).Ch[0];
    Check(ToneDb(bx, 40, 57, 60) < Db(0.1) - 12, $"80 Hz + Gentle: rumble stays down ({ToneDb(bx, 40, 57, 60):0.0} dB) after the lift");
    Check(ToneDb(bx, 1000, 57, 60) > Db(AmpForRms(-32)) + 5, $"80 Hz + Gentle: 1 kHz lifted by {ToneDb(bx, 1000, 57, 60) - Db(AmpForRms(-32)):0.0} dB (rumble did not fool it)");

    var st = Record("wav", "stereo", LowCut.Off, AutoLevelMode.Gentle, i => (Sine(AmpForRms(-32), 1000, i), Sine(AmpForRms(-38), 500, i)), 40);
    var sw = ReadWav(st.Path);
    double diff = RmsDb(sw.Ch[0], 37, 40) - RmsDb(sw.Ch[1], 37, 40);
    Check(Math.Abs(diff - 6) < 0.2, $"stereo: one gain for both inputs (left still {diff:0.00} dB above right, was 6)");
    Check(RmsDb(sw.Ch[0], 37, 40) > -31, "stereo: and it was lifted");

    // Mono: the input that is not recorded must reach the meter as it came in.
    bool untouched = true;
    Record("wav", "input1", LowCut.Hz120, AutoLevelMode.Stronger, Mix, 5, inspect: (before, after, n) =>
    {
        for (int i = 0; i < n; i++) if (before[i * 2 + 1] != after[i * 2 + 1]) untouched = false;
    });
    Check(untouched, "input 1 recorded: input 2 is left exactly as it came in (the dimmed meter)");
    bool untouched1 = true;
    Record("wav", "input2", LowCut.Hz120, AutoLevelMode.Stronger, Mix, 5, inspect: (before, after, n) =>
    {
        for (int i = 0; i < n; i++) if (before[i * 2] != after[i * 2]) untouched1 = false;
    });
    Check(untouched1, "input 2 recorded: input 1 is left exactly as it came in");

    var m = Record("mp3", "input1", LowCut.Off, AutoLevelMode.Gentle, quiet, 60);
    var mx = ReadMp3Mono(m.Path);
    Check(Math.Abs(RmsDb(mx, 57, 59.5) - -24.8) < 1.0, $"MP3 + Gentle: {RmsDb(mx, 57, 59.5):0.0} dB in the file");
    Check(Math.Abs(mx.Length / (double)SR - 60) < 0.1, $"MP3 length {mx.Length / (double)SR:0.000} s for 60 s fed");
    Check(m.Dropped == 0 && g.Dropped == 0, "nothing dropped");
}

// ---------------------------------------------------------------- WAV kept current
Console.WriteLine("WAV written live (6 s at the M-Track's pace)");
{
    string? crashCopy = null;
    long seenData = 0, seenFile = 0;
    var r = Record("wav", "input1", LowCut.Off, AutoLevelMode.Off, i => (Sine(AmpForRms(-30), 1000, i), 0), 6, realTime: true,
        during: (s, fed) =>
        {
            if (crashCopy != null || fed < 5 * SR) return;
            // What a power cut right now would leave: the file as it is on disk, never finished.
            crashCopy = Path.Combine(scratch, "crash.wav");
            using var src = new FileStream(s.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var dst = File.Create(crashCopy);
            src.CopyTo(dst);
            seenFile = src.Length;
        });
    var crash = ReadWav(crashCopy!);
    seenData = crash.HeaderData;
    Check(seenData > 0 && seenData % 2 == 0 && seenData <= seenFile - 44,
        $"unfinished file: header says {seenData / 88200.0:0.00} s, {(seenFile - 44) / 88200.0:0.00} s on disk");
    Check(seenData >= 2 * 88200, "unfinished file: header is at most a few seconds behind");
    using (var wr = new WaveFileReader(crashCopy!))
        Check(wr.TotalTime.TotalSeconds > 2 && wr.WaveFormat.SampleRate == SR && wr.WaveFormat.BitsPerSample == 16,
            $"unfinished file opens as a WAV ({wr.TotalTime.TotalSeconds:0.00} s, {wr.WaveFormat})");
    using (var mf = new MediaFoundationReader(crashCopy!))
        Check(mf.TotalTime.TotalSeconds > 2, $"unfinished file opens in Windows' own player ({mf.TotalTime.TotalSeconds:0.00} s)");

    var done = ReadWav(r.Path);
    Check(done.HeaderData == done.FileData && done.FileData == 6 * 88200, $"finished file: header {done.HeaderData} bytes = data on disk {done.FileData} = 6 s");
    Check(r.Dropped == 0, "nothing dropped");

    // Waveform of a WAV (finished, and the unfinished copy).
    var opt = new RecorderOptions { RecordingsDir = scratch, DataDir = Path.Combine(scratch, "data") };
    using var waves = new Waveforms(opt, new ActivityLog(opt));
    var wf = await waves.GetAsync(Path.GetFileName(r.Path), r.Path, growing: false);
    byte[] peaks = Convert.FromBase64String(wf.Peaks);
    int expectByte = (int)Math.Round((-27.0 + 60) / 60 * 255);
    Check(wf.Complete && Math.Abs(wf.DurationSec - 6) < 0.05, $"waveform: complete, {wf.DurationSec:0.000} s");
    Check(peaks.Length > 0 && peaks.Skip(2).Take(peaks.Length - 4).All(p => Math.Abs(p - expectByte) <= 2),
        $"waveform: peaks at the tone's level ({peaks.Skip(2).FirstOrDefault()} vs {expectByte})");
    var fine = await waves.GetAsync(Path.GetFileName(r.Path), r.Path, false, 1, 2);
    Check(Math.Abs(fine.BucketSeconds - 576.0 / SR) < 1e-9 && Convert.FromBase64String(fine.Peaks).Length >= 75,
        "waveform: fine values for a stretch, 13 ms each");
    var wc = await waves.GetAsync("crash.wav", crashCopy!, growing: true);
    Check(wc.DurationSec > 4.5 && !wc.Complete, $"waveform of the unfinished copy, read as growing: {wc.DurationSec:0.00} s");
}

// ---------------------------------------------------------------- settings
Console.WriteLine("Settings file");
{
    var opt = new RecorderOptions { DataDir = Path.Combine(scratch, "settings") };
    Directory.CreateDirectory(opt.DataDir);
    File.WriteAllText(Path.Combine(opt.DataDir, "settings.json"), "{\"InputMode\":\"input2\",\"BitrateKbps\":256,\"DefaultName\":\"Recording\"}");
    var log = new ActivityLog(opt);
    var store = new SettingsStore(opt, log);
    var c = store.Current;
    Check(c.InputMode == "input2" && c.BitrateKbps == 256 && c.Format == "mp3" && c.LowCutHz == 0 && c.AutoLevel == "gentle" && c.HoldToStop,
        $"an older settings.json loads with the new defaults: {c}");
    Check(store.Update(c with { LowCutHz = 100 }) != null, "low-cut 100 refused: " + store.Update(c with { LowCutHz = 100 }));
    Check(store.Update(c with { AutoLevel = "max" }) != null, "auto level \"max\" refused: " + store.Update(c with { AutoLevel = "max" }));
    Check(store.Update(c with { Format = "flac" }) != null, "format \"flac\" refused: " + store.Update(c with { Format = "flac" }));
    Check(store.Update(c with { Format = "wav", LowCutHz = 80, AutoLevel = "stronger", HoldToStop = false }) == null, "WAV, 80 Hz, Stronger, hold off accepted");
    var again = new SettingsStore(new RecorderOptions { DataDir = opt.DataDir }, log).Current;
    Check(again with { SectionNames = null } == c with { Format = "wav", LowCutHz = 80, AutoLevel = "stronger", HoldToStop = false, SectionNames = null },
        $"and read back after a restart: {again}");

    // Section names offered in the file viewer.
    Check(c.SectionNames != null && c.SectionNames.SequenceEqual(RecorderOptions.DefaultSectionNames),
        "an older settings.json gets the standard section names: " + string.Join(", ", c.SectionNames ?? []));
    c = store.Current;
    Check(store.Update(c with { SectionNames = new[] { " Opening ", "Talk  one", "", "talk ONE", "Close" } }) == null, "section names accepted");
    var names = new SettingsStore(new RecorderOptions { DataDir = opt.DataDir }, log).Current.SectionNames!;
    Check(names.SequenceEqual(new[] { "Opening", "Talk one", "Close" }), "trimmed, blanks and repeats dropped, kept after a restart: " + string.Join(", ", names));
    Check(store.Update(store.Current with { SectionNames = null }) == null && store.Current.SectionNames!.SequenceEqual(names),
        "a save without section names keeps them");
    Check(store.Update(c with { SectionNames = new[] { "a/b" } }) != null, "a name with / refused: " + store.Update(c with { SectionNames = new[] { "a/b" } }));
    Check(store.Update(c with { SectionNames = new[] { "a,b" } }) != null, "a name with a comma refused");
    Check(store.Update(c with { SectionNames = new[] { new string('x', 41) } }) != null, "a 41-character name refused");
    Check(store.Update(c with { SectionNames = Enumerable.Range(1, 13).Select(i => "N" + i).ToArray() }) != null, "13 names refused");
    Check(store.Update(c with { SectionNames = Array.Empty<string>() }) == null && store.Current.SectionNames!.Length == 0, "an empty list is allowed");
    var p = SettingsStore.Processing(new RecorderOptions { LowCutHz = 120, AutoLevel = "off", InputMode = "stereo" });
    Check(p == new ProcessingSettings(LowCut.Hz120, AutoLevelMode.Off, LevelSource.Both), $"settings map to processing: {p}");
    Check(SettingsStore.Processing(new RecorderOptions()) == new ProcessingSettings(LowCut.Off, AutoLevelMode.Gentle, LevelSource.Left),
        "defaults: low-cut off, auto level gentle");
}

Console.WriteLine(failures == 0 ? "ok: all checks passed" : $"FAIL: {failures} check(s) failed");
return failures == 0 ? 0 : 1;
