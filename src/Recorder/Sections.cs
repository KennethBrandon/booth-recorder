using System.Security.Cryptography;
using System.Text.Json;

namespace SoundRecorder;

/// <summary>
/// A part of the master with its own start and end (seconds into the master),
/// as the page edits it. Sections need not touch each other or cover the
/// whole master. End is empty while only the start has been marked.
/// </summary>
public sealed class SectionEntry
{
    public double Start { get; set; }
    public double? End { get; set; }
    public string Name { get; set; } = "";
    public bool Save { get; set; }
}

/// <summary>A section that was saved as its own file.</summary>
public sealed class SavedSection
{
    public string Name { get; set; } = "";
    public string File { get; set; } = "";
    public double Start { get; set; }
    public double End { get; set; }
    public string SavedAt { get; set; } = "";
}

/// <summary>What is remembered beside a master recording.</summary>
public sealed class SectionMarks
{
    /// <summary>2: sections with their own start and end. Files without it come
    /// from the first test version (marks between sections) and are not used.</summary>
    public int Version { get; set; }
    public List<SectionEntry> Sections { get; set; } = new();
    public List<SavedSection> Saved { get; set; } = new();
}

/// <summary>
/// The small files that remember a master's marks and section names:
/// ".&lt;master name&gt;.sections.json" beside the master in the recordings
/// folder, marked hidden. The dot keeps them out of the Files list (and
/// Windows hides them), being beside the master means a copy of the folder
/// keeps them, and the name makes them easy to move when the master is
/// renamed from the page.
/// </summary>
public sealed class SectionMarksStore
{
    private const string Suffix = ".sections.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly RecorderOptions _opt;
    private readonly Dictionary<string, (DateTime Written, SectionMarks Marks)> _cache = new(StringComparer.OrdinalIgnoreCase);

    public SectionMarksStore(RecorderOptions opt) => _opt = opt;

    private string Folder => Path.GetFullPath(_opt.RecordingsDir);

    public string PathFor(string master) => Path.Combine(Folder, "." + master + Suffix);

    public SectionMarks? Load(string master)
    {
        string path = PathFor(master);
        try
        {
            if (!File.Exists(path)) return null;
            var written = File.GetLastWriteTimeUtc(path);
            lock (_cache)
                if (_cache.TryGetValue(path, out var c) && c.Written == written) return c.Marks;
            var marks = JsonSerializer.Deserialize<SectionMarks>(File.ReadAllText(path), Json);
            if (marks == null) return null;
            marks.Saved ??= new();
            // An older layout keeps what was saved but not its sections, which meant something else.
            if (marks.Version < 2 || marks.Sections == null) { marks.Sections = new(); marks.Version = 2; }
            lock (_cache) _cache[path] = (written, marks);
            return marks;
        }
        catch
        {
            return null; // damaged: the page starts with no marks rather than failing
        }
    }

    public void Save(string master, SectionMarks marks)
    {
        string path = PathFor(master);
        string temp = path + "." + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)) + ".tmp";
        marks.Version = 2;
        File.WriteAllText(temp, JsonSerializer.Serialize(marks, Json));
        try
        {
            if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal);
            File.Move(temp, path, overwrite: true);
            File.SetAttributes(path, FileAttributes.Hidden);
        }
        catch
        {
            try { File.Delete(temp); } catch { }
            throw;
        }
        lock (_cache) _cache.Remove(path);
    }

    public void Move(string oldMaster, string newMaster)
    {
        string from = PathFor(oldMaster), to = PathFor(newMaster);
        if (!File.Exists(from)) return;
        if (File.Exists(to)) { File.SetAttributes(to, FileAttributes.Normal); File.Delete(to); }
        File.Move(from, to);
        lock (_cache) { _cache.Remove(from); _cache.Remove(to); }
    }

    public void Delete(string master)
    {
        string path = PathFor(master);
        if (!File.Exists(path)) return;
        File.SetAttributes(path, FileAttributes.Normal);
        File.Delete(path);
        lock (_cache) _cache.Remove(path);
    }

    /// <summary>Every master that has a marks file, with its marks.</summary>
    public Dictionary<string, SectionMarks> All()
    {
        var result = new Dictionary<string, SectionMarks>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(Folder)) return result;
        foreach (var path in Directory.EnumerateFiles(Folder, ".*" + Suffix))
        {
            string file = Path.GetFileName(path);
            string master = file[1..^Suffix.Length];
            var marks = Load(master);
            if (marks != null) result[master] = marks;
        }
        return result;
    }
}

/// <summary>A request from the page: marks, names and ticks (and for saving, files it may replace).</summary>
public sealed record SectionsRequest(List<SectionEntry>? Sections, List<string>? Replace);

