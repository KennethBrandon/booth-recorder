using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SoundRecorder;

// ---------------------------------------------------------------------------
// Who may use the recorder page.
//
// The booth PC itself (a connection from the loopback address) needs no
// password, so the booth screen always opens by itself and recording at the
// booth never depends on a password. Every other device must sign in.
//
// The page is plain HTTP. That is acceptable ONLY because other devices reach
// it through Tailscale, which encrypts the traffic end to end, and the
// Windows firewall rule (scripts\open-to-tailscale.ps1) lets port 8080 in from
// Tailscale addresses and nothing else. Never open this port to the internet
// or the local network as it is, and never put it behind "tailscale serve"
// or "funnel" (those proxy from 127.0.0.1, which would look like the booth).
// ---------------------------------------------------------------------------

/// <summary>
/// The password (a salted PBKDF2 hash in password.json), the signed-in
/// sessions (hashes of the cookie tokens in sessions.json), and the slow-down
/// after wrong passwords. Both files live in the data folder and are written
/// atomically.
/// </summary>
public sealed class Access
{
    public const int MinLength = 8;
    public const int MaxLength = 128;
    private const int Iterations = 600_000;            // PBKDF2-SHA256, OWASP 2023 figure
    private static readonly TimeSpan StayLength = TimeSpan.FromDays(30);
    private static readonly TimeSpan BrowserSessionLength = TimeSpan.FromHours(12);
    private const int FreeTries = 5;                    // wrong passwords in a row before a pause
    private static readonly TimeSpan MaxPause = TimeSpan.FromMinutes(15);

    private readonly object _gate = new();
    private readonly ActivityLog _log;
    private readonly string _passwordPath, _sessionsPath;
    private readonly IPAddress? _testRemote;
    private readonly SemaphoreSlim _hashing = new(1, 1); // one PBKDF2 at a time: guessing can never load more than one core

    private PasswordFile? _password;
    private Dictionary<string, SessionEntry> _sessions = new(StringComparer.Ordinal);
    private int _wrongInARow;
    private DateTime _pausedUntilUtc;

    public Access(RecorderOptions opt, ActivityLog log)
    {
        _log = log;
        _passwordPath = Path.Combine(opt.DataDir, "password.json");
        _sessionsPath = Path.Combine(opt.DataDir, "sessions.json");
        CookieName = "recorder-session-" + Port(opt.Url);
        // Testing only: connections from this loopback address are treated as
        // another device. It can only make the recorder stricter, never looser.
        if (!string.IsNullOrWhiteSpace(opt.RemoteTestAddress)) _testRemote = IPAddress.Parse(opt.RemoteTestAddress);
        Load();
    }

    public string CookieName { get; }
    public bool PasswordSet { get { lock (_gate) return _password != null; } }

    /// <summary>Raised once, after a password has been set for the first time.</summary>
    public event Action? PasswordFirstSet;

    public static int Port(string url) => new Uri(url.Replace("*", "localhost").Replace("+", "localhost")).Port;

    // ------------------------------------------------------------ who is asking

