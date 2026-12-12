namespace SoundRecorder;

/// <summary>The low-cut choices offered in Settings.</summary>
public enum LowCut { Off = 0, Hz80 = 80, Hz120 = 120 }

/// <summary>
/// Low-cut (high-pass) filter: removes rumble, stage thumps and handling noise
/// below the cut-off. It is a 4th-order Butterworth (two 2nd-order sections),
/// which falls 24 dB per octave below the cut-off and is flat above it: at
/// 80 Hz, 40 Hz is about 24 dB down while 300 Hz is untouched.
///
/// Works in place on interleaved float audio, keeps each channel's filter
/// state across blocks, and allocates nothing while processing. The filter
/// maths runs in double precision because low cut-offs at 44.1 kHz need it.
/// </summary>
public sealed class LowCutFilter
{
    // Q of the two sections of a 4th-order Butterworth: 1 / (2 cos(pi/8)) and
    // 1 / (2 cos(3pi/8)). Together they give the flattest possible pass band.
    private static readonly double[] SectionQ = { 0.54119610014619698, 1.3065629648763766 };
    private const int Sections = 2;

    private readonly int _channels;
    private readonly double[] _b0 = new double[Sections], _b1 = new double[Sections], _b2 = new double[Sections];
    private readonly double[] _a1 = new double[Sections], _a2 = new double[Sections];
    // Filter memory, one pair per section per channel: index = section * channels + channel.
    private readonly double[] _z1, _z2;

    public double CutoffHz { get; }

    public LowCutFilter(double cutoffHz, int sampleRate, int channels)
    {
        if (cutoffHz <= 0 || cutoffHz >= sampleRate / 2.0) throw new ArgumentOutOfRangeException(nameof(cutoffHz));
        if (channels < 1) throw new ArgumentOutOfRangeException(nameof(channels));
        CutoffHz = cutoffHz;
        _channels = channels;
        _z1 = new double[Sections * channels];
        _z2 = new double[Sections * channels];

        double w0 = 2 * Math.PI * cutoffHz / sampleRate;
        double cos = Math.Cos(w0), sin = Math.Sin(w0);
        for (int s = 0; s < Sections; s++)
        {
            // Standard high-pass biquad (Audio EQ Cookbook), normalised by a0.
            double alpha = sin / (2 * SectionQ[s]);
            double a0 = 1 + alpha;
            _b0[s] = (1 + cos) / 2 / a0;
            _b1[s] = -(1 + cos) / a0;
            _b2[s] = (1 + cos) / 2 / a0;
            _a1[s] = -2 * cos / a0;
            _a2[s] = (1 - alpha) / a0;
        }
    }

    /// <summary>Filters interleaved audio in place. Length must be a whole number of frames.</summary>
    public void Process(Span<float> interleaved)
    {
        int ch = _channels;
        int frames = interleaved.Length / ch;
        for (int c = 0; c < ch; c++)
        {
            for (int s = 0; s < Sections; s++)
            {
                double b0 = _b0[s], b1 = _b1[s], b2 = _b2[s], a1 = _a1[s], a2 = _a2[s];
                int zi = s * ch + c;
                double z1 = _z1[zi], z2 = _z2[zi];
                for (int i = 0, k = c; i < frames; i++, k += ch)
                {
                    double x = s == 0 ? SampleGuard.Clean(interleaved[k]) : interleaved[k];
                    double y = b0 * x + z1;
                    z1 = b1 * x - a1 * y + z2;
                    z2 = b2 * x - a2 * y;
                    // Flush values far too small to hear: keeps the CPU off slow
                    // "denormal" numbers in digital silence. Done every sample
                    // so the result never depends on the block size.
                    if (Math.Abs(z1) < 1e-25) z1 = 0;
                    if (Math.Abs(z2) < 1e-25) z2 = 0;
                    interleaved[k] = (float)y;
                }
                // Recover if anything ever went non-finite (input is cleaned, so it should not).
                _z1[zi] = double.IsFinite(z1) ? z1 : 0;
                _z2[zi] = double.IsFinite(z2) ? z2 : 0;
            }
        }
    }

    public void Reset()
    {
        Array.Clear(_z1);
        Array.Clear(_z2);
    }
}

/// <summary>Keeps bad input (NaN, infinity, absurd values) out of the processing.</summary>
internal static class SampleGuard
{
    // Real input never goes past +/-1; allow headroom but stop absurd values.
    private const float Max = 16f;

    public static float Clean(float x)
    {
        if (MathF.Abs(x) <= Max) return x;
        return x > 0 ? Max : x < 0 ? -Max : 0f; // NaN fails every comparison and becomes 0
    }
}
