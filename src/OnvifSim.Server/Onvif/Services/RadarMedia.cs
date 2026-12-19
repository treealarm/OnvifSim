using System.Xml;
using OnvifSim.Onvif.Soap;
using OnvifSim.Onvif.Wsdl;
using OnvifSim.World;

namespace OnvifSim.Onvif.Services;

// The one fixed Media2 profile every radar exposes: Radar View, a synthetic top-down JPEG video
// source at 1280x720, 10 fps (the parameters fixed by the M0 spike) with one metadata configuration
// and one video analytics configuration. The video parameters stay constants; the Media2 Profile M
// state a client may change (which configurations the profile has, the profile and metadata names,
// the metadata analytics flag and event filter, and the single analytics module) lives in the radar
// model and is read here.
public static class RadarMedia
{
    public const string ProfileToken = "Profile_1";
    public const string ProfileName = "Radar View";
    public const string VideoSourceToken = "VideoSource_1";
    public const string VideoSourceConfigurationToken = "VideoSourceConfig_1";
    public const string VideoEncoderToken = "VideoEncoder_1";
    public const string MetadataConfigurationToken = "Metadata_1";
    public const string AnalyticsConfigurationToken = "VideoAnalytics_1";
    public const string SessionTimeout = "PT60S";

    public const int Width = 1280;
    public const int Height = 720;
    public const int Fps = 10;
    public const int Quality = 70;

    // The configuration types the Radar View profile can carry, in the canonical order they appear.
    public static readonly string[] ProfileConfigurationTypes = ["VideoSource", "VideoEncoder", "Analytics", "Metadata"];
    // The vendor analytics module and metadata type of the radar (urn:onvifsim).
    public static readonly XmlQualifiedName GroundTruthType = new("GroundTruth", OnvifNamespaces.Extension);
    public const string GroundTruthMaxInstances = "1";
    public const string DefaultMetadataName = "Metadata";
    public const string DefaultEventTopicDialect = "http://www.onvif.org/ver10/tev/topicExpression/ConcreteSet";

    private static VideoModel Video => new() { Width = Width, Height = Height, Fps = Fps, Quality = Quality };

    public static string EffectiveProfileName(RadarModel radar) =>
        string.IsNullOrEmpty(radar.ProfileName) ? ProfileName : radar.ProfileName;

    // The configurations the profile actually carries: all four unless the model narrows them.
    public static IReadOnlyList<string> EffectiveConfigurations(RadarModel radar) =>
        radar.ProfileConfigurations is null
            ? ProfileConfigurationTypes
            : ProfileConfigurationTypes.Where(radar.ProfileConfigurations.Contains).ToArray();

    public static bool HasConfiguration(RadarModel radar, string type) =>
        EffectiveConfigurations(radar).Contains(type, StringComparer.Ordinal);

    public static RadarMetadataModel EffectiveMetadata(RadarModel radar) =>
        radar.Metadata ?? new RadarMetadataModel { Name = DefaultMetadataName, Analytics = true };

    public static VideoSource VideoSource() => new()
    {
        token = VideoSourceToken,
        Framerate = Fps,
        Resolution = new VideoResolution { Width = Width, Height = Height },
    };

    public static VideoSourceConfiguration VideoSourceConfiguration(bool inProfile = true) => new()
    {
        token = VideoSourceConfigurationToken,
        Name = "Radar View Source",
        UseCount = inProfile ? 1 : 0,
        SourceToken = VideoSourceToken,
        Bounds = new IntRectangle { x = 0, y = 0, width = Width, height = Height },
    };

