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

    public sealed record AgentInfo(string Name, string Host, int Port, string Os, string Injector, int Width = 0, int Height = 0,
        string DeviceId = "", string[]? Capabilities = null);

    /// <summary>
    /// Start advertising on the local network. Runs until cancelled.
    /// </summary>
    public static async Task AdvertiseAsync(int tcpPort, string injectorName, CancellationToken ct, InputPacket identity)
    {
        using UdpClient udp = CreateUdpClient(DiscoveryPort);
        IPEndPoint broadcastEp = new(IPAddress.Broadcast, DiscoveryPort);

        AgentInfo info = new(Environment.MachineName, GetBestLocalAddress() ?? Dns.GetHostName(),
            tcpPort, GetOsName(), injectorName, identity.ScreenWidth, identity.ScreenHeight, identity.DeviceId, identity.Capabilities);
        byte[] payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(info, JsonOptions));
        Task receiveTask = RespondToQueriesAsync(udp, payload, ct);

        while (!ct.IsCancellationRequested)
        {
            await udp.SendAsync(payload, broadcastEp, ct).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }

        await receiveTask.ConfigureAwait(false);
    }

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
            try
            {
                using JsonDocument document = JsonDocument.Parse(json);
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty("query", out JsonElement query) ||
                    query.ValueKind != JsonValueKind.String ||
                    !string.Equals(query.GetString(), "IPControl", StringComparison.OrdinalIgnoreCase)) continue;
            }
            catch (JsonException) { continue; }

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
        IPEndPoint broadcastEp = new(IPAddress.Broadcast, DiscoveryPort);
        await udp.SendAsync(query, broadcastEp).ConfigureAwait(false);

        Dictionary<string, AgentInfo> results = new();
        using CancellationTokenSource cts = new(timeout);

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
                if (info is { Port: > 0 and <= 65535 } && !string.IsNullOrWhiteSpace(info.Name))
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

    public static string? GetBestLocalAddress()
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

    private static string GetOsName()
    {
        if (OperatingSystem.IsWindows()) return "Windows";
        if (OperatingSystem.IsMacOS()) return "macOS";
        if (OperatingSystem.IsLinux()) return "Linux";
        return "Unknown";
    }
}
