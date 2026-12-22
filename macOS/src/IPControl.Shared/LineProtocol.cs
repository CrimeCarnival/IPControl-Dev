using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace IPControl.Shared;

public sealed class LineProtocol : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    private readonly TcpClient _client;
    private readonly bool _useTls;
    private Stream _stream;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _heartbeatCts = new();
    private Task? _heartbeatTask;
    private long _lastReceiveTicks = DateTime.UtcNow.Ticks;
    private long _lastReceiveClockUpdateTicks = DateTime.UtcNow.Ticks;

    public bool IsTls { get; private set; }

    public event Action? ConnectionDead;

    public LineProtocol(TcpClient client, bool useTls = false)
    {
        _client = client;
        _useTls = useTls;
        _stream = client.GetStream();
    }

    public async Task InitializeAsync(bool isHost, CancellationToken cancellationToken = default)
    {
        if (!_useTls)
        {
            InitializeStreams();
            return;
        }

        if (isHost)
        {
            X509Certificate2 cert = CreateSelfSignedCertificate();
            SslStream ssl = new(_client.GetStream(), leaveInnerStreamOpen: true);
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = cert,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, cancellationToken).ConfigureAwait(false);
            _stream = ssl;
            IsTls = true;
        }
        else
        {
            SslStream ssl = new(_client.GetStream(), leaveInnerStreamOpen: true,
                (sender, cert, chain, errors) => true);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "ipcontrol",
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, cancellationToken).ConfigureAwait(false);
            _stream = ssl;
            IsTls = true;
        }

        InitializeStreams();
    }

    public void StartHeartbeat()
    {
        if (_heartbeatTask is not null) return;

        _heartbeatTask = Task.Run(async () =>
        {
            while (!_heartbeatCts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), _heartbeatCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                long elapsedTicks = DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastReceiveTicks);
                double elapsedSeconds = elapsedTicks / (double)TimeSpan.TicksPerSecond;

                if (elapsedSeconds > 60)
                {
                    ConnectionDead?.Invoke();
                    return;
                }

                try
                {
                    // Keep the JSON control session active even while high-rate
                    // keyboard/mouse traffic is using the binary side channel.
                    await SendAsync(new InputPacket { Kind = InputPacketKind.Ping }).ConfigureAwait(false);
                }
                catch
                {
                    ConnectionDead?.Invoke();
                    return;
                }
            }
        });
    }

    public string? GetRemoteCertificateFingerprint()
    {
        if (_stream is not SslStream ssl || ssl.RemoteCertificate is not X509Certificate2 cert)
            return null;

        byte[] hash = SHA256.HashData(cert.RawData);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public async Task SendAsync(InputPacket packet, CancellationToken cancellationToken = default)
    {
        string line = JsonSerializer.Serialize(packet, JsonOptions);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_writer is null)
                throw new InvalidOperationException("LineProtocol not initialized. Call InitializeAsync first.");
            await _writer.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    public async IAsyncEnumerable<InputPacket> ReadPacketsAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (_reader is null)
                throw new InvalidOperationException("LineProtocol not initialized. Call InitializeAsync first.");

            string? line;
            try { line = await _reader.ReadLineAsync(cancellationToken).ConfigureAwait(false); }
            catch (IOException) { yield break; }
            catch (OperationCanceledException) { yield break; }

            if (line is null) yield break;

            if (string.IsNullOrWhiteSpace(line)) continue;

            InputPacket? fastPacket = TryParseMouseMovePacket(line);
            if (fastPacket is not null)
            {
                TouchReceiveClock(throttled: true);
                yield return fastPacket;
                continue;
            }

            TouchReceiveClock(throttled: false);

            InputPacket? lowLatencyPacket = TryParseLowLatencyInputPacket(line);
            if (lowLatencyPacket is not null)
            {
                yield return lowLatencyPacket;
                continue;
            }

            InputPacket? packet;
            try
            {
                packet = JsonSerializer.Deserialize<InputPacket>(line, JsonOptions);
            }
            catch (JsonException)
            {
                continue;
            }
            if (packet is null) continue;

            if (packet.Kind == InputPacketKind.Ping)
            {
                await SendAsync(new InputPacket { Kind = InputPacketKind.Pong }, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (packet.Kind == InputPacketKind.Pong) continue;

            yield return packet;
        }
    }

    private void TouchReceiveClock(bool throttled)
    {
        long now = DateTime.UtcNow.Ticks;
        if (throttled)
        {
            long previous = Interlocked.Read(ref _lastReceiveClockUpdateTicks);
            if (now - previous < TimeSpan.TicksPerSecond / 4)
            {
                return;
            }

            Interlocked.Exchange(ref _lastReceiveClockUpdateTicks, now);
        }

        Interlocked.Exchange(ref _lastReceiveTicks, now);
    }

    private static InputPacket? TryParseMouseMovePacket(string line)
    {
        if (!line.Contains("\"kind\":\"MouseMove\"", StringComparison.Ordinal))
        {
            return null;
        }

        bool isAbsolute = TryReadBool(line, "\"isAbsolute\":", out bool absolute) && absolute;
        if (isAbsolute)
        {
            return new InputPacket
            {
                Kind = InputPacketKind.MouseMove,
                X = TryReadDouble(line, "\"x\":", out double x) ? x : 0,
                Y = TryReadDouble(line, "\"y\":", out double y) ? y : 0,
                IsAbsolute = true
            };
        }

        return new InputPacket
        {
            Kind = InputPacketKind.MouseMove,
            DeltaX = TryReadInt(line, "\"deltaX\":", out int deltaX) ? deltaX : 0,
            DeltaY = TryReadInt(line, "\"deltaY\":", out int deltaY) ? deltaY : 0
        };
    }

    private static InputPacket? TryParseLowLatencyInputPacket(string line)
    {
        if (line.Contains("\"kind\":\"MouseButton\"", StringComparison.Ordinal))
        {
            string button = TryReadString(line, "\"button\":", out string buttonText)
                ? NormalizeButton(buttonText)
                : TryReadInt(line, "\"button\":", out int buttonNumber)
                    ? NormalizeButton(buttonNumber.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    : "";
            if (button.Length == 0) return null;
            return new InputPacket
            {
                Kind = InputPacketKind.MouseButton,
                Button = button,
                IsDown = TryReadFlexibleBool(line, "\"isDown\":", out bool isDown) && isDown
            };
        }

        if (line.Contains("\"kind\":\"Key\"", StringComparison.Ordinal))
        {
            return new InputPacket
            {
                Kind = InputPacketKind.Key,
                KeyCode = TryReadInt(line, "\"keyCode\":", out int keyCode) ? keyCode : 0,
                ScanCode = TryReadInt(line, "\"scanCode\":", out int scanCode) ? scanCode : 0,
                IsExtendedKey = TryReadFlexibleBool(line, "\"isExtendedKey\":", out bool extended) && extended,
                IsDown = TryReadFlexibleBool(line, "\"isDown\":", out bool isDown) && isDown
            };
        }

        if (line.Contains("\"kind\":\"MouseWheel\"", StringComparison.Ordinal))
        {
            return new InputPacket
            {
                Kind = InputPacketKind.MouseWheel,
                WheelDelta = TryReadInt(line, "\"wheelDelta\":", out int wheelDelta) ? wheelDelta : 0
            };
        }

        if (line.Contains("\"kind\":\"Release\"", StringComparison.Ordinal))
        {
            return new InputPacket { Kind = InputPacketKind.Release };
        }

        return null;
    }

    private static bool TryReadInt(string line, string key, out int value)
    {
        value = 0;
        if (!TryReadNumberSpan(line, key, out ReadOnlySpan<char> span)) return false;
        return int.TryParse(span, out value);
    }

    private static bool TryReadDouble(string line, string key, out double value)
    {
        value = 0;
        if (!TryReadNumberSpan(line, key, out ReadOnlySpan<char> span)) return false;
        return double.TryParse(span, System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    private static bool TryReadBool(string line, string key, out bool value)
    {
        value = false;
        int start = line.IndexOf(key, StringComparison.Ordinal);
        if (start < 0) return false;
        start += key.Length;
        if (line.AsSpan(start).StartsWith("true", StringComparison.Ordinal))
        {
            value = true;
            return true;
        }
        if (line.AsSpan(start).StartsWith("false", StringComparison.Ordinal))
        {
            value = false;
            return true;
        }
        return false;
    }

    private static bool TryReadFlexibleBool(string line, string key, out bool value)
    {
        if (TryReadBool(line, key, out value)) return true;
        if (TryReadInt(line, key, out int numeric))
        {
            value = numeric != 0;
            return true;
        }
        return false;
    }

    private static bool TryReadString(string line, string key, out string value)
    {
        value = "";
        int start = line.IndexOf(key, StringComparison.Ordinal);
        if (start < 0) return false;
        start += key.Length;
        while (start < line.Length && char.IsWhiteSpace(line[start])) start++;
        if (start >= line.Length || line[start] != '"') return false;
        start++;
        StringBuilder builder = new();
        bool escaped = false;
        for (int i = start; i < line.Length; i++)
        {
            char c = line[i];
            if (escaped)
            {
                builder.Append(c);
                escaped = false;
                continue;
            }
            if (c == '\\')
            {
                escaped = true;
                continue;
            }
            if (c == '"')
            {
                value = builder.ToString();
                return true;
            }
            builder.Append(c);
        }
        return false;
    }

    private static string NormalizeButton(string button)
    {
        return button.Trim().ToLowerInvariant() switch
        {
            "0" or "left" or "leftbutton" or "primary" => "left",
            "1" or "right" or "rightbutton" or "secondary" => "right",
            "2" or "middle" or "middlebutton" or "center" or "wheel" => "middle",
            _ => ""
        };
    }

    private static bool TryReadNumberSpan(string line, string key, out ReadOnlySpan<char> span)
    {
        span = default;
        int start = line.IndexOf(key, StringComparison.Ordinal);
        if (start < 0) return false;
        start += key.Length;
        int end = start;
        while (end < line.Length && line[end] is '-' or '+' or '.' or >= '0' and <= '9')
        {
            end++;
        }
        if (end == start) return false;
        span = line.AsSpan(start, end - start);
        return true;
    }

    private void InitializeStreams()
    {
        _reader = new StreamReader(_stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        _writer = new StreamWriter(_stream, new UTF8Encoding(false), leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n"
        };
    }

    private static X509Certificate2 CreateSelfSignedCertificate()
    {
        using RSA rsa = RSA.Create(2048);
        CertificateRequest req = new("CN=IPControl", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));

        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
    }

    public async ValueTask DisposeAsync()
    {
        _heartbeatCts.Cancel();
        _heartbeatCts.Dispose();
        _writeLock.Dispose();
        _reader?.Dispose();
        if (_writer is not null) await _writer.DisposeAsync().ConfigureAwait(false);
        await _stream.DisposeAsync().ConfigureAwait(false);
        _client.Dispose();
    }
}
