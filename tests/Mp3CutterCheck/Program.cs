// Checks Mp3Cutter on MP3 files made here from generated test tones with the
// same encoder the recorder uses (NAudio.Lame), at 192/256/320 kbps, mono and
// stereo. Decoding uses Windows' own MP3 decoder (Media Foundation), so the
// check does not trust the cutter's own reading of its output.
//
// Run from the repository folder:
//   & "C:\Program Files\dotnet\dotnet.exe" run --project tests\Mp3CutterCheck
// Optional: a scratch folder as the first argument. Default:
// %TEMP%\SoundRecorderMp3Check (wiped at the start). Never C:\Recordings.
// Add "--long" to also time a two-hour file. Exit code 0 means every check passed.

using System.Diagnostics;
using System.Security.Cryptography;
using NAudio.Lame;
using NAudio.Wave;
using SoundRecorder;

bool longCheck = args.Contains("--long");
string scratch = args.FirstOrDefault(a => !a.StartsWith("--"))
    ?? Path.Combine(Path.GetTempPath(), "SoundRecorderMp3Check");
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

const int Rate = 44100;
const double Seconds = 30;
const double FrameSec = 1152.0 / Rate;

foreach (int kbps in new[] { 192, 256, 320 })
foreach (int channels in new[] { 1, 2 })
{
    string label = $"{kbps}k {(channels == 1 ? "mono" : "stereo")}";
    Console.WriteLine($"\n=== {label} ===");
    string dir = Path.Combine(scratch, $"{kbps}_{channels}");
    Directory.CreateDirectory(dir);
    string source = Path.Combine(dir, "Recording_2026-12-06_1000.mp3");
    Encode(source, kbps, channels);
    string hashBefore = Hash(source);
    var timeBefore = File.GetLastWriteTimeUtc(source);

    var info = Mp3Cutter.Analyze(source);
    int borrowing = info.Frames.Count(f => f.MainDataBegin > 0);
    Console.WriteLine($"  source: {info.FrameCount} frames, {info.DurationSeconds:F3} s, Info header frame: {(info.HadInfoFrame ? "yes (skipped)" : "no")}, " +
                      $"frames borrowing from the bit reservoir: {borrowing} ({100.0 * borrowing / info.FrameCount:F0}%), largest {info.Frames.Max(f => f.MainDataBegin)} bytes");
    Check(info.BitrateKbps == kbps && info.Channels == channels && info.SampleRate == Rate, "format read correctly");
    Check(Math.Abs(info.DurationSeconds - Seconds) < 3 * FrameSec, $"duration {info.DurationSeconds:F3} s is about {Seconds} s");
    Check(info.DamagedBytes == 0 && info.TruncatedBytes == 0, "no damaged or missing bytes in a clean file");
    var srcDecoded = Decode(source);
    Check(Math.Abs(srcDecoded[0].Length / (double)Rate - info.DurationSeconds) <= 2 * FrameSec, "Windows decodes the source to the same length");

    // ---- trim, starting on a frame that borrows from the reservoir
    int startFrame = FirstFrameFrom(info, 5.3, borrow: true);
    double start = startFrame * FrameSec + 0.004, end = 20.7;
    string trimName = Mp3Cutter.SuggestTrimName(source);
    var trim = Mp3Cutter.Trim(source, start, end, trimName);
    Check(trim.Ok, $"trim {start:F3}-{end} s: {trim.Message}");
    if (trim.Ok)
    {
        var p = trim.Files[0];
        Check(Path.GetFileName(p.Path) == "Recording_2026-12-06_1000_trim.mp3", $"trim saved as {Path.GetFileName(p.Path)}");
        Check(Math.Abs(p.AudioSeconds - (end - start)) <= FrameSec, $"trim length {p.AudioSeconds:F3} s matches {end - start:F3} s within one frame");
        Check(p.HasSilentLeadIn, $"silent lead-in frame added (cut frame borrows {info.Frames[startFrame].MainDataBegin} bytes)");
        CheckPiece(p, srcDecoded, info, startFrame, channels);
        NaiveComparison(source, info, startFrame, info.FrameAt(end), srcDecoded, Path.Combine(dir, "naive.mp3"));
    }

    // ---- trim on a frame that borrows nothing, if there is one
    int cleanFrame = FirstFrameFrom(info, 3.0, borrow: false);
    if (cleanFrame >= 0 && cleanFrame < info.FrameCount - 200)
    {
        var t2 = Mp3Cutter.Trim(source, cleanFrame * FrameSec, cleanFrame * FrameSec + 4, Mp3Cutter.SuggestTrimName(source));
        Check(t2.Ok && !t2.Files[0].HasSilentLeadIn && Path.GetFileName(t2.Files[0].Path).EndsWith("_trim_2.mp3"),
            $"trim at a frame needing no reservoir: no lead-in frame, saved as {(t2.Ok ? Path.GetFileName(t2.Files[0].Path) : t2.Message)}");
        if (t2.Ok) CheckPiece(t2.Files[0], srcDecoded, info, cleanFrame, channels);
    }
    else Console.WriteLine("  (no frame without reservoir use found after 3 s: skipped that case)");

    // ---- split
    int splitFrame = FirstFrameFrom(info, 12.34, borrow: true);
    var (nameA, nameB) = Mp3Cutter.SuggestSplitNames(source);
    var split = Mp3Cutter.Split(source, splitFrame * FrameSec, nameA, nameB);
    Check(split.Ok, $"split at {splitFrame * FrameSec:F3} s: {split.Message}");
    if (split.Ok)
    {
        var a = split.Files[0];
        var b = split.Files[1];
        Check(Path.GetFileName(a.Path).EndsWith("_part1.mp3") && Path.GetFileName(b.Path).EndsWith("_part2.mp3"), "split names _part1 / _part2");
        var ia = Mp3Cutter.Analyze(a.Path);
        var ib = Mp3Cutter.Analyze(b.Path);
        int audioB = ib.FrameCount - (b.HasSilentLeadIn ? 1 : 0);
        Check(ia.FrameCount + audioB == info.FrameCount, $"parts hold {ia.FrameCount} + {audioB} = {info.FrameCount} frames, all of the original");
        Check(Math.Abs(a.AudioSeconds + b.AudioSeconds - info.DurationSeconds) < 1e-6, "part lengths add up to the original exactly");
        CheckPiece(a, srcDecoded, info, 0, channels);
        CheckPiece(b, srcDecoded, info, splitFrame, channels);
    }

    // ---- refusals
    string existing = trimName;
    string existingHash = File.Exists(existing) ? Hash(existing) : "";
    var r1 = Mp3Cutter.Trim(source, 1, 5, existing);
    Check(!r1.Ok && r1.Message.Contains("already a file") && Hash(existing) == existingHash, $"will not overwrite: \"{r1.Message}\"");
    var r2 = Mp3Cutter.Trim(source, 1, 5, source);
    Check(!r2.Ok, $"will not write over the original: \"{r2.Message}\"");
    var r3 = Mp3Cutter.Trim(source, 3, 3.5, Path.Combine(dir, "short.mp3"));
    Check(!r3.Ok && !File.Exists(Path.Combine(dir, "short.mp3")), $"too short: \"{r3.Message}\"");
    var r4 = Mp3Cutter.Trim(source, 0, 999, Path.Combine(dir, "whole.mp3"));
    Check(!r4.Ok, $"whole file: \"{r4.Message}\"");
    var r5 = Mp3Cutter.Split(source, 0.3, Path.Combine(dir, "x1.mp3"), Path.Combine(dir, "x2.mp3"));
    Check(!r5.Ok && !File.Exists(Path.Combine(dir, "x1.mp3")), $"split too near the start: \"{r5.Message}\"");
    var r6 = Mp3Cutter.Split(source, 10, Path.Combine(dir, "new1.mp3"), existing);
    Check(!r6.Ok && !File.Exists(Path.Combine(dir, "new1.mp3")), $"split with one name taken saves neither: \"{r6.Message}\"");
    var r7 = Mp3Cutter.Trim(source, 1, 5, Path.Combine(dir, "wrong.wav"));
    Check(!r7.Ok, $"not .mp3: \"{r7.Message}\"");

    // ---- truncated, zero-tailed and damaged copies (power cut)
    int k = info.FrameCount / 2;
    string cut = Path.Combine(dir, "cut.mp3");
    CopyPrefix(source, cut, info.Frames[k].Offset + 300, zeros: 0);
    var ic = Mp3Cutter.Analyze(cut);
    Check(ic.FrameCount == k && ic.TruncatedBytes == 300, $"file cut mid-frame: {ic.FrameCount} whole frames kept, {ic.TruncatedBytes} bytes of the broken frame ignored");
    string zeroTail = Path.Combine(dir, "zerotail.mp3");
    CopyPrefix(source, zeroTail, info.Frames[k].Offset + 300, zeros: 65536);
    var iz = Mp3Cutter.Analyze(zeroTail);
    Check(iz.FrameCount == k, $"file ending in 64 KB of zeros: {iz.FrameCount} frames, {iz.TruncatedBytes} bytes ignored");
    var tz = Mp3Cutter.Trim(zeroTail, 2, 999, Path.Combine(dir, "zerotail_trim.mp3"));
    Check(tz.Ok, $"trim of that file to its end: {tz.Message}");
    if (tz.Ok)
    {
        var dz = Decode(tz.Files[0].Path);
        Check(Math.Abs(dz[0].Length / (double)Rate - tz.Files[0].DurationSeconds) <= FrameSec, "it decodes to the expected length");
    }
    string damaged = Path.Combine(dir, "damaged.mp3");
    File.Copy(source, damaged);
    using (var fs = new FileStream(damaged, FileMode.Open, FileAccess.Write))
    {
        fs.Position = info.Frames[k].Offset + 10;
        fs.Write(new byte[3000]);
    }
    var idm = Mp3Cutter.Analyze(damaged);
    Check(idm.DamagedBytes > 0 && idm.FrameCount > info.FrameCount - 10 && idm.FrameCount < info.FrameCount,
        $"damaged middle: skipped {idm.DamagedBytes} bytes, kept {idm.FrameCount} of {info.FrameCount} frames");

    Check(Hash(source) == hashBefore && File.GetLastWriteTimeUtc(source) == timeBefore, "source is byte-for-byte unchanged");
    Check(Directory.GetFiles(dir, "*.tmp").Length == 0, "no temporary files left behind");
}

