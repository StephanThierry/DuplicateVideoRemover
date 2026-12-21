using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using deepduplicates;

// Headless N-thread encode worker for DuplicateVideoRemover.
// Connects to the coordinator over internal LAN (via --server or UDP beacon),
// reads/writes video files directly on the shared filesystem using PathMapper,
// and reports progress/results back to the coordinator.

string? Arg(string name) => DataLocation.Arg(args, name);
string? Env(string name) => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)) ? null : Environment.GetEnvironmentVariable(name);

string dataFolder = DataLocation.ResolveDataFolder(args, Directory.GetCurrentDirectory());
Directory.CreateDirectory(dataFolder);
PathMapper.Load(dataFolder);

string? serverUrl = Arg("--server") ?? Env("DVR_SERVER");
string? token = Arg("--token") ?? Env("DVR_TOKEN");
string workerName = Arg("--name") ?? Env("DVR_WORKER_NAME") ?? Environment.MachineName;
int concurrency = int.TryParse(Arg("--concurrency") ?? Env("DVR_CONCURRENCY"), out var c) ? Math.Clamp(c, 1, 32) : 2;
int beaconPort = int.TryParse(Arg("--beacon-port") ?? Env("DVR_BEACON_PORT"), out var bp) ? bp : UdpBeaconBroadcaster.DefaultPort;
string workerId = $"{workerName}-{Environment.ProcessId}".ToLowerInvariant().Replace(' ', '-');

if (string.IsNullOrWhiteSpace(serverUrl))
{
    Console.WriteLine($"Listening for LAN UDP beacon on port {beaconPort}...");
    var discovered = await UdpBeaconBroadcaster.DiscoverAsync(beaconPort, TimeSpan.FromSeconds(15));
    if (discovered == null)
    {
        Console.Error.WriteLine("No coordinator discovered on LAN. Pass --server http://<lan-ip>:<port>.");
        return 1;
    }
    serverUrl = discovered.Url;
    Console.WriteLine($"Discovered coordinator '{discovered.Host}' at {serverUrl}");
}

serverUrl = serverUrl.TrimEnd('/');
if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri) || !IsInternalHost(uri.Host))
{
    Console.Error.WriteLine($"Refusing non-LAN coordinator URL '{serverUrl}'. This worker only operates on internal networks.");
    return 1;
}

string ffmpegPath = Arg("--ffmpeg") ?? Env("DVR_FFMPEG") ?? "ffmpeg";
var smbConfig = SmbConfig.FromEnvironment();
var encoders = DetectEncoders(ffmpegPath);
string smbInfo = smbConfig.HasDefaultShare ? $" | smb=\\\\{smbConfig.Host}\\{smbConfig.Share}" : "";
Console.WriteLine($"Worker '{workerName}' ({workerId}) | concurrency={concurrency} | encoders={string.Join(", ", encoders)} | server={serverUrl}{smbInfo}");

using var http = new HttpClient { BaseAddress = new Uri(serverUrl), Timeout = TimeSpan.FromSeconds(30) };
if (!string.IsNullOrWhiteSpace(token))
    http.DefaultRequestHeaders.Add("X-Dvr-Token", token);

bool nativeSmb = OperatingSystem.IsWindows()
    || !smbConfig.HasDefaultShare
    || PathMapper.Mappings.Any(m => !string.IsNullOrWhiteSpace(m.Linux) && Directory.Exists(m.Linux));
var regReq = new WorkerRegistrationRequest(workerId, workerName, Environment.OSVersion.Platform.ToString(), concurrency, encoders, nativeSmb);

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

async Task<bool> RegisterAsync(bool logOnSuccess, CancellationToken ct)
{
    try
    {
        var resp = await http.PostAsJsonAsync("/api/workers/register", regReq, ct);
        if (!resp.IsSuccessStatusCode)
        {
            Console.Error.WriteLine($"Failed to register with coordinator: HTTP {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync(ct)}");
            return false;
        }
        if (logOnSuccess)
            Console.WriteLine($"Registered with coordinator '{serverUrl}' as '{workerName}' ({workerId})");
        return true;
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        Console.Error.WriteLine($"Register error: {ex.Message}");
        return false;
    }
}

// Keep retrying registration at startup so the worker survives coordinator restarts or boot ordering.
while (!cts.IsCancellationRequested && !await RegisterAsync(logOnSuccess: true, cts.Token))
{
    try { await Task.Delay(TimeSpan.FromSeconds(5), cts.Token); }
    catch (OperationCanceledException) { return 0; }
}

