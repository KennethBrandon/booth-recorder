namespace SoundRecorder;

/// <summary>The auto level choices offered in Settings.</summary>
public enum AutoLevelMode { Off, Gentle, Stronger }

/// <summary>
/// Which channels auto level listens to. Only the channels being recorded
/// should steer the gain: in "input 1" mode a hot signal on input 2 must not
/// turn input 1 down.
/// </summary>
public enum LevelSource { Left, Right, Both }

/// <summary>
/// The numbers behind Gentle and Stronger. Fixed in code on purpose: the
/// volunteers choose a word, not numbers. Tune these with real sound from the
/// mixer; the values below come from generated test signals only.
/// </summary>
public sealed record AutoLevelPreset(
    string Name,
    double Correction,
    double MaxBoostDb,
    double MaxCutDb,
    double RiseSeconds,
    double FallSeconds,
    double FastFallSeconds,
    double GateDb,
    double RelativeGateDb)
{
    public static readonly AutoLevelPreset Gentle = new(
        Name: "Gentle",
        Correction: 0.6,       // closes 60% of the gap to the target: a quiet reader still sounds a little quieter than the preacher
        MaxBoostDb: 9,         // never lifts more than 9 dB, so room noise and hiss stay down
        MaxCutDb: 9,           // never cuts more than 9 dB (the limiter catches anything louder)
        RiseSeconds: 10,       // turning up is slow (time constant), so pauses and soft passages do not get pumped up
        FallSeconds: 4,        // turning down is a bit quicker than turning up
        FastFallSeconds: 1,    // much quicker when more than 8 dB too loud, so the limiter does not squash for long
        GateDb: -50,           // below -50 dBFS (400 ms average) is silence or room noise: hold the gain
        RelativeGateDb: 20);   // more than 20 dB under the recent level is a pause: hold the gain

    public static readonly AutoLevelPreset Stronger = new(
        Name: "Stronger",
        Correction: 0.85,      // closes 85% of the gap: speakers end up much closer in level
        MaxBoostDb: 15,        // can lift a weak signal by up to 15 dB
        MaxCutDb: 12,          // can pull a hot signal down by up to 12 dB
        RiseSeconds: 5,        // turning up twice as fast as Gentle
        FallSeconds: 2,        // turning down twice as fast as Gentle
        FastFallSeconds: 0.6,  // when far too loud
        GateDb: -50,           // same silence gate as Gentle
        RelativeGateDb: 18);   // a little more willing than Gentle to call a dip a pause

    public static AutoLevelPreset? For(AutoLevelMode mode) => mode switch
    {
        AutoLevelMode.Gentle => Gentle,
        AutoLevelMode.Stronger => Stronger,
        _ => null,
    };
}

/// <summary>
/// Automatic level control: a slow gain rider followed by a look-ahead peak
/// limiter. The rider measures the level of the recorded channels over 400 ms,
/// every 10 ms, and moves one gain (shared by both channels, so the stereo
/// image never shifts) towards the target over several seconds. In silence
/// and pauses it holds its gain instead of turning up the noise. The limiter
/// then keeps every peak at or below -1 dBFS.
///
/// All timing counts samples, never calls, so the result does not depend on
/// the block size. Nothing is allocated while processing, and NaN or silent
/// input is handled without exceptions.
/// </summary>
public sealed class AutoLevel
{
    // ---- fixed in code (the same for Gentle and Stronger) ----
    /// <summary>Target level: -20 dBFS average (RMS over 400 ms) while someone is talking or playing.</summary>
    public const double TargetDb = -20;
    /// <summary>The level is measured over this window, like a loudness meter's "momentary" reading.</summary>
    private const double WindowSeconds = 0.4;
    /// <summary>Gain decisions are made this often; the gain glides smoothly in between.</summary>
    private const double TickSeconds = 0.01;
    /// <summary>The "recent level" for the pause gate follows the programme with this time constant.</summary>
    private const double RecentLevelSeconds = 10;
    /// <summary>... and sinks with this much longer time constant while in a pause.</summary>
    private const double PauseRecentLevelSeconds = 120;
    /// <summary>More than this far above the target switches to the fast fall.</summary>
    private const double FastFallOvershootDb = 8;

