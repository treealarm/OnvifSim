using System.Xml;
using OnvifSim.Onvif.Wsdl;
using OnvifSim.Onvif.Soap;
using AnalyticsContract = OnvifSim.Onvif.Wsdl.Analytics;

namespace OnvifSim.Onvif.Services;

// Analytics (ver20) for a virtual radar: it does not manage analytics modules or rules, but declares
// its vendor ground-truth metadata type and returns a deterministic sample frame for it.
[OnvifService(typeof(AnalyticsContract.AnalyticsEnginePort), "analytics_service", 21, 12, Kinds = new[] { OnvifDeviceKind.Radar })]
public sealed class AnalyticsHandlers(OnvifRequestContext context)
{
    // The vendor type of the radar's metadata, both the extension element (ons:GroundTruth) and the
    // MetadataInfo Type QName share the urn:onvifsim namespace.
    public static readonly XmlQualifiedName GroundTruthType = new("GroundTruth", OnvifNamespaces.Extension);

    public AnalyticsContract.GetServiceCapabilitiesResponse GetServiceCapabilities(AnalyticsContract.GetServiceCapabilitiesRequest request) => new()
    {
        Capabilities = new Capabilities5
        {
            RuleSupport = false, RuleSupportSpecified = true,
            AnalyticsModuleSupport = false, AnalyticsModuleSupportSpecified = true,
            CellBasedSceneDescriptionSupported = false, CellBasedSceneDescriptionSupportedSpecified = true,
            RuleOptionsSupported = false, RuleOptionsSupportedSpecified = true,
            AnalyticsModuleOptionsSupported = false, AnalyticsModuleOptionsSupportedSpecified = true,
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
}
