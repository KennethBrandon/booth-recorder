using SoundRecorder;

// Checks for LowCutFilter, AutoLevel/PeakLimiter and AudioProcessor in
// src\Recorder, using generated signals only. Prints each check and the
// gain-over-time tables; exit code 1 if any check fails. Run from the repo root:
//   & "C:\Program Files\dotnet\dotnet.exe" run -c Release --project tests\AudioProcessingCheck
//
// These signals prove the mechanics (frequencies, timing, gates, peak ceiling,
// block-size independence). They do not prove the sound is pleasant: that
// needs real speech and music from the mixer.

const int SR = 44100;
int failed = 0, passed = 0;

void Check(string what, bool ok)
{
    if (ok) passed++; else failed++;
    Console.WriteLine((ok ? "  ok    " : "  FAIL  ") + what);
}

// ------------------------------------------------------------------ signals

double[] Sine(double hz, double amp, double seconds)
{
    var x = new double[(int)(seconds * SR)];
    for (int i = 0; i < x.Length; i++) x[i] = amp * Math.Sin(2 * Math.PI * hz * i / SR);
    return x;
}

double[] Noise(double seconds, double levelDb, int seed)
{
    var rng = new Random(seed);
    var x = new double[(int)(seconds * SR)];
    double a = Math.Pow(10, levelDb / 20) * Math.Sqrt(3); // uniform noise: RMS = a / sqrt(3)
    for (int i = 0; i < x.Length; i++) x[i] = a * (rng.NextDouble() * 2 - 1);
    return x;
}

// Speech-like: syllables of 120-220 ms (4-5 per second) with small gaps,
// grouped into phrases of 1.5-4 s separated by 0.3-1 s pauses. Each syllable
// varies by +/-4 dB. The carrier is a buzz at a wandering pitch plus filtered
// noise, which gives a speech-like peak-to-average ratio. levelDb is the RMS
// level across the phrases (pauses excluded).
double[] Speech(double seconds, double levelDb, int seed)
{
    var rng = new Random(seed);
    int n = (int)(seconds * SR);
    var env = new double[n];
    var inPhrase = new bool[n];
    int i = 0;
    while (i < n)
    {
        int phraseEnd = Math.Min(n, i + (int)((1.5 + 2.5 * rng.NextDouble()) * SR));
        while (i < phraseEnd)
        {
            int syl = (int)((0.12 + 0.10 * rng.NextDouble()) * SR);
            double amp = Math.Pow(10, (rng.NextDouble() * 8 - 4) / 20);
            for (int j = 0; j < syl && i < phraseEnd; j++, i++)
            {
                double s = Math.Sin(Math.PI * j / syl);
                env[i] = amp * s * s;
                inPhrase[i] = true;
            }
            int gap = (int)((0.03 + 0.08 * rng.NextDouble()) * SR);
            for (int j = 0; j < gap && i < phraseEnd; j++, i++) inPhrase[i] = true;
        }
        i += (int)((0.3 + 0.7 * rng.NextDouble()) * SR);
    }

    var x = new double[n];
    double phase = 0, lp = 0, hp = 0, prev = 0;
    double f0 = 140;
    for (i = 0; i < n; i++)
    {
        if (i % 2205 == 0) f0 = 110 + 80 * rng.NextDouble();
        phase += f0 / SR;
        if (phase >= 1) phase -= 1;
        double buzz = 0;
        for (int h = 1; h <= 12; h++) buzz += Math.Sin(2 * Math.PI * h * phase) / h;
        double w = rng.NextDouble() * 2 - 1;
        lp += (w - lp) * 0.2;            // soften the hiss
        hp = 0.98 * (hp + lp - prev);    // and take out its low end
        prev = lp;
        x[i] = env[i] * (0.5 * buzz + 1.5 * hp);
    }

    double sum = 0; int count = 0;
    for (i = 0; i < n; i++) if (inPhrase[i]) { sum += x[i] * x[i]; count++; }
    double scale = Math.Pow(10, levelDb / 20) / Math.Sqrt(sum / Math.Max(1, count));
    for (i = 0; i < n; i++) x[i] *= scale;
    return x;
}

double[] Concat(params double[][] parts) => parts.SelectMany(p => p).ToArray();

float[] Stereo(double[] l, double[]? r = null)
{
    r ??= l;
    var buf = new float[l.Length * 2];
    for (int i = 0; i < l.Length; i++) { buf[2 * i] = (float)l[i]; buf[2 * i + 1] = (float)r[i]; }
    return buf;
}

