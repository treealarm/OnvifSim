using System.Net;
using OnvifSim.Rtsp;
using OnvifSim.World;

namespace OnvifSim.Streaming;

// Keeps the RTSP listeners equal to what the world asks for: every camera's streams and every radar's
// stream are served on the port it names, or on the global --rtsp-port for devices that keep the
// default. The listeners follow the world like the ONVIF ones do; one port that cannot be taken leaves
// the others working. A world switch closes every radar session before the new world's listeners are
// reconciled, even when a radar keeps its id, path and port.
public sealed class RtspHost(
    SimOptions options, WorldStore store, RtspServer server, CameraStreams streams, RtspEndpoints endpoints, ILogger<RtspHost> logger)
    : IHostedService
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _stopped;
    private volatile IReadOnlyList<(int Port, string Path)> _radarStreams = [];

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await ReconcileAsync();
        store.Changed += OnWorldChanged;
        store.Switched += OnWorldSwitched;
        store.Reset += OnWorldReset;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        store.Changed -= OnWorldChanged;
        store.Switched -= OnWorldSwitched;
        store.Reset -= OnWorldReset;
        _radarStreams = [];
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _stopped = true;
            await server.SetEndpointsAsync([]);
            endpoints.Set(new Dictionary<string, int>());
        }
        finally
        {
            _gate.Release();
        }
    }

    // Called inside the store's lock: hand the work off, and let the reconcile read the latest world.
    private void OnWorldChanged(WorldModel world) => _ = ReconcileAsync();

    // The world switch comes before Changed: close the old world's radar sessions at once, so a new
    // world that reuses a radar id and path cannot inherit them.
    private void OnWorldSwitched(WorldSwitch switched) => _ = CloseRadarSessionsAsync();

    // A whole-file replacement starts a new world period too; the old radar streams must not continue
    // into the new period.
    private void OnWorldReset() => _ = CloseRadarSessionsAsync();

    private async Task CloseRadarSessionsAsync()
    {
        var radarStreams = _radarStreams;
        if (radarStreams.Count == 0) return;
        await server.CloseSessionsAsync((port, path) =>
            radarStreams.Any(radar => radar.Port == port && string.Equals(radar.Path, string.Join('/', path), StringComparison.OrdinalIgnoreCase)));
    }

    private async Task ReconcileAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_stopped) return;
            var world = store.Current;
            var wanted = new Dictionary<(string Address, int Port), (IPAddress? Address, int Port)>();
            var deviceEndpoints = new Dictionary<string, (IPAddress? Address, int Port)>(StringComparer.OrdinalIgnoreCase);
            foreach (var camera in world.Cameras)
            {
                if (CameraStreamsModel.Effective(camera).Count == 0) continue;
                IPAddress? address = string.IsNullOrWhiteSpace(camera.BindAddress) ? null : IPAddress.Parse(camera.BindAddress.Trim());
                int port = CameraStreamsModel.EffectiveRtspPort(camera, options.RtspPort);
                wanted[(address?.ToString() ?? "*", port)] = (address, port);
                deviceEndpoints[camera.Id] = (address, port);
            }
            foreach (var radar in world.Radars)
            {
                IPAddress? address = string.IsNullOrWhiteSpace(radar.BindAddress) ? null : IPAddress.Parse(radar.BindAddress.Trim());
                int port = CameraStreamsModel.EffectiveRtspPort(radar, options.RtspPort);
                wanted[(address?.ToString() ?? "*", port)] = (address, port);
                deviceEndpoints[radar.Id] = (address, port);
            }

            await server.SetEndpointsAsync(wanted.Values.ToList());

            var ports = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var (deviceId, endpoint) in deviceEndpoints)
                if (server.BoundPortOf(endpoint.Address, endpoint.Port) is { } bound)
                    ports[deviceId] = bound;
            endpoints.Set(ports);

            _radarStreams = world.Radars
                .Where(radar => ports.ContainsKey(radar.Id))
                .SelectMany(radar => RadarStreamsModel.Effective(radar).Select(stream => (ports[radar.Id], stream.Path)))
                .ToList();

            // Sessions of a stream or device that is no longer there end with it.
            await server.CloseSessionsAsync((port, path) => !streams.Exists(world, port, path));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "RTSP listeners could not follow the world change");
        }
        finally
        {
            _gate.Release();
        }
    }
}
