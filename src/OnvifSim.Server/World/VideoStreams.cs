namespace OnvifSim.World;

// Rules shared by every device's list of video streams: token lookup, encoder token derivation and
// whether an H.264 stream is offered while the server has no encoder. Cameras and radars keep their
// own stream models and defaults and delegate these operations here.
public static class VideoStreams
{
    public const string JpegToken = "Profile_1";
    public const string H264Token = "Profile_2";
    public const int MaxStreams = 8;

    public static StreamModel? Find(IReadOnlyList<StreamModel> streams, string? token) =>
        string.IsNullOrEmpty(token)
            ? null
            : streams.FirstOrDefault(stream => string.Equals(stream.Token, token, StringComparison.OrdinalIgnoreCase));

    // Profile_1 is VideoEncoder_1; a token not shaped like a profile keeps the whole token.
    public static string EncoderTokenOf(StreamModel stream) =>
        stream.Token.StartsWith("Profile_", StringComparison.OrdinalIgnoreCase)
            ? "VideoEncoder_" + stream.Token["Profile_".Length..]
            : "VideoEncoder_" + stream.Token;

    public static bool IsVisible(StreamModel stream, bool hasH264) => stream.Codec != StreamCodec.H264 || hasH264;

    public static StreamModel? FirstJpeg(IReadOnlyList<StreamModel> streams) =>
        streams.FirstOrDefault(stream => stream.Codec == StreamCodec.Jpeg);
}
