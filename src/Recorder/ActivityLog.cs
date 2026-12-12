namespace SoundRecorder;

/// <summary>
/// The plain-text log the sound team can read: one line per event, local time first.
/// </summary>
public sealed class ActivityLog
{
    private readonly object _gate = new();
    private readonly string _path;

    public ActivityLog(RecorderOptions options)
    {
        Directory.CreateDirectory(options.DataDir);
        _path = Path.Combine(options.DataDir, "recorder-log.txt");
    }

    public string FilePath => _path;

    public void Write(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}";
        lock (_gate)
        {
            try
            {
                File.AppendAllText(_path, line + Environment.NewLine);
            }
            catch
            {
                // Logging must never take the recorder down.
            }
        }
        Console.WriteLine(line);
    }
}
