using OnvifSim.GroundTruth;
using OnvifSim.World;

namespace OnvifSim.Streaming;

// A radar stream's frames: the world state at the moment each frame is captured, projected onto the
// full-world map with the profile stream's resolution, with every moving target of that state drawn.
// One source belongs to one pipeline, so the map layer cache and the growing bounds are per stream;
// its content version changes on every capture because the world's objects move with the clock.
public sealed class RadarFrameSource(
    string radarId, string streamToken, StreamCodec codec, GroundTruthProvider provider, RadarMapLayer mapLayer)
    : IVideoFrameSource
{
    private WorldModel? _boundsWorld;
    private RadarBounds _bounds;
    private long _version;

    public VideoEncodingSettings? SettingsOf(WorldModel world)
    {
        var radar = world.Radars.FirstOrDefault(r => string.Equals(r.Id, radarId, StringComparison.OrdinalIgnoreCase));
        if (radar == null) return null;
        var stream = RadarStreamsModel.Find(radar, streamToken);
        if (stream == null || stream.Codec != codec) return null;
        return codec == StreamCodec.H264
            ? VideoEncodingSettings.From(RadarStreamsModel.H264Of(stream))
            : VideoEncodingSettings.From(RadarStreamsModel.VideoOf(stream));
    }

    public CapturedFrame Capture(SceneState.Snapshot snapshot, VideoEncodingSettings settings, DateTimeOffset now)
    {
        var world = snapshot.World;
        var capture = provider.Capture(world, now);
        var bounds = ReferenceEquals(_boundsWorld, world) ? _bounds : RadarMapBounds.For(world);
        bounds = RadarMapBounds.IncludeCurrent(bounds, capture.Objects);
        _bounds = bounds;
        _boundsWorld = world;
        var view = RadarViewRenderer.Render(world, capture, settings.Width, settings.Height, bounds, mapLayer);
        return new CapturedFrame(view.Frame, ++_version);
    }
}
