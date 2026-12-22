using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;

namespace IPControl.Shared;

/// <summary>
/// Simple UDP broadcast discovery. Agents advertise their presence;
/// the Host can scan for them on the local network.
/// </summary>
public static class DiscoveryService
{
    public const int DiscoveryPort = 47478;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public sealed record AgentInfo(
        string Name,
        string Host,
        int Port,
        string Os,
        string Injector,
        int Width,
        int Height,
        string DeviceId = "",
        string DeviceName = "",
        int DeviceIndex = 0,
        string Platform = "",
        long LayoutVersion = 0,
        string LayoutHash = "",
        string[]? Capabilities = null);

    /// <summary>
    /// Start advertising on the local network. Runs until cancelled.
    /// </summary>
    public static async Task AdvertiseAsync(
        int tcpPort,
        string injectorName,
        int width,
        int height,
        string deviceId,
        string deviceName,
        int deviceIndex,
        long layoutVersion,
        string layoutHash,
        string[] capabilities,
        CancellationToken ct)
    {
        using UdpClient udp = CreateUdpClient(DiscoveryPort);
        IPEndPoint broadcastEp = new(IPAddress.Broadcast, DiscoveryPort);

        AgentInfo info = CreateAgentInfo(tcpPort, injectorName, width, height, deviceId, deviceName, deviceIndex, layoutVersion, layoutHash, capabilities);
        byte[] payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(info, JsonOptions));
        Task receiveTask = RespondToQueriesAsync(udp, payload, ct);

        while (!ct.IsCancellationRequested)
        {
            await udp.SendAsync(payload, broadcastEp, ct).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }

        await receiveTask.ConfigureAwait(false);
    }

    private static AgentInfo CreateAgentInfo(
        int tcpPort,
        string injectorName,
        int width,
        int height,
        string deviceId,
        string deviceName,
        int deviceIndex,
        long layoutVersion,
        string layoutHash,
        string[] capabilities) => new(
            string.IsNullOrWhiteSpace(deviceName) ? Environment.MachineName : deviceName,
            GetBestLocalAddress() ?? Dns.GetHostName(),
            tcpPort,
            GetOsName(),
            injectorName,
            width,
            height,
            deviceId,
            string.IsNullOrWhiteSpace(deviceName) ? Environment.MachineName : deviceName,
            deviceIndex,
            GetOsName(),
            layoutVersion,
            layoutHash,
            capabilities);

    private static async Task RespondToQueriesAsync(UdpClient udp, byte[] payload, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await udp.ReceiveAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            string json = Encoding.UTF8.GetString(result.Buffer);
            if (!json.Contains("IPControl", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            await udp.SendAsync(payload, result.RemoteEndPoint, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Scan the local network for available agents.
    /// Returns discovered agents, deduplicated by Host+Port.
    /// </summary>
    public static async Task<IReadOnlyList<AgentInfo>> ScanAsync(TimeSpan timeout)
    {
        using UdpClient udp = CreateUdpClient(0);

        // Send a query — the agents respond to this, but they also broadcast
        // proactively, so just listening is usually enough.
        byte[] query = Encoding.UTF8.GetBytes("{\"query\":\"IPControl\"}");
        foreach (IPAddress address in GetBroadcastAddresses())
        {
            await udp.SendAsync(query, new IPEndPoint(address, DiscoveryPort)).ConfigureAwait(false);
        }

        Dictionary<string, AgentInfo> results = new();
        CancellationTokenSource cts = new(timeout);

        try
        {
            while (!cts.IsCancellationRequested)
            {
                UdpReceiveResult result = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                string json = Encoding.UTF8.GetString(result.Buffer);

                AgentInfo? info;
                try
                {
                    info = JsonSerializer.Deserialize<AgentInfo>(json, JsonOptions);
                }
                catch (JsonException)
                {
                    continue;
                }
                if (info is not null)
                {
                    string key = $"{result.RemoteEndPoint.Address}:{info.Port}";
                    results.TryAdd(key, info with { Host = result.RemoteEndPoint.Address.ToString() });
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Timeout — expected.
        }

        return [.. results.Values];
    }

    private static UdpClient CreateUdpClient(int localPort)
    {
        Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        socket.EnableBroadcast = true;
        socket.Bind(new IPEndPoint(IPAddress.Any, localPort));
        return new UdpClient { Client = socket };
    }

    private static string? GetBestLocalAddress()
    {
        foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            foreach (UnicastIPAddressInformation address in adapter.GetIPProperties().UnicastAddresses)
            {
                if (address.Address.AddressFamily == AddressFamily.InterNetwork)
                {
                    return address.Address.ToString();
                }
            }
        }

        return null;
    }

    private static IEnumerable<IPAddress> GetBroadcastAddresses()
    {
        yield return IPAddress.Broadcast;

        foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            foreach (UnicastIPAddressInformation address in adapter.GetIPProperties().UnicastAddresses)
            {
                if (address.Address.AddressFamily != AddressFamily.InterNetwork || address.IPv4Mask is null)
                {
                    continue;
                }

                byte[] ip = address.Address.GetAddressBytes();
                byte[] mask = address.IPv4Mask.GetAddressBytes();
                byte[] broadcast = new byte[4];
                for (int i = 0; i < 4; i++)
                {
                    broadcast[i] = (byte)(ip[i] | ~mask[i]);
                }

                yield return new IPAddress(broadcast);
            }
        }
    }

    private static string GetOsName()
    {
        if (OperatingSystem.IsMacOS()) return "macOS";
        return "Unknown";
    }
}
