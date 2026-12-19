using OnvifSim.Onvif.Soap;
using OnvifSim.Onvif.Wsdl;
using OnvifSim.World;
using DeviceContract = OnvifSim.Onvif.Wsdl.Device;

namespace OnvifSim.Onvif.Services;

// Device operations that only the radar has since M8: the Profile M discovery controls (discovery
// mode and configurable scopes) and SystemReboot, which restarts the virtual radar rather than
// accepting a no-op. Registered unlisted: the Device service itself is DeviceHandlers.
[OnvifService(typeof(DeviceContract.Device), "device_service", 21, 12, Listed = false, Kinds = [OnvifDeviceKind.Radar])]
public sealed class RadarDeviceHandlers(OnvifRequestContext context)
{
    private const int MaxScopeLength = 255;

    public DeviceContract.GetDiscoveryModeResponse GetDiscoveryMode(DeviceContract.GetDiscoveryModeRequest request) => new()
    {
        DiscoveryMode = context.CurrentRadar.DiscoveryMode == RadarDiscoveryMode.NonDiscoverable
            ? DiscoveryMode.NonDiscoverable
            : DiscoveryMode.Discoverable,
    };

    public DeviceContract.SetDiscoveryModeResponse SetDiscoveryMode(DeviceContract.SetDiscoveryModeRequest request)
    {
        var mode = request.DiscoveryMode == DiscoveryMode.NonDiscoverable
            ? RadarDiscoveryMode.NonDiscoverable
            : RadarDiscoveryMode.Discoverable;
        var radarId = context.Radar.Id;
        context.Store.Update(world => world.Radars.Single(r => r.Id == radarId).DiscoveryMode = mode);
        return new DeviceContract.SetDiscoveryModeResponse();
    }

    public DeviceContract.SetScopesResponse SetScopes(DeviceContract.SetScopesRequest request)
    {
        var fixedScopes = DeviceIdentity.FixedScopes(context.Radar);
        var scopes = Normalize(request.Scopes ?? [], fixedScopes);
        UpdateScopes(scopes);
        return new DeviceContract.SetScopesResponse();
    }

    public DeviceContract.AddScopesResponse AddScopes(DeviceContract.AddScopesRequest request)
    {
        var fixedScopes = DeviceIdentity.FixedScopes(context.Radar);
        var scopes = DeviceIdentity.ConfigurableScopes(context.Radar).ToList();
        foreach (var scope in request.ScopeItem ?? [])
        {
            CheckScope(scope);
            if (fixedScopes.Contains(scope, StringComparer.OrdinalIgnoreCase)) continue;
            if (scopes.Contains(scope, StringComparer.OrdinalIgnoreCase)) continue;
            scopes.Add(scope);
        }
        if (scopes.Count > DeviceIdentity.MaxConfigurableScopes)
            throw OnvifFault.TooManyScopes(DeviceIdentity.MaxConfigurableScopes);
        UpdateScopes(scopes);
        return new DeviceContract.AddScopesResponse();
    }

    public DeviceContract.RemoveScopesResponse RemoveScopes(DeviceContract.RemoveScopesRequest request)
    {
        var scopes = DeviceIdentity.ConfigurableScopes(context.Radar).ToList();
        var fixedScopes = DeviceIdentity.FixedScopes(context.Radar);
        var removed = new List<string>();
        foreach (var scope in request.ScopeItem ?? [])
        {
            if (fixedScopes.Contains(scope, StringComparer.OrdinalIgnoreCase)) throw OnvifFault.FixedScope(scope);
            if (!scopes.Contains(scope, StringComparer.OrdinalIgnoreCase)) throw OnvifFault.NoScope(scope);
            removed.Add(scope);
        }
        foreach (var scope in removed)
            scopes.RemoveAll(existing => string.Equals(existing, scope, StringComparison.OrdinalIgnoreCase));
        UpdateScopes(scopes);
        return new DeviceContract.RemoveScopesResponse { ScopeItem = [.. removed] };
    }

    public DeviceContract.SystemRebootResponse SystemReboot(DeviceContract.SystemRebootRequest request)
    {
        var deviceId = context.Device.Id;
        context.AfterResponse = () => { _ = context.RebootDevice(deviceId); };
        return new DeviceContract.SystemRebootResponse { Message = "Rebooting." };
    }

    private List<string> Normalize(IEnumerable<string> requested, IReadOnlyList<string> fixedScopes)
    {
        var scopes = new List<string>();
        foreach (var scope in requested)
        {
            CheckScope(scope);
            if (fixedScopes.Contains(scope, StringComparer.OrdinalIgnoreCase)) continue;
            if (!scopes.Contains(scope, StringComparer.OrdinalIgnoreCase)) scopes.Add(scope);
        }
        if (scopes.Count > DeviceIdentity.MaxConfigurableScopes)
            throw OnvifFault.TooManyScopes(DeviceIdentity.MaxConfigurableScopes);
        return scopes;
    }

    private static void CheckScope(string scope)
    {
        if (scope.Length is < 1 or > MaxScopeLength || !Uri.TryCreate(scope, UriKind.Absolute, out _))
            throw OnvifFault.InvalidArgValue($"Scope '{scope}' must be an absolute URI of at most {MaxScopeLength} characters.");
    }

    private void UpdateScopes(List<string> scopes)
    {
        var radarId = context.Radar.Id;
        context.Store.Update(world => world.Radars.Single(r => r.Id == radarId).Scopes = scopes);
    }
}
