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
//
// Tunnel creation is atomic: concurrent first GET and POST for one pair share the tunnel (GET may
// read the stream only once, POSTs may repeat). A POST that never gets its GET is closed after a
// short timeout, and the device's listener lifecycle closes its tunnels before stopping Kestrel so
// an active GET cannot hold a restart or reconciliation open.
public sealed class HttpTunnelManager(RtspServer rtsp, ILogger<HttpTunnelManager> logger, TimeSpan? unpairedTimeout = null)
{
    private const string TunnelContentType = "application/x-rtsp-tunnelled";
    private const string SessionCookieHeader = "X-SessionCookie";
    private static readonly TimeSpan DefaultUnpairedTimeout = TimeSpan.FromSeconds(15);
    // Some RTSP-over-HTTP clients wait for the POST's 200 response before sending the RTSP body;
    // answer early when no body arrives promptly, otherwise hold the response for an error status.
    private static readonly TimeSpan EarlyResponseDelay = TimeSpan.FromMilliseconds(250);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Tunnel> _tunnels = new(StringComparer.Ordinal);
    private readonly HashSet<string> _closingDevices = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeSpan _unpairedTimeout = unpairedTimeout ?? DefaultUnpairedTimeout;
    private bool _closingAll;

    // Diagnostics and tests: how many tunnels are currently tracked.
    public int ActiveTunnelCount
    {
        get { lock (_gate) return _tunnels.Count; }
    }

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

