using System.Security.Cryptography;

namespace SoundRecorder;

/// <summary>
/// Trims and splits MP3 recordings without re-encoding: it copies whole MP3
/// frames (26 ms each at 44.1 kHz) from the original into a NEW file. The
/// original is only ever opened for reading, a new file never replaces an
/// existing one, and a half-written file is never left under a real name.
///
/// Every public method that the web page will call returns a
/// <see cref="Mp3CutResult"/> instead of throwing, with a message written for
/// volunteers. <see cref="Analyze"/> throws <see cref="Mp3CutException"/>,
/// whose Message is also plain English.
///
/// <para><b>The bit reservoir, and why a cut starts with 26 ms of silence.</b>
/// MP3 frames are not fully independent. A frame has a fixed size at a fixed
/// bitrate, so the encoder lends spare bytes from easy frames to hard ones:
/// each frame's "main_data_begin" field says its audio data starts up to 511
/// bytes back, inside earlier frames. LAME does this at CBR too, and on our
/// recordings most frames use it (the test prints the share). If a new file
/// simply started at the cut frame, its first frame (and sometimes the next)
/// would point at bytes that are not there. Decoders then play silence,
/// noise or a click, depending on the decoder.</para>
///
/// <para>Ways round it: re-encode (rejected: quality loss and slow), have the
/// recorder switch the reservoir off (rejected: worse sound on every
/// recording, and old recordings would still need this), or move the cut to a
/// frame that needs no borrowed bytes (rejected: such frames can be far apart
/// in real programme). The choice here is the simplest one that is exact: put
/// one extra frame in front of the cut. It is a normal frame header with all
/// audio fields set to zero, so it decodes as 26 ms of silence, and its body
/// carries the bytes that the cut frame borrows, copied from just before the
/// cut. Every following frame then finds exactly the bytes it found in the
/// original. The one thing that cannot be carried over without re-encoding
/// is the decoder's short memory of the audio before the cut, so the first
/// frame after the lead-in is an approximation (in the test it was never more
/// than 1.5 dB above the original, and no click). From the next frame on the
/// new file decodes to exactly the same samples as the original (the test
/// checks this with Windows' own decoder). A plain byte cut, for comparison,
/// lost the first two frames entirely. A frame that borrows nothing (main_data_begin = 0, for example the
/// start of a recording) is copied without a lead-in frame. The end of a cut
/// never needs anything: frames only ever borrow backwards.</para>
///
/// <para>LAME's "Info"/"Xing" header frame (frame count, encoder delay) is
/// dropped from the new files rather than copied, because its numbers would
/// describe the original. The files are constant bitrate, so players work out
/// the length from the file size. An ID3 tag is skipped for the same reason.
/// The recorder writes neither today.</para>
/// </summary>
public static class Mp3Cutter
{
    /// <summary>Shortest piece (seconds) a trim or split may produce.</summary>
    public const double MinimumPieceSeconds = 1.0;

    /// <summary>Free space left over after saving, so a live recording never runs out.</summary>
    public const long DiskReserveBytes = 500L * 1024 * 1024;

    public const int SamplesPerFrame = 1152; // MPEG-1 Layer III

    private static readonly int[] KbpsTable = { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0 };
    private static readonly int[] RateTable = { 44100, 48000, 32000 };

    // ---------------------------------------------------------------- analyse

    /// <summary>
    /// Reads the whole file and lists its MP3 frames. Copes with a file that
    /// ends mid-frame (a power cut) or has damaged or zero-filled stretches:
    /// those bytes are skipped and counted.
    /// </summary>
    public static Mp3Info Analyze(string path)
    {
        if (!File.Exists(path))
            throw new Mp3CutException("That recording could not be found. It may have been renamed or deleted.");
        try
        {
            using var reader = new WindowReader(OpenForReading(path));
            return Index(reader);
        }
        catch (Mp3CutException) { throw; }
        catch (Exception ex)
        {
            throw new Mp3CutException(PlainIoMessage(ex, "reading the recording"), ex);
        }
    }

