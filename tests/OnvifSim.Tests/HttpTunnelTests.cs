using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OnvifSim.Onvif;
using OnvifSim.Rtsp;
using OnvifSim.World;

namespace OnvifSim.Tests;

// An RTSP-over-HTTP client as ONVIF Streaming / Apple's RTSP over HTTP describe it: a GET tunnel
// receives the raw RTSP responses and interleaved RTP, while each POST carries one base64-encoded
// RTSP request. Works over plain HTTP and over TLS on the same port.
public sealed class HttpTunnelClient : IAsyncDisposable
{
    private const string ContentType = "application/x-rtsp-tunnelled";
    private readonly TcpClient _getTcp;
    private readonly Stream _getStream;
    private readonly int _port;
    private readonly bool _tls;
    private readonly string _path;
    private readonly string _cookie;
    private readonly byte[] _buffer = new byte[256 * 1024];
    private readonly Queue<(int Channel, byte[] Data)> _interleaved = new();
    private int _start, _end, _cseq;
    private string? _digestNonce;

    private HttpTunnelClient(TcpClient getTcp, Stream getStream, int port, bool tls, string path, string cookie)
    {
        _getTcp = getTcp;
        _getStream = getStream;
        _port = port;
        _tls = tls;
        _path = path;
        _cookie = cookie;
    }

    public string? Username { get; set; }
    public string? Password { get; set; }

