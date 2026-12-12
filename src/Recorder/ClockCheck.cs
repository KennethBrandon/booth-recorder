using System.Diagnostics;
using System.Globalization;

namespace SoundRecorder;

/// <summary>
/// Asks Windows whether the clock is being kept right from the internet
/// (w32tm /query /status, which works for the service's LocalSystem account).
/// Never changes any Windows time setting.
///
/// After every restart Windows forgets when it last checked the clock and
/// can take a long while to check again, although the clock itself kept
/// running correctly. So the recorder remembers the last good check in a
/// small file, only warns once a whole day has passed without one, and
/// meanwhile asks Windows to check now (w32tm /resync), which is the same as
/// pressing "Sync now" in Settings.
/// </summary>
public sealed class ClockCheck
{
    /// <summary>Windows normally re-checks every few hours; a day without a check is worth a warning.</summary>
    private static readonly TimeSpan MaxSinceSync = TimeSpan.FromHours(24);

    /// <summary>After a restart Windows takes a little while to check the clock; do not warn before then.</summary>
    private static readonly TimeSpan BootGrace = TimeSpan.FromMinutes(30);

    private readonly ActivityLog _log;
    private readonly string _rememberPath;
    private string? _lastLogged = "";

    public ClockCheck(ActivityLog log, RecorderOptions options)
    {
        _log = log;
        _rememberPath = Path.Combine(options.DataDir, "clock-last-sync.txt");
    }

    /// <summary>Null when all is well, otherwise a plain warning for the page.</summary>
    public string? Warning { get; private set; }

    /// <summary>When Windows last set the clock from the internet, if known.</summary>
    public DateTime? LastSync { get; private set; }

    public void Run()
    {
        string? warning;
        try
        {
            var now = DateTime.Now;
            var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
            warning = Evaluate(W32tm("/query /status"), now, uptime, out var last);
            if (last != null)
            {
                Remember(last.Value);
            }
            else
            {
                // Windows has not checked since it started. Ask it to, and
                // go by the last check the recorder remembers.
                if (uptime > TimeSpan.FromMinutes(2))
                {
                    try
                    {
                        W32tm("/resync /nowait");
                        // Windows needs up to about 20 s to answer. This runs
                        // on its own background task, so waiting is harmless.
                        for (int i = 0; i < 6 && last == null; i++)
                        {
                            Thread.Sleep(5000);
                            warning = Evaluate(W32tm("/query /status"), DateTime.Now, uptime, out last);
                        }
                    }
                    catch { }
                }
                if (last != null)
                {
                    Remember(last.Value);
                }
                else
                {
                    last = Remembered();
                    if (warning != null && UseRemembered(last, now)) warning = null;
                }
            }
            LastSync = last;
        }
        catch (Exception ex)
        {
            warning = "The recorder could not check whether the clock is right (" + ex.Message + ").";
        }

        Warning = warning;
        if (warning != _lastLogged)
        {
            _log.Write(warning == null
                ? $"Clock check: Windows is keeping the clock right from the internet (last checked {LastSync:yyyy-MM-dd HH:mm})."
                : "PROBLEM: " + warning);
            _lastLogged = warning;
        }
    }

    /// <summary>
    /// A remembered check from before the restart is good enough while it is
    /// less than a day old (and not in the future, which would mean the clock
    /// has jumped backwards).
    /// </summary>
    public static bool UseRemembered(DateTime? remembered, DateTime now) =>
        remembered is { } r && r <= now.AddMinutes(5) && now - r <= MaxSinceSync;

    private void Remember(DateTime when)
    {
        try { File.WriteAllText(_rememberPath, when.ToString("o", CultureInfo.InvariantCulture)); } catch { }
    }

    private DateTime? Remembered()
    {
        try
        {
            if (File.Exists(_rememberPath) &&
                DateTime.TryParse(File.ReadAllText(_rememberPath).Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when))
                return when;
        }
        catch { }
        return null;
    }

    private static string W32tm(string arguments)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "w32tm.exe"), arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("w32tm did not start");
        var output = p.StandardOutput.ReadToEndAsync();
        if (!p.WaitForExit(15000))
        {
            try { p.Kill(); } catch { }
            throw new TimeoutException("w32tm did not answer");
        }
        return output.Result;
    }

    /// <summary>The decision, separate from running w32tm so it can be checked.</summary>
    public static string? Evaluate(string output, DateTime now, TimeSpan uptime, out DateTime? lastSync)
    {
        lastSync = null;
        string? source = null, last = null;
        foreach (var raw in output.Split('\n'))
        {
            string line = raw.Trim();
            int colon = line.IndexOf(':');
            if (colon < 0) continue;
            string key = line[..colon].Trim(), value = line[(colon + 1)..].Trim();
            if (key.Equals("Source", StringComparison.OrdinalIgnoreCase)) source = value;
            else if (key.Equals("Last Successful Sync Time", StringComparison.OrdinalIgnoreCase)) last = value;
        }

        bool booting = uptime < BootGrace;
        if (source == null && last == null)
            return booting ? null : "The recorder could not tell whether Windows is setting the clock from the internet. Scheduled recordings depend on the clock being right.";

        if (source != null && (source.Contains("Local CMOS Clock", StringComparison.OrdinalIgnoreCase) ||
                               source.Contains("Free-running", StringComparison.OrdinalIgnoreCase)))
            return booting ? null : "Windows is not setting the clock from the internet, so scheduled recordings could start at the wrong time. Check the network connection.";

        if (last != null && TryParse(last, out var when))
        {
            lastSync = when;
            if (now - when > MaxSinceSync)
                return $"The clock has not been checked against the internet since {when:yyyy-MM-dd HH:mm}, so scheduled recordings could start at the wrong time. Check the network connection.";
            return null;
        }

        return booting ? null : "The clock has not been checked against the internet since Windows started, so scheduled recordings could start at the wrong time. Check the network connection.";
    }

    private static bool TryParse(string s, out DateTime when)
    {
        foreach (var culture in new[] { new CultureInfo("en-US"), CultureInfo.CurrentCulture, CultureInfo.InvariantCulture })
            if (DateTime.TryParse(s, culture, DateTimeStyles.AssumeLocal, out when)) return true;
        when = default;
        return false;
    }
}