    private static Mp3Info Index(WindowReader r)
    {
        long length = r.Length;
        long pos = SkipId3v2(r);
        bool hadId3 = pos > 0;
        Span<byte> buf = stackalloc byte[40];

        // Find the first frame: two headers in a row (or one that ends the file).
        long first = FindFrameStart(r, pos, null);
        if (first < 0)
            throw new Mp3CutException("This file does not contain any MP3 audio that the recorder can read.");
        long damaged = first - pos;
        r.ReadAt(first, buf[..4]);
        TryParseHeader(buf[..4], out var lockHdr);
        var format = (lockHdr.SampleRate, lockHdr.Mono);

        var frames = new List<Mp3FrameEntry>();
        bool hadInfoFrame = false;
        long truncatedBytes = 0;
        pos = first;
        while (pos < length)
        {
            if (r.ReadAt(pos, buf[..4]) == 4 && TryParseHeader(buf[..4], out var h)
                && h.SampleRate == format.SampleRate && h.Mono == format.Mono)
            {
                if (pos + h.Length > length)
                {
                    truncatedBytes = length - pos; // the frame a power cut chopped off
                    break;
                }
                if (!FollowedByFrameOrEnd(r, pos + h.Length, format))
                    goto Damaged; // e.g. a chopped frame padded out with zeros

                int sideStart = 4 + (h.HasCrc ? 2 : 0);
                int dataStart = sideStart + h.SideInfoLength;
                r.ReadAt(pos, buf[..40]);
                if (frames.Count == 0 && !hadInfoFrame && IsInfoFrame(buf, dataStart))
                {
                    hadInfoFrame = true;
                    pos += h.Length;
                    continue;
                }
                int mainDataBegin = (buf[sideStart] << 1) | (buf[sideStart + 1] >> 7);
                frames.Add(new Mp3FrameEntry(pos, h.Length, dataStart, mainDataBegin, h.Kbps));
                pos += h.Length;
                continue;
            }

        Damaged:
            if (length - pos == 128 && r.ReadAt(pos, buf[..3]) == 3
                && buf[0] == 'T' && buf[1] == 'A' && buf[2] == 'G')
                break; // ID3v1 tag at the very end: not audio

            long next = FindFrameStart(r, pos + 1, format);
            if (next < 0)
            {
                truncatedBytes += length - pos; // junk or zeros to the end
                break;
            }
            damaged += next - pos;
            pos = next;
        }

        if (frames.Count == 0)
            throw new Mp3CutException("This file does not contain any MP3 audio that the recorder can read.");

        return new Mp3Info(frames, format.SampleRate, format.Mono ? 1 : 2,
            hadInfoFrame, hadId3, damaged, truncatedBytes, length);
    }

    private static long SkipId3v2(WindowReader r)
    {
        Span<byte> b = stackalloc byte[10];
        if (r.ReadAt(0, b) < 10 || b[0] != 'I' || b[1] != 'D' || b[2] != '3') return 0;
        long size = (b[6] & 0x7F) << 21 | (b[7] & 0x7F) << 14 | (b[8] & 0x7F) << 7 | (b[9] & 0x7F);
        bool footer = (b[5] & 0x10) != 0;
        return Math.Min(r.Length, 10 + size + (footer ? 10 : 0));
    }

    /// <summary>Next position holding a header that is followed by another header (or the end of the file).</summary>
    private static long FindFrameStart(WindowReader r, long from, (int SampleRate, bool Mono)? format)
    {
        Span<byte> b = stackalloc byte[4];
        for (long p = from; p + 4 <= r.Length; p++)
        {
            if (r.ByteAt(p) != 0xFF) continue;
            if (r.ReadAt(p, b) < 4 || !TryParseHeader(b, out var h)) continue;
            if (format is { } f && (h.SampleRate != f.SampleRate || h.Mono != f.Mono)) continue;
            long q = p + h.Length;
            if (q == r.Length) return p;
            if (q + 4 > r.Length) continue;
            if (r.ReadAt(q, b) == 4 && TryParseHeader(b, out var h2)
                && h2.SampleRate == h.SampleRate && h2.Mono == h.Mono)
                return p;
        }
        return -1;
    }

    /// <summary>True if <paramref name="q"/> is the end of the file, an ID3v1 tag at the end, or another frame.</summary>
    private static bool FollowedByFrameOrEnd(WindowReader r, long q, (int SampleRate, bool Mono) format)
    {
        if (q == r.Length) return true;
        Span<byte> b = stackalloc byte[4];
        if (r.ReadAt(q, b) < 4) return false;
        if (r.Length - q == 128 && b[0] == 'T' && b[1] == 'A' && b[2] == 'G') return true;
        return TryParseHeader(b, out var h) && h.SampleRate == format.SampleRate && h.Mono == format.Mono;
    }

