using System.Buffers.Binary;
using System.Net.Sockets;
using IPControl.Shared;

namespace IPControl.Agent;

internal static class BinaryInputProtocol
{
    public const int Version = 2;

    private static readonly byte[] ShortMagic = "IPCBIN1\n"u8.ToArray();
    private static readonly byte[] LongMagic = "IPCONTROL_BINARY_V1\n"u8.ToArray();

    public static bool IsLikelyBinaryChannel(TcpClient client)
    {
        Socket socket = client.Client;
        if (!socket.Poll(80_000, SelectMode.SelectRead))
        {
            return false;
        }

        Span<byte> buffer = stackalloc byte[32];
        int read;
        try
        {
            read = socket.Receive(buffer, SocketFlags.Peek);
        }
        catch (SocketException)
        {
            return false;
        }

        return read >= 7 &&
            (StartsWith(buffer[..read], ShortMagic) || StartsWith(buffer[..read], LongMagic));
    }

    public static async Task RunAsync(
        TcpClient client,
        IInputInjector injector,
        MacControlLockService controlLock,
        AgentRuntimeStatus status,
        InputDiagnostics diagnostics,
        CancellationToken cancellationToken = default)
    {
        await using NetworkStream stream = client.GetStream();
        await ConsumeMagicAsync(stream, cancellationToken).ConfigureAwait(false);

        byte[] buffer = new byte[16];
        while (!cancellationToken.IsCancellationRequested)
        {
            int kind = await ReadByteAsync(stream, cancellationToken).ConfigureAwait(false);
            if (kind < 0)
            {
                return;
            }

            InputPacket? packet = kind switch
            {
                1 => await ReadRelativeMouseMoveAsync(stream, buffer, cancellationToken).ConfigureAwait(false),
                2 => await ReadAbsoluteMouseMoveAsync(stream, buffer, cancellationToken).ConfigureAwait(false),
                3 => await ReadMouseButtonAsync(stream, buffer, cancellationToken).ConfigureAwait(false),
                4 => await ReadMouseWheelAsync(stream, buffer, cancellationToken).ConfigureAwait(false),
                5 => await ReadKeyAsync(stream, buffer, cancellationToken).ConfigureAwait(false),
                6 => new InputPacket { Kind = InputPacketKind.Release },
                _ => null
            };

            if (packet is null)
            {
                return;
            }

            if (!controlLock.TryAcceptRemoteInput(packet))
            {
                continue;
            }

            diagnostics.PacketReceived();
            status.PacketReceived(packet.Kind);
            await injector.ApplyAsync(packet).ConfigureAwait(false);
            if (packet.Kind == InputPacketKind.Release)
            {
                controlLock.NotifyRemoteInputRelease();
            }
        }
    }

    private static async Task<InputPacket?> ReadRelativeMouseMoveAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        if (!await ReadExactAsync(stream, buffer.AsMemory(0, 4), cancellationToken).ConfigureAwait(false)) return null;
        return new InputPacket
        {
            Kind = InputPacketKind.MouseMove,
            DeltaX = BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(0, 2)),
            DeltaY = BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(2, 2))
        };
    }

    private static async Task<InputPacket?> ReadAbsoluteMouseMoveAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        if (!await ReadExactAsync(stream, buffer.AsMemory(0, 8), cancellationToken).ConfigureAwait(false)) return null;
        return new InputPacket
        {
            Kind = InputPacketKind.MouseMove,
            X = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(0, 4)),
            Y = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(4, 4)),
            IsAbsolute = true
        };
    }

    private static async Task<InputPacket?> ReadMouseButtonAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        if (!await ReadExactAsync(stream, buffer.AsMemory(0, 2), cancellationToken).ConfigureAwait(false)) return null;
        string button = buffer[0] switch
        {
            0 => "left",
            1 => "right",
            2 => "middle",
            _ => ""
        };
        if (button.Length == 0) return null;
        return new InputPacket { Kind = InputPacketKind.MouseButton, Button = button, IsDown = buffer[1] != 0 };
    }

    private static async Task<InputPacket?> ReadMouseWheelAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        if (!await ReadExactAsync(stream, buffer.AsMemory(0, 2), cancellationToken).ConfigureAwait(false)) return null;
        return new InputPacket
        {
            Kind = InputPacketKind.MouseWheel,
            WheelDelta = BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(0, 2))
        };
    }

    private static async Task<InputPacket?> ReadKeyAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        if (!await ReadExactAsync(stream, buffer.AsMemory(0, 5), cancellationToken).ConfigureAwait(false)) return null;
        return new InputPacket
        {
            Kind = InputPacketKind.Key,
            KeyCode = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(0, 2)),
            ScanCode = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(2, 2)),
            IsDown = buffer[4] != 0
        };
    }

    private static async Task ConsumeMagicAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[] first = new byte[ShortMagic.Length];
        if (!await ReadExactAsync(stream, first, cancellationToken).ConfigureAwait(false))
        {
            throw new IOException("Binary channel closed before magic was received.");
        }

        if (first.AsSpan().SequenceEqual(ShortMagic))
        {
            return;
        }

        byte[] rest = new byte[LongMagic.Length - ShortMagic.Length];
        if (!await ReadExactAsync(stream, rest, cancellationToken).ConfigureAwait(false))
        {
            throw new IOException("Binary channel closed before full magic was received.");
        }

        byte[] combined = new byte[LongMagic.Length];
        first.CopyTo(combined, 0);
        rest.CopyTo(combined, first.Length);
        if (!combined.AsSpan().SequenceEqual(LongMagic))
        {
            throw new InvalidDataException("Invalid binary input magic.");
        }
    }

    private static async Task<int> ReadByteAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[] one = new byte[1];
        int read = await stream.ReadAsync(one, cancellationToken).ConfigureAwait(false);
        return read == 0 ? -1 : one[0];
    }

    private static async Task<bool> ReadExactAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer[offset..], cancellationToken).ConfigureAwait(false);
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }

    private static bool StartsWith(ReadOnlySpan<byte> value, ReadOnlySpan<byte> prefix)
    {
        return value.Length >= prefix.Length && value[..prefix.Length].SequenceEqual(prefix);
    }
}
