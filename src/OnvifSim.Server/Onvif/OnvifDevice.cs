using OnvifSim.World;

namespace OnvifSim.Onvif;

public enum OnvifDeviceKind { Camera, Radar }

// What the ONVIF transport needs to know about a device: cameras and radars share the transport,
// authentication and discovery, but not the model. Id, Name and Users are read from the world at the
// moment the request arrived.
public sealed record OnvifDevice(string Id, string Name, OnvifDeviceKind Kind, IReadOnlyList<UserModel> Users)
{
    public static OnvifDevice From(CameraModel camera) =>
        new(camera.Id, camera.Name, OnvifDeviceKind.Camera, camera.Users);

    public static OnvifDevice From(RadarModel radar) =>
        new(radar.Id, radar.Name, OnvifDeviceKind.Radar, radar.Users);
}