    private static bool IsInfoFrame(ReadOnlySpan<byte> frameStart, int dataStart)
    {
        static bool Tag(ReadOnlySpan<byte> s, int at, string t) =>
            at + 4 <= s.Length && s[at] == t[0] && s[at + 1] == t[1] && s[at + 2] == t[2] && s[at + 3] == t[3];
        return Tag(frameStart, dataStart, "Xing") || Tag(frameStart, dataStart, "Info") || Tag(frameStart, 36, "VBRI");
    }

    private readonly record struct Header(int Kbps, int SampleRate, bool Mono, bool HasCrc, int Length)
    {
        public int SideInfoLength => Mono ? 17 : 32;
    }

    /// <summary>Only MPEG-1 Layer III, which is what LAME writes at 44.1 kHz and 128 kbps or more.</summary>
    private static bool TryParseHeader(ReadOnlySpan<byte> h, out Header header)
    {
        header = default;
        if (h[0] != 0xFF || (h[1] & 0xE0) != 0xE0) return false;
        if (((h[1] >> 3) & 3) != 3) return false; // MPEG-1
        if (((h[1] >> 1) & 3) != 1) return false; // Layer III
        int brIndex = (h[2] >> 4) & 0xF, srIndex = (h[2] >> 2) & 3;
        if (brIndex == 0 || brIndex == 15 || srIndex == 3) return false;
        int kbps = KbpsTable[brIndex], rate = RateTable[srIndex];
        int padding = (h[2] >> 1) & 1;
        header = new Header(kbps, rate, ((h[3] >> 6) & 3) == 3, (h[1] & 1) == 0,
            144000 * kbps / rate + padding);
        return true;
    }

    // ---------------------------------------------------------------- trim and split

    /// <summary>
    /// Keeps the part between <paramref name="startSeconds"/> and
    /// <paramref name="endSeconds"/> as a new file. Both ends snap to the
    /// nearest frame (within 13 ms).
    /// </summary>
    /// <param name="analysed">
    /// The source's <see cref="Analyze"/> result, when several parts are cut
    /// from one file in a row (saves reading the whole file each time).
    /// </param>
    public static Mp3CutResult Trim(string source, double startSeconds, double endSeconds, string destination,
        Mp3Info? analysed = null)
    {
        try
        {
            if (!double.IsFinite(startSeconds) || !double.IsFinite(endSeconds))
                return Mp3CutResult.Fail("The start or end time is not a valid time.");
            CheckDestinations(source, destination);
            var info = analysed ?? Analyze(source);
            int start = info.FrameAt(Math.Max(0, startSeconds));
            int end = info.FrameAt(Math.Min(info.DurationSeconds, endSeconds));
            if (end <= start)
                return Mp3CutResult.Fail("The end of the part to keep must come after its start.");
            if (start == 0 && end == info.FrameCount)
                return Mp3CutResult.Fail("Nothing to trim: the part to keep is the whole recording.");
            if ((end - start) * info.FrameSeconds < MinimumPieceSeconds)
                return Mp3CutResult.Fail("The part to keep is shorter than one second. Move the handles further apart.");

            var piece = Write(source, info, new[] { (start, end, destination) });
            return Mp3CutResult.Done(
                $"Saved {Path.GetFileName(destination)} ({Describe(piece[0].DurationSeconds)}). The original recording is unchanged.",
                piece);
        }
        catch (Mp3CutException ex) { return Mp3CutResult.Fail(ex.Message, ex.InnerException?.ToString()); }
        catch (Exception ex) { return Mp3CutResult.Fail(PlainIoMessage(ex, "saving the new file"), ex.ToString()); }
    }

    /// <summary>
    /// Splits the recording in two new files at <paramref name="atSeconds"/>
    /// (snapped to the nearest frame). Either both files are saved or neither.
    /// </summary>
    public static Mp3CutResult Split(string source, double atSeconds, string destinationA, string destinationB)
    {
        try
        {
            if (!double.IsFinite(atSeconds))
                return Mp3CutResult.Fail("The split point is not a valid time.");
            if (string.Equals(Path.GetFullPath(destinationA), Path.GetFullPath(destinationB), StringComparison.OrdinalIgnoreCase))
                return Mp3CutResult.Fail("The two parts need different names.");
            CheckDestinations(source, destinationA);
            CheckDestinations(source, destinationB);
            var info = Analyze(source);
            int at = info.FrameAt(atSeconds);
            int minFrames = (int)Math.Ceiling(MinimumPieceSeconds / info.FrameSeconds);
            if (at < minFrames || info.FrameCount - at < minFrames)
                return Mp3CutResult.Fail("The split point is too close to the start or the end of the recording.");

            var pieces = Write(source, info, new[] { (0, at, destinationA), (at, info.FrameCount, destinationB) });
            return Mp3CutResult.Done(
                $"Saved {Path.GetFileName(destinationA)} ({Describe(pieces[0].DurationSeconds)}) and " +
                $"{Path.GetFileName(destinationB)} ({Describe(pieces[1].DurationSeconds)}). The original recording is unchanged.",
                pieces);
        }
        catch (Mp3CutException ex) { return Mp3CutResult.Fail(ex.Message, ex.InnerException?.ToString()); }
        catch (Exception ex) { return Mp3CutResult.Fail(PlainIoMessage(ex, "saving the new files"), ex.ToString()); }
    }

