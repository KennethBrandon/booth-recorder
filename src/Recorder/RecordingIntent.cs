using System.Text;
using System.Text.Json;

namespace SoundRecorder;

/// <summary>
/// "Somebody pressed Record and has not pressed Stop yet." Kept in a small
/// file so that a crash, power cut or Windows restart mid-recording can be
/// noticed at the next start and the recording carried on in a new file.
/// This is about manual recordings only: scheduled slots will not need it,
/// because the scheduler works out from the clock whether to be recording.
/// </summary>
public sealed record RecordingIntent(string Reason, DateTimeOffset StartedAt);

/// <summary>Reads and writes recording-state.json in the data folder.</summary>
public sealed class RecordingIntentFile
{
    private readonly string _path;
    private readonly string _tempPath;

    public RecordingIntentFile(RecorderOptions options)
    {
        _path = Path.Combine(options.DataDir, "recording-state.json");
        _tempPath = _path + ".tmp";
    }

    public string FileName => Path.GetFileName(_path);

    /// <summary>
    /// The saved intent, or null if there is none. A missing, empty or damaged
    /// file means "not recording" and never throws. <paramref name="damaged"/>
    /// is true when a file was there but could not be understood.
    /// </summary>
    public RecordingIntent? Load(out bool damaged)
    {
        damaged = false;
        try
        {
            if (!File.Exists(_path)) return null;
            var intent = JsonSerializer.Deserialize<RecordingIntent>(File.ReadAllText(_path));
            if (intent != null && !string.IsNullOrWhiteSpace(intent.Reason) && intent.StartedAt != default)
                return intent;
        }
        catch
        {
        }

        // Unreadable: put it out of the way so it is not reported at every start.
        damaged = true;
        try { File.Delete(_path); } catch { }
        return null;
    }

    /// <summary>
    /// Save the intent. The new contents go to a temporary file that is forced
    /// to disk and then swapped in, so a power cut leaves either the old file
    /// or the new one, never half of one.
    /// </summary>
    public void Save(RecordingIntent intent)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(intent));
        using (var f = new FileStream(_tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            f.Write(bytes, 0, bytes.Length);
            f.Flush(flushToDisk: true);
        }
        File.Move(_tempPath, _path, overwrite: true);
    }

    /// <summary>Forget the intent. Throws if the file is there but cannot be removed.</summary>
    public void Clear()
    {
        try { File.Delete(_tempPath); } catch { }
        File.Delete(_path);
    }
}
