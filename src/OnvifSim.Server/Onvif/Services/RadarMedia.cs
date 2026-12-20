using System.Text.RegularExpressions;
using System.Xml;
using OnvifSim.Onvif.Events;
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
public static partial class RadarMedia
{
    public const string ProfileToken = RadarStreamsModel.DefaultToken;
    public const string ProfileName = RadarStreamsModel.DefaultName;
    public const string VideoSourceToken = "VideoSource_1";
    public const string VideoSourceConfigurationToken = "VideoSourceConfig_1";
    public const string VideoEncoderToken = "VideoEncoder_1";
    public const string MetadataConfigurationToken = "Metadata_1";
    public const string AnalyticsConfigurationToken = "VideoAnalytics_1";
    public const string SessionTimeout = "PT60S";

    public const int Width = RadarStreamsModel.DefaultWidth;
    public const int Height = RadarStreamsModel.DefaultHeight;
    public const int Fps = RadarStreamsModel.DefaultFps;
    public const int Quality = RadarStreamsModel.DefaultQuality;

    // The configuration types the Radar View profile can carry, in the canonical order they appear.
    public static readonly string[] ProfileConfigurationTypes = ["VideoSource", "VideoEncoder", "Analytics", "Metadata"];
    // The vendor analytics module and metadata type of the radar (urn:onvifsim).
    public static readonly XmlQualifiedName GroundTruthType = new("GroundTruth", OnvifNamespaces.Extension);
    public const string GroundTruthMaxInstances = "1";
    public const string DefaultMetadataName = "Metadata";
    public const string DefaultEventTopicDialect = "http://www.onvif.org/ver10/tev/topicExpression/ConcreteSet";
    private const string WsnNamespace = "http://docs.oasis-open.org/wsn/b-2";
    private const string WsnConcreteDialect = "http://docs.oasis-open.org/wsn/t-1/TopicExpression/Concrete";

    // A QName prefix in a concrete topic expression, e.g. tns1: or media:.
    [GeneratedRegex(@"(?<![\p{L}\p{N}_.-])([\p{L}_][\p{L}\p{N}_.-]*):")]
    private static partial Regex QNamePrefix();

    public static bool IsSupportedTopicDialect(string? dialect) =>
        dialect is DefaultEventTopicDialect or WsnConcreteDialect;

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

    // Whether the profile's configurations give the radar a video track: a source and an encoder.
    public static bool SendsVideo(RadarModel radar) =>
        HasConfiguration(radar, "VideoSource") && HasConfiguration(radar, "VideoEncoder");

    // Whether the metadata track carries ground-truth analytics: the profile needs both the metadata
    // and the analytics configuration, and the metadata configuration's analytics flag must be on.
    public static bool SendsAnalytics(RadarModel radar) =>
        HasConfiguration(radar, "Metadata") && HasConfiguration(radar, "Analytics") && EffectiveMetadata(radar).Analytics;

    // Whether an event topic passes the metadata configuration's Events filter: Events absent means
    // no events, Events without a topic expression means every event.
    public static bool AcceptsEvent(RadarModel radar, string topic)
    {
        if (!HasConfiguration(radar, "Metadata")) return false;
        var metadata = EffectiveMetadata(radar);
        if (!metadata.EventStreamingEnabled) return false;
        if (metadata.EventTopicExpressions is not { Count: > 0 }) return true;
        return EventTopicFilter(metadata)(topic);
    }

    private static Func<string, bool> EventTopicFilter(RadarMetadataModel metadata)
    {
        var document = new XmlDocument();
        var expressions = metadata.EventTopicExpressions!.Select(expression =>
            TopicExpressionElement(document, expression, metadata.EventTopicDialect, metadata.EventTopicNamespaces)).ToArray();
        return TopicFilter.Of(new FilterType { Any = expressions });
    }

