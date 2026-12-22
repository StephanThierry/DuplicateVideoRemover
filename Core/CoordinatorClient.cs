#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;

namespace deepduplicates
{
    /// <summary>
    /// Lightweight LAN client used by the Desktop app to discover the coordinator (via UDP beacon or DVR_SERVER),
    /// query connected external workers, and dispatch/monitor parallel encodes with zero token config on internal LAN.
    /// </summary>
    public sealed class CoordinatorClient : IDisposable
    {
        private readonly HttpClient http;

        public string BaseUrl { get; }

        private CoordinatorClient(string baseUrl)
        {
            BaseUrl = baseUrl.TrimEnd('/');
            http = new HttpClient { BaseAddress = new Uri(BaseUrl), Timeout = TimeSpan.FromSeconds(5) };
        }

        public static async Task<CoordinatorClient?> DiscoverAsync(string? explicitUrl = null, int beaconPort = UdpBeaconBroadcaster.DefaultPort, CancellationToken ct = default)
        {
            string? url = !string.IsNullOrWhiteSpace(explicitUrl)
                ? explicitUrl
                : Environment.GetEnvironmentVariable("DVR_SERVER");

            if (string.IsNullOrWhiteSpace(url))
            {
                var beacon = await UdpBeaconBroadcaster.DiscoverAsync(beaconPort, TimeSpan.FromSeconds(6), ct);
                url = beacon?.Url;
            }

            if (string.IsNullOrWhiteSpace(url))
                return null;

            var client = new CoordinatorClient(url);
            try
            {
                var workers = await client.GetWorkersAsync(ct);
                return workers != null ? client : null;
            }
            catch
            {
                client.Dispose();
                return null;
            }
        }

        public async Task<IReadOnlyList<WorkerStatusInfo>?> GetWorkersAsync(CancellationToken ct = default)
            => await http.GetFromJsonAsync<List<WorkerStatusInfo>>("/api/workers", ct);

        public async Task<EncodeProgress?> GetQueueAsync(CancellationToken ct = default)
            => await http.GetFromJsonAsync<EncodeProgress>("/api/workers/queue", ct);

        public async Task<EnqueueResult?> EnqueueAsync(IReadOnlyList<EncodeCandidate> candidates, EncodeSettings settings, bool start = true, CancellationToken ct = default)
        {
            using var resp = await http.PostAsJsonAsync("/api/workers/enqueue", new WorkerEnqueueRequest(candidates, settings, start), ct);
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadFromJsonAsync<EnqueueResult>(cancellationToken: ct);
        }

        public async Task StartAsync(CancellationToken ct = default)
        {
            using var resp = await http.PostAsync("/api/workers/start", null, ct);
            resp.EnsureSuccessStatusCode();
        }

        public async Task StopAsync(CancellationToken ct = default)
        {
            using var resp = await http.PostAsync("/api/workers/stop", null, ct);
            resp.EnsureSuccessStatusCode();
        }

        public async Task SkipJobAsync(string jobId, CancellationToken ct = default)
        {
            using var resp = await http.PostAsync($"/api/workers/jobs/{Uri.EscapeDataString(jobId)}/skip", null, ct);
            resp.EnsureSuccessStatusCode();
        }

        public async Task RequeueJobAsync(string jobId, CancellationToken ct = default)
        {
            using var resp = await http.PostAsync($"/api/workers/jobs/{Uri.EscapeDataString(jobId)}/requeue", null, ct);
            resp.EnsureSuccessStatusCode();
        }

        public async Task RetryJobAsync(string jobId, CancellationToken ct = default)
        {
            using var resp = await http.PostAsync($"/api/workers/jobs/{Uri.EscapeDataString(jobId)}/retry", null, ct);
            resp.EnsureSuccessStatusCode();
        }

        public async Task<bool> RemoveJobAsync(string jobId, CancellationToken ct = default)
        {
            using var resp = await http.DeleteAsync($"/api/workers/jobs/{Uri.EscapeDataString(jobId)}", ct);
            return resp.IsSuccessStatusCode;
        }

        public async Task ClearWaitingAsync(CancellationToken ct = default)
        {
            using var resp = await http.PostAsync("/api/workers/clear-waiting", null, ct);
            resp.EnsureSuccessStatusCode();
        }

        public async Task ClearFinishedAsync(CancellationToken ct = default)
        {
            using var resp = await http.PostAsync("/api/workers/clear-finished", null, ct);
            resp.EnsureSuccessStatusCode();
        }

        public async Task ClearDeletedAsync(CancellationToken ct = default)
        {
            using var resp = await http.PostAsync("/api/workers/clear-deleted", null, ct);
            resp.EnsureSuccessStatusCode();
        }

        public async Task<bool> MarkOriginalDeletedAsync(string jobId, CancellationToken ct = default)
        {
            using var resp = await http.PostAsync($"/api/workers/jobs/{Uri.EscapeDataString(jobId)}/mark-original-deleted", null, ct);
            return resp.IsSuccessStatusCode;
        }

        public async Task<bool> MarkNewDeletedAsync(string jobId, CancellationToken ct = default)
        {
            using var resp = await http.PostAsync($"/api/workers/jobs/{Uri.EscapeDataString(jobId)}/mark-new-deleted", null, ct);
            return resp.IsSuccessStatusCode;
        }

        public async Task PauseWorkerAsync(string workerId, CancellationToken ct = default)
        {
            using var resp = await http.PostAsync($"/api/workers/{Uri.EscapeDataString(workerId)}/pause", null, ct);
            resp.EnsureSuccessStatusCode();
        }

        public async Task ResumeWorkerAsync(string workerId, CancellationToken ct = default)
        {
            using var resp = await http.PostAsync($"/api/workers/{Uri.EscapeDataString(workerId)}/resume", null, ct);
            resp.EnsureSuccessStatusCode();
        }

        public async Task<byte[]?> GetCheckShotAsync(string jobId, int index, CancellationToken ct = default)
        {
            try
            {
                using var resp = await http.GetAsync($"/api/workers/checkshot/{Uri.EscapeDataString(jobId)}/{index}", ct);
                return resp.IsSuccessStatusCode ? await resp.Content.ReadAsByteArrayAsync(ct) : null;
            }
            catch { return null; }
        }

        public void Dispose() => http.Dispose();
    }
}
