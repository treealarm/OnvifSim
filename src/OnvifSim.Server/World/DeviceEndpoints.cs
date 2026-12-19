namespace OnvifSim.World;

// Endpoint rules shared by cameras and radars: the ONVIF port and bind address a device asks for,
// the RTSP port its streams are served on and the path a radar's stream takes.
public static class DeviceEndpoints
{
    // The port a camera asks for: its own, or the next one after the base port in camera order.
    // 0 lets the OS pick, which the tests use.
    public static int RequestedOnvifPort(WorldModel world, CameraModel camera, int basePort) =>
        camera.OnvifPort != 0 ? camera.OnvifPort
        : basePort == 0 ? 0
        : basePort + world.Cameras.IndexOf(camera);

    // Radars come after every camera, so adding a radar does not move a camera's automatic port.
    public static int RequestedOnvifPort(WorldModel world, RadarModel radar, int basePort) =>
        radar.OnvifPort != 0 ? radar.OnvifPort
        : basePort == 0 ? 0
        : basePort + world.Cameras.Count + world.Radars.IndexOf(radar);

    // The address a device asks for; null or empty is every interface.
    public static string? RequestedAddress(string? bindAddress) =>
        string.IsNullOrWhiteSpace(bindAddress) ? null : bindAddress.Trim();

    public static int EffectiveRtspPort(int configuredPort, int defaultPort) =>
        configuredPort != 0 ? configuredPort : defaultPort;

    // A radar has one fixed stream on a one-segment path, like a camera's default stream.
    public static string RadarPath(RadarModel radar) => radar.Id;
}