double RmsDb(float[] buf, double fromSec, double toSec, int channel = 0)
{
    int a = (int)(fromSec * SR), b = Math.Min(buf.Length / 2, (int)(toSec * SR));
    double s = 0;
    for (int i = a; i < b; i++) s += (double)buf[2 * i + channel] * buf[2 * i + channel];
    return 10 * Math.Log10(s / Math.Max(1, b - a) + 1e-20);
}

double PeakAbs(float[] buf, double fromSec = 0, double toSec = double.MaxValue)
{
    int a = (int)(fromSec * 2 * SR), b = (int)Math.Min(buf.Length, toSec * 2 * SR);
    double p = 0;
    for (int i = a; i < b; i++) p = Math.Max(p, Math.Abs(buf[i]));
    return p;
}

// Processes in 10 ms blocks and returns the rider gain after each block (100 per second).
double[] RunAuto(AutoLevel al, float[] buf)
{
    int block = SR / 100 * 2;
    var gains = new double[buf.Length / block + 1];
    int n = 0;
    for (int o = 0; o < buf.Length; o += block)
    {
        al.Process(buf.AsSpan(o, Math.Min(block, buf.Length - o)));
        gains[n++] = al.GainDb;
    }
    return gains[..n];
}

double At(double[] gains, double sec) => gains[Math.Min(gains.Length - 1, (int)(sec * 100) - 1)];

string Db(double v) => (v >= 0 ? "+" : "") + v.ToString("0.0") + " dB";

// ------------------------------------------------------------------ 1. low-cut

Console.WriteLine("Low-cut filter (4th-order Butterworth high-pass), 1 s sine after 1 s settling:");
foreach (var cut in new[] { 80, 120 })
{
    foreach (var hz in new[] { 40.0, 300.0, 1000.0 })
    {
        var buf = Stereo(Sine(hz, 0.5, 2));
        var inDb = RmsDb(buf, 1, 2);
        var f = new LowCutFilter(cut, SR, 2);
        for (int o = 0; o < buf.Length; o += 882) f.Process(buf.AsSpan(o, Math.Min(882, buf.Length - o)));
        double change = RmsDb(buf, 1, 2) - inDb;
        double changeR = RmsDb(buf, 1, 2, 1) - inDb;
        if (hz == 40)
            Check($"{cut} Hz cut: 40 Hz changed by {change:0.0} dB (want at least 20 dB down)", change < -20 && Math.Abs(change - changeR) < 1e-6);
        else
            Check($"{cut} Hz cut: {hz} Hz changed by {change:0.000} dB (want within 0.1 dB)", Math.Abs(change) < 0.1 && Math.Abs(change - changeR) < 1e-6);
    }
}

// ------------------------------------------------------------------ 2. rider timing

Console.WriteLine();
Console.WriteLine($"Gain rider, speech-like signal (target {AutoLevel.TargetDb} dBFS):");
foreach (var preset in new[] { AutoLevelPreset.Gentle, AutoLevelPreset.Stronger })
{
    // Quiet speaker, 12 dB under the target.
    var quiet = Stereo(Speech(40, -32, 1));
    var al = new AutoLevel(preset, SR, 2);
    var g = RunAuto(al, quiet);
    double final = At(g, 40);
    Check($"{preset.Name}: quiet speech (-32 dBFS) lifted to {Db(final)} after 40 s (want more than +5 dB)", final > 5);
    Check($"{preset.Name}: ... but only {Db(At(g, 0.5))} after 0.5 s and {Db(At(g, 2))} after 2 s (want under 40% of final at 0.5 s)",
        At(g, 0.5) < 0.4 * final && At(g, 2) < final);
    double outDb = RmsDb(quiet, 30, 40) - 0; // includes pauses; compare with input over the same span
    double inDb = 10 * Math.Log10(Speech(40, -32, 1).Skip(30 * SR).Take(10 * SR).Select(v => v * v).Average());
    Check($"{preset.Name}: last 10 s output {outDb:0.0} dBFS vs input {inDb:0.0} dBFS: closer to target", Math.Abs(outDb - AutoLevel.TargetDb) < Math.Abs(inDb - AutoLevel.TargetDb));

    // Loud speaker, 12 dB over the target.
    var loud = Stereo(Speech(40, -8, 2));
    al = new AutoLevel(preset, SR, 2);
    g = RunAuto(al, loud);
    final = At(g, 40);
    Check($"{preset.Name}: loud speech (-8 dBFS) brought down to {Db(final)} after 40 s (want below -5 dB)", final < -5);
    Check($"{preset.Name}: ... but only {Db(At(g, 0.1))} after 0.1 s and {Db(At(g, 0.5))} after 0.5 s (not instant)",
        At(g, 0.1) > -1 && At(g, 0.5) > 0.5 * final);
    Check($"{preset.Name}: limiter kept loud speech at or under -1 dBFS (peak {20 * Math.Log10(PeakAbs(loud)):0.00} dBFS, {al.SafetyClips} safety clips)",
        PeakAbs(loud) <= 0.8913 + 1e-6 && al.SafetyClips == 0);
}

