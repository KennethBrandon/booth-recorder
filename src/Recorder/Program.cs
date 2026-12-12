using System.Net.WebSockets;
using System.Text.Json;
using SoundRecorder;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    // A Windows service starts in System32, so anchor everything to the exe folder.
    ContentRootPath = AppContext.BaseDirectory,
});

builder.Host.UseWindowsService(o => o.ServiceName = "SoundRecorder");

var options = new RecorderOptions();
builder.Configuration.GetSection("Recorder").Bind(options);
builder.Services.AddSingleton(options);

var activityLog = new ActivityLog(options);
builder.Services.AddSingleton(activityLog);
var access = new Access(options, activityLog);
builder.Services.AddSingleton(access);

// Where to listen: this PC only until a page password exists, then every
// address (the firewall rule lets in Tailscale devices only). Kestrel reloads
// this when the first password is set, so no restart is needed.
string openUrl = string.IsNullOrWhiteSpace(options.OpenUrl) ? $"http://*:{Access.Port(options.Url)}" : options.OpenUrl;
var listen = new ListenConfig(options.Url, openUrl, access.PasswordSet);
builder.WebHost.ConfigureKestrel(k => k.Configure(new ConfigurationRoot(new List<IConfigurationProvider> { listen }), reloadOnChange: true));
access.PasswordFirstSet += () => Task.Run(async () =>
{
    await Task.Delay(500); // let the answer to "set password" reach the browser first
    listen.Open();
    activityLog.Write($"The recorder page now answers on {openUrl} (the firewall decides which devices can reach it).");
});
builder.Services.AddSingleton<SettingsStore>();
builder.Services.AddSingleton<AudioEngine>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AudioEngine>());
// Registered after the engine, so at shutdown it stops first and the engine
// then closes the file.
builder.Services.AddSingleton<ScheduleStore>();
builder.Services.AddSingleton<ClockCheck>();
builder.Services.AddSingleton<Scheduler>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Scheduler>());
builder.Services.AddSingleton<Waveforms>();
builder.Services.AddSingleton<SectionMarksStore>();
builder.Services.AddSingleton<RecordingFiles>();
builder.Services.AddSingleton<RecordingSections>();

var app = builder.Build();

// Read the saved settings now, before anything can start a recording.
app.Services.GetRequiredService<SettingsStore>();
app.Services.GetRequiredService<ScheduleStore>();
app.Services.GetRequiredService<RecordingFiles>().SweepWorkFiles();
app.Services.GetRequiredService<Waveforms>(); // starts its worker, which tidies old overviews

// Every /api and /ws request: refuse other websites, then require the booth
// PC or a signed-in device. The page itself (HTML, icons) is open: it holds
// nothing, and shows the sign-in screen when /api answers 401.
app.Use(async (ctx, next) =>
{
    var path = ctx.Request.Path;
    if (!path.StartsWithSegments("/api") && !path.StartsWithSegments("/ws")) { await next(); return; }

    // Another website open in the same browser must not be able to use the
    // recorder. Browsers send Origin on cross-site requests and WebSockets;
    // it must name this very page. Changes also need a custom header, which
    // another website cannot add without this server agreeing (it never does).
    string? origin = ctx.Request.Headers.Origin;
    if (!string.IsNullOrEmpty(origin) &&
        !(Uri.TryCreate(origin, UriKind.Absolute, out var o) && string.Equals(o.Authority, ctx.Request.Host.Value, StringComparison.OrdinalIgnoreCase)))
    {
        ctx.Response.StatusCode = 403;
        await ctx.Response.WriteAsJsonAsync(new { error = "Refused: this request came from another website." });
        return;
    }
    if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method) && ctx.Request.Headers["X-Recorder"] != "1")
    {
        ctx.Response.StatusCode = 403;
        await ctx.Response.WriteAsJsonAsync(new { error = "Refused: please use the recorder page." });
        return;
    }

    if (path.StartsWithSegments("/api/auth") || access.Allowed(ctx)) { await next(); return; }
    ctx.Response.StatusCode = 401;
    await ctx.Response.WriteAsJsonAsync(new { error = "Please sign in." });
});

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseWebSockets();

// ---- Password and sign-in (the check above lets /api/auth through to these)

app.MapGet("/api/auth", (HttpContext ctx) => new
{
    booth = access.IsBooth(ctx),
    signedIn = access.SessionOf(ctx) != null,
    passwordSet = access.PasswordSet,
    openToNetwork = listen.IsOpen,
    minLength = Access.MinLength,
});

