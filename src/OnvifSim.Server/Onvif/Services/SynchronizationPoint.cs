namespace OnvifSim.Onvif.Services;

// Media2 SetSynchronizationPoint, shared by the camera and radar Media2 handlers. A camera asks its
// analytics to repeat its current objects in the next document; the radar asks its session to send
// the document to every metadata track on the next tick. With no active session the request still
// succeeds, as Media2 requires and as a new connection's first frame is full anyway.
public static class SynchronizationPoint
{
    public static void Request(OnvifRequestContext context, string? profileToken = null)
    {
        if (context.Device.Kind == OnvifDeviceKind.Camera)
            context.Analytics.Get(context.Device.Id)?.RequestSynchronizationPoint();
        else
            context.RadarSessions.RequestSynchronizationPoint(
                context.Device.Id, profileToken ?? World.RadarStreamsModel.DefaultToken);
    }
}
