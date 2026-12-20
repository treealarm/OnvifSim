using OnvifSim.Onvif.Events;
using OnvifSim.Onvif.Soap;
using OnvifSim.Onvif.Wsdl.Media2;
using OnvifSim.World;
using MediaContract = OnvifSim.Onvif.Wsdl.Media;

namespace OnvifSim.Onvif.Services;

// Profile M operations specific to a radar on Media2: adding and removing configurations of a
// profile. Every other Media2 operation is shared with cameras in Media2Handlers; this handler
// extends the radar's Media2 service without being listed as another service.
[OnvifService(typeof(Media2), "media2_service", 21, 12, Listed = false, Kinds = new[] { OnvifDeviceKind.Radar })]
public sealed class RadarMedia2Handlers(OnvifRequestContext context)
{
    private RadarModel Radar => context.CurrentRadar;

    public AddConfigurationResponse AddConfiguration(AddConfigurationRequest request)
    {
        var stream = RequireProfile(request.ProfileToken);
        string? name = request.Name is { Length: > 0 } requested ? requested : null;
        if (name is { Length: > 64 }) throw OnvifFault.ConfigModify("The profile name must be at most 64 characters.");
        var references = request.Configuration ?? [];
        bool changed = false;
        context.Store.Update(world =>
        {
            var radar = world.Radars.Single(r => string.Equals(r.Id, context.Device.Id, StringComparison.OrdinalIgnoreCase));
            var currentTypes = RadarMedia.EffectiveConfigurations(radar, stream.Token).ToList();
            var configurations = currentTypes.ToList();
            foreach (var reference in references)
            {
                if (reference == null) continue;
                if (string.Equals(reference.Type, "All", StringComparison.OrdinalIgnoreCase)) continue;
                string type = RequireType(stream, reference.Type);
                string expectedToken = RadarMedia.ConfigurationTokenOf(stream, type)!;
                if (!string.Equals(reference.Token, expectedToken, StringComparison.Ordinal))
                    throw OnvifFault.NoConfig(reference.Token ?? "");
                if (!configurations.Contains(type, StringComparer.Ordinal)) configurations.Add(type);
            }
            var stored = RadarMedia.ProfileConfigurationTypes.Where(configurations.Contains).ToList();
            bool configsChanged = !stored.SequenceEqual(currentTypes, StringComparer.Ordinal);
            bool nameChanged = name != null && !string.Equals(RadarMedia.EffectiveProfileName(radar, stream.Token), name, StringComparison.Ordinal);
            changed = configsChanged || nameChanged;
            var targetStream = RadarStreamsModel.Find(radar, stream.Token) ?? stream;
            if (configsChanged) RadarMedia.SetProfileConfigurations(radar, targetStream, stored);
            if (nameChanged) RadarMedia.SetProfileName(radar, targetStream, name!);
        });
        if (changed) MediaEvents.PublishProfileChanged(context, stream.Token);
        return new AddConfigurationResponse();
    }

    public RemoveConfigurationResponse RemoveConfiguration(RemoveConfigurationRequest request)
    {
        var stream = RequireProfile(request.ProfileToken);
        var references = request.Configuration ?? [];
        bool changed = false;
        context.Store.Update(world =>
        {
            var radar = world.Radars.Single(r => string.Equals(r.Id, context.Device.Id, StringComparison.OrdinalIgnoreCase));
            var currentTypes = RadarMedia.EffectiveConfigurations(radar, stream.Token).ToList();
            var configurations = currentTypes.ToList();
            if (references.Any(reference => reference != null && string.Equals(reference.Type, "All", StringComparison.OrdinalIgnoreCase)))
            {
                configurations.Clear();
            }
            else
            {
                foreach (var reference in references)
                {
                    if (reference == null) continue;
                    string type = RequireType(stream, reference.Type);
                    string expectedToken = RadarMedia.ConfigurationTokenOf(stream, type)!;
                    if (!string.Equals(reference.Token, expectedToken, StringComparison.Ordinal))
                        throw OnvifFault.NoConfig(reference.Token ?? "");
                    configurations.Remove(type);
                }
            }
            var stored = RadarMedia.ProfileConfigurationTypes.Where(configurations.Contains).ToList();
            changed = !stored.SequenceEqual(currentTypes, StringComparer.Ordinal);
            if (changed) RadarMedia.SetProfileConfigurations(radar, RadarStreamsModel.Find(radar, stream.Token) ?? stream, stored);
        });
        if (changed) MediaEvents.PublishProfileChanged(context, stream.Token);
        return new RemoveConfigurationResponse();
    }

    private StreamModel RequireProfile(string? token)
    {
        if (string.IsNullOrEmpty(token)) throw OnvifFault.NoProfile(token ?? "");
        var stream = RadarStreamsModel.Find(Radar, token);
        return stream != null && RadarStreamsModel.IsVisible(stream, context.HasH264)
            ? stream
            : throw OnvifFault.NoProfile(token);
    }

    private static string RequireType(StreamModel stream, string? type)
    {
        if (RadarMedia.ConfigurationTokenOf(stream, type) is null)
            throw OnvifFault.InvalidArgValue($"Configuration type '{type}' is not supported by the radar.");
        return type!;
    }
}

// A radar has no Media1 service and does not advertise one, but some clients ask the legacy
// trt:GetVideoSources without checking Media2 first; answer it from the profile streams.
[OnvifService(typeof(MediaContract.Media), "media_service", 21, 12, Listed = false, Kinds = new[] { OnvifDeviceKind.Radar })]
public sealed class RadarVideoSourcesHandler(OnvifRequestContext context)
{
    public MediaContract.GetVideoSourcesResponse GetVideoSources(MediaContract.GetVideoSourcesRequest request) =>
        new() { VideoSources = [RadarMedia.VideoSource(context.CurrentRadar, context.HasH264)] };
}
