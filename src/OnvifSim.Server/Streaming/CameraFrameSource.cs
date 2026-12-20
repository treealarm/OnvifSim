using OnvifSim.Ptz;
using OnvifSim.World;

namespace OnvifSim.Streaming;

// A camera stream's frames: the existing caching 3D renderer, with one renderer instance per stream
// so a preview and RTSP of the same stream share it and adjacent ticks with no visible change render
// nothing. The content version is the renderer's RenderCount: it changes exactly when the pixels do.
public sealed class CameraFrameSource(
    string cameraId, string streamToken, StreamCodec codec, PtzSimulator ptz, CachingFrameRenderer renderer)
    : IVideoFrameSource
{
    public VideoEncodingSettings? SettingsOf(WorldModel world)
    {
        var camera = world.Cameras.FirstOrDefault(c => string.Equals(c.Id, cameraId, StringComparison.OrdinalIgnoreCase));
        if (camera == null) return null;
        var stream = CameraStreamsModel.Find(camera, streamToken);
        if (stream == null || stream.Codec != codec) return null;
        return codec == StreamCodec.H264
            ? VideoEncodingSettings.From(CameraStreamsModel.H264Of(camera, stream))
            : VideoEncodingSettings.From(CameraStreamsModel.VideoOf(camera, stream));
    }

    public CapturedFrame Capture(SceneState.Snapshot snapshot, VideoEncodingSettings settings, DateTimeOffset now)
    {
        var camera = snapshot.World.Cameras.FirstOrDefault(c => string.Equals(c.Id, cameraId, StringComparison.OrdinalIgnoreCase))
                     ?? throw new InvalidOperationException($"Camera '{cameraId}' left the world while its stream was running.");
        var frame = renderer.RenderFrameAt(snapshot, camera, ptz.PositionOf(camera), settings.Width, settings.Height, now);
        return new CapturedFrame(frame, renderer.RenderCount);
    }
}