    public static async Task<HttpTunnelClient> ConnectAsync(int port, string path, bool tls, string cookie = "tunnel")
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", port);
        Stream stream = tcp.GetStream();
        if (tls)
        {
            var ssl = new SslStream(stream, false, (_, _, _, errors) =>
                (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None);
            await ssl.AuthenticateAsClientAsync("127.0.0.1");
            stream = ssl;
        }
        var client = new HttpTunnelClient(tcp, stream, port, tls, path, cookie);
        string host = $"127.0.0.1:{port}";
        string request = $"GET /{path} HTTP/1.1\r\nHost: {host}\r\nAccept: {ContentType}\r\nX-SessionCookie: {cookie}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        var header = await client.ReadHttpHeaderAsync();
        if (!header.StartsWith("HTTP/1.1 200", StringComparison.Ordinal) || !header.Contains(ContentType, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Unexpected tunnel response: {header}");
        return client;
    }

    public async Task<RtspTestResponse> RequestAsync(string method, string url, params (string Name, string Value)[] headers)
    {
        var response = await SendAsync(method, url, headers);
        if (response.Status != 401 || Username == null) return response;
        var digest = response.Headers("WWW-Authenticate").First(h => h.StartsWith("Digest "));
        _digestNonce = digest.Split("nonce=\"")[1].Split('"')[0];
        return await SendAsync(method, url, headers);
    }

    public async Task<(int Channel, byte[] Data)> ReadPacketAsync() =>
        _interleaved.Count > 0 ? _interleaved.Dequeue() : await ReadInterleavedPacketAsync();

    public async Task<List<byte[]>> ReadFrameAsync(int channel)
    {
        var packets = new List<byte[]>();
        while (true)
        {
            var (packetChannel, data) = await ReadPacketAsync();
            if (packetChannel != channel || (packetChannel & 1) == 1) continue;
            packets.Add(data);
            if ((data[1] & 0x80) != 0) return packets;
        }
    }

    // Reads the GET stream until the server closes the tunnel.
    public async Task WaitForCloseAsync(TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            while (await _getStream.ReadAsync(_buffer.AsMemory(), cts.Token) > 0) { }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _getStream.DisposeAsync();
        _getTcp.Dispose();
    }

    private async Task<RtspTestResponse> SendAsync(string method, string url, (string Name, string Value)[] headers)
    {
        var request = new StringBuilder($"{method} {url} RTSP/1.0\r\nCSeq: {++_cseq}\r\n");
        foreach (var (name, value) in headers) request.Append($"{name}: {value}\r\n");
        if (Username != null && _digestNonce != null)
            request.Append($"Authorization: {DigestHeader(method, url)}\r\n");
        request.Append("\r\n");
        string body = Convert.ToBase64String(Encoding.ASCII.GetBytes(request.ToString()));

        using var postTcp = new TcpClient();
        await postTcp.ConnectAsync("127.0.0.1", _port);
        Stream post = postTcp.GetStream();
        if (_tls)
        {
            var ssl = new SslStream(post, false, (_, _, _, errors) =>
                (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None);
            await ssl.AuthenticateAsClientAsync("127.0.0.1");
            post = ssl;
        }
        string host = $"127.0.0.1:{_port}";
        string http = $"POST /{_path} HTTP/1.1\r\nHost: {host}\r\nContent-Type: {ContentType}\r\n" +
                      $"X-SessionCookie: {_cookie}\r\nContent-Length: {Encoding.ASCII.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";
        await post.WriteAsync(Encoding.ASCII.GetBytes(http));
        var postResponse = await ReadHttpHeaderAsync(post);
        if (!postResponse.StartsWith("HTTP/1.1 200", StringComparison.Ordinal))
            throw new InvalidDataException($"Unexpected POST response: {postResponse}");
        return await ReadResponseAsync();
    }

    private string DigestHeader(string method, string uri)
    {
        static string Md5(string s) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(s)));
        string response = Md5($"{Md5($"{Username}:OnvifSim:{Password}")}:{_digestNonce}:{Md5($"{method}:{uri}")}");
        return $"Digest username=\"{Username}\", realm=\"OnvifSim\", nonce=\"{_digestNonce}\", uri=\"{uri}\", response=\"{response}\"";
    }

    private async Task<string> ReadHttpHeaderAsync(Stream? stream = null)
    {
        stream ??= _getStream;
        var bytes = new List<byte>();
        while (true)
        {
            var one = new byte[1];
            int read = await stream.ReadAsync(one).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            if (read == 0) throw new EndOfStreamException("The server closed the HTTP connection.");
            bytes.Add(one[0]);
            if (bytes.Count >= 4 && bytes[^4] == '\r' && bytes[^3] == '\n' && bytes[^2] == '\r' && bytes[^1] == '\n')
                return Encoding.ASCII.GetString(bytes.ToArray());
        }
    }

    private async Task<RtspTestResponse> ReadResponseAsync()
    {
        while (true)
        {
            if (await PeekByteAsync() == '$')
            {
                _interleaved.Enqueue(await ReadInterleavedPacketAsync());
                continue;
            }
            var statusLine = await ReadLineAsync();
            var headers = new List<(string, string)>();
            for (var line = await ReadLineAsync(); line.Length > 0; line = await ReadLineAsync())
            {
                int colon = line.IndexOf(':');
                headers.Add((line[..colon].Trim(), line[(colon + 1)..].Trim()));
            }
            int length = int.Parse(headers.FirstOrDefault(h => h.Item1 == "Content-Length").Item2 ?? "0");
            var body = Encoding.UTF8.GetString(await ReadExactAsync(length));
            return new RtspTestResponse(int.Parse(statusLine.Split(' ')[1]), headers, body);
        }
    }

    private async Task<(int Channel, byte[] Data)> ReadInterleavedPacketAsync()
    {
        var framing = await ReadExactAsync(4);
        if (framing[0] != '$') throw new InvalidDataException("Expected an interleaved packet.");
        return (framing[1], await ReadExactAsync(framing[2] << 8 | framing[3]));
    }

    private async Task<string> ReadLineAsync()
    {
        var line = new StringBuilder();
        while (true)
        {
            byte b = (await ReadExactAsync(1))[0];
            if (b == '\n') return line.ToString().TrimEnd('\r');
            line.Append((char)b);
        }
    }

    private async Task<byte> PeekByteAsync()
    {
        await FillAsync(1);
        return _buffer[_start];
    }

    private async Task<byte[]> ReadExactAsync(int count)
    {
        await FillAsync(count);
        var result = _buffer.AsSpan(_start, count).ToArray();
        _start += count;
        return result;
    }

    private async Task FillAsync(int count)
    {
        if (_end - _start >= count) return;
        Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
        _end -= _start;
        _start = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (_end < count)
        {
            int n = await _getStream.ReadAsync(_buffer.AsMemory(_end), timeout.Token);
            if (n == 0) throw new EndOfStreamException("The server closed the connection.");
            _end += n;
        }
    }
}

public class HttpTunnelTests(SimFactory factory) : IClassFixture<SimFactory>, IAsyncLifetime
{
    private const string RadarId = RadarOnvifTest.RadarId;
    private const string MetadataTrack = RadarTestSupport.MetadataTrack;
    private const string Interleaved = "RTP/AVP/TCP;unicast;interleaved=0-1";
    private const string TunnelContentType = "application/x-rtsp-tunnelled";
    private const string SessionHeader = "Session";
    private const string TransportHeader = "Transport";
    private const string DescribeMethod = "DESCRIBE";
    private const string SetupMethod = "SETUP";
    private const string PlayMethod = "PLAY";
    private const string TeardownMethod = "TEARDOWN";
    private const string VideoTrack = RadarTestSupport.VideoTrack;
    private const string RadarUser = RadarOnvifTest.RadarUser;
    private const string RadarPassword = RadarOnvifTest.RadarPassword;