/// <summary>
/// Marks and named sections of a master recording, and saving ticked
/// sections as their own files with <see cref="Mp3Cutter"/>. The master is
/// only ever read. Every refusal is a plain English sentence.
/// </summary>
public sealed class RecordingSections
{
    public const int MaxSections = 40;
    public const int MaxSectionName = 40;

    private readonly RecordingFiles _files;
    private readonly SectionMarksStore _store;
    private readonly ActivityLog _log;

    public RecordingSections(RecordingFiles files, SectionMarksStore store, ActivityLog log)
    {
        _files = files;
        _store = store;
        _log = log;
    }

    /// <summary>What the Sections screen shows for one master.</summary>
    public object View(string master, SectionMarks marks, double duration)
    {
        string folder = Path.GetDirectoryName(_store.PathFor(master))!;
        var names = FinalNames(marks.Sections);
        return new
        {
            master,
            durationSec = Math.Round(duration, 3),
            recording = _files.IsRecordingNow(master),
            sections = marks.Sections.Select((s, i) => new
            {
                start = s.Start,
                end = s.End,
                name = s.Name,
                save = s.Save,
                fileName = names[i] == null ? null : FileNameFor(master, names[i]!),
            }),
            saved = marks.Saved.Select(s => new
            {
                s.Name, s.File, s.Start, s.End, s.SavedAt,
                exists = File.Exists(Path.Combine(folder, s.File)),
            }),
        };
    }

    // ------------------------------------------------------------------ read

    public (string? Error, object? View) Get(string? master)
    {
        string? error = CheckMaster(master, out string path, forChange: false);
        if (error != null) return (error, null);
        var marks = _store.Load(master!) ?? new SectionMarks();
        return (null, View(master!, marks, _files.DurationOf(path)));
    }

    // ---------------------------------------------------- remember marks only

    public (string? Error, object? View) Remember(string? master, SectionsRequest? req)
    {
        lock (_files.Gate)
        {
            string? error = CheckMaster(master, out string path, forChange: true);
            if (error != null) return (error, null);
            double duration = _files.DurationOf(path);
            var stored = _store.Load(master!) ?? new SectionMarks();
            error = Validate(master!, req, duration, forSaving: false, out var marks);
            if (error != null) return (error, null);
            marks.Saved = stored.Saved;
            try { _store.Save(master!, marks); }
            catch (Exception ex)
            {
                _log.Write($"PROBLEM: could not save the marks for {master}: {ex.Message}");
                return ("The marks could not be saved. Please try again.", null);
            }
            return (null, View(master!, marks, duration));
        }
    }

    // ------------------------------------------------------- save as files

    public sealed record SaveOutcome(int Status, string Message, List<string> Saved, List<string> Conflicts, object? View);

