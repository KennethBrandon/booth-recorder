using System.Collections.Concurrent;
using NAudio.Wave;

namespace SoundRecorder;

/// <summary>
/// What the page draws: one loudness value (0-255 on a dB scale) per bucket.
/// Peaks[0] covers the time From; the overview starts at 0.
/// </summary>
public sealed record WaveformData(double BucketSeconds, double From, double DurationSec, bool Complete, string Peaks);

/// <summary>
/// Waveform overviews ("peaks") for recordings, worked out once and kept in
/// the data folder (waveforms\&lt;recording name&gt;.peaks), so a long file is
/// only decoded the first time somebody opens it.
///
/// <para><b>How the peaks are found.</b> The MP3 is decoded with Windows' own
/// decoder (Media Foundation, through NAudio, which the recorder already
/// uses: no new package). The recorder does not save peaks while recording:
/// that would add work to the writer thread, and old recordings would need
/// decoding anyway. Decoding an hour of audio takes a few seconds.</para>
///
/// <para><b>Never in the way of a recording.</b> All decoding happens on one
/// thread of its own at the lowest priority, one file at a time, reading
/// through a buffer of fixed size (memory does not grow with the length of
/// the file). The file is opened read-only and shared, so the recorder can
/// keep writing to it.</para>
///
/// <para><b>A file still being recorded</b> gets a partial overview. The
/// frame headers are walked here (not by the decoder), so the work done is
/// remembered exactly: the next request decodes only the new part, starting
/// two frames early so the decoder has the bytes the first new frame
/// borrows (the MP3 "bit reservoir"; see <see cref="Mp3Cutter"/>).</para>
/// </summary>
public sealed class Waveforms : IDisposable
{
    /// <summary>A file being recorded is worked through in steps of this many frames.</summary>
    public const int FramesPerBucket = 4;
    /// <summary>Two values per MP3 frame: one per 576 samples, 13 ms at 44.1 kHz, fine enough to see single words.</summary>
    public const int ValuesPerFrame = 2;
    /// <summary>The overview the page loads first has one value per 8 (0.1 s); a zoomed-in view asks for the fine ones.</summary>
    public const int OverviewFactor = 8;
    /// <summary>Most fine values sent at once (about 13 minutes).</summary>
    public const int MaxDetailValues = 60000;
    private const int SamplesPerFrame = 1152;
    private const double FloorDb = -60;
    private const int WarmFrames = 2;
    /// <summary>A partial overview of the file being recorded is reused for this long.</summary>
    public TimeSpan GrowingRefresh { get; init; } = TimeSpan.FromSeconds(10);
    private static readonly int[] KbpsTable = { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0 };
    private static readonly int[] RateTable = { 44100, 48000, 32000 };

    private readonly RecorderOptions _opt;
    private readonly ActivityLog _log;
    private readonly string _folder;
    private readonly BlockingCollection<Job> _jobs = new();
    private readonly Dictionary<string, Job> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _cacheGate = new();
    private readonly Thread _thread;
    private readonly HashSet<string> _problemsLogged = new(StringComparer.OrdinalIgnoreCase);

    public Waveforms(RecorderOptions opt, ActivityLog log)
    {
        _opt = opt;
        _log = log;
        _folder = Path.Combine(opt.DataDir, "waveforms");
        _thread = new Thread(WorkerLoop) { IsBackground = true, Name = "Waveforms", Priority = ThreadPriority.Lowest };
        _thread.Start();
    }

    private sealed class Job(string name, string path, bool growing)
    {
        public string Name { get; } = name;
        public string Path { get; } = path;
        public bool Growing { get; } = growing;
        public TaskCompletionSource<PeakState> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // ------------------------------------------------------------------ public

    /// <summary>
    /// The overview of one recording. <paramref name="growing"/> is true for
    /// the file being recorded: then whatever is on disk so far is used.
    /// </summary>
    public async Task<WaveformData> GetAsync(string name, string path, bool growing, double? from = null, double? to = null) =>
        Slice(await GetStateAsync(name, path, growing), from, to);