// ---- odds and ends
Console.WriteLine("\n=== other files and names ===");
{
    string dir = Path.Combine(scratch, "names");
    Directory.CreateDirectory(dir);
    string src = Path.Combine(dir, "Recording_2026-12-06_1000.mp3");
    File.WriteAllText(src, "this is not audio");
    var notMp3 = Mp3Cutter.Trim(src, 1, 5, Path.Combine(dir, "a.mp3"));
    Check(!notMp3.Ok, $"not an MP3: \"{notMp3.Message}\"");
    var missing = Mp3Cutter.Trim(Path.Combine(dir, "gone.mp3"), 1, 5, Path.Combine(dir, "b.mp3"));
    Check(!missing.Ok, $"missing file: \"{missing.Message}\"");
    File.WriteAllText(Path.Combine(dir, "Recording_2026-12-06_1000_part2.mp3"), "");
    var (a, b) = Mp3Cutter.SuggestSplitNames(src);
    Check(Path.GetFileName(a) == "Recording_2026-12-06_1000_part1_2.mp3" && Path.GetFileName(b) == "Recording_2026-12-06_1000_part2_2.mp3",
        $"split names skip a taken pair: {Path.GetFileName(a)}, {Path.GetFileName(b)}");
}

if (longCheck)
{
    Console.WriteLine("\n=== two-hour file ===");
    string src = Path.Combine(scratch, "192_1", "Recording_2026-12-06_1000.mp3");
    var info = Mp3Cutter.Analyze(src);
    string big = Path.Combine(scratch, "long.mp3");
    byte[] audio = File.ReadAllBytes(src)[(int)info.Frames[0].Offset..];
    using (var fs = File.Create(big))
        for (int i = 0; i < 240; i++) fs.Write(audio);
    var sw = Stopwatch.StartNew();
    var bi = Mp3Cutter.Analyze(big);
    Console.WriteLine($"  analyse {new FileInfo(big).Length / 1e6:F0} MB, {bi.DurationSeconds / 3600:F2} h: {sw.ElapsedMilliseconds} ms");
    sw.Restart();
    var bt = Mp3Cutter.Trim(big, 600, 6600, Path.Combine(scratch, "long_trim.mp3"));
    Console.WriteLine($"  trim 100 minutes out of it: {sw.ElapsedMilliseconds} ms");
    Check(bt.Ok, $"two-hour trim: {bt.Message}");
}

