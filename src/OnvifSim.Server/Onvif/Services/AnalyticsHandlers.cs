using System.Xml;
using OnvifSim.Onvif.Events;
using OnvifSim.Onvif.Wsdl;
using OnvifSim.Onvif.Soap;
using AnalyticsContract = OnvifSim.Onvif.Wsdl.Analytics;

namespace OnvifSim.Onvif.Services;

// Analytics (ver20) for a virtual radar: it declares its vendor ground-truth metadata type, returns
// a deterministic sample frame for it, and (Profile M) manages the single non-fixed analytics module
// of VideoAnalytics_1. The module has no parameters or options; only its name/existence is state.
[OnvifService(typeof(AnalyticsContract.AnalyticsEnginePort), "analytics_service", 21, 12, Kinds = new[] { OnvifDeviceKind.Radar })]
public sealed class AnalyticsHandlers(OnvifRequestContext context)
{
    // The vendor type of the radar's metadata, both the extension element (ons:GroundTruth) and the
    // MetadataInfo Type QName share the urn:onvifsim namespace.
    public static readonly XmlQualifiedName GroundTruthType = RadarMedia.GroundTruthType;

    public AnalyticsContract.GetServiceCapabilitiesResponse GetServiceCapabilities(AnalyticsContract.GetServiceCapabilitiesRequest request) => new()
    {
        Capabilities = new Capabilities5
        {
            RuleSupport = false, RuleSupportSpecified = true,
            AnalyticsModuleSupport = true, AnalyticsModuleSupportSpecified = true,
            CellBasedSceneDescriptionSupported = false, CellBasedSceneDescriptionSupportedSpecified = true,
            RuleOptionsSupported = false, RuleOptionsSupportedSpecified = true,
            AnalyticsModuleOptionsSupported = true, AnalyticsModuleOptionsSupportedSpecified = true,
            SupportedMetadata = true, SupportedMetadataSpecified = true,
        },
    };

    public AnalyticsContract.GetSupportedMetadataResponse GetSupportedMetadata(AnalyticsContract.GetSupportedMetadataRequest request)
    {
        if (request.Type != null && request.Type != GroundTruthType)
            return new AnalyticsContract.GetSupportedMetadataResponse { AnalyticsModule = [] };
        return new AnalyticsContract.GetSupportedMetadataResponse
        {
            AnalyticsModule =
            [
                new MetadataInfo
                {
                    Type = GroundTruthType,
                    SampleFrame = MetadataDocument.SampleFrame(),
                },
            ],
        };
    }

    public AnalyticsContract.GetSupportedAnalyticsModulesResponse GetSupportedAnalyticsModules(
        AnalyticsContract.GetSupportedAnalyticsModulesRequest request)
    {
        RadarMedia.CheckAnalyticsConfiguration(request.ConfigurationToken);
        return new AnalyticsContract.GetSupportedAnalyticsModulesResponse
        {
            SupportedAnalyticsModules = RadarMedia.SupportedAnalyticsModules(),
        };
    }

    public AnalyticsContract.GetAnalyticsModulesResponse GetAnalyticsModules(AnalyticsContract.GetAnalyticsModulesRequest request)
    {
        RadarMedia.CheckAnalyticsConfiguration(request.ConfigurationToken);
        var radar = context.CurrentRadar;
        return new AnalyticsContract.GetAnalyticsModulesResponse
        {
            AnalyticsModule = string.IsNullOrEmpty(radar.AnalyticsModuleName)
                ? []
                : [RadarMedia.ModuleConfig(radar.AnalyticsModuleName)],
        };
    }