// Idle heartbeat loop so coordinator always sees worker as online and re-registers if coordinator restarts
var idleHeartbeat = Task.Run(async () =>
{
    while (!cts.IsCancellationRequested)
    {
        try
        {
            var hbResp = await http.PostAsJsonAsync($"/api/workers/{Uri.EscapeDataString(workerId)}/heartbeat",
                new WorkerHeartbeatRequest(null, 0, 0, 0, 0), cts.Token);
            if (hbResp.StatusCode == HttpStatusCode.NotFound)
            {
                Console.WriteLine("Coordinator did not recognize worker (likely restarted); re-registering...");
                await RegisterAsync(logOnSuccess: true, cts.Token);
            }
        }
        catch { }
        try { await Task.Delay(TimeSpan.FromSeconds(20), cts.Token); }
        catch (OperationCanceledException) { break; }
    }
});

var slots = Enumerable.Range(1, concurrency).Select(slot => RunSlotAsync(slot, cts.Token)).ToArray();
await Task.WhenAll(slots);
await idleHeartbeat;
return 0;

async Task RunSlotAsync(int slot, CancellationToken ct)
{
    string tempChecksDir = Path.Combine(Path.GetTempPath(), "dvr-worker-checks");
    Directory.CreateDirectory(tempChecksDir);
    var checker = new EncodeChecker(new ProcessEncodeRunner());
    while (!ct.IsCancellationRequested)
    {
        WorkerClaimedJob? job = null;
        try
        {
            var resp = await http.PostAsync($"/api/workers/{Uri.EscapeDataString(workerId)}/claim", null, ct);
            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                Console.WriteLine($"[slot {slot}] Coordinator did not recognize worker; re-registering...");
                await RegisterAsync(logOnSuccess: true, ct);
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
                continue;
            }
            if (resp.StatusCode == HttpStatusCode.NoContent)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
                continue;
            }
            if (resp.IsSuccessStatusCode)
                job = await resp.Content.ReadFromJsonAsync<WorkerClaimedJob>(cancellationToken: ct);
        }
        catch (OperationCanceledException) { break; }
        catch (Exception ex)
        {
            Console.WriteLine($"[slot {slot}] claim error: {ex.Message}");
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            continue;
        }

        if (job == null)
        {
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
            continue;
        }

        string localSrc = PathMapper.ToLocal(job.Path);
        string localDst = PathMapper.ToLocal(job.OutputPath);
        string finalDst = localDst;
        SmbLocation? smbSrc = null;
        SmbLocation? smbDst = null;
        string? tempSmbDir = null;
        string? tempStageDir = null;
        using var jobCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var jobCt = jobCts.Token;

        if (!File.Exists(localSrc))
        {
            smbSrc = SmbFileTransport.TryResolve(job.Path, smbConfig)
                  ?? SmbFileTransport.TryResolve(localSrc, smbConfig);
            smbDst = SmbFileTransport.TryResolve(job.OutputPath, smbConfig)
                  ?? SmbFileTransport.TryResolve(localDst, smbConfig);

            if (smbSrc == null || smbDst == null)
            {
                await CompleteAsync(job.JobId, EncodeItemStatus.Failed, job.OutputPath, 0,
                    $"Source not reachable on worker: {localSrc} (check pathmapping.json or DVR_SMB_* settings)", "", false, false, ct);
                continue;
            }

            tempSmbDir = Path.Combine(Path.GetTempPath(), "dvr-worker-smb", job.JobId);
            Directory.CreateDirectory(tempSmbDir);
            localSrc = Path.Combine(tempSmbDir, "in" + Path.GetExtension(job.Path));
            localDst = Path.Combine(tempSmbDir, "out" + Path.GetExtension(job.OutputPath));

            try
            {
                Console.WriteLine($"[slot {slot}] SMB download \\\\{smbSrc.Host}\\{smbSrc.Share}\\{smbSrc.RelativePath}");
                await RunWithHeartbeatAsync(job.JobId, "Pre-loading from share...",
                    report => Task.Run(() => SmbFileTransport.Download(smbSrc, smbConfig, localSrc, jobCt, report), jobCt), jobCts, jobCt);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                TryDeleteDir(tempSmbDir);
                Console.WriteLine($"[slot {slot}] Cancelled during SMB download: {job.JobId}");
                continue;
            }
            catch (Exception ex)
            {
                TryDeleteDir(tempSmbDir);
                await CompleteAsync(job.JobId, EncodeItemStatus.Failed, job.OutputPath, 0,
                    $"SMB download failed: {ex.Message}", "", false, false, ct);
                continue;
            }
        }

        if (tempSmbDir == null)
        {
            // Stage ffmpeg output locally so -movflags +faststart and EncodeChecker run on local SSD
            // instead of rewriting the full file over CIFS; publish sequentially to finalDst afterwards.
            tempStageDir = Path.Combine(Path.GetTempPath(), "dvr-worker-stage", job.JobId);
            Directory.CreateDirectory(tempStageDir);
            localDst = Path.Combine(tempStageDir, "out" + Path.GetExtension(job.OutputPath));
        }

        string partPath = EncodePlanner.PartPath(localDst);
        Console.WriteLine($"[slot {slot}] Encoding {Path.GetFileName(localSrc)} -> {finalDst} (staged locally)");
        try
        {
            await http.PostAsJsonAsync($"/api/workers/{Uri.EscapeDataString(workerId)}/heartbeat",
                new WorkerHeartbeatRequest(job.JobId, 0, 0, 0, 0, "Encoding..."), ct);
        }
        catch { }

        Directory.CreateDirectory(Path.GetDirectoryName(localDst)!);
        var argsList = EncodePlanner.Arguments(localSrc, job.Settings, partPath);
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo(ffmpegPath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            }
        };
        foreach (var a in argsList) proc.StartInfo.ArgumentList.Add(a);

        double lastFraction = 0, lastFps = 0, lastSpeed = 0;
        long lastPartBytes = 0;
        string? hbStage = null;
        var tail = new Queue<string>();

        using var jobHbCts = CancellationTokenSource.CreateLinkedTokenSource(jobCt);
        var jobHbTask = Task.Run(async () =>
        {
            while (!jobHbCts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), jobHbCts.Token);
                }
                catch (OperationCanceledException) { break; }

                long bytes = Volatile.Read(ref lastPartBytes);
                double frac = Volatile.Read(ref lastFraction);
                double fpsVal = Volatile.Read(ref lastFps);
                double spdVal = Volatile.Read(ref lastSpeed);
                string? stage = Volatile.Read(ref hbStage);
                if (await SendHeartbeatAndCheckCancelAsync(job.JobId, frac, fpsVal, spdVal, bytes, stage, jobHbCts.Token))
                {
                    jobCts.Cancel();
                    break;
                }
            }
        });

        proc.Start();
        var stderrTask = Task.Run(async () =>
        {
            while (await proc.StandardError.ReadLineAsync(jobCt) is { } line)
            {
                lock (tail)
                {
                    tail.Enqueue(line);
                    if (tail.Count > 20) tail.Dequeue();
                }
            }
        }, jobCt);

        try
        {
            while (await proc.StandardOutput.ReadLineAsync(jobCt) is { } line)
            {
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var k = line[..eq];
                var v = line[(eq + 1)..];
                if (k == "out_time_us" && long.TryParse(v, out var us) && job.DurationSeconds > 0)
                {
                    Volatile.Write(ref lastFraction, Math.Clamp(us / 1_000_000.0 / job.DurationSeconds, 0, 0.999));
                    try { if (File.Exists(partPath)) Volatile.Write(ref lastPartBytes, new FileInfo(partPath).Length); } catch { }
                }
                else if (k == "fps" && double.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, out var fps))
                    Volatile.Write(ref lastFps, fps);
                else if (k == "speed" && v.EndsWith("x") && double.TryParse(v[..^1], System.Globalization.CultureInfo.InvariantCulture, out var spd))
                    Volatile.Write(ref lastSpeed, spd);
            }

            if (!jobCt.IsCancellationRequested)
                await proc.WaitForExitAsync(jobCt);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Cancelled by coordinator
        }

        if (jobCt.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            jobHbCts.Cancel();
            try { await jobHbTask; } catch { }
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            TryDelete(partPath);
            if (tempSmbDir != null) TryDeleteDir(tempSmbDir);
            if (tempStageDir != null) TryDeleteDir(tempStageDir);
            Console.WriteLine($"[slot {slot}] Cancelled by coordinator: {job.JobId}");
            continue;
        }

        await stderrTask;

        if (proc.ExitCode != 0 || !File.Exists(partPath))
        {
            jobHbCts.Cancel();
            try { await jobHbTask; } catch { }
            TryDelete(partPath);
            if (tempSmbDir != null) TryDeleteDir(tempSmbDir);
            if (tempStageDir != null) TryDeleteDir(tempStageDir);
            string errMsg;
            lock (tail) errMsg = string.Join(" | ", tail.TakeLast(3));
            await CompleteAsync(job.JobId, EncodeItemStatus.Failed, job.OutputPath, 0,
                $"ffmpeg exit {proc.ExitCode}: {errMsg}", "", false, false, ct);
            continue;
        }

        Volatile.Write(ref hbStage, "Checking output...");
        File.Move(partPath, localDst, overwrite: true);
        long outBytes = new FileInfo(localDst).Length;
        Volatile.Write(ref lastPartBytes, outBytes);

        bool checkOk = true;
        string checkMsg = "Encoded by external worker";
        bool hasShots = false;
        try
        {
            var chk = await checker.CheckAsync(ffmpegPath, localDst, job.DurationSeconds, tempChecksDir, job.JobId, ct);
            checkOk = chk.Valid;
            checkMsg = chk.Valid ? chk.Summary : chk.Problem;
            for (int n = 1; n <= 3; n++)
            {
                string shot = EncodeChecker.ShotPath(tempChecksDir, job.JobId, n);
                if (!File.Exists(shot)) continue;
                try
                {
                    await using var fs = File.OpenRead(shot);
                    using var content = new StreamContent(fs);
                    content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                    var up = await http.PostAsync($"/api/workers/{Uri.EscapeDataString(workerId)}/checkshot/{Uri.EscapeDataString(job.JobId)}/{n}", content, ct);
                    if (n == 1 && !up.IsSuccessStatusCode)
                    {
                        fs.Position = 0;
                        using var legacy = new StreamContent(fs);
                        legacy.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                        up = await http.PostAsync($"/api/workers/{Uri.EscapeDataString(workerId)}/checkshot/{Uri.EscapeDataString(job.JobId)}", legacy, ct);
                    }
                    hasShots |= up.IsSuccessStatusCode;
                }
                finally
                {
                    TryDelete(shot);
                }
            }
        }
        catch { /* check is best-effort */ }
        finally
        {
            if (tempStageDir == null)
            {
                jobHbCts.Cancel();
                try { await jobHbTask; } catch { }
            }
        }

        if (tempStageDir != null)
        {
            string remotePart = finalDst + ".dvrpart";
            try
            {
                Volatile.Write(ref hbStage, "Publishing to share...");
                Console.WriteLine($"[slot {slot}] Publishing staged output -> {finalDst}");
                Directory.CreateDirectory(Path.GetDirectoryName(finalDst)!);
                await using (var srcStream = new FileStream(localDst, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true))
                await using (var dstStream = new FileStream(remotePart, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true))
                {
                    await srcStream.CopyToAsync(dstStream, 1024 * 1024, jobCt);
                }
                File.Move(remotePart, finalDst, overwrite: true);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                TryDelete(remotePart);
                Console.WriteLine($"[slot {slot}] Cancelled while publishing: {job.JobId}");
                continue;
            }
            catch (Exception ex)
            {
                TryDelete(remotePart);
                await CompleteAsync(job.JobId, EncodeItemStatus.Failed, job.OutputPath, 0,
                    $"Publish to share failed: {ex.Message}", checkMsg, checkOk, hasShots, ct);
                continue;
            }
            finally
            {
                jobHbCts.Cancel();
                try { await jobHbTask; } catch { }
                TryDeleteDir(tempStageDir);
            }
        }

        if (smbDst != null)
        {
            try
            {
                Console.WriteLine($"[slot {slot}] SMB upload \\\\{smbDst.Host}\\{smbDst.Share}\\{smbDst.RelativePath}");
                await RunWithHeartbeatAsync(job.JobId, "Uploading to share...",
                    report => Task.Run(() => SmbFileTransport.Upload(smbDst, smbConfig, localDst, jobCt, report), jobCt), jobCts, jobCt);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (tempSmbDir != null) TryDeleteDir(tempSmbDir);
                Console.WriteLine($"[slot {slot}] Cancelled during SMB upload: {job.JobId}");
                continue;
            }
            catch (Exception ex)
            {
                if (tempSmbDir != null) TryDeleteDir(tempSmbDir);
                await CompleteAsync(job.JobId, EncodeItemStatus.Failed, job.OutputPath, 0,
                    $"SMB upload failed: {ex.Message}", checkMsg, checkOk, hasShots, ct);
                continue;
            }
            finally
            {
                if (tempSmbDir != null) TryDeleteDir(tempSmbDir);
            }
        }

        await CompleteAsync(job.JobId, EncodeItemStatus.Done, job.OutputPath, outBytes,
            "", checkMsg, checkOk, hasShots, ct);
        Console.WriteLine($"[slot {slot}] Done {Path.GetFileName(localDst)} ({Fmt.Size(outBytes)})");
    }
}