    // Closes every tunnel of one device (SystemReboot, removal or listener move), so a live GET
    // finishes before Kestrel is stopped. The device stays closed to new tunnels until its listener
    // starts again, so a request arriving before Kestrel stops cannot create one after this snapshot.
    public async Task CloseDeviceAsync(string deviceId)
    {
        List<Tunnel> closing;
        lock (_gate)
        {
            _closingDevices.Add(deviceId);
            closing = _tunnels.Values
                .Where(tunnel => string.Equals(tunnel.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var tunnel in closing) _tunnels.Remove(tunnel.Key);
        }
        await Task.WhenAll(closing.Select(tunnel => tunnel.CloseAsync()));
    }

    // A device's listener is serving again after a reboot, move or re-add.
    internal void ReopenDevice(string deviceId)
    {
        lock (_gate) _closingDevices.Remove(deviceId);
    }

    public async Task CloseAllAsync()
    {
        List<Tunnel> closing;
        lock (_gate)
        {
            _closingAll = true;
            closing = [.. _tunnels.Values];
            _tunnels.Clear();
        }
        await Task.WhenAll(closing.Select(tunnel => tunnel.CloseAsync()));
    }

    private async Task HandleGetAsync(HttpContext http, string deviceId, string streamPath, IPEndPoint localStreamEndPoint)
    {
        string key = KeyOf(http, deviceId, streamPath);
        var (tunnel, attached) = Acquire(key, deviceId, http, localStreamEndPoint, isGet: true);
        if (tunnel == null)
        {
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        if (!attached)
        {
            // Only one GET may read the tunnel's output pipe.
            http.Response.StatusCode = StatusCodes.Status409Conflict;
            return;
        }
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
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
        finally
        {
            await CloseTunnelAsync(tunnel);
        }
    }

    private async Task HandlePostAsync(HttpContext http, string deviceId, string streamPath, IPEndPoint localStreamEndPoint)
    {
        string key = KeyOf(http, deviceId, streamPath);
        var (tunnel, _) = Acquire(key, deviceId, http, localStreamEndPoint, isGet: false);
        if (tunnel == null)
        {
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        var decoder = new Base64StreamDecoder();
        var buffer = new byte[4096];
        bool responseStarted = false;
        try
        {
            var body = http.Request.Body;
            var firstRead = body.ReadAsync(buffer.AsMemory(), http.RequestAborted).AsTask();
            if (await Task.WhenAny(firstRead, Task.Delay(EarlyResponseDelay, http.RequestAborted)) != firstRead)
            {
                http.Response.StatusCode = StatusCodes.Status200OK;
                await http.Response.StartAsync(http.RequestAborted);
                await http.Response.Body.FlushAsync(http.RequestAborted);
                responseStarted = true;
            }
            int read = await firstRead;
            while (read > 0)
            {
                var decoded = decoder.Decode(buffer.AsSpan(0, read));
                if (decoded.Length > 0) await tunnel.WriteClientAsync(decoded, http.RequestAborted);
                read = await body.ReadAsync(buffer, http.RequestAborted);
            }
            decoder.Complete();
            if (!responseStarted)
            {
                http.Response.StatusCode = StatusCodes.Status200OK;
                http.Response.ContentLength = 0;
            }
        }
        catch (InvalidDataException ex)
        {
            logger.LogInformation("RTSP over HTTP from {Client}: bad POST body: {Reason}", http.Connection.RemoteIpAddress, ex.Message);
            if (!responseStarted)
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                http.Response.ContentLength = 0;
            }
            await CloseTunnelAsync(tunnel);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
        {
            if (!responseStarted)
            {
                http.Response.StatusCode = StatusCodes.Status200OK;
                http.Response.ContentLength = 0;
            }
            await CloseTunnelAsync(tunnel);
        }
    }

    private string KeyOf(HttpContext http, string deviceId, string streamPath)
    {
        string cookie = http.Request.Headers[SessionCookieHeader].ToString();
        string client = http.Connection.RemoteIpAddress?.ToString() ?? "";
        return $"{deviceId}|{streamPath}|{client}|{cookie}";
    }

    // Finds or creates the tunnel for a key under one lock; a second GET for the same tunnel is
    // refused (attached false), a POST always joins the existing or new tunnel. A closing device gets
    // no new tunnel at all (null tunnel).
    private (Tunnel? Tunnel, bool Attached) Acquire(string key, string deviceId, HttpContext http, IPEndPoint localStreamEndPoint, bool isGet)
    {
        lock (_gate)
        {
            if (_closingAll || _closingDevices.Contains(deviceId)) return (null, false);
            if (_tunnels.TryGetValue(key, out var existing) && !existing.IsClosed)
            {
                if (!isGet) return (existing, true);
                return (existing, existing.TryAttachGet());
            }
            var remote = new IPEndPoint(http.Connection.RemoteIpAddress ?? IPAddress.Loopback, http.Connection.RemotePort);
            var tunnel = new Tunnel(key, deviceId, rtsp, logger, remote, localStreamEndPoint, CloseTunnelAsync, _unpairedTimeout);
            if (isGet && !tunnel.TryAttachGet())
            {
                // A fresh tunnel always accepts its first GET; keep the compiler happy and fail closed.
                _ = tunnel.CloseAsync();
                return (tunnel, false);
            }
            _tunnels[key] = tunnel;
            tunnel.Start();
            return (tunnel, true);
        }
    }

    private Task CloseTunnelAsync(Tunnel tunnel)
    {
        lock (_gate)
        {
            if (_tunnels.TryGetValue(tunnel.Key, out var current) && ReferenceEquals(current, tunnel))
                _tunnels.Remove(tunnel.Key);
        }
        return tunnel.CloseAsync();
    }

    private sealed class Tunnel(
        string key, string deviceId, RtspServer rtsp, ILogger logger, IPEndPoint remote, IPEndPoint localStreamEndPoint,
        Func<Tunnel, Task> onUnpairedTimeout, TimeSpan unpairedTimeout)
    {
        private readonly Pipe _fromClient = new(new PipeOptions(useSynchronizationContext: false));
        private readonly Pipe _toClient = new(new PipeOptions(useSynchronizationContext: false));
        private readonly CancellationTokenSource _closed = new();
        private readonly CancellationTokenSource _pairTimeout = new();
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private readonly Lock _closeGate = new();
        private readonly TunnelPairState _pair = new();
        private Task _serveTask = Task.CompletedTask;
        private Task? _closeTask;

        public string Key => key;
        public string DeviceId => deviceId;
        public bool IsClosed => _pair.IsClosed;
        public PipeReader Output => _toClient.Reader;

        // The single GET of the pair; it also cancels the orphan timeout.
        public bool TryAttachGet()
        {
            if (!_pair.TryAttachGet()) return false;
            try { _pairTimeout.Cancel(); }
            catch (ObjectDisposedException) { }
            return true;
        }

        public void Start()
        {
            _serveTask = Task.Run(ServeAsync);
            _ = ExpireIfUnpairedAsync();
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

        public Task CloseAsync()
        {
            lock (_closeGate) return _closeTask ??= CloseCoreAsync();
        }

        private async Task CloseCoreAsync()
        {
            if (!_pair.TryClose()) return;
            try { _pairTimeout.Cancel(); }
            catch (ObjectDisposedException) { }
            _closed.Cancel();
            CompleteWriter(_fromClient.Writer);
            CompleteWriter(_toClient.Writer);
            _toClient.Reader.CancelPendingRead();
            try { await _serveTask.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
            _writeGate.Dispose();
            _closed.Dispose();
            _pairTimeout.Dispose();
        }

        private async Task ExpireIfUnpairedAsync()
        {
            try
            {
                await Task.Delay(unpairedTimeout, _pairTimeout.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            if (_pair.TryExpire()) _ = onUnpairedTimeout(this);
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

// The pair's lifetime: one GET may attach, or the orphan timer may expire the tunnel, but never both,
// and a closed tunnel takes no GET and expires nothing.
internal sealed class TunnelPairState
{
    private enum State { Unpaired, Attached, Expired, Closed }

    private readonly Lock _gate = new();
    private State _state;

    public bool IsClosed
    {
        get { lock (_gate) return _state == State.Closed; }
    }

    public bool TryAttachGet()
    {
        lock (_gate)
        {
            if (_state != State.Unpaired) return false;
            _state = State.Attached;
            return true;
        }
    }

    public bool TryExpire()
    {
        lock (_gate)
        {
            if (_state != State.Unpaired) return false;
            _state = State.Expired;
            return true;
        }
    }

    public bool TryClose()
    {
        lock (_gate)
        {
            if (_state == State.Closed) return false;
            _state = State.Closed;
            return true;
        }
    }
}

// Incremental decoder for the base64 body of an RTSP-over-HTTP POST: whitespace is ignored and
// characters are decoded in 4-character groups, so the body may arrive in arbitrary chunks.
internal sealed class Base64StreamDecoder
{
    private readonly char[] _group = new char[4];
    private int _count;
    private bool _finished;

    public byte[] Decode(ReadOnlySpan<byte> data)
    {
        List<byte>? output = null;
        foreach (byte value in data)
        {
            if (value is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t') continue;
            if (_finished) throw new InvalidDataException("The POST body has base64 data after its padding.");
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
            if (decoded.Length < 3) _finished = true;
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
