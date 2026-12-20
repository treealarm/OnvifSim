namespace OnvifSim.World;

// Reading a radar's streams: the explicit list when there is one, otherwise the one legacy stream
// built from the radar's old defaults (Profile_1, JPEG 1280x720 at 10 fps with quality 70 on
// /{radarId}). The default is computed, never written into an old world file.
public static class RadarStreamsModel
{
    public const string DefaultToken = "Profile_1";
    public const string DefaultName = "Radar View";
    public const int MaxStreams = VideoStreams.MaxStreams;
    public const int DefaultWidth = 1280;
    public const int DefaultHeight = 720;
    public const int DefaultFps = 10;
    public const int DefaultQuality = 70;

    public static List<StreamModel> Effective(RadarModel radar)
    {
        if (radar.Streams is { } streams) return streams;
        return
        [
            new StreamModel
            {
                Token = DefaultToken,
                Name = DefaultName,
                Codec = StreamCodec.Jpeg,
                Path = radar.Id,
                Video = new VideoModel
                {
                    Width = DefaultWidth, Height = DefaultHeight, Fps = DefaultFps, Quality = DefaultQuality,
                },
            },
        ];
    }

    public static StreamModel? Find(RadarModel radar, string? token) => VideoStreams.Find(Effective(radar), token);

    public static string EncoderTokenOf(StreamModel stream) => VideoStreams.EncoderTokenOf(stream);

    public static VideoModel VideoOf(StreamModel stream) =>
        stream.Video ?? throw new InvalidOperationException($"Stream '{stream.Token}' is a JPEG stream without video settings.");

    public static H264Model H264Of(StreamModel stream) =>
        stream.H264 ?? throw new InvalidOperationException($"Stream '{stream.Token}' is an H.264 stream without encoder settings.");

    public static bool IsVisible(StreamModel stream, bool hasH264) => VideoStreams.IsVisible(stream, hasH264);

    // The frame size of a stream's video: its video encoder settings for either codec.
    public static (int Width, int Height) ResolutionOf(StreamModel stream) =>
        stream.Codec == StreamCodec.H264
            ? (H264Of(stream).Width, H264Of(stream).Height)
            : (VideoOf(stream).Width, VideoOf(stream).Height);

    public static List<StreamModel> VisibleStreams(RadarModel radar, bool hasH264) =>
        Effective(radar).Where(stream => IsVisible(stream, hasH264)).ToList();

    // The radar's JPEG stream shown in snapshots and the editor preview: the first JPEG stream, as a
    // camera's snapshot uses its first JPEG stream.
    public static StreamModel? PreviewStream(RadarModel radar) => VideoStreams.FirstJpeg(Effective(radar));
}