// ------------------------------------------------------------------ 3. no wind-up in silence

Console.WriteLine();
Console.WriteLine("Gain must not climb in near-silence:");
foreach (var preset in new[] { AutoLevelPreset.Gentle, AutoLevelPreset.Stronger })
{
    // From cold: 10 s of hiss at -70 dBFS.
    var al = new AutoLevel(preset, SR, 2);
    var g = RunAuto(al, Stereo(Noise(10, -70, 3)));
    Check($"{preset.Name}: 10 s of -70 dBFS hiss from cold: gain {Db(g.Max())} at most (want 0)", g.Max() < 0.01);

    // After 20 s of quiet speech, 10 s of -70 dBFS hiss.
    al = new AutoLevel(preset, SR, 2);
    g = RunAuto(al, Stereo(Concat(Speech(20, -30, 4), Noise(10, -70, 5))));
    double before = At(g, 20), most = g[2000..].Max();
    Check($"{preset.Name}: after speech gain was {Db(before)}; during 10 s of hiss it peaked at {Db(most)}, ended {Db(At(g, 30))} (want within 0.5 dB)",
        most - before < 0.5 && Math.Abs(At(g, 30) - before) < 0.5);

    // Loud programme, then a pause with room noise at -45 dBFS: above the
    // silence gate, so the pause gate (relative to the recent level) must hold.
    al = new AutoLevel(preset, SR, 2);
    g = RunAuto(al, Stereo(Concat(Speech(30, -16, 6), Noise(10, -45, 7))));
    before = At(g, 30); most = g[3000..].Max();
    Check($"{preset.Name}: speech at -16 dBFS then 10 s of -45 dBFS room noise: gain {Db(before)} -> peak {Db(most)} (want within 0.5 dB)",
        most - before < 0.5);
}

// ------------------------------------------------------------------ 4. +20 dB burst

Console.WriteLine();
Console.WriteLine("Sudden +20 dB burst must never pass the -1 dBFS ceiling:");
foreach (var preset in new[] { AutoLevelPreset.Gentle, AutoLevelPreset.Stronger })
{
    var al = new AutoLevel(preset, SR, 2);
    var buf = Stereo(Concat(Speech(15, -30, 8), Speech(3, -10, 9), Speech(10, -30, 10)));
    var g = RunAuto(al, buf);
    double pk = PeakAbs(buf, 15, 18.1);
    Check($"{preset.Name}: speech burst -30 -> -10 dBFS with gain at {Db(At(g, 15))}: peak {20 * Math.Log10(pk):0.00} dBFS, {al.SafetyClips} safety clips",
        pk <= 0.8913 + 1e-6 && al.SafetyClips == 0);

    al = new AutoLevel(preset, SR, 2);
    var sine = Concat(Speech(15, -30, 11), Sine(1000, 1.0, 2), Sine(60, 1.0, 2), Speech(5, -30, 12));
    buf = Stereo(sine);
    RunAuto(al, buf);
    pk = PeakAbs(buf);
    Check($"{preset.Name}: full-scale 1 kHz and 60 Hz tones after boosted quiet speech: peak {20 * Math.Log10(pk):0.00} dBFS, {al.SafetyClips} safety clips",
        pk <= 0.8913 + 1e-6 && al.SafetyClips == 0);
}

// Limiter on its own: a steady 60 Hz tone 6 dB over the ceiling must come out
// as a clean tone just under the ceiling (no wobble = no distortion).
{
    var lim = new PeakLimiter(SR, 2);
    var buf = Stereo(Sine(60, 1.78, 3));
    lim.Process(buf);
    double maxPk = 0, minPk = 1;
    int period = SR / 60;
    for (int c = 90; c < 170; c++) // cycles in the settled part
    {
        double p = 0;
        for (int i = c * period; i < (c + 1) * period; i++) p = Math.Max(p, Math.Abs(buf[2 * i]));
        maxPk = Math.Max(maxPk, p); minPk = Math.Min(minPk, p);
    }
    Check($"Limiter alone, 60 Hz tone at +4 dBFS: cycle peaks {20 * Math.Log10(minPk):0.000} to {20 * Math.Log10(maxPk):0.000} dBFS (want steady, within 0.05 dB, at or under -1)",
        maxPk <= 0.8913 + 1e-6 && 20 * Math.Log10(maxPk / minPk) < 0.05 && lim.SafetyClips == 0);
}

