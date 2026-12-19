using OnvifSim.Onvif.Events;
using OnvifSim.Onvif.Wsdl;
using OnvifSim.Onvif.Wsdl.Media2;
using OnvifSim.Onvif.Soap;
using OnvifSim.World;
using static OnvifSim.Onvif.Services.CameraMedia;
using MediaContract = OnvifSim.Onvif.Wsdl.Media;

namespace OnvifSim.Onvif.Services;

// Media2 for a virtual radar: one profile, Radar View, with a synthetic top-down video source and a
// metadata configuration. The video parameters are fixed, but a Profile M client may add and remove
// the profile's configurations, rename it, change the metadata configuration's name, analytics flag
// and event filter, and manage the single analytics module; all of that lives in the radar model.
[OnvifService(typeof(Media2), "media2_service", 21, 12, Kinds = new[] { OnvifDeviceKind.Radar })]
public sealed class RadarMedia2Handlers(OnvifRequestContext context)
{
    // Media2 stream protocols this device serves: RTP/RTSP with UDP or TCP, and the Profile M
    // HTTP/HTTPS tunnel (RtspOverHttp, same port as the web service).
    private static readonly string[] SupportedStreamProtocols = ["RtspUnicast", "RTSP", "RtspOverHttp"];

    private RadarModel Radar => context.CurrentRadar;

