namespace SoundRecorder;

/// <summary>The sound-processing settings. Changes take effect from the next block.</summary>
public sealed record ProcessingSettings(LowCut LowCut, AutoLevelMode AutoLevel, LevelSource Source)
{
    public static readonly ProcessingSettings Default = new(LowCut.Off, AutoLevelMode.Gentle, LevelSource.Left);
}

/// <summary>
/// Low-cut filter, then auto level (gain rider plus peak limiter), on
/// interleaved float audio, in place. The low-cut comes first so rumble does
/// not fool the gain rider.
///
/// Process is called from the capture thread only. Configure may be called
/// from any thread: it builds the new chain there and the capture thread picks
/// it up at its next block, so nothing is allocated or locked on the capture
/// path. With auto level Off the audio passes untouched (no limiter either).
/// </summary>
public sealed class AudioProcessor
{
    private sealed record Chain(ProcessingSettings Settings, LowCutFilter? LowCut, AutoLevel? Level);

    private readonly int _sampleRate, _channels;
    private readonly object _configGate = new();
    private Chain _chain;

    public AudioProcessor(int sampleRate, int channels, ProcessingSettings? settings = null)
    {
        _sampleRate = sampleRate;
        _channels = channels;
        _chain = Build(settings ?? ProcessingSettings.Default, null);
    }

    public ProcessingSettings Settings => Volatile.Read(ref _chain).Settings;

    /// <summary>True when auto level is on (the page shows the readout only then).</summary>
    public bool AutoLevelOn => Volatile.Read(ref _chain).Level != null;

    /// <summary>Current auto level gain in dB, for "auto level: +4 dB". 0 when off.</summary>
    public float AutoLevelGainDb => Volatile.Read(ref _chain).Level?.GainDb ?? 0f;

    /// <summary>Limiter gain reduction over the last 10 ms in dB (0 = idle). 0 when off.</summary>
    public float LimiterDb => Volatile.Read(ref _chain).Level?.LimiterDb ?? 0f;

    /// <summary>
    /// Switches settings. A changed low-cut starts with fresh filter memory;
    /// auto level keeps its current gain so a settings change never jumps the level.
    /// </summary>
    public void Configure(ProcessingSettings settings)
    {
        lock (_configGate)
        {
            var old = Volatile.Read(ref _chain);
            if (old.Settings == settings) return;
            Volatile.Write(ref _chain, Build(settings, old));
        }
    }

    /// <summary>Processes interleaved audio in place. Length must be a whole number of frames.</summary>
    public void Process(Span<float> interleaved)
    {
        var chain = Volatile.Read(ref _chain);
        chain.LowCut?.Process(interleaved);
        chain.Level?.Process(interleaved);
    }

    private Chain Build(ProcessingSettings s, Chain? old)
    {
        LowCutFilter? lowCut = s.LowCut == LowCut.Off ? null
            : old?.LowCut != null && old.Settings.LowCut == s.LowCut ? old.LowCut
            : new LowCutFilter((int)s.LowCut, _sampleRate, _channels);

        AutoLevel? level = null;
        var preset = AutoLevelPreset.For(s.AutoLevel);
        if (preset != null)
            level = new AutoLevel(preset, _sampleRate, _channels, s.Source, old?.Level?.GainDb ?? 0);

        return new Chain(s, lowCut, level);
    }
}