    private WorldStore Store => factory.Services.GetRequiredService<WorldStore>();
    private int OnvifPort => RadarOnvifTest.PortOf(factory);
    private int RtspPort => factory.Services.GetRequiredService<RtspServer>().Port;

    public async Task InitializeAsync()
    {
        _ = factory.Services;
        Store.Update(w =>
        {
            if (!w.Radars.Any(r => r.Id == RadarId))
                w.Radars.Add(new RadarModel { Id = RadarId, Name = RadarOnvifTest.RadarName });
        });
        await RadarOnvifTest.WaitForPortAsync(factory);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task GetStreamUri_RtspOverHttp_UsesTheOnvifPortAndTheTunnelPlaysMetadata()
    {
        var uri = await StreamUriAsync();
        Assert.Equal($"http://127.0.0.1:{OnvifPort}/{RadarId}", uri);

        await using var tunnel = await HttpTunnelClient.ConnectAsync(OnvifPort, RadarId, tls: false);
        var url = $"rtsp://127.0.0.1:{RtspPort}/{RadarId}";
        var describe = await tunnel.RequestAsync(DescribeMethod, url);
        Assert.Equal(200, describe.Status);
        Assert.Contains(MetadataTrack, describe.Body, StringComparison.Ordinal);

        var setup = await tunnel.RequestAsync(SetupMethod, $"{url}/{MetadataTrack}", (TransportHeader, Interleaved));
        Assert.Equal(200, setup.Status);
        Assert.NotNull(setup.SessionId);
        Assert.Equal(200, (await tunnel.RequestAsync(PlayMethod, url, (SessionHeader, setup.SessionId!))).Status);

        var frame = await tunnel.ReadFrameAsync(channel: 0).WaitAsync(RadarTestSupport.WaitTimeout);
        var document = RadarTestSupport.ParseMetadata(frame);
        Assert.Equal("MetadataStream", document.Root!.Name.LocalName);
        Assert.Equal(200, (await tunnel.RequestAsync(TeardownMethod, url, (SessionHeader, setup.SessionId!))).Status);
    }

    [Fact]
    public async Task Tunnel_WorksOverHttpsOnTheSamePortAndGetStreamUriIsHttps()
    {
        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, errors) =>
                (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None,
        };
        using var client = new HttpClient(handler);
        var uri = await StreamUriOverHttpsAsync(client);
        Assert.Equal($"https://127.0.0.1:{OnvifPort}/{RadarId}", uri);

        await using var tunnel = await HttpTunnelClient.ConnectAsync(OnvifPort, RadarId, tls: true);
        var url = $"rtsp://127.0.0.1:{RtspPort}/{RadarId}";
        Assert.Equal(200, (await tunnel.RequestAsync(DescribeMethod, url)).Status);
        var setup = await tunnel.RequestAsync(SetupMethod, $"{url}/{MetadataTrack}", (TransportHeader, Interleaved));
        Assert.Equal(200, setup.Status);
        Assert.Equal(200, (await tunnel.RequestAsync(PlayMethod, url, (SessionHeader, setup.SessionId!))).Status);
        var frame = await tunnel.ReadFrameAsync(channel: 0).WaitAsync(RadarTestSupport.WaitTimeout);
        Assert.NotEmpty(RadarTestSupport.ParseMetadata(frame).Root!.Elements());
        Assert.Equal(200, (await tunnel.RequestAsync(TeardownMethod, url, (SessionHeader, setup.SessionId!))).Status);
    }