    private static void CheckDestinations(string source, string destination)
    {
        if (string.IsNullOrWhiteSpace(destination))
            throw new Mp3CutException("The new file needs a name.");
        if (!string.Equals(Path.GetExtension(destination), ".mp3", StringComparison.OrdinalIgnoreCase))
            throw new Mp3CutException("The new file's name must end in .mp3.");
        string src = Path.GetFullPath(source), dst = Path.GetFullPath(destination);
        if (string.Equals(src, dst, StringComparison.OrdinalIgnoreCase))
            throw new Mp3CutException("The new file must have a different name from the original. The original is always kept.");
        if (File.Exists(dst) || Directory.Exists(dst))
            throw new Mp3CutException($"There is already a file called {Path.GetFileName(dst)}. Choose another name.");
        string? dir = Path.GetDirectoryName(dst);
        if (dir == null || !Directory.Exists(dir))
            throw new Mp3CutException("The folder for the new file does not exist.");
    }

    /// <summary>
    /// Writes each piece to a temporary file, and only when all are complete
    /// and flushed to disk moves them to their real names (never replacing a
    /// file). On any failure, every file this call created is removed again.
    /// </summary>
    private static List<Mp3Piece> Write(string source, Mp3Info info, (int Start, int End, string Path)[] pieces)
    {
        long needed = 0;
        foreach (var p in pieces)
            needed += info.Frames[p.End - 1].End - info.Frames[p.Start].Offset + 1044;
        string root = Path.GetPathRoot(Path.GetFullPath(pieces[0].Path))!;
        long free = new DriveInfo(root).AvailableFreeSpace;
        if (free < needed + DiskReserveBytes)
            throw new Mp3CutException("There is not enough free disk space to save this safely. Delete some old recordings first.");

        var temps = new List<string>();
        var moved = new List<string>();
        var results = new List<Mp3Piece>();
        try
        {
            using var src = new WindowReader(OpenForReading(source));
            if (src.Length < info.FileLength)
                throw new Mp3CutException("The recording changed while it was being read. Please try again.");

            foreach (var p in pieces)
            {
                string full = Path.GetFullPath(p.Path);
                string temp = Path.Combine(Path.GetDirectoryName(full)!,
                    $".{Path.GetFileNameWithoutExtension(full)}.{Convert.ToHexString(RandomNumberGenerator.GetBytes(4))}.tmp");
                temps.Add(temp);
                int written;
                using (var dst = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
                {
                    written = WritePiece(src, info, p.Start, p.End, dst);
                    dst.Flush(flushToDisk: true);
                }
                results.Add(new Mp3Piece(full, written, written * info.FrameSeconds,
                    (p.End - p.Start) * info.FrameSeconds, p.Start * info.FrameSeconds, written != p.End - p.Start));
            }

            for (int i = 0; i < pieces.Length; i++)
            {
                try
                {
                    File.Move(temps[i], results[i].Path, overwrite: false);
                }
                catch (IOException) when (File.Exists(results[i].Path))
                {
                    throw new Mp3CutException($"There is already a file called {Path.GetFileName(results[i].Path)}. Choose another name.");
                }
                moved.Add(results[i].Path);
            }
            return results;
        }
        catch
        {
            foreach (var t in temps) TryDelete(t);
            foreach (var m in moved) TryDelete(m); // only files this call created
            throw;
        }
    }

    /// <summary>Copies frames [start, end) and returns the number of frames written.</summary>
    private static int WritePiece(WindowReader src, Mp3Info info, int start, int end, Stream dst)
    {
        int count = end - start;
        var first = info.Frames[start];
        if (first.MainDataBegin > 0)
        {
            dst.Write(BuildCarrierFrame(src, info, start));
            count++;
        }

        var buffer = new byte[1 << 16];
        int i = start;
        while (i < end)
        {
            // Copy runs of back-to-back frames in one go (skipping any damaged gaps).
            long runStart = info.Frames[i].Offset, runEnd = info.Frames[i].End;
            int j = i + 1;
            while (j < end && info.Frames[j].Offset == runEnd) runEnd = info.Frames[j++].End;
            for (long p = runStart; p < runEnd;)
            {
                int n = (int)Math.Min(buffer.Length, runEnd - p);
                if (src.ReadAt(p, buffer.AsSpan(0, n)) != n)
                    throw new Mp3CutException("The recording changed while it was being read. Please try again.");
                dst.Write(buffer, 0, n);
                p += n;
            }
            i = j;
        }
        return count;
    }

    /// <summary>
    /// A frame that decodes as silence (all side-information fields zero, so
    /// no audio bits are read) whose body holds the bytes just before the cut,
    /// so the cut frame's borrowed bytes are where it expects them.
    /// </summary>
    private static byte[] BuildCarrierFrame(WindowReader src, Mp3Info info, int start)
    {
        var cut = info.Frames[start];
        Span<byte> h = stackalloc byte[4];
        src.ReadAt(cut.Offset, h);
        h[1] |= 0x01;          // no CRC
        h[2] &= 0xFD;          // no padding
        TryParseHeader(h, out var hdr);
        int sideLen = hdr.SideInfoLength;
        int length = hdr.Length;
        if (length - 4 - sideLen < cut.MainDataBegin)
        {
            h[2] = (byte)((h[2] & 0x0F) | (14 << 4)); // 320 kbps frame: room for any reservoir
            TryParseHeader(h, out hdr);
            length = hdr.Length;
        }

        var frame = new byte[length];
        h.CopyTo(frame);
        // Side information stays all zero: main_data_begin 0, part2_3_length 0,
        // big_values 0 for every granule and channel, so the frame is silent.

        // Fill the body, from its end backwards, with the bytes before the cut.
        int fill = length - 4 - sideLen;
        int write = length;
        for (int k = start - 1; k >= 0 && fill > 0; k--)
        {
            var f = info.Frames[k];
            int take = Math.Min(fill, f.DataLength);
            write -= take;
            src.ReadAt(f.End - take, frame.AsSpan(write, take));
            fill -= take;
        }
        return frame;
    }

    // ---------------------------------------------------------------- names

    /// <summary>"Recording_2026-12-06_1000.mp3" → "Recording_2026-12-06_1000_trim.mp3" (then "_trim_2" and so on if taken).</summary>
    public static string SuggestTrimName(string source)
    {
        string dir = Path.GetDirectoryName(Path.GetFullPath(source))!;
        string stem = Path.GetFileNameWithoutExtension(source);
        for (int n = 1; ; n++)
        {
            string name = Path.Combine(dir, stem + "_trim" + (n == 1 ? "" : "_" + n) + ".mp3");
            if (!File.Exists(name)) return name;
        }
    }

    /// <summary>"..._part1.mp3" and "..._part2.mp3", both free (then "_part1_2" / "_part2_2" and so on).</summary>
    public static (string PartOne, string PartTwo) SuggestSplitNames(string source)
    {
        string dir = Path.GetDirectoryName(Path.GetFullPath(source))!;
        string stem = Path.GetFileNameWithoutExtension(source);
        for (int n = 1; ; n++)
        {
            string tail = n == 1 ? "" : "_" + n;
            string a = Path.Combine(dir, stem + "_part1" + tail + ".mp3");
            string b = Path.Combine(dir, stem + "_part2" + tail + ".mp3");
            if (!File.Exists(a) && !File.Exists(b)) return (a, b);
        }
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>Read-only, and lets the recorder keep writing or others rename it meanwhile.</summary>
    private static FileStream OpenForReading(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }

    public static string Describe(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Round(seconds));
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours} h {t.Minutes} min";
        if (t.TotalMinutes >= 1) return $"{t.Minutes} min {t.Seconds} s";
        return $"{t.Seconds} s";
    }

