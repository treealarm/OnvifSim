using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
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
            var ssl = new SslStream(stream, false, (_, _, _, _) => true);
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
            var ssl = new SslStream(post, false, (_, _, _, _) => true);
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
        var describe = await tunnel.RequestAsync("DESCRIBE", url);
        Assert.Equal(200, describe.Status);
        Assert.Contains(MetadataTrack, describe.Body, StringComparison.Ordinal);

        var setup = await tunnel.RequestAsync("SETUP", $"{url}/{MetadataTrack}", ("Transport", Interleaved));
        Assert.Equal(200, setup.Status);
        Assert.NotNull(setup.SessionId);
        Assert.Equal(200, (await tunnel.RequestAsync("PLAY", url, ("Session", setup.SessionId!))).Status);

        var frame = await tunnel.ReadFrameAsync(channel: 0).WaitAsync(RadarTestSupport.WaitTimeout);
        var document = RadarTestSupport.ParseMetadata(frame);
        Assert.Equal("MetadataStream", document.Root!.Name.LocalName);
        Assert.Equal(200, (await tunnel.RequestAsync("TEARDOWN", url, ("Session", setup.SessionId!))).Status);
    }

    [Fact]
    public async Task Tunnel_WorksOverHttpsOnTheSamePortAndGetStreamUriIsHttps()
    {
        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        };
        using var client = new HttpClient(handler);
        var uri = await StreamUriOverHttpsAsync(client);
        Assert.Equal($"https://127.0.0.1:{OnvifPort}/{RadarId}", uri);

        await using var tunnel = await HttpTunnelClient.ConnectAsync(OnvifPort, RadarId, tls: true);
        var url = $"rtsp://127.0.0.1:{RtspPort}/{RadarId}";
        Assert.Equal(200, (await tunnel.RequestAsync("DESCRIBE", url)).Status);
        var setup = await tunnel.RequestAsync("SETUP", $"{url}/{MetadataTrack}", ("Transport", Interleaved));
        Assert.Equal(200, setup.Status);
        Assert.Equal(200, (await tunnel.RequestAsync("PLAY", url, ("Session", setup.SessionId!))).Status);
        var frame = await tunnel.ReadFrameAsync(channel: 0).WaitAsync(RadarTestSupport.WaitTimeout);
        Assert.NotEmpty(RadarTestSupport.ParseMetadata(frame).Root!.Elements());
        Assert.Equal(200, (await tunnel.RequestAsync("TEARDOWN", url, ("Session", setup.SessionId!))).Status);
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
            var describe = await tunnel.RequestAsync("DESCRIBE", url);
            Assert.Equal(200, describe.Status);
            var setup = await tunnel.RequestAsync("SETUP", $"{url}/{MetadataTrack}", ("Transport", Interleaved));
            Assert.Equal(200, setup.Status);
            Assert.Equal(200, (await tunnel.RequestAsync("PLAY", url, ("Session", setup.SessionId!))).Status);
            var frame = await tunnel.ReadFrameAsync(channel: 0).WaitAsync(RadarTestSupport.WaitTimeout);
            Assert.NotEmpty(RadarTestSupport.ParseMetadata(frame).Root!.Elements());
            Assert.Equal(200, (await tunnel.RequestAsync("TEARDOWN", url, ("Session", setup.SessionId!))).Status);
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
            var describe = await tunnel.RequestAsync("DESCRIBE", $"rtsp://127.0.0.1:{RtspPort}/{RadarId}");
            Assert.Equal(401, describe.Status);
            Assert.Contains(describe.Headers("WWW-Authenticate"), challenge => challenge.StartsWith("Digest "));
        }
        finally
        {
            Store.Update(w => w.Radars.Single(r => r.Id == RadarId).Users = []);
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