    [Fact]
    public async Task Tunnel_UsesRtspDigestWhenRadarHasUsers()
    {
        Store.Update(w => w.Radars.Single(r => r.Id == RadarId).Users =
            [new UserModel { Username = RadarUser, Password = RadarPassword }]);
        try
        {
            await using var tunnel = await HttpTunnelClient.ConnectAsync(OnvifPort, RadarId, tls: false);
            tunnel.Username = RadarUser;
            tunnel.Password = RadarPassword;
            var url = $"rtsp://127.0.0.1:{RtspPort}/{RadarId}";
            var describe = await tunnel.RequestAsync(DescribeMethod, url);
            Assert.Equal(200, describe.Status);
            var setup = await tunnel.RequestAsync(SetupMethod, $"{url}/{MetadataTrack}", (TransportHeader, Interleaved));
            Assert.Equal(200, setup.Status);
            Assert.Equal(200, (await tunnel.RequestAsync(PlayMethod, url, (SessionHeader, setup.SessionId!))).Status);
            var frame = await tunnel.ReadFrameAsync(channel: 0).WaitAsync(RadarTestSupport.WaitTimeout);
            Assert.NotEmpty(RadarTestSupport.ParseMetadata(frame).Root!.Elements());
            Assert.Equal(200, (await tunnel.RequestAsync(TeardownMethod, url, (SessionHeader, setup.SessionId!))).Status);
        }
        finally
        {
            Store.Update(w => w.Radars.Single(r => r.Id == RadarId).Users = []);
        }
    }

    [Fact]
    public async Task TunnelWithoutCredentials_IsChallengedInsideTheTunnel()
    {
        Store.Update(w => w.Radars.Single(r => r.Id == RadarId).Users =
            [new UserModel { Username = RadarUser, Password = RadarPassword }]);
        try
        {
            await using var tunnel = await HttpTunnelClient.ConnectAsync(OnvifPort, RadarId, tls: false);
            var describe = await tunnel.RequestAsync(DescribeMethod, $"rtsp://127.0.0.1:{RtspPort}/{RadarId}");
            Assert.Equal(401, describe.Status);
            Assert.Contains(describe.Headers("WWW-Authenticate"), challenge => challenge.StartsWith("Digest "));
        }
        finally
        {
            Store.Update(w => w.Radars.Single(r => r.Id == RadarId).Users = []);
        }
    }

    [Fact]
    public async Task Tunnel_CarriesVideoAndMetadataTracks()
    {
        await using var tunnel = await HttpTunnelClient.ConnectAsync(OnvifPort, RadarId, tls: false);
        var url = $"rtsp://127.0.0.1:{RtspPort}/{RadarId}";
        var describe = await tunnel.RequestAsync(DescribeMethod, url);
        Assert.Equal(200, describe.Status);
        Assert.Contains(VideoTrack, describe.Body, StringComparison.Ordinal);
        Assert.Contains(MetadataTrack, describe.Body, StringComparison.Ordinal);

        var videoSetup = await tunnel.RequestAsync(SetupMethod, $"{url}/{VideoTrack}", (TransportHeader, "RTP/AVP/TCP;unicast;interleaved=0-1"));
        Assert.Equal(200, videoSetup.Status);
        var metadataSetup = await tunnel.RequestAsync(SetupMethod, $"{url}/{MetadataTrack}",
            (TransportHeader, "RTP/AVP/TCP;unicast;interleaved=2-3"), (SessionHeader, videoSetup.SessionId!));
        Assert.Equal(200, metadataSetup.Status);
        Assert.Equal(200, (await tunnel.RequestAsync(PlayMethod, url, (SessionHeader, videoSetup.SessionId!))).Status);

        var videoPackets = await tunnel.ReadFrameAsync(channel: 0).WaitAsync(RadarTestSupport.WaitTimeout);
        Assert.NotEmpty(videoPackets);
        var metadataPackets = await tunnel.ReadFrameAsync(channel: 2).WaitAsync(RadarTestSupport.WaitTimeout);
        var document = RadarTestSupport.ParseMetadata(metadataPackets);
        RadarTestSupport.ValidateAgainstSchema(RadarTestSupport.PacketXml(metadataPackets));
        Assert.Equal("MetadataStream", document.Root!.Name.LocalName);
        Assert.Equal(200, (await tunnel.RequestAsync(TeardownMethod, url, (SessionHeader, videoSetup.SessionId!))).Status);
    }