    /// <summary>
    /// True for the booth PC itself: the real connection comes from a loopback
    /// address (never judged from a header such as X-Forwarded-For) and the
    /// address typed in the browser is a loopback name. The second check stops
    /// a web page on the booth PC from reaching the recorder through a
    /// look-alike name ("DNS rebinding").
    /// </summary>
    public bool IsBooth(HttpContext ctx)
    {
        var ip = ctx.Connection.RemoteIpAddress;
        if (ip == null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (!IPAddress.IsLoopback(ip)) return false;
        if (_testRemote != null && ip.Equals(_testRemote)) return false;
        string host = ctx.Request.Host.Host.Trim('[', ']');
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1" || host == "::1";
    }

    /// <summary>The booth, or a device with a valid session cookie.</summary>
    public bool Allowed(HttpContext ctx) => IsBooth(ctx) || SessionOf(ctx) != null;

    /// <summary>The hash of this request's session token if it is still valid, else null.</summary>
    public string? SessionOf(HttpContext ctx)
    {
        string? token = ctx.Request.Cookies[CookieName];
        if (string.IsNullOrEmpty(token) || token.Length > 100) return null;
        string hash = HashToken(token);
        return StillValid(hash) ? hash : null;
    }

    public bool StillValid(string tokenHash)
    {
        lock (_gate)
            return _sessions.TryGetValue(tokenHash, out var s) && s.ExpiresUtc > DateTime.UtcNow;
    }

    public static string Describe(HttpContext ctx)
    {
        var ip = ctx.Connection.RemoteIpAddress;
        if (ip != null && ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        return ip?.ToString() ?? "an unknown address";
    }

    // ------------------------------------------------------------ signing in

    public sealed record SignInResult(int Status, string? Error, string? Token, DateTime? CookieExpiresUtc);

    public async Task<SignInResult> SignInAsync(string? password, bool stay, string from)
    {
        PasswordFile? pw;
        lock (_gate)
        {
            pw = _password;
            if (pw == null)
                return new(409, "No password has been set yet. It is set at the booth PC, in Settings.", null, null);
            var wait = _pausedUntilUtc - DateTime.UtcNow;
            if (wait > TimeSpan.Zero)
                return new(429, $"Too many wrong passwords. Try again in {Plural(wait)}.", null, null);
        }

        bool ok = false;
        if (!string.IsNullOrEmpty(password) && password.Length <= MaxLength)
        {
            await _hashing.WaitAsync();
            try { ok = Verify(password, pw); }
            finally { _hashing.Release(); }
        }

        if (!ok)
        {
            await Task.Delay(1000); // every wrong try costs a second
            string? pauseNote = null;
            int count;
            lock (_gate)
            {
                count = ++_wrongInARow;
                if (count >= FreeTries)
                {
                    var pause = TimeSpan.FromMinutes(Math.Pow(2, Math.Min(count - FreeTries, 4)));
                    if (pause > MaxPause) pause = MaxPause;
                    _pausedUntilUtc = DateTime.UtcNow + pause;
                    pauseNote = Plural(pause);
                }
            }
            _log.Write($"Wrong password typed on the recorder page from {from} ({count} wrong in a row).");
            if (pauseNote != null)
            {
                _log.Write($"Signing in from other devices is paused for {pauseNote} after {count} wrong passwords in a row. The booth screen is not affected.");
                return new(429, $"Wrong password. Too many wrong passwords: try again in {pauseNote}.", null, null);
            }
            return new(401, "Wrong password. Please try again.", null, null);
        }

        string token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var now = DateTime.UtcNow;
        var expires = now + (stay ? StayLength : BrowserSessionLength);
        lock (_gate)
        {
            _wrongInARow = 0;
            _pausedUntilUtc = default;
            _sessions[HashToken(token)] = new SessionEntry(now, expires, stay, from);
            SaveSessions();
        }
        _log.Write($"Signed in to the recorder page from {from}" + (stay ? " (stays signed in for 30 days)." : "."));
        return new(200, null, token, stay ? expires : null);
    }

    public void SignOut(HttpContext ctx)
    {
        string? hash = SessionOf(ctx);
        if (hash == null) return;
        lock (_gate)
        {
            if (_sessions.Remove(hash)) SaveSessions();
        }
        _log.Write($"Signed out of the recorder page on {Describe(ctx)}.");
    }

    // ------------------------------------------------------------ the password

    /// <summary>Set or change the password (the caller has checked this is the booth). Returns an error or null.</summary>
    public async Task<string?> SetPasswordAsync(string? password)
    {
        password ??= "";
        if (password.Length < MinLength) return $"The password must be at least {MinLength} characters long.";
        if (password.Length > MaxLength) return $"The password can be at most {MaxLength} characters long.";
        if (password.Trim().Length == 0) return "The password cannot be only spaces.";

        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] hash;
        await _hashing.WaitAsync();
        try { hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32); }
        finally { _hashing.Release(); }

        var file = new PasswordFile(1, "PBKDF2-SHA256", Iterations, Convert.ToBase64String(salt), Convert.ToBase64String(hash), DateTime.UtcNow);
        bool first;
        int signedOut;
        lock (_gate)
        {
            try { AtomicFile.Write(_passwordPath, JsonSerializer.SerializeToUtf8Bytes(file)); }
            catch (Exception ex) { return "The password could not be saved: " + ex.Message; }
            first = _password == null;
            _password = file;
            signedOut = _sessions.Count;
            _sessions.Clear();
            SaveSessions();
            _wrongInARow = 0;
            _pausedUntilUtc = default;
        }

        if (first)
        {
            _log.Write("A password was set for the recorder page. Other devices on the private network (Tailscale) can now open it after signing in.");
            PasswordFirstSet?.Invoke();
        }
        else
        {
            _log.Write("The recorder page password was changed. " +
                (signedOut == 0 ? "No other device was signed in." : $"Every other device was signed out ({signedOut})."));
        }
        return null;
    }

