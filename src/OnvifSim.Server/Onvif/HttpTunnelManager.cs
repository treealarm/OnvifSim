using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using OnvifSim.Rtsp;

namespace OnvifSim.Onvif;

// RTSP over HTTP/HTTPS (Profile M RTP/RTSP/HTTP/TCP and RTP/RTSP/HTTPS/TCP) on the radar's ONVIF
// listener port. A client opens a GET tunnel (server to client: RTSP responses and interleaved RTP
// as raw bytes) and one or more POST requests carrying base64-encoded RTSP requests (client to
// server), as ONVIF Streaming Specification / Apple's RTSP over HTTP describe. The pair is matched
// by X-SessionCookie when present, otherwise by path and client address. The decoded RTSP stream is
// served by the ordinary RtspConnection over a pipe transport; RTSP Digest authentication happens
// inside the tunnel, between the client and the RTSP media source.
public sealed class HttpTunnelManager(RtspServer rtsp, ILogger<HttpTunnelManager> logger)
{
    private const string TunnelContentType = "application/x-rtsp-tunnelled";
    private const string SessionCookieHeader = "X-SessionCookie";

    private readonly ConcurrentDictionary<string, Tunnel> _tunnels = new(StringComparer.Ordinal);

    // Handles a request addressed to a radar's stream path on its ONVIF listener; false when the
    // request is not a tunnel request for that path.
    public async Task<bool> TryHandleAsync(HttpContext http, string deviceId, string streamPath, IPEndPoint localStreamEndPoint)
    {
        string path = Uri.UnescapeDataString(http.Request.Path.Value ?? "").Trim('/');
        if (!string.Equals(path, streamPath, StringComparison.OrdinalIgnoreCase)) return false;
        if (HttpMethods.IsGet(http.Request.Method))
        {
            await HandleGetAsync(http, deviceId, streamPath, localStreamEndPoint);
            return true;
        }
        if (HttpMethods.IsPost(http.Request.Method))
        {
            await HandlePostAsync(http, deviceId, streamPath, localStreamEndPoint);
            return true;
        }
        return false;
    }

