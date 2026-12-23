using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IPControl.Shared;

namespace IPControl.Agent;

internal sealed class MacLayoutService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly MacDeviceIdentity _identity;
    private readonly AgentRuntimeStatus _status;
    private readonly object _sync = new();
    private readonly ConcurrentDictionary<Guid, LayoutSenderRegistration> _senders = new();
    private readonly Dictionary<string, ScreenLayoutBlock> _screens = new(StringComparer.Ordinal);
    private long _layoutVersion;
    private string _layoutHash = "";

    public MacLayoutService(MacDeviceIdentity identity, AgentRuntimeStatus status, int physicalWidth, int physicalHeight)
    {
        _identity = identity;
        _status = status;
        LoadOrCreate(physicalWidth, physicalHeight);
    }

    public string DeviceId => _identity.DeviceId;
    public string DeviceName => _identity.DeviceName;
    public int DeviceIndex => _identity.DeviceIndex;
    public string Platform => _identity.Platform;
    public string[] Capabilities => _identity.Capabilities;
    public long LayoutVersion { get { lock (_sync) return _layoutVersion; } }
    public string LayoutHash { get { lock (_sync) return _layoutHash; } }

    public IDisposable RegisterSender(Func<InputPacket, CancellationToken, Task> sender, string peerDeviceId = "")
    {
        Guid id = Guid.NewGuid();
        _senders[id] = new LayoutSenderRegistration(sender, peerDeviceId);
        return new SenderRegistration(_senders, id);
    }

    public LayoutSnapshot Snapshot()
    {
        lock (_sync)
        {
            return new LayoutSnapshot(_layoutVersion, _layoutHash, [.. _screens.Values.OrderBy(screen => screen.DeviceIndex)]);
        }
    }

    public ScreenLayoutBlock? GetScreen(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return null;
        }

        lock (_sync)
        {
            return _screens.TryGetValue(deviceId, out ScreenLayoutBlock? screen) && !screen.IsDeleted ? screen : null;
        }
    }

    public InputPacket CreateHello(string challenge, string certFingerprint, int screenWidth, int screenHeight, bool supportsBinaryInput, int binaryVersion)
    {
        LayoutSnapshot snapshot = Snapshot();
        return new InputPacket
        {
            Kind = InputPacketKind.Hello,
            Challenge = challenge,
            CertFingerprint = certFingerprint,
            ScreenWidth = screenWidth,
            ScreenHeight = screenHeight,
            SupportsBinaryInput = supportsBinaryInput,
            BinaryInputVersion = binaryVersion,
            DeviceId = _identity.DeviceId,
            DeviceName = _identity.DeviceName,
            DeviceIndex = _identity.DeviceIndex,
            Platform = _identity.Platform,
            LayoutVersion = snapshot.Version,
            LayoutHash = snapshot.Hash,
            UpdatedAt = DateTimeOffset.UtcNow,
            UpdatedBy = _identity.DeviceId,
            Capabilities = _identity.Capabilities
        };
    }

    public ScreenLayoutBlock UpsertRemoteFromHello(InputPacket hello, string fallbackName, int width, int height, bool reviveDeleted = false, string endpoint = "")
    {
        string deviceId = string.IsNullOrWhiteSpace(hello.DeviceId)
            ? $"legacy:{fallbackName}:{hello.ScreenWidth}x{hello.ScreenHeight}"
            : hello.DeviceId;
        if (deviceId == _identity.DeviceId)
        {
            return Snapshot().Screens.First(screen => screen.DeviceId == _identity.DeviceId);
        }

        int index = NextDeviceIndex();
        string name = !string.IsNullOrWhiteSpace(hello.DeviceName)
            ? hello.DeviceName
            : !string.IsNullOrWhiteSpace(hello.Source) ? hello.Source : fallbackName;
        ScreenLayoutBlock block;
        lock (_sync)
        {
            deviceId = ResolveExistingDeviceIdLocked(deviceId, endpoint, name, width, height);
            _screens.TryGetValue(deviceId, out ScreenLayoutBlock? existing);
            if (existing?.IsDeleted == true && !reviveDeleted)
            {
                return existing;
            }

            RemoveDuplicateEndpointBlocksLocked(deviceId, endpoint);
            bool useDefaultPlacement = existing is null || existing.IsDeleted;
            int defaultX = DefaultRemoteXLocked();
            int defaultY = DefaultRemoteYLocked();
            bool keepAutoSnapped = existing is not null &&
                Math.Abs(existing.X - defaultX) <= 80 &&
                Math.Abs(existing.Y - defaultY) <= 80;
            int remoteWidth = width > 1 ? width : Math.Max(existing?.PhysicalWidth ?? existing?.Width ?? 1920, 1);
            int remoteHeight = height > 1 ? height : Math.Max(existing?.PhysicalHeight ?? existing?.Height ?? 1080, 1);
            int positionX = useDefaultPlacement || keepAutoSnapped ? defaultX : existing!.X;
            int positionY = useDefaultPlacement || keepAutoSnapped ? defaultY : existing!.Y;
            if (existing is { IsDeleted: false } && _screens.TryGetValue(_identity.DeviceId, out var local))
            {
                if (existing.X + existing.Width == local.X && existing.Y < local.Y + local.Height && existing.Y + existing.Height > local.Y)
                    positionX = local.X - remoteWidth;
                if (existing.Y + existing.Height == local.Y && existing.X < local.X + local.Width && existing.X + existing.Width > local.X)
                    positionY = local.Y - remoteHeight;
            }
            block = (existing ?? new ScreenLayoutBlock
            {
                Id = deviceId,
                DeviceId = deviceId,
                UpdatedAt = DateTimeOffset.UtcNow,
                UpdatedBy = _identity.DeviceId
            }) with
            {
                Id = deviceId,
                X = positionX,
                Y = positionY,
                DeviceIndex = existing?.DeviceIndex > 0 ? existing.DeviceIndex : index,
                Name = name,
                Width = remoteWidth,
                Height = remoteHeight,
                PhysicalWidth = remoteWidth,
                PhysicalHeight = remoteHeight,
                IsLocal = false,
                IsDeleted = reviveDeleted ? false : existing?.IsDeleted ?? false,
                Endpoint = endpoint
            };
            _screens[deviceId] = block;
            RehashLocked();
        }

        return block;
    }

    public async Task RequestLayoutSyncAsync(CancellationToken cancellationToken)
    {
        await BroadcastAsync(new InputPacket
        {
            Kind = InputPacketKind.LayoutSyncRequest,
            DeviceId = _identity.DeviceId,
            DeviceName = _identity.DeviceName,
            DeviceIndex = _identity.DeviceIndex,
            Capabilities = _identity.Capabilities
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task PublishLayoutAsync(CancellationToken cancellationToken)
    {
        LayoutSnapshot snapshot = Snapshot();
        await BroadcastAsync(new InputPacket
        {
            Kind = InputPacketKind.LayoutSync,
            DeviceId = _identity.DeviceId,
            DeviceName = _identity.DeviceName,
            DeviceIndex = _identity.DeviceIndex,
            Platform = _identity.Platform,
            LayoutVersion = snapshot.Version,
            LayoutHash = snapshot.Hash,
            UpdatedAt = DateTimeOffset.UtcNow,
            UpdatedBy = _identity.DeviceId,
            Capabilities = _identity.Capabilities,
            LayoutScreens = NormalizeForPeer(snapshot.Screens, ""),
            LayoutNodes = NormalizeForPeer(snapshot.Screens, "")
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateBlockAsync(string deviceId, int x, int y, int width, int height, bool isDeleted, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return;
        }

        lock (_sync)
        {
            if (!_screens.TryGetValue(deviceId, out ScreenLayoutBlock? current))
            {
                return;
            }

            _screens[deviceId] = current with
            {
                X = x,
                Y = y,
                Width = Math.Max(width, 1),
                Height = Math.Max(height, 1),
                IsDeleted = isDeleted,
                UpdatedAt = DateTimeOffset.UtcNow,
                UpdatedBy = _identity.DeviceId
            };
            _layoutVersion++;
            try
            {
                RehashLocked(requireSave: true);
            }
            catch
            {
                _screens[deviceId] = current;
                _layoutVersion--;
                throw;
            }
        }

        _status.SetHostMessage($"本机画布已更新：v{LayoutVersion}");
        await Task.CompletedTask.ConfigureAwait(false);
    }

    public async Task<InputPacket?> HandleLayoutPacketAsync(InputPacket packet, CancellationToken cancellationToken)
    {
        switch (packet.Kind)
        {
            case InputPacketKind.LayoutSyncRequest:
                await Task.CompletedTask.ConfigureAwait(false);
                return new InputPacket { Kind = InputPacketKind.LayoutAck, DeviceId = _identity.DeviceId, LayoutVersion = LayoutVersion, LayoutHash = LayoutHash };
            case InputPacketKind.LayoutSync:
                return ApplyRemoteLayout(packet);
            case InputPacketKind.LayoutConflict:
                _status.SetHostMessage($"对端报告布局冲突：{packet.Reason}");
                return null;
            default:
                _status.SetHostMessage($"布局同步确认：v{packet.LayoutVersion}");
                return null;
        }
    }

    private InputPacket ApplyRemoteLayout(InputPacket packet)
    {
        bool conflict = false;
        lock (_sync)
        {
            if (packet.LayoutVersion < _layoutVersion)
            {
                return new InputPacket { Kind = InputPacketKind.LayoutAck, DeviceId = _identity.DeviceId, LayoutVersion = _layoutVersion, LayoutHash = _layoutHash };
            }

            if (packet.LayoutVersion == _layoutVersion && !string.IsNullOrWhiteSpace(packet.LayoutHash) && packet.LayoutHash != _layoutHash)
            {
                conflict = true;
            }

            ScreenLayoutBlock[] incomingNodes = packet.LayoutNodes.Length > 0 ? packet.LayoutNodes : packet.LayoutScreens;
            foreach (ScreenLayoutBlock incoming in incomingNodes)
            {
                if (string.IsNullOrWhiteSpace(incoming.DeviceId) || IsSelfAliasDeviceId(incoming.DeviceId))
                {
                    continue;
                }

                string deviceId = ResolveExistingDeviceIdLocked(incoming.DeviceId, incoming.Endpoint, incoming.Name, incoming.Width, incoming.Height);
                _screens.TryGetValue(deviceId, out ScreenLayoutBlock? current);
                ScreenLayoutBlock normalized = NormalizeIncomingBlock(incoming with { DeviceId = deviceId, Id = deviceId }, current);
                if (normalized.DeviceId == _identity.DeviceId && current is not null)
                {
                    _screens[normalized.DeviceId] = current with
                    {
                        DeviceIndex = normalized.DeviceIndex > 0 ? normalized.DeviceIndex : current.DeviceIndex,
                        Name = _identity.DeviceName,
                        IsLocal = true,
                        IsDeleted = false,
                        UpdatedAt = normalized.UpdatedAt,
                        UpdatedBy = normalized.UpdatedBy
                    };
                    continue;
                }

                RemoveDuplicateEndpointBlocksLocked(normalized.DeviceId, normalized.Endpoint);
                _screens[normalized.DeviceId] = normalized;
            }

            _layoutVersion = Math.Max(_layoutVersion, packet.LayoutVersion);
            CleanupInvalidLegacyBlocksLocked();
            RehashLocked();
        }

        _status.SetHostMessage(conflict ? "布局版本冲突，已按更新时间合并" : $"已同步布局：v{LayoutVersion}");
        return new InputPacket
        {
            Kind = conflict ? InputPacketKind.LayoutConflict : InputPacketKind.LayoutAck,
            DeviceId = _identity.DeviceId,
            LayoutVersion = LayoutVersion,
            LayoutHash = LayoutHash,
            Reason = conflict ? "same-version-different-hash" : ""
        };
    }

    private async Task BroadcastAsync(InputPacket packet, CancellationToken cancellationToken)
    {
        foreach (LayoutSenderRegistration registration in _senders.Values)
        {
            try
            {
                await registration.Sender(PreparePacketForPeer(packet, registration.PeerDeviceId), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private void LoadOrCreate(int physicalWidth, int physicalHeight)
    {
        PersistedLayout? persisted = null;
        try
        {
            string path = StatePath();
            if (File.Exists(path))
            {
                persisted = JsonSerializer.Deserialize<PersistedLayout>(File.ReadAllText(path), JsonOptions);
            }
        }
        catch
        {
        }

        lock (_sync)
        {
            _screens.Clear();
            if (persisted?.Screens is { Length: > 0 })
            {
                foreach (ScreenLayoutBlock block in persisted.Screens)
                {
                    if (!string.IsNullOrWhiteSpace(block.DeviceId) && !IsSelfAliasDeviceId(block.DeviceId))
                    {
                        _screens[block.DeviceId] = NormalizeIncomingBlock(block, _screens.GetValueOrDefault(block.DeviceId));
                    }
                }
                _layoutVersion = Math.Max(persisted.LayoutVersion, 1);
            }

            _screens.TryGetValue(_identity.DeviceId, out ScreenLayoutBlock? local);
            bool sameDisplaySize = local?.PhysicalWidth == physicalWidth && local.PhysicalHeight == physicalHeight;
            _screens[_identity.DeviceId] = (local ?? new ScreenLayoutBlock
                {
                    Id = _identity.DeviceId,
                    DeviceId = _identity.DeviceId,
                    X = 300,
                    Y = 230,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    UpdatedBy = _identity.DeviceId
                }) with
                {
                    Id = _identity.DeviceId,
                    DeviceIndex = _identity.DeviceIndex,
                    Name = _identity.DeviceName,
                    X = local?.X ?? 300,
                    Y = local?.Y ?? 230,
                    Width = sameDisplaySize ? local!.Width : Math.Max(physicalWidth, 1),
                    Height = sameDisplaySize ? local!.Height : Math.Max(physicalHeight, 1),
                    IsLocal = true,
                    PhysicalWidth = Math.Max(physicalWidth, 1),
                    PhysicalHeight = Math.Max(physicalHeight, 1),
                    IsDeleted = false
                };

            if (_layoutVersion <= 0)
            {
                _layoutVersion = 1;
            }
            CleanupInvalidLegacyBlocksLocked();
            RehashLocked();
        }
    }

    private int NextDeviceIndex()
    {
        lock (_sync)
        {
            HashSet<int> used = _screens.Values.Select(screen => screen.DeviceIndex).Where(index => index > 0).ToHashSet();
            int index = 1;
            while (used.Contains(index)) index++;
            return index;
        }
    }

    private void RehashLocked(bool requireSave = false)
    {
        NormalizeLocalFlagsLocked();
        ScreenLayoutBlock[] screens = [.. _screens.Values.OrderBy(screen => screen.DeviceId)];
        string normalized = JsonSerializer.Serialize(screens.Select(screen => new
        {
            screen.DeviceId,
            screen.DeviceIndex,
            screen.Name,
            screen.X,
            screen.Y,
            screen.Width,
            screen.Height,
            screen.Endpoint,
            screen.PhysicalWidth,
            screen.PhysicalHeight,
            screen.UpdatedAt,
            screen.UpdatedBy,
            screen.IsDeleted
        }), JsonOptions);
        try
        {
            string path = StatePath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(new PersistedLayout(_layoutVersion, screens), JsonOptions));
        }
        catch (Exception ex) when (!requireSave)
        {
            _status.SetError($"无法保存屏幕布局：{ex.Message}");
        }
        _layoutHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
    }

    private static string StatePath()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, "Library", "Application Support", "IPControl", "layout.json");
    }

    private void NormalizeLocalFlagsLocked()
    {
        foreach ((string deviceId, ScreenLayoutBlock screen) in _screens.ToArray())
        {
            bool isLocal = deviceId == _identity.DeviceId;
            if (screen.IsLocal != isLocal || (isLocal && screen.IsDeleted))
            {
                _screens[deviceId] = screen with
                {
                    IsLocal = isLocal,
                    IsDeleted = isLocal ? false : screen.IsDeleted,
                    Name = isLocal ? _identity.DeviceName : screen.Name
                };
            }
        }
    }

    private void CleanupInvalidLegacyBlocksLocked()
    {
        HashSet<string> realNames = _screens.Values
            .Where(screen => !screen.DeviceId.StartsWith("legacy:", StringComparison.OrdinalIgnoreCase) &&
                             !string.IsNullOrWhiteSpace(screen.Name))
            .Select(screen => NormalizeDeviceName(screen.Name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach ((string deviceId, ScreenLayoutBlock screen) in _screens.ToArray())
        {
            if (deviceId == _identity.DeviceId)
            {
                continue;
            }

            bool invalidLegacyDuplicate =
                deviceId.StartsWith("legacy:", StringComparison.OrdinalIgnoreCase) &&
                realNames.Contains(NormalizeDeviceName(screen.Name));
            bool duplicateEndpoint = !string.IsNullOrWhiteSpace(screen.Endpoint) &&
                _screens.Any(pair => pair.Key != deviceId &&
                                     !pair.Value.DeviceId.StartsWith("legacy:", StringComparison.OrdinalIgnoreCase) &&
                                     string.Equals(pair.Value.Endpoint, screen.Endpoint, StringComparison.OrdinalIgnoreCase));
            if (IsSelfAliasDeviceId(deviceId) || invalidLegacyDuplicate || duplicateEndpoint)
            {
                _screens.Remove(deviceId);
            }
        }
    }

    private ScreenLayoutBlock NormalizeIncomingBlock(ScreenLayoutBlock incoming, ScreenLayoutBlock? current)
    {
        bool isLocal = incoming.DeviceId == _identity.DeviceId;
        int width = Math.Max(incoming.Width, 1);
        int height = Math.Max(incoming.Height, 1);
        int deviceIndex = current?.DeviceIndex > 0
            ? current.DeviceIndex
            : isLocal ? _identity.DeviceIndex : NextDeviceIndex();
        return (current ?? incoming) with
        {
            Id = incoming.DeviceId,
            DeviceId = incoming.DeviceId,
            DeviceIndex = deviceIndex,
            Name = isLocal ? _identity.DeviceName : NormalizeDeviceName(incoming.Name),
            Width = isLocal ? current?.Width ?? width : width,
            Height = isLocal ? current?.Height ?? height : height,
            PhysicalWidth = isLocal ? current?.PhysicalWidth ?? incoming.PhysicalWidth : Math.Max(incoming.PhysicalWidth, width),
            PhysicalHeight = isLocal ? current?.PhysicalHeight ?? incoming.PhysicalHeight : Math.Max(incoming.PhysicalHeight, height),
            IsLocal = isLocal,
            IsDeleted = isLocal ? false : incoming.IsDeleted,
            Endpoint = string.IsNullOrWhiteSpace(incoming.Endpoint) ? current?.Endpoint ?? "" : incoming.Endpoint,
            UpdatedAt = incoming.UpdatedAt,
            UpdatedBy = incoming.UpdatedBy
        };
    }

    private string ResolveExistingDeviceIdLocked(string deviceId, string endpoint, string name, int width, int height)
    {
        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            ScreenLayoutBlock? byEndpoint = _screens.Values.FirstOrDefault(screen =>
                string.Equals(screen.Endpoint, endpoint, StringComparison.OrdinalIgnoreCase));
            if (byEndpoint is not null)
            {
                return byEndpoint.DeviceId;
            }
        }

        string normalizedName = NormalizeDeviceName(name);
        ScreenLayoutBlock? byName = _screens.Values.FirstOrDefault(screen =>
            !string.IsNullOrWhiteSpace(normalizedName) &&
            !screen.DeviceId.StartsWith("legacy:", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(NormalizeDeviceName(screen.Name), normalizedName, StringComparison.OrdinalIgnoreCase));
        return byName?.DeviceId ?? deviceId;
    }

    private void RemoveDuplicateEndpointBlocksLocked(string keepDeviceId, string endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return;
        }

        foreach ((string deviceId, ScreenLayoutBlock screen) in _screens.ToArray())
        {
            if (deviceId != keepDeviceId &&
                string.Equals(screen.Endpoint, endpoint, StringComparison.OrdinalIgnoreCase))
            {
                _screens.Remove(deviceId);
            }
        }
    }

    private int DefaultRemoteXLocked()
    {
        ScreenLayoutBlock local = _screens.GetValueOrDefault(_identity.DeviceId) ?? new ScreenLayoutBlock { Width = 1792 };
        return local.X + local.Width;
    }

    private int DefaultRemoteYLocked()
    {
        ScreenLayoutBlock local = _screens.GetValueOrDefault(_identity.DeviceId) ?? new ScreenLayoutBlock { Y = 200 };
        return local.Y;
    }

    private static ScreenLayoutBlock[] NormalizeForPeer(IEnumerable<ScreenLayoutBlock> screens, string peerDeviceId)
    {
        return [.. screens.Select(screen => screen with
        {
            IsLocal = !string.IsNullOrWhiteSpace(peerDeviceId) && screen.DeviceId == peerDeviceId
        })];
    }

    private static InputPacket PreparePacketForPeer(InputPacket packet, string peerDeviceId)
    {
        if (packet.Kind != InputPacketKind.LayoutSync)
        {
            return packet;
        }

        ScreenLayoutBlock[] nodes = packet.LayoutNodes.Length > 0 ? packet.LayoutNodes : packet.LayoutScreens;
        ScreenLayoutBlock[] peerNodes = NormalizeForPeer(nodes, peerDeviceId);
        return packet with
        {
            LayoutNodes = peerNodes,
            LayoutScreens = peerNodes
        };
    }

    private static bool IsSelfAliasDeviceId(string deviceId)
    {
        const string prefix = "inbound:";
        if (!deviceId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string value = deviceId[prefix.Length..].Trim();
        return GetLocalIPv4Addresses().Contains(value, StringComparer.OrdinalIgnoreCase);
    }

    private static string NormalizeDeviceName(string name)
    {
        return name
            .Replace("（本机）", "", StringComparison.OrdinalIgnoreCase)
            .Replace("(本机)", "", StringComparison.OrdinalIgnoreCase)
            .Trim();
    }

    private static IEnumerable<string> GetLocalIPv4Addresses()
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
                    yield return address.Address.ToString();
                }
            }
        }
    }

    private sealed record LayoutSenderRegistration(Func<InputPacket, CancellationToken, Task> Sender, string PeerDeviceId);

    private sealed record SenderRegistration(ConcurrentDictionary<Guid, LayoutSenderRegistration> Senders, Guid Id) : IDisposable
    {
        public void Dispose() => Senders.TryRemove(Id, out _);
    }

    private sealed record PersistedLayout(long LayoutVersion, ScreenLayoutBlock[] Screens);
}

internal sealed record LayoutSnapshot(long Version, string Hash, ScreenLayoutBlock[] Screens);