    private static string PlainIoMessage(Exception ex, string doing) => ex switch
    {
        FileNotFoundException or DirectoryNotFoundException =>
            "That recording could not be found. It may have been renamed or deleted.",
        UnauthorizedAccessException =>
            $"Windows did not allow {doing}. The file or folder may be read-only.",
        IOException io when (io.HResult & 0xFFFF) is 0x70 or 0x27 =>
            "The disk is full. Delete some old recordings first.",
        IOException io when (io.HResult & 0xFFFF) is 0x20 or 0x21 =>
            "Another program is using the file. Please try again in a moment.",
        _ => $"Something went wrong while {doing}. Nothing was changed. ({ex.Message})",
    };

    /// <summary>Random-access reads through a 1 MB window, so big files are not loaded whole.</summary>
    private sealed class WindowReader : IDisposable
    {
        private const int WindowSize = 1 << 20;
        private readonly FileStream _stream;
        private readonly byte[] _window = new byte[WindowSize];
        private long _windowStart = -1;
        private int _windowLength;

        public WindowReader(FileStream stream)
        {
            _stream = stream;
            Length = stream.Length;
        }

        public long Length { get; }

        public int ByteAt(long pos)
        {
            if (pos < _windowStart || pos >= _windowStart + _windowLength) Fill(pos);
            return pos - _windowStart < _windowLength ? _window[pos - _windowStart] : -1;
        }

