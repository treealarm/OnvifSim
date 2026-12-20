using OnvifSim.Onvif.Events;
using OnvifSim.Onvif.Soap;
using OnvifSim.Onvif.Wsdl;
using OnvifSim.Onvif.Wsdl.Media2;
using OnvifSim.World;
using static OnvifSim.Onvif.Services.CameraMedia;

namespace OnvifSim.Onvif.Services;

// Media2 (ver20): the same operations for cameras and radars, driven by the device's description
// (its model streams, visibility, metadata/analytics support and PTZ). Cameras keep their profile
// and configuration composition; radars add Profile M's per-profile composition in
// RadarProfileMHandlers but share every other Media2 operation here.
[OnvifService(typeof(Media2), "media2_service", 21, 12, Kinds = new[] { OnvifDeviceKind.Camera, OnvifDeviceKind.Radar })]
public sealed class Media2Handlers(OnvifRequestContext context)
{
    private static readonly string[] CameraStreamProtocols = ["RtspUnicast", "RTSP"];
    private static readonly string[] RadarStreamProtocols = ["RtspUnicast", "RTSP", "RtspOverHttp"];

    private CameraModel Camera => context.Camera;
    private RadarModel Radar => context.CurrentRadar;
    private bool IsRadar => context.IsRadar;

    private IReadOnlyList<StreamModel> VisibleStreams() =>
        IsRadar ? RadarStreamsModel.VisibleStreams(Radar, context.HasH264) : CameraMedia.VisibleStreams(context);

    private StreamModel StreamOfProfile(string? token)
    {
        if (!IsRadar) return CameraMedia.StreamOfProfile(context, token);
        var stream = RadarStreamsModel.Find(Radar, token);
        return stream != null && RadarStreamsModel.IsVisible(stream, context.HasH264)
            ? stream
            : throw OnvifFault.NoProfile(token ?? "");
    }

    private StreamModel StreamOfEncoder(string? token)
    {
        if (!IsRadar) return CameraMedia.StreamOfEncoder(context, token);
        var stream = RadarMedia.FindStreamByEncoderToken(Radar, token);
        return stream != null && RadarStreamsModel.IsVisible(stream, context.HasH264)
            ? stream
            : throw OnvifFault.NoConfig(token ?? "");
    }

    private StreamModel? FindStreamByMetadataToken(string? token)
    {
        var stream = RadarMedia.FindStreamByMetadataToken(Radar, token);
        return stream != null && RadarStreamsModel.IsVisible(stream, context.HasH264) ? stream : null;
    }

    private StreamModel? FindStreamByAnalyticsToken(string? token)
    {
        var stream = RadarMedia.FindStreamByAnalyticsToken(Radar, token);
        return stream != null && RadarStreamsModel.IsVisible(stream, context.HasH264) ? stream : null;
    }

    private void CheckProfile(string? profileToken)
    {
        if (!string.IsNullOrEmpty(profileToken)) StreamOfProfile(profileToken);
    }

    private bool HasConfiguration(StreamModel stream, string type) =>
        !IsRadar || RadarMedia.HasConfiguration(Radar, stream.Token, type);

    private VideoModel VideoOf(StreamModel stream) =>
        IsRadar ? RadarStreamsModel.VideoOf(stream) : CameraMedia.VideoOf(Camera, stream);

    private H264Model H264Of(StreamModel stream) =>
        IsRadar ? RadarStreamsModel.H264Of(stream) : CameraMedia.H264Of(Camera, stream);

