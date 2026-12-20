using OnvifSim.Onvif.Wsdl;
using OnvifSim.Onvif.Wsdl.Media2;
using OnvifSim.World;
using static OnvifSim.Onvif.Services.CameraMedia;

namespace OnvifSim.Onvif.Services;

// Media2 encoder configuration and options shapes shared by cameras and radars. The caller supplies
// the stream and its codec settings; the encoding-specific constants and ranges are the same for
// both device kinds.
public static class Media2Config
{
    public static VideoEncoder2Configuration EncoderConfiguration(
        StreamModel stream, VideoModel? video, H264Model? h264) =>
        stream.Codec == StreamCodec.H264
            ? H264EncoderConfiguration(stream, h264 ?? throw new InvalidOperationException($"Stream '{stream.Token}' has no H264 settings."))
            : JpegEncoderConfiguration(stream, video ?? throw new InvalidOperationException($"Stream '{stream.Token}' has no Video settings."));

    public static VideoEncoder2Configuration JpegEncoderConfiguration(StreamModel stream, VideoModel video) => new()
    {
        token = CameraStreamsModel.EncoderTokenOf(stream),
        Name = "VideoEncoder",
        UseCount = 1,
        Encoding = "JPEG",
        Resolution = new VideoResolution2 { Width = video.Width, Height = video.Height },
        Quality = video.Quality,
        RateControl = new VideoRateControl2
        {
            FrameRateLimit = video.Fps,
            BitrateLimit = EstimatedBitrateKbps(video),
            ConstantBitRate = false, ConstantBitRateSpecified = true,
        },
        Multicast = NoMulticast(),
    };

    public static VideoEncoder2Configuration H264EncoderConfiguration(StreamModel stream, H264Model h264) => new()
    {
        token = CameraStreamsModel.EncoderTokenOf(stream),
        Name = "VideoEncoderH264",
        UseCount = 1,
        Encoding = "H264",
        Resolution = new VideoResolution2 { Width = h264.Width, Height = h264.Height },
        Quality = H264Quality,
        RateControl = new VideoRateControl2
        {
            FrameRateLimit = h264.Fps,
            BitrateLimit = h264.BitrateKbps,
            ConstantBitRate = true, ConstantBitRateSpecified = true,
        },
        GovLength = h264.GovLength, GovLengthSpecified = true,
        Profile = "Baseline",
        Multicast = NoMulticast(),
    };

    public static VideoEncoder2ConfigurationOptions Options(
        StreamModel stream, VideoModel? video, H264Model? h264, bool currentResolutionFirst) =>
        stream.Codec == StreamCodec.H264
            ? H264Options(h264 ?? throw new InvalidOperationException($"Stream '{stream.Token}' has no H264 settings."), currentResolutionFirst)
            : JpegOptions(video ?? throw new InvalidOperationException($"Stream '{stream.Token}' has no Video settings."), currentResolutionFirst);

    public static VideoEncoder2ConfigurationOptions JpegOptions(VideoModel video, bool currentResolutionFirst = false)
    {
        var resolutions = Resolutions(video.Width, video.Height, currentResolutionFirst);
        var largest = resolutions.MaxBy(r => r.Width * r.Height);
        return new VideoEncoder2ConfigurationOptions
        {
            Encoding = "JPEG",
            QualityRange = new FloatRange { Min = MinQuality, Max = MaxQuality },
            ResolutionsAvailable = ResolutionsOf(resolutions),
            BitrateRange = new IntRange
            {
                Min = MinBitrateKbps,
                Max = EstimatedBitrateKbps(new VideoModel { Width = largest.Width, Height = largest.Height, Fps = MaxFrameRate }),
            },
            FrameRatesSupported = FrameRates,
        };
    }

    // The quality range is the same as JPEG's so a client can send back what it read; H.264 ignores it.
    public static VideoEncoder2ConfigurationOptions H264Options(H264Model h264, bool currentResolutionFirst = false) => new()
    {
        Encoding = "H264",
        QualityRange = new FloatRange { Min = MinQuality, Max = MaxQuality },
        ResolutionsAvailable = ResolutionsOf(Resolutions(h264.Width, h264.Height, currentResolutionFirst)),
        BitrateRange = new IntRange { Min = MinBitrateKbps, Max = MaxBitrateKbps },
        GovLengthRange = [MinGovLength, MaxGovLength],
        FrameRatesSupported = FrameRates,
        ProfilesSupported = ["Baseline"],
        ConstantBitRateSupported = true, ConstantBitRateSupportedSpecified = true,
    };

    // The standard sizes, plus the stream's own if the world file sets another one. Radar options
    // list the stream's current resolution first so a client reading the first entry sees the size
    // it already uses; cameras keep the established standard order.
    public static IReadOnlyList<(int Width, int Height)> Resolutions(int width, int height, bool currentResolutionFirst)
    {
        var standard = CameraMedia.Resolutions(width, height);
        if (!currentResolutionFirst) return standard;
        return [(width, height), .. standard.Where(r => r != (width, height))];
    }

    public static VideoResolution2[] ResolutionsOf(IReadOnlyList<(int Width, int Height)> resolutions) =>
        resolutions.Select(r => new VideoResolution2 { Width = r.Width, Height = r.Height }).ToArray();
}
