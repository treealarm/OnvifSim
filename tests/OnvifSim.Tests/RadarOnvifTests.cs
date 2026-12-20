using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using OnvifLib;
using OnvifSim.Onvif;
using OnvifSim.Onvif.Services;
using OnvifSim.Rtsp;
using OnvifSim.World;
using StbImageSharp;

namespace OnvifSim.Tests;

internal static class RadarOnvifTest
{
    public const string RadarId = "radar1";
    public const string RadarName = "virtual radar";
    public const string ProfileToken = "Profile_1";
    public const string ProfileName = "Radar View";
    public const string VideoSourceToken = "VideoSource_1";
    public const string VideoSourceConfigurationToken = "VideoSourceConfig_1";
    public const string VideoEncoderToken = "VideoEncoder_1";
    public const string MetadataConfigurationToken = "Metadata_1";
    public const string AnalyticsConfigurationToken = "VideoAnalytics_1";
    public const string DeviceNamespace = "http://www.onvif.org/ver10/device/wsdl";
    public const string Media1Namespace = "http://www.onvif.org/ver10/media/wsdl";
    public const string Media2Namespace = "http://www.onvif.org/ver20/media/wsdl";
    public const string AnalyticsNamespace = "http://www.onvif.org/ver20/analytics/wsdl";
    public const string EventsNamespace = "http://www.onvif.org/ver10/events/wsdl";
    public const string SchemaNamespace = "http://www.onvif.org/ver10/schema";
    public const string SoapNamespace = "http://www.w3.org/2003/05/soap-envelope";
    public const string ExtensionNamespace = "urn:onvifsim";
    public const string RadarUser = "radar";
    public const string RadarPassword = "secret";
    public const string ExpectedModel = "Simulated virtual radar";
    public const string ExpectedHardware = "OnvifSim-Radar";
    public const string True = "true";
    public const string False = "false";
    public const string Zero = "0";
    public const string Jpeg = "JPEG";
    public const string MetadataName = "Metadata";

    public static readonly XNamespace Soap = SoapNamespace;
    public static readonly XNamespace Device = DeviceNamespace;
    public static readonly XNamespace Media2 = Media2Namespace;
    public static readonly XNamespace Analytics = AnalyticsNamespace;
    public static readonly XNamespace Events = EventsNamespace;
    public static readonly XNamespace Schema = SchemaNamespace;

    public static async Task WaitForPortAsync(SimFactory factory, string deviceId = RadarId)
    {
        var host = factory.Services.GetRequiredService<OnvifHost>();
        for (int i = 0; i < 100 && host.PortOf(deviceId) == null; i++) await Task.Delay(50);
        Assert.NotNull(host.PortOf(deviceId));
    }

    public static int PortOf(SimFactory factory, string deviceId = RadarId) =>
        factory.Services.GetRequiredService<OnvifHost>().PortOf(deviceId)
        ?? throw new InvalidOperationException($"{deviceId} is not served");

    public static string Envelope(string body, string? security = null) =>
        $"<s:Envelope xmlns:s=\"{SoapNamespace}\"><s:Header>{security}</s:Header><s:Body>{body}</s:Body></s:Envelope>";

    public static string UsernameToken(string user, string password, DateTime created)
    {
        var nonce = RandomNumberGenerator.GetBytes(16);
        var createdText = created.ToString("yyyy-MM-ddTHH:mm:ssZ");
        var digest = Convert.ToBase64String(SHA1.HashData([.. nonce, .. Encoding.UTF8.GetBytes(createdText + password)]));
        return "<wsse:Security xmlns:wsse=\"http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd\" " +
               "xmlns:wsu=\"http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd\"><wsse:UsernameToken>" +
               $"<wsse:Username>{user}</wsse:Username>" +
               $"<wsse:Password Type=\"http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-username-token-profile-1.0#PasswordDigest\">{digest}</wsse:Password>" +
               $"<wsse:Nonce>{Convert.ToBase64String(nonce)}</wsse:Nonce><wsu:Created>{createdText}</wsu:Created>" +
               "</wsse:UsernameToken></wsse:Security>";
    }

    public static XElement ResponseBody(XDocument document) =>
        document.Root!.Element(Soap + "Body")!.Elements().Single();

    public static XElement ByLocalName(XElement root, string localName) =>
        root.Descendants().First(e => e.Name.LocalName == localName);

    public static IEnumerable<XElement> AllByLocalName(XElement root, string localName) =>
        root.Descendants().Where(e => e.Name.LocalName == localName);

    public static async Task<HttpResponseMessage> PostAsync(
        SimFactory factory, string deviceId, string body, string? security = null, string path = "device_service")
    {
        using var client = new HttpClient();
        var content = new StringContent(Envelope(body, security), Encoding.UTF8);
        content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("application/soap+xml; charset=utf-8");
        return await client.PostAsync($"http://127.0.0.1:{PortOf(factory, deviceId)}/onvif/{path}", content);
    }

