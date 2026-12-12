using System.Text;

namespace SoundRecorder;

/// <summary>One recording as the Files list shows it.</summary>
public sealed record RecordingFileInfo(
    string Name,
    long SizeBytes,
    string Modified,         // local time the file was last written, "yyyy-MM-ddTHH:mm:ss"
    string? Started,         // local time the recording began: from the file name, else when the file was made
    double DurationSec,
    bool Recording,
    string? SectionOf,       // the master this file was saved from as a section, else null
    double? SectionStart,    // for a section: where in the master it starts (seconds)
    int SectionCount);       // for a master: how many of its saved sections are still there

/// <summary>
/// The recordings folder as the web page sees it: list, open for playing,
/// rename and delete. Only files directly inside the folder, only .mp3 and
/// .wav, never the file being recorded right now. Every refusal is a plain
/// English sentence for the volunteers.
/// </summary>
public sealed class RecordingFiles
{
    private static readonly string[] Extensions = { ".mp3", ".wav" };
    private static readonly string[] ReservedNames =
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };
    private const int MaxNameLength = 100;

    private readonly RecorderOptions _opt;
    private readonly AudioEngine _engine;
    private readonly ActivityLog _log;
    private readonly Waveforms _waveforms;
    private readonly SectionMarksStore _marks;
    private readonly object _gate = new();

    public RecordingFiles(RecorderOptions opt, AudioEngine engine, ActivityLog log, Waveforms waveforms, SectionMarksStore marks)
    {
        _opt = opt;
        _engine = engine;
        _log = log;
        _waveforms = waveforms;
        _marks = marks;
    }

    /// <summary>Held while files are renamed, deleted or cut, so those never overlap.</summary>
    public object Gate => _gate;

    private string Folder => Path.GetFullPath(_opt.RecordingsDir);

    private string? RecordingNow => _engine.GetStatus().File;

    // ------------------------------------------------------------------ list

    public List<RecordingFileInfo> List()
    {
        var result = new List<RecordingFileInfo>();
        if (!Directory.Exists(Folder)) return result;
        var status = _engine.GetStatus();

        // Which files were saved as sections of which master.
        var allMarks = _marks.All();
        var sectionOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (master, marks) in allMarks)
            foreach (var s in marks.Saved)
                if (!string.Equals(s.File, master, StringComparison.OrdinalIgnoreCase)) sectionOf.TryAdd(s.File, master);

        foreach (var path in Directory.EnumerateFiles(Folder))
        {
            string name = Path.GetFileName(path);
            // Hidden work files (a trim in progress writes ".name.xxxx.tmp").
            if (name.StartsWith('.')) continue;
            if (!IsAudio(name)) continue;
            try
            {
                var fi = new FileInfo(path);
                bool recording = string.Equals(name, status.File, StringComparison.OrdinalIgnoreCase);
                double duration = recording ? status.ElapsedSec : EstimateDuration(path, fi.Length);
                result.Add(new RecordingFileInfo(
                    name,
                    fi.Length,
                    fi.LastWriteTime.ToString("yyyy-MM-ddTHH:mm:ss"),
                    StartedFromName(name) ?? (recording ? status.StartedAt?.Replace(' ', 'T') : null)
                        ?? fi.CreationTime.ToString("yyyy-MM-ddTHH:mm:ss"), // kept when a file is renamed
                    Math.Round(duration, 1),
                    recording,
                    null,
                    null,
                    0));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // A section points at its master only while the master is still there;
        // a master counts the sections that are still there.
        var present = new HashSet<string>(result.Select(r => r.Name), StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < result.Count; i++)
        {
            var r = result[i];
            string? master = sectionOf.TryGetValue(r.Name, out var m) && present.Contains(m) ? m : null;
            int count = allMarks.TryGetValue(r.Name, out var mk) ? mk.Saved.Count(s => present.Contains(s.File)) : 0;
            double? start = master != null ? allMarks[master].Saved.First(s => string.Equals(s.File, r.Name, StringComparison.OrdinalIgnoreCase)).Start : null;
            if (master != null || count > 0) result[i] = r with { SectionOf = master, SectionStart = start, SectionCount = count };
        }

        // Newest first.
        result.Sort((a, b) => string.CompareOrdinal(b.Started ?? b.Modified, a.Started ?? a.Modified));
        return result;
    }

    /// <summary>"Recording_2026-12-06_1000.mp3" (also "_2", "_trim", ...) → "2026-12-06T10:00:00".</summary>
    private static string? StartedFromName(string name)
    {
        var m = System.Text.RegularExpressions.Regex.Match(name, @"_(\d{4})-(\d{2})-(\d{2})_(\d{2})(\d{2})(?=[_. ])");
        if (!m.Success) return null;
        if (!DateTime.TryParseExact($"{m.Groups[1]}-{m.Groups[2]}-{m.Groups[3]} {m.Groups[4]}:{m.Groups[5]}",
                "yyyy-MM-dd HH:mm", null, System.Globalization.DateTimeStyles.None, out var t))
            return null;
        return t.ToString("yyyy-MM-ddTHH:mm:ss");
    }

    // ------------------------------------------------------------- duration

    /// <summary>
    /// Length in seconds without reading the whole file: the recorder writes
    /// constant-bitrate MP3, so the size and the first frame's bitrate give it.
    /// For WAV, the header gives the byte rate. 0 if the file cannot be read.
    /// </summary>
    private double EstimateDuration(string path, long length)
    {
        // The page asks for the list often; only look inside a file once per size.
        if (_durations.TryGetValue(path, out var known) && known.Length == length) return known.Seconds;
        double seconds;
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var head = new byte[Math.Min(length, 16 * 1024)];
            int got = f.Read(head, 0, head.Length);
            seconds = path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)
                ? WavDuration(head, got, length)
                : Mp3Duration(head, got, length);
        }
        catch
        {
            return 0;
        }
        if (_durations.Count > 5000) _durations.Clear();
        _durations[path] = (length, seconds);
        return seconds;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Length, double Seconds)> _durations =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly int[] KbpsTable = { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0 };

    private static double Mp3Duration(byte[] b, int n, long length)
    {
        int pos = 0;
        if (n >= 10 && b[0] == 'I' && b[1] == 'D' && b[2] == '3')
            pos = 10 + ((b[6] & 0x7f) << 21 | (b[7] & 0x7f) << 14 | (b[8] & 0x7f) << 7 | (b[9] & 0x7f));
        for (; pos + 4 <= n; pos++)
        {
            // MPEG-1 Layer III sync: FFF + layer bits 01.
            if (b[pos] != 0xFF || (b[pos + 1] & 0xFE) != 0xFA) continue;
            int kbps = KbpsTable[b[pos + 2] >> 4];
            int rateIndex = (b[pos + 2] >> 2) & 3;
            if (kbps == 0 || rateIndex == 3) continue;
            return (length - pos) * 8.0 / (kbps * 1000.0);
        }
        return 0;
    }

    private static double WavDuration(byte[] b, int n, long length)
    {
        if (n < 12 || Encoding.ASCII.GetString(b, 0, 4) != "RIFF" || Encoding.ASCII.GetString(b, 8, 4) != "WAVE") return 0;
        int byteRate = 0;
        for (int pos = 12; pos + 8 <= n;)
        {
            string id = Encoding.ASCII.GetString(b, pos, 4);
            int size = BitConverter.ToInt32(b, pos + 4);
            if (id == "fmt " && pos + 20 <= n) byteRate = BitConverter.ToInt32(b, pos + 16);
            if (id == "data") return byteRate > 0 ? (length - pos - 8) / (double)byteRate : 0;
            if (size < 0) return 0;
            pos += 8 + size + (size & 1);
        }
        return 0;
    }

    // ---------------------------------------------------------------- lookup

    /// <summary>
    /// Turn a name from the web page into a full path inside the recordings
    /// folder. Returns an error message instead if the name is not a plain
    /// recording file name or the file is not there.
    /// </summary>
    public string? Resolve(string? name, out string path)
    {
        path = "";
        string? error = CheckPlainName(name);
        if (error != null) return error;
        if (!IsAudio(name!)) return "Only recordings (.mp3 or .wav files) can be used here.";

        string full = Path.GetFullPath(Path.Combine(Folder, name!));
        if (!string.Equals(Path.GetDirectoryName(full), Folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            return "That is not a file in the recordings folder.";
        if (!File.Exists(full))
            return $"\"{name}\" could not be found. It may have been renamed or deleted.";
        path = full;
        return null;
    }

    /// <summary>Open a recording for playing or downloading (also the one being recorded).</summary>
    public FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous);

    public static string ContentType(string name) =>
        name.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) ? "audio/wav" : "audio/mpeg";

    // ---------------------------------------------------------------- rename

    /// <summary>Rename one recording. Returns (null, new name) or (error, null).</summary>
    public (string? Error, string? NewName) Rename(string? from, string? to)
    {
        lock (_gate)
        {
            string? error = Resolve(from, out string source);
            if (error != null) return (error, null);
            string ext = Path.GetExtension(source);

            if (IsRecordingNow(from!))
                return ("This file is being recorded right now. Stop the recording before renaming it.", null);

            string wanted = (to ?? "").Trim();
            if (wanted.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) wanted = wanted[..^ext.Length].TrimEnd();
            if (wanted.Length == 0) return ("Type a new name for the file.", null);
            error = CheckPlainName(wanted + ext);
            if (error != null) return (error, null);
            if (wanted.Length > MaxNameLength) return ($"The name can be at most {MaxNameLength} characters.", null);

            string newName = wanted + ext;
            string target = Path.Combine(Folder, newName);
            bool sameFile = string.Equals(target, source, StringComparison.OrdinalIgnoreCase);
            if (string.Equals(target, source, StringComparison.Ordinal))
                return ("That is already the file's name.", null);
            if (!sameFile && (File.Exists(target) || Directory.Exists(target)))
                return ($"There is already a file called \"{newName}\". Choose a different name.", null);

            try
            {
                File.Move(source, target, overwrite: false);
            }
            catch (Exception ex)
            {
                _log.Write($"PROBLEM: could not rename {from} to {newName}: {ex.Message}");
                return ($"The file could not be renamed: {PlainIo(ex)}", null);
            }
            _log.Write($"File renamed: {from} is now {newName}.");
            AfterRename(from!, newName);
            return (null, newName);
        }
    }

    // ---------------------------------------------------------------- delete

    /// <summary>
    /// Delete one or several recordings. Every name is checked first; if any
    /// cannot be deleted, nothing is. Returns (null, names deleted) or (error, names deleted so far).
    /// </summary>
    public (string? Error, List<string> Deleted) Delete(IReadOnlyList<string>? names)
    {
        var deleted = new List<string>();
        lock (_gate)
        {
            if (names == null || names.Count == 0) return ("Choose at least one file to delete.", deleted);
            var paths = new List<(string Name, string Path)>();
            foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string? error = Resolve(name, out string path);
                if (error != null) return (error + " Nothing was deleted.", deleted);
                if (IsRecordingNow(name))
                    return ($"\"{name}\" is being recorded right now and cannot be deleted. Nothing was deleted.", deleted);
                paths.Add((name, path));
            }

            foreach (var (name, path) in paths)
            {
                long size = 0;
                try { size = new FileInfo(path).Length; } catch { }
                try
                {
                    File.Delete(path);
                }
                catch (Exception ex)
                {
                    _log.Write($"PROBLEM: could not delete {name}: {ex.Message}");
                    string done = deleted.Count == 0 ? "Nothing was deleted." : $"{deleted.Count} other file(s) were deleted.";
                    return ($"\"{name}\" could not be deleted: {PlainIo(ex)} {done}", deleted);
                }
                deleted.Add(name);
                _log.Write($"File deleted: {name} ({size / 1048576.0:0.0} MB).");
                AfterDelete(name);
            }
            return (null, deleted);
        }
    }

    // ------------------------------------------- waveforms and section marks

    /// <summary>The overview and the marks follow a renamed master; a renamed section stays listed under its master.</summary>
    private void AfterRename(string from, string to)
    {
        _waveforms.Renamed(from, to);
        try
        {
            _marks.Move(from, to);
            foreach (var (master, marks) in _marks.All())
            {
                var entry = marks.Saved.FirstOrDefault(s => string.Equals(s.File, from, StringComparison.OrdinalIgnoreCase));
                if (entry == null) continue;
                entry.File = to;
                _marks.Save(master, marks);
            }
        }
        catch (Exception ex)
        {
            _log.Write($"PROBLEM: the section marks could not be updated after renaming {from}: {ex.Message}");
        }
    }

    /// <summary>A deleted master takes its marks with it; its saved sections stay.</summary>
    private void AfterDelete(string name)
    {
        _waveforms.Deleted(name);
        try
        {
            var marks = _marks.Load(name);
            if (marks == null) return;
            var kept = marks.Saved.Where(s => File.Exists(Path.Combine(Folder, s.File))).Select(s => s.File).ToList();
            _marks.Delete(name);
            if (kept.Count > 0)
                _log.Write($"The sections saved from {name} were kept: {string.Join(", ", kept)}.");
        }
        catch (Exception ex)
        {
            _log.Write($"PROBLEM: the section marks of {name} could not be removed: {ex.Message}");
        }
    }

    /// <summary>
    /// At startup: remove work files a crash may have left while saving
    /// sections (".name.XXXXXXXX.tmp" and ".name.XXXXXXXX.tmp.mp3"), if older than a day.
    /// </summary>
    public void SweepWorkFiles()
    {
        try
        {
            if (!Directory.Exists(Folder)) return;
            foreach (var path in Directory.EnumerateFiles(Folder, ".*"))
            {
                string name = Path.GetFileName(path);
                if (!name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".tmp.mp3", StringComparison.OrdinalIgnoreCase)) continue;
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < TimeSpan.FromDays(1)) continue;
                try { File.Delete(path); _log.Write($"Removed a left-over work file: {name}."); } catch { }
            }
        }
        catch { }
    }

    /// <summary>Length in seconds (from the size; the recording in progress so far).</summary>
    public double DurationOf(string path)
    {
        string name = Path.GetFileName(path);
        if (IsRecordingNow(name)) return _engine.GetStatus().ElapsedSec;
        try { return EstimateDuration(path, new FileInfo(path).Length); } catch { return 0; }
    }

    // --------------------------------------------------------------- helpers

    public bool IsRecordingNow(string name) =>
        string.Equals(name, RecordingNow, StringComparison.OrdinalIgnoreCase);

    private static bool IsAudio(string name) =>
        Extensions.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    /// <summary>A bare file name Windows will keep exactly as typed, or an error message.</summary>
    public static string? CheckPlainName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "No file name was given.";
        if (name.Contains('/') || name.Contains('\\') || name.Contains(':') || name.Contains(".."))
            return "A file name cannot contain \\ / : or two dots in a row.";
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return "A file name cannot contain any of these: \\ / : * ? \" < > |";
        if (name != name.Trim() || name.EndsWith('.'))
            return "A file name cannot start or end with a space, or end with a dot.";
        if (name.StartsWith('.')) return "A file name cannot start with a dot.";
        string stem = Path.GetFileNameWithoutExtension(name);
        int dot = stem.IndexOf('.');
        string device = (dot >= 0 ? stem[..dot] : stem).Trim();
        if (ReservedNames.Contains(device, StringComparer.OrdinalIgnoreCase))
            return $"\"{device}\" is a name Windows keeps for itself. Choose a different name.";
        return null;
    }

    private static string PlainIo(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "Windows did not allow it.",
        FileNotFoundException => "the file is no longer there.",
        IOException io when (io.HResult & 0xFFFF) is 32 or 33 => "another program is using the file. Try again in a moment.",
        _ => ex.Message,
    };
}
