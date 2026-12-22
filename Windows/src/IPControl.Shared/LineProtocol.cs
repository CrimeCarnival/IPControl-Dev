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

    public void StartHeartbeat(Func<InputPacket, CancellationToken, Task>? sendHeartbeatAsync = null)
    {
        if (_heartbeatTask is not null) return;
        sendHeartbeatAsync ??= SendAsync;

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

                if (elapsedSeconds > 30)
                {
                    try
                    {
                        await sendHeartbeatAsync(new InputPacket { Kind = InputPacketKind.Ping }, _heartbeatCts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        ConnectionDead?.Invoke();
                        return;
                    }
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

            Interlocked.Exchange(ref _lastReceiveTicks, DateTime.UtcNow.Ticks);

            if (string.IsNullOrWhiteSpace(line)) continue;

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

        X509Certificate2 cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));

        // Export + re-import to get a cert usable as a server certificate.
        if (OperatingSystem.IsWindows())
        {
            byte[] pfx = cert.Export(X509ContentType.Pkcs12);
            cert.Dispose();
            return new X509Certificate2(pfx, (string?)null, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.PersistKeySet);
        }

        return cert;
    }

    public async ValueTask DisposeAsync()
    {
        _heartbeatCts.Cancel();
        _client.Dispose();
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _reader?.Dispose();
            if (_writer is not null)
            {
                try { await _writer.DisposeAsync().ConfigureAwait(false); }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
                _writer = null;
            }
        }
        finally
        {
            _writeLock.Release();
            _heartbeatCts.Dispose();
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
    }
}