    public static async Task<XDocument> PostXmlAsync(
        SimFactory factory, string deviceId, string body, string? security = null, string path = "device_service")
    {
        var response = await PostAsync(factory, deviceId, body, security, path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return XDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    public static async Task<string[]> SubcodesAsync(HttpResponseMessage response) =>
        XDocument.Parse(await response.Content.ReadAsStringAsync())
            .Descendants(Soap + "Subcode").Select(s => s.Element(Soap + "Value")!.Value).ToArray();
}

public class RadarOnvifTests(SimFactory factory) : IClassFixture<SimFactory>, IAsyncLifetime
{
    private static readonly string AdminToken = RadarOnvifTest.UsernameToken("admin", "admin", DateTime.UtcNow);
    private static readonly string GetDeviceInformation = $"<GetDeviceInformation xmlns=\"{RadarOnvifTest.DeviceNamespace}\"/>";

    private WorldStore Store => factory.Services.GetRequiredService<WorldStore>();

    public async Task InitializeAsync()
    {
        _ = factory.Services;
        Store.Update(w =>
        {
            if (!w.Radars.Any(r => r.Id == RadarOnvifTest.RadarId))
                w.Radars.Add(new RadarModel { Id = RadarOnvifTest.RadarId, Name = RadarOnvifTest.RadarName });
        });
        await RadarOnvifTest.WaitForPortAsync(factory);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task GetServices_ListsDeviceMedia2AndAnalytics_WithoutCameraServices()
    {
        var document = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<GetServices xmlns=\"{RadarOnvifTest.DeviceNamespace}\"><IncludeCapability>false</IncludeCapability></GetServices>");
        var services = RadarOnvifTest.AllByLocalName(document.Root!, "Service").ToList();
        var namespaces = services.Select(s => s.Elements().Single(e => e.Name.LocalName == "Namespace").Value).ToList();
        Assert.Equal(
            new[]
            {
                RadarOnvifTest.DeviceNamespace, RadarOnvifTest.Media2Namespace, RadarOnvifTest.AnalyticsNamespace,
                RadarOnvifTest.EventsNamespace,
            }.Order(),
            namespaces.Order());
        Assert.All(services, s => Assert.StartsWith($"http://127.0.0.1:{RadarOnvifTest.PortOf(factory)}/onvif/",
            s.Elements().Single(e => e.Name.LocalName == "XAddr").Value));
    }

    [Fact]
    public async Task CameraServicesAndCapabilities_AreUnchangedAfterTheDeviceSplit()
    {
        var document = await RadarOnvifTest.PostXmlAsync(factory, "cam1",
            $"<GetServices xmlns=\"{RadarOnvifTest.DeviceNamespace}\"><IncludeCapability>false</IncludeCapability></GetServices>",
            AdminToken);
        var namespaces = RadarOnvifTest.AllByLocalName(document.Root!, "Service")
            .Select(s => s.Elements().Single(e => e.Name.LocalName == "Namespace").Value).ToHashSet();
        var expected = new HashSet<string>
        {
            RadarOnvifTest.DeviceNamespace,
            "http://www.onvif.org/ver10/deviceIO/wsdl",
            RadarOnvifTest.Media1Namespace,
            RadarOnvifTest.Media2Namespace,
            "http://www.onvif.org/ver20/imaging/wsdl",
            "http://www.onvif.org/ver10/events/wsdl",
            "http://www.onvif.org/ver10/recording/wsdl",
            "http://www.onvif.org/ver10/search/wsdl",
            "http://www.onvif.org/ver10/replay/wsdl",
        };
        Assert.True(expected.SetEquals(namespaces));

        var capabilities = await RadarOnvifTest.PostXmlAsync(factory, "cam1",
            $"<GetCapabilities xmlns=\"{RadarOnvifTest.DeviceNamespace}\"><Category>All</Category></GetCapabilities>", AdminToken);
        var body = RadarOnvifTest.ResponseBody(capabilities);
        Assert.NotNull(RadarOnvifTest.ByLocalName(body, "Device"));
        Assert.NotNull(RadarOnvifTest.ByLocalName(body, "Media"));
        Assert.NotNull(RadarOnvifTest.ByLocalName(body, "Events"));
        Assert.NotNull(RadarOnvifTest.ByLocalName(body, "Imaging"));
        Assert.NotNull(RadarOnvifTest.ByLocalName(body, "Extension"));
        Assert.Null(RadarOnvifTest.AllByLocalName(body, "PTZ").FirstOrDefault());
    }

    [Fact]
    public async Task DeviceInformation_DescribesTheVirtualRadar()
    {
        var document = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId, GetDeviceInformation);
        var info = RadarOnvifTest.ResponseBody(document);
        string Value(string name) => info.Elements().Single(e => e.Name.LocalName == name).Value;
        Assert.Equal(DeviceIdentity.Manufacturer, Value("Manufacturer"));
        Assert.Equal(RadarOnvifTest.ExpectedModel, Value("Model"));
        Assert.Equal(DeviceIdentity.FirmwareVersion, Value("FirmwareVersion"));
        Assert.Equal(RadarOnvifTest.RadarId, Value("SerialNumber"));
        Assert.Equal(RadarOnvifTest.ExpectedHardware, Value("HardwareId"));
    }

    [Fact]
    public async Task Capabilities_RadarOffersOnlyDevice_WithoutNetworkOrIoCounts()
    {
        var capabilities = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<GetCapabilities xmlns=\"{RadarOnvifTest.DeviceNamespace}\"><Category>All</Category></GetCapabilities>");
        var body = RadarOnvifTest.ResponseBody(capabilities);
        Assert.NotNull(RadarOnvifTest.ByLocalName(body, "Device"));
        Assert.NotNull(RadarOnvifTest.ByLocalName(body, "Events"));
        foreach (var absent in new[] { "Media", "Imaging", "PTZ", "Extension" })
            Assert.Null(RadarOnvifTest.AllByLocalName(body, absent).FirstOrDefault());
        var io = RadarOnvifTest.ByLocalName(body, "IO");
        Assert.Equal(RadarOnvifTest.Zero, io.Elements().Single(e => e.Name.LocalName == "InputConnectors").Value);
        Assert.Equal(RadarOnvifTest.Zero, io.Elements().Single(e => e.Name.LocalName == "RelayOutputs").Value);
        Assert.Null(RadarOnvifTest.AllByLocalName(RadarOnvifTest.ByLocalName(body, "Device"), "Network").FirstOrDefault());

        var deviceCapabilities = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<GetServiceCapabilities xmlns=\"{RadarOnvifTest.DeviceNamespace}\"/>");
        var device = RadarOnvifTest.ResponseBody(deviceCapabilities);
        var system = RadarOnvifTest.ByLocalName(device, "System");
        Assert.Equal(RadarOnvifTest.Zero, system.Attribute("GeoLocationEntries")?.Value);
        Assert.Null(RadarOnvifTest.AllByLocalName(device, "Network").FirstOrDefault());
        var security = RadarOnvifTest.ByLocalName(device, "Security");
        Assert.Equal(RadarOnvifTest.True, security.Attribute("UsernameToken")?.Value);
        Assert.Equal(RadarOnvifTest.True, security.Attribute("HttpDigest")?.Value);

