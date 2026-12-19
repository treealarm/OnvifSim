using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http.Features;

namespace OnvifSim.Onvif;

// Lets one Kestrel listener serve both plain HTTP and HTTPS: it peeks the first byte of every
// accepted connection and wraps a TLS ClientHello (0x16) in SslStream with a certificate, marking
// the connection TLS so HttpRequest.IsHttps is true. Profile M requires RTSP over HTTPS on the same
// port as the web service (RTP/RTSP/HTTPS/TCP). A configured PFX certificate is used when given;
// otherwise an ephemeral self-signed one is generated per local address (localhost, the machine name
// and the IP the client connected to), so a client validating the certificate sees a matching SAN.
internal sealed class TlsSniffer(ILogger logger, string? certificatePath = null, string? certificatePassword = null)
{
    private static readonly ConcurrentDictionary<string, X509Certificate2> EphemeralCertificates = new(StringComparer.Ordinal);
    private readonly X509Certificate2? _configuredCertificate = LoadConfigured(certificatePath, certificatePassword);

    public ConnectionDelegate Middleware(ConnectionDelegate next) => async connection =>
    {
        try
        {
            if (await PeekFirstByteAsync(connection) != 0x16)
            {
                await next(connection);
                return;
            }
            var ssl = new SslStream(new DuplexPipeStream(connection.Transport), leaveInnerStreamOpen: true);
            try
            {
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = CertificateFor(connection),
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                }, connection.ConnectionClosed);
            }
            catch (Exception ex) when (ex is AuthenticationException or IOException or OperationCanceledException)
            {
                logger.LogDebug("TLS handshake from {Client} failed: {Reason}", connection.RemoteEndPoint, ex.Message);
                await ssl.DisposeAsync();
                return;
            }
            connection.Features.Set<ITlsConnectionFeature>(new TlsConnectionFeature());
            var transport = new TlsPipePair(ssl, connection.ConnectionClosed);
            connection.Transport = transport;
            await next(connection);
            await transport.CompleteAsync();
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ConnectionAbortedException)
        {
            logger.LogDebug("Connection from {Client} ended: {Reason}", connection.RemoteEndPoint, ex.Message);
        }
    };

    private static async ValueTask<byte> PeekFirstByteAsync(ConnectionContext connection)
    {
        var result = await connection.Transport.Input.ReadAsync(connection.ConnectionClosed);
        connection.Transport.Input.AdvanceTo(result.Buffer.Start, result.Buffer.Start);
        return result.Buffer.IsEmpty ? (byte)0 : result.Buffer.FirstSpan[0];
    }

    private static X509Certificate2 LoadConfigured(string? path, string? password)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (!File.Exists(path))
            throw new FileNotFoundException($"The configured HTTPS certificate '{path}' does not exist.", path);
        var certificate = X509CertificateLoader.LoadPkcs12FromFile(path, password);
        if (!certificate.HasPrivateKey)
            throw new InvalidOperationException($"The configured HTTPS certificate '{path}' has no private key.");
        return certificate;
    }

    private X509Certificate2 CertificateFor(ConnectionContext connection)
    {
        if (_configuredCertificate != null) return _configuredCertificate;
        IPAddress? local = (connection.LocalEndPoint as IPEndPoint)?.Address;
        if (local is { IsIPv4MappedToIPv6: true }) local = local.MapToIPv4();
        string key = local?.ToString() ?? "";
        return EphemeralCertificates.GetOrAdd(key, _ => CreateCertificate(local));
    }

    private static X509Certificate2 CreateCertificate(IPAddress? localAddress)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=OnvifSim", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        foreach (var name in new[] { Dns.GetHostName(), Environment.MachineName }.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try { names.AddDnsName(name); }
            catch (Exception ex) when (ex is ArgumentException or CryptographicException) { }
        }
        names.AddIpAddress(IPAddress.Loopback);
        names.AddIpAddress(IPAddress.IPv6Loopback);
        if (localAddress != null && !IPAddress.IsLoopback(localAddress)) names.AddIpAddress(localAddress);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null);
    }

    private sealed class TlsConnectionFeature : ITlsConnectionFeature
    {
        public X509Certificate2? ClientCertificate { get; set; }

        public Task<X509Certificate2?> GetClientCertificateAsync(CancellationToken cancellationToken) =>
            Task.FromResult<X509Certificate2?>(null);
    }

    // A Stream over an IDuplexPipe, the other direction of the adapter: SslStream reads from the
    // connection's plaintext transport and writes back to it.
    private sealed class DuplexPipeStream(IDuplexPipe pipe) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => pipe.Output.FlushAsync().AsTask().GetAwaiter().GetResult();

        public override Task FlushAsync(CancellationToken cancellationToken) => pipe.Output.FlushAsync(cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (true)
            {
                var result = await pipe.Input.ReadAsync(cancellationToken);
                var sequence = result.Buffer;
                if (sequence.IsEmpty)
                {
                    pipe.Input.AdvanceTo(sequence.Start, sequence.End);
                    if (result.IsCompleted) return 0;
                    continue;
                }
                int length = (int)Math.Min(buffer.Length, sequence.Length);
                sequence.Slice(0, length).CopyTo(buffer.Span);
                pipe.Input.AdvanceTo(sequence.GetPosition(length));
                return length;
            }
        }

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await pipe.Output.WriteAsync(buffer, cancellationToken);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }

    // The decrypted side of the TLS connection that Kestrel's HTTP stack reads and writes: two pipes
    // pumped through SslStream.
    private sealed class TlsPipePair : IDuplexPipe
    {
        private readonly Pipe _input = new(new PipeOptions(useSynchronizationContext: false));
        private readonly Pipe _output = new(new PipeOptions(useSynchronizationContext: false));
        private readonly SslStream _ssl;
        private readonly Task _writeTask;

        public TlsPipePair(SslStream ssl, CancellationToken closed)
        {
            _ssl = ssl;
            _ = ReadPumpAsync(closed);
            _writeTask = WritePumpAsync(closed);
        }

        public PipeReader Input => _input.Reader;
        public PipeWriter Output => _output.Writer;

        public async Task CompleteAsync()
        {
            await Task.WhenAny(_writeTask, Task.Delay(TimeSpan.FromSeconds(5)));
            CompleteWriter(_input.Writer);
            _output.Reader.CancelPendingRead();
            await _ssl.DisposeAsync();
        }

        private static void CompleteWriter(PipeWriter writer, Exception? error = null)
        {
            try { writer.Complete(error); }
            catch (InvalidOperationException) { }
        }

        private async Task ReadPumpAsync(CancellationToken closed)
        {
            try
            {
                while (true)
                {
                    var memory = _input.Writer.GetMemory(16 * 1024);
                    int read = await _ssl.ReadAsync(memory, closed);
                    if (read == 0) break;
                    _input.Writer.Advance(read);
                    await _input.Writer.FlushAsync(closed);
                }
                _input.Writer.Complete();
            }
            catch (Exception ex)
            {
                CompleteWriter(_input.Writer, ex is OperationCanceledException or IOException ? null : ex);
            }
        }

        private async Task WritePumpAsync(CancellationToken closed)
        {
            try
            {
                while (true)
                {
                    var result = await _output.Reader.ReadAsync(closed);
                    var sequence = result.Buffer;
                    if (!sequence.IsEmpty)
                    {
                        foreach (var segment in sequence) await _ssl.WriteAsync(segment, closed);
                        await _ssl.FlushAsync(closed);
                    }
                    _output.Reader.AdvanceTo(sequence.End);
                    if (result.IsCompleted) break;
                }
                try { await _ssl.ShutdownAsync(); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                _output.Reader.Complete();
            }
        }
    }
}
