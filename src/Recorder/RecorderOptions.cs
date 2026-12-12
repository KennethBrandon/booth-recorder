namespace SoundRecorder;

/// <summary>
/// Recorder settings. Stage a uses these defaults; a later stage makes them
/// editable from the web UI and saves them to disk.
/// </summary>
public sealed class RecorderOptions
{
    /// <summary>Where recordings are written.</summary>
    public string RecordingsDir { get; set; } = @"C:\Recordings";

    /// <summary>Where the log and settings live.</summary>
    public string DataDir { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SoundRecorder");

    /// <summary>Text that identifies the M-Track among Windows recording devices.</summary>
    public string DeviceMatch { get; set; } = "USB AUDIO CODEC";

    /// <summary>First part of every file name, e.g. Recording_2026-12-06_1000.mp3.</summary>
    public string DefaultName { get; set; } = "Recording";

    /// <summary>Names offered for sections in the file viewer until Settings changes them.</summary>
    public static readonly string[] DefaultSectionNames = { "Intro", "Talk", "Music", "Q&A" };

    /// <summary>Names offered for sections in the file viewer (editable in Settings).</summary>
    public string[] SectionNames { get; set; } = (string[])DefaultSectionNames.Clone();

    /// <summary>MP3 bitrate in kbps: 192, 256 or 320.</summary>
    public int BitrateKbps { get; set; } = 192;

    /// <summary>
    /// What to record: "input1" (mono, the default), "input2" (mono, for when
    /// input 1's jack or cable has failed) or "stereo" (input 1 left, input 2 right).
    /// </summary>
    public string InputMode { get; set; } = "input1";

    public bool Stereo => InputMode == "stereo";

    /// <summary>File format: "mp3" (the default, at BitrateKbps) or "wav" (16-bit 44.1 kHz).</summary>
    public string Format { get; set; } = "mp3";

    /// <summary>Low-cut filter: 0 (off, the default), 80 or 120 Hz.</summary>
    public int LowCutHz { get; set; } = 0;

    /// <summary>Auto level: "off", "gentle" (the default) or "stronger".</summary>
    public string AutoLevel { get; set; } = "gentle";

    /// <summary>The page asks for Stop to be held for two seconds (a guard against accidental taps, not security).</summary>
    public bool HoldToStop { get; set; } = true;

    /// <summary>
    /// Address the web server listens on while no page password has been set:
    /// this PC only.
    /// </summary>
    public string Url { get; set; } = "http://127.0.0.1:8080";

    /// <summary>
    /// Address it listens on once a password is set. Empty means every address
    /// on the port of <see cref="Url"/> ("http://*:8080"). The Windows firewall
    /// rule from scripts\open-to-tailscale.ps1 then lets in Tailscale devices
    /// only. Tests set "http://localhost:18080" to stay on this PC.
    /// </summary>
    public string OpenUrl { get; set; } = "";

    /// <summary>
    /// Testing only: connections from this loopback address (e.g. 127.0.0.2)
    /// are treated as another device. Can only make the recorder stricter.
    /// </summary>
    public string RemoteTestAddress { get; set; } = "";

    /// <summary>
    /// After a restart, a recording that was in progress is carried on in a new
    /// file, unless it began longer ago than this. Stops a forgotten recording
    /// from coming back for ever.
    /// </summary>
    public double ResumeMaxHours { get; set; } = 12;
}
