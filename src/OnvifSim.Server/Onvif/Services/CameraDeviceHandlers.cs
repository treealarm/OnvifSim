using OnvifSim.Onvif.Wsdl;
using OnvifSim.Onvif.Wsdl.Device;
using OnvifSim.Onvif.Soap;
using OnvifSim.Rendering;
using OnvifSim.World;

namespace OnvifSim.Onvif.Services;

// Device management operations that only a camera has: its place on the Earth and its relay outputs.
// They share the Device service with DeviceHandlers (which lists the service in GetServices for both
// cameras and radars); this handler is not listed a second time.
[OnvifService(typeof(Device), "device_service", 21, 12, Listed = false)]
public sealed class CameraDeviceHandlers(OnvifRequestContext context)
{
    private CameraModel Camera => context.Camera;

    // Where the camera is on the Earth. The world has one geo anchor (Geo), so the answer is its pose
    // through that frame; the camera on a vehicle follows the vehicle, and its location changes with
    // the clock. Fixed cameras can be moved by SetGeoLocation; a vehicle-mounted one cannot.
    public GetGeoLocationResponse GetGeoLocation(GetGeoLocationRequest request)
    {
        var world = context.Store.Current;
        var pose = CameraPose.From(Camera, world, DateTimeOffset.UtcNow, Camera.Ptz?.Position ?? default);
        var geo = WorldGeo.ToGeo(world, new Vec3(pose.Position.X, pose.Position.Y, pose.Position.Z));
        return new GetGeoLocationResponse
        {
            Location =
            [
                new LocationEntity
                {
                    Entity = "Device",
                    Token = Camera.Id,
                    Fixed = string.IsNullOrEmpty(Camera.MountedOnVehicleId),
                    FixedSpecified = true,
                    GeoLocation = new GeoLocation
                    {
                        lon = geo.Longitude, lonSpecified = true,
                        lat = geo.Latitude, latSpecified = true,
                        elevation = (float)geo.Elevation, elevationSpecified = true,
                    },
                    GeoOrientation = new GeoOrientation
                    {
                        yaw = WorldGeo.TrueHeading(world, pose.Heading), yawSpecified = true,
                        pitch = pose.Pitch, pitchSpecified = true,
                        roll = pose.Roll, rollSpecified = true,
                    },
                },
            ],
        };
    }

    // The request names the camera's place on the Earth. It is converted into the world's metres and
    // the fixed camera is moved there, provided that place is inside the terrain and not below its
    // ground; the world's geo anchor itself never moves. The orientation in the request is ignored:
    // the camera's mount sets where it looks.
    public SetGeoLocationResponse SetGeoLocation(SetGeoLocationRequest request)
    {
        var location = request.Location?.FirstOrDefault(l => string.Equals(l.Entity, "Device", StringComparison.OrdinalIgnoreCase))
            ?? request.Location?.FirstOrDefault();
        var geo = location?.GeoLocation
            ?? throw OnvifFault.InvalidArgValue("SetGeoLocation needs a Device location.");
        if (!geo.latSpecified || !geo.lonSpecified)
            throw OnvifFault.InvalidArgValue("SetGeoLocation needs both a latitude and a longitude.");
        if (geo.lat is < -90 or > 90 || geo.lon is < -180 or > 180)
            throw OnvifFault.InvalidArgValue($"Latitude {geo.lat} / longitude {geo.lon} is outside the Earth.");
        if (!string.IsNullOrEmpty(Camera.MountedOnVehicleId))
            throw OnvifFault.ActionNotSupported("SetGeoLocation on a camera mounted on a vehicle");

        var world = context.Store.Current;
        var currentEye = CameraPose.From(Camera, world, DateTimeOffset.UtcNow, Camera.Ptz?.Position ?? default).Position.Y;
        var target = WorldGeo.ToWorld(world, geo.lat, geo.lon, geo.elevationSpecified ? geo.elevation : currentEye);
        var half = world.Terrain.Size / 2;
        if (Math.Abs(target.X) > half || Math.Abs(target.Z) > half)
            throw OnvifFault.InvalidArgValue("The requested location is outside the world.");
        if (target.Y < new Terrain(world.Terrain).HeightAt(target.X, target.Z))
            throw OnvifFault.InvalidArgValue("The requested location is below the ground.");

        context.Store.Update(w =>
        {
            var camera = w.Cameras.FirstOrDefault(c => string.Equals(c.Id, Camera.Id, StringComparison.OrdinalIgnoreCase))
                ?? throw OnvifFault.InvalidArgValue($"No camera with id '{Camera.Id}'.");
            camera.Position = new Vec3(
                target.X,
                target.Y - new Terrain(w.Terrain).HeightAt(target.X, target.Z),
                target.Z);
        });
        return new SetGeoLocationResponse();
    }

    // The camera's relay outputs as configuration: ONVIF has no getter for a relay's live state, which
    // travels as a Device/Trigger/Relay property event instead. IdleState here is the contact's rest
    // state — the polarity — not a live one, and the simulator adds both live states as extensions.
    // The DeviceIO service answers this too with the same message (the ONVIF WSDL defines it in the
    // Device namespace), so it lives here once.
    public GetRelayOutputsResponse GetRelayOutputs(GetRelayOutputsRequest request) => new()
    {
        RelayOutputs = context.CurrentCamera.RelayOutputs.Select(DeviceIoContract.RelayOutputOf).ToArray(),
    };

    // Sets the logical state — energised or not — never the contact: the contact follows from it and
    // the relay's idle state. Switching goes through the same controller as the editor's switch, so a
    // monostable relay de-energises on its delay however it was switched.
    public SetRelayOutputStateResponse SetRelayOutputState(SetRelayOutputStateRequest request)
    {
        if (!context.DeviceIo.SetRelay(Camera.Id, request.RelayOutputToken, request.LogicalState == RelayLogicalState.active))
            throw OnvifFault.RelayToken(request.RelayOutputToken);
        return new SetRelayOutputStateResponse();
    }

    public SetRelayOutputSettingsResponse SetRelayOutputSettings(SetRelayOutputSettingsRequest request)
    {
        var settings = request.Properties ?? throw OnvifFault.InvalidArgValue("SetRelayOutputSettings needs relay output settings.");
        var mode = DeviceIoContract.ModeOf(settings.Mode);
        // DelayTime is only meaningful for a monostable relay; the spec says a bistable one shall
        // ignore it, so a malformed duration there is not a fault either.
        float? delay = null;
        if (mode == RelayModeModel.Monostable)
        {
            delay = DeviceIoContract.DelaySecondsOf(settings.DelayTime);
            if (delay is < 0.05f or > 3600)
                throw OnvifFault.ModeError("A monostable delay must be within 0.05..3600 s.");
        }
        context.Store.Update(world =>
        {
            var relay = DeviceIo.FindRelay(world, Camera.Id, request.RelayOutputToken)
                ?? throw OnvifFault.RelayToken(request.RelayOutputToken);
            relay.Mode = mode;
            if (delay is { } seconds) relay.DelaySeconds = seconds;
            relay.IdleState = DeviceIoContract.IdleStateOf(settings.IdleState);
        });
        return new SetRelayOutputSettingsResponse();
    }
}