    private readonly AutoLevelPreset _p;
    private readonly int _channels;
    private readonly int _tickFrames;
    private readonly double _riseCoef, _fallCoef, _fastFallCoef, _recentCoef, _pauseRecentCoef;
    private readonly PeakLimiter _limiter;

    private readonly double[] _window; // mean square of each tick in the last 400 ms
    private int _windowPos, _windowFilled;
    private double _tickSum;
    private int _tickPos;
    private double _recentDb;
    private bool _recentSet;

    private double _gainDb;            // the rider's current decision
    private double _gStart, _gStep;    // linear gain glides from _gStart by _gStep per frame over each tick

    private int _c0, _c1;              // channels the detector listens to

    public AutoLevel(AutoLevelPreset preset, int sampleRate, int channels, LevelSource source = LevelSource.Both,
                     double initialGainDb = 0)
    {
        if (channels < 1 || channels > 2) throw new ArgumentOutOfRangeException(nameof(channels));
        _p = preset;
        _channels = channels;
        _tickFrames = Math.Max(1, (int)Math.Round(sampleRate * TickSeconds));
        double dt = (double)_tickFrames / sampleRate;
        _riseCoef = 1 - Math.Exp(-dt / preset.RiseSeconds);
        _fallCoef = 1 - Math.Exp(-dt / preset.FallSeconds);
        _fastFallCoef = 1 - Math.Exp(-dt / preset.FastFallSeconds);
        _recentCoef = 1 - Math.Exp(-dt / RecentLevelSeconds);
        _pauseRecentCoef = 1 - Math.Exp(-dt / PauseRecentLevelSeconds);
        _window = new double[Math.Max(1, (int)Math.Round(WindowSeconds / TickSeconds))];
        _limiter = new PeakLimiter(sampleRate, channels);
        Source = source;
        _gainDb = Math.Clamp(initialGainDb, -preset.MaxCutDb, preset.MaxBoostDb);
        _gStart = DbToGain(_gainDb);
        _gainDbReadout = (float)_gainDb;
    }

    public AutoLevelPreset Preset => _p;

    /// <summary>Which channels steer the gain. Set it between blocks, from the thread that calls Process.</summary>
    public LevelSource Source
    {
        get => _source;
        set
        {
            _source = value;
            _c0 = value == LevelSource.Right && _channels > 1 ? 1 : 0;
            _c1 = value == LevelSource.Both && _channels > 1 ? 1 : _c0;
            _limiter.SetSource(_c0, _c1);
        }
    }
    private LevelSource _source;

    /// <summary>The rider's gain in dB, for the page readout ("auto level: +4 dB"). Safe to read from any thread.</summary>
    public float GainDb => Volatile.Read(ref _gainDbReadout);
    private float _gainDbReadout;

    /// <summary>How hard the limiter worked in the last 10 ms, in dB (0 = not at all, -3 = pulled a peak down 3 dB).</summary>
    public float LimiterDb => Volatile.Read(ref _limiterDbReadout);
    private float _limiterDbReadout;

    /// <summary>For tests: samples the final safety clip had to touch. The limiter should leave this at 0.</summary>
    public long SafetyClips => _limiter.SafetyClips;

    /// <summary>Processes interleaved audio in place.</summary>
    public void Process(Span<float> interleaved)
    {
        int ch = _channels;
        int frames = interleaved.Length / ch;
        int c0 = _c0, c1 = _c1;
        double detScale = c0 == c1 ? 1.0 : 0.5;

        for (int i = 0, k = 0; i < frames; i++, k += ch)
        {
            float l = SampleGuard.Clean(interleaved[k]);
            float r = ch > 1 ? SampleGuard.Clean(interleaved[k + 1]) : l;

            // Detector: level of the recorded channels before any gain.
            double d0 = c0 == 0 ? l : r, d1 = c1 == 0 ? l : r;
            _tickSum += c0 == c1 ? d0 * d0 : (d0 * d0 + d1 * d1) * detScale;

            // Rider gain, gliding sample by sample across the tick.
            float g = (float)(_gStart + _gStep * (_tickPos + 1));
            l *= g;
            r *= g;

            _limiter.ProcessFrame(ref l, ref r);
            interleaved[k] = l;
            if (ch > 1) interleaved[k + 1] = r;

            if (++_tickPos >= _tickFrames) EndTick();
        }
    }

