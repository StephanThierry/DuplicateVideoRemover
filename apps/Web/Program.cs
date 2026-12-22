using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using deepduplicates;
using DuplicateVideoRemover.Web.Components;
using Microsoft.AspNetCore.DataProtection;


// Usage: DuplicateVideoRemover.Web [--data <folder>] [--db <folder>] [--urls http://0.0.0.0:5077] [--token <secret>] [--no-browser]
//   --data   folder with settings.json and output             (or DVR_DATA; default: the current folder)
//   --db     folder with deepdupes.db and _screens              (or DVR_DB; default: the data folder)
//   --urls   where to listen                                    (or DVR_URLS; default http://127.0.0.1:5077, this computer only)
//   --token  needed to open the page when listening on the network (or DVR_TOKEN; "off" turns it off).
//            Without one, a token is created and kept in <data>/.token, so it stays the same after restarts.

string? Arg(string name) => DataLocation.Arg(args, name);
string? Env(string name) => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)) ? null : Environment.GetEnvironmentVariable(name);

string dataFolder = DataLocation.ResolveDataFolder(args, Directory.GetCurrentDirectory());
string? databaseFolder = DataLocation.ResolveDatabaseFolder(args);
string urls = Arg("--urls") ?? Env("DVR_URLS") ?? "http://127.0.0.1:5077";
bool openBrowser = !args.Contains("--no-browser");

// The content root is the app folder (static files); the data folder becomes the current directory
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args.Where(a => a != "--no-browser").ToArray(),
    ContentRootPath = AppContext.BaseDirectory
});
builder.WebHost.UseUrls(urls);
// Serve the framework files straight from the build output too (dotnet run), not only from a publish
builder.WebHost.UseStaticWebAssets();

var controller = AppController.Open(dataFolder, databaseFolder);
controller.Scanner.ProgramName = "the web app";
controller.Encoder.ProgramName = "the web app";
if (args.Contains("--no-local-encode") ||
    string.Equals(Env("DVR_ALLOW_LOCAL_ENCODE"), "false", StringComparison.OrdinalIgnoreCase))
{
    controller.Encoder.AllowLocalEncode = false;
}
builder.Services.AddSingleton(controller);
// Keep the keys that protect forms in the data folder, so a restart (or a new container) doesn't break open pages
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(controller.DataFolder, ".keys")))
    .SetApplicationName("DuplicateVideoRemover");
builder.Services.AddRazorComponents().AddInteractiveServerComponents();

// Listening beyond this computer: the page can delete files, so require a token
bool localOnly = urls.Split(';').All(u => u.Contains("127.0.0.1") || u.Contains("localhost") || u.Contains("[::1]"));
string? token = Arg("--token") ?? Env("DVR_TOKEN") ?? (localOnly ? null : StoredToken(controller.DataFolder));
if (string.Equals(token, "off", StringComparison.OrdinalIgnoreCase)) token = null;

// A token that survives restarts: created once, kept in the data folder
static string StoredToken(string folder)
{
    string file = Path.Combine(folder, ".token");
    if (File.Exists(file)) { var t = File.ReadAllText(file).Trim(); if (t.Length >= 8) return t; }
    string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
    File.WriteAllText(file, token);
    return token;
}

var app = builder.Build();
if (!app.Environment.IsDevelopment()) app.UseExceptionHandler("/Error", createScopeForErrors: true);

if (token != null)
{
    const string cookie = "dvr_token";
    app.Use(async (ctx, next) =>
    {
        // Internal LAN worker & Desktop coordination endpoints require no token (LAN-only enforced on /api/workers/*)
        if (ctx.Request.Path.StartsWithSegments("/api/workers", StringComparison.OrdinalIgnoreCase) && IsInternalRequest(ctx))
        {
            await next();
            return;
        }
        if (ctx.Request.Query["token"] == token)
        {
            ctx.Response.Cookies.Append(cookie, token, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict });
            ctx.Response.Redirect(ctx.Request.Path);
            return;
        }
        string? headerToken = ctx.Request.Headers["X-Dvr-Token"].FirstOrDefault()?.Trim();
        if (string.IsNullOrEmpty(headerToken) && ctx.Request.Headers.TryGetValue("Authorization", out var authVal))
        {
            var s = authVal.ToString();
            if (s.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                headerToken = s["Bearer ".Length..].Trim();
        }
        if (ctx.Request.Cookies[cookie] != token && !string.Equals(headerToken, token, StringComparison.Ordinal))
        {
            ctx.Response.StatusCode = 401;
            ctx.Response.ContentType = "text/plain";
            await ctx.Response.WriteAsync("Open the address with ?token=... that the program printed when it started.");
            return;
        }
        await next();
    });
}

