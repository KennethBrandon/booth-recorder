using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using NAudio.Lame;
using NAudio.Wave;

namespace SoundRecorder;

/// <summary>
/// One recording into one file. Audio arrives from the capture thread through
/// a queue and is encoded and written on its own thread, so a slow disk can
/// never stall capture. The file is flushed to disk every couple of seconds,
/// so a crash or power cut loses only the last few seconds.
///
/// The low-cut filter and auto level are fixed when the recording starts
/// (settings apply from the next recording). They run on the capture thread,
/// in <see cref="ProcessInPlace"/>, before the meter, so the meter shows what
/// goes into the file.
/// </summary>
public sealed class RecordingSession
{
    private const double FlushSeconds = 2.0;
    private const int MaxQueuedBlocks = 4000; // several minutes of audio

    /// <summary>
    /// A WAV file keeps its sizes in 32-bit fields, and some players read them
    /// as signed numbers, so a WAV is kept under 2 GB: 6 h 45 min mono, 3 h
    /// 20 min stereo. Past <see cref="WavFullBytes"/> the recorder carries on in
    /// a new file (the engine checks once a second); the hard stop at
    /// <see cref="WavMaxBytes"/> is a minute later, so nothing is lost.
    /// </summary>
    public const long WavMaxBytes = int.MaxValue - 1024 * 1024;
    private const long WavFullBytes = WavMaxBytes - 60L * 44100 * 4;
    private const int WavHeaderBytes = 44;

    private readonly BlockingCollection<(float[] Buffer, int Frames)> _queue = new();
    private readonly Thread _thread;
    private readonly FileStream _file;
    private readonly LameMP3FileWriter? _mp3;
    private readonly int _channels;
    private readonly int _monoSource; // 0 = input 1, 1 = input 2
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private byte[] _pcm = new byte[16384];
    private volatile Exception? _error;
    private int _dropped;
    private long _wavDataBytes;
    private volatile bool _full;

    // Processing (capture thread only, apart from the readouts).
    private readonly AudioProcessor? _processor;
    private readonly float[] _scratch = new float[44100 * 2]; // up to one second per pass, never grown
    private volatile Exception? _processingError;

    public string FilePath { get; }
    public string FileName => Path.GetFileName(FilePath);
    public DateTime StartedLocal { get; } = DateTime.Now;
    public string Reason { get; }
    public int BitrateKbps { get; }
    public string Format { get; }
    public bool Stereo => _channels == 2;
    public string InputMode { get; }
    public ProcessingSettings Processing { get; }
    public TimeSpan Elapsed => _clock.Elapsed;
    public Exception? Error => _error;

    /// <summary>A WAV file is nearly at its size limit: time to carry on in a new file.</summary>
    public bool Full => _full;

    /// <summary>Set if the processing ever failed; from then on this file gets the unprocessed sound.</summary>
    public Exception? ProcessingError => _processingError;

    /// <summary>Auto level's gain in dB, or null when auto level is off or has failed.</summary>
    public double? AutoLevelDb =>
        _processor != null && _processor.AutoLevelOn && _processingError == null ? _processor.AutoLevelGainDb : null;

    /// <summary>Bytes per second written, for the "time left on the disk" estimate.</summary>
    public double BytesPerSecond => BytesPerSecondFor(Format, BitrateKbps, Stereo);

    public static double BytesPerSecondFor(string format, int bitrateKbps, bool stereo) =>
        format == "wav" ? 44100 * 2.0 * (stereo ? 2 : 1) : bitrateKbps * 125.0;

    public RecordingSession(string filePath, int sampleRate, string inputMode, string format, int bitrateKbps,
                            ProcessingSettings processing, string reason)
    {
        FilePath = filePath;
        Reason = reason;
        BitrateKbps = bitrateKbps;
        Format = format == "wav" ? "wav" : "mp3";
        InputMode = inputMode;
        Processing = processing;
        _channels = inputMode == "stereo" ? 2 : 1;
        _monoSource = inputMode == "input2" ? 1 : 0;

        if (processing.LowCut != LowCut.Off || processing.AutoLevel != AutoLevelMode.Off)
            _processor = new AudioProcessor(sampleRate, _channels, processing);

        _file = new FileStream(filePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 65536);
        try
        {
            if (Format == "wav")
            {
                // Sizes start at 0 and are kept current at every flush (see FlushToDisk).
                _file.Write(WavHeader(sampleRate, _channels, 0));
                _file.Flush(flushToDisk: true);
            }
            else
            {
                _mp3 = new LameMP3FileWriter(_file, new WaveFormat(sampleRate, 16, _channels), bitrateKbps);
            }
        }
        catch
        {
            _file.Dispose();
            try { File.Delete(filePath); } catch { }
            throw;
        }

        _thread = new Thread(WriterLoop) { IsBackground = true, Name = "Recording writer" };
        _thread.Start();
    }

    /// <summary>
    /// Low-cut and auto level on the recorded channel(s) of a block of
    /// interleaved stereo float samples, in place. Capture thread only.
    /// Allocates nothing and never throws: if the processing fails, the block
    /// is left as it came in and the rest of this file is unprocessed.
    /// </summary>
    public void ProcessInPlace(float[] stereo, int frames)
    {
        var p = _processor;
        if (p == null || _processingError != null) return;
        int ch = _channels;
        int chunk = _scratch.Length / ch;
        try
        {
            for (int start = 0; start < frames; start += chunk)
            {
                int n = Math.Min(chunk, frames - start);
                // Copy the recorded channel(s) out, process, and copy back only
                // if that worked, so a failure never leaves a half-done block.
                if (ch == 2)
                {
                    Array.Copy(stereo, start * 2, _scratch, 0, n * 2);
                    p.Process(_scratch.AsSpan(0, n * 2));
                    Array.Copy(_scratch, 0, stereo, start * 2, n * 2);
                }
                else
                {
                    int src = _monoSource;
                    for (int i = 0; i < n; i++) _scratch[i] = stereo[(start + i) * 2 + src];
                    p.Process(_scratch.AsSpan(0, n));
                    for (int i = 0; i < n; i++) stereo[(start + i) * 2 + src] = _scratch[i];
                }
            }
        }
        catch (Exception ex)
        {
            _processingError = ex;
        }
    }