async Task<bool> SendHeartbeatAndCheckCancelAsync(string jobId, double fraction, double fps, double speed, long outputBytes, string? logLine, CancellationToken ct)
{
    try
    {
        using var resp = await http.PostAsJsonAsync($"/api/workers/{Uri.EscapeDataString(workerId)}/heartbeat",
            new WorkerHeartbeatRequest(jobId, fraction, fps, speed, outputBytes, logLine), ct);
        if (resp.StatusCode == HttpStatusCode.NotFound)
        {
            Console.WriteLine("Coordinator did not recognize worker during heartbeat; re-registering...");
            await RegisterAsync(logOnSuccess: true, ct);
            return false;
        }
        if (resp.IsSuccessStatusCode)
        {
            var body = await resp.Content.ReadFromJsonAsync<WorkerHeartbeatResponse>(cancellationToken: ct);
            return body?.Cancel ?? false;
        }
    }
    catch { }
    return false;
}

async Task RunWithHeartbeatAsync(string jobId, string logLine, Func<Action<long, long>, Task> action, CancellationTokenSource jobCts, CancellationToken ct)
{
    long bytesDone = 0;
    long totalBytes = 0;
    void Report(long done, long total)
    {
        Interlocked.Exchange(ref bytesDone, done);
        if (total > 0) Interlocked.Exchange(ref totalBytes, total);
    }

    using var hbCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    var hbTask = Task.Run(async () =>
    {
        bool first = true;
        while (!hbCts.IsCancellationRequested)
        {
            long done = Interlocked.Read(ref bytesDone);
            long total = Interlocked.Read(ref totalBytes);
            double frac = total > 0 ? Math.Clamp((double)done / total, 0, 0.999) : 0;
            bool cancel = await SendHeartbeatAndCheckCancelAsync(jobId, frac, 0, 0, done, first ? logLine : null, hbCts.Token);
            first = false;
            if (cancel)
            {
                jobCts.Cancel();
                break;
            }
            try { await Task.Delay(TimeSpan.FromSeconds(3), hbCts.Token); }
            catch (OperationCanceledException) { break; }
        }
    });
    try
    {
        await action(Report);
    }
    finally
    {
        hbCts.Cancel();
        try { await hbTask; } catch { }
    }
}