app.UseAntiforgery();
app.MapStaticAssets();

// Screenshots: /shots/123_1.png
var shotName = new Regex(@"^\d+_[123]\.png$");
app.MapGet("/shots/{name}", (string name) =>
{
    if (!shotName.IsMatch(name)) return Results.NotFound();
    var path = Path.Combine(DataLocation.ScreenshotFolder, name);
    return Shot(path, int.Parse(name[..name.IndexOf('_')]));
});

// A screenshot drawn at its video's own shape (the files are all 3:2, see VideoShape). Not kept by the browser: the shape of a video
// read before shapes were stored arrives with the next scan.
static IResult Shot(string path, int videoId) =>
    VideoShape.ReadFitted(path, VideoShapes.Of(videoId)) is byte[] png
        ? Results.Bytes(png, "image/png")
        : Results.NotFound();

// A video from the review, for the player: /video/123. Only videos in the current results are served.
var videoTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
{
    [".mp4"] = "video/mp4", [".m4v"] = "video/mp4", [".mov"] = "video/quicktime", [".webm"] = "video/webm",
    [".mkv"] = "video/x-matroska", [".ogv"] = "video/ogg", [".avi"] = "video/x-msvideo", [".wmv"] = "video/x-ms-wmv",
    [".ts"] = "video/mp2t", [".m2ts"] = "video/mp2t", [".mpg"] = "video/mpeg", [".mpeg"] = "video/mpeg", [".3gp"] = "video/3gpp"
};
app.MapGet("/video/{id:int}", (int id) =>
{
    var entry = controller.FindEntry(id);
    if (entry == null || !File.Exists(entry.Path)) return Results.NotFound();
    var type = videoTypes.TryGetValue(Path.GetExtension(entry.Path), out var t) ? t : "application/octet-stream";
    return Results.File(entry.Path, type, enableRangeProcessing: true);
});

// The pictures made when a new (re-encoded) file was checked: /encodecheck/<queue item id>_1.png
var checkShotName = new Regex(@"^([0-9a-f]{32})_([123])\.png$");
app.MapGet("/encodecheck/{name}", (string name) =>
{
    var m = checkShotName.Match(name);
    if (!m.Success) return Results.NotFound();
    var path = controller.Encoder.CheckShotPath(m.Groups[1].Value, int.Parse(m.Groups[2].Value));
    return Shot(path, controller.Encoder.Find(m.Groups[1].Value)?.VideoId ?? 0);   // the new file has the original's shape
});

// A new (re-encoded) file from the Re-encode queue page, for the player: /encodevideo/<queue item id>. Only the new file of a queue item.
app.MapGet("/encodevideo/{id}", (string id) =>
{
    var item = controller.Encoder.Find(id);
    if (item == null || item.Status is not (EncodeItemStatus.Done or EncodeItemStatus.AlreadyEncoded or EncodeItemStatus.Incomplete) || !File.Exists(item.OutputPath))
        return Results.NotFound();
    var type = videoTypes.TryGetValue(Path.GetExtension(item.OutputPath), out var t) ? t : "application/octet-stream";
    return Results.File(item.OutputPath, type, enableRangeProcessing: true);
});

// The encoding script made on the Re-encode planning page: /output/encode_selected.sh or .ps1
app.MapGet("/output/{name}", (string name) =>
{
    if (name != AppController.EncodeScriptName + ScriptFile.Extension) return Results.NotFound();
    var path = Path.Combine(controller.DataFolder, "output", name);
    return File.Exists(path) ? Results.File(path, "text/plain; charset=utf-8", name) : Results.NotFound();
});