    private Task<PeakState> GetStateAsync(string name, string path, bool growing)
    {
        // Ready-made answers need no trip to the worker.
        var cached = LoadCache(name, path);
        if (cached != null)
        {
            long length = SafeLength(path);
            if (cached.Complete && !growing && length == cached.SourceLength)
                return Task.FromResult(cached);
            if (growing && !cached.Complete && DateTime.UtcNow - cached.SavedUtc < GrowingRefresh && length >= cached.SourceLength)
                return Task.FromResult(cached);
        }

        lock (_pending)
        {
            if (_pending.TryGetValue(name, out var running)) return running.Done.Task;
            var job = new Job(name, path, growing);
            _pending[name] = job;
            _jobs.Add(job);
            return job.Done.Task;
        }
    }

    /// <summary>A recording was renamed: its overview goes with it.</summary>
    public void Renamed(string oldName, string newName)
    {
        lock (_cacheGate)
        {
            try
            {
                string from = CachePath(oldName), to = CachePath(newName);
                if (File.Exists(to)) File.Delete(to);
                if (File.Exists(from)) File.Move(from, to);
            }
            catch { /* it will simply be made again */ }
        }
    }

    /// <summary>A recording was deleted: so is its overview.</summary>
    public void Deleted(string name)
    {
        lock (_cacheGate)
        {
            try { File.Delete(CachePath(name)); } catch { }
        }
    }

    public void Dispose() => _jobs.CompleteAdding();

    // ------------------------------------------------------------------ worker

    private void WorkerLoop()
    {
        SweepOrphans();
        foreach (var job in _jobs.GetConsumingEnumerable())
        {
            try
            {
                job.Done.TrySetResult(Build(job));
            }
            catch (Exception ex)
            {
                lock (_problemsLogged)
                    if (_problemsLogged.Add(job.Name))
                        _log.Write($"PROBLEM: could not draw the waveform of {job.Name}: {ex.Message}");
                job.Done.TrySetException(ex);
            }
            finally
            {
                lock (_pending) _pending.Remove(job.Name);
            }
        }
    }

    /// <summary>Overviews whose recording has gone (deleted outside the page, for example).</summary>
    private void SweepOrphans()
    {
        try
        {
            if (!Directory.Exists(_folder)) return;
            foreach (var cache in Directory.EnumerateFiles(_folder, "*.peaks"))
            {
                string name = Path.GetFileNameWithoutExtension(cache);
                if (!File.Exists(Path.Combine(_opt.RecordingsDir, name)))
                    try { File.Delete(cache); } catch { }
            }
        }
        catch { }
    }