async Task CompleteAsync(string jobId, EncodeItemStatus status, string outPath, long outBytes,
    string msg, string check, bool checkOk, bool hasShots, CancellationToken ct)
{
    var req = new WorkerCompleteRequest(jobId, status, outPath, outBytes, msg, check, checkOk, hasShots);
    for (int attempt = 1; attempt <= 3; attempt++)
    {
        try
        {
            using var resp = await http.PostAsJsonAsync($"/api/workers/{Uri.EscapeDataString(workerId)}/complete", req, ct);
            if (resp.IsSuccessStatusCode) return;
            Console.Error.WriteLine($"CompleteAsync attempt {attempt}/3 failed: HTTP {(int)resp.StatusCode}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"CompleteAsync attempt {attempt}/3 error: {ex.Message}");
        }
        if (attempt < 3)
            await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
    }
}

static bool IsInternalHost(string host)
{
    if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
    if (IPAddress.TryParse(host, out var ip))
        return IPAddress.IsLoopback(ip) || UdpBeaconBroadcaster.IsPrivateIPv4(ip);
    try
    {
        var addrs = Dns.GetHostAddresses(host);
        return addrs.Length > 0 && addrs.All(a => IPAddress.IsLoopback(a) || UdpBeaconBroadcaster.IsPrivateIPv4(a));
    }
    catch
    {
        return !host.Contains('.') || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase);
    }
}

static List<string> DetectEncoders(string ffmpeg)
{
    var found = new List<string> { "libx265", "libx264" };
    try
    {
        using var p = Process.Start(new ProcessStartInfo(ffmpeg, "-hide_banner -encoders")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        if (p != null)
        {
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);
            if (output.Contains("hevc_nvenc")) found.Insert(0, "hevc_nvenc");
            if (output.Contains("h264_nvenc")) found.Insert(0, "h264_nvenc");
        }
    }
    catch { }
    return found;
}

static void TryDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }
static void TryDeleteDir(string p) { try { if (Directory.Exists(p)) Directory.Delete(p, recursive: true); } catch { } }