    public GetServiceCapabilitiesResponse GetServiceCapabilities(GetServiceCapabilitiesRequest request) => new()
    {
        Capabilities = new Capabilities21
        {
            ProfileCapabilities = new ProfileCapabilities2
            {
                MaximumNumberOfProfiles = 1, MaximumNumberOfProfilesSpecified = true,
                ConfigurationsSupported = [.. RadarMedia.ProfileConfigurationTypes],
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

    // Configurations are included only for the types asked for and only when the profile carries
    // them, per Media2: none when Type is absent.
    public GetProfilesResponse GetProfiles(GetProfilesRequest request)
    {
        RadarMedia.CheckProfile(request.Token);
        var radar = Radar;
        var types = request.Type ?? [];
        bool all = types.Contains("All");
        bool videoSource = all || types.Contains("VideoSource");
        bool videoEncoder = all || types.Contains("VideoEncoder");
        bool analytics = all || types.Contains("Analytics");
        bool metadata = all || types.Contains("Metadata");
        bool hasSource = videoSource && RadarMedia.HasConfiguration(radar, "VideoSource");
        bool hasEncoder = videoEncoder && RadarMedia.HasConfiguration(radar, "VideoEncoder");
        bool hasAnalytics = analytics && RadarMedia.HasConfiguration(radar, "Analytics");
        bool hasMetadata = metadata && RadarMedia.HasConfiguration(radar, "Metadata");
        return new GetProfilesResponse
        {
            Profiles =
            [
                new MediaProfile
                {
                    token = RadarMedia.ProfileToken,
                    @fixed = true,
                    fixedSpecified = true,
                    Name = RadarMedia.EffectiveProfileName(radar),
                    Configurations = hasSource || hasEncoder || hasAnalytics || hasMetadata
                        ? new ConfigurationSet
                        {
                            VideoSource = hasSource ? RadarMedia.VideoSourceConfiguration() : null,
                            VideoEncoder = hasEncoder ? RadarMedia.VideoEncoderConfiguration() : null,
                            Analytics = hasAnalytics ? RadarMedia.AnalyticsConfiguration(radar) : null,
                            PTZ = null,
                            Metadata = hasMetadata ? RadarMedia.MetadataConfiguration(radar) : null,
                        }
                        : null,
                },
            ],
        };
    }

    public GetVideoSourceConfigurationsResponse GetVideoSourceConfigurations(GetVideoSourceConfigurationsRequest request)
    {
        RadarMedia.CheckVideoSourceConfiguration(request.ConfigurationToken);
        RadarMedia.CheckProfile(request.ProfileToken);
        var radar = Radar;
        bool inProfile = string.IsNullOrEmpty(request.ProfileToken) || RadarMedia.HasConfiguration(radar, "VideoSource");
        return new GetVideoSourceConfigurationsResponse
        {
            Configurations = inProfile ? [RadarMedia.VideoSourceConfiguration()] : [],
        };
    }

    public GetVideoEncoderConfigurationsResponse GetVideoEncoderConfigurations(GetVideoEncoderConfigurationsRequest request)
    {
        RadarMedia.CheckEncoderConfiguration(request.ConfigurationToken);
        RadarMedia.CheckProfile(request.ProfileToken);
        var radar = Radar;
        bool inProfile = string.IsNullOrEmpty(request.ProfileToken) || RadarMedia.HasConfiguration(radar, "VideoEncoder");
        return new GetVideoEncoderConfigurationsResponse
        {
            Configurations = inProfile ? [RadarMedia.VideoEncoderConfiguration()] : [],
        };
    }

    public GetVideoEncoderConfigurationOptionsResponse GetVideoEncoderConfigurationOptions(GetVideoEncoderConfigurationOptionsRequest request)
    {
        RadarMedia.CheckEncoderConfiguration(request.ConfigurationToken);
        RadarMedia.CheckProfile(request.ProfileToken);
        return new GetVideoEncoderConfigurationOptionsResponse { Options = [RadarMedia.VideoEncoderConfigurationOptions()] };
    }

    public GetStreamUriResponse GetStreamUri(GetStreamUriRequest request)
    {
        RadarMedia.CheckProfile(request.ProfileToken);
        if (!SupportedStreamProtocols.Contains(request.Protocol, StringComparer.OrdinalIgnoreCase))
            throw OnvifFault.InvalidArgValue($"Stream protocol '{request.Protocol}' is not supported; use {string.Join(" or ", SupportedStreamProtocols)}.");
        var radar = Radar;
        bool complete = RadarMedia.HasConfiguration(radar, "VideoSource")
                        && (RadarMedia.HasConfiguration(radar, "VideoEncoder") || RadarMedia.HasConfiguration(radar, "Metadata"));
        if (!complete) throw OnvifFault.IncompleteConfiguration(RadarMedia.ProfileToken);
        if (request.Protocol.Equals("RtspOverHttp", StringComparison.OrdinalIgnoreCase))
            return new GetStreamUriResponse { Uri = context.HttpUri(DeviceEndpoints.RadarPath(radar)) };
        return new GetStreamUriResponse { Uri = context.StreamUriOf(DeviceEndpoints.RadarPath(radar)) };
    }

    public GetSnapshotUriResponse GetSnapshotUri(GetSnapshotUriRequest request)
    {
        RadarMedia.CheckProfile(request.ProfileToken);
        return new GetSnapshotUriResponse { Uri = context.XAddr("snapshot.jpg") };
    }

    public GetAudioEncoderConfigurationsResponse GetAudioEncoderConfigurations(GetAudioEncoderConfigurationsRequest request) =>
        new() { Configurations = [] };

    public GetMetadataConfigurationsResponse GetMetadataConfigurations(GetMetadataConfigurationsRequest request)
    {
        RadarMedia.CheckMetadataConfiguration(request.ConfigurationToken);
        RadarMedia.CheckProfile(request.ProfileToken);
        var radar = Radar;
        bool inProfile = string.IsNullOrEmpty(request.ProfileToken) || RadarMedia.HasConfiguration(radar, "Metadata");
        return new GetMetadataConfigurationsResponse
        {
            Configurations = inProfile ? [RadarMedia.MetadataConfiguration(radar)] : [],
        };
    }

    public GetMetadataConfigurationOptionsResponse GetMetadataConfigurationOptions(GetMetadataConfigurationOptionsRequest request)
    {
        RadarMedia.CheckMetadataConfiguration(request.ConfigurationToken);
        RadarMedia.CheckProfile(request.ProfileToken);
        return new GetMetadataConfigurationOptionsResponse { Options = RadarMedia.MetadataConfigurationOptions() };
    }

    public SetMetadataConfigurationResponse SetMetadataConfiguration(SetMetadataConfigurationRequest request)
    {
        RadarMedia.ApplyMetadataSettings(context, request.Configuration);
        MediaEvents.PublishConfigurationChanged(context, RadarMedia.MetadataConfigurationToken, "Metadata");
        return new SetMetadataConfigurationResponse();
    }

    public GetAnalyticsConfigurationsResponse GetAnalyticsConfigurations(GetAnalyticsConfigurationsRequest request)
    {
        RadarMedia.CheckAnalyticsConfiguration(request.ConfigurationToken);
        RadarMedia.CheckProfile(request.ProfileToken);
        var radar = Radar;
        bool inProfile = string.IsNullOrEmpty(request.ProfileToken) || RadarMedia.HasConfiguration(radar, "Analytics");
        return new GetAnalyticsConfigurationsResponse
        {
            Configurations = inProfile ? [RadarMedia.AnalyticsConfiguration(radar)] : [],
        };
    }

    public AddConfigurationResponse AddConfiguration(AddConfigurationRequest request)
    {
        RequireProfile(request.ProfileToken);
        var radar = Radar;
        var configurations = RadarMedia.EffectiveConfigurations(radar).ToList();
        foreach (var reference in request.Configuration ?? [])
        {
            if (reference == null) continue;
            if (string.Equals(reference.Type, "All", StringComparison.OrdinalIgnoreCase)) continue;
            string type = RequireType(reference.Type);
            string expectedToken = RadarMedia.ConfigurationTokenOf(type)!;
            if (!string.Equals(reference.Token, expectedToken, StringComparison.Ordinal))
                throw OnvifFault.NoConfig(reference.Token ?? "");
            if (!configurations.Contains(type, StringComparer.Ordinal)) configurations.Add(type);
        }
        string? name = request.Name is { Length: > 0 } requested ? requested : null;
        if (name is { Length: > 64 }) throw OnvifFault.ConfigModify("The profile name must be at most 64 characters.");
        var stored = RadarMedia.ProfileConfigurationTypes.Where(configurations.Contains).ToList();
        var radarId = context.Radar.Id;
        context.Store.Update(world =>
        {
            var current = world.Radars.Single(r => r.Id == radarId);
            current.ProfileConfigurations = stored;
            if (name != null) current.ProfileName = name;
        });
        MediaEvents.PublishProfileChanged(context, RadarMedia.ProfileToken);
        return new AddConfigurationResponse();
    }

    public RemoveConfigurationResponse RemoveConfiguration(RemoveConfigurationRequest request)
    {
        RequireProfile(request.ProfileToken);
        var radar = Radar;
        var configurations = RadarMedia.EffectiveConfigurations(radar).ToList();
        var references = request.Configuration ?? [];
        if (references.Any(reference => reference != null && string.Equals(reference.Type, "All", StringComparison.OrdinalIgnoreCase)))
        {
            configurations.Clear();
        }
        else
        {
            foreach (var reference in references)
            {
                if (reference == null || string.IsNullOrEmpty(reference.Type)) continue;
                string type = RequireType(reference.Type);
                configurations.Remove(type);
            }
        }
        var stored = RadarMedia.ProfileConfigurationTypes.Where(configurations.Contains).ToList();
        var radarId = context.Radar.Id;
        context.Store.Update(world => world.Radars.Single(r => r.Id == radarId).ProfileConfigurations = stored);
        MediaEvents.PublishProfileChanged(context, RadarMedia.ProfileToken);
        return new RemoveConfigurationResponse();
    }

    public SetSynchronizationPointResponse SetSynchronizationPoint(SetSynchronizationPointRequest request)
    {
        RadarMedia.CheckProfile(request.ProfileToken);
        SynchronizationPoint.Request(context);
        return new SetSynchronizationPointResponse();
    }

    private static void RequireProfile(string? token)
    {
        if (!string.Equals(token, RadarMedia.ProfileToken, StringComparison.Ordinal))
            throw OnvifFault.NoProfile(token ?? "");
    }

    private static string RequireType(string? type)
    {
        if (RadarMedia.ConfigurationTokenOf(type) is null)
            throw OnvifFault.InvalidArgValue($"Configuration type '{type}' is not supported by the radar.");
        return type!;
    }
}

// A radar has no Media1 service and does not advertise one, but some clients ask the legacy
// trt:GetVideoSources without checking Media2 first; answer it from the same fixed source.
[OnvifService(typeof(MediaContract.Media), "media_service", 21, 12, Listed = false, Kinds = new[] { OnvifDeviceKind.Radar })]
public sealed class RadarVideoSourcesHandler
{
    // Devices of a handler are created with the request context; this legacy operation needs none.
    public RadarVideoSourcesHandler(OnvifRequestContext context) => _ = context;

    public MediaContract.GetVideoSourcesResponse GetVideoSources(MediaContract.GetVideoSourcesRequest request) =>
        new() { VideoSources = [RadarMedia.VideoSource()] };
}