        var refused = await RadarOnvifTest.PostAsync(factory, RadarOnvifTest.RadarId,
            $"<GetCapabilities xmlns=\"{RadarOnvifTest.DeviceNamespace}\"><Category>Media</Category></GetCapabilities>");
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("ter:NoSuchService", await RadarOnvifTest.SubcodesAsync(refused));
    }

    [Fact]
    public async Task Scopes_CarryProfileMAndAnalytics_WithoutNvt()
    {
        const string request = $"<GetScopes xmlns=\"{RadarOnvifTest.DeviceNamespace}\"/>";
        var open = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId, request);
        var openScopes = RadarOnvifTest.AllByLocalName(open.Root!, "ScopeItem").Select(s => s.Value).ToList();
        Assert.DoesNotContain(DeviceIdentity.ProfileMScope, openScopes);
        Assert.Contains("onvif://www.onvif.org/type/analytics", openScopes);
        Assert.Contains($"onvif://www.onvif.org/hardware/{RadarOnvifTest.ExpectedHardware}", openScopes);
        Assert.Contains($"onvif://www.onvif.org/name/{Uri.EscapeDataString(RadarOnvifTest.RadarName)}", openScopes);
        Assert.Contains("onvif://www.onvif.org/location/OnvifSim", openScopes);
        Assert.DoesNotContain(openScopes, s => s.Contains("Network_Video_Transmitter", StringComparison.Ordinal));

        Store.Update(w => w.Radars.Single(r => r.Id == RadarOnvifTest.RadarId).Users =
            [new UserModel { Username = RadarOnvifTest.RadarUser, Password = RadarOnvifTest.RadarPassword }]);
        try
        {
            string token = RadarOnvifTest.UsernameToken(RadarOnvifTest.RadarUser, RadarOnvifTest.RadarPassword, DateTime.UtcNow);
            var secured = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId, request, token);
            var securedScopes = RadarOnvifTest.AllByLocalName(secured.Root!, "ScopeItem").Select(s => s.Value).ToList();
            Assert.Contains(DeviceIdentity.ProfileMScope, securedScopes);
        }
        finally
        {
            Store.Update(w => w.Radars.Single(r => r.Id == RadarOnvifTest.RadarId).Users = []);
        }
    }

    [Fact]
    public async Task SameMedia2Request_GivesTheCameraAndTheRadarTheirOwnProfiles()
    {
        const string request = $"<GetProfiles xmlns=\"{RadarOnvifTest.Media2Namespace}\"><Type>All</Type></GetProfiles>";
        var camera = await RadarOnvifTest.PostXmlAsync(factory, "cam1", request, AdminToken);
        var radar = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId, request);

        var cameraProfile = RadarOnvifTest.AllByLocalName(RadarOnvifTest.ResponseBody(camera), "Profiles").Single();
        var radarProfile = RadarOnvifTest.AllByLocalName(RadarOnvifTest.ResponseBody(radar), "Profiles").Single();
        Assert.Equal(RadarOnvifTest.ProfileToken, cameraProfile.Attribute("token")?.Value);
        Assert.Equal(RadarOnvifTest.ProfileToken, radarProfile.Attribute("token")?.Value);
        Assert.Equal(RadarOnvifTest.ProfileName, radarProfile.Elements().First(e => e.Name.LocalName == "Name").Value);
        Assert.NotEqual("MainStream", radarProfile.Elements().First(e => e.Name.LocalName == "Name").Value);
        var radarEncoder = RadarOnvifTest.ByLocalName(radarProfile, "VideoEncoder");
        Assert.Equal(RadarOnvifTest.VideoEncoderToken, radarEncoder.Attribute("token")?.Value);
        Assert.Equal(RadarOnvifTest.Jpeg, radarEncoder.Elements().First(e => e.Name.LocalName == "Encoding").Value);
        Assert.Equal($"{RadarStreamsModel.DefaultWidth}", RadarOnvifTest.ByLocalName(radarEncoder, "Resolution").Elements().First(e => e.Name.LocalName == "Width").Value);
        Assert.Equal($"{RadarStreamsModel.DefaultHeight}", RadarOnvifTest.ByLocalName(radarEncoder, "Resolution").Elements().First(e => e.Name.LocalName == "Height").Value);
        Assert.Equal("10", RadarOnvifTest.ByLocalName(radarEncoder, "RateControl").Elements().First(e => e.Name.LocalName == "FrameRateLimit").Value);
        var metadata = RadarOnvifTest.ByLocalName(radarProfile, "Metadata");
        Assert.Equal(RadarOnvifTest.MetadataConfigurationToken, metadata.Attribute("token")?.Value);
        Assert.Equal(RadarOnvifTest.True, metadata.Elements().First(e => e.Name.LocalName == "Analytics").Value);
        Assert.Null(RadarOnvifTest.AllByLocalName(metadata, "PTZStatus").FirstOrDefault());
        Assert.Null(RadarOnvifTest.AllByLocalName(radarProfile, "PTZ").FirstOrDefault());
    }

    [Fact]
    public async Task RadarView_HasFixedSourcesEncodersMetadataAndAnalytics()
    {
        const string ns = RadarOnvifTest.Media2Namespace;
        const string tt = RadarOnvifTest.SchemaNamespace;

        var profiles = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<GetProfiles xmlns=\"{ns}\"><Type>All</Type></GetProfiles>");
        var profile = RadarOnvifTest.AllByLocalName(RadarOnvifTest.ResponseBody(profiles), "Profiles").Single();
        var source = RadarOnvifTest.ByLocalName(profile, "VideoSource");
        Assert.Equal(RadarOnvifTest.VideoSourceConfigurationToken, source.Attribute("token")?.Value);
        Assert.Equal(RadarOnvifTest.VideoSourceToken, source.Elements().First(e => e.Name.LocalName == "SourceToken").Value);
        var bounds = RadarOnvifTest.ByLocalName(source, "Bounds");
        Assert.Equal((RadarOnvifTest.Zero, RadarOnvifTest.Zero, $"{RadarStreamsModel.DefaultWidth}", $"{RadarStreamsModel.DefaultHeight}"),
            (bounds.Attribute("x")?.Value, bounds.Attribute("y")?.Value, bounds.Attribute("width")?.Value, bounds.Attribute("height")?.Value));
        var analytics = RadarOnvifTest.ByLocalName(profile, "Analytics");
        Assert.Equal(RadarOnvifTest.AnalyticsConfigurationToken, analytics.Attribute("token")?.Value);

        var sources = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<GetVideoSourceConfigurations xmlns=\"{ns}\"/>");
        var configuredSource = RadarOnvifTest.ByLocalName(RadarOnvifTest.ResponseBody(sources), "Configurations");
        Assert.Equal(RadarOnvifTest.VideoSourceConfigurationToken, configuredSource.Attribute("token")?.Value);

        var encoders = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<GetVideoEncoderConfigurations xmlns=\"{ns}\"/>");
        var encoder = RadarOnvifTest.ByLocalName(RadarOnvifTest.ResponseBody(encoders), "Configurations");
        Assert.Equal(RadarOnvifTest.VideoEncoderToken, encoder.Attribute("token")?.Value);
        Assert.Equal(RadarOnvifTest.Jpeg, encoder.Elements().First(e => e.Name.LocalName == "Encoding").Value);

        var options = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<GetVideoEncoderConfigurationOptions xmlns=\"{ns}\"/>");
        var encoderOptions = RadarOnvifTest.ByLocalName(RadarOnvifTest.ResponseBody(options), "Options");
        Assert.Equal(RadarOnvifTest.Jpeg, encoderOptions.Elements().First(e => e.Name.LocalName == "Encoding").Value);
        Assert.Equal($"{RadarStreamsModel.DefaultWidth}", RadarOnvifTest.ByLocalName(encoderOptions, "ResolutionsAvailable").Elements().First(e => e.Name.LocalName == "Width").Value);

        var metadata = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<GetMetadataConfigurations xmlns=\"{ns}\"/>");
        var metadataConfig = RadarOnvifTest.ByLocalName(RadarOnvifTest.ResponseBody(metadata), "Configurations");
        Assert.Equal(RadarOnvifTest.MetadataConfigurationToken, metadataConfig.Attribute("token")?.Value);
        Assert.Equal(RadarOnvifTest.True, metadataConfig.Elements().First(e => e.Name.LocalName == "Analytics").Value);

        var metadataOptions = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<GetMetadataConfigurationOptions xmlns=\"{ns}\"/>");
        var filter = RadarOnvifTest.ByLocalName(RadarOnvifTest.ResponseBody(metadataOptions), "PTZStatusFilterOptions");
        Assert.Equal(RadarOnvifTest.False, filter.Elements().Single(e => e.Name.LocalName == "PanTiltStatusSupported").Value);
        Assert.Equal(RadarOnvifTest.False, filter.Elements().Single(e => e.Name.LocalName == "ZoomStatusSupported").Value);

        var analyticsConfigs = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<GetAnalyticsConfigurations xmlns=\"{ns}\"/>");
        var analyticsConfig = RadarOnvifTest.ByLocalName(RadarOnvifTest.ResponseBody(analyticsConfigs), "Configurations");
        Assert.Equal(RadarOnvifTest.AnalyticsConfigurationToken, analyticsConfig.Attribute("token")?.Value);

        var audio = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<GetAudioEncoderConfigurations xmlns=\"{ns}\"/>");
        Assert.Empty(RadarOnvifTest.AllByLocalName(RadarOnvifTest.ResponseBody(audio), "Configurations"));

        var sourcesResponse = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<GetVideoSources xmlns=\"{RadarOnvifTest.Media1Namespace}\"/>", path: "media_service");
        var videoSource = RadarOnvifTest.ByLocalName(RadarOnvifTest.ResponseBody(sourcesResponse), "VideoSources");
        Assert.Equal(RadarOnvifTest.VideoSourceToken, videoSource.Attribute("token")?.Value);
        var resolution = RadarOnvifTest.ByLocalName(videoSource, "Resolution");
        Assert.Equal(($"{RadarStreamsModel.DefaultWidth}", $"{RadarStreamsModel.DefaultHeight}"), (resolution.Elements().First(e => e.Name.LocalName == "Width").Value,
            resolution.Elements().First(e => e.Name.LocalName == "Height").Value));

        var accepted = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<SetMetadataConfiguration xmlns=\"{ns}\" xmlns:tt=\"{tt}\"><Configuration token=\"{RadarOnvifTest.MetadataConfigurationToken}\">" +
            $"<tt:Name>{RadarOnvifTest.MetadataName}</tt:Name><tt:UseCount>1</tt:UseCount><tt:Analytics>{RadarOnvifTest.True}</tt:Analytics></Configuration></SetMetadataConfiguration>");
        Assert.NotNull(accepted);
        var disabled = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<SetMetadataConfiguration xmlns=\"{ns}\" xmlns:tt=\"{tt}\"><Configuration token=\"{RadarOnvifTest.MetadataConfigurationToken}\">" +
            $"<tt:Name>{RadarOnvifTest.MetadataName}</tt:Name><tt:UseCount>1</tt:UseCount><tt:Analytics>{RadarOnvifTest.False}</tt:Analytics></Configuration></SetMetadataConfiguration>");
        Assert.NotNull(disabled);
        var readBack = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<GetMetadataConfigurations xmlns=\"{ns}\"/>");
        Assert.Equal(RadarOnvifTest.False, RadarOnvifTest.ByLocalName(RadarOnvifTest.ResponseBody(readBack), "Analytics").Value);
        await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<SetMetadataConfiguration xmlns=\"{ns}\" xmlns:tt=\"{tt}\"><Configuration token=\"{RadarOnvifTest.MetadataConfigurationToken}\">" +
            $"<tt:Name>{RadarOnvifTest.MetadataName}</tt:Name><tt:UseCount>1</tt:UseCount><tt:Analytics>{RadarOnvifTest.True}</tt:Analytics></Configuration></SetMetadataConfiguration>");
        var refused = await RadarOnvifTest.PostAsync(factory, RadarOnvifTest.RadarId,
            $"<SetMetadataConfiguration xmlns=\"{ns}\" xmlns:tt=\"{tt}\"><Configuration token=\"{RadarOnvifTest.MetadataConfigurationToken}\">" +
            $"<tt:Name>{RadarOnvifTest.MetadataName}</tt:Name><tt:UseCount>1</tt:UseCount>" +
            "<tt:PTZStatus><tt:Status>true</tt:Status></tt:PTZStatus>" +
            $"<tt:Analytics>{RadarOnvifTest.True}</tt:Analytics></Configuration></SetMetadataConfiguration>");
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("ter:ConfigModify", await RadarOnvifTest.SubcodesAsync(refused));
    }

    [Fact]
    public async Task Media2Capabilities_AndNetworkProtocols_UseTheRadarsFixedProfileAndRtspPort()
    {
        var capabilities = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<GetServiceCapabilities xmlns=\"{RadarOnvifTest.Media2Namespace}\"/>", path: "media2_service");
        var caps = RadarOnvifTest.ResponseBody(capabilities);
        var profileCaps = RadarOnvifTest.ByLocalName(caps, "ProfileCapabilities");
        Assert.Equal("1", profileCaps.Attribute("MaximumNumberOfProfiles")?.Value);
        var streaming = RadarOnvifTest.ByLocalName(caps, "StreamingCapabilities");
        Assert.Equal(RadarOnvifTest.True, streaming.Attribute("RTSPStreaming")?.Value);
        Assert.Equal(RadarOnvifTest.True, streaming.Attribute("RTP_RTSP_TCP")?.Value);

        var protocols = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<GetNetworkProtocols xmlns=\"{RadarOnvifTest.DeviceNamespace}\"/>");
        var rtsp = RadarOnvifTest.AllByLocalName(RadarOnvifTest.ResponseBody(protocols), "NetworkProtocols")
            .Single(p => p.Elements().First(e => e.Name.LocalName == "Name").Value == "RTSP");
        var expectedPort = factory.Services.GetRequiredService<RtspServer>().Port;
        Assert.Equal(expectedPort.ToString(), rtsp.Elements().First(e => e.Name.LocalName == "Port").Value);
        var https = RadarOnvifTest.AllByLocalName(RadarOnvifTest.ResponseBody(protocols), "NetworkProtocols")
            .Single(p => p.Elements().First(e => e.Name.LocalName == "Name").Value == "HTTPS");
        Assert.Equal(RadarOnvifTest.True, https.Elements().First(e => e.Name.LocalName == "Enabled").Value);
        Assert.Equal(RadarOnvifTest.PortOf(factory).ToString(),
            https.Elements().First(e => e.Name.LocalName == "Port").Value);
    }

    [Fact]
    public async Task StreamAndSnapshotUris_PointAtTheRadarStreamAndSnapshot()
    {
        const string ns = RadarOnvifTest.Media2Namespace;
        var stream = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<GetStreamUri xmlns=\"{ns}\"><Protocol>RtspUnicast</Protocol><ProfileToken>{RadarOnvifTest.ProfileToken}</ProfileToken></GetStreamUri>",
            path: "media2_service");
        int rtspPort = factory.Services.GetRequiredService<RtspServer>().Port;
        var uri = RadarOnvifTest.ByLocalName(RadarOnvifTest.ResponseBody(stream), "Uri").Value;
        Assert.Equal($"rtsp://127.0.0.1:{rtspPort}/{RadarOnvifTest.RadarId}", uri);

        var overHttp = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<GetStreamUri xmlns=\"{ns}\"><Protocol>RtspOverHttp</Protocol><ProfileToken>{RadarOnvifTest.ProfileToken}</ProfileToken></GetStreamUri>",
            path: "media2_service");
        Assert.Equal($"http://127.0.0.1:{RadarOnvifTest.PortOf(factory)}/{RadarOnvifTest.RadarId}",
            RadarOnvifTest.ByLocalName(RadarOnvifTest.ResponseBody(overHttp), "Uri").Value);

        var snapshotUri = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<GetSnapshotUri xmlns=\"{ns}\"><ProfileToken>{RadarOnvifTest.ProfileToken}</ProfileToken></GetSnapshotUri>",
            path: "media2_service");
        var uriText = RadarOnvifTest.ByLocalName(RadarOnvifTest.ResponseBody(snapshotUri), "Uri").Value;
        Assert.Equal($"http://127.0.0.1:{RadarOnvifTest.PortOf(factory)}/onvif/snapshot.jpg", uriText);

        using var client = new HttpClient();
        var jpeg = await client.GetByteArrayAsync(uriText);
        var decoded = StbImageSharp.ImageResult.FromMemory(jpeg, ColorComponents.RedGreenBlue);
        Assert.Equal((RadarStreamsModel.DefaultWidth, RadarStreamsModel.DefaultHeight), (decoded.Width, decoded.Height));
    }

    [Fact]
    public async Task AnalyticsService_AdvertisesAndReturnsTheDeterministicSampleFrame()
    {
        var capabilities = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<GetServiceCapabilities xmlns=\"{RadarOnvifTest.AnalyticsNamespace}\"/>", path: "analytics_service");
        var analyticsCapabilities = RadarOnvifTest.ByLocalName(RadarOnvifTest.ResponseBody(capabilities), "Capabilities");
        Assert.Equal(RadarOnvifTest.True, analyticsCapabilities.Attribute("SupportedMetadata")?.Value);

        var document = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<GetSupportedMetadata xmlns=\"{RadarOnvifTest.AnalyticsNamespace}\"/>", path: "analytics_service");
        var module = RadarOnvifTest.AllByLocalName(RadarOnvifTest.ResponseBody(document), "AnalyticsModule").Single();
        var typeAttribute = module.Attribute("Type")!;
        var prefix = typeAttribute.Value.Split(':')[0];
        Assert.Equal(RadarOnvifTest.ExtensionNamespace, module.GetNamespaceOfPrefix(prefix)?.NamespaceName);
        Assert.Equal("GroundTruth", typeAttribute.Value.Split(':')[1]);

        var frame = RadarOnvifTest.ByLocalName(module, "SampleFrame");
        Assert.NotNull(frame.Attribute("UtcTime"));
        Assert.Null(RadarOnvifTest.AllByLocalName(frame, "PTZStatus").FirstOrDefault());
        var objects = RadarOnvifTest.AllByLocalName(frame, "Object").ToList();
        Assert.Equal(2, objects.Count);
        var human = objects.Single(o => o.Attribute("UUID")?.Value == "walker-1");
        var vehicle = objects.Single(o => o.Attribute("UUID")?.Value == "vehicle-1");
        Assert.Equal("1", human.Attribute("ObjectId")?.Value);
        Assert.Equal("2", vehicle.Attribute("ObjectId")?.Value);

        foreach (var obj in new[] { human, vehicle })
        {
            Assert.NotNull(RadarOnvifTest.ByLocalName(obj, "BoundingBox"));
            Assert.NotNull(RadarOnvifTest.ByLocalName(obj, "CenterOfGravity"));
            Assert.NotNull(RadarOnvifTest.ByLocalName(obj, "GroundTruth"));
            Assert.NotNull(RadarOnvifTest.ByLocalName(obj, "GeoLocation"));
            Assert.NotNull(RadarOnvifTest.ByLocalName(obj, "Speed"));
            Assert.NotNull(RadarOnvifTest.ByLocalName(obj, "Direction"));
        }
        var humanClass = RadarOnvifTest.ByLocalName(human, "Class");
        Assert.Equal("Human", RadarOnvifTest.ByLocalName(humanClass, "ClassCandidate").Elements().First(e => e.Name.LocalName == "Type").Value);
        var vehicleClass = RadarOnvifTest.ByLocalName(vehicle, "Class");
        Assert.Equal("Vehical", RadarOnvifTest.ByLocalName(vehicleClass, "ClassCandidate").Elements().First(e => e.Name.LocalName == "Type").Value);
        Assert.Equal("Vehicle", vehicleClass.Elements().Single(e => e.Name.LocalName == "Type").Value);
        var extension = RadarOnvifTest.ByLocalName(human, "GroundTruth");
        Assert.NotNull(extension.Elements().FirstOrDefault(e => e.Name.LocalName == "Position"));
        Assert.NotNull(extension.Elements().FirstOrDefault(e => e.Name.LocalName == "Velocity"));
        Assert.NotNull(extension.Elements().FirstOrDefault(e => e.Name.LocalName == "Dimensions"));
        Assert.NotNull(extension.Elements().FirstOrDefault(e => e.Name.LocalName == "Orientation"));

        var again = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<GetSupportedMetadata xmlns=\"{RadarOnvifTest.AnalyticsNamespace}\"/>", path: "analytics_service");
        var againFrame = RadarOnvifTest.ByLocalName(
            RadarOnvifTest.AllByLocalName(RadarOnvifTest.ResponseBody(again), "AnalyticsModule").Single(), "SampleFrame");
        Assert.Equal(frame.ToString(), againFrame.ToString());

        var unknown = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<GetSupportedMetadata xmlns=\"{RadarOnvifTest.AnalyticsNamespace}\" xmlns:foo=\"urn:other\"><Type>foo:Other</Type></GetSupportedMetadata>",
            path: "analytics_service");
        Assert.Empty(RadarOnvifTest.AllByLocalName(RadarOnvifTest.ResponseBody(unknown), "AnalyticsModule"));
    }

    [Fact]
    public async Task SetSynchronizationPoint_IsAcceptedForBothRadarAndCamera()
    {
        var radar = await RadarOnvifTest.PostAsync(factory, RadarOnvifTest.RadarId,
            $"<SetSynchronizationPoint xmlns=\"{RadarOnvifTest.Media2Namespace}\"><ProfileToken>{RadarOnvifTest.ProfileToken}</ProfileToken></SetSynchronizationPoint>",
            path: "media2_service");
        Assert.Equal(HttpStatusCode.OK, radar.StatusCode);

        var camera = await RadarOnvifTest.PostAsync(factory, "cam1",
            $"<SetSynchronizationPoint xmlns=\"{RadarOnvifTest.Media2Namespace}\"><ProfileToken>{RadarOnvifTest.ProfileToken}</ProfileToken></SetSynchronizationPoint>",
            AdminToken, path: "media2_service");
        Assert.Equal(HttpStatusCode.OK, camera.StatusCode);

        var wrongProfile = await RadarOnvifTest.PostAsync(factory, RadarOnvifTest.RadarId,
            $"<SetSynchronizationPoint xmlns=\"{RadarOnvifTest.Media2Namespace}\"><ProfileToken>Profile_9</ProfileToken></SetSynchronizationPoint>",
            path: "media2_service");
        Assert.Equal(HttpStatusCode.BadRequest, wrongProfile.StatusCode);
    }

    [Fact]
    public async Task Users_EnableDigestAndUsernameToken_WhileNoUsersIsOpenMode()
    {
        var info = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId, GetDeviceInformation);
        Assert.NotNull(info);

        Store.Update(w => w.Radars.Single(r => r.Id == RadarOnvifTest.RadarId).Users =
            [new UserModel { Username = RadarOnvifTest.RadarUser, Password = RadarOnvifTest.RadarPassword }]);
        try
        {
            var unauthorized = await RadarOnvifTest.PostAsync(factory, RadarOnvifTest.RadarId, GetDeviceInformation);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
            Assert.Contains(unauthorized.Headers.WwwAuthenticate, h => h.Scheme == "Digest");

            var token = RadarOnvifTest.UsernameToken(RadarOnvifTest.RadarUser, RadarOnvifTest.RadarPassword, DateTime.UtcNow);
            var authorized = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId, GetDeviceInformation, token);
            Assert.NotNull(authorized);

            var client = Camera.Create("127.0.0.1", RadarOnvifTest.PortOf(factory), RadarOnvifTest.RadarUser, RadarOnvifTest.RadarPassword, timeout: 10);
            var infoFromLib = await client.GetDeviceInformationAsync();
            Assert.Equal(RadarOnvifTest.ExpectedModel, infoFromLib.Model);
        }
        finally
        {
            Store.Update(w => w.Radars.Single(r => r.Id == RadarOnvifTest.RadarId).Users = []);
        }
        var open = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId, GetDeviceInformation);
        Assert.NotNull(open);
    }
}

