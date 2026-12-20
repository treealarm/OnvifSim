using System.Text.RegularExpressions;
using System.Xml;
using OnvifSim.Onvif.Events;
using OnvifSim.Onvif.Soap;
using OnvifSim.Onvif.Wsdl;
using OnvifSim.World;

namespace OnvifSim.Onvif.Services;

// Media2 and Profile M helpers for a virtual radar. Each stream is an ONVIF profile; the legacy
// single stream keeps Profile_1, VideoEncoder_1, Metadata_1 and VideoAnalytics_1, and every other
// stream derives its configuration tokens from its own profile token the same way. The old Profile M
// fields on RadarModel are the settings of Profile_1; additional profiles keep their own
// RadarProfileModel entries.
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

    private static VideoModel DefaultVideo => new() { Width = Width, Height = Height, Fps = Fps, Quality = Quality };

    // Profile_1 owns VideoEncoder_1 / Metadata_1 / VideoAnalytics_1; other profile tokens derive the
    // same numbered configuration tokens.
    private static string SuffixOf(string profileToken) =>
        profileToken.StartsWith("Profile_", StringComparison.OrdinalIgnoreCase)
            ? profileToken["Profile_".Length..]
            : profileToken;

    public static string EncoderTokenOf(StreamModel stream) => CameraStreamsModel.EncoderTokenOf(stream);

    public static string MetadataTokenOf(StreamModel stream) => "Metadata_" + SuffixOf(stream.Token);

    public static string AnalyticsTokenOf(StreamModel stream) => "VideoAnalytics_" + SuffixOf(stream.Token);

    public static StreamModel? FindStreamByEncoderToken(RadarModel radar, string? token) =>
        string.IsNullOrEmpty(token) ? null : RadarStreamsModel.Effective(radar).FirstOrDefault(stream =>
            string.Equals(EncoderTokenOf(stream), token, StringComparison.OrdinalIgnoreCase));

    public static StreamModel? FindStreamByMetadataToken(RadarModel radar, string? token) =>
        string.IsNullOrEmpty(token) ? null : RadarStreamsModel.Effective(radar).FirstOrDefault(stream =>
            string.Equals(MetadataTokenOf(stream), token, StringComparison.OrdinalIgnoreCase));

    public static StreamModel? FindStreamByAnalyticsToken(RadarModel radar, string? token) =>
        string.IsNullOrEmpty(token) ? null : RadarStreamsModel.Effective(radar).FirstOrDefault(stream =>
            string.Equals(AnalyticsTokenOf(stream), token, StringComparison.OrdinalIgnoreCase));

    public static bool IsLegacyProfile(string? streamToken) =>
        string.Equals(streamToken, RadarStreamsModel.DefaultToken, StringComparison.OrdinalIgnoreCase);

    private static RadarProfileModel? StoredProfile(RadarModel radar, string streamToken) =>
        radar.ProfileSettings?.FirstOrDefault(entry => string.Equals(entry.Key, streamToken, StringComparison.OrdinalIgnoreCase)).Value;

    // The mutable Profile M settings of a profile. Profile_1 keeps using the legacy fields on the
    // radar model; every other profile gets its own entry, seeded from its fallback values so a
    // partial change preserves everything else.
    public static RadarProfileModel EnsureProfileSettings(RadarModel radar, StreamModel stream)
    {
        radar.ProfileSettings ??= new Dictionary<string, RadarProfileModel>(StringComparer.OrdinalIgnoreCase);
        if (StoredProfile(radar, stream.Token) is { } existing) return existing;
        var created = new RadarProfileModel
        {
            Name = EffectiveProfileName(radar, stream.Token),
            Configurations = [.. EffectiveConfigurations(radar, stream.Token)],
            Metadata = CloneMetadata(EffectiveMetadata(radar, stream.Token)),
            AnalyticsModuleName = EffectiveAnalyticsModuleName(radar, stream.Token),
        };
        radar.ProfileSettings[stream.Token] = created;
        return created;
    }

    public static void SetProfileName(RadarModel radar, StreamModel stream, string name)
    {
        if (IsLegacyProfile(stream.Token)) radar.ProfileName = name;
        else EnsureProfileSettings(radar, stream).Name = name;
    }

    public static void SetProfileConfigurations(RadarModel radar, StreamModel stream, List<string> configurations)
    {
        if (IsLegacyProfile(stream.Token)) radar.ProfileConfigurations = configurations;
        else EnsureProfileSettings(radar, stream).Configurations = configurations;
    }

    public static void SetProfileMetadata(RadarModel radar, StreamModel stream, RadarMetadataModel metadata)
    {
        if (IsLegacyProfile(stream.Token)) radar.Metadata = metadata;
        else EnsureProfileSettings(radar, stream).Metadata = metadata;
    }

    public static void SetAnalyticsModuleName(RadarModel radar, StreamModel stream, string? moduleName)
    {
        if (IsLegacyProfile(stream.Token)) radar.AnalyticsModuleName = moduleName;
        else EnsureProfileSettings(radar, stream).AnalyticsModuleName = moduleName;
    }

    public static string EffectiveProfileName(RadarModel radar) =>
        EffectiveProfileName(radar, RadarStreamsModel.DefaultToken);

    public static string EffectiveProfileName(RadarModel radar, string streamToken)
    {
        var stream = RadarStreamsModel.Find(radar, streamToken);
        string token = stream?.Token ?? streamToken;
        string? stored = StoredProfile(radar, token)?.Name;
        if (!string.IsNullOrEmpty(stored)) return stored!;
        if (IsLegacyProfile(token) && !string.IsNullOrEmpty(radar.ProfileName)) return radar.ProfileName!;
        if (!string.IsNullOrEmpty(stream?.Name)) return stream!.Name;
        return ProfileName;
    }

    // The configurations the profile actually carries: all four unless its stored settings narrow them.
    public static IReadOnlyList<string> EffectiveConfigurations(RadarModel radar) =>
        EffectiveConfigurations(radar, RadarStreamsModel.DefaultToken);

    public static IReadOnlyList<string> EffectiveConfigurations(RadarModel radar, string streamToken)
    {
        var stream = RadarStreamsModel.Find(radar, streamToken);
        string token = stream?.Token ?? streamToken;
        var stored = StoredProfile(radar, token)?.Configurations;
        var configurations = stored ?? (IsLegacyProfile(token) ? radar.ProfileConfigurations : null);
        return configurations is null
            ? ProfileConfigurationTypes
            : ProfileConfigurationTypes.Where(configurations.Contains).ToArray();
    }

    public static bool HasConfiguration(RadarModel radar, string type) =>
        HasConfiguration(radar, RadarStreamsModel.DefaultToken, type);

    public static bool HasConfiguration(RadarModel radar, string streamToken, string type) =>
        EffectiveConfigurations(radar, streamToken).Contains(type, StringComparer.Ordinal);

    // Whether the profile's configurations give the radar a video track: a source and an encoder.
    public static bool SendsVideo(RadarModel radar) => SendsVideo(radar, RadarStreamsModel.DefaultToken);

    public static bool SendsVideo(RadarModel radar, string streamToken) =>
        HasConfiguration(radar, streamToken, "VideoSource") && HasConfiguration(radar, streamToken, "VideoEncoder");

    // Whether the metadata track carries ground-truth analytics: the profile needs both the metadata
    // and the analytics configuration, and the metadata configuration's analytics flag must be on.
    public static bool SendsAnalytics(RadarModel radar) => SendsAnalytics(radar, RadarStreamsModel.DefaultToken);

    public static bool SendsAnalytics(RadarModel radar, string streamToken) =>
        HasConfiguration(radar, streamToken, "Metadata") && HasConfiguration(radar, streamToken, "Analytics")
        && EffectiveMetadata(radar, streamToken).Analytics;

    // Whether an event topic passes the metadata configuration's Events filter: Events absent means
    // no events, Events without a topic expression means every event.
    public static bool AcceptsEvent(RadarModel radar, string topic) =>
        AcceptsEvent(radar, RadarStreamsModel.DefaultToken, topic);

    public static bool AcceptsEvent(RadarModel radar, string streamToken, string topic)
    {
        if (!HasConfiguration(radar, streamToken, "Metadata")) return false;
        var metadata = EffectiveMetadata(radar, streamToken);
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
        EffectiveMetadata(radar, RadarStreamsModel.DefaultToken);

    public static RadarMetadataModel EffectiveMetadata(RadarModel radar, string streamToken)
    {
        var stream = RadarStreamsModel.Find(radar, streamToken);
        string token = stream?.Token ?? streamToken;
        if (StoredProfile(radar, token)?.Metadata is { } stored) return stored;
        if (IsLegacyProfile(token) && radar.Metadata is { } legacy) return legacy;
        return new RadarMetadataModel { Name = DefaultMetadataName, Analytics = true };
    }

    public static string? EffectiveAnalyticsModuleName(RadarModel radar, string streamToken)
    {
        var stream = RadarStreamsModel.Find(radar, streamToken);
        string token = stream?.Token ?? streamToken;
        if (StoredProfile(radar, token) is { } stored) return stored.AnalyticsModuleName;
        return IsLegacyProfile(token) ? radar.AnalyticsModuleName : null;
    }

    private static RadarMetadataModel CloneMetadata(RadarMetadataModel metadata) => new()
    {
        Name = metadata.Name,
        Analytics = metadata.Analytics,
        EventStreamingEnabled = metadata.EventStreamingEnabled,
        EventTopicExpressions = metadata.EventTopicExpressions is null ? null : [.. metadata.EventTopicExpressions],
        EventTopicDialect = metadata.EventTopicDialect,
        EventTopicNamespaces = metadata.EventTopicNamespaces is null ? null : new Dictionary<string, string>(metadata.EventTopicNamespaces),
    };

    public static VideoSource VideoSource() => new()
    {
        token = VideoSourceToken,
        Framerate = Fps,
        Resolution = new VideoResolution { Width = Width, Height = Height },
    };

    public static VideoSource VideoSource(RadarModel radar, bool hasH264)
    {
        var stream = RadarStreamsModel.VisibleStreams(radar, hasH264).FirstOrDefault();
        if (stream == null) return VideoSource();
        var (width, height) = RadarStreamsModel.ResolutionOf(stream);
        int fps = stream.Codec == StreamCodec.H264 ? RadarStreamsModel.H264Of(stream).Fps : RadarStreamsModel.VideoOf(stream).Fps;
        return new VideoSource
        {
            token = VideoSourceToken,
            Framerate = fps,
            Resolution = new VideoResolution { Width = width, Height = height },
        };
    }

    public static VideoSourceConfiguration VideoSourceConfiguration(bool inProfile = true) => new()
    {
        token = VideoSourceConfigurationToken,
        Name = "Radar View Source",
        UseCount = inProfile ? 1 : 0,
        SourceToken = VideoSourceToken,
        Bounds = new IntRectangle { x = 0, y = 0, width = Width, height = Height },
    };

    public static VideoSourceConfiguration VideoSourceConfiguration(RadarModel radar, bool hasH264, bool inProfile = true)
    {
        var streams = RadarStreamsModel.VisibleStreams(radar, hasH264);
        if (streams.Count == 0) return VideoSourceConfiguration(inProfile);
        int width = 0, height = 0;
        foreach (var stream in streams)
        {
            var (w, h) = RadarStreamsModel.ResolutionOf(stream);
            width = Math.Max(width, w);
            height = Math.Max(height, h);
        }
        return new VideoSourceConfiguration
        {
            token = VideoSourceConfigurationToken,
            Name = "Radar View Source",
            UseCount = inProfile ? streams.Count : 0,
            SourceToken = VideoSourceToken,
            Bounds = new IntRectangle { x = 0, y = 0, width = width, height = height },
        };
    }

    public static VideoEncoder2Configuration VideoEncoderConfiguration(RadarModel radar, StreamModel stream)
    {
        var video = stream.Codec == StreamCodec.Jpeg ? RadarStreamsModel.VideoOf(stream) : null;
        var h264 = stream.Codec == StreamCodec.H264 ? RadarStreamsModel.H264Of(stream) : null;
        return Media2Config.EncoderConfiguration(stream, video, h264);
    }

    public static VideoEncoder2ConfigurationOptions VideoEncoderConfigurationOptions(RadarModel radar, StreamModel stream, bool currentResolutionFirst = true)
    {
        var video = stream.Codec == StreamCodec.Jpeg ? RadarStreamsModel.VideoOf(stream) : null;
        var h264 = stream.Codec == StreamCodec.H264 ? RadarStreamsModel.H264Of(stream) : null;
        return Media2Config.Options(stream, video, h264, currentResolutionFirst);
    }

    public static MetadataConfiguration MetadataConfiguration(RadarModel radar) =>
        MetadataConfiguration(radar, RadarStreamsModel.DefaultToken);

    public static MetadataConfiguration MetadataConfiguration(RadarModel radar, string streamToken)
    {
        var stream = RadarStreamsModel.Find(radar, streamToken);
        string token = stream?.Token ?? streamToken;
        var metadata = EffectiveMetadata(radar, token);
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
        string metadataToken = stream == null ? MetadataConfigurationToken : MetadataTokenOf(stream);
        return new MetadataConfiguration
        {
            token = metadataToken,
            Name = string.IsNullOrEmpty(metadata.Name) ? DefaultMetadataName : metadata.Name,
            UseCount = HasConfiguration(radar, token, "Metadata") ? 1 : 0,
            Analytics = metadata.Analytics, AnalyticsSpecified = true,
            Events = events,
            // No PTZ status: a radar has no head.
            PTZStatus = null,
            Multicast = CameraMedia.NoMulticast(),
            SessionTimeout = SessionTimeout,
        };
    }

    public static MetadataConfigurationOptions MetadataConfigurationOptions() => CameraMedia.MetadataConfigurationOptions(hasPtz: false);

    public static VideoAnalyticsConfiguration AnalyticsConfiguration(RadarModel radar) =>
        AnalyticsConfiguration(radar, RadarStreamsModel.DefaultToken);

    public static VideoAnalyticsConfiguration AnalyticsConfiguration(RadarModel radar, string streamToken)
    {
        var stream = RadarStreamsModel.Find(radar, streamToken);
        string token = stream?.Token ?? streamToken;
        var modules = new List<Config>();
        if (EffectiveAnalyticsModuleName(radar, token) is { Length: > 0 } moduleName)
            modules.Add(ModuleConfig(moduleName));
        return new VideoAnalyticsConfiguration
        {
            token = stream == null ? AnalyticsConfigurationToken : AnalyticsTokenOf(stream),
            Name = "GroundTruth",
            UseCount = HasConfiguration(radar, token, "Analytics") ? 1 : 0,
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

    public static void CheckVideoSourceConfiguration(string? token)
    {
        if (!string.IsNullOrEmpty(token) && token != VideoSourceConfigurationToken) throw OnvifFault.NoConfig(token);
    }

    // The configuration token of a Media2 configuration type on one profile stream, or null for an
    // unknown type.
    public static string? ConfigurationTokenOf(StreamModel stream, string? type) => type switch
    {
        "VideoSource" => VideoSourceConfigurationToken,
        "VideoEncoder" => EncoderTokenOf(stream),
        "Analytics" => AnalyticsTokenOf(stream),
        "Metadata" => MetadataTokenOf(stream),
        _ => null,
    };

    // The configuration types of the radar device as a whole, for GetServiceCapabilities.
    public static string[] SupportedConfigurationTypes() => [.. ProfileConfigurationTypes];

    // SetMetadataConfiguration for the profile that owns the metadata configuration token. The
    // configuration keeps its fixed parts and stores the name, analytics flag, event streaming flag
    // and topic filter. The read-modify-write happens inside one WorldStore.Update; true when the
    // effective settings actually changed (and ConfigurationChanged belongs to be published).
    public static bool ApplyMetadataSettings(OnvifRequestContext context, MetadataConfiguration? configuration)
    {
        if (configuration == null) throw OnvifFault.InvalidArgValue("The request has no configuration.");
        var radar = context.CurrentRadar;
        var stream = FindStreamByMetadataToken(radar, configuration.token);
        if (stream == null || !RadarStreamsModel.IsVisible(stream, context.HasH264))
            throw OnvifFault.NoConfig(configuration.token ?? "");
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
            var currentRadar = world.Radars.Single(r => string.Equals(r.Id, context.Device.Id, StringComparison.OrdinalIgnoreCase));
            var targetStream = RadarStreamsModel.Find(currentRadar, stream.Token)
                               ?? throw OnvifFault.NoConfig(configuration.token ?? "");
            var current = EffectiveMetadata(currentRadar, targetStream.Token);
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
            SetProfileMetadata(currentRadar, targetStream, stored);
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
