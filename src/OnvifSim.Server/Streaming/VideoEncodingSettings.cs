using OnvifSim.Rendering;
using OnvifSim.World;

namespace OnvifSim.Streaming;

// One stream's current encoding parameters in a form the common pipeline can compare by value:
// JPEG uses Quality, H.264 uses BitrateKbps and GovLength.
public sealed record VideoEncodingSettings(
    StreamCodec Codec, int Width, int Height, int Fps, int Quality, int BitrateKbps, int GovLength)
{
    public static VideoEncodingSettings From(VideoModel video) =>
        new(StreamCodec.Jpeg, video.Width, video.Height, video.Fps, video.Quality, 0, 0);

    public static VideoEncodingSettings From(H264Model h264) =>
        new(StreamCodec.H264, h264.Width, h264.Height, h264.Fps, 0, h264.BitrateKbps, h264.GovLength);

    public H264Model ToH264Model() => new()
    {
        Width = Width,
        Height = Height,
        Fps = Fps,
        BitrateKbps = BitrateKbps,
        GovLength = GovLength,
    };
}

// The source of RGBA frames for one pipeline: a camera's renderer or a radar's map and targets.
// SettingsOf reads the stream's current settings from a world snapshot (null when the device or
// stream is gone or no longer of the pipeline's codec); Capture takes one frame at the requested
// moment. Version identifies the frame content, so an unchanged camera frame can reuse its JPEG.
public interface IVideoFrameSource
{
    VideoEncodingSettings? SettingsOf(WorldModel world);

    CapturedFrame Capture(SceneState.Snapshot snapshot, VideoEncodingSettings settings, DateTimeOffset now);
}

// One captured RGBA frame and its content version. The Frame buffer belongs to the source and may be
// reused on the next capture.
public sealed record CapturedFrame(Frame Frame, long Version);
