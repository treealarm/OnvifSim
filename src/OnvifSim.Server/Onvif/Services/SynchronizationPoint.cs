namespace OnvifSim.Onvif.Services;

// Media2 SetSynchronizationPoint, shared by the camera and radar Media2 handlers. A camera asks its
// analytics to repeat its current objects in the next document; the radar's session will send its
// full document on its next tick (M4). With no active session the request still succeeds, as Media2
// requires and as a new connection's first frame is full anyway.
public static class SynchronizationPoint
{
    public static void Request(OnvifRequestContext context)
    {
        if (context.Device.Kind == OnvifDeviceKind.Camera)
            context.Analytics.Get(context.Device.Id)?.RequestSynchronizationPoint();
    }
}
