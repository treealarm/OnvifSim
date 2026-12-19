using System.Net;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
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
    SimOptions options, WorldStore store, SceneState scene, PtzSimulator ptz, PullPoints pullPoints, RecordingLog recordings, CameraNetwork network,
    DeviceIoController deviceIo, AnalyticsManager analytics, OnvifDispatcher dispatcher, FeedManager feeds, HttpAuthenticator authenticator,
    RtspServer rtsp, ILoggerFactory loggers) : IHostedService
{
    private sealed record Listener(string? RequestedAddress, int RequestedPort, int Port, WebApplication App);

    private const long MaxRequestBytes = 1024 * 1024;

    private readonly ILogger _logger = loggers.CreateLogger<OnvifHost>();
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
            if (address == null) kestrel.ListenAnyIP(port);
            else kestrel.Listen(IPAddress.Parse(address), port);
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = MaxRequestBytes;
        });
        var app = builder.Build();
        app.Run(http => HandleAsync(http, deviceId));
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
        await listener.App.StopAsync();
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
        var path = http.Request.Path.Value ?? "";
        if ((camera == null && radar == null) || !path.StartsWith("/onvif/", StringComparison.OrdinalIgnoreCase))
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        var device = camera != null ? OnvifDevice.From(camera) : OnvifDevice.From(radar!);
        if (HttpMethods.IsGet(http.Request.Method) && path.Equals("/onvif/snapshot.jpg", StringComparison.OrdinalIgnoreCase))
        {
            await SnapshotAsync(http, device, camera);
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
        await dispatcher.HandleAsync(http, new OnvifRequestContext(device, camera, radar, store, ptz, pullPoints, recordings, deviceIo,
            analytics, dispatcher, http.Request, rtspPort, feeds.H264Available));
    }

    // The URL GetSnapshotUri hands out, protected by the device's users like everything else.
    private async Task SnapshotAsync(HttpContext http, OnvifDevice device, CameraModel? camera)
    {
        if (!authenticator.IsAuthorized(http.Request.Method, http.Request.Headers.Authorization.ToString(), device.Users))
        {
            foreach (var challenge in authenticator.Challenges()) http.Response.Headers.Append("WWW-Authenticate", challenge);
            http.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        // A radar's synthetic top-down frame is built from the world by RadarSession's renderer in M4;
        // until then the snapshot is a plain frame of the fixed Radar View size.
        var jpeg = camera != null ? feeds.Snapshot(camera.Id) : RadarPlaceholder.Value;
        if (jpeg == null)
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        http.Response.ContentType = "image/jpeg";
        http.Response.ContentLength = jpeg.Length;
        await http.Response.Body.WriteAsync(jpeg, http.RequestAborted);
    }

    private static readonly Lazy<byte[]> RadarPlaceholder = new(() =>
    {
        var frame = new Rendering.Frame(RadarMedia.Width, RadarMedia.Height);
        for (int i = 0; i < frame.Rgba.Length; i += 4)
        {
            frame.Rgba[i] = 0x16;
            frame.Rgba[i + 1] = 0x1b;
            frame.Rgba[i + 2] = 0x20;
            frame.Rgba[i + 3] = 0xff;
        }
        return JpegEncoder.Encode(frame, RadarMedia.Quality);
    });
}
