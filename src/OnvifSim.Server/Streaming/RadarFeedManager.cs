using System.Collections.Concurrent;
using OnvifSim.GroundTruth;
using OnvifSim.Streaming.H264;
using OnvifSim.World;

namespace OnvifSim.Streaming;

// The common video pipelines of every radar stream, created lazily per radar and stream token: one
// JPEG pipeline and, when ffmpeg is available, one H.264 pipeline per stream. Each pipeline owns its
// radar frame source with its map layer cache, so preview, RTSP and snapshot of one stream share a
// single source and encoding path. A stream that leaves the world takes its pipeline with it.
public sealed class RadarFeedManager
{
    private sealed record FeedEntry(JpegStreamPipeline Feed, string RadarId, string StreamToken);
    private sealed record H264FeedEntry(H264StreamPipeline Feed, string RadarId, string StreamToken);

    private readonly SceneState _scene;
    private readonly GroundTruthProvider _provider;
    private readonly H264Support _h264;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, FeedEntry> _jpegFeeds = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, H264FeedEntry> _h264Feeds = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger _logger;

    public RadarFeedManager(
        SceneState scene, GroundTruthProvider provider, H264Support h264, TimeProvider time, WorldStore store, ILoggerFactory loggers)
    {
        _scene = scene;
        _provider = provider;
        _h264 = h264;
        _time = time;
        _logger = loggers.CreateLogger<VideoStreamPipeline>();
        store.Changed += Prune;
    }

    public bool H264Available => _h264.IsAvailable;

    public JpegStreamPipeline? Get(string radarId, string streamToken)
    {
        if (FindStream(radarId, streamToken, StreamCodec.Jpeg) == null) return null;
        var key = KeyOf(radarId, streamToken);
        return _jpegFeeds.GetOrAdd(key, _ =>
        {
            var source = new RadarFrameSource(radarId, streamToken, StreamCodec.Jpeg, _provider, new RadarMapLayer());
            return new FeedEntry(new JpegStreamPipeline(radarId, streamToken, _scene, source, _time, _logger), radarId, streamToken);
        }).Feed;
    }

    public H264StreamPipeline? GetH264(string radarId, string streamToken)
    {
        if (_h264.FfmpegPath is not { } ffmpeg || FindStream(radarId, streamToken, StreamCodec.H264) == null) return null;
        var key = KeyOf(radarId, streamToken);
        return _h264Feeds.GetOrAdd(key, _ =>
        {
            var source = new RadarFrameSource(radarId, streamToken, StreamCodec.H264, _provider, new RadarMapLayer());
            return new H264FeedEntry(
                new H264StreamPipeline(radarId, streamToken, _scene, source, ffmpeg, _time, _logger), radarId, streamToken);
        }).Feed;
    }

    // The radar's preview and snapshot are its first JPEG stream, through that stream's pipeline.
    public JpegStreamPipeline? Preview(string radarId)
    {
        var radar = FindRadar(_scene.Current.World, radarId);
        var stream = radar == null ? null : RadarStreamsModel.PreviewStream(radar);
        return radar == null || stream == null ? null : Get(radar.Id, stream.Token);
    }

    public byte[]? Snapshot(string radarId)
    {
        var radar = FindRadar(_scene.Current.World, radarId);
        var stream = radar == null ? null : RadarStreamsModel.PreviewStream(radar);
        return radar == null || stream == null ? null : Get(radar.Id, stream.Token)?.SnapshotJpeg();
    }

    private void Prune(WorldModel world)
    {
        foreach (var (key, entry) in _jpegFeeds)
            if (FindStream(world, entry.RadarId, entry.StreamToken, StreamCodec.Jpeg) == null) _jpegFeeds.TryRemove(key, out _);
        foreach (var (key, entry) in _h264Feeds)
            if (FindStream(world, entry.RadarId, entry.StreamToken, StreamCodec.H264) == null) _h264Feeds.TryRemove(key, out _);
    }

    private StreamModel? FindStream(string radarId, string streamToken, StreamCodec codec) =>
        FindStream(_scene.Current.World, radarId, streamToken, codec);

    private static StreamModel? FindStream(WorldModel world, string radarId, string streamToken, StreamCodec codec)
    {
        var radar = FindRadar(world, radarId);
        var stream = radar == null ? null : RadarStreamsModel.Find(radar, streamToken);
        return stream != null && stream.Codec == codec ? stream : null;
    }

    private static RadarModel? FindRadar(WorldModel world, string radarId) =>
        world.Radars.FirstOrDefault(r => string.Equals(r.Id, radarId, StringComparison.OrdinalIgnoreCase));

    private static string KeyOf(string radarId, string streamToken) => $"{radarId}|{streamToken}";
}
