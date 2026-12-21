#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace deepduplicates
{
    public sealed record WorkerRegistrationRequest(
        string WorkerId,
        string Name,
        string Os,
        int Concurrency,
        IReadOnlyList<string>? Encoders = null,
        bool NativeSmb = true);

    public sealed record WorkerClaimedJob(
        string JobId,
        int VideoId,
        string Path,
        string OutputPath,
        long SizeBytes,
        int DurationSeconds,
        EncodeSettings Settings,
        int LeaseSeconds);

    public sealed record WorkerHeartbeatRequest(
        string? JobId,
        double Fraction,
        double Fps,
        double Speed,
        long OutputBytes,
        string? LogLine = null);

    public sealed record WorkerHeartbeatResponse(bool Cancel = false);

    public sealed record WorkerCompleteRequest(
        string JobId,
        EncodeItemStatus Status,
        string? OutputPath,
        long OutputBytes,
        string? Message,
        string? Check,
        bool CheckOk,
        bool HasCheckShots);

    public sealed record WorkerEnqueueRequest(
        IReadOnlyList<EncodeCandidate> Candidates,
        EncodeSettings Settings,
        bool Start = true);

    public sealed partial class EncodeEngine
    {
        private static readonly TimeSpan WorkerLeaseDuration = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan WorkerOnlineTimeout = TimeSpan.FromSeconds(90);

        private sealed class RegisteredWorker
        {
            public required string WorkerId { get; init; }
            public required string Name { get; set; }
            public required string Os { get; set; }
            public int Concurrency { get; set; }
            public List<string> Encoders { get; set; } = new();
            public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
            public bool IsPaused { get; set; }
            public bool NativeSmb { get; set; } = true;
        }

        private readonly Dictionary<string, RegisteredWorker> workers = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> cancelledJobs = new(StringComparer.OrdinalIgnoreCase);
        private bool allowLocalEncode = true;

        private string WorkersFile => Path.Combine(Path.GetDirectoryName(stateFile) ?? ".", "workers.json");

        private sealed record PersistedWorker(
            string WorkerId,
            string Name,
            string Os,
            int Concurrency,
            List<string> Encoders,
            DateTime LastSeenUtc,
            bool IsPaused,
            bool NativeSmb);

        private void LoadWorkers()
        {
            try
            {
                if (!File.Exists(WorkersFile)) return;
                var list = System.Text.Json.JsonSerializer.Deserialize<List<PersistedWorker>>(File.ReadAllText(WorkersFile));
                if (list == null) return;
                lock (sync)
                {
                    foreach (var p in list)
                    {
                        if (string.IsNullOrWhiteSpace(p.WorkerId)) continue;
                        workers[p.WorkerId] = new RegisteredWorker
                        {
                            WorkerId = p.WorkerId,
                            Name = string.IsNullOrWhiteSpace(p.Name) ? p.WorkerId : p.Name,
                            Os = p.Os ?? "",
                            Concurrency = Math.Clamp(p.Concurrency, 1, 32),
                            Encoders = p.Encoders ?? new(),
                            LastSeenUtc = p.LastSeenUtc,
                            IsPaused = p.IsPaused,
                            NativeSmb = p.NativeSmb
                        };
                    }
                }
            }
            catch { }
        }

        private void SaveWorkersLocked()
        {
            try
            {
                var list = workers.Values
                    .OrderByDescending(w => w.LastSeenUtc)
                    .Take(50)
                    .Select(w => new PersistedWorker(w.WorkerId, w.Name, w.Os, w.Concurrency, w.Encoders, w.LastSeenUtc, w.IsPaused, w.NativeSmb))
                    .ToList();
                var json = System.Text.Json.JsonSerializer.Serialize(list, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
                var tmp = WorkersFile + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, WorkersFile, overwrite: true);
            }
            catch { }
        }

        public bool AllowLocalEncode
        {
            get { lock (sync) return allowLocalEncode; }
            set
            {
                bool changed;
                lock (sync)
                {
                    changed = allowLocalEncode != value;
                    allowLocalEncode = value;
                }
                if (changed) Publish();
            }
        }

        public WorkerStatusInfo RegisterWorker(WorkerRegistrationRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.WorkerId))
                throw new ArgumentException("WorkerId is required.", nameof(req));

            WorkerStatusInfo info;
            lock (sync)
            {
                var now = DateTime.UtcNow;
                if (!workers.TryGetValue(req.WorkerId, out var w))
                {
                    w = new RegisteredWorker
                    {
                        WorkerId = req.WorkerId.Trim(),
                        Name = string.IsNullOrWhiteSpace(req.Name) ? req.WorkerId.Trim() : req.Name.Trim(),
                        Os = req.Os ?? "",
                        Concurrency = Math.Clamp(req.Concurrency, 1, 32),
                        Encoders = req.Encoders?.ToList() ?? new(),
                        LastSeenUtc = now,
                        NativeSmb = req.NativeSmb
                    };
                    workers[w.WorkerId] = w;
                    AddLog($"Worker connected: {w.Name} ({w.Concurrency} threads)");
                }
                else
                {
                    w.Name = string.IsNullOrWhiteSpace(req.Name) ? w.Name : req.Name.Trim();
                    w.Os = req.Os ?? w.Os;
                    w.Concurrency = Math.Clamp(req.Concurrency, 1, 32);
                    if (req.Encoders != null) w.Encoders = req.Encoders.ToList();
                    w.LastSeenUtc = now;
                    w.NativeSmb = req.NativeSmb;
                }
                info = ToWorkerInfoLocked(w, now);
                SaveWorkersLocked();
            }
            Publish();
            return info;
        }

        public WorkerClaimedJob? ClaimNextForWorker(string workerId)
        {
            WorkerClaimedJob? claimed = null;
            bool changed = false;

            lock (sync)
            {
                var now = DateTime.UtcNow;
                changed |= ReapExpiredLeasesLocked(now);

                if (!workers.TryGetValue(workerId, out var worker))
                    return null;

                worker.LastSeenUtc = now;
                if (halted || worker.IsPaused)
                {
                    if (changed) Publish();
                    return null;
                }

                int busy = items.Count(i => i.Status == EncodeItemStatus.Running &&
                    string.Equals(i.WorkerId, workerId, StringComparison.OrdinalIgnoreCase));
                if (busy >= worker.Concurrency)
                {
                    if (changed) Publish();
                    return null;
                }

                var next = items.FirstOrDefault(i => i.Status == EncodeItemStatus.Queued);
                if (next == null)
                {
                    if (changed) Publish();
                    return null;
                }

                if (runStartUtc == default)
                {
                    runStartUtc = now;
                    runEndUtc = null;
                    encodedMediaSeconds = 0;
                    encodeWallSeconds = 0;
                }

                next.Status = EncodeItemStatus.Running;
                next.StartedUtc = now;
                next.FinishedUtc = null;
                next.Fraction = 0;
                next.Fps = 0;
                next.Speed = 0;
                next.OutputBytes = 0;
                next.Message = "";
                next.WorkerId = worker.WorkerId;
                next.WorkerName = worker.Name;
                next.LeaseExpiresUtc = now.Add(WorkerLeaseDuration);

                AddLog($"Leased to {worker.Name}: {Path.GetFileName(next.Path)}");
                Save();
                changed = true;

                claimed = new WorkerClaimedJob(
                    next.Id,
                    next.VideoId,
                    next.Path,
                    next.OutputPath,
                    next.SizeBytes,
                    next.DurationSeconds,
                    next.Settings,
                    (int)WorkerLeaseDuration.TotalSeconds);
            }

            if (changed) Publish();
            return claimed;
        }

        public bool UpdateWorkerHeartbeat(string workerId, WorkerHeartbeatRequest hb)
            => UpdateWorkerHeartbeatWithControl(workerId, hb, out _);

        public bool UpdateWorkerHeartbeatWithControl(string workerId, WorkerHeartbeatRequest hb, out WorkerHeartbeatResponse response)
        {
            bool found = false;
            bool publish = false;
            bool cancel = false;

            lock (sync)
            {
                var now = DateTime.UtcNow;
                if (workers.TryGetValue(workerId, out var w))
                {
                    w.LastSeenUtc = now;
                    found = true;
                }

                if (!string.IsNullOrWhiteSpace(hb.JobId))
                {
                    if (cancelledJobs.Remove(hb.JobId))
                    {
                        cancel = true;
                    }
                    else
                    {
                        var item = items.FirstOrDefault(i => i.Id == hb.JobId &&
                            i.Status == EncodeItemStatus.Running &&
                            string.Equals(i.WorkerId, workerId, StringComparison.OrdinalIgnoreCase));
                        if (item != null)
                        {
                            item.Fraction = Math.Clamp(hb.Fraction, 0, 1);
                            item.Fps = Math.Max(0, hb.Fps);
                            item.Speed = Math.Max(0, hb.Speed);
                            item.OutputBytes = Math.Max(0, hb.OutputBytes);
                            item.LeaseExpiresUtc = now.Add(WorkerLeaseDuration);
                            if (!string.IsNullOrWhiteSpace(hb.LogLine))
                                AddLog($"[{item.WorkerName}] {hb.LogLine}");
                            publish = true;
                        }
                        else
                        {
                            // Soft lease reclaim: if the lease expired and no other worker took the job,
                            // let the live worker reclaim it instead of throwing away completed work.
                            var stale = !halted ? items.FirstOrDefault(i => i.Id == hb.JobId &&
                                i.Status == EncodeItemStatus.Queued &&
                                string.IsNullOrEmpty(i.WorkerId)) : null;
                            if (stale != null && w != null)
                            {
                                stale.Status = EncodeItemStatus.Running;
                                stale.WorkerId = w.WorkerId;
                                stale.WorkerName = w.Name;
                                stale.StartedUtc ??= now;
                                stale.Fraction = Math.Clamp(hb.Fraction, 0, 1);
                                stale.Fps = Math.Max(0, hb.Fps);
                                stale.Speed = Math.Max(0, hb.Speed);
                                stale.OutputBytes = Math.Max(0, hb.OutputBytes);
                                stale.LeaseExpiresUtc = now.Add(WorkerLeaseDuration);
                                AddLog($"Lease reclaimed by {w.Name}: {Path.GetFileName(stale.Path)}");
                                publish = true;
                            }
                            else
                            {
                                cancel = true;
                            }
                        }
                    }
                }

                publish |= ReapExpiredLeasesLocked(now);
            }

            if (publish) Publish();
            response = new WorkerHeartbeatResponse(cancel);
            return found;
        }

        public int StopAllExternalJobs()
        {
            int count = 0;
            lock (sync)
            {
                halted = true;
                foreach (var item in items.Where(i => i.Status == EncodeItemStatus.Running && !string.IsNullOrEmpty(i.WorkerId)))
                {
                    cancelledJobs.Add(item.Id);
                    AddLog($"Stopped on {item.WorkerName ?? item.WorkerId}: re-queuing {Path.GetFileName(item.Path)}");
                    item.Status = EncodeItemStatus.Queued;
                    item.StartedUtc = null;
                    item.Fraction = 0;
                    item.Fps = 0;
                    item.Speed = 0;
                    item.OutputBytes = 0;
                    item.WorkerId = null;
                    item.WorkerName = null;
                    item.LeaseExpiresUtc = null;
                    count++;
                }
                if (count > 0) Save();
            }
            Publish();
            return count;
        }

        public bool SkipJob(string jobId)
        {
            bool changed = false;
            lock (sync)
            {
                var item = items.FirstOrDefault(i => i.Id == jobId);
                if (item == null || item.Status is not (EncodeItemStatus.Running or EncodeItemStatus.Queued))
                    return false;

                if (item.Status == EncodeItemStatus.Running && !string.IsNullOrEmpty(item.WorkerId))
                    cancelledJobs.Add(item.Id);

                item.Status = EncodeItemStatus.Skipped;
                item.Message = "Skipped by user";
                item.FinishedUtc = DateTime.UtcNow;
                item.WorkerId = null;
                item.WorkerName = null;
                item.LeaseExpiresUtc = null;
                AddLog($"Skipped: {Path.GetFileName(item.Path)}");
                Save();
                changed = true;
            }
            if (changed) Publish();
            return changed;
        }

        public bool RequeueJob(string jobId)
        {
            bool changed = false;
            lock (sync)
            {
                var item = items.FirstOrDefault(i => i.Id == jobId);
                if (item == null || item.Status != EncodeItemStatus.Running)
                    return false;

                if (!string.IsNullOrEmpty(item.WorkerId))
                    cancelledJobs.Add(item.Id);

                AddLog($"Re-queued from {item.WorkerName ?? item.WorkerId ?? "worker"}: {Path.GetFileName(item.Path)}");
                item.Status = EncodeItemStatus.Queued;
                item.StartedUtc = null;
                item.Fraction = 0;
                item.Fps = 0;
                item.Speed = 0;
                item.OutputBytes = 0;
                item.Message = "";
                item.WorkerId = null;
                item.WorkerName = null;
                item.LeaseExpiresUtc = null;
                Save();
                changed = true;
            }
            if (changed) Publish();
            return changed;
        }

        public bool RemoveJob(string jobId)
        {
            bool changed = false;
            lock (sync)
            {
                var item = items.FirstOrDefault(i => i.Id == jobId);
                if (item == null || item.Status is not (EncodeItemStatus.Queued or EncodeItemStatus.Running))
                    return false;

                if (item.Status == EncodeItemStatus.Running && !string.IsNullOrEmpty(item.WorkerId))
                    cancelledJobs.Add(item.Id);

                items.Remove(item);
                AddLog($"Removed from queue: {Path.GetFileName(item.Path)}");
                Save();
                changed = true;
            }
            if (changed) Publish();
            return changed;
        }

        public bool RetryJob(string jobId)
        {
            bool changed = false;
            lock (sync)
            {
                var item = items.FirstOrDefault(i => i.Id == jobId);
                if (item == null || item.Status is not (EncodeItemStatus.Failed or EncodeItemStatus.Skipped or EncodeItemStatus.Incomplete))
                    return false;

                item.Status = EncodeItemStatus.Queued;
                item.StartedUtc = null;
                item.FinishedUtc = null;
                item.Fraction = 0;
                item.Fps = 0;
                item.Speed = 0;
                item.OutputBytes = 0;
                item.Message = "";
                item.Check = "";
                item.CheckOk = false;
                item.HasCheckShots = false;
                item.WorkerId = null;
                item.WorkerName = null;
                item.LeaseExpiresUtc = null;
                AddLog($"Retrying: {Path.GetFileName(item.Path)}");
                Save();
                changed = true;
            }
            if (changed) Publish();
            return changed;
        }

        public bool SetWorkerPaused(string workerId, bool paused)
        {
            bool found = false;
            lock (sync)
            {
                if (workers.TryGetValue(workerId, out var w))
                {
                    w.IsPaused = paused;
                    AddLog(paused ? $"Worker paused (draining): {w.Name}" : $"Worker resumed: {w.Name}");
                    found = true;
                }
            }
            if (found) Publish();
            return found;
        }

        public IReadOnlyList<WorkerStatusInfo> GetCurrentWorkers()
        {
            lock (sync) return GetWorkersLocked();
        }

        public EncodeProgress GetCurrentSnapshot()
        {
            lock (sync)
            {
                ReapExpiredLeasesLocked(DateTime.UtcNow);
                return Current with { Workers = GetWorkersLocked() };
            }
        }

        public bool CompleteWorkerJob(string workerId, WorkerCompleteRequest req)
        {
            bool ok = false;
            lock (sync)
            {
                var now = DateTime.UtcNow;
                if (workers.TryGetValue(workerId, out var w))
                    w.LastSeenUtc = now;

                var item = items.FirstOrDefault(i => i.Id == req.JobId &&
                    i.Status == EncodeItemStatus.Running &&
                    string.Equals(i.WorkerId, workerId, StringComparison.OrdinalIgnoreCase));
                if (item == null) return false;

                item.Status = req.Status;
                if (!string.IsNullOrWhiteSpace(req.OutputPath))
                    item.OutputPath = req.OutputPath;
                item.OutputBytes = Math.Max(0, req.OutputBytes);
                item.Message = req.Message ?? "";
                item.Check = req.Check ?? "";
                item.CheckOk = req.CheckOk;
                item.HasCheckShots = req.HasCheckShots;
                item.Fraction = req.Status == EncodeItemStatus.Done ? 1 : item.Fraction;
                item.FinishedUtc = now;
                item.LeaseExpiresUtc = null;

                if (item.StartedUtc is DateTime st)
                {
                    encodeWallSeconds += Math.Max(0, (now - st).TotalSeconds);
                    if (req.Status == EncodeItemStatus.Done)
                        encodedMediaSeconds += item.DurationSeconds;
                }

                AddLog($"[{item.WorkerName}] {req.Status}: {Path.GetFileName(item.Path)}" +
                       (string.IsNullOrWhiteSpace(item.Message) ? "" : $" ({item.Message})"));

                if (!items.Any(i => i.Status == EncodeItemStatus.Queued || i.Status == EncodeItemStatus.Running))
                    runEndUtc = now;

                Save();
                ok = true;
            }

            if (ok) Publish();
            return ok;
        }

        public int ReapExpiredLeases()
        {
            int reaped = 0;
            lock (sync)
            {
                var now = DateTime.UtcNow;
                foreach (var item in items.Where(i => i.Status == EncodeItemStatus.Running &&
                    !string.IsNullOrEmpty(i.WorkerId) &&
                    i.LeaseExpiresUtc is DateTime exp && exp <= now))
                {
                    AddLog($"Lease expired for {item.WorkerName ?? item.WorkerId}: re-queuing {Path.GetFileName(item.Path)}");
                    item.Status = EncodeItemStatus.Queued;
                    item.StartedUtc = null;
                    item.Fraction = 0;
                    item.Fps = 0;
                    item.Speed = 0;
                    item.WorkerId = null;
                    item.WorkerName = null;
                    item.LeaseExpiresUtc = null;
                    reaped++;
                }
                if (reaped > 0) Save();
            }
            if (reaped > 0) Publish();
            return reaped;
        }

        private bool ReapExpiredLeasesLocked(DateTime now)
        {
            int reaped = 0;
            foreach (var item in items.Where(i => i.Status == EncodeItemStatus.Running &&
                !string.IsNullOrEmpty(i.WorkerId) &&
                i.LeaseExpiresUtc is DateTime exp && exp <= now))
            {
                AddLog($"Lease expired for {item.WorkerName ?? item.WorkerId}: re-queuing {Path.GetFileName(item.Path)}");
                item.Status = EncodeItemStatus.Queued;
                item.StartedUtc = null;
                item.Fraction = 0;
                item.Fps = 0;
                item.Speed = 0;
                item.WorkerId = null;
                item.WorkerName = null;
                item.LeaseExpiresUtc = null;
                reaped++;
            }
            if (reaped > 0) Save();
            return reaped > 0;
        }

        private List<WorkerStatusInfo> GetWorkersLocked()
        {
            var now = DateTime.UtcNow;
            return workers.Values
                .OrderByDescending(w => w.LastSeenUtc)
                .Select(w => ToWorkerInfoLocked(w, now))
                .ToList();
        }

        private WorkerStatusInfo ToWorkerInfoLocked(RegisteredWorker w, DateTime now)
        {
            int busy = items.Count(i => i.Status == EncodeItemStatus.Running &&
                string.Equals(i.WorkerId, w.WorkerId, StringComparison.OrdinalIgnoreCase));
            bool online = now - w.LastSeenUtc <= WorkerOnlineTimeout;
            return new WorkerStatusInfo(w.WorkerId, w.Name, w.Os, w.Concurrency, busy, w.Encoders.ToList(), w.LastSeenUtc, online, w.IsPaused, w.NativeSmb);
        }

        public string ChecksFolder => checksFolder;
    }
}