Console.WriteLine(failures == 0 ? "\nALL CHECKS PASSED" : $"\n{failures} CHECK(S) FAILED");
return failures == 0 ? 0 : 1;

// ====================================================================== helpers

void CheckPiece(Mp3Piece piece, float[][] src, Mp3Info info, int sourceFrame, int channels)
{
    string name = Path.GetFileName(piece.Path);
    var pi = Mp3Cutter.Analyze(piece.Path);
    Check(pi.FrameCount == piece.Frames && pi.DamagedBytes == 0 && pi.TruncatedBytes == 0 && !pi.HadInfoFrame,
        $"{name}: {pi.FrameCount} clean frames, as reported");
    Check(pi.Frames.Count(f => f.MainDataBegin > 0) == 0 || ReservoirAlwaysAvailable(pi),
        $"{name}: every frame finds the reservoir bytes it borrows");
    float[][] dec;
    try { dec = Decode(piece.Path); }
    catch (Exception ex) { Check(false, $"{name}: Windows could not decode it: {ex.Message}"); return; }
    Check(dec.Length == channels, $"{name}: decodes with {channels} channel(s)");
    Check(Math.Abs(dec[0].Length / (double)Rate - piece.DurationSeconds) <= FrameSec,
        $"{name}: decoded length {dec[0].Length / (double)Rate:F3} s matches {piece.DurationSeconds:F3} s");

    int lead = piece.HasSilentLeadIn ? 1 : 0;
    int baseSample = (sourceFrame - lead) * 1152;
    for (int c = 0; c < channels; c++)
    {
        int lag = BestLag(dec[c], src[c], baseSample);
        // From the second real frame on, the cut file must decode exactly like the original.
        int from = (lead + 1) * 1152 + Math.Max(0, -lag), to = dec[c].Length - 2 * 1152;
        float maxDiff = 0;
        for (int i = from; i < to; i++)
        {
            int j = baseSample + lag + i;
            if (j < 0 || j >= src[c].Length) continue;
            maxDiff = Math.Max(maxDiff, Math.Abs(dec[c][i] - src[c][j]));
        }
        Check(maxDiff < 1e-4f,
            $"{name} ch{c + 1}: same samples as the original after the first real frame (largest difference {maxDiff:G2})");
        // No glitch at the start. The first real frame cannot be sample-exact
        // (the decoder has no earlier audio to blend with), but it must not
        // jump: no more than 3 dB above the original around the cut.
        float startPeak = Peak(dec[c], 0, (lead + 1) * 1152);
        float srcPeak = Peak(src[c], Math.Max(0, baseSample + lag), (lead + 2) * 1152);
        double db = 20 * Math.Log10((startPeak + 1e-6) / (srcPeak + 1e-6));
        Check(startPeak <= srcPeak * 1.41f + 1e-3f,
            $"{name} ch{c + 1}: no jump at the start: peak {startPeak:F3} vs original {srcPeak:F3} ({db:+0.0;-0.0} dB)");
    }
}