        public int ReadAt(long pos, Span<byte> dst)
        {
            int done = 0;
            while (done < dst.Length && pos + done < Length)
            {
                long p = pos + done;
                if (p < _windowStart || p >= _windowStart + _windowLength) Fill(p);
                if (_windowLength == 0) break;
                int offset = (int)(p - _windowStart);
                int n = Math.Min(dst.Length - done, _windowLength - offset);
                if (n <= 0) break;
                _window.AsSpan(offset, n).CopyTo(dst[done..]);
                done += n;
            }
            return done;
        }

        private void Fill(long pos)
        {
            _stream.Position = pos;
            _windowStart = pos;
            _windowLength = 0;
            int max = (int)Math.Min(WindowSize, Length - pos);
            while (_windowLength < max)
            {
                int n = _stream.Read(_window, _windowLength, max - _windowLength);
                if (n == 0) break;
                _windowLength += n;
            }
        }

        public void Dispose() => _stream.Dispose();
    }
}

/// <summary>One MP3 frame in a file.</summary>
public readonly record struct Mp3FrameEntry(long Offset, int Length, int DataStart, int MainDataBegin, int Kbps)
{
    public long End => Offset + Length;
    /// <summary>Bytes of audio data in this frame (after header and side information).</summary>
    public int DataLength => Length - DataStart;
}

/// <summary>What <see cref="Mp3Cutter.Analyze"/> found in a file.</summary>
public sealed record Mp3Info(
    IReadOnlyList<Mp3FrameEntry> Frames,
    int SampleRate,
    int Channels,
    bool HadInfoFrame,
    bool HadId3Tag,
    long DamagedBytes,
    long TruncatedBytes,
    long FileLength)
{
    public int FrameCount => Frames.Count;
    public double FrameSeconds => (double)Mp3Cutter.SamplesPerFrame / SampleRate;
    public double DurationSeconds => FrameCount * FrameSeconds;
    public int BitrateKbps => Frames[0].Kbps;

    /// <summary>The frame boundary nearest to a time, from 0 to FrameCount.</summary>
    public int FrameAt(double seconds) =>
        (int)Math.Clamp(Math.Round(seconds / FrameSeconds, MidpointRounding.AwayFromZero), 0, FrameCount);
}

/// <summary>One file a trim or split saved.</summary>
/// <param name="Frames">Frames in the file, including a silent lead-in frame if there is one.</param>
/// <param name="DurationSeconds">Length of the file as players will show it.</param>
/// <param name="AudioSeconds">Length of the original audio it holds (without the lead-in).</param>
/// <param name="SourceStartSeconds">Where in the original that audio starts.</param>
/// <param name="HasSilentLeadIn">True if a 26 ms silent frame was put in front (see the class notes).</param>
public sealed record Mp3Piece(string Path, int Frames, double DurationSeconds, double AudioSeconds,
    double SourceStartSeconds, bool HasSilentLeadIn);

/// <summary>Outcome of a trim or split. Message is for the volunteers; Detail is for the log.</summary>
public sealed record Mp3CutResult(bool Ok, string Message, IReadOnlyList<Mp3Piece> Files, string? Detail)
{
    public static Mp3CutResult Done(string message, IReadOnlyList<Mp3Piece> files) => new(true, message, files, null);
    public static Mp3CutResult Fail(string message, string? detail = null) => new(false, message, Array.Empty<Mp3Piece>(), detail);
}

/// <summary>An error whose Message can be shown to the volunteers as it is.</summary>
public sealed class Mp3CutException : Exception
{
    public Mp3CutException(string message, Exception? inner = null) : base(message, inner) { }
}