public class RadarOnlyOnvifTests(SimFactory factory) : IClassFixture<SimFactory>, IAsyncLifetime
{
    private WorldStore Store => factory.Services.GetRequiredService<WorldStore>();

    public async Task InitializeAsync()
    {
        _ = factory.Services;
        Store.Update(w =>
        {
            w.Cameras.Clear();
            w.Wires.Clear();
            if (!w.Radars.Any(r => r.Id == RadarOnvifTest.RadarId))
                w.Radars.Add(new RadarModel { Id = RadarOnvifTest.RadarId, Name = RadarOnvifTest.RadarName });
        });
        await RadarOnvifTest.WaitForPortAsync(factory);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task WorldWithoutCameras_StillServesTheRadarOnvifDevice()
    {
        Assert.Empty(Store.Current.Cameras);
        var document = await RadarOnvifTest.PostXmlAsync(factory, RadarOnvifTest.RadarId,
            $"<GetDeviceInformation xmlns=\"{RadarOnvifTest.DeviceNamespace}\"/>");
        Assert.Equal(RadarOnvifTest.ExpectedModel,
            RadarOnvifTest.ResponseBody(document).Elements().Single(e => e.Name.LocalName == "Model").Value);

        using var client = new HttpClient();
        var snapshot = await client.GetByteArrayAsync(
            $"http://127.0.0.1:{RadarOnvifTest.PortOf(factory)}/onvif/snapshot.jpg");
        var decoded = StbImageSharp.ImageResult.FromMemory(snapshot, ColorComponents.RedGreenBlue);
        Assert.Equal((RadarStreamsModel.DefaultWidth, RadarStreamsModel.DefaultHeight), (decoded.Width, decoded.Height));
    }
}

public sealed class RadarDiscoverySimFactory : SimFactory
{
    public int Port { get; } = FreeUdpPort();

