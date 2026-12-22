using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using IPControl.Shared;

namespace IPControl.Host;

internal sealed class BinaryInputChannel : IAsyncDisposable
{
    private static readonly byte[] HandshakePrefix = Encoding.ASCII.GetBytes("IPCONTROL_INPUT_V1 ");
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private int _sequence;
    private bool _disposed;

    private BinaryInputChannel(TcpClient tcp)
    {
        _tcp = tcp;
        _stream = tcp.GetStream();
    }

    public bool IsConnected => !_disposed && _tcp.Connected;

    public static async Task<BinaryInputChannel?> ConnectAsync(
        string host,
        int controlPort,
        string challenge,
        CancellationToken cancellationToken)
    {
        int inputPort = controlPort + 1;
        if (inputPort > 65535) return null;

        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(450));

        TcpClient tcp = new();
        try
        {
            await tcp.ConnectAsync(host, inputPort, timeoutCts.Token).ConfigureAwait(false);
            ConfigureTcp(tcp);

            BinaryInputChannel channel = new(tcp);
            if (!await channel.HandshakeAsync(challenge, timeoutCts.Token).ConfigureAwait(false))
            {
                await channel.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            return channel;
        }
        catch
        {
            tcp.Dispose();
            return null;
        }
    }

    public async ValueTask SendAsync(InputPacket packet, CancellationToken cancellationToken)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(BinaryInputChannel));
        if (!TryEncode(packet, out byte[] frame)) throw new InvalidOperationException("Packet is not supported by binary input channel.");
        await _stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
    }

    public static bool Supports(InputPacket packet) => packet.Kind is
        InputPacketKind.MouseMove or
        InputPacketKind.MouseButton or
        InputPacketKind.MouseWheel or
        InputPacketKind.Key or
        InputPacketKind.Release;

    private async Task<bool> HandshakeAsync(string challenge, CancellationToken cancellationToken)
    {
        byte[] challengeBytes = Encoding.ASCII.GetBytes(challenge);
        byte[] line = new byte[HandshakePrefix.Length + challengeBytes.Length + 1];
        HandshakePrefix.CopyTo(line, 0);
        challengeBytes.CopyTo(line, HandshakePrefix.Length);
        line[^1] = (byte)'\n';
        await _stream.WriteAsync(line, cancellationToken).ConfigureAwait(false);

        byte[] response = new byte[3];
        int read = 0;
        while (read < response.Length)
        {
            int count = await _stream.ReadAsync(response.AsMemory(read, response.Length - read), cancellationToken).ConfigureAwait(false);
            if (count == 0) return false;
            read += count;
        }

        return response[0] == (byte)'O' && response[1] == (byte)'K' && response[2] == (byte)'\n';
    }

    private bool TryEncode(InputPacket packet, out byte[] frame)
    {
        frame = new byte[20];
        frame[0] = PacketType(packet);
        frame[1] = Flags(packet);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4, 4), PrimaryValue(packet));
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(8, 4), SecondaryValue(packet));
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(12, 4), TertiaryValue(packet));
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(16, 4), Interlocked.Increment(ref _sequence));
        return frame[0] != 0;
    }

    private static byte PacketType(InputPacket packet) => packet.Kind switch
    {
        InputPacketKind.MouseMove when packet.IsAbsolute => 2,
        InputPacketKind.MouseMove => 1,
        InputPacketKind.MouseButton => 3,
        InputPacketKind.MouseWheel => 4,
        InputPacketKind.Key => 5,
        InputPacketKind.Release => 6,
        _ => 0
    };

    private static byte Flags(InputPacket packet) => packet.IsDown ? (byte)1 : (byte)0;

    private static int PrimaryValue(InputPacket packet) => packet.Kind switch
    {
        InputPacketKind.MouseMove when packet.IsAbsolute => (int)Math.Round(packet.X),
        InputPacketKind.MouseMove => packet.DeltaX,
        InputPacketKind.MouseButton => ButtonCode(packet.Button),
        InputPacketKind.MouseWheel => packet.WheelDelta,
        InputPacketKind.Key => packet.KeyCode,
        _ => 0
    };

    private static int SecondaryValue(InputPacket packet) => packet.Kind switch
    {
        InputPacketKind.MouseMove when packet.IsAbsolute => (int)Math.Round(packet.Y),
        InputPacketKind.MouseMove => packet.DeltaY,
        InputPacketKind.MouseButton => packet.IsDown ? 1 : 0,
        InputPacketKind.Key => packet.IsDown ? 1 : 0,
        _ => 0
    };

    private static int TertiaryValue(InputPacket packet) => packet.Kind switch
    {
        InputPacketKind.Key => EncodeKeyMetadata(packet),
        _ => packet.IsAbsolute ? 1 : 0
    };

    private static int EncodeKeyMetadata(InputPacket packet)
    {
        int metadata = packet.ScanCode & 0xffff;
        if (packet.IsExtendedKey)
        {
            metadata |= 1 << 16;
        }
        return metadata;
    }

    private static int ButtonCode(string button) => button.ToLowerInvariant() switch
    {
        "left" => 1,
        "right" => 2,
        "middle" => 3,
        _ => 0
    };

    private static void ConfigureTcp(TcpClient tcp)
    {
        tcp.NoDelay = true;
        tcp.Client.NoDelay = true;
        tcp.SendBufferSize = 16 * 1024;
        tcp.ReceiveBufferSize = 4 * 1024;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _stream.DisposeAsync().ConfigureAwait(false);
        _tcp.Dispose();
    }
}