    [Fact]
    public async Task SystemReboot_ClosesAnActiveTunnelAndTheListenerComesBack()
    {
        int port = OnvifPort;
        await using var tunnel = await HttpTunnelClient.ConnectAsync(port, RadarId, tls: false);
        var url = $"rtsp://127.0.0.1:{RtspPort}/{RadarId}";
        Assert.Equal(200, (await tunnel.RequestAsync(DescribeMethod, url)).Status);
        var setup = await tunnel.RequestAsync(SetupMethod, $"{url}/{MetadataTrack}", (TransportHeader, Interleaved));
        Assert.Equal(200, setup.Status);
        Assert.Equal(200, (await tunnel.RequestAsync(PlayMethod, url, (SessionHeader, setup.SessionId!))).Status);

        var reboot = await PostDeviceAsync(port, $"<SystemReboot xmlns=\"{RadarOnvifTest.DeviceNamespace}\" />");
        Assert.Equal(HttpStatusCode.OK, reboot.StatusCode);
        await tunnel.WaitForCloseAsync(TimeSpan.FromSeconds(5));

        await WaitForRadarAsync();
        int newPort = OnvifPort;
        await using var fresh = await HttpTunnelClient.ConnectAsync(newPort, RadarId, tls: false);
        Assert.Equal(200, (await fresh.RequestAsync(DescribeMethod, $"rtsp://127.0.0.1:{RtspPort}/{RadarId}")).Status);
    }

    [Fact]
    public async Task ConcurrentFirstGetAndPost_ShareOneTunnel()
    {
        const string cookie = "race";
        var manager = factory.Services.GetRequiredService<HttpTunnelManager>();
        int port = OnvifPort;
        int rtspPort = RtspPort;
        using var gate = new SemaphoreSlim(0, 2);

        async Task<(string Status, int TunnelCount)> RunGetAsync()
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync("127.0.0.1", port);
            await gate.WaitAsync();
            Stream stream = tcp.GetStream();
            string request = $"GET /{RadarId} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAccept: {TunnelContentType}\r\n" +
                             $"X-SessionCookie: {cookie}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
            string http = await ReadHeaderAsync(stream);
            Assert.StartsWith("HTTP/1.1 200", http);
            int count = manager.ActiveTunnelCount;
            string status = await ReadLineAsync(stream);
            return (status, count);
        }

        async Task<string> RunPostAsync()
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync("127.0.0.1", port);
            await gate.WaitAsync();
            Stream stream = tcp.GetStream();
            string rtsp = $"DESCRIBE rtsp://127.0.0.1:{rtspPort}/{RadarId} RTSP/1.0\r\nCSeq: 1\r\n\r\n";
            string body = Convert.ToBase64String(Encoding.ASCII.GetBytes(rtsp));
            string http = $"POST /{RadarId} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nContent-Type: {TunnelContentType}\r\n" +
                          $"X-SessionCookie: {cookie}\r\nContent-Length: {Encoding.ASCII.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(http));
            return await ReadHeaderAsync(stream);
        }