    private async Task HandleGetAsync(HttpContext http, string deviceId, string streamPath, IPEndPoint localStreamEndPoint)
    {
        string key = KeyOf(http, deviceId, streamPath);
        var tunnel = GetOrCreate(key, http, localStreamEndPoint);
        var response = http.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = TunnelContentType;
        // No chunked framing: the tunnel is a raw RTSP/RTP byte stream until the connection closes.
        response.Headers["Transfer-Encoding"] = "identity";
        response.Headers.Connection = "close";
        response.Headers.CacheControl = "no-cache";
        var cancellation = http.RequestAborted;
        try
        {
            await response.StartAsync(cancellation);
            await response.Body.FlushAsync(cancellation);
            while (true)
            {
                var result = await tunnel.Output.ReadAsync(cancellation);
                var sequence = result.Buffer;
                if (!sequence.IsEmpty)
                {
                    foreach (var segment in sequence)
                        await response.Body.WriteAsync(segment, cancellation);
                    await response.Body.FlushAsync(cancellation);
                }
                tunnel.Output.AdvanceTo(sequence.End);
                if (result.IsCompleted || result.IsCanceled) break;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
        finally
        {
            await CloseAsync(key, tunnel);
        }
    }

    private async Task HandlePostAsync(HttpContext http, string deviceId, string streamPath, IPEndPoint localStreamEndPoint)
    {
        string key = KeyOf(http, deviceId, streamPath);
        var tunnel = GetOrCreate(key, http, localStreamEndPoint);
        var decoder = new Base64StreamDecoder();
        var buffer = new byte[4096];
        try
        {
            while (true)
            {
                int read = await http.Request.Body.ReadAsync(buffer, http.RequestAborted);
                if (read == 0) break;
                var decoded = decoder.Decode(buffer.AsSpan(0, read));
                if (decoded.Length > 0) await tunnel.WriteClientAsync(decoded, http.RequestAborted);
            }
            decoder.Complete();
            http.Response.StatusCode = StatusCodes.Status200OK;
            http.Response.ContentLength = 0;
        }
        catch (InvalidDataException ex)
        {
            logger.LogInformation("RTSP over HTTP from {Client}: bad POST body: {Reason}", http.Connection.RemoteIpAddress, ex.Message);
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
        {
            http.Response.StatusCode = StatusCodes.Status200OK;
            http.Response.ContentLength = 0;
        }
    }

    private string KeyOf(HttpContext http, string deviceId, string streamPath)
    {
        string cookie = http.Request.Headers[SessionCookieHeader].ToString();
        string client = http.Connection.RemoteIpAddress?.ToString() ?? "";
        return $"{deviceId}|{streamPath}|{client}|{cookie}";
    }

    private Tunnel GetOrCreate(string key, HttpContext http, IPEndPoint localStreamEndPoint)
    {
        if (_tunnels.TryGetValue(key, out var existing) && !existing.IsClosed) return existing;
        var remote = new IPEndPoint(http.Connection.RemoteIpAddress ?? IPAddress.Loopback, http.Connection.RemotePort);
        var tunnel = new Tunnel(rtsp, logger, remote, localStreamEndPoint);
        _tunnels[key] = tunnel;
        tunnel.Start();
        return tunnel;
    }

    private async Task CloseAsync(string key, Tunnel tunnel)
    {
        _tunnels.TryRemove(new KeyValuePair<string, Tunnel>(key, tunnel));
        await tunnel.CloseAsync();
    }

    private sealed class Tunnel(RtspServer rtsp, ILogger logger, IPEndPoint remote, IPEndPoint localStreamEndPoint)
    {
        private readonly Pipe _fromClient = new(new PipeOptions(useSynchronizationContext: false));
        private readonly Pipe _toClient = new(new PipeOptions(useSynchronizationContext: false));
        private readonly CancellationTokenSource _closed = new();
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private Task _serveTask = Task.CompletedTask;
        private int _closedFlag;

        public bool IsClosed => Volatile.Read(ref _closedFlag) != 0;
        public PipeReader Output => _toClient.Reader;

        public void Start()
        {
            _serveTask = Task.Run(ServeAsync);
        }

        public async Task WriteClientAsync(byte[] data, CancellationToken cancellationToken)
        {
            try
            {
                await _writeGate.WaitAsync(cancellationToken);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            try
            {
                if (IsClosed) return;
                await _fromClient.Writer.WriteAsync(data, cancellationToken);
            }
            catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or IOException)
            {
            }
            finally
            {
                try { _writeGate.Release(); }
                catch (ObjectDisposedException) { }
            }
        }

        public async Task CloseAsync()
        {
            Interlocked.Exchange(ref _closedFlag, 1);
            _closed.Cancel();
            CompleteWriter(_fromClient.Writer);
            CompleteWriter(_toClient.Writer);
            _toClient.Reader.CancelPendingRead();
            try { await _serveTask.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
            _writeGate.Dispose();
            _closed.Dispose();
        }

        private async Task ServeAsync()
        {
            try
            {
                await rtsp.ServeHttpTunnelAsync(new TunnelTransport(_fromClient, _toClient), remote, localStreamEndPoint, _closed.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                logger.LogDebug("RTSP over HTTP tunnel from {Client} ended: {Reason}", remote, ex.Message);
            }
            finally
            {
                CompleteWriter(_toClient.Writer);
                _fromClient.Reader.CancelPendingRead();
            }
        }
    }

    private static void CompleteWriter(PipeWriter writer)
    {
        try { writer.Complete(); }
        catch (InvalidOperationException) { }
    }

    private sealed class TunnelTransport(Pipe fromClient, Pipe toClient) : IDuplexPipe
    {
        public PipeReader Input => fromClient.Reader;
        public PipeWriter Output => toClient.Writer;
    }
}

// Incremental decoder for the base64 body of an RTSP-over-HTTP POST: whitespace is ignored and
// characters are decoded in 4-character groups, so the body may arrive in arbitrary chunks.
internal sealed class Base64StreamDecoder
{
    private readonly char[] _group = new char[4];
    private int _count;

    public byte[] Decode(ReadOnlySpan<byte> data)
    {
        List<byte>? output = null;
        foreach (byte value in data)
        {
            if (value is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t') continue;
            if (!IsBase64((char)value)) throw new InvalidDataException($"'{value}' is not a base64 character.");
            _group[_count++] = (char)value;
            if (_count < 4) continue;
            byte[] decoded;
            try
            {
                decoded = Convert.FromBase64String(new string(_group));
            }
            catch (FormatException)
            {
                throw new InvalidDataException("The POST body is not valid base64.");
            }
            (output ??= []).AddRange(decoded);
            _count = 0;
        }
        return output is null ? [] : [.. output];
    }

    public void Complete()
    {
        if (_count != 0) throw new InvalidDataException("The POST body ends with an incomplete base64 group.");
    }

    private static bool IsBase64(char c) =>
        c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '+' or '/' or '=';
}