// Internal-network-only guard for worker coordination endpoints (no public internet exposure)
static bool IsInternalRequest(HttpContext ctx)
{
    var ip = ctx.Connection.RemoteIpAddress;
    if (ip == null) return true;
    if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
    return IPAddress.IsLoopback(ip) || UdpBeaconBroadcaster.IsPrivateIPv4(ip);
}

var workersApi = app.MapGroup("/api/workers");
workersApi.AddEndpointFilter(async (efc, next) =>
{
    if (!IsInternalRequest(efc.HttpContext))
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    return await next(efc);
});

workersApi.MapGet("", () => Results.Ok(controller.Encoder.GetCurrentWorkers()));
workersApi.MapGet("/queue", () => Results.Ok(controller.Encoder.GetCurrentSnapshot()));
workersApi.MapPost("/enqueue", (WorkerEnqueueRequest req) =>
{
    var res = controller.Encoder.Enqueue(req.Candidates, req.Settings);
    if (req.Start) controller.Encoder.Start();
    return Results.Ok(res);
});
workersApi.MapPost("/start", () => { controller.Encoder.Start(); return Results.Ok(); });
workersApi.MapPost("/stop", () =>
{
    int cancelled = controller.Encoder.StopAllExternalJobs();
    controller.Encoder.Stop();
    return Results.Ok(new { cancelled });
});
workersApi.MapPost("/clear-waiting", () => { controller.Encoder.ClearQueued(); return Results.Ok(); });
workersApi.MapPost("/clear-finished", () => { controller.Encoder.ClearFinished(); return Results.Ok(); });
workersApi.MapPost("/clear-deleted", () => { controller.Encoder.ClearDeleted(); return Results.Ok(); });
workersApi.MapPost("/jobs/{jobId}/mark-original-deleted", (string jobId) =>
    controller.Encoder.MarkOriginalDeleted(jobId) ? Results.Ok() : Results.NotFound());
workersApi.MapPost("/jobs/{jobId}/mark-new-deleted", (string jobId) =>
    controller.Encoder.MarkNewDeleted(jobId) ? Results.Ok() : Results.NotFound());
workersApi.MapPost("/jobs/{jobId}/skip", (string jobId) =>
    controller.Encoder.SkipJob(jobId) ? Results.Ok() : Results.NotFound());
workersApi.MapPost("/jobs/{jobId}/requeue", (string jobId) =>
    controller.Encoder.RequeueJob(jobId) ? Results.Ok() : Results.NotFound());
workersApi.MapPost("/jobs/{jobId}/retry", (string jobId) =>
    controller.Encoder.RetryJob(jobId) ? Results.Ok() : Results.NotFound());
workersApi.MapDelete("/jobs/{jobId}", (string jobId) =>
    controller.Encoder.RemoveJob(jobId) ? Results.Ok() : Results.NotFound());
workersApi.MapPost("/{workerId}/pause", (string workerId) =>
    controller.Encoder.SetWorkerPaused(workerId, true) ? Results.Ok() : Results.NotFound());
workersApi.MapPost("/{workerId}/resume", (string workerId) =>
    controller.Encoder.SetWorkerPaused(workerId, false) ? Results.Ok() : Results.NotFound());
workersApi.MapPost("/register", (WorkerRegistrationRequest req) =>
    Results.Ok(controller.Encoder.RegisterWorker(req)));
workersApi.MapPost("/{workerId}/claim", (string workerId) =>
{
    var job = controller.Encoder.ClaimNextForWorker(workerId);
    return job == null ? Results.NoContent() : Results.Ok(job);
});
workersApi.MapPost("/{workerId}/heartbeat", (string workerId, WorkerHeartbeatRequest req) =>
    controller.Encoder.UpdateWorkerHeartbeatWithControl(workerId, req, out var resp)
        ? Results.Ok(resp)
        : Results.NotFound());
workersApi.MapPost("/{workerId}/complete", (string workerId, WorkerCompleteRequest req) =>
    controller.Encoder.CompleteWorkerJob(workerId, req) ? Results.Ok() : Results.NotFound());