// ------------------------------------------------------------------ 5. stereo link and source

Console.WriteLine();
Console.WriteLine("Stereo link and level source:");
{
    var s = Speech(20, -25, 13);
    var half = s.Select(v => v * 0.5).ToArray();
    var buf = Stereo(s, half);
    var al = new AutoLevel(AutoLevelPreset.Stronger, SR, 2, LevelSource.Both);
    RunAuto(al, buf);
    double worst = 0;
    for (int i = 0; i < buf.Length; i += 2) worst = Math.Max(worst, Math.Abs(buf[i + 1] - 0.5 * buf[i]));
    Check($"One gain for both channels: right stays exactly half of left (largest difference {worst:E1})", worst < 1e-6);

    var loudRight = Speech(20, -6, 14);
    buf = Stereo(Speech(20, -30, 15), loudRight);
    var left = new AutoLevel(AutoLevelPreset.Gentle, SR, 2, LevelSource.Left);
    var gLeft = RunAuto(left, buf);
    buf = Stereo(Speech(20, -30, 15));
    var alone = new AutoLevel(AutoLevelPreset.Gentle, SR, 2, LevelSource.Left);
    var gAlone = RunAuto(alone, buf);
    Check($"Source=Left ignores a loud input 2: gain {Db(At(gLeft, 20))} vs {Db(At(gAlone, 20))} with input 2 silent", Math.Abs(At(gLeft, 20) - At(gAlone, 20)) < 1e-9);
}

// ------------------------------------------------------------------ 6. block size

Console.WriteLine();
Console.WriteLine("Block size must not change the output:");
{
    var signal = Stereo(Concat(Noise(2, -40, 16), Speech(20, -32, 17), Speech(5, -6, 18), Sine(50, 0.9, 1), Speech(10, -20, 19)),
                        Concat(Speech(38, -24, 20)));
    int FirstDiff(float[] x, float[] y) { for (int i = 0; i < x.Length; i++) if (x[i] != y[i]) return i; return -1; }
    foreach (var (lc, al) in new[] { (LowCut.Hz80, AutoLevelMode.Off), (LowCut.Off, AutoLevelMode.Gentle) })
    {
        float[] RunOne(int blk)
        {
            var p = new AudioProcessor(SR, 2, new ProcessingSettings(lc, al, LevelSource.Both));
            var b = (float[])signal.Clone();
            for (int o = 0; o < b.Length; o += blk * 2) p.Process(b.AsSpan(o, Math.Min(blk * 2, b.Length - o)));
            return b;
        }
        int d = FirstDiff(RunOne(64), RunOne(4410));
        Check($"{lc}/{al} alone: blocks of 64 and 4410 identical (first difference at sample {d})", d < 0);
    }
    float[] Run(Func<int, int> blockFor)
    {
        var p = new AudioProcessor(SR, 2, new ProcessingSettings(LowCut.Hz80, AutoLevelMode.Gentle, LevelSource.Both));
        var b = (float[])signal.Clone();
        int o = 0, n = 0;
        while (o < b.Length)
        {
            int len = Math.Min(blockFor(n++) * 2, b.Length - o);
            p.Process(b.AsSpan(o, len));
            o += len;
        }
        return b;
    }
    var a64 = Run(_ => 64);
    var a4410 = Run(_ => 4410);
    var rng = new Random(21);
    var aRandom = Run(_ => rng.Next(1, 3000));
    bool same1 = a64.AsSpan().SequenceEqual(a4410), same2 = a64.AsSpan().SequenceEqual(aRandom);
    Check($"Blocks of 64 and 4410 frames give identical output ({signal.Length / 2} frames compared)", same1);
    Check("Blocks of random sizes 1-3000 frames give identical output", same2);
}

// ------------------------------------------------------------------ 7. bad input, allocations