    private PeakState Build(Job job)
    {
        var state = LoadCache(job.Name, job.Path) ?? new PeakState();
        using var file = OpenShared(job.Path);
        long length = file.Length;

        // A finished file that changed, or a file that got shorter: start again.
        if ((state.Complete && length != state.SourceLength) || length < state.SourceLength)
            state = new PeakState();
        if (state.Complete) return state;
        if (job.Path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
            return BuildWav(job, state, file, length);

        var reader = new WindowReader(file);
        long start = state.NextOffset;
        if (start < 0)
        {
            start = FindFrameStart(reader, SkipId3(reader), null);
            if (start < 0)
            {
                // Nothing to draw yet (a recording that has only just begun) or not MP3 audio.
                if (!job.Growing) state.Complete = true;
                state.SourceLength = length;
                return SaveAndReturn(job, state);
            }
            ReadHeader(reader, start, out var first);
            state.SampleRate = first.SampleRate;
            // LAME puts an "Info" frame first (length and encoder delay): not audio,
            // and Windows' decoder does not play it, so it is not counted either.
            if (IsInfoFrame(reader, start, first)) start += first.Length;
            state.WarmOffset = start;
            state.WarmFrames = 0;
        }

        // Walk the frames that are completely on disk. Remember the last few
        // frame starts: the next run starts two frames before where this one stops.
        var recent = new long[8];
        int index = state.DoneFrames;
        long pos = start;
        while (true)
        {
            if (!ReadHeader(reader, pos, out var h) || h.SampleRate != state.SampleRate)
            {
                long next = pos + 4 <= length ? FindFrameStart(reader, pos + 1, state.SampleRate) : -1;
                if (next < 0) break;  // the end, or a frame still being written
                pos = next;           // skip a damaged stretch
                continue;
            }
            if (pos + h.Length > length) break;
            recent[index % recent.Length] = pos;
            index++;
            pos += h.Length;
        }
        int total = index;
        long walkEnd = pos;

        int newDone = job.Growing ? total / FramesPerBucket * FramesPerBucket : total;
        if (newDone > state.DoneFrames)
        {
            long OffsetOf(int frame) => frame == total ? walkEnd : recent[frame % recent.Length];
            long decodeEnd = OffsetOf(newDone);
            Decode(job.Path, state, state.WarmOffset, decodeEnd, state.WarmFrames, newDone - state.DoneFrames, last: !job.Growing);

            state.DoneFrames = newDone;
            state.NextOffset = decodeEnd;
            int warm = Math.Min(WarmFrames, newDone);
            state.WarmFrames = warm;
            state.WarmOffset = warm == 0 ? decodeEnd : OffsetOf(newDone - warm);
        }
        state.SourceLength = Math.Max(state.SourceLength, job.Growing ? state.NextOffset : length);
        if (!job.Growing) { state.Complete = true; state.SourceLength = length; }
        return SaveAndReturn(job, state);
    }

    /// <summary>
    /// A 16-bit PCM WAV needs no decoder: the samples are read straight from
    /// the file. The peaks use the same steps as for MP3 (two values per 1152
    /// samples), so the page cannot tell the difference. The audio is taken to
    /// run to the end of the file, not to the header's size, so a WAV still
    /// being recorded, or one cut short by a power cut, is drawn in full.
    /// </summary>
    private PeakState BuildWav(Job job, PeakState state, FileStream file, long length)
    {
        if (state.NextOffset < 0)
        {
            var head = new byte[(int)Math.Min(length, 4096)];
            file.Position = 0;
            int got = file.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            if (!WavLayout(head, got, out int rate, out int channels, out long dataStart, out long dataSize))
            {
                if (!job.Growing) state.Complete = true;
                state.SourceLength = length;
                return SaveAndReturn(job, state);
            }
            state.SampleRate = rate;
            state.WarmFrames = channels;          // WAV: channel count
            state.WarmOffset = dataSize > 0 && dataStart + dataSize <= length && !job.Growing
                ? dataStart + dataSize : -1;      // WAV: end of the audio if the header says, else -1
            state.NextOffset = dataStart;
        }

        int ch = Math.Max(1, state.WarmFrames);
        int blockAlign = ch * 2;
        long end = state.WarmOffset > 0 ? Math.Min(state.WarmOffset, length) : length;
        long frameBytes = (long)SamplesPerFrame * blockAlign;
        long frames = Math.Max(0, end - state.NextOffset) / frameBytes;
        if (job.Growing) frames = frames / FramesPerBucket * FramesPerBucket;
        long tailBytes = job.Growing ? 0 : (Math.Max(0, end - state.NextOffset) - frames * frameBytes) / blockAlign * blockAlign;

        int bucketSamples = SamplesPerFrame / ValuesPerFrame;
        int bucketBytes = bucketSamples * blockAlign;
        var buffer = new byte[bucketBytes * 512];
        long remaining = frames * frameBytes + tailBytes;
        file.Position = state.NextOffset;
        while (remaining > 0)
        {
            int want = (int)Math.Min(buffer.Length, remaining);
            int got = file.ReadAtLeast(buffer, want, throwOnEndOfStream: false);
            if (got <= 0) break;
            got -= got % blockAlign;
            for (int b = 0; b < got; b += bucketBytes)
            {
                int stop = Math.Min(got, b + bucketBytes);
                int peak = 0;
                for (int o = b; o < stop; o += 2)
                {
                    int v = Math.Abs((int)(short)(buffer[o] | buffer[o + 1] << 8));
                    if (v > peak) peak = v;
                }
                state.Add(ToByte(peak));
            }
            remaining -= got;
            state.NextOffset += got;
        }
        state.DoneFrames += (int)frames + (tailBytes > 0 ? 1 : 0);
        state.SourceLength = job.Growing ? state.NextOffset : length;
        if (!job.Growing) state.Complete = true;
        return SaveAndReturn(job, state);
    }

    /// <summary>Finds the format and the audio of a 16-bit PCM WAV file.</summary>
    private static bool WavLayout(byte[] b, int n, out int rate, out int channels, out long dataStart, out long dataSize)
    {
        rate = channels = 0;
        dataStart = dataSize = 0;
        if (n < 12 || b[0] != 'R' || b[1] != 'I' || b[2] != 'F' || b[3] != 'F' || b[8] != 'W' || b[9] != 'A' || b[10] != 'V' || b[11] != 'E')
            return false;
        int bits = 0;
        for (int pos = 12; pos + 8 <= n;)
        {
            uint size = BitConverter.ToUInt32(b, pos + 4);
            if (b[pos] == 'f' && b[pos + 1] == 'm' && b[pos + 2] == 't' && pos + 24 <= n)
            {
                channels = BitConverter.ToUInt16(b, pos + 10);
                rate = BitConverter.ToInt32(b, pos + 12);
                bits = BitConverter.ToUInt16(b, pos + 22);
            }
            else if (b[pos] == 'd' && b[pos + 1] == 'a' && b[pos + 2] == 't' && b[pos + 3] == 'a')
            {
                dataStart = pos + 8;
                dataSize = size;
                return bits == 16 && channels is 1 or 2 && rate > 0;
            }
            if (size > int.MaxValue) return false;
            pos += 8 + (int)size + (int)(size & 1);
        }
        return false;
    }

    /// <summary>
    /// Decodes bytes [from, to), drops the first <paramref name="skipFrames"/>
    /// frames (decoder warm-up), and adds peaks for the next <paramref name="frames"/> frames.
    /// </summary>
    private void Decode(string path, PeakState state, long from, long to, int skipFrames, int frames, bool last)
    {
        using var file = OpenShared(path);
        using var view = new FileView(file, from, to);
        using var mf = new StreamMediaFoundationReader(view,
            new MediaFoundationReader.MediaFoundationReaderSettings { RequestFloatOutput = false }, "audio/mpeg");
        var fmt = mf.WaveFormat;
        if (fmt.Encoding != WaveFormatEncoding.Pcm || fmt.BitsPerSample != 16)
            throw new InvalidOperationException("Windows' MP3 decoder gave an unexpected format.");
        int channels = fmt.Channels;
        int bucketSamples = SamplesPerFrame / ValuesPerFrame;

        long skip = (long)skipFrames * SamplesPerFrame;
        long want = (long)frames * SamplesPerFrame;
        int expected = frames * ValuesPerFrame;
        int made = 0;
        int peak = 0, count = 0;
        var buffer = new byte[bucketSamples * channels * 2 * 4];

        while (want > 0)
        {
            int got = mf.Read(buffer, 0, buffer.Length);
            if (got <= 0) break;
            int samples = got / (2 * channels);
            for (int i = 0; i < samples && want > 0; i++)
            {
                if (skip > 0) { skip--; continue; }
                for (int c = 0; c < channels; c++)
                {
                    int o = (i * channels + c) * 2;
                    int v = Math.Abs((int)(short)(buffer[o] | buffer[o + 1] << 8));
                    if (v > peak) peak = v;
                }
                want--;
                if (++count == bucketSamples)
                {
                    state.Add(ToByte(peak));
                    made++;
                    peak = 0;
                    count = 0;
                }
            }
        }
        if (count > 0 && last) { state.Add(ToByte(peak)); made++; }
        // If the decoder gave a little less than the frames promise, keep the
        // time line right by repeating the last value.
        byte fill = state.Count > 0 ? state.Peaks[state.Count - 1] : (byte)0;
        for (; made < expected; made++) state.Add(fill);
    }

    private static byte ToByte(int peak)
    {
        if (peak <= 0) return 0;
        double db = 20 * Math.Log10(peak / 32768.0);
        return (byte)Math.Clamp(Math.Round((db - FloorDb) / -FloorDb * 255), 0, 255);
    }

    private PeakState SaveAndReturn(Job job, PeakState state)
    {
        lock (_cacheGate)
        {
            // Renamed or deleted meanwhile: do not leave an overview under the old name.
            if (File.Exists(job.Path))
            {
                try
                {
                    Directory.CreateDirectory(_folder);
                    state.CreatedTicks = File.GetCreationTimeUtc(job.Path).Ticks;
                    string target = CachePath(job.Name), temp = target + ".tmp";
                    File.WriteAllBytes(temp, state.Serialise());
                    File.Move(temp, target, overwrite: true);
                    state.SavedUtc = DateTime.UtcNow;
                }
                catch { /* it is only a cache */ }
            }
        }
        return state;
    }

    /// <summary>The overview (no range), or the fine values for a stretch of time.</summary>
    private static WaveformData Slice(PeakState s, double? from, double? to)
    {
        int rate = s.SampleRate > 0 ? s.SampleRate : 44100;
        double fine = SamplesPerFrame / (double)ValuesPerFrame / rate;
        double duration = Math.Round(s.DoneFrames * (double)SamplesPerFrame / rate, 3);
        if (from == null || to == null || !double.IsFinite(from.Value) || !double.IsFinite(to.Value))
        {
            int n = (s.Count + OverviewFactor - 1) / OverviewFactor;
            var overview = new byte[n];
            for (int i = 0; i < s.Count; i++)
                if (s.Peaks[i] > overview[i / OverviewFactor]) overview[i / OverviewFactor] = s.Peaks[i];
            return new WaveformData(fine * OverviewFactor, 0, duration, s.Complete, Convert.ToBase64String(overview));
        }
        int i0 = Math.Clamp((int)Math.Floor(from.Value / fine), 0, s.Count);
        int i1 = Math.Clamp((int)Math.Ceiling(to.Value / fine), i0, s.Count);
        i1 = Math.Min(i1, i0 + MaxDetailValues);
        return new WaveformData(fine, Math.Round(i0 * fine, 6), duration, s.Complete, Convert.ToBase64String(s.Peaks, i0, i1 - i0));
    }

    // ------------------------------------------------------------------- cache

    private string CachePath(string name) => Path.Combine(_folder, name + ".peaks");

    private PeakState? LoadCache(string name, string path)
    {
        try
        {
            string cache = CachePath(name);
            if (!File.Exists(cache)) return null;
            var state = PeakState.Deserialise(File.ReadAllBytes(cache));
            if (state == null) return null;
            if (state.CreatedTicks != File.GetCreationTimeUtc(path).Ticks) return null;
            state.SavedUtc = File.GetLastWriteTimeUtc(cache);
            return state;
        }
        catch
        {
            return null;
        }
    }

    private static long SafeLength(string path)
    {
        try { return new FileInfo(path).Length; } catch { return -1; }
    }

    private sealed class PeakState
    {
        private const int Magic = 0x4B505253; // "SRPK"
        private const int Version = 2; // 2: two values per frame

        public long SourceLength;
        public long CreatedTicks;
        public int SampleRate;
        public int DoneFrames;
        public long NextOffset = -1;
        public long WarmOffset;
        public int WarmFrames;
        public bool Complete;
        public byte[] Peaks = new byte[1024];
        public int Count;
        public DateTime SavedUtc;

        public void Add(byte v)
        {
            if (Count == Peaks.Length) Array.Resize(ref Peaks, Peaks.Length * 2);
            Peaks[Count++] = v;
        }

        public byte[] Serialise()
        {
            using var ms = new MemoryStream(64 + Count);
            using var w = new BinaryWriter(ms);
            w.Write(Magic); w.Write(Version);
            w.Write(SourceLength); w.Write(CreatedTicks); w.Write(SampleRate); w.Write(DoneFrames);
            w.Write(NextOffset); w.Write(WarmOffset); w.Write(WarmFrames); w.Write(Complete);
            w.Write(Count); w.Write(Peaks, 0, Count);
            w.Flush();
            return ms.ToArray();
        }

        public static PeakState? Deserialise(byte[] data)
        {
            using var r = new BinaryReader(new MemoryStream(data));
            if (r.ReadInt32() != Magic || r.ReadInt32() != Version) return null;
            var s = new PeakState
            {
                SourceLength = r.ReadInt64(), CreatedTicks = r.ReadInt64(), SampleRate = r.ReadInt32(), DoneFrames = r.ReadInt32(),
                NextOffset = r.ReadInt64(), WarmOffset = r.ReadInt64(), WarmFrames = r.ReadInt32(), Complete = r.ReadBoolean(),
            };
            int count = r.ReadInt32();
            if (count < 0 || count > data.Length) return null;
            s.Peaks = r.ReadBytes(count);
            if (s.Peaks.Length != count) return null;
            s.Count = count;
            if (s.Peaks.Length == 0) s.Peaks = new byte[1024];
            return s;
        }
    }

    // -------------------------------------------------------------- MP3 frames

    private readonly record struct Header(int SampleRate, int Length);

    private static bool ReadHeader(WindowReader r, long pos, out Header header)
    {
        Span<byte> h = stackalloc byte[4];
        header = default;
        if (r.ReadAt(pos, h) < 4) return false;
        if (h[0] != 0xFF || (h[1] & 0xE0) != 0xE0) return false;
        if (((h[1] >> 3) & 3) != 3 || ((h[1] >> 1) & 3) != 1) return false; // MPEG-1 Layer III
        int brIndex = (h[2] >> 4) & 0xF, srIndex = (h[2] >> 2) & 3;
        if (brIndex == 0 || brIndex == 15 || srIndex == 3) return false;
        int rate = RateTable[srIndex];
        header = new Header(rate, 144000 * KbpsTable[brIndex] / rate + ((h[2] >> 1) & 1));
        return true;
    }

    private static bool IsInfoFrame(WindowReader r, long pos, Header h)
    {
        var b = new byte[48];
        if (r.ReadAt(pos, b) < b.Length) return false;
        int data = 4 + ((b[1] & 1) == 0 ? 2 : 0) + (((b[3] >> 6) & 3) == 3 ? 17 : 32);
        bool Tag(int at, string t) => b[at] == t[0] && b[at + 1] == t[1] && b[at + 2] == t[2] && b[at + 3] == t[3];
        return Tag(data, "Xing") || Tag(data, "Info");
    }

    private static long SkipId3(WindowReader r)
    {
        Span<byte> b = stackalloc byte[10];
        if (r.ReadAt(0, b) < 10 || b[0] != 'I' || b[1] != 'D' || b[2] != '3') return 0;
        long size = (b[6] & 0x7F) << 21 | (b[7] & 0x7F) << 14 | (b[8] & 0x7F) << 7 | (b[9] & 0x7F);
        return Math.Min(r.Length, 10 + size + ((b[5] & 0x10) != 0 ? 10 : 0));
    }

    /// <summary>Next position with a frame header followed by another (or by the end of the file).</summary>
    private static long FindFrameStart(WindowReader r, long from, int? sampleRate)
    {
        for (long p = from; p + 4 <= r.Length; p++)
        {
            if (r.ByteAt(p) != 0xFF) continue;
            if (!ReadHeader(r, p, out var h)) continue;
            if (sampleRate is { } sr && h.SampleRate != sr) continue;
            long q = p + h.Length;
            if (q == r.Length) return p;
            if (ReadHeader(r, q, out var h2) && h2.SampleRate == h.SampleRate) return p;
        }
        return -1;
    }

    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);