    protected override int DiscoveryPort => Port;

    private static int FreeUdpPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }
}

public class RadarDiscoveryTests(RadarDiscoverySimFactory factory) : IClassFixture<RadarDiscoverySimFactory>, IAsyncLifetime
{
    private static readonly XNamespace Disc = "http://schemas.xmlsoap.org/ws/2005/04/discovery";

    public async Task InitializeAsync()
    {
        _ = factory.Services;
        factory.Services.GetRequiredService<WorldStore>().Update(w =>
        {
            if (!w.Radars.Any(r => r.Id == RadarOnvifTest.RadarId))
                w.Radars.Add(new RadarModel { Id = RadarOnvifTest.RadarId, Name = RadarOnvifTest.RadarName });
        });
        await RadarOnvifTest.WaitForPortAsync(factory);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData("")]
    [InlineData("<d:Types xmlns:tds=\"http://www.onvif.org/ver10/device/wsdl\">tds:Device</d:Types>")]
    [InlineData("<d:Types xmlns:dn=\"http://www.onvif.org/ver10/network/wsdl\">dn:NetworkVideoTransmitter</d:Types>")]
    public async Task Probe_FindsTheRadar_WithTheM0DeviceTypeAndRadarScopes(string types)
    {
        var matches = await ProbeAsync(types);
        var match = matches.Single(m => m.Element(Disc + "XAddrs")!.Value.Contains(
            $":{RadarOnvifTest.PortOf(factory)}/onvif/device_service"));
        var advertisedTypes = match.Element(Disc + "Types")!.Value;
        Assert.Contains("NetworkVideoTransmitter", advertisedTypes);
        Assert.Contains("Device", advertisedTypes);
        var scopes = match.Element(Disc + "Scopes")!.Value;
        Assert.Contains("onvif://www.onvif.org/type/analytics", scopes);
        Assert.DoesNotContain(DeviceIdentity.ProfileMScope, scopes);
        Assert.DoesNotContain("Network_Video_Transmitter", scopes);
    }