    // Capabilities21, ProfileCapabilities2 and StreamingCapabilities1 are the tr2: types: svcutil numbers
    // classes whose names other namespaces already took.
    public GetServiceCapabilitiesResponse GetServiceCapabilities(GetServiceCapabilitiesRequest request) => new()
    {
        Capabilities = new Capabilities21
        {
            ProfileCapabilities = new ProfileCapabilities2
            {
                MaximumNumberOfProfiles = VisibleStreams().Count, MaximumNumberOfProfilesSpecified = true,
                ConfigurationsSupported = IsRadar
                    ? RadarMedia.SupportedConfigurationTypes()
                    : context.HasPtz
                        ? ["VideoSource", "VideoEncoder", "Analytics", "Metadata", "PTZ"]
                        : ["VideoSource", "VideoEncoder", "Analytics", "Metadata"],
            },
            StreamingCapabilities = new StreamingCapabilities1
            {
                RTSPStreaming = true, RTSPStreamingSpecified = true,
                RTPMulticast = false, RTPMulticastSpecified = true,
                RTP_RTSP_TCP = true, RTP_RTSP_TCPSpecified = true,
                NonAggregateControl = false, NonAggregateControlSpecified = true,
            },
            SnapshotUri = true, SnapshotUriSpecified = true,
            Rotation = false, RotationSpecified = true,
            OSD = false, OSDSpecified = true,
        },
    };

    // Configurations are included only for the types asked for, per Media2: none when Type is absent.
    public GetProfilesResponse GetProfiles(GetProfilesRequest request)
    {
        var streams = string.IsNullOrEmpty(request.Token) ? VisibleStreams() : [StreamOfProfile(request.Token)];
        var types = request.Type ?? [];
        bool all = types.Contains("All");
        bool videoSource = all || types.Contains("VideoSource");
        bool videoEncoder = all || types.Contains("VideoEncoder");
        bool ptz = context.HasPtz && (all || types.Contains("PTZ"));
        bool analytics = all || types.Contains("Analytics");
        bool metadata = all || types.Contains("Metadata");
        return new GetProfilesResponse
        {
            Profiles = streams.Select(stream =>
            {
                bool hasSource = videoSource && HasConfiguration(stream, "VideoSource");
                bool hasEncoder = videoEncoder && HasConfiguration(stream, "VideoEncoder");
                bool hasAnalytics = analytics && HasConfiguration(stream, "Analytics");
                bool hasMetadata = metadata && HasConfiguration(stream, "Metadata");
                return new MediaProfile
                {
                    token = stream.Token,
                    @fixed = true,
                    fixedSpecified = true,
                    Name = IsRadar ? RadarMedia.EffectiveProfileName(Radar, stream.Token) : stream.Name,
                    Configurations = hasSource || hasEncoder || ptz || hasAnalytics || hasMetadata
                        ? new ConfigurationSet
                        {
                            VideoSource = hasSource ? SourceConfiguration() : null,
                            VideoEncoder = hasEncoder ? EncoderConfiguration(stream) : null,
                            Analytics = hasAnalytics ? AnalyticsConfiguration(stream) : null,
                            PTZ = ptz ? PtzConfiguration() : null,
                            Metadata = hasMetadata ? MetadataConfiguration(stream) : null,
                        }
                        : null,
                };
            }).ToArray(),
        };
    }

    public GetVideoSourceConfigurationsResponse GetVideoSourceConfigurations(GetVideoSourceConfigurationsRequest request)
    {
        CheckVideoSourceConfiguration(request.ConfigurationToken);
        CheckProfile(request.ProfileToken);
        bool inProfile = true;
        if (!string.IsNullOrEmpty(request.ProfileToken))
            inProfile = HasConfiguration(StreamOfProfile(request.ProfileToken), "VideoSource");
        return new GetVideoSourceConfigurationsResponse
        {
            Configurations = inProfile ? [SourceConfiguration()] : [],
        };
    }

    public GetVideoEncoderConfigurationsResponse GetVideoEncoderConfigurations(GetVideoEncoderConfigurationsRequest request)
    {
        if (IsRadar)
        {
            CheckProfile(request.ProfileToken);
            if (!string.IsNullOrEmpty(request.ConfigurationToken))
                return new GetVideoEncoderConfigurationsResponse { Configurations = [EncoderConfiguration(StreamOfEncoder(request.ConfigurationToken))] };
            if (!string.IsNullOrEmpty(request.ProfileToken))
            {
                var stream = StreamOfProfile(request.ProfileToken);
                return new GetVideoEncoderConfigurationsResponse
                {
                    Configurations = HasConfiguration(stream, "VideoEncoder") ? [EncoderConfiguration(stream)] : [],
                };
            }
            return new GetVideoEncoderConfigurationsResponse
            {
                Configurations = VisibleStreams().Select(EncoderConfiguration).ToArray(),
            };
        }
        return new GetVideoEncoderConfigurationsResponse
        {
            Configurations = CameraMedia.SelectStreams(context, request.ConfigurationToken, request.ProfileToken)
                .Select(EncoderConfiguration).ToArray(),
        };
    }