        var getTask = RunGetAsync();
        var postTask = RunPostAsync();
        gate.Release(2);
        var (getStatus, tunnelCount) = await getTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.StartsWith("RTSP/1.0 200", getStatus);
        Assert.Equal(1, tunnelCount);
        Assert.StartsWith("HTTP/1.1 200", await postTask.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task BadBase64Post_ReturnsBadRequestAndClosesTheTunnel()
    {
        int port = OnvifPort;
        await using var tunnel = await HttpTunnelClient.ConnectAsync(port, RadarId, tls: false);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", port);
        string body = "!!!!";
        string http = $"POST /{RadarId} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nContent-Type: {TunnelContentType}\r\n" +
                      $"X-SessionCookie: tunnel\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
        await tcp.GetStream().WriteAsync(Encoding.ASCII.GetBytes(http));
        string response = await ReadHeaderAsync(tcp.GetStream());
        Assert.StartsWith("HTTP/1.1 400", response);
        await tunnel.WaitForCloseAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task SecondGet_ForTheSameTunnel_GetsConflict()
    {
        const string cookie = "second-get";
        int port = OnvifPort;
        await using var first = await HttpTunnelClient.ConnectAsync(port, RadarId, tls: false, cookie: cookie);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", port);
        Stream stream = tcp.GetStream();
        string request = $"GET /{RadarId} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAccept: {TunnelContentType}\r\n" +
                         $"X-SessionCookie: {cookie}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        Assert.StartsWith("HTTP/1.1 409", await ReadHeaderAsync(stream));
    }

    [Fact]
    public async Task ClosingADevice_RefusesNewTunnels()
    {
        var manager = factory.Services.GetRequiredService<HttpTunnelManager>();
        int port = OnvifPort;
        await manager.CloseDeviceAsync(RadarId);
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync("127.0.0.1", port);
            Stream stream = tcp.GetStream();
            string request = $"GET /{RadarId} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAccept: {TunnelContentType}\r\n" +
                             "X-SessionCookie: closing\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
            Assert.StartsWith("HTTP/1.1 503", await ReadHeaderAsync(stream));
            Assert.Equal(0, manager.ActiveTunnelCount);
        }
        finally
        {
            manager.ReopenDevice(RadarId);
        }
    }

    [Fact]
    public async Task UnpairedTunnel_ExpiresAfterItsTimeout()
    {
        const int timeoutMs = 100;
        var rtsp = factory.Services.GetRequiredService<RtspServer>();
        var manager = new HttpTunnelManager(rtsp, NullLogger<HttpTunnelManager>.Instance, TimeSpan.FromMilliseconds(timeoutMs));
        var post = TunnelContext("POST", "expiring");
        Assert.True(await manager.TryHandleAsync(post, RadarId, RadarId, new IPEndPoint(IPAddress.Loopback, RtspPort)));
        Assert.Equal(StatusCodes.Status200OK, post.Response.StatusCode);
        Assert.Equal(1, manager.ActiveTunnelCount);
        await WaitUntilAsync(() => manager.ActiveTunnelCount == 0, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task AttachedGet_DoesNotExpire()
    {
        const int timeoutMs = 100;
        var rtsp = factory.Services.GetRequiredService<RtspServer>();
        var manager = new HttpTunnelManager(rtsp, NullLogger<HttpTunnelManager>.Instance, TimeSpan.FromMilliseconds(timeoutMs));
        var get = TunnelContext("GET", "attached");
        var getTask = manager.TryHandleAsync(get, RadarId, RadarId, new IPEndPoint(IPAddress.Loopback, RtspPort));
        await WaitUntilAsync(() => manager.ActiveTunnelCount == 1, TimeSpan.FromSeconds(2));
        await Task.Delay(timeoutMs * 3);
        Assert.Equal(1, manager.ActiveTunnelCount);
        await manager.CloseDeviceAsync(RadarId);
        Assert.True(await getTask.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    private static DefaultHttpContext TunnelContext(string method, string cookie)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.Request.Path = "/" + RadarId;
        http.Request.Headers["X-SessionCookie"] = cookie;
        http.Request.Body = new MemoryStream();
        http.Response.Body = new MemoryStream();
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        return http;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        while (!condition())
        {
            if (cts.IsCancellationRequested) Assert.Fail("The condition was not met in time.");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task PostWaitingForTheResponseBeforeItsBody_Works()
    {
        int port = OnvifPort;
        int rtspPort = RtspPort;
        const string cookie = "early";
        using var getTcp = new TcpClient();
        await getTcp.ConnectAsync("127.0.0.1", port);
        Stream getStream = getTcp.GetStream();
        string get = $"GET /{RadarId} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAccept: {TunnelContentType}\r\n" +
                     $"X-SessionCookie: {cookie}\r\nConnection: close\r\n\r\n";
        await getStream.WriteAsync(Encoding.ASCII.GetBytes(get));
        Assert.StartsWith("HTTP/1.1 200", await ReadHeaderAsync(getStream));

        using var postTcp = new TcpClient();
        await postTcp.ConnectAsync("127.0.0.1", port);
        Stream postStream = postTcp.GetStream();
        string rtsp = $"DESCRIBE rtsp://127.0.0.1:{rtspPort}/{RadarId} RTSP/1.0\r\nCSeq: 1\r\n\r\n";
        string body = Convert.ToBase64String(Encoding.ASCII.GetBytes(rtsp));
        string post = $"POST /{RadarId} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nContent-Type: {TunnelContentType}\r\n" +
                      $"X-SessionCookie: {cookie}\r\nContent-Length: {Encoding.ASCII.GetByteCount(body)}\r\nConnection: close\r\n\r\n";
        await postStream.WriteAsync(Encoding.ASCII.GetBytes(post));
        Assert.StartsWith("HTTP/1.1 200", await ReadHeaderAsync(postStream));

        await postStream.WriteAsync(Encoding.ASCII.GetBytes(body));
        Assert.StartsWith("RTSP/1.0 200", await ReadLineAsync(getStream));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    public async Task HttpsCertificate_MatchesTheConnectedAddress(string targetHost)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", OnvifPort);
        SslPolicyErrors errors = SslPolicyErrors.None;
        using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, e) =>
        {
            errors = e;
            return (e & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None;
        });
        await ssl.AuthenticateAsClientAsync(targetHost);
        Assert.Equal(SslPolicyErrors.RemoteCertificateChainErrors, errors);
    }

    [Fact]
    public async Task HttpsCertificate_RejectsAnotherHost()
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", OnvifPort);
        using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, e) =>
            (e & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None);
        await Assert.ThrowsAsync<AuthenticationException>(() => ssl.AuthenticateAsClientAsync("not-onvifsim.invalid"));
    }

    private async Task<HttpResponseMessage> PostDeviceAsync(int port, string body)
    {
        using var client = new HttpClient();
        var content = new StringContent(
            $"<s:Envelope xmlns:s=\"http://www.w3.org/2003/05/soap-envelope\"><s:Body>{body}</s:Body></s:Envelope>", Encoding.UTF8);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/soap+xml; charset=utf-8");
        return await client.PostAsync($"http://127.0.0.1:{port}/onvif/device_service", content);
    }

    private async Task WaitForRadarAsync()
    {
        for (int i = 0; i < 100; i++)
        {
            try
            {
                int port = RadarOnvifTest.PortOf(factory);
                var response = await PostDeviceAsync(port,
                    $"<GetDeviceInformation xmlns=\"{RadarOnvifTest.DeviceNamespace}\" />");
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    await Task.Delay(200);
                    if (RadarOnvifTest.PortOf(factory) == port)
                    {
                        var stable = await PostDeviceAsync(port,
                            $"<GetDeviceInformation xmlns=\"{RadarOnvifTest.DeviceNamespace}\" />");
                        if (stable.StatusCode == HttpStatusCode.OK) return;
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
            {
            }
            await Task.Delay(50);
        }
        Assert.Fail("The radar did not come back after SystemReboot.");
    }

    private static async Task<string> ReadHeaderAsync(Stream stream)
    {
        var bytes = new List<byte>();
        while (true)
        {
            var one = new byte[1];
            int read = await stream.ReadAsync(one).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            if (read == 0) throw new EndOfStreamException("The server closed the connection.");
            bytes.Add(one[0]);
            if (bytes.Count >= 4 && bytes[^4] == '\r' && bytes[^3] == '\n' && bytes[^2] == '\r' && bytes[^1] == '\n')
                return Encoding.ASCII.GetString([.. bytes]);
        }
    }

    private static async Task<string> ReadLineAsync(Stream stream)
    {
        var line = new StringBuilder();
        while (true)
        {
            var one = new byte[1];
            int read = await stream.ReadAsync(one).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            if (read == 0) throw new EndOfStreamException("The server closed the connection.");
            if (one[0] == '\n') return line.ToString().TrimEnd('\r');
            line.Append((char)one[0]);
        }
    }

    private async Task<string> StreamUriAsync()
    {
        using var client = new HttpClient();
        var response = await client.PostAsync($"http://127.0.0.1:{OnvifPort}/onvif/media2_service", SoapGetStreamUri());
        string text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        return XDocument.Parse(text).Descendants().Single(e => e.Name.LocalName == "Uri").Value;
    }

    private async Task<string> StreamUriOverHttpsAsync(HttpClient client)
    {
        var port = OnvifPort;
        string envelope = "<s:Envelope xmlns:s=\"http://www.w3.org/2003/05/soap-envelope\"><s:Body>" +
            $"<GetStreamUri xmlns=\"{RadarOnvifTest.Media2Namespace}\"><Protocol>RtspOverHttp</Protocol>" +
            $"<ProfileToken>{RadarOnvifTest.ProfileToken}</ProfileToken></GetStreamUri></s:Body></s:Envelope>";
        using var content = new StringContent(envelope, Encoding.UTF8);
        content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("application/soap+xml; charset=utf-8");
        var response = await client.PostAsync($"https://127.0.0.1:{port}/onvif/media2_service", content);
        string text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        return XDocument.Parse(text).Descendants().Single(e => e.Name.LocalName == "Uri").Value;
    }

    private static HttpContent SoapGetStreamUri()
    {
        string envelope = "<s:Envelope xmlns:s=\"http://www.w3.org/2003/05/soap-envelope\"><s:Body>" +
            $"<GetStreamUri xmlns=\"{RadarOnvifTest.Media2Namespace}\"><Protocol>RtspOverHttp</Protocol>" +
            $"<ProfileToken>{RadarOnvifTest.ProfileToken}</ProfileToken></GetStreamUri></s:Body></s:Envelope>";
        var content = new StringContent(envelope, Encoding.UTF8);
        content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("application/soap+xml; charset=utf-8");
        return content;
    }
}

// A factory with a configured PFX certificate and its SAN, to prove the HTTPS option replaces the
// ephemeral certificate and that clients validating the name connect.
public sealed class ConfiguredHttpsCertificateFactory : SimFactory
{
    public const string HostName = "radar-cert.example";
    private const string CertificatePassword = "test-password";
    public string CertificatePath { get; } = Path.Combine(Path.GetTempPath(), $"onvifsim-cert-{Guid.NewGuid():N}.pfx");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=OnvifSim", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(HostName);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        File.WriteAllBytes(CertificatePath, certificate.Export(X509ContentType.Pfx, CertificatePassword));
        builder.UseSetting("https-certificate", CertificatePath);
        builder.UseSetting("https-certificate-password", CertificatePassword);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { File.Delete(CertificatePath); }
        catch (IOException) { }
    }
}

public class ConfiguredHttpsCertificateTests(ConfiguredHttpsCertificateFactory factory)
    : IClassFixture<ConfiguredHttpsCertificateFactory>, IAsyncLifetime
{
    private const string RadarId = RadarOnvifTest.RadarId;

    public async Task InitializeAsync()
    {
        _ = factory.Services;
        factory.Services.GetRequiredService<WorldStore>().Update(w =>
        {
            if (!w.Radars.Any(r => r.Id == RadarId))
                w.Radars.Add(new RadarModel { Id = RadarId, Name = RadarOnvifTest.RadarName });
        });
        await RadarOnvifTest.WaitForPortAsync(factory);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task HttpsCertificate_UsesTheConfiguredPfxAndItsSan()
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", RadarOnvifTest.PortOf(factory));
        SslPolicyErrors errors = SslPolicyErrors.None;
        using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, e) =>
        {
            errors = e;
            return (e & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None;
        });
        await ssl.AuthenticateAsClientAsync(ConfiguredHttpsCertificateFactory.HostName);
        Assert.Equal(SslPolicyErrors.RemoteCertificateChainErrors, errors);
    }
}

public class TunnelPairStateTests
{
    [Fact]
    public void ExpiringAfterAGetAttached_DoesNotCloseTheTunnel()
    {
        var state = new TunnelPairState();
        Assert.True(state.TryAttachGet());
        Assert.False(state.TryExpire());
        Assert.False(state.IsClosed);
    }

    [Fact]
    public void ExpiredTunnel_TakesNoGet_AndStillCloses()
    {
        var state = new TunnelPairState();
        Assert.True(state.TryExpire());
        Assert.False(state.TryAttachGet());
        Assert.True(state.TryClose());
        Assert.True(state.IsClosed);
        Assert.False(state.TryAttachGet());
        Assert.False(state.TryExpire());
    }
}

public class Base64StreamDecoderTests
{
    [Fact]
    public void Decoder_AcceptsPaddingWithTrailingWhitespace()
    {
        var decoder = new Base64StreamDecoder();
        var output = decoder.Decode("YQ"u8).Concat(decoder.Decode("== \r\n\t"u8)).ToArray();
        decoder.Complete();
        Assert.Equal("a"u8.ToArray(), output);
    }

    [Fact]
    public void Decoder_RejectsDataAfterPadding()
    {
        var decoder = new Base64StreamDecoder();
        Assert.Throws<InvalidDataException>(() => decoder.Decode("YQ==Yg=="u8));
    }

    [Fact]
    public void Decoder_RejectsPaddingInTheMiddleOfAGroup()
    {
        var decoder = new Base64StreamDecoder();
        Assert.Throws<InvalidDataException>(() => decoder.Decode("YQ=A"u8));
    }

    [Fact]
    public void Decoder_RejectsAnIncompleteLastGroup()
    {
        var decoder = new Base64StreamDecoder();
        decoder.Decode("YQ"u8);
        Assert.Throws<InvalidDataException>(() => decoder.Complete());
    }
}