    public static VideoEncoder2Configuration VideoEncoderConfiguration(bool inProfile = true) => new()
    {
        token = VideoEncoderToken,
        Name = "VideoEncoder",
        UseCount = inProfile ? 1 : 0,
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

    public static MetadataConfiguration MetadataConfiguration(RadarModel radar)
    {
        var metadata = EffectiveMetadata(radar);
        EventSubscription? events = null;
        if (!string.IsNullOrWhiteSpace(metadata.EventTopicExpression))
        {
            var document = new XmlDocument();
            var expression = document.CreateElement("wsnt", "TopicExpression", "http://docs.oasis-open.org/wsn/b-2");
            expression.SetAttribute("Dialect", metadata.EventTopicDialect ?? DefaultEventTopicDialect);
            expression.InnerText = metadata.EventTopicExpression;
            events = new EventSubscription { Filter = new FilterType { Any = [expression] } };
        }
        return new MetadataConfiguration
        {
            token = MetadataConfigurationToken,
            Name = string.IsNullOrEmpty(metadata.Name) ? DefaultMetadataName : metadata.Name,
            UseCount = HasConfiguration(radar, "Metadata") ? 1 : 0,
            Analytics = metadata.Analytics, AnalyticsSpecified = true,
            Events = events,
            // No PTZ status: a radar has no head.
            PTZStatus = null,
            Multicast = CameraMedia.NoMulticast(),
            SessionTimeout = SessionTimeout,
        };
    }

    public static MetadataConfigurationOptions MetadataConfigurationOptions() => CameraMedia.MetadataConfigurationOptions(hasPtz: false);

    public static VideoAnalyticsConfiguration AnalyticsConfiguration(RadarModel radar)
    {
        var modules = new List<Config>();
        if (!string.IsNullOrEmpty(radar.AnalyticsModuleName))
            modules.Add(ModuleConfig(radar.AnalyticsModuleName));
        return new VideoAnalyticsConfiguration
        {
            token = AnalyticsConfigurationToken,
            Name = "GroundTruth",
            UseCount = HasConfiguration(radar, "Analytics") ? 1 : 0,
            AnalyticsEngineConfiguration = new AnalyticsEngineConfiguration { AnalyticsModule = [.. modules] },
            RuleEngineConfiguration = new RuleEngineConfiguration { Rule = [] },
        };
    }

    public static Config ModuleConfig(string name) => new()
    {
        Name = name,
        Type = GroundTruthType,
        Parameters = new ItemList { SimpleItem = [], ElementItem = [] },
    };

    // One non-fixed module type, at most one instance, with no parameters or options.
    public static SupportedAnalyticsModules SupportedAnalyticsModules() => new()
    {
        AnalyticsModuleDescription =
        [
            new ConfigDescription
            {
                Name = GroundTruthType,
                @fixed = false, fixedSpecified = true,
                maxInstances = GroundTruthMaxInstances,
                Parameters = new ItemListDescription { SimpleItemDescription = [], ElementItemDescription = [] },
            },
        ],
    };

    // The module type has no parameters; an empty or absent list is the only valid one.
    public static void CheckNoParameters(ItemList? parameters, string module)
    {
        if (parameters is null) return;
        if (parameters.SimpleItem is { Length: > 0 } || parameters.ElementItem is { Length: > 0 })
            throw new OnvifFault(true, ["InvalidArgVal", "InvalidModule"], $"Analytics module '{module}' takes no parameters.");
    }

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

    // The configuration token of a Media2 configuration type, or null when the radar has no such type.
    public static string? ConfigurationTokenOf(string? type) => type switch
    {
        "VideoSource" => VideoSourceConfigurationToken,
        "VideoEncoder" => VideoEncoderToken,
        "Analytics" => AnalyticsConfigurationToken,
        "Metadata" => MetadataConfigurationToken,
        _ => null,
    };

    // SetMetadataConfiguration: the radar's metadata configuration keeps its fixed parts and stores
    // the name, the analytics flag and the single event topic filter it was given.
    public static void ApplyMetadataSettings(OnvifRequestContext context, MetadataConfiguration? configuration)
    {
        if (configuration == null) throw OnvifFault.InvalidArgValue("The request has no configuration.");
        if (configuration.token != MetadataConfigurationToken) throw OnvifFault.NoConfig(configuration.token ?? "");
        if (configuration.PTZStatus is { } filter && (filter.Status || filter.Position))
            throw OnvifFault.ConfigModify("A radar has no PTZ status to stream.");
        var current = EffectiveMetadata(context.CurrentRadar);
        string name = configuration.Name is { Length: > 0 } requested ? requested : current.Name;
        if (name.Length > 64) throw OnvifFault.ConfigModify("The metadata configuration name must be at most 64 characters.");
        bool analytics = configuration.AnalyticsSpecified ? configuration.Analytics : current.Analytics;
        var (expression, dialect) = ExtractEventFilter(configuration.Events);
        context.Store.Update(world =>
        {
            var radar = world.Radars.Single(r => r.Id == context.Radar.Id);
            radar.Metadata = new RadarMetadataModel
            {
                Name = name,
                Analytics = analytics,
                EventTopicExpression = expression,
                EventTopicDialect = dialect,
            };
        });
    }

    private static (string? Expression, string? Dialect) ExtractEventFilter(EventSubscription? events)
    {
        var topicExpression = events?.Filter?.Any?
            .FirstOrDefault(e => e.LocalName == "TopicExpression" && e.NamespaceURI == "http://docs.oasis-open.org/wsn/b-2");
        if (topicExpression == null) return (null, null);
        var expression = topicExpression.InnerText.Trim();
        if (expression.Length == 0) return (null, null);
        var dialect = topicExpression.GetAttribute("Dialect");
        if (string.IsNullOrWhiteSpace(dialect)) dialect = DefaultEventTopicDialect;
        return (expression, dialect);
    }
}