    private static bool Verify(string password, PasswordFile pw)
    {
        try
        {
            byte[] salt = Convert.FromBase64String(pw.Salt);
            byte[] want = Convert.FromBase64String(pw.Hash);
            byte[] got = Rfc2898DeriveBytes.Pbkdf2(password, salt, pw.Iterations, HashAlgorithmName.SHA256, want.Length);
            return CryptographicOperations.FixedTimeEquals(got, want);
        }
        catch { return false; }
    }

    // ------------------------------------------------------------ files

    private void Load()
    {
        try
        {
            if (File.Exists(_passwordPath))
            {
                var pw = JsonSerializer.Deserialize<PasswordFile>(File.ReadAllText(_passwordPath));
                if (pw != null && pw.Iterations >= 100_000 && pw.Salt.Length > 0 && pw.Hash.Length > 0) _password = pw;
                else _log.Write("PROBLEM: the saved page password could not be understood. Other devices cannot sign in until a new one is set at the booth PC.");
            }
        }
        catch (Exception ex)
        {
            _log.Write("PROBLEM: the saved page password could not be read (" + ex.Message + "). Other devices cannot sign in until a new one is set at the booth PC.");
        }

        try
        {
            if (_password != null && File.Exists(_sessionsPath))
            {
                var list = JsonSerializer.Deserialize<Dictionary<string, SessionEntry>>(File.ReadAllText(_sessionsPath));
                var now = DateTime.UtcNow;
                if (list != null)
                    foreach (var (k, v) in list)
                        if (v.ExpiresUtc > now) _sessions[k] = v;
            }
        }
        catch (Exception ex)
        {
            // Losing the sessions only means signing in again.
            _log.Write("The list of signed-in devices could not be read (" + ex.Message + "). Other devices will need to sign in again.");
        }
    }

    /// <summary>Call inside the lock. Drops expired sessions and saves the rest.</summary>
    private void SaveSessions()
    {
        var now = DateTime.UtcNow;
        foreach (var k in _sessions.Where(p => p.Value.ExpiresUtc <= now).Select(p => p.Key).ToList()) _sessions.Remove(k);
        try { AtomicFile.Write(_sessionsPath, JsonSerializer.SerializeToUtf8Bytes(_sessions)); }
        catch (Exception ex) { _log.Write("The list of signed-in devices could not be saved (" + ex.Message + ")."); }
    }

    private static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string Plural(TimeSpan t)
    {
        if (t.TotalSeconds < 60) { int s = Math.Max(1, (int)Math.Ceiling(t.TotalSeconds)); return s == 1 ? "1 second" : $"{s} seconds"; }
        int m = (int)Math.Ceiling(t.TotalMinutes);
        return m == 1 ? "1 minute" : $"{m} minutes";
    }

    private sealed record PasswordFile(int Version, string Algorithm, int Iterations, string Salt, string Hash, DateTime SetUtc);
    private sealed record SessionEntry(DateTime CreatedUtc, DateTime ExpiresUtc, bool Stay, string From);
}

/// <summary>Write a whole file or nothing: write a temporary file, flush it to disk, then swap it in.</summary>
public static class AtomicFile
{
    public static void Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        using (var f = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            f.Write(bytes, 0, bytes.Length);
            f.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }
}

/// <summary>
/// Where Kestrel listens, as a configuration it reloads when it changes.
/// Without a password: the loopback address only (RecorderOptions.Url).
/// With one: every address (RecorderOptions.OpenUrl), so Tailscale works even
/// if it comes up after the service; the Windows firewall rule decides which
/// devices can actually reach the port.
/// </summary>
public sealed class ListenConfig : ConfigurationProvider
{
    private readonly string _local, _open;
    private bool _isOpen;

    public ListenConfig(string localUrl, string openUrl, bool open)
    {
        _local = localUrl;
        _open = openUrl;
        _isOpen = open;
    }

    public bool IsOpen => _isOpen;
    public string CurrentUrl => _isOpen ? _open : _local;

    public override void Load() => Data["Endpoints:Web:Url"] = CurrentUrl;

    public void Open()
    {
        if (_isOpen) return;
        _isOpen = true;
        Load();
        OnReload(); // Kestrel unbinds the loopback address and binds every address
    }
}
