using System.Text;
using System.Text.Json;

namespace SoundRecorder;

/// <summary>
/// The settings that can be changed from the web page. The later fields have
/// defaults so a settings.json saved before they existed still loads (missing
/// fields take these values).
/// </summary>
public sealed record UserSettings(
    string InputMode,
    int BitrateKbps,
    string DefaultName,
    string Format = "mp3",
    int LowCutHz = 0,
    string AutoLevel = "gentle",
    bool HoldToStop = true,
    string[]? SectionNames = null);

/// <summary>
/// Keeps the web-page settings in settings.json in the data folder, so they
/// survive a restart. A missing or damaged file just means "use the defaults".
/// Changes take effect at the next recording, never in the middle of one.
/// </summary>
public sealed class SettingsStore
{
    private static readonly string[] InputModes = { "input1", "input2", "stereo" };
    private static readonly int[] Bitrates = { 192, 256, 320 };
    private static readonly string[] Formats = { "mp3", "wav" };
    private static readonly int[] LowCuts = { 0, 80, 120 };
    private static readonly string[] AutoLevels = { "off", "gentle", "stronger" };
    public const int MaxSectionNames = 12;
    private const int MaxSectionName = 40;   // the same limit as RecordingSections.MaxSectionName

    private readonly object _gate = new();
    private readonly RecorderOptions _opt;
    private readonly ActivityLog _log;
    private readonly string _path;

    public SettingsStore(RecorderOptions opt, ActivityLog log)
    {
        _opt = opt;
        _log = log;
        _path = Path.Combine(opt.DataDir, "settings.json");
        Load();
    }

    public UserSettings Current => new(_opt.InputMode, _opt.BitrateKbps, _opt.DefaultName,
        _opt.Format, _opt.LowCutHz, _opt.AutoLevel, _opt.HoldToStop, _opt.SectionNames);

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var saved = JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(_path));
            if (saved == null || Validate(saved, out var clean) != null)
            {
                _log.Write("PROBLEM: the saved settings could not be understood, so the recorder is using its standard settings.");
                return;
            }
            Apply(clean);
        }
        catch (Exception ex)
        {
            _log.Write("PROBLEM: the saved settings could not be read (" + ex.Message + "), so the recorder is using its standard settings.");
        }
    }

    /// <summary>Check, apply and save new settings. Returns an error message, or null if all is well.</summary>
    public string? Update(UserSettings wanted)
    {
        lock (_gate)
        {
            // A save without section names (an older page) keeps the current ones.
            if (wanted.SectionNames == null) wanted = wanted with { SectionNames = _opt.SectionNames };
            string? error = Validate(wanted, out var clean);
            if (error != null) return error;

            var before = Current;
            if (Same(clean, before)) return null;

            try
            {
                Directory.CreateDirectory(_opt.DataDir);
                byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(clean));
                string temp = _path + ".tmp";
                using (var f = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    f.Write(bytes, 0, bytes.Length);
                    f.Flush(flushToDisk: true);
                }
                File.Move(temp, _path, overwrite: true);
            }
            catch (Exception ex)
            {
                return "The settings could not be saved: " + ex.Message;
            }

            Apply(clean);
            _log.Write($"Settings changed: recording {Describe(clean.InputMode)}, {DescribeFormat(clean.Format, clean.BitrateKbps)}, " +
                       $"low-cut {DescribeLowCut(clean.LowCutHz)}, auto level {clean.AutoLevel}, " +
                       $"hold to stop {(clean.HoldToStop ? "on" : "off")}, file name \"{clean.DefaultName}\", " +
                       $"section names {(clean.SectionNames!.Length == 0 ? "none" : string.Join(", ", clean.SectionNames))}. Used from the next recording.");
            return null;
        }
    }

    private void Apply(UserSettings s)
    {
        _opt.InputMode = s.InputMode;
        _opt.BitrateKbps = s.BitrateKbps;
        _opt.DefaultName = s.DefaultName;
        _opt.Format = s.Format;
        _opt.LowCutHz = s.LowCutHz;
        _opt.AutoLevel = s.AutoLevel;
        _opt.HoldToStop = s.HoldToStop;
        _opt.SectionNames = s.SectionNames!;
    }

    /// <summary>Records compare arrays by reference, so the names are compared by content.</summary>
    private static bool Same(UserSettings a, UserSettings b) =>
        a with { SectionNames = null } == b with { SectionNames = null } &&
        (a.SectionNames ?? []).SequenceEqual(b.SectionNames ?? []);

    private static string? Validate(UserSettings s, out UserSettings clean)
    {
        clean = s;
        if (Array.IndexOf(InputModes, s.InputMode) < 0) return "Choose Input 1, Input 2 or Stereo.";
        if (Array.IndexOf(Formats, s.Format) < 0) return "Choose MP3 or WAV.";
        if (Array.IndexOf(Bitrates, s.BitrateKbps) < 0) return "Choose 192, 256 or 320 kbps.";
        if (Array.IndexOf(LowCuts, s.LowCutHz) < 0) return "Choose Off, 80 Hz or 120 Hz for the low-cut filter.";
        if (Array.IndexOf(AutoLevels, s.AutoLevel) < 0) return "Choose Off, Gentle or Stronger for auto level.";

        string name = (s.DefaultName ?? "").Trim();
        if (name.Length == 0) return "The file name cannot be empty.";
        if (name.Length > 40) return "The file name can be at most 40 characters.";
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return "The file name cannot contain any of these: \\ / : * ? \" < > |";

        // Section names: a settings.json from before they existed has none,
        // which means the standard list. They become parts of file names.
        var names = new List<string>();
        // (Sections.cs checks a name again, fully, when a section is saved.)
        foreach (string raw in s.SectionNames ?? RecorderOptions.DefaultSectionNames)
        {
            string n = System.Text.RegularExpressions.Regex.Replace(raw ?? "", @"\s+", " ").Trim();
            if (n.Length == 0) continue;
            if (n.Length > MaxSectionName)
                return $"The section name \"{n}\" is too long: at most {MaxSectionName} characters.";
            if (n.Contains(',')) return "A section name cannot contain a comma.";
            if (n.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || n.StartsWith('.') || n.EndsWith('.'))
                return $"The section name \"{n}\" cannot be used: it cannot start or end with a dot or contain any of these: \\ / : * ? \" < > |";
            if (!names.Contains(n, StringComparer.OrdinalIgnoreCase)) names.Add(n);
        }
        if (names.Count > MaxSectionNames) return $"At most {MaxSectionNames} section names, please.";

        clean = s with { DefaultName = name, SectionNames = names.ToArray() };
        return null;
    }

    /// <summary>The processing settings for a new recording, from the saved choices.</summary>
    public static ProcessingSettings Processing(RecorderOptions opt) => new(
        opt.LowCutHz switch { 80 => LowCut.Hz80, 120 => LowCut.Hz120, _ => LowCut.Off },
        opt.AutoLevel switch { "off" => AutoLevelMode.Off, "stronger" => AutoLevelMode.Stronger, _ => AutoLevelMode.Gentle },
        opt.InputMode == "stereo" ? LevelSource.Both : LevelSource.Left);

    public static string Describe(string inputMode) => inputMode switch
    {
        "stereo" => "stereo (inputs 1 and 2)",
        "input2" => "mono (input 2)",
        _ => "mono (input 1)",
    };

    public static string DescribeFormat(string format, int bitrateKbps) =>
        format == "wav" ? "WAV 16-bit 44.1 kHz" : $"MP3 {bitrateKbps} kbps";

    public static string DescribeLowCut(int hz) => hz == 0 ? "off" : hz + " Hz";
}