    /// <summary>Random-access reads through a 1 MB window, so big files are not loaded whole.</summary>
    private sealed class WindowReader(FileStream stream)
    {
        private readonly byte[] _window = new byte[1 << 20];
        private long _start = -1;
        private int _length;

        public long Length { get; } = stream.Length;

        public int ByteAt(long pos)
        {
            if (pos < _start || pos >= _start + _length) Fill(pos);
            return pos - _start < _length ? _window[pos - _start] : -1;
        }

        public int ReadAt(long pos, Span<byte> dst)
        {
            int done = 0;
            while (done < dst.Length && pos + done < Length)
            {
                long p = pos + done;
                if (p < _start || p >= _start + _length) Fill(p);
                if (_length == 0) break;
                int offset = (int)(p - _start);
                int n = Math.Min(dst.Length - done, _length - offset);
                if (n <= 0) break;
                _window.AsSpan(offset, n).CopyTo(dst[done..]);
                done += n;
            }
            return done;
        }

        private void Fill(long pos)
        {
            stream.Position = pos;
            _start = pos;
            _length = 0;
            int max = (int)Math.Min(_window.Length, Length - pos);
            while (_length < max)
            {
                int n = stream.Read(_window, _length, max - _length);
                if (n == 0) break;
                _length += n;
            }
        }
    }

    /// <summary>A read-only view of part of a file, for the decoder.</summary>
    private sealed class FileView(FileStream file, long from, long to) : Stream
    {
        private long _pos;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => to - from;
        public override long Position { get => _pos; set => _pos = Math.Clamp(value, 0, Length); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = (int)Math.Min(count, Length - _pos);
            if (n <= 0) return 0;
            file.Position = from + _pos;
            int got = file.Read(buffer, offset, n);
            _pos += got;
            return got;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            Position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _pos + offset,
                _ => Length + offset,
            };
            return _pos;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