    /// <summary>
    /// Saves every ticked section as its own file. Sections already saved with
    /// the same start and end are left alone. A section whose file exists from
    /// an earlier save with different marks is only replaced if the page lists
    /// it in Replace (after asking); a file of the same name that this master
    /// did not make is never replaced.
    /// </summary>
    public SaveOutcome SaveSections(string? master, SectionsRequest? req)
    {
        var saved = new List<string>();
        lock (_files.Gate)
        {
            string? error = CheckMaster(master, out string path, forChange: true);
            if (error != null) return new(400, error, saved, new(), null);
            if (!path.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
                return new(400, "Sections can only be saved from MP3 recordings.", saved, new(), null);

            Mp3Info info;
            try { info = Mp3Cutter.Analyze(path); }
            catch (Mp3CutException ex) { return new(400, ex.Message, saved, new(), null); }

            var stored = _store.Load(master!) ?? new SectionMarks();
            error = Validate(master!, req, info.DurationSeconds, forSaving: true, out var marks);
            if (error != null) return new(400, error, saved, new(), null);
            marks.Saved = stored.Saved;

            // Remember the marks and names whatever happens next.
            try { _store.Save(master!, marks); }
            catch (Exception ex)
            {
                _log.Write($"PROBLEM: could not save the marks for {master}: {ex.Message}");
                return new(500, "The marks could not be saved, so nothing was cut. Please try again.", saved, new(), null);
            }

            var names = FinalNames(marks.Sections);
            var bounds = marks.Sections.Select(s => (s.Start, End: Math.Min(s.End ?? 0, info.DurationSeconds))).ToList();
            var replace = new HashSet<string>(req?.Replace ?? new(), StringComparer.OrdinalIgnoreCase);
            string folder = Path.GetDirectoryName(path)!;
            var plan = new List<(int Index, string File, bool Replacing)>();
            var conflicts = new List<string>();
            var unchanged = new List<string>();

            for (int i = 0; i < marks.Sections.Count; i++)
            {
                if (!marks.Sections[i].Save) continue;
                string file = FileNameFor(master!, names[i]!);
                string target = Path.Combine(folder, file);
                var earlier = marks.Saved.FirstOrDefault(s => string.Equals(s.File, file, StringComparison.OrdinalIgnoreCase));
                bool exists = File.Exists(target) || Directory.Exists(target);
                if (!exists) { plan.Add((i, file, false)); continue; }
                if (earlier == null)
                    return new(400, $"There is already a file called \"{file}\" that was not saved from this recording. " +
                        "Rename that file, or give the section a different name. Nothing was saved.", saved, new(), View(master!, marks, info.DurationSeconds));
                if (SameFrames(info, earlier.Start, bounds[i].Start) && SameFrames(info, earlier.End, bounds[i].End))
                {
                    unchanged.Add(file);
                    continue;
                }
                if (!replace.Contains(file)) conflicts.Add(file);
                plan.Add((i, file, true));
            }

            if (conflicts.Count > 0)
            {
                string list = string.Join(", ", conflicts.Select(c => "\"" + c + "\""));
                return new(409, (conflicts.Count == 1 ? $"{list} was saved before with different marks. " : $"{list} were saved before with different marks. ") +
                    "Saving again replaces the old file. Nothing was saved yet.", saved, conflicts, View(master!, marks, info.DurationSeconds));
            }
            if (plan.Count == 0)
            {
                string msg = unchanged.Count > 0
                    ? "Nothing to do: the ticked sections are already saved with these marks."
                    : "Tick at least one section to save.";
                return new(unchanged.Count > 0 ? 200 : 400, msg, saved, new(), View(master!, marks, info.DurationSeconds));
            }

            // Cut, one section at a time, at a lower priority than the recorder.
            string? failure = null;
            RunLowPriority(() =>
            {
                foreach (var (i, file, replacing) in plan)
                {
                    string target = Path.Combine(folder, file);
                    var (start, end) = bounds[i];
                    string dest = replacing
                        ? Path.Combine(folder, $".{Path.GetFileNameWithoutExtension(file)}.{Convert.ToHexString(RandomNumberGenerator.GetBytes(4))}.tmp.mp3")
                        : target;
                    var result = Mp3Cutter.Trim(path, start, end, dest, info);
                    if (result.Ok && replacing)
                    {
                        try { File.Move(dest, target, overwrite: true); }
                        catch (Exception ex)
                        {
                            try { File.Delete(dest); } catch { }
                            result = Mp3CutResult.Fail($"The old \"{file}\" could not be replaced: {PlainIo(ex)}", ex.ToString());
                        }
                    }
                    if (!result.Ok)
                    {
                        failure = $"Section \"{names[i]}\" could not be saved: {result.Message}";
                        _log.Write($"PROBLEM: could not save section {file} from {master}: {result.Message}" +
                                   (result.Detail != null ? " (" + FirstLine(result.Detail) + ")" : ""));
                        return;
                    }
                    var piece = result.Files[0];
                    marks.Saved.RemoveAll(s => string.Equals(s.File, file, StringComparison.OrdinalIgnoreCase));
                    marks.Saved.Add(new SavedSection
                    {
                        Name = names[i]!, File = file, Start = Math.Round(piece.SourceStartSeconds, 3),
                        End = Math.Round(piece.SourceStartSeconds + piece.AudioSeconds, 3),
                        SavedAt = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
                    });
                    saved.Add(file);
                    _log.Write($"Section {(replacing ? "saved again (old file replaced)" : "saved")}: {file}, " +
                               $"{Clock(piece.SourceStartSeconds)} to {Clock(piece.SourceStartSeconds + piece.AudioSeconds)} of {master} " +
                               $"({Mp3Cutter.Describe(piece.AudioSeconds)}).");
                }
            });

            try { _store.Save(master!, marks); }
            catch (Exception ex) { _log.Write($"PROBLEM: could not update the marks file for {master}: {ex.Message}"); }

            var view = View(master!, marks, info.DurationSeconds);
            string done = saved.Count == 0 ? "" : saved.Count == 1 ? $"Saved \"{saved[0]}\". " : $"Saved {saved.Count} sections. ";
            if (failure != null) return new(500, done + failure, saved, new(), view);
            return new(200, done + "The full recording is unchanged.", saved, new(), view);
        }
    }

    // -------------------------------------------------------------- rules

    private string? CheckMaster(string? master, out string path, bool forChange)
    {
        string? error = _files.Resolve(master, out path);
        if (error != null) return error;
        string? owner = MasterOf(master!);
        if (owner != null)
            return $"This file is a section of \"{owner}\". To change its sections, open \"{owner}\" instead.";
        if (forChange && _files.IsRecordingNow(master!))
            return "This recording is still going. Sections can be marked and saved after it stops.";
        return null;
    }

    /// <summary>The master a file was saved from, or null if it is not a section.</summary>
    public string? MasterOf(string file)
    {
        foreach (var (master, marks) in _store.All())
            if (marks.Saved.Any(s => string.Equals(s.File, file, StringComparison.OrdinalIgnoreCase))
                && !string.Equals(master, file, StringComparison.OrdinalIgnoreCase))
                return master;
        return null;
    }

    private static string? Validate(string master, SectionsRequest? req, double duration, bool forSaving, out SectionMarks result)
    {
        result = new SectionMarks();
        var sections = (req?.Sections ?? new()).Where(s => s != null).ToList();
        if (sections.Count > MaxSections) return $"There can be at most {MaxSections} sections.";
        const double min = Mp3Cutter.MinimumPieceSeconds;
        // A stop a moment past the end (the page's idea of the length) means the end.
        double limit = duration > 0 ? duration + 0.5 : double.MaxValue;

        var clean = new List<SectionEntry>();
        foreach (var s in sections.OrderBy(s => s.Start))
        {
            int n = clean.Count + 1;
            if (!double.IsFinite(s.Start) || s.Start < 0 || s.Start > limit || (s.End is { } e0 && !double.IsFinite(e0)))
                return $"Section {n} has a start or end that is not a valid time.";
            double start = Math.Round(s.Start, 3);
            double? end = s.End is { } e ? Math.Round(Math.Min(e, duration > 0 ? duration : e), 3) : null;
            if (end != null && end.Value - start < min)
                return $"Section {n} is shorter than a second. Move its start or its end.";
            if (end == null && duration > 0 && duration - start < min)
                return $"Section {n} starts less than a second before the end of the recording.";
            // Sections may overlap or sit inside each other:
            // the whole event, the talk within it, a clip within the talk.
            // Each is cut from the master on its own, so nothing else depends on it.

            string name = System.Text.RegularExpressions.Regex.Replace(s.Name ?? "", @"\s+", " ").Trim();
            if (name.Length > MaxSectionName)
                return $"Section {n}'s name is too long: at most {MaxSectionName} characters.";
            if (name.Length > 0)
            {
                string? bad = RecordingFiles.CheckPlainName(name + ".mp3");
                if (bad != null) return $"Section {n}'s name cannot be used: {bad}";
            }
            if (forSaving && s.Save && name.Length == 0)
                return $"Section {n} is ticked but has no name. Choose a name, or untick it.";
            if (forSaving && s.Save && end == null)
                return $"Section {n} is ticked but has no end yet. Mark where it ends, or untick it.";
            if (forSaving && s.Save && end != null && start < 0.05 && duration - end.Value < 0.05)
                return $"Section {n} is the whole recording, which is already saved. Move its start or its end.";
            clean.Add(new SectionEntry { Start = start, End = end, Name = name, Save = s.Save });
        }

        var names = FinalNames(clean);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < clean.Count; i++)
        {
            if (names[i] == null) continue;
            if (!seen.Add(names[i]!))
                return $"Two sections would both be called \"{names[i]}\". Give one of them a different name.";
            string file = FileNameFor(master, names[i]!);
            if (string.Equals(file, master, StringComparison.OrdinalIgnoreCase))
                return $"Section {i + 1} would have the same name as the full recording. Choose a different name.";
        }

        result.Sections = clean;
        return null;
    }

