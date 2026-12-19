using OnvifSim.Onvif.Wsdl;
using OnvifSim.Onvif.Wsdl.Media2;
using OnvifSim.Onvif.Soap;
using OnvifSim.World;
using static OnvifSim.Onvif.Services.CameraMedia;
using MediaContract = OnvifSim.Onvif.Wsdl.Media;

namespace OnvifSim.Onvif.Services;

// Media2 for a virtual radar: one fixed profile, Radar View, with a synthetic top-down video source
// and a metadata configuration. Unlike a camera's streams, nothing here is configurable.
[OnvifService(typeof(Media2), "media2_service", 21, 12, Kinds = new[] { OnvifDeviceKind.Radar })]
public sealed class RadarMedia2Handlers(OnvifRequestContext context)
{
    // Media2 stream protocols this device serves (ONVIF Media2 5.2.4: RtspUnicast, RTSP).
    private static readonly string[] SupportedStreamProtocols = ["RtspUnicast", "RTSP"];

    public GetServiceCapabilitiesResponse GetServiceCapabilities(GetServiceCapabilitiesRequest request) => new()
    {
        Capabilities = new Capabilities21
        {
            ProfileCapabilities = new ProfileCapabilities2
            {
                MaximumNumberOfProfiles = 1, MaximumNumberOfProfilesSpecified = true,
                ConfigurationsSupported = ["VideoSource", "VideoEncoder", "Analytics", "Metadata"],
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
        RadarMedia.CheckProfile(request.Token);
        var types = request.Type ?? [];
        bool all = types.Contains("All");
        bool videoSource = all || types.Contains("VideoSource");
        bool videoEncoder = all || types.Contains("VideoEncoder");
        bool analytics = all || types.Contains("Analytics");
        bool metadata = all || types.Contains("Metadata");
        return new GetProfilesResponse
        {
            Profiles =
            [
                new MediaProfile
                {
                    token = RadarMedia.ProfileToken,
                    @fixed = true,
                    fixedSpecified = true,
                    Name = RadarMedia.ProfileName,
                    Configurations = videoSource || videoEncoder || analytics || metadata
                        ? new ConfigurationSet
                        {
                            VideoSource = videoSource ? RadarMedia.VideoSourceConfiguration() : null,
                            VideoEncoder = videoEncoder ? RadarMedia.VideoEncoderConfiguration() : null,
                            Analytics = analytics ? RadarMedia.AnalyticsConfiguration() : null,
                            PTZ = null,
                            Metadata = metadata ? RadarMedia.MetadataConfiguration() : null,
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
        return new GetVideoSourceConfigurationsResponse { Configurations = [RadarMedia.VideoSourceConfiguration()] };
    }

    public GetVideoEncoderConfigurationsResponse GetVideoEncoderConfigurations(GetVideoEncoderConfigurationsRequest request)
    {
        RadarMedia.CheckEncoderConfiguration(request.ConfigurationToken);
        RadarMedia.CheckProfile(request.ProfileToken);
        return new GetVideoEncoderConfigurationsResponse { Configurations = [RadarMedia.VideoEncoderConfiguration()] };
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
        return new GetStreamUriResponse { Uri = context.StreamUriOf(DeviceEndpoints.RadarPath(context.Radar)) };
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
        return new GetMetadataConfigurationsResponse { Configurations = [RadarMedia.MetadataConfiguration()] };
    }

    public GetMetadataConfigurationOptionsResponse GetMetadataConfigurationOptions(GetMetadataConfigurationOptionsRequest request)
    {
        RadarMedia.CheckMetadataConfiguration(request.ConfigurationToken);
        RadarMedia.CheckProfile(request.ProfileToken);
        return new GetMetadataConfigurationOptionsResponse { Options = RadarMedia.MetadataConfigurationOptions() };
    }

    public SetMetadataConfigurationResponse SetMetadataConfiguration(SetMetadataConfigurationRequest request)
    {
        RadarMedia.ApplyMetadataSettings(request.Configuration);
        return new SetMetadataConfigurationResponse();
    }

    public GetAnalyticsConfigurationsResponse GetAnalyticsConfigurations(GetAnalyticsConfigurationsRequest request)
    {
        RadarMedia.CheckAnalyticsConfiguration(request.ConfigurationToken);
        RadarMedia.CheckProfile(request.ProfileToken);
        return new GetAnalyticsConfigurationsResponse { Configurations = [RadarMedia.AnalyticsConfiguration()] };
    }

    public SetSynchronizationPointResponse SetSynchronizationPoint(SetSynchronizationPointRequest request)
    {
        RadarMedia.CheckProfile(request.ProfileToken);
        SynchronizationPoint.Request(context);
        return new SetSynchronizationPointResponse();
    }
}

// A radar has no Media1 service and does not advertise one, but some clients ask the legacy
// trt:GetVideoSources without checking Media2 first; answer it from the same fixed source.
[OnvifService(typeof(MediaContract.Media), "media_service", 21, 12, Listed = false, Kinds = new[] { OnvifDeviceKind.Radar })]
public sealed class RadarVideoSourcesHandler(OnvifRequestContext context)
{
    public MediaContract.GetVideoSourcesResponse GetVideoSources(MediaContract.GetVideoSourcesRequest request) =>
        new() { VideoSources = [RadarMedia.VideoSource()] };
}