    private void EndTick()
    {
        double meanSquare = _tickSum / _tickFrames;
        _tickSum = 0;
        _tickPos = 0;

        _window[_windowPos] = meanSquare;
        if (++_windowPos >= _window.Length) _windowPos = 0;
        if (_windowFilled < _window.Length) _windowFilled++;
        double sum = 0;
        for (int i = 0; i < _windowFilled; i++) sum += _window[i];
        double levelDb = 10 * Math.Log10(sum / _windowFilled + 1e-20);

        double gainDb = _gainDb;
        if (levelDb >= _p.GateDb)
        {
            if (!_recentSet) { _recentDb = levelDb; _recentSet = true; }

            if (levelDb < _recentDb - _p.RelativeGateDb)
            {
                // A pause (room noise, a held breath): hold the gain. The
                // recent level sinks only very slowly here, so after minutes
                // of much quieter programme the rider will follow it, but a
                // pause of a few seconds or tens of seconds changes nothing.
                _recentDb += (levelDb - _recentDb) * _pauseRecentCoef;
            }
            else
            {
                _recentDb += (levelDb - _recentDb) * _recentCoef;
                double want = Math.Clamp(_p.Correction * (TargetDb - levelDb), -_p.MaxCutDb, _p.MaxBoostDb);
                double coef = want > gainDb ? _riseCoef
                    : levelDb + gainDb > TargetDb + FastFallOvershootDb ? _fastFallCoef
                    : _fallCoef;
                gainDb += (want - gainDb) * coef;
            }
        }
        // Below either gate: silence or a pause, so the gain holds.

        _gainDb = gainDb;
        double gEnd = DbToGain(gainDb);
        double gNow = _gStart + _gStep * _tickFrames;
        _gStart = gNow;
        _gStep = (gEnd - gNow) / _tickFrames;

        Volatile.Write(ref _gainDbReadout, (float)gainDb);
        Volatile.Write(ref _limiterDbReadout, _limiter.TakeTickReductionDb());
    }

    private static double DbToGain(double db) => Math.Pow(10, db / 20);
}

/// <summary>
/// Look-ahead peak limiter. Audio is delayed by 5 ms so the limiter can see a
/// peak coming and lower the gain smoothly before it arrives, instead of
/// clipping it. The gain is the lowest needed in the last 20 ms (so it does
/// not wobble within a bass note), recovers over 150 ms, and is smoothed over
/// 5 ms. That combination guarantees the peak is under the ceiling; a final
/// clip at the ceiling only catches rounding and should never actually act.
/// </summary>
public sealed class PeakLimiter
{
    /// <summary>Peaks never exceed -1 dBFS, leaving room for MP3 encoding overshoot.</summary>
    public const double CeilingDb = -1;
    private const double LookaheadSeconds = 0.005; // also the attack: the gain glides down over 5 ms
    private const double HoldSeconds = 0.020;      // keep the lowest gain this long (longer than a 50 Hz cycle)
    private const double ReleaseSeconds = 0.150;   // then recover with this time constant

    private readonly int _channels;
    private readonly float _ceiling;
    private readonly int _n;           // look-ahead in frames
    private readonly int _hold;        // hold window in frames (>= _n)
    private readonly double _releaseCoef;

    private readonly float[] _delay;   // _n frames x channels
    private int _delayPos;

    // Sliding minimum over the hold window (monotonic queue in fixed arrays).
    private readonly double[] _qVal;
    private readonly long[] _qIdx;
    private int _qHead, _qCount;
    private long _frame;

    private double _released = 1;
    private readonly double[] _box;    // box-car smoothing over _n frames
    private int _boxPos;
    private double _boxSum;

    private double _tickMinGain = 1;
    private int _c0, _c1 = 1;

    public long SafetyClips { get; private set; }

