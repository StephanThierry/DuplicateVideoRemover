#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace deepduplicates
{
    public sealed record UdpBeaconPayload(
        string Service,
        string Url,
        string Host,
        string Version,
        int WorkersOnline,
        bool TokenRequired);

    /// <summary>
    /// Lightweight, strictly LAN-only UDP broadcast beacon so external PC workers on the same
    /// subnet can auto-discover the coordinator without manual URL configuration.
    /// </summary>
    public sealed class UdpBeaconBroadcaster : IDisposable
    {
        public const int DefaultPort = 8097;

        private readonly int port;
        private readonly Func<UdpBeaconPayload> payloadFactory;
        private readonly CancellationTokenSource cts = new();
        private readonly Task loopTask;

        public UdpBeaconBroadcaster(int port, Func<UdpBeaconPayload> payloadFactory)
        {
            this.port = port;
            this.payloadFactory = payloadFactory;
            loopTask = Task.Run(RunAsync);
        }

        private async Task RunAsync()
        {
            using var udp = new UdpClient { EnableBroadcast = true };
            var broadcastTargets = GetLanBroadcastEndpoints(port);

            while (!cts.IsCancellationRequested)
            {
                try
                {
                    var payload = payloadFactory();
                    byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
                    foreach (var ep in broadcastTargets)
                    {
                        try { await udp.SendAsync(bytes, bytes.Length, ep); }
                        catch { /* best-effort per interface */ }
                    }
                }
                catch { /* ignore transient network errors */ }

                try { await Task.Delay(TimeSpan.FromSeconds(5), cts.Token); }
                catch (OperationCanceledException) { break; }
            }
        }

        public static string? ResolveLanUrl(string listenUrls, string? explicitPublicUrl)
        {
            if (!string.IsNullOrWhiteSpace(explicitPublicUrl))
                return explicitPublicUrl.TrimEnd('/');

            var first = listenUrls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "http://0.0.0.0:8080";
            if (!Uri.TryCreate(first, UriKind.Absolute, out var uri))
                return null;

            string? lanIp = GetPrimaryLanIPv4();
            if (lanIp == null) return null;
            return $"{uri.Scheme}://{lanIp}:{uri.Port}";
        }

        public static string? GetPrimaryLanIPv4()
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && IsPrivateIPv4(ua.Address))
                        return ua.Address.ToString();
                }
            }
            return null;
        }

        public static bool IsPrivateIPv4(IPAddress ip)
        {
            if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
            var b = ip.GetAddressBytes();
            return b[0] == 10
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168);
        }

        private static List<IPEndPoint> GetLanBroadcastEndpoints(int port)
        {
            var list = new List<IPEndPoint> { new(IPAddress.Broadcast, port) };
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up ||
                        ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                        continue;

                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork || !IsPrivateIPv4(ua.Address))
                            continue;
                        var ipBytes = ua.Address.GetAddressBytes();
                        var maskBytes = ua.IPv4Mask?.GetAddressBytes();
                        if (maskBytes is { Length: 4 })
                        {
                            var bcast = new byte[4];
                            for (int i = 0; i < 4; i++) bcast[i] = (byte)(ipBytes[i] | ~maskBytes[i]);
                            var ep = new IPEndPoint(new IPAddress(bcast), port);
                            if (!list.Any(x => x.Address.Equals(ep.Address))) list.Add(ep);
                        }
                    }
                }
            }
            catch { }
            return list;
        }

        public static async Task<UdpBeaconPayload?> DiscoverAsync(int port = DefaultPort, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, port));

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(timeout ?? TimeSpan.FromSeconds(10));

            while (!linked.IsCancellationRequested)
            {
                try
                {
                    var res = await udp.ReceiveAsync(linked.Token);
                    // Only accept beacons from private LAN addresses (internal network only)
                    if (!IsPrivateIPv4(res.RemoteEndPoint.Address) && !IPAddress.IsLoopback(res.RemoteEndPoint.Address))
                        continue;

                    var json = Encoding.UTF8.GetString(res.Buffer);
                    var payload = JsonSerializer.Deserialize<UdpBeaconPayload>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (payload?.Service == "DuplicateVideoRemover" && !string.IsNullOrWhiteSpace(payload.Url))
                        return payload;
                }
                catch (OperationCanceledException) { break; }
                catch { /* ignore malformed packet */ }
            }
            return null;
        }

        public void Dispose()
        {
            cts.Cancel();
            try { loopTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
            cts.Dispose();
        }
    }
}