    /// <summary>
    /// The names the files get: a name used by more than one section is
    /// numbered in order ("Song 1", "Song 2"). Sections without a name get null.
    /// </summary>
    public static List<string?> FinalNames(IReadOnlyList<SectionEntry> sections)
    {
        var counts = sections.Where(s => s.Name.Length > 0)
            .GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var used = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string?>();
        foreach (var s in sections)
        {
            if (s.Name.Length == 0) { result.Add(null); continue; }
            if (counts[s.Name] == 1) { result.Add(s.Name); continue; }
            used[s.Name] = used.GetValueOrDefault(s.Name) + 1;
            result.Add($"{s.Name} {used[s.Name]}");
        }
        return result;
    }

    public static string FileNameFor(string master, string sectionName) =>
        Path.GetFileNameWithoutExtension(master) + " - " + sectionName + ".mp3";

    private static bool SameFrames(Mp3Info info, double a, double b) => info.FrameAt(a) == info.FrameAt(b);

    private static void RunLowPriority(Action work)
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            try { work(); } catch (Exception ex) { error = ex; }
        }) { IsBackground = true, Name = "Saving sections", Priority = ThreadPriority.BelowNormal };
        t.Start();
        t.Join();
        if (error != null) throw new InvalidOperationException("Saving sections failed: " + error.Message, error);
    }

    private static string Clock(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Round(seconds));
        return $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}";
    }

    private static string FirstLine(string s) => s.Split('\n')[0].Trim();

    private static string PlainIo(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "Windows did not allow it.",
        IOException io when (io.HResult & 0xFFFF) is 32 or 33 => "another program is using the file. Try again in a moment.",
        _ => ex.Message,
    };
}