    public PeakLimiter(int sampleRate, int channels)
    {
        _channels = channels;
        _ceiling = (float)Math.Pow(10, CeilingDb / 20);
        _n = Math.Max(1, (int)Math.Round(sampleRate * LookaheadSeconds));
        _hold = Math.Max(_n, (int)Math.Round(sampleRate * HoldSeconds));
        _releaseCoef = Math.Exp(-1.0 / (sampleRate * ReleaseSeconds));
        _delay = new float[_n * channels];
        _qVal = new double[_hold + 1];
        _qIdx = new long[_hold + 1];
        _box = new double[_n];
        Array.Fill(_box, 1.0);
        _boxSum = _n;
        if (channels == 1) _c1 = 0;
    }

    /// <summary>Delay added by the look-ahead, in frames.</summary>
    public int LatencyFrames => _n - 1;

    internal void SetSource(int c0, int c1) { _c0 = c0; _c1 = c1; }

    /// <summary>Processes interleaved audio in place (for use on its own).</summary>
    public void Process(Span<float> interleaved)
    {
        int ch = _channels;
        for (int k = 0; k + ch <= interleaved.Length; k += ch)
        {
            float l = SampleGuard.Clean(interleaved[k]);
            float r = ch > 1 ? SampleGuard.Clean(interleaved[k + 1]) : l;
            ProcessFrame(ref l, ref r);
            interleaved[k] = l;
            if (ch > 1) interleaved[k + 1] = r;
        }
    }

    /// <summary>One frame in, the frame from (look-ahead) earlier out. For mono, r is ignored.</summary>
    internal void ProcessFrame(ref float l, ref float r)
    {
        // Gain this incoming frame would need.
        float a = _c0 == 0 ? MathF.Abs(l) : MathF.Abs(r);
        float b = _c1 == 0 ? MathF.Abs(l) : MathF.Abs(r);
        float peak = MathF.Max(a, b);
        double need = peak > _ceiling ? _ceiling / (double)peak : 1.0;

        // Lowest need over the hold window.
        long f = _frame++;
        int cap = _qVal.Length;
        while (_qCount > 0 && _qVal[(_qHead + _qCount - 1) % cap] >= need) _qCount--;
        int tail = (_qHead + _qCount) % cap;
        _qVal[tail] = need; _qIdx[tail] = f; _qCount++;
        while (_qIdx[_qHead] <= f - _hold) { _qHead = (_qHead + 1) % cap; _qCount--; }
        double held = _qVal[_qHead];

        // Instant down, smooth recovery.
        _released = held < _released ? held : held + (_released - held) * _releaseCoef;

        // Box-car smoothing: every value averaged here is at most the need of a
        // peak that entered within the last _n frames, so the gain is low enough
        // when that peak leaves the delay line.
        _boxSum += _released - _box[_boxPos];
        _box[_boxPos] = _released;
        if (++_boxPos >= _n) _boxPos = 0;
        double gain = _boxSum / _n;
        if (gain > 1) gain = 1;
        if (gain < _tickMinGain) _tickMinGain = gain;

        // Delay line: write this frame, read the one from _n - 1 frames ago.
        int ch = _channels;
        int w = _delayPos * ch;
        _delay[w] = l;
        if (ch > 1) _delay[w + 1] = r;
        if (++_delayPos >= _n) _delayPos = 0;
        int rd = _delayPos * ch;
        float g = (float)gain;
        l = Clip(_delay[rd] * g);
        if (ch > 1) r = Clip(_delay[rd + 1] * g);

        if ((f & 0xFFFF) == 0) _boxSum = Sum(_box); // wipe rounding drift now and then
    }

    private float Clip(float x)
    {
        // Only count a real overshoot, not float rounding in the last digit.
        if (x > _ceiling) { if (x > _ceiling * 1.00001f) SafetyClips++; return _ceiling; }
        if (x < -_ceiling) { if (x < -_ceiling * 1.00001f) SafetyClips++; return -_ceiling; }
        return x;
    }

    internal float TakeTickReductionDb()
    {
        double g = _tickMinGain;
        _tickMinGain = 1;
        return (float)(20 * Math.Log10(Math.Max(g, 1e-6)));
    }

    private static double Sum(double[] a)
    {
        double s = 0;
        for (int i = 0; i < a.Length; i++) s += a[i];
        return s;
    }
}
