using System.Net;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using OnvifSim.Analytics;
using OnvifSim.Onvif.Events;
using OnvifSim.Onvif.Services;
using OnvifSim.Ptz;
using OnvifSim.Recording;
using OnvifSim.Security;
using OnvifSim.Streaming;
using OnvifSim.Rtsp;
using OnvifSim.World;

namespace OnvifSim.Onvif;

// Serves every camera's and radar's ONVIF services on a port of its own, as separate devices would be:
// SOAP at /onvif/{service} and the snapshot at /onvif/snapshot.jpg. Listeners follow the world:
// devices that are added, removed, moved to another port or bound to another address are picked up
// whenever the world changes.
public sealed class OnvifHost(
    SimOptions options, WorldStore store, SceneState scene, PtzSimulator ptz, PullPoints pullPoints, RadarEventStream radarEvents, RecordingLog recordings,
    CameraNetwork network, DeviceIoController deviceIo, AnalyticsManager analytics, RadarSessionManager radarSessions, OnvifDispatcher dispatcher,
    FeedManager feeds, RadarFeedManager radarFeeds, HttpAuthenticator authenticator, RtspServer rtsp, HttpTunnelManager httpTunnels, ILoggerFactory loggers) : IHostedService
{
    private sealed record Listener(string? RequestedAddress, int RequestedPort, int Port, WebApplication App);

    private const long MaxRequestBytes = 1024 * 1024;

    private readonly ILogger _logger = loggers.CreateLogger<OnvifHost>();
    private readonly TlsSniffer _tls = new(loggers.CreateLogger<TlsSniffer>(), options.HttpsCertificate, options.HttpsCertificatePassword);
    private readonly Dictionary<string, Listener> _listeners = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _reconcileGate = new(1, 1);
    private bool _stopped;

    public event Action? ListenersChanged;

    // The port a camera's or radar's ONVIF service listens on, or null when it is not served.
    public int? PortOf(string deviceId)
    {
        lock (_listeners) return _listeners.TryGetValue(deviceId, out var listener) ? listener.Port : null;
    }

    // The address a camera's or radar's ONVIF service binds, or null for every interface.
    public string? AddressOf(string deviceId)
    {
        lock (_listeners) return _listeners.TryGetValue(deviceId, out var listener) ? listener.RequestedAddress : null;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await ReconcileAsync();
        store.Changed += OnWorldChanged;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        store.Changed -= OnWorldChanged;
        await _reconcileGate.WaitAsync(cancellationToken);
        try
        {
            _stopped = true;
            await httpTunnels.CloseAllAsync();
            List<Listener> all;
            lock (_listeners)
            {
                all = [.. _listeners.Values];
                _listeners.Clear();
            }
            await Task.WhenAll(all.Select(l => StopListenerAsync(l)));
        }
        finally
        {
            _reconcileGate.Release();
        }
    }

    // The port a camera asks for: its own, or the next one after the base port in camera order.
    // 0 lets the OS pick, which the tests use.
    public static int RequestedPort(WorldModel world, CameraModel camera, int basePort) =>
        DeviceEndpoints.RequestedOnvifPort(world, camera, basePort);

    // The same for a radar: its own, or the next one after every camera's.
    public static int RequestedPort(WorldModel world, RadarModel radar, int basePort) =>
        DeviceEndpoints.RequestedOnvifPort(world, radar, basePort);

    // The address a camera asks for; null or empty is every interface.
    public static string? RequestedAddress(CameraModel camera) =>
        DeviceEndpoints.RequestedAddress(camera.BindAddress);

    // The same for a radar.
    public static string? RequestedAddress(RadarModel radar) =>
        DeviceEndpoints.RequestedAddress(radar.BindAddress);

    // Called inside the store's lock: hand the work off, and let the reconcile read the latest world.
    private void OnWorldChanged(WorldModel world) => _ = ReconcileAsync();

    // SystemReboot of a radar: close its RTSP sessions, end its radar session and pull points, then
    // stop and recreate its ONVIF listener at the same endpoint (WS-Discovery sees Bye, then Hello).
    // Everything the device serves comes back from the world model; other devices are untouched.
    public async Task RebootDeviceAsync(string deviceId)
    {
        radarSessions.ShutdownRadar(deviceId);
        pullPoints.RemoveAll(deviceId);
        await httpTunnels.CloseDeviceAsync(deviceId);

        Listener? listener = null;
        await _reconcileGate.WaitAsync();
        try
        {
            var world = store.Current;
            var radar = world.Radars.FirstOrDefault(r => string.Equals(r.Id, deviceId, StringComparison.OrdinalIgnoreCase));
            if (radar != null)
            {
                int rtspPort = CameraStreamsModel.EffectiveRtspPort(radar, rtsp.Port);
                var paths = RadarStreamsModel.Effective(radar).Select(stream => stream.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                await rtsp.CloseSessionsAsync((port, segments) =>
                    port == rtspPort && paths.Contains(string.Join('/', segments)));
            }
            lock (_listeners) _listeners.Remove(deviceId, out listener);
            if (listener != null) await StopListenerAsync(listener);
        }
        finally
        {
            _reconcileGate.Release();
        }
        ListenersChanged?.Invoke();
        if (listener == null || _stopped) return;

        var current = store.Current;
        if (current.Radars.FirstOrDefault(r => string.Equals(r.Id, deviceId, StringComparison.OrdinalIgnoreCase)) is { } currentRadar)
        {
            await _reconcileGate.WaitAsync();
            try
            {
                // The old listener may take a moment to release its port; retry briefly before giving up.
                for (int attempt = 0; attempt < 5 && !_stopped; attempt++)
                {
                    await StartListenerAsync(deviceId, RequestedAddress(currentRadar), RequestedPort(current, currentRadar, options.OnvifBasePort));
                    bool running;
                    lock (_listeners) running = _listeners.ContainsKey(deviceId);
                    if (running) break;
                    await Task.Delay(100);
                }
            }
            finally
            {
                _reconcileGate.Release();
            }
            ListenersChanged?.Invoke();
        }
    }

    private async Task ReconcileAsync()
    {
        await _reconcileGate.WaitAsync();
        try
        {
            if (_stopped) return;
            var world = store.Current;
            var wanted = new Dictionary<string, (string? Address, int Port)>(StringComparer.OrdinalIgnoreCase);
            foreach (var camera in world.Cameras)
                wanted[camera.Id] = (RequestedAddress(camera), RequestedPort(world, camera, options.OnvifBasePort));
            foreach (var radar in world.Radars)
                wanted[radar.Id] = (RequestedAddress(radar), RequestedPort(world, radar, options.OnvifBasePort));

            List<(string Id, Listener Listener)> obsolete;
            lock (_listeners)
                obsolete = _listeners
                    .Where(l => !wanted.TryGetValue(l.Key, out var endpoint)
                                || endpoint.Port != l.Value.RequestedPort
                                || !string.Equals(endpoint.Address, l.Value.RequestedAddress, StringComparison.OrdinalIgnoreCase))
                    .Select(l => (l.Key, l.Value))
                    .ToList();
            foreach (var (id, listener) in obsolete)
            {
                lock (_listeners) _listeners.Remove(id);
                await httpTunnels.CloseDeviceAsync(id);
                await StopListenerAsync(listener);
            }

            foreach (var (id, endpoint) in wanted)
            {
                bool running;
                lock (_listeners) running = _listeners.ContainsKey(id);
                if (!running) await StartListenerAsync(id, endpoint.Address, endpoint.Port);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ONVIF listeners could not follow the world change");
        }
        finally
        {
            _reconcileGate.Release();
        }
        ListenersChanged?.Invoke();
    }

    private async Task StartListenerAsync(string deviceId, string? address, int port)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Services.AddLogging();
        builder.Services.AddSingleton(loggers);
        // An "application started" per device would bury the log; the main application says it once.
        builder.Services.Configure<ConsoleLifetimeOptions>(o => o.SuppressStatusMessages = true);
        builder.WebHost.UseKestrelCore().ConfigureKestrel(kestrel =>
        {
            if (address == null) kestrel.ListenAnyIP(port, listen => listen.Use(_tls.Middleware));
            else kestrel.Listen(IPAddress.Parse(address), port, listen => listen.Use(_tls.Middleware));
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = MaxRequestBytes;
        });
        var app = builder.Build();
        app.Run(http => HandleAsync(http, deviceId));
        // The old listener is gone; the new one may accept tunnels for this device again.
        httpTunnels.ReopenDevice(deviceId);
        try
        {
            await app.StartAsync();
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            // Typically the port or the address is taken; the other devices keep working.
            _logger.LogError("Device {Device}: cannot serve ONVIF on {Endpoint}: {Reason}",
                deviceId, address == null ? $"port {port}" : $"{address}:{port}", ex.Message);
            await app.DisposeAsync();
            return;
        }
        int boundPort = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
        lock (_listeners) _listeners[deviceId] = new Listener(address, port, boundPort, app);
        string shown = address == null ? $"localhost:{boundPort}" : $"{address}:{boundPort}";
        _logger.LogInformation("Device {Device}: ONVIF at http://{Host}/onvif/device_service", deviceId, shown);
    }

    private static async Task StopListenerAsync(Listener listener)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await listener.App.StopAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
        }
        await listener.App.DisposeAsync();
    }

    private async Task HandleAsync(HttpContext http, string deviceId)
    {
        var camera = scene.FindCamera(deviceId);
        var radar = camera == null ? scene.FindRadar(deviceId) : null;
        // A camera without its network answers nothing; the client sees the connection drop. A radar
        // has no simulated network of its own.
        if (camera != null && !network.IsOnline(camera.Id))
        {
            http.Abort();
            return;
        }
        // RTSP over HTTP/HTTPS (Profile M): the GET/POST tunnel shares the ONVIF port and the radar
        // stream path.
        if (radar != null)
        {
            int streamPort = CameraStreamsModel.EffectiveRtspPort(radar, rtsp.Port);
            var localAddress = http.Connection.LocalIpAddress ?? IPAddress.Loopback;
            if (localAddress.IsIPv4MappedToIPv6) localAddress = localAddress.MapToIPv4();
            foreach (var stream in RadarStreamsModel.Effective(radar))
                if (await httpTunnels.TryHandleAsync(http, radar.Id, stream.Path,
                        new IPEndPoint(localAddress, streamPort))) return;
        }
        var path = http.Request.Path.Value ?? "";
        if ((camera == null && radar == null) || !path.StartsWith("/onvif/", StringComparison.OrdinalIgnoreCase))
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        var device = camera != null ? OnvifDevice.From(camera) : OnvifDevice.From(radar!);
        if (HttpMethods.IsGet(http.Request.Method) && path.Equals("/onvif/snapshot.jpg", StringComparison.OrdinalIgnoreCase))
        {
            await SnapshotAsync(http, device, camera, radar);
            return;
        }
        if (!HttpMethods.IsPost(http.Request.Method))
        {
            http.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }
        int rtspPort = camera != null
            ? CameraStreamsModel.EffectiveRtspPort(camera, rtsp.Port)
            : CameraStreamsModel.EffectiveRtspPort(radar!, rtsp.Port);
        await dispatcher.HandleAsync(http, new OnvifRequestContext(device, camera, radar, store, ptz, pullPoints, radarEvents, recordings, deviceIo,
            analytics, radarSessions, dispatcher, http.Request, rtspPort, feeds.H264Available, RebootDeviceAsync));
    }

    // The URL GetSnapshotUri hands out, protected by the device's users like everything else.
    private async Task SnapshotAsync(HttpContext http, OnvifDevice device, CameraModel? camera, RadarModel? radar)
    {
        if (!authenticator.IsAuthorized(http.Request.Method, http.Request.Headers.Authorization.ToString(), device.Users))
        {
            foreach (var challenge in authenticator.Challenges()) http.Response.Headers.Append("WWW-Authenticate", challenge);
            http.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        // A camera's or radar's snapshot is its first JPEG stream, through that stream's pipeline.
        var jpeg = camera != null ? feeds.Snapshot(camera.Id) : radar != null ? radarFeeds.Snapshot(radar.Id) : null;
        if (jpeg == null)
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        http.Response.ContentType = "image/jpeg";
        http.Response.ContentLength = jpeg.Length;
        await http.Response.Body.WriteAsync(jpeg, http.RequestAborted);
    }
}