    public GetVideoEncoderConfigurationOptionsResponse GetVideoEncoderConfigurationOptions(GetVideoEncoderConfigurationOptionsRequest request)
    {
        if (IsRadar)
        {
            CheckProfile(request.ProfileToken);
            if (!string.IsNullOrEmpty(request.ConfigurationToken))
                return new GetVideoEncoderConfigurationOptionsResponse { Options = [EncoderOptions(StreamOfEncoder(request.ConfigurationToken))] };
            if (!string.IsNullOrEmpty(request.ProfileToken))
            {
                var stream = StreamOfProfile(request.ProfileToken);
                return new GetVideoEncoderConfigurationOptionsResponse
                {
                    Options = HasConfiguration(stream, "VideoEncoder") ? [EncoderOptions(stream)] : [],
                };
            }
            var options = VisibleStreams()
                .GroupBy(stream => stream.Codec)
                .Select(group => EncoderOptions(group.First()))
                .ToArray();
            return new GetVideoEncoderConfigurationOptionsResponse { Options = options };
        }
        return new GetVideoEncoderConfigurationOptionsResponse
        {
            Options = CameraMedia.OptionStreams(context, request.ConfigurationToken, request.ProfileToken)
                .Select(stream => stream.Codec == StreamCodec.H264 ? H264Options(stream) : JpegOptions(stream))
                .ToArray(),
        };
    }

    public SetVideoEncoderConfigurationResponse SetVideoEncoderConfiguration(SetVideoEncoderConfigurationRequest request)
    {
        var configuration = request.Configuration;
        if (configuration?.Resolution == null)
            throw OnvifFault.InvalidArgValue("The configuration needs a resolution.");
        var resolution = configuration.Resolution;
        var rateControl = configuration.RateControl;
        var stream = StreamOfEncoder(configuration.token);
        if (stream.Codec == StreamCodec.H264)
            MediaSettings.ApplyH264Settings(context, stream, configuration.Encoding ?? "", resolution.Width, resolution.Height,
                rateControl?.FrameRateLimit ?? H264Of(stream).Fps, rateControl?.BitrateLimit,
                configuration.GovLengthSpecified ? configuration.GovLength : null);
        else
            MediaSettings.ApplyJpegSettings(context, stream, configuration.Encoding ?? "", resolution.Width, resolution.Height,
                rateControl?.FrameRateLimit ?? VideoOf(stream).Fps, configuration.Quality);
        return new SetVideoEncoderConfigurationResponse();
    }

    public GetStreamUriResponse GetStreamUri(GetStreamUriRequest request)
    {
        var stream = StreamOfProfile(request.ProfileToken);
        var protocols = IsRadar ? RadarStreamProtocols : CameraStreamProtocols;
        if (!protocols.Contains(request.Protocol, StringComparer.OrdinalIgnoreCase))
            throw OnvifFault.InvalidArgValue($"Stream protocol '{request.Protocol}' is not supported; use {string.Join(" or ", protocols)}.");
        if (IsRadar)
        {
            bool complete = HasConfiguration(stream, "VideoSource")
                            && (HasConfiguration(stream, "VideoEncoder") || HasConfiguration(stream, "Metadata"));
            if (!complete) throw OnvifFault.IncompleteConfiguration(stream.Token);
            return new GetStreamUriResponse
            {
                Uri = request.Protocol.Equals("RtspOverHttp", StringComparison.OrdinalIgnoreCase)
                    ? context.HttpUri(stream.Path)
                    : context.StreamUriOf(stream.Path),
            };
        }
        return new GetStreamUriResponse { Uri = context.StreamUriOf(stream.Path) };
    }