workersApi.MapPost("/{workerId}/checkshot/{jobId}", async (string workerId, string jobId, HttpRequest req) =>
{
    if (string.IsNullOrWhiteSpace(jobId) || jobId.Contains("..")) return Results.BadRequest();
    Directory.CreateDirectory(controller.Encoder.ChecksFolder);
    string shotPath = EncodeChecker.ShotPath(controller.Encoder.ChecksFolder, jobId, 1);
    await using var fs = File.Create(shotPath);
    await req.Body.CopyToAsync(fs);
    return Results.Ok();
});
workersApi.MapPost("/{workerId}/checkshot/{jobId}/{index:int}", async (string workerId, string jobId, int index, HttpRequest req) =>
{
    if (string.IsNullOrWhiteSpace(jobId) || jobId.Contains("..") || index is < 1 or > 3) return Results.BadRequest();
    Directory.CreateDirectory(controller.Encoder.ChecksFolder);
    string shotPath = EncodeChecker.ShotPath(controller.Encoder.ChecksFolder, jobId, index);
    await using var fs = File.Create(shotPath);
    await req.Body.CopyToAsync(fs);
    return Results.Ok();
});
workersApi.MapGet("/checkshot/{jobId}/{index:int}", (string jobId, int index) =>
{
    if (string.IsNullOrWhiteSpace(jobId) || jobId.Contains("..") || index is < 1 or > 3) return Results.BadRequest();
    string shotPath = controller.Encoder.CheckShotPath(jobId, index);
    return File.Exists(shotPath) ? Results.File(shotPath, "image/png") : Results.NotFound();
});

app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

int? beaconPort = null;
string? beaconEnv = Arg("--beacon-port") ?? Env("DVR_BEACON_PORT");
if (!string.Equals(beaconEnv, "off", StringComparison.OrdinalIgnoreCase))
{
    beaconPort = int.TryParse(beaconEnv, out var bp) ? bp : UdpBeaconBroadcaster.DefaultPort;
    if (beaconPort <= 0) beaconPort = null;
}

UdpBeaconBroadcaster? beacon = null;
if (beaconPort is int port)
{
    string? publicUrl = Arg("--public-url") ?? Env("DVR_PUBLIC_URL") ?? UdpBeaconBroadcaster.ResolveLanUrl(urls, null);
    if (!string.IsNullOrWhiteSpace(publicUrl))
    {
        beacon = new UdpBeaconBroadcaster(port, () => new UdpBeaconPayload(
            "DuplicateVideoRemover",
            publicUrl,
            Dns.GetHostName(),
            typeof(AppController).Assembly.GetName().Version?.ToString(3) ?? "1.0.0",
            controller.Encoder.Current.Workers.Count(w => w.IsOnline),
            token != null));
    }
}

using var leaseReaper = new Timer(_ => controller.Encoder.ReapExpiredLeases(), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));

string address = urls.Split(';')[0].Replace("0.0.0.0", Dns.GetHostName()).Replace("[::]", Dns.GetHostName());
string openUrl = token == null ? address : $"{address}/?token={token}";
// A server has nobody to press "Start" after a restart: the saved encode queue carries on by itself
app.Lifetime.ApplicationStarted.Register(controller.Encoder.Start);
// Stops FFmpeg and deletes its partial file; the rest of the queue is kept for the next start
app.Lifetime.ApplicationStopping.Register(() =>
{
    beacon?.Dispose();
    controller.Encoder.Shutdown();
});
app.Lifetime.ApplicationStarted.Register(() =>
{
    Console.WriteLine();
    Console.WriteLine($"Duplicate Video Remover is running. Data folder: {controller.DataFolder}");
    Console.WriteLine($"Database: {DataLocation.DatabasePath}");
    Console.WriteLine($"Open: {openUrl}");
    Console.WriteLine("Press Ctrl+C to stop.");
    if (openBrowser && localOnly)
    {
        try { Process.Start(new ProcessStartInfo(openUrl) { UseShellExecute = true }); }
        catch { /* no browser on this machine (server) - the address is printed above */ }
    }
});

app.Run();