static bool ReservoirAlwaysAvailable(Mp3Info info)
{
    long available = 0;
    foreach (var f in info.Frames)
    {
        if (f.MainDataBegin > available) return false;
        available += f.DataLength;
    }
    return true;
}

void NaiveComparison(string source, Mp3Info info, int start, int end, float[][] src, string path)
{
    // What a plain byte cut would do, to show why the lead-in frame is there.
    using (var i = File.OpenRead(source))
    using (var o = File.Create(path))
    {
        i.Position = info.Frames[start].Offset;
        var buf = new byte[info.Frames[end - 1].End - info.Frames[start].Offset];
        i.ReadExactly(buf);
        o.Write(buf);
    }
    var dec = Decode(path);
    int lag = BestLag(dec[0], src[0], start * 1152);
    float maxDiff = 0;
    for (int i = 0; i < 2 * 1152; i++)
    {
        int j = start * 1152 + lag + i;
        if (j >= 0 && j < src[0].Length) maxDiff = Math.Max(maxDiff, Math.Abs(dec[0][i] - src[0][j]));
    }
    Console.WriteLine($"  (for comparison, a plain byte cut without the lead-in frame differs from the original by up to {maxDiff:F3} in its first two frames)");
    File.Delete(path);
}

static int BestLag(float[] dec, float[] src, int baseSample)
{
    int w0 = Math.Min(20 * 1152, dec.Length / 2), wn = Math.Min(4096, dec.Length - w0);
    int best = 0;
    double bestErr = double.MaxValue;
    for (int lag = -3000; lag <= 3000; lag++)
    {
        double err = 0;
        for (int i = w0; i < w0 + wn; i += 4)
        {
            int j = baseSample + lag + i;
            if (j < 0 || j >= src.Length) { err = double.MaxValue; break; }
            err += Math.Abs(dec[i] - src[j]);
            if (err >= bestErr) break;
        }
        if (err < bestErr) { bestErr = err; best = lag; }
    }
    return best;
}

