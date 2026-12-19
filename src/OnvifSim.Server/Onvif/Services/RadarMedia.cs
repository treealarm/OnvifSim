using OnvifSim.Onvif.Soap;
using OnvifSim.Onvif.Wsdl;
using OnvifSim.World;

namespace OnvifSim.Onvif.Services;

// The one fixed Media2 profile every radar exposes: Radar View, a synthetic top-down JPEG video
// source at 1280x720, 10 fps (the parameters fixed by the M0 spike) with one metadata configuration
// and one video analytics configuration. The radar has no configurable media settings, so the
// values are constants, not world fields.
public static class RadarMedia
{
    public const string ProfileToken = "Profile_1";
    public const string ProfileName = "Radar View";
    public const string VideoSourceToken = "VideoSource_1";
    public const string VideoSourceConfigurationToken = "VideoSourceConfig_1";
    public const string VideoEncoderToken = "VideoEncoder_1";
    public const string MetadataConfigurationToken = "Metadata_1";
    public const string AnalyticsConfigurationToken = "VideoAnalytics_1";

    public const int Width = 1280;
    public const int Height = 720;
    public const int Fps = 10;
    public const int Quality = 70;

    private static VideoModel Video => new() { Width = Width, Height = Height, Fps = Fps, Quality = Quality };

    public static VideoSource VideoSource() => new()
    {
        token = VideoSourceToken,
        Framerate = Fps,
        Resolution = new VideoResolution { Width = Width, Height = Height },
    };

    public static VideoSourceConfiguration VideoSourceConfiguration() => new()
    {
        token = VideoSourceConfigurationToken,
        Name = "Radar View Source",
        UseCount = 1,
        SourceToken = VideoSourceToken,
        Bounds = new IntRectangle { x = 0, y = 0, width = Width, height = Height },
    };

    public static VideoEncoder2Configuration VideoEncoderConfiguration() => new()
    {
        token = VideoEncoderToken,
        Name = "VideoEncoder",
        UseCount = 1,
        Encoding = "JPEG",
        Resolution = new VideoResolution2 { Width = Width, Height = Height },
        Quality = Quality,
        RateControl = new VideoRateControl2
        {
            FrameRateLimit = Fps,
            BitrateLimit = CameraMedia.EstimatedBitrateKbps(Video),
            ConstantBitRate = false, ConstantBitRateSpecified = true,
        },
        Multicast = CameraMedia.NoMulticast(),
    };

    public static VideoEncoder2ConfigurationOptions VideoEncoderConfigurationOptions() => new()
    {
        Encoding = "JPEG",
        QualityRange = new FloatRange { Min = CameraMedia.MinQuality, Max = CameraMedia.MaxQuality },
        ResolutionsAvailable = [new VideoResolution2 { Width = Width, Height = Height }],
        BitrateRange = new IntRange
        {
            Min = CameraMedia.MinBitrateKbps,
            Max = CameraMedia.EstimatedBitrateKbps(Video),
        },
        FrameRatesSupported = [Fps],
    };

    public static MetadataConfiguration MetadataConfiguration() => new()
    {
        token = MetadataConfigurationToken,
        Name = "Metadata",
        UseCount = 1,
        Analytics = true, AnalyticsSpecified = true,
        // No PTZ status: a radar has no head.
        PTZStatus = null,
        Multicast = CameraMedia.NoMulticast(),
        SessionTimeout = CameraMedia.SessionTimeout,
    };

    public static MetadataConfigurationOptions MetadataConfigurationOptions() => CameraMedia.MetadataConfigurationOptions(hasPtz: false);

    public static VideoAnalyticsConfiguration AnalyticsConfiguration() => new()
    {
        token = AnalyticsConfigurationToken,
        Name = "GroundTruth",
        UseCount = 1,
        AnalyticsEngineConfiguration = new AnalyticsEngineConfiguration { AnalyticsModule = [] },
        RuleEngineConfiguration = new RuleEngineConfiguration { Rule = [] },
    };

    public static void CheckProfile(string? token)
    {
        if (!string.IsNullOrEmpty(token) && token != ProfileToken) throw OnvifFault.NoProfile(token);
    }

    public static void CheckVideoSourceConfiguration(string? token)
    {
        if (!string.IsNullOrEmpty(token) && token != VideoSourceConfigurationToken) throw OnvifFault.NoConfig(token);
    }

    public static void CheckEncoderConfiguration(string? token)
    {
        if (!string.IsNullOrEmpty(token) && token != VideoEncoderToken) throw OnvifFault.NoConfig(token);
    }

    public static void CheckMetadataConfiguration(string? token)
    {
        if (!string.IsNullOrEmpty(token) && token != MetadataConfigurationToken) throw OnvifFault.NoConfig(token);
    }

    public static void CheckAnalyticsConfiguration(string? token)
    {
        if (!string.IsNullOrEmpty(token) && token != AnalyticsConfigurationToken) throw OnvifFault.NoConfig(token);
    }

    // The radar's metadata configuration is fixed: a client may write back what it read, but cannot
    // switch analytics off or ask for PTZ status.
    public static void ApplyMetadataSettings(MetadataConfiguration? configuration)
    {
        if (configuration == null) throw OnvifFault.InvalidArgValue("The request has no configuration.");
        if (configuration.token != MetadataConfigurationToken) throw OnvifFault.NoConfig(configuration.token ?? "");
        if (configuration.PTZStatus is { } filter && (filter.Status || filter.Position))
            throw OnvifFault.ConfigModify("A radar has no PTZ status to stream.");
        if (configuration.AnalyticsSpecified && !configuration.Analytics)
            throw OnvifFault.ConfigModify("The radar's metadata configuration is fixed.");
    }
}