    public AnalyticsContract.CreateAnalyticsModulesResponse CreateAnalyticsModules(AnalyticsContract.CreateAnalyticsModulesRequest request)
    {
        RadarMedia.CheckAnalyticsConfiguration(request.ConfigurationToken);
        var modules = request.AnalyticsModule ?? [];
        if (modules.Length > 1) throw OnvifFault.TooManyModules(1);
        bool changed = false;
        context.Store.Update(world =>
        {
            var radar = world.Radars.Single(r => string.Equals(r.Id, context.Device.Id, StringComparison.OrdinalIgnoreCase));
            var current = radar.AnalyticsModuleName;
            string? added = null;
            foreach (var module in modules)
            {
                if (module == null) continue;
                string name = CheckModuleName(module.Name);
                CheckModuleType(module.Type, isModify: false, name);
                RadarMedia.CheckNoParameters(module.Parameters, name);
                if (!string.IsNullOrEmpty(current) && string.Equals(current, name, StringComparison.Ordinal))
                    throw OnvifFault.NameAlreadyExistent(name);
                if (!string.IsNullOrEmpty(current) || added != null) throw OnvifFault.TooManyModules(1);
                added = name;
            }
            if (added == null) return;
            radar.AnalyticsModuleName = added;
            changed = true;
        });
        if (changed) MediaEvents.PublishConfigurationChanged(context, RadarMedia.AnalyticsConfigurationToken, "Analytics");
        return new AnalyticsContract.CreateAnalyticsModulesResponse();
    }

    public AnalyticsContract.ModifyAnalyticsModulesResponse ModifyAnalyticsModules(AnalyticsContract.ModifyAnalyticsModulesRequest request)
    {
        RadarMedia.CheckAnalyticsConfiguration(request.ConfigurationToken);
        var current = context.CurrentRadar.AnalyticsModuleName;
        foreach (var module in request.AnalyticsModule ?? [])
        {
            if (module == null) continue;
            string name = CheckModuleName(module.Name);
            if (string.IsNullOrEmpty(current) || !string.Equals(current, name, StringComparison.Ordinal))
                throw OnvifFault.NameNotExistent(name);
            CheckModuleType(module.Type, isModify: true, name);
            RadarMedia.CheckNoParameters(module.Parameters, name);
        }
        // The module has no modifiable parameters, so a successful Modify changes nothing and raises
        // no ConfigurationChanged.
        return new AnalyticsContract.ModifyAnalyticsModulesResponse();
    }

    public AnalyticsContract.DeleteAnalyticsModulesResponse DeleteAnalyticsModules(AnalyticsContract.DeleteAnalyticsModulesRequest request)
    {
        RadarMedia.CheckAnalyticsConfiguration(request.ConfigurationToken);
        var names = request.AnalyticsModuleName ?? [];
        if (names.Length == 0) return new AnalyticsContract.DeleteAnalyticsModulesResponse();
        bool changed = false;
        context.Store.Update(world =>
        {
            var radar = world.Radars.Single(r => string.Equals(r.Id, context.Device.Id, StringComparison.OrdinalIgnoreCase));
            var current = radar.AnalyticsModuleName;
            foreach (var name in names)
            {
                if (string.IsNullOrEmpty(current) || !string.Equals(current, name, StringComparison.Ordinal))
                    throw OnvifFault.NameNotExistent(name ?? "");
            }
            radar.AnalyticsModuleName = null;
            changed = true;
        });
        if (changed) MediaEvents.PublishConfigurationChanged(context, RadarMedia.AnalyticsConfigurationToken, "Analytics");
        return new AnalyticsContract.DeleteAnalyticsModulesResponse();
    }

    public AnalyticsContract.GetAnalyticsModuleOptionsResponse GetAnalyticsModuleOptions(
        AnalyticsContract.GetAnalyticsModuleOptionsRequest request)
    {
        RadarMedia.CheckAnalyticsConfiguration(request.ConfigurationToken);
        if (request.Type != null && request.Type != GroundTruthType)
            throw OnvifFault.TypeNotExistent(request.Type.ToString());
        return new AnalyticsContract.GetAnalyticsModuleOptionsResponse { Options = [] };
    }

    private void Update(string? moduleName)
    {
        var radarId = context.Radar.Id;
        context.Store.Update(world => world.Radars.Single(r => r.Id == radarId).AnalyticsModuleName = moduleName);
    }

    private static string CheckModuleName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 64)
            throw OnvifFault.InvalidModule("An analytics module name must be 1..64 characters.");
        return name;
    }

    private static void CheckModuleType(XmlQualifiedName? type, bool isModify, string name)
    {
        if (type == null) throw OnvifFault.InvalidModule($"Analytics module '{name}' must declare a Type.");
        if (type == GroundTruthType) return;
        if (isModify) throw OnvifFault.TypeChangeProhibited(name);
        throw OnvifFault.InvalidModule($"The radar supports only analytics module type '{GroundTruthType}'.");
    }
}