    [Fact]
    public async Task Probe_AdvertisesProfileMScope_WhenTheRadarHasUsers()
    {
        var store = factory.Services.GetRequiredService<WorldStore>();
        store.Update(w => w.Radars.Single(r => r.Id == RadarOnvifTest.RadarId).Users =
            [new UserModel { Username = RadarOnvifTest.RadarUser, Password = RadarOnvifTest.RadarPassword }]);
        try
        {
            var match = (await ProbeAsync("")).Single(m => m.Element(Disc + "XAddrs")!.Value.Contains(
                $":{RadarOnvifTest.PortOf(factory)}/onvif/device_service"));
            Assert.Contains(DeviceIdentity.ProfileMScope, match.Element(Disc + "Scopes")!.Value);
        }
        finally
        {
            store.Update(w => w.Radars.Single(r => r.Id == RadarOnvifTest.RadarId).Users = []);
        }
    }

    [Fact]
    public async Task Probe_ForOtherTypes_IsIgnored()
    {
        Assert.Empty(await ProbeAsync("<d:Types xmlns:p=\"urn:printers\">p:Printer</d:Types>"));
    }

    private async Task<List<XElement>> ProbeAsync(string types)
    {
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var probe =
            "<s:Envelope xmlns:s=\"http://www.w3.org/2003/05/soap-envelope\" xmlns:a=\"http://schemas.xmlsoap.org/ws/2004/08/addressing\" " +
            $"xmlns:d=\"{Disc}\"><s:Header><a:MessageID>urn:uuid:{Guid.NewGuid()}</a:MessageID>" +
            "<a:Action>http://schemas.xmlsoap.org/ws/2005/04/discovery/Probe</a:Action></s:Header>" +
            $"<s:Body><d:Probe>{types}</d:Probe></s:Body></s:Envelope>";
        var bytes = Encoding.UTF8.GetBytes(probe);
        await client.SendAsync(bytes, new IPEndPoint(IPAddress.Loopback, factory.Port));

        var matches = new List<XElement>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
        try
        {
            while (true)
            {
                var reply = await client.ReceiveAsync(timeout.Token);
                matches.AddRange(XDocument.Parse(Encoding.UTF8.GetString(reply.Buffer)).Descendants(Disc + "ProbeMatch"));
            }
        }
        catch (OperationCanceledException) { }
        return matches;
    }
}