app.MapPost("/api/auth/signin", async (SignInRequest req, HttpContext ctx) =>
{
    if (access.IsBooth(ctx)) return Results.Ok(new { ok = true });
    var r = await access.SignInAsync(req?.Password, req?.Stay ?? true, Access.Describe(ctx));
    if (r.Token == null) return Results.Json(new { error = r.Error }, statusCode: r.Status);
    // HttpOnly: page scripts cannot read it. SameSite=Strict: other websites
    // cannot send it. Not "Secure": the page is plain HTTP, which is only
    // acceptable because Tailscale encrypts the connection.
    ctx.Response.Cookies.Append(access.CookieName, r.Token, new CookieOptions
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        Path = "/",
        Expires = r.CookieExpiresUtc,   // null: until the browser closes
        IsEssential = true,
    });
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/auth/signout", (HttpContext ctx) =>
{
    access.SignOut(ctx);
    ctx.Response.Cookies.Delete(access.CookieName, new CookieOptions { Path = "/", SameSite = SameSiteMode.Strict, HttpOnly = true });
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/auth/password", async (SignInRequest req, HttpContext ctx) =>
{
    if (!access.IsBooth(ctx))
        return Results.Json(new { error = "The password can only be set or changed at the booth PC." }, statusCode: 403);
    string? error = await access.SetPasswordAsync(req?.Password);
    return error == null ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error });
});

app.MapGet("/api/status", (AudioEngine engine) => engine.GetStatus());

app.MapGet("/api/settings", (SettingsStore settings) => settings.Current);

app.MapPut("/api/settings", (UserSettings wanted, SettingsStore settings) =>
{
    string? error = settings.Update(wanted);
    return error == null ? Results.Ok(settings.Current) : Results.BadRequest(new { error });
});

app.MapPost("/api/record/start", (AudioEngine engine) =>
{
    var (ok, message) = engine.StartRecording("manual");
    return ok ? Results.Ok(new { file = message }) : Results.BadRequest(new { error = message });
});

app.MapPost("/api/record/stop", (Scheduler scheduler) =>
{
    // Through the scheduler, so a Stop during a scheduled slot sticks.
    var (ok, message) = scheduler.StopPressed();
    return ok ? Results.Ok(new { file = message }) : Results.BadRequest(new { error = message });
});

app.MapGet("/api/schedule", (ScheduleStore store, Scheduler scheduler) =>
    new { slots = store.Slots, status = scheduler.Status });

app.MapPut("/api/schedule", (ScheduleFile wanted, ScheduleStore store, Scheduler scheduler) =>
{
    string? error = store.Update(wanted?.Slots, scheduler.TimeZone, DateTimeOffset.UtcNow);
    if (error != null) return Results.BadRequest(new { error });
    scheduler.Tick(DateTimeOffset.UtcNow); // show the new "next recording" straight away
    return Results.Ok(new { slots = store.Slots, status = scheduler.Status });
});

// The "+10 min" buttons: move the stop of the scheduled recording in progress later.
app.MapPost("/api/schedule/extend", (ExtendRequest wanted, Scheduler scheduler) =>
{
    var (ok, message) = scheduler.AddTime(wanted?.Minutes ?? 0);
    return ok ? Results.Ok(new { stopsAt = message, status = scheduler.Status }) : Results.BadRequest(new { error = message });
});

// ---- Recordings (the Files section of the page)

app.MapGet("/api/files", (RecordingFiles files) => files.List());

// Play (inline) or download (?download=1). Range requests let the player seek.
app.MapGet("/api/files/{name}", (string name, string? download, RecordingFiles files) =>
{
    string? error = files.Resolve(name, out string path);
    if (error != null) return Results.NotFound(new { error });
    FileStream stream;
    try { stream = files.OpenRead(path); }
    catch (Exception) { return Results.NotFound(new { error = $"\"{name}\" could not be opened. Try again in a moment." }); }
    return Results.Stream(stream, RecordingFiles.ContentType(name),
        fileDownloadName: download is "1" or "true" ? name : null,
        lastModified: File.GetLastWriteTimeUtc(path),
        enableRangeProcessing: true);
});

app.MapPost("/api/files/rename", (RenameRequest req, RecordingFiles files) =>
{
    var (error, newName) = files.Rename(req?.From, req?.To);
    return error == null ? Results.Ok(new { name = newName }) : Results.BadRequest(new { error });
});