Console.WriteLine();
Console.WriteLine("Robustness:");
{
    var p = new AudioProcessor(SR, 2, new ProcessingSettings(LowCut.Hz120, AutoLevelMode.Stronger, LevelSource.Both));
    var bad = new float[882];
    bool threw = false, finite = true;
    try
    {
        for (int k = 0; k < 500; k++) { Array.Clear(bad); p.Process(bad); } // 5 s of digital silence
        for (int i = 0; i < bad.Length; i++) bad[i] = (i % 3) switch { 0 => float.NaN, 1 => float.PositiveInfinity, _ => float.NegativeInfinity };
        p.Process(bad);
        foreach (var v in bad) finite &= float.IsFinite(v);
        var after = Stereo(Speech(5, -25, 22));
        p.Process(after);
        foreach (var v in after) finite &= float.IsFinite(v);
        finite &= float.IsFinite(p.AutoLevelGainDb);
    }
    catch { threw = true; }
    Check($"Silence, NaN and infinity: no exception, every output finite, gain {Db(p.AutoLevelGainDb)}", !threw && finite);

    var block = Stereo(Speech(10, -25, 23));
    p.Process(block.AsSpan(0, 882)); // warm up
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int o = 882; o + 882 <= block.Length; o += 882) p.Process(block.AsSpan(o, 882));
    long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
    Check($"No memory allocated while processing 10 s in 10 ms blocks ({bytes} bytes)", bytes == 0);

    var sw = System.Diagnostics.Stopwatch.StartNew();
    var hour = Stereo(Speech(60, -25, 24));
    for (int rep = 0; rep < 10; rep++)
        for (int o = 0; o + 882 <= hour.Length; o += 882) p.Process(hour.AsSpan(o, 882));
    Console.WriteLine($"  info  10 minutes of stereo audio processed in {sw.Elapsed.TotalSeconds:0.00} s ({600 / sw.Elapsed.TotalSeconds:0}x real time)");

    // Configure keeps the rider gain.
    double g0 = p.AutoLevelGainDb;
    p.Configure(new ProcessingSettings(LowCut.Off, AutoLevelMode.Gentle, LevelSource.Left));
    Check($"Changing settings keeps the gain ({Db(g0)} -> {Db(p.AutoLevelGainDb)}, Gentle limits to +/-9 dB)",
        Math.Abs(p.AutoLevelGainDb - Math.Clamp(g0, -9, 9)) < 1e-6);
    p.Configure(new ProcessingSettings(LowCut.Off, AutoLevelMode.Off, LevelSource.Left));
    var untouched = Stereo(Sine(30, 0.99, 0.1));
    var copy = (float[])untouched.Clone();
    p.Process(untouched);
    Check("Off/Off passes audio through unchanged", untouched.AsSpan().SequenceEqual(copy));
}

// ------------------------------------------------------------------ 8. gain over time

foreach (var preset in new[] { AutoLevelPreset.Gentle, AutoLevelPreset.Stronger })
{
    Console.WriteLine();
    Console.WriteLine($"{preset.Name}: gain over time. Speech-like signal: 0-20 s at -28 dBFS, 20-40 s at -14, 40-60 s at -24 with a 4 s pause at 50 s.");
    Console.WriteLine("  Pumping shows as the gain wobbling within one steady speaker; it should drift, not bounce.");
    var sig = Concat(Speech(20, -28, 30), Speech(20, -14, 31), Speech(10, -24, 32), new double[4 * SR], Speech(6, -24, 33));
    var buf = Stereo(sig);
    var al = new AutoLevel(preset, SR, 2);
    var g = RunAuto(al, buf);
    for (int s10 = 5; s10 <= 600; s10 += 5)
    {
        double t = s10 / 10.0, gain = At(g, t);
        if (s10 % 10 != 0) continue; // print every second
        int bar = (int)Math.Round((gain + 15) * 2);
        Console.WriteLine($"  {t,5:0.0} s  {Db(gain),9}  out {RmsDb(buf, t - 1, t),6:0.0} dBFS  |{new string('#', Math.Max(0, bar))}");
    }
    foreach (var (a, b, name) in new[] { (10.0, 20.0, "first speaker"), (30.0, 40.0, "second speaker"), (44.0, 50.0, "third speaker") })
    {
        var part = g[(int)(a * 100)..(int)(b * 100)];
        double mean = part.Average(), sd = Math.Sqrt(part.Select(v => (v - mean) * (v - mean)).Average());
        // Largest change within any 1 s: wobble you could hear.
        double worst = 0;
        for (int i = 0; i + 100 < part.Length; i++) worst = Math.Max(worst, Math.Abs(part[i + 100] - part[i]));
        Console.WriteLine($"  info  {name} ({a:0}-{b:0} s): gain {Db(mean)} average, spread {sd:0.00} dB, largest change in 1 s {worst:0.00} dB");
    }
    var pause = g[5000..5400];
    Check($"{preset.Name}: gain held through the 4 s pause (moved {pause.Max() - pause.Min():0.00} dB)", pause.Max() - pause.Min() < 0.5);
}

Console.WriteLine();
Console.WriteLine($"{passed} passed, {failed} failed.");
Console.WriteLine("Real tuning needs real speech and music from the mixer; these are generated signals.");
return failed == 0 ? 0 : 1;