    public GetSnapshotUriResponse GetSnapshotUri(GetSnapshotUriRequest request)
    {
        CheckProfile(request.ProfileToken);
        return new GetSnapshotUriResponse { Uri = context.HttpUri("onvif/snapshot.jpg") };
    }

    public GetAudioEncoderConfigurationsResponse GetAudioEncoderConfigurations(GetAudioEncoderConfigurationsRequest request) =>
        new() { Configurations = [] };

    public GetMetadataConfigurationsResponse GetMetadataConfigurations(GetMetadataConfigurationsRequest request)
    {
        if (IsRadar)
        {
            StreamModel? fromToken = null;
            if (!string.IsNullOrEmpty(request.ConfigurationToken))
            {
                fromToken = FindStreamByMetadataToken(request.ConfigurationToken)
                            ?? throw OnvifFault.NoConfig(request.ConfigurationToken);
            }
            CheckProfile(request.ProfileToken);
            if (!string.IsNullOrEmpty(request.ProfileToken))
            {
                var stream = StreamOfProfile(request.ProfileToken);
                if (fromToken != null && !string.Equals(fromToken.Token, stream.Token, StringComparison.OrdinalIgnoreCase))
                    return new GetMetadataConfigurationsResponse { Configurations = [] };
                return new GetMetadataConfigurationsResponse
                {
                    Configurations = HasConfiguration(stream, "Metadata") ? [MetadataConfiguration(stream)] : [],
                };
            }
            if (fromToken != null)
                return new GetMetadataConfigurationsResponse { Configurations = [MetadataConfiguration(fromToken)] };
            return new GetMetadataConfigurationsResponse
            {
                Configurations = VisibleStreams().Select(MetadataConfiguration).ToArray(),
            };
        }
        CheckMetadataConfiguration(request.ConfigurationToken);
        CheckProfile(request.ProfileToken);
        return new GetMetadataConfigurationsResponse { Configurations = [MetadataConfiguration()] };
    }

    public GetMetadataConfigurationOptionsResponse GetMetadataConfigurationOptions(GetMetadataConfigurationOptionsRequest request)
    {
        if (IsRadar)
        {
            if (!string.IsNullOrEmpty(request.ConfigurationToken) && FindStreamByMetadataToken(request.ConfigurationToken) == null)
                throw OnvifFault.NoConfig(request.ConfigurationToken);
            CheckProfile(request.ProfileToken);
            bool inProfile = string.IsNullOrEmpty(request.ProfileToken)
                             || HasConfiguration(StreamOfProfile(request.ProfileToken), "Metadata");
            return new GetMetadataConfigurationOptionsResponse { Options = inProfile ? RadarMedia.MetadataConfigurationOptions() : null };
        }
        CheckMetadataConfiguration(request.ConfigurationToken);
        CheckProfile(request.ProfileToken);
        return new GetMetadataConfigurationOptionsResponse { Options = MetadataConfigurationOptions(context) };
    }

    public SetMetadataConfigurationResponse SetMetadataConfiguration(SetMetadataConfigurationRequest request)
    {
        if (IsRadar)
        {
            if (RadarMedia.ApplyMetadataSettings(context, request.Configuration))
                MediaEvents.PublishConfigurationChanged(context, request.Configuration!.token!, "Metadata");
        }
        else
        {
            ApplyMetadataSettings(context, request.Configuration);
        }
        return new SetMetadataConfigurationResponse();
    }