app.MapPost("/api/files/delete", (DeleteRequest req, RecordingFiles files) =>
{
    var (error, deleted) = files.Delete(req?.Names);
    return error == null ? Results.Ok(new { deleted }) : Results.BadRequest(new { error, deleted });
});

// Waveform overview for the player and the Sections screen (see Waveforms.cs).
// Without from/to: the overview (0.1 s per value). With from/to (seconds): the fine values (13 ms) for that stretch.
app.MapGet("/api/files/{name}/waveform", async (string name, double? from, double? to, RecordingFiles files, Waveforms waveforms) =>
{
    string? error = files.Resolve(name, out string path);
    if (error != null) return Results.NotFound(new { error });
    if (!name.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest(new { error = "A waveform can only be drawn for MP3 and WAV recordings." });
    try
    {
        return Results.Ok(await waveforms.GetAsync(name, path, files.IsRecordingNow(name), from, to));
    }
    catch (Exception)
    {
        return Results.Json(new { error = "The waveform could not be drawn. The recording can still be played." }, statusCode: 500);
    }
});

// ---- Master and sections

app.MapGet("/api/sections/{name}", (string name, RecordingSections sections) =>
{
    var (error, view) = sections.Get(name);
    return error == null ? Results.Ok(view) : Results.BadRequest(new { error });
});

// Remember marks, names and ticks (the page sends them as they change).
app.MapPut("/api/sections/{name}", (string name, SectionsRequest req, RecordingSections sections) =>
{
    var (error, view) = sections.Remember(name, req);
    return error == null ? Results.Ok(view) : Results.BadRequest(new { error });
});

// Save the ticked sections as their own files.
app.MapPost("/api/sections/{name}/save", (string name, SectionsRequest req, RecordingSections sections) =>
{
    var r = sections.SaveSections(name, req);
    if (r.Status == 200) return Results.Ok(new { message = r.Message, saved = r.Saved, view = r.View });
    return Results.Json(new { error = r.Message, saved = r.Saved, conflicts = r.Conflicts, view = r.View }, statusCode: r.Status);
});

// Live feed: status plus level readings, about 20 times a second.
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
app.Map("/ws", async (HttpContext ctx, AudioEngine engine, Scheduler scheduler, IHostApplicationLifetime lifetime) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest)
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    // A signed-in device's feed ends when it signs out or the password changes.
    string? session = access.IsBooth(ctx) ? null : access.SessionOf(ctx);
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, lifetime.ApplicationStopping);
    var ct = cts.Token;

    // Watch for the browser closing the connection.
    var receive = Task.Run(async () =>
    {
        var scratch = new byte[256];
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var r = await ws.ReceiveAsync(scratch, ct);
                if (r.MessageType == WebSocketMessageType.Close) break;
            }
        }
        catch { }
    });

    long last = -1;
    try
    {
        while (ws.State == WebSocketState.Open && !receive.IsCompleted && !ct.IsCancellationRequested)
        {
            var (levels, newLast) = engine.GetLevelsSince(last);
            last = newLast;
            var sched = scheduler.Status;
            // Countdown to the next scheduled start, measured on this PC's clock at the
            // moment of sending: the page never uses its own clock for it.
            var utcNow = DateTimeOffset.UtcNow;
            long? startsInMs = sched.NextStart is { } ns ? (long)(ns - utcNow).TotalMilliseconds : null;
            // The same for the end of a scheduled recording in progress.
            long? stopsInMs = sched.StopsAtTime is { } se ? (long)(se - utcNow).TotalMilliseconds : null;
            var payload = JsonSerializer.SerializeToUtf8Bytes(new { status = engine.GetStatus(), levels, schedule = sched, startsInMs, stopsInMs }, json);
            await ws.SendAsync(payload, WebSocketMessageType.Text, true, ct);
            await Task.Delay(50, ct);
            if (session != null && !access.StillValid(session)) break;
        }
        if (session != null && ws.State == WebSocketState.Open)
            await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Signed out", CancellationToken.None);
    }
    catch (OperationCanceledException) { }
    catch (WebSocketException) { }
});

app.Run();

record ExtendRequest(int Minutes);
record SignInRequest(string? Password, bool? Stay);
record RenameRequest(string? From, string? To);
record DeleteRequest(List<string>? Names);
