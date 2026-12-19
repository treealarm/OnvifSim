using System.Net;
using System.Xml;
using OnvifSim.Analytics;
using OnvifSim.Onvif.Events;
using OnvifSim.Ptz;
using OnvifSim.Recording;
using OnvifSim.World;

namespace OnvifSim.Onvif;

// What a handler needs to answer one request for one camera or radar. Addresses handed to the client
// (XAddrs, stream and snapshot URIs) use the host and port the client itself addressed, so they stay
// valid behind NAT or Docker port mapping.
public sealed class OnvifRequestContext(
    OnvifDevice device, CameraModel? camera, RadarModel? radar,
    WorldStore store, PtzSimulator ptz, PullPoints pullPoints, RadarEventStream radarEvents, RecordingLog recordings, DeviceIoController deviceIo,
    AnalyticsManager analytics, RadarSessionManager radarSessions, OnvifDispatcher dispatcher, HttpRequest request, int rtspPort, bool hasH264,
    Func<string, Task> rebootDevice)
{
    public OnvifDevice Device => device;

    // The device model as it was when the request arrived; the typed accessors throw for the other kind,
    // so a camera handler cannot accidentally run for a radar.
    public CameraModel Camera => camera ?? throw new InvalidOperationException($"Device '{device.Id}' is not a camera.");
    public RadarModel Radar => radar ?? throw new InvalidOperationException($"Device '{device.Id}' is not a radar.");

    // The device as it is in the world now, which a setter earlier in the request may have changed.
    public CameraModel CurrentCamera => store.Current.Cameras.FirstOrDefault(c => string.Equals(c.Id, device.Id, StringComparison.OrdinalIgnoreCase))
        ?? camera ?? throw new InvalidOperationException($"No camera '{device.Id}' in the world.");
    public RadarModel CurrentRadar => store.Current.Radars.FirstOrDefault(r => string.Equals(r.Id, device.Id, StringComparison.OrdinalIgnoreCase))
        ?? radar ?? throw new InvalidOperationException($"No radar '{device.Id}' in the world.");

    public bool HasPtz => camera is { Kind: CameraKind.Ptz, Ptz: not null };
    // Whether the server can encode H.264, which gives every camera its H.264 profile.
    public bool HasH264 => hasH264;
    public bool IsRadar => device.Kind == OnvifDeviceKind.Radar;
    public WorldStore Store => store;
    public PtzSimulator Ptz => ptz;
    public PullPoints PullPoints => pullPoints;
    public RadarEventStream RadarEvents => radarEvents;
    public RecordingLog Recordings => recordings;
    // The one place a relay's state changes, shared with the editor.
    public DeviceIoController DeviceIo => deviceIo;
    public AnalyticsManager Analytics => analytics;
    // The radar sessions, for SetSynchronizationPoint.
    public RadarSessionManager RadarSessions => radarSessions;
    // The path the request was posted to: a pull point's address names the subscription.
    public string Path => request.Path.Value ?? "";
    // Ends when the client gives up on the request, for an operation that waits.
    public CancellationToken Aborted => request.HttpContext.RequestAborted;
    // Work that must run once the SOAP response has been sent (SystemReboot).
    public Action? AfterResponse { get; set; }
    public bool IsHttps => request.IsHttps;
    // Restarts the virtual device after SystemReboot's response was written.
    public Task RebootDevice(string deviceId) => rebootDevice(deviceId);
    // The services this device has: only the ones for its kind, and PTZ only on a PTZ camera.
    public IReadOnlyList<OnvifServiceInfo> Services => dispatcher.Services
        .Where(s => s.Listed && s.Serves(device.Kind) && (!s.RequiresPtz || HasPtz)).ToList();
    public int RtspPort => rtspPort;
    public IPAddress LocalAddress => request.HttpContext.Connection.LocalIpAddress is { } address
        ? address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address
        : IPAddress.Loopback;
    public int LocalPort => request.HttpContext.Connection.LocalPort;

    // host[:port] as the client addressed the device.
    private string Authority => request.Host.HasValue ? request.Host.Value! : $"{FormatHost(LocalAddress)}:{LocalPort}";
    private string HostName => request.Host.HasValue ? request.Host.Host : FormatHost(LocalAddress);

    // What the service's GetServiceCapabilities returns, for GetServices with IncludeCapability.
    public XmlElement? ServiceCapabilities(string serviceNamespace) => dispatcher.ServiceCapabilities(serviceNamespace, this);

    public string XAddr(string servicePath) => HttpUri("onvif/" + servicePath);
    // An address on the HTTP(S) web service port, with the scheme the request arrived over.
    public string HttpUri(string path) => $"{(request.IsHttps ? "https" : "http")}://{Authority}/{EscapePath(path)}";
    // A stream's RTSP address on the device's own RTSP port; its path is the stream's, not its id.
    public string StreamUriOf(string path) => $"rtsp://{HostName}:{rtspPort}/{EscapePath(path)}";
    // The camera's snapshot URL; a radar hands out the same path through XAddr("snapshot.jpg") because
    // the camera-only properties below check the device kind.
    public string SnapshotUri => IsCamera
        ? HttpUri("onvif/snapshot.jpg")
        : throw new InvalidOperationException($"Device '{device.Id}' is not a camera.");
    // The camera's recording, as Replay.GetReplayUri hands it out (Streaming.ReplayStreams).
    public string ReplayUri => StreamUriOf(CameraStreamsModel.ReplayPath(Camera));

    private bool IsCamera => device.Kind == OnvifDeviceKind.Camera;

    private static string EscapePath(string path) =>
        string.Join('/', path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));

    private static string FormatHost(IPAddress address) =>
        address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString();
}