    public GetAnalyticsConfigurationsResponse GetAnalyticsConfigurations(GetAnalyticsConfigurationsRequest request)
    {
        if (IsRadar)
        {
            StreamModel? fromToken = null;
            if (!string.IsNullOrEmpty(request.ConfigurationToken))
            {
                fromToken = FindStreamByAnalyticsToken(request.ConfigurationToken)
                            ?? throw OnvifFault.NoConfig(request.ConfigurationToken);
            }
            CheckProfile(request.ProfileToken);
            if (!string.IsNullOrEmpty(request.ProfileToken))
            {
                var stream = StreamOfProfile(request.ProfileToken);
                if (fromToken != null && !string.Equals(fromToken.Token, stream.Token, StringComparison.OrdinalIgnoreCase))
                    return new GetAnalyticsConfigurationsResponse { Configurations = [] };
                return new GetAnalyticsConfigurationsResponse
                {
                    Configurations = HasConfiguration(stream, "Analytics") ? [AnalyticsConfiguration(stream)] : [],
                };
            }
            if (fromToken != null)
                return new GetAnalyticsConfigurationsResponse { Configurations = [AnalyticsConfiguration(fromToken)] };
            return new GetAnalyticsConfigurationsResponse
            {
                Configurations = VisibleStreams().Select(AnalyticsConfiguration).ToArray(),
            };
        }
        CheckAnalyticsConfiguration(request.ConfigurationToken);
        CheckProfile(request.ProfileToken);
        return new GetAnalyticsConfigurationsResponse { Configurations = [AnalyticsConfiguration()] };
    }

    public SetSynchronizationPointResponse SetSynchronizationPoint(SetSynchronizationPointRequest request)
    {
        CheckProfile(request.ProfileToken);
        SynchronizationPoint.Request(context, request.ProfileToken);
        return new SetSynchronizationPointResponse();
    }

    public GetOSDsResponse GetOSDs(GetOSDsRequest request)
    {
        if (IsRadar) throw OnvifFault.ActionNotSupported("GetOSDs");
        return new GetOSDsResponse { OSDs = [] };
    }

    public GetOSDOptionsResponse GetOSDOptions(GetOSDOptionsRequest request)
    {
        if (IsRadar) throw OnvifFault.ActionNotSupported("GetOSDOptions");
        CheckVideoSourceConfiguration(request.ConfigurationToken);
        return new GetOSDOptionsResponse { OSDOptions = NoOsdOptions() };
    }

    private VideoEncoder2Configuration EncoderConfiguration(StreamModel stream) =>
        Media2Config.EncoderConfiguration(stream, stream.Codec == StreamCodec.Jpeg ? VideoOf(stream) : null,
            stream.Codec == StreamCodec.H264 ? H264Of(stream) : null);

    private VideoEncoder2ConfigurationOptions EncoderOptions(StreamModel stream) =>
        Media2Config.Options(stream, stream.Codec == StreamCodec.Jpeg ? VideoOf(stream) : null,
            stream.Codec == StreamCodec.H264 ? H264Of(stream) : null, currentResolutionFirst: IsRadar);

    private VideoSourceConfiguration SourceConfiguration() =>
        IsRadar ? RadarMedia.VideoSourceConfiguration(Radar, context.HasH264) : VideoSourceConfiguration(context);

    private VideoAnalyticsConfiguration AnalyticsConfiguration(StreamModel stream) =>
        IsRadar ? RadarMedia.AnalyticsConfiguration(Radar, stream.Token) : CameraMedia.AnalyticsConfiguration(context);

    private MetadataConfiguration MetadataConfiguration(StreamModel stream) =>
        IsRadar ? RadarMedia.MetadataConfiguration(Radar, stream.Token) : CameraMedia.MetadataConfiguration(context);

    private VideoAnalyticsConfiguration AnalyticsConfiguration() => CameraMedia.AnalyticsConfiguration(context);

    private MetadataConfiguration MetadataConfiguration() => CameraMedia.MetadataConfiguration(context);

    private PTZConfiguration? PtzConfiguration()
    {
        if (!context.HasPtz) return null;
        var configuration = CameraPtz.Configuration(Camera.Ptz!);
        configuration.UseCount = VisibleStreams().Count;
        return configuration;
    }

    private VideoEncoder2ConfigurationOptions JpegOptions(StreamModel stream) => Media2Config.JpegOptions(VideoOf(stream));

    private VideoEncoder2ConfigurationOptions H264Options(StreamModel stream) => Media2Config.H264Options(H264Of(stream));
}