static float Peak(float[] x, int from, int count)
{
    float p = 0;
    for (int i = from; i < Math.Min(x.Length, from + count); i++) p = Math.Max(p, Math.Abs(x[i]));
    return p;
}

static int FirstFrameFrom(Mp3Info info, double seconds, bool borrow)
{
    for (int i = info.FrameAt(seconds); i < info.FrameCount; i++)
        if ((info.Frames[i].MainDataBegin > 0) == borrow) return i;
    return -1;
}

static void Encode(string path, int kbps, int channels)
{
    // A slow frequency sweep with a pulsing level and a little noise: never
    // repeats (so alignment is unambiguous) and keeps the reservoir busy.
    var rng = new Random(kbps * 10 + channels);
    using var writer = new LameMP3FileWriter(path, new WaveFormat(Rate, 16, channels), kbps);
    int total = (int)(Seconds * Rate);
    var block = new byte[4096 * 2 * channels];
    double phase0 = 0, phase1 = 0;
    for (int n = 0; n < total;)
    {
        int count = Math.Min(4096, total - n), o = 0;
        for (int i = 0; i < count; i++, n++)
        {
            double t = n / (double)Rate;
            double f = 150 * Math.Pow(20, t / Seconds);
            double env = 0.2 + 0.8 * Math.Abs(Math.Sin(2 * Math.PI * 0.3 * t));
            phase0 += 2 * Math.PI * f / Rate;
            phase1 += 2 * Math.PI * f * 1.5 / Rate;
            for (int c = 0; c < channels; c++)
            {
                double v = 0.45 * env * Math.Sin(c == 0 ? phase0 : phase1) + 0.04 * (rng.NextDouble() * 2 - 1);
                short s = (short)Math.Round(v * 32767);
                block[o++] = (byte)s;
                block[o++] = (byte)(s >> 8);
            }
        }
        writer.Write(block, 0, o);
    }
}

static float[][] Decode(string path)
{
    using var reader = new MediaFoundationReader(path);
    var sp = reader.ToSampleProvider();
    int ch = sp.WaveFormat.Channels;
    var all = new List<float>();
    var buf = new float[4096 * ch];
    int n;
    while ((n = sp.Read(buf.AsSpan())) > 0) all.AddRange(buf.AsSpan(0, n));
    if (sp.WaveFormat.SampleRate != Rate) throw new Exception($"decoded at {sp.WaveFormat.SampleRate} Hz");
    var outp = new float[ch][];
    for (int c = 0; c < ch; c++)
    {
        outp[c] = new float[all.Count / ch];
        for (int i = 0; i < outp[c].Length; i++) outp[c][i] = all[i * ch + c];
    }
    foreach (var x in outp)
        if (x.Any(v => !float.IsFinite(v))) throw new Exception("decoded audio contains invalid samples");
    return outp;
}

static void CopyPrefix(string from, string to, long bytes, int zeros)
{
    var data = File.ReadAllBytes(from)[..(int)bytes];
    using var fs = File.Create(to);
    fs.Write(data);
    fs.Write(new byte[zeros]);
}

static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