    /// <summary>
    /// Hand over a block of interleaved stereo float samples. The buffer must
    /// come from ArrayPool; the session returns it when done.
    /// </summary>
    public void Enqueue(float[] buffer, int frames)
    {
        if (_error != null || _queue.IsAddingCompleted || _queue.Count >= MaxQueuedBlocks)
        {
            Interlocked.Increment(ref _dropped);
            ArrayPool<float>.Shared.Return(buffer);
            return;
        }
        try
        {
            _queue.Add((buffer, frames));
        }
        catch (InvalidOperationException)
        {
            ArrayPool<float>.Shared.Return(buffer);
        }
    }

    private void WriterLoop()
    {
        var sinceFlush = Stopwatch.StartNew();
        foreach (var (buffer, frames) in _queue.GetConsumingEnumerable())
        {
            try
            {
                if (_error == null)
                {
                    int bytes = ToPcm16(buffer, frames);
                    if (_mp3 != null)
                    {
                        _mp3.Write(_pcm, 0, bytes);
                    }
                    else
                    {
                        if (_wavDataBytes + bytes > WavMaxBytes)
                            throw new IOException("the WAV file reached its size limit");
                        _file.Write(_pcm, 0, bytes);
                        _wavDataBytes += bytes;
                        if (_wavDataBytes >= WavFullBytes) _full = true;
                    }
                    if (sinceFlush.Elapsed.TotalSeconds >= FlushSeconds)
                    {
                        FlushToDisk();
                        sinceFlush.Restart();
                    }
                }
            }
            catch (Exception ex)
            {
                _error = ex;
            }
            finally
            {
                ArrayPool<float>.Shared.Return(buffer);
            }
        }
    }

    /// <summary>
    /// Puts what has been written on the disk. For WAV, the audio goes to disk
    /// first and then the header's two sizes are brought up to date and written
    /// too, so after a power cut the header never claims more audio than the
    /// disk holds, and the file opens anywhere with at most the last 2 s missing.
    /// </summary>
    private void FlushToDisk()
    {
        _file.Flush(flushToDisk: true);
        if (_mp3 != null) return;
        WriteWavSizes();
        _file.Flush(flushToDisk: true);
    }

    private void WriteWavSizes()
    {
        long end = _file.Position;
        Span<byte> four = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(four, (uint)(WavHeaderBytes - 8 + _wavDataBytes));
        _file.Position = 4;
        _file.Write(four);
        BinaryPrimitives.WriteUInt32LittleEndian(four, (uint)_wavDataBytes);
        _file.Position = 40;
        _file.Write(four);
        _file.Position = end;
    }

    /// <summary>The 44-byte header of a plain 16-bit PCM WAV file.</summary>
    public static byte[] WavHeader(int sampleRate, int channels, long dataBytes)
    {
        var h = new byte[WavHeaderBytes];
        var s = h.AsSpan();
        "RIFF"u8.CopyTo(s);
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..], (uint)(WavHeaderBytes - 8 + dataBytes));
        "WAVEfmt "u8.CopyTo(s[8..]);
        BinaryPrimitives.WriteUInt32LittleEndian(s[16..], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(s[20..], 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(s[22..], (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(s[24..], (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(s[28..], (uint)(sampleRate * channels * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(s[32..], (ushort)(channels * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(s[34..], 16);
        "data"u8.CopyTo(s[36..]);
        BinaryPrimitives.WriteUInt32LittleEndian(s[40..], (uint)dataBytes);
        return h;
    }

    /// <summary>Stereo float in, 16-bit PCM out (just the chosen input when mono).</summary>
    private int ToPcm16(float[] stereo, int frames)
    {
        int needed = frames * 2 * _channels;
        if (_pcm.Length < needed) _pcm = new byte[needed * 2];

        int o = 0;
        for (int i = 0; i < frames; i++)
        {
            for (int c = 0; c < _channels; c++)
            {
                float f = stereo[i * 2 + (_channels == 2 ? c : _monoSource)];
                int s = (int)MathF.Round(f * 32767f);
                if (s > short.MaxValue) s = short.MaxValue;
                else if (s < short.MinValue) s = short.MinValue;
                _pcm[o++] = (byte)s;
                _pcm[o++] = (byte)(s >> 8);
            }
        }
        return o;
    }

    /// <summary>Finish the file cleanly. Returns the number of dropped blocks (normally 0).</summary>
    public int Stop()
    {
        _queue.CompleteAdding();
        _thread.Join(TimeSpan.FromSeconds(10));
        if (_mp3 != null)
        {
            try { _mp3.Dispose(); } catch (Exception ex) { _error ??= ex; }
        }
        else
        {
            try { WriteWavSizes(); } catch (Exception ex) { _error ??= ex; }
        }
        try { _file.Flush(flushToDisk: true); } catch { }
        try { _file.Dispose(); } catch { }
        _clock.Stop();
        return _dropped;
    }
}