    private static XmlElement TopicExpressionElement(
        XmlDocument document, string expression, string? dialect, IReadOnlyDictionary<string, string>? namespaces)
    {
        var element = document.CreateElement("wsnt", "TopicExpression", WsnNamespace);
        element.SetAttribute("Dialect", dialect ?? DefaultEventTopicDialect);
        if (namespaces != null)
        {
            foreach (var (prefix, uri) in namespaces) element.SetAttribute($"xmlns:{prefix}", uri);
        }
        element.InnerText = expression;
        return element;
    }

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
        if (metadata.EventStreamingEnabled)
        {
            FilterType? filter = null;
            if (metadata.EventTopicExpressions is { Count: > 0 } expressions)
            {
                var document = new XmlDocument();
                filter = new FilterType
                {
                    Any = expressions
                        .Select(expression => TopicExpressionElement(
                            document, expression, metadata.EventTopicDialect, metadata.EventTopicNamespaces))
                        .ToArray(),
                };
            }
            events = new EventSubscription { Filter = filter };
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

    // The module type has no parameters; Parameters is required and must be empty.
    public static void CheckNoParameters(ItemList? parameters, string module)
    {
        if (parameters is null)
            throw new OnvifFault(true, ["InvalidArgVal", "InvalidModule"], $"Analytics module '{module}' requires a Parameters element.");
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
    // the name, the analytics flag, whether events are streamed and the single event topic filter it
    // was given. The read-modify-write happens inside one WorldStore.Update; true when the stored
    // settings actually changed (and ConfigurationChanged belongs to be published).
    public static bool ApplyMetadataSettings(OnvifRequestContext context, MetadataConfiguration? configuration)
    {
        if (configuration == null) throw OnvifFault.InvalidArgValue("The request has no configuration.");
        if (configuration.token != MetadataConfigurationToken) throw OnvifFault.NoConfig(configuration.token ?? "");
        if (configuration.PTZStatus is { } filter && (filter.Status || filter.Position))
            throw OnvifFault.ConfigModify("A radar has no PTZ status to stream.");
        string? requestedName = configuration.Name is { Length: > 0 } requested ? requested : null;
        if (requestedName is { Length: > 64 }) throw OnvifFault.ConfigModify("The metadata configuration name must be at most 64 characters.");
        bool analyticsSpecified = configuration.AnalyticsSpecified;
        bool analytics = configuration.Analytics;
        var (events, expressions, dialect, namespaces) = ExtractEventFilter(configuration.Events);
        bool changed = false;
        context.Store.Update(world =>
        {
            var radar = world.Radars.Single(r => string.Equals(r.Id, context.Device.Id, StringComparison.OrdinalIgnoreCase));
            var current = EffectiveMetadata(radar);
            var stored = new RadarMetadataModel
            {
                Name = requestedName ?? current.Name,
                Analytics = analyticsSpecified ? analytics : current.Analytics,
                EventStreamingEnabled = events,
                EventTopicExpressions = expressions,
                EventTopicDialect = dialect,
                EventTopicNamespaces = namespaces,
            };
            changed = current.Name != stored.Name || current.Analytics != stored.Analytics
                      || current.EventStreamingEnabled != stored.EventStreamingEnabled
                      || !SameExpressions(current.EventTopicExpressions, stored.EventTopicExpressions)
                      || current.EventTopicDialect != stored.EventTopicDialect
                      || !SameNamespaces(current.EventTopicNamespaces, stored.EventTopicNamespaces);
            radar.Metadata = stored;
        });
        return changed;
    }

    private static bool SameExpressions(IReadOnlyList<string>? first, IReadOnlyList<string>? second) =>
        (first ?? []).SequenceEqual(second ?? [], StringComparer.Ordinal);

    private static bool SameNamespaces(IReadOnlyDictionary<string, string>? first, IReadOnlyDictionary<string, string>? second)
    {
        if (first is not { Count: > 0 }) return second is not { Count: > 0 };
        if (second is not { Count: > 0 } || first.Count != second.Count) return false;
        return first.All(entry => second.TryGetValue(entry.Key, out string? uri) && uri == entry.Value);
    }

    private static (bool Enabled, List<string>? Expressions, string? Dialect, Dictionary<string, string>? Namespaces)
        ExtractEventFilter(EventSubscription? events)
    {
        if (events == null) return (false, null, null, null);
        var elements = (events.Filter?.Any ?? [])
            .Where(e => e.LocalName == "TopicExpression" && e.NamespaceURI == WsnNamespace)
            .ToList();
        if (elements.Count == 0) return (true, null, null, null);
        var expressions = new List<string>();
        var namespaces = new Dictionary<string, string>(StringComparer.Ordinal);
        var namespacePrefixes = new Dictionary<string, string>(StringComparer.Ordinal);
        var usedPrefixes = new HashSet<string>(StringComparer.Ordinal);
        string? dialect = null;
        int generated = 0;
        foreach (var element in elements)
        {
            string currentDialect = element.GetAttribute("Dialect");
            if (string.IsNullOrWhiteSpace(currentDialect)) currentDialect = DefaultEventTopicDialect;
            currentDialect = currentDialect.Trim();
            if (!IsSupportedTopicDialect(currentDialect))
                throw OnvifFault.InvalidArgValue($"Topic expression dialect '{currentDialect}' is not supported.");
            if (dialect == null) dialect = currentDialect;
            else if (dialect != currentDialect)
                throw OnvifFault.InvalidArgValue("All topic expressions of the event filter must use the same dialect.");
            string expression = element.InnerText.Trim();
            if (expression.Length == 0) continue;
            foreach (Match match in QNamePrefix().Matches(expression)) usedPrefixes.Add(match.Groups[1].Value);
            expression = QNamePrefix().Replace(expression, match =>
            {
                string prefix = match.Groups[1].Value;
                string? uri = element.GetNamespaceOfPrefix(prefix);
                if (string.IsNullOrEmpty(uri) && prefix == "tns1") uri = MotionEvents.TopicsNamespace;
                if (string.IsNullOrEmpty(uri)) return match.Value;
                if (string.Equals(uri, MotionEvents.TopicsNamespace, StringComparison.Ordinal)) return "tns1:";
                if (!namespacePrefixes.TryGetValue(uri, out string? canonical))
                {
                    do { canonical = $"ns{++generated}"; } while (usedPrefixes.Contains(canonical) || namespaces.ContainsKey(canonical));
                    namespacePrefixes[uri] = canonical;
                    namespaces[canonical] = uri;
                }
                return canonical + ":";
            });
            expressions.Add(expression);
        }
        if (expressions.Count == 0) return (true, null, null, null);
        return (true, expressions, dialect, namespaces.Count == 0 ? null : namespaces);
    }
}
