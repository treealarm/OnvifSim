using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using OnvifSim.Editor;
using OnvifSim.Onvif;
using OnvifSim.Rtsp;
using OnvifSim.World;

namespace OnvifSim.Tests;

internal static class RadarProfileMSupport
{
    public const string RadarId = RadarOnvifTest.RadarId;
    public const string Media2Path = "media2_service";
    public const string AnalyticsPath = "analytics_service";
    public const string EventPath = "event_service";
    public const string GroundTruthPrefix = "ons";
    public const string GroundTruthType = "ons:GroundTruth";
    public const string ConfigurationChangedTopic = "tns1:Media/ConfigurationChanged";
    public const string ProfileChangedTopic = "tns1:Media/ProfileChanged";
    public const string ConcreteSetDialect = "http://www.onvif.org/ver10/tev/topicExpression/ConcreteSet";
    public const string ProfileToken = RadarOnvifTest.ProfileToken;
    public const string VideoSourceConfigToken = RadarOnvifTest.VideoSourceConfigurationToken;
    public const string VideoEncoderToken = RadarOnvifTest.VideoEncoderToken;
    public const string AnalyticsConfigToken = RadarOnvifTest.AnalyticsConfigurationToken;
    public const string MetadataConfigToken = RadarOnvifTest.MetadataConfigurationToken;
    public const string ProfileName = RadarOnvifTest.ProfileName;
    public const string MetadataName = RadarOnvifTest.MetadataName;
    public const string DefaultLocationScope = "onvif://www.onvif.org/location/OnvifSim";
    public const string ChangedProfileName = "radar view changed";

    public static async Task ResetRadarAsync(SimFactory factory)
    {
        var store = factory.Services.GetRequiredService<WorldStore>();
        store.Update(w =>
        {
            var radar = w.Radars.FirstOrDefault(r => r.Id == RadarId);
            if (radar == null)
            {
                w.Radars.Add(new RadarModel { Id = RadarId, Name = RadarOnvifTest.RadarName });
                return;
            }
            radar.Scopes = null;
            radar.DiscoveryMode = RadarDiscoveryMode.Discoverable;
            radar.ProfileConfigurations = null;
            radar.ProfileName = null;
            radar.Metadata = null;
            radar.AnalyticsModuleName = null;
            radar.Users = [];
        });
        await RadarOnvifTest.WaitForPortAsync(factory);
    }

    public static string CreatePullPointBody(string? topic = null)
    {
        string filter = topic == null
            ? ""
            : $"<Filter><wsnt:TopicExpression Dialect=\"{ConcreteSetDialect}\">{topic}</wsnt:TopicExpression></Filter>";
        return $"<CreatePullPointSubscription xmlns=\"{RadarOnvifTest.EventsNamespace}\" xmlns:wsnt=\"http://docs.oasis-open.org/wsn/b-2\">" +
               $"{filter}<InitialTerminationTime>PT60S</InitialTerminationTime></CreatePullPointSubscription>";
    }

    public static async Task<string> SubscribeAsync(SimFactory factory, string? topic = null)
    {
        var response = await RadarOnvifTest.PostAsync(factory, RadarId, CreatePullPointBody(topic), path: EventPath);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var document = XDocument.Parse(await response.Content.ReadAsStringAsync());
        return RadarOnvifTest.ByLocalName(document.Root!, "Address").Value;
    }

    public static async Task<List<XElement>> PullAsync(string subscriptionAddress, string timeout = "PT5S")
    {
        using var client = new HttpClient();
        string body = $"<PullMessages xmlns=\"{RadarOnvifTest.EventsNamespace}\"><Timeout>{timeout}</Timeout><MessageLimit>10</MessageLimit></PullMessages>";
        var content = new StringContent(RadarOnvifTest.Envelope(body), Encoding.UTF8);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/soap+xml; charset=utf-8");
        var response = await client.PostAsync(subscriptionAddress, content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var document = XDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.Descendants().Where(e => e.Name.LocalName == "NotificationMessage").ToList();
    }

    public static async Task UnsubscribeAsync(string subscriptionAddress)
    {
        using var client = new HttpClient();
        // Unsubscribe is a WS-BaseNotification operation with an empty body.
        string body = "<Unsubscribe xmlns=\"http://docs.oasis-open.org/wsn/bw-2\"/>";
        var content = new StringContent(RadarOnvifTest.Envelope(body), Encoding.UTF8);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/soap+xml; charset=utf-8");
        try { await client.PostAsync(subscriptionAddress, content); }
        catch (HttpRequestException) { }
    }

    public static string? NotificationTopic(XElement notification) =>
        notification.Descendants().FirstOrDefault(e => e.Name.LocalName == "Topic")?.Value.Trim();

    public static async Task<string[]> SubcodesAsync(HttpResponseMessage response) =>
        (await RadarOnvifTest.SubcodesAsync(response)).Select(code => code.StartsWith("ter:", StringComparison.Ordinal) ? code[4..] : code).ToArray();

    public static Dictionary<string, string> NotificationSource(XElement notification) =>
        notification.Descendants()
            .Where(e => e.Name.LocalName == "SimpleItem" && e.Ancestors().Any(a => a.Name.LocalName == "Source"))
            .ToDictionary(e => e.Attribute("Name")?.Value ?? "", e => e.Attribute("Value")?.Value ?? "");
}

// The new Profile M fields of the radar model: defaults, round-trip and validation.
public class RadarProfileMModelTests
{
    private const string RadarId = RadarProfileMSupport.RadarId;
    private const string CourtScope = "onvif://www.onvif.org/location/court";
    private const string ModuleName = "groundtruth-1";
    private const string EventExpression = "tns1:Media/ConfigurationChanged";
    private const string EventDialect = "http://www.onvif.org/ver10/tev/topicExpression/ConcreteSet";
    private const int MaxScopes = DeviceIdentity.MaxConfigurableScopes;
    private const int OnvifBasePort = 8001;
    private const int DefaultRtspPort = 8554;

    [Fact]
    public void OldRadarWithoutTheProfileMFields_LoadsWithDefaults()
    {
        var radar = JsonSerializer.Deserialize<RadarModel>($"{{\"id\":\"{RadarId}\"}}", WorldStore.Json)!;

        Assert.Equal(RadarDiscoveryMode.Discoverable, radar.DiscoveryMode);
        Assert.Null(radar.Scopes);
        Assert.Null(radar.ProfileConfigurations);
        Assert.Null(radar.ProfileName);
        Assert.Null(radar.Metadata);
        Assert.Null(radar.AnalyticsModuleName);
    }

    [Fact]
    public void ProfileMFields_RoundTripThroughTheWorldFile()
    {
        var radar = new RadarModel
        {
            Id = RadarId,
            Scopes = [CourtScope],
            DiscoveryMode = RadarDiscoveryMode.NonDiscoverable,
            ProfileConfigurations = ["VideoSource", "Metadata"],
            ProfileName = "radar view alternate",
            Metadata = new RadarMetadataModel
            {
                Name = "metadata alternate",
                Analytics = false,
                EventTopicExpression = EventExpression,
                EventTopicDialect = EventDialect,
            },
            AnalyticsModuleName = ModuleName,
        };
        var world = new WorldModel();
        world.Radars.Add(radar);

        var back = JsonSerializer.Deserialize<WorldModel>(JsonSerializer.Serialize(world, WorldStore.Json), WorldStore.Json)!
            .Radars.Single();

        Assert.Equal(radar.Scopes, back.Scopes);
        Assert.Equal(RadarDiscoveryMode.NonDiscoverable, back.DiscoveryMode);
        Assert.Equal(radar.ProfileConfigurations, back.ProfileConfigurations);
        Assert.Equal(radar.ProfileName, back.ProfileName);
        Assert.Equal(EventExpression, back.Metadata!.EventTopicExpression);
        Assert.Equal(EventDialect, back.Metadata.EventTopicDialect);
        Assert.False(back.Metadata.Analytics);
        Assert.Equal(ModuleName, back.AnalyticsModuleName);
    }

    [Fact]
    public void Scopes_MustBeAbsoluteUrisWithinTheLimit()
    {
        Assert.Throws<InvalidWorldException>(() => Check(RadarWith(r => r.Scopes = ["not-a-uri"])));

        var tooMany = Enumerable.Range(0, MaxScopes + 1)
            .Select(i => $"onvif://www.onvif.org/location/place{i}")
            .ToList();
        Assert.Throws<InvalidWorldException>(() => Check(RadarWith(r => r.Scopes = tooMany)));

        Check(RadarWith(r => r.Scopes = [CourtScope]));
    }

    [Fact]
    public void ProfileConfigurations_MustBeKnownAndUnique()
    {
        Assert.Throws<InvalidWorldException>(() => Check(RadarWith(r => r.ProfileConfigurations = ["VideoSource", "AudioSource"])));
        Assert.Throws<InvalidWorldException>(() => Check(RadarWith(r => r.ProfileConfigurations = ["VideoSource", "VideoSource"])));
        Assert.Throws<InvalidWorldException>(() => Check(RadarWith(r => r.Metadata = new RadarMetadataModel { Name = "" })));
        Assert.Throws<InvalidWorldException>(() => Check(RadarWith(r => r.AnalyticsModuleName = "")));
    }

    private static WorldModel RadarWith(Action<RadarModel> change)
    {
        var world = DefaultWorld.Create();
        var radar = new RadarModel { Id = RadarId };
        change(radar);
        world.Radars.Add(radar);
        return world;
    }

    private static void Check(WorldModel world) => WorldValidation.Check(world, OnvifBasePort, DefaultRtspPort);
}

public class RadarProfileMOnvifTests(SimFactory factory) : IClassFixture<SimFactory>, IAsyncLifetime
{
    private const string RadarId = RadarProfileMSupport.RadarId;
    private const string MetadataName = RadarProfileMSupport.MetadataName;
    private const string ChangedMetadataName = "metadata alternate";
    private const string ChangedProfileName = RadarProfileMSupport.ChangedProfileName;
    private const string ModuleName = "groundtruth-1";
    private const string SecondModuleName = "groundtruth-2";
    private const string LocationScope = "onvif://www.onvif.org/location/hall";
    private const string SecondaryScope = "onvif://www.onvif.org/name/alias";
    private const int MaxScopes = DeviceIdentity.MaxConfigurableScopes;

    private WorldStore Store => factory.Services.GetRequiredService<WorldStore>();

    public async Task InitializeAsync() => await RadarProfileMSupport.ResetRadarAsync(factory);

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Scopes_FixedScopesStayAndConfigurableScopesCanBeSetAddedAndRemoved()
    {
        var initial = await ScopesAsync();
        Assert.All(initial.items.Where(item => item.definition == "Fixed"), item => Assert.Equal("Fixed", item.definition));
        Assert.Contains(initial.items, item => item.scope == DeviceIdentity.ProfileMScope && item.definition == "Fixed");
        Assert.Contains(initial.items, item => item.scope == RadarProfileMSupport.DefaultLocationScope && item.definition == "Configurable");

        await PostXmlAsync(Device("AddScopes", $"<ScopeItem>{LocationScope}</ScopeItem><ScopeItem>{SecondaryScope}</ScopeItem>"));
        var added = await ScopesAsync();
        Assert.Contains(added.items, item => item.scope == LocationScope && item.definition == "Configurable");
        Assert.Contains(added.items, item => item.scope == SecondaryScope && item.definition == "Configurable");
        Assert.Equal(new[] { RadarProfileMSupport.DefaultLocationScope, LocationScope, SecondaryScope },
            DeviceIdentity.ConfigurableScopes(Store.Current.Radars.Single()));

        var fixedRemoval = await RadarOnvifTest.PostAsync(factory, RadarId,
            Device("RemoveScopes", $"<ScopeItem>{DeviceIdentity.ProfileMScope}</ScopeItem>"));
        Assert.Equal(HttpStatusCode.BadRequest, fixedRemoval.StatusCode);
        Assert.Equal(["OperationProhibited", "FixedScope"], await RadarProfileMSupport.SubcodesAsync(fixedRemoval));

        var missingRemoval = await RadarOnvifTest.PostAsync(factory, RadarId,
            Device("RemoveScopes", "<ScopeItem>onvif://www.onvif.org/location/missing</ScopeItem>"));
        Assert.Equal(HttpStatusCode.BadRequest, missingRemoval.StatusCode);
        Assert.Equal(["InvalidArgVal", "NoScope"], await RadarProfileMSupport.SubcodesAsync(missingRemoval));

        await PostXmlAsync(Device("RemoveScopes", $"<ScopeItem>{LocationScope}</ScopeItem>"));
        Assert.DoesNotContain((await ScopesAsync()).items, item => item.scope == LocationScope);

        await PostXmlAsync(Device("SetScopes", $"<Scopes>{SecondaryScope}</Scopes>"));
        var replaced = await ScopesAsync();
        Assert.Contains(replaced.items, item => item.scope == SecondaryScope && item.definition == "Configurable");
        Assert.DoesNotContain(replaced.items, item => item.scope == RadarProfileMSupport.DefaultLocationScope);
        Assert.Contains(replaced.items, item => item.scope == DeviceIdentity.ProfileMScope && item.definition == "Fixed");

        var invalid = await RadarOnvifTest.PostAsync(factory, RadarId, Device("SetScopes", "<Scopes>not a uri</Scopes>"));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("InvalidArgVal", await RadarProfileMSupport.SubcodesAsync(invalid));

        string tooMany = string.Concat(Enumerable.Range(0, MaxScopes + 1)
            .Select(i => $"<Scopes>onvif://www.onvif.org/location/place{i}</Scopes>"));
        var tooManyResponse = await RadarOnvifTest.PostAsync(factory, RadarId, Device("SetScopes", tooMany));
        Assert.Equal(HttpStatusCode.InternalServerError, tooManyResponse.StatusCode);
        Assert.Contains("TooManyScopes", await RadarProfileMSupport.SubcodesAsync(tooManyResponse));
    }

    [Fact]
    public async Task EventService_AdvertisesPullPointsAndTheMediaTopics()
    {
        var services = await RadarOnvifTest.PostXmlAsync(factory, RadarId,
            $"<GetServices xmlns=\"{RadarOnvifTest.DeviceNamespace}\"><IncludeCapability>false</IncludeCapability></GetServices>");
        var eventService = RadarOnvifTest.AllByLocalName(services.Root!, "Service")
            .Single(s => s.Elements().Single(e => e.Name.LocalName == "Namespace").Value == RadarOnvifTest.EventsNamespace);
        Assert.EndsWith("/onvif/event_service", eventService.Elements().Single(e => e.Name.LocalName == "XAddr").Value);

        var capabilities = await RadarOnvifTest.PostXmlAsync(factory, RadarId,
            $"<GetServiceCapabilities xmlns=\"{RadarOnvifTest.EventsNamespace}\"/>", path: RadarProfileMSupport.EventPath);
        int maxPullPoints = int.Parse(RadarOnvifTest.ByLocalName(RadarOnvifTest.ResponseBody(capabilities), "Capabilities")
            .Attribute("MaxPullPoints")!.Value);
        Assert.True(maxPullPoints >= 2);

        var properties = await RadarOnvifTest.PostXmlAsync(factory, RadarId,
            $"<GetEventProperties xmlns=\"{RadarOnvifTest.EventsNamespace}\"/>", path: RadarProfileMSupport.EventPath);
        var media = RadarOnvifTest.ResponseBody(properties).Descendants().Single(e => e.Name.LocalName == "Media");
        var profileChanged = media.Descendants().Single(e => e.Name.LocalName == "ProfileChanged");
        var configurationChanged = media.Descendants().Single(e => e.Name.LocalName == "ConfigurationChanged");
        Assert.Contains(profileChanged.Descendants(), e => e.Name.LocalName == "SimpleItemDescription" && e.Attribute("Name")?.Value == "Token");
        Assert.Contains(configurationChanged.Descendants(), e => e.Name.LocalName == "SimpleItemDescription" && e.Attribute("Name")?.Value == "Token");
        Assert.Contains(configurationChanged.Descendants(), e => e.Name.LocalName == "SimpleItemDescription" && e.Attribute("Name")?.Value == "Type");
        Assert.DoesNotContain(RadarOnvifTest.ResponseBody(properties).Descendants(), e => e.Name.LocalName == "MotionAlarm");
    }

    [Fact]
    public async Task MediaEvents_ReachAFilteredPullPoint()
    {
        var profileAddress = await RadarProfileMSupport.SubscribeAsync(factory, RadarProfileMSupport.ProfileChangedTopic);
        try
        {
            await PostMedia2(AddConfigurationBody(("Metadata", RadarProfileMSupport.MetadataConfigToken)));
            var profileEvent = Assert.Single(await RadarProfileMSupport.PullAsync(profileAddress));
            Assert.EndsWith(RadarProfileMSupport.ProfileChangedTopic, RadarProfileMSupport.NotificationTopic(profileEvent));
            Assert.Equal(RadarProfileMSupport.ProfileToken, RadarProfileMSupport.NotificationSource(profileEvent)["Token"]);
        }
        finally
        {
            await RadarProfileMSupport.UnsubscribeAsync(profileAddress);
            await PostMedia2(RemoveConfigurationBody(("All", null)));
            await PostMedia2(AddConfigurationBody(
                ("VideoSource", RadarProfileMSupport.VideoSourceConfigToken),
                ("VideoEncoder", RadarProfileMSupport.VideoEncoderToken),
                ("Analytics", RadarProfileMSupport.AnalyticsConfigToken),
                ("Metadata", RadarProfileMSupport.MetadataConfigToken)));
        }

        var configAddress = await RadarProfileMSupport.SubscribeAsync(factory, RadarProfileMSupport.ConfigurationChangedTopic);
        try
        {
            await PostMedia2(SetMetadataBody(analytics: true, name: ChangedMetadataName));
            var metadataEvent = Assert.Single(await RadarProfileMSupport.PullAsync(configAddress));
            Assert.EndsWith(RadarProfileMSupport.ConfigurationChangedTopic, RadarProfileMSupport.NotificationTopic(metadataEvent));
            var metadataSource = RadarProfileMSupport.NotificationSource(metadataEvent);
            Assert.Equal(RadarProfileMSupport.MetadataConfigToken, metadataSource["Token"]);
            Assert.Equal("Metadata", metadataSource["Type"]);

            await PostAnalytics(CreateModuleBody(ModuleName, RadarProfileMSupport.GroundTruthType));
            var createEvent = Assert.Single(await RadarProfileMSupport.PullAsync(configAddress));
            Assert.Equal("VideoAnalytics_1", RadarProfileMSupport.NotificationSource(createEvent)["Token"]);
            Assert.Equal("Analytics", RadarProfileMSupport.NotificationSource(createEvent)["Type"]);

            await PostAnalytics(DeleteModuleBody(ModuleName));
            var deleteEvent = Assert.Single(await RadarProfileMSupport.PullAsync(configAddress));
            Assert.Equal("Analytics", RadarProfileMSupport.NotificationSource(deleteEvent)["Type"]);
        }
        finally
        {
            await RadarProfileMSupport.UnsubscribeAsync(configAddress);
        }

        var otherAddress = await RadarProfileMSupport.SubscribeAsync(factory, RadarProfileMSupport.ConfigurationChangedTopic);
        try
        {
            await PostMedia2(AddConfigurationBody(("Metadata", RadarProfileMSupport.MetadataConfigToken)));
            Assert.Empty(await RadarProfileMSupport.PullAsync(otherAddress, timeout: "PT1S"));
        }
        finally
        {
            await RadarProfileMSupport.UnsubscribeAsync(otherAddress);
        }
    }

    [Fact]
    public async Task AddAndRemoveConfiguration_ChangeTheProfileAndRaiseProfileChanged()
    {
        await PostMedia2(RemoveConfigurationBody(("All", null)));
        Assert.Empty(RadarOnvifTest.AllByLocalName(RadarOnvifTest.ResponseBody(await GetProfilesAsync()), "Configurations"));
        var incomplete = await RadarOnvifTest.PostAsync(factory, RadarId, Media2(
            $"<GetStreamUri><Protocol>RtspUnicast</Protocol><ProfileToken>{RadarProfileMSupport.ProfileToken}</ProfileToken></GetStreamUri>"),
            path: RadarProfileMSupport.Media2Path);
        Assert.Equal(HttpStatusCode.InternalServerError, incomplete.StatusCode);
        Assert.Equal(["Action", "IncompleteConfiguration"], await RadarProfileMSupport.SubcodesAsync(incomplete));

        await PostMedia2(AddConfigurationBody(
            ("VideoSource", RadarProfileMSupport.VideoSourceConfigToken),
            ("VideoEncoder", RadarProfileMSupport.VideoEncoderToken),
            ("Analytics", RadarProfileMSupport.AnalyticsConfigToken),
            ("Metadata", RadarProfileMSupport.MetadataConfigToken)));
        var restored = RadarOnvifTest.ByLocalName(RadarOnvifTest.ResponseBody(await GetProfilesAsync()), "Profiles");
        Assert.NotNull(RadarOnvifTest.ByLocalName(restored, "VideoSource"));
        Assert.NotNull(RadarOnvifTest.ByLocalName(restored, "VideoEncoder"));
        Assert.NotNull(RadarOnvifTest.ByLocalName(restored, "Analytics"));
        Assert.NotNull(RadarOnvifTest.ByLocalName(restored, "Metadata"));

        await PostMedia2(RemoveConfigurationBody(("Metadata", null)));
        var withoutMetadata = await GetProfilesAsync();
        Assert.Null(RadarOnvifTest.AllByLocalName(RadarOnvifTest.ResponseBody(withoutMetadata), "Metadata").FirstOrDefault());
        var metadataConfigs = await RadarOnvifTest.PostXmlAsync(factory, RadarId,
            Media2($"<GetMetadataConfigurations><ProfileToken>{RadarProfileMSupport.ProfileToken}</ProfileToken></GetMetadataConfigurations>"),
            path: RadarProfileMSupport.Media2Path);
        Assert.Empty(RadarOnvifTest.AllByLocalName(RadarOnvifTest.ResponseBody(metadataConfigs), "Configurations"));

        await PostMedia2(AddConfigurationBody(("Metadata", RadarProfileMSupport.MetadataConfigToken)));
        await PostMedia2($"<AddConfiguration><ProfileToken>{RadarProfileMSupport.ProfileToken}</ProfileToken>" +
                         $"<Name>{ChangedProfileName}</Name><Configuration><Type>All</Type></Configuration></AddConfiguration>");
        var renamed = await GetProfilesAsync();
        Assert.Equal(ChangedProfileName, RadarOnvifTest.AllByLocalName(RadarOnvifTest.ResponseBody(renamed), "Profiles")
            .Single().Elements().Single(e => e.Name.LocalName == "Name").Value);

        var wrongToken = await RadarOnvifTest.PostAsync(factory, RadarId,
            Media2($"<AddConfiguration><ProfileToken>{RadarProfileMSupport.ProfileToken}</ProfileToken>" +
                   "<Configuration><Type>Metadata</Type><Token>Metadata_9</Token></Configuration></AddConfiguration>"),
            path: RadarProfileMSupport.Media2Path);
        Assert.Equal(HttpStatusCode.BadRequest, wrongToken.StatusCode);
        Assert.Equal(["InvalidArgVal", "NoConfig"], await RadarProfileMSupport.SubcodesAsync(wrongToken));

        var unknownType = await RadarOnvifTest.PostAsync(factory, RadarId,
            Media2($"<AddConfiguration><ProfileToken>{RadarProfileMSupport.ProfileToken}</ProfileToken>" +
                   "<Configuration><Type>AudioSource</Type><Token>AudioSourceConfig_1</Token></Configuration></AddConfiguration>"),
            path: RadarProfileMSupport.Media2Path);
        Assert.Equal(HttpStatusCode.BadRequest, unknownType.StatusCode);
        Assert.Contains("InvalidArgVal", await RadarProfileMSupport.SubcodesAsync(unknownType));

        await PostMedia2(RemoveConfigurationBody(("Analytics", null), ("Analytics", null)));
        Assert.Null(RadarOnvifTest.AllByLocalName(RadarOnvifTest.ResponseBody(await GetProfilesAsync()), "Analytics")
            .FirstOrDefault(e => e.Attribute("token") != null));
        await PostMedia2(AddConfigurationBody(("Analytics", RadarProfileMSupport.AnalyticsConfigToken)));
    }

    [Fact]
    public async Task MetadataConfiguration_SavesItsSettingsAndRaisesConfigurationChanged()
    {
        await PostMedia2(SetMetadataBody(analytics: false, name: ChangedMetadataName, eventExpression: RadarProfileMSupport.ConfigurationChangedTopic));
        var saved = await GetMetadataAsync();
        Assert.Equal(ChangedMetadataName, saved.Elements().Single(e => e.Name.LocalName == "Name").Value);
        Assert.Equal("false", saved.Elements().Single(e => e.Name.LocalName == "Analytics").Value);
        var filter = RadarOnvifTest.AllByLocalName(saved, "TopicExpression").Single();
        Assert.Equal(RadarProfileMSupport.ConfigurationChangedTopic, filter.Value.Trim());
        Assert.Equal(RadarProfileMSupport.ConcreteSetDialect, filter.Attribute("Dialect")?.Value);

        await PostMedia2(SetMetadataBody(analytics: true, name: MetadataName));
        var cleared = await GetMetadataAsync();
        Assert.Equal("true", cleared.Elements().Single(e => e.Name.LocalName == "Analytics").Value);
        Assert.Null(RadarOnvifTest.AllByLocalName(cleared, "Events").FirstOrDefault());

        await PostMedia2(SetMetadataBody(analytics: true, name: MetadataName));
        var wrongToken = await RadarOnvifTest.PostAsync(factory, RadarId,
            Media2($"<SetMetadataConfiguration xmlns:tt=\"{RadarOnvifTest.SchemaNamespace}\"><Configuration token=\"Metadata_9\" /></SetMetadataConfiguration>"),
            path: RadarProfileMSupport.Media2Path);
        Assert.Equal(HttpStatusCode.BadRequest, wrongToken.StatusCode);
        Assert.Equal(["InvalidArgVal", "NoConfig"], await RadarProfileMSupport.SubcodesAsync(wrongToken));
    }

    [Fact]
    public async Task AnalyticsModules_AreSupportedAndManageable()
    {
        var supported = await PostAnalytics(SupportedModulesBody());
        var description = RadarOnvifTest.AllByLocalName(RadarOnvifTest.ResponseBody(supported), "AnalyticsModuleDescription").Single();
        Assert.Equal("false", description.Attribute("fixed")?.Value);
        Assert.Equal("1", description.Attribute("maxInstances")?.Value);
        var type = description.Attribute("Name")!.Value;
        Assert.Equal(RadarOnvifTest.ExtensionNamespace, description.GetNamespaceOfPrefix(type.Split(':')[0])?.NamespaceName);
        Assert.Equal("GroundTruth", type.Split(':')[1]);

        Assert.Empty(RadarOnvifTest.AllByLocalName(RadarOnvifTest.ResponseBody(await PostAnalytics(ModulesBody())), "AnalyticsModule"));

        var options = await PostAnalytics(ModuleOptionsBody(RadarProfileMSupport.GroundTruthType));
        Assert.Empty(RadarOnvifTest.AllByLocalName(RadarOnvifTest.ResponseBody(options), "Options"));
        var unknownOptions = await PostAnalyticsRaw(
            $"<GetAnalyticsModuleOptions xmlns:other=\"urn:other\"><Type>other:Thing</Type>" +
            $"<ConfigurationToken>{RadarProfileMSupport.AnalyticsConfigToken}</ConfigurationToken></GetAnalyticsModuleOptions>");
        Assert.Equal(HttpStatusCode.BadRequest, unknownOptions.StatusCode);
        Assert.Equal(["InvalidArgVal", "TypeNotExistent"], await RadarProfileMSupport.SubcodesAsync(unknownOptions));

        await PostAnalytics(CreateModuleBody(ModuleName, RadarProfileMSupport.GroundTruthType));
        var modules = await PostAnalytics(ModulesBody());
        var module = RadarOnvifTest.AllByLocalName(RadarOnvifTest.ResponseBody(modules), "AnalyticsModule").Single();
        Assert.Equal(ModuleName, module.Attribute("Name")?.Value);
        var moduleType = module.Attribute("Type")!.Value;
        Assert.Equal(RadarOnvifTest.ExtensionNamespace, module.GetNamespaceOfPrefix(moduleType.Split(':')[0])?.NamespaceName);
        Assert.Equal("GroundTruth", moduleType.Split(':')[1]);
        var analyticsConfig = await PostMedia2($"<GetAnalyticsConfigurations xmlns=\"{RadarOnvifTest.Media2Namespace}\"/>");
        Assert.Contains(RadarOnvifTest.ResponseBody(analyticsConfig).Descendants(),
            e => e.Name.LocalName == "AnalyticsModule" && e.Attribute("Name")?.Value == ModuleName);

        var duplicate = await RadarOnvifTest.PostAsync(factory, RadarId, Analytics(CreateModuleBody(ModuleName, RadarProfileMSupport.GroundTruthType)));
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        Assert.Equal(["InvalidArgVal", "NameAlreadyExistent"], await RadarProfileMSupport.SubcodesAsync(duplicate));
        var full = await RadarOnvifTest.PostAsync(factory, RadarId, Analytics(CreateModuleBody(SecondModuleName, RadarProfileMSupport.GroundTruthType)));
        Assert.Equal(HttpStatusCode.InternalServerError, full.StatusCode);
        Assert.Equal(["Action", "TooManyModules"], await RadarProfileMSupport.SubcodesAsync(full));
        var badType = await RadarOnvifTest.PostAsync(factory, RadarId, Analytics(CreateModuleBody(SecondModuleName, "other:Thing", "xmlns:other=\"urn:other\"")));
        Assert.Equal(HttpStatusCode.BadRequest, badType.StatusCode);
        Assert.Equal(["InvalidArgVal", "InvalidModule"], await RadarProfileMSupport.SubcodesAsync(badType));
        var withParameters = await RadarOnvifTest.PostAsync(factory, RadarId, Analytics(
            $"<ModifyAnalyticsModules xmlns=\"{RadarOnvifTest.AnalyticsNamespace}\" xmlns:ons=\"{RadarOnvifTest.ExtensionNamespace}\" " +
            $"xmlns:tt=\"{RadarOnvifTest.SchemaNamespace}\"><ConfigurationToken>{RadarProfileMSupport.AnalyticsConfigToken}</ConfigurationToken>" +
            $"<AnalyticsModule Name=\"{ModuleName}\" Type=\"ons:GroundTruth\"><tt:Parameters><tt:SimpleItem Name=\"unknown\" Value=\"1\" /></tt:Parameters></AnalyticsModule>" +
            "</ModifyAnalyticsModules>"));
        Assert.Equal(HttpStatusCode.BadRequest, withParameters.StatusCode);
        Assert.Equal(["InvalidArgVal", "InvalidModule"], await RadarProfileMSupport.SubcodesAsync(withParameters));

        await PostAnalytics(ModifyModuleBody(ModuleName, RadarProfileMSupport.GroundTruthType));
        var missingModify = await RadarOnvifTest.PostAsync(factory, RadarId, Analytics(ModifyModuleBody(SecondModuleName, RadarProfileMSupport.GroundTruthType)));
        Assert.Equal(HttpStatusCode.BadRequest, missingModify.StatusCode);
        Assert.Equal(["InvalidArgVal", "NameNotExistent"], await RadarProfileMSupport.SubcodesAsync(missingModify));
        var typeChange = await RadarOnvifTest.PostAsync(factory, RadarId, Analytics(ModifyModuleBody(ModuleName, "other:Thing", "xmlns:other=\"urn:other\"")));
        Assert.Equal(HttpStatusCode.InternalServerError, typeChange.StatusCode);
        Assert.Equal(["Action", "TypeChangeProhibited"], await RadarProfileMSupport.SubcodesAsync(typeChange));

        var missingDelete = await RadarOnvifTest.PostAsync(factory, RadarId, Analytics(DeleteModuleBody(SecondModuleName)));
        Assert.Equal(HttpStatusCode.BadRequest, missingDelete.StatusCode);
        Assert.Equal(["InvalidArgVal", "NameNotExistent"], await RadarProfileMSupport.SubcodesAsync(missingDelete));
        await PostAnalytics(DeleteModuleBody(ModuleName));
        Assert.Empty(RadarOnvifTest.AllByLocalName(RadarOnvifTest.ResponseBody(await PostAnalytics(ModulesBody())), "AnalyticsModule"));
    }


    [Fact]
    public async Task MetadataTrack_SendsNothingWhileMetadataAnalyticsIsOff()
    {
        int rtspPort = factory.Services.GetRequiredService<RtspServer>().Port;
        await PostMedia2(SetMetadataBody(analytics: false, name: MetadataName));
        try
        {
            await using var raw = await RtspTestClient.ConnectAsync(rtspPort);
            string url = RtspTestClient.Url(rtspPort, RadarId);
            var setup = await raw.RequestAsync("SETUP", $"{url}/{RadarTestSupport.MetadataTrack}",
                ("Transport", "RTP/AVP/TCP;unicast;interleaved=0-1"));
            Assert.Equal(200, setup.Status);
            Assert.Equal(200, (await raw.RequestAsync("PLAY", url, ("Session", setup.SessionId!))).Status);
            var pending = raw.ReadPacketAsync();
            await Task.Delay(500);
            Assert.False(pending.IsCompleted);
        }
        finally
        {
            await PostMedia2(SetMetadataBody(analytics: true, name: MetadataName));
        }
        await using var client = await RadarTestSupport.MetadataClient.PlayAsync(rtspPort, RadarId);
        Assert.NotEmpty(client.Document);
    }

    [Fact]
    public async Task SystemReboot_RestartsTheRadarAndKeepsItsWorldState()
    {
        await PostMedia2($"<AddConfiguration><ProfileToken>{RadarProfileMSupport.ProfileToken}</ProfileToken>" +
                         $"<Name>{ChangedProfileName}</Name></AddConfiguration>");
        int rtspPort = factory.Services.GetRequiredService<RtspServer>().Port;
        var oldClient = await RadarTestSupport.MetadataClient.PlayAsync(rtspPort, RadarId);
        var sessions = factory.Services.GetRequiredService<OnvifSim.Analytics.RadarSessionManager>();
        try
        {
            Assert.True(sessions.ActiveSessionCount >= 1);
            var reboot = await RadarOnvifTest.PostXmlAsync(factory, RadarId,
                $"<SystemReboot xmlns=\"{RadarOnvifTest.DeviceNamespace}\"/>");
            Assert.False(string.IsNullOrWhiteSpace(RadarOnvifTest.ResponseBody(reboot).Value));

            for (int i = 0; i < 100 && sessions.ActiveSessionCount > 0; i++) await Task.Delay(50);
            Assert.Equal(0, sessions.ActiveSessionCount);

            await WaitForRadarAsync();
            var profile = RadarOnvifTest.AllByLocalName(RadarOnvifTest.ResponseBody(await GetProfilesAsync()), "Profiles").Single();
            Assert.Equal(ChangedProfileName, profile.Elements().Single(e => e.Name.LocalName == "Name").Value);

            await using var fresh = await RadarTestSupport.MetadataClient.PlayAsync(rtspPort, RadarId);
            Assert.NotEmpty(fresh.Document);

            var admin = RadarOnvifTest.UsernameToken("admin", "admin", DateTime.UtcNow);
            var camera = await RadarOnvifTest.PostAsync(factory, "cam1",
                $"<GetDeviceInformation xmlns=\"{RadarOnvifTest.DeviceNamespace}\"/>", admin);
            Assert.Equal(HttpStatusCode.OK, camera.StatusCode);
        }
        finally
        {
            await oldClient.DisposeAsync();
        }
    }

    private async Task<(List<(string scope, string definition)> items, XDocument document)> ScopesAsync()
    {
        var document = await RadarOnvifTest.PostXmlAsync(factory, RadarId,
            $"<GetScopes xmlns=\"{RadarOnvifTest.DeviceNamespace}\"/>");
        var items = RadarOnvifTest.ResponseBody(document).Descendants()
            .Where(e => e.Name.LocalName == "ScopeItem")
            .Select(e => (scope: e.Value, definition: e.Parent!.Elements().Single(c => c.Name.LocalName == "ScopeDef").Value))
            .ToList();
        return (items, document);
    }

    private async Task<XDocument> GetProfilesAsync()
    {
        return await RadarOnvifTest.PostXmlAsync(factory, RadarId,
            Media2("<GetProfiles><Type>All</Type></GetProfiles>"), path: RadarProfileMSupport.Media2Path);
    }

    private async Task<XElement> GetMetadataAsync()
    {
        var document = await RadarOnvifTest.PostXmlAsync(factory, RadarId,
            Media2("<GetMetadataConfigurations />"), path: RadarProfileMSupport.Media2Path);
        return RadarOnvifTest.AllByLocalName(RadarOnvifTest.ResponseBody(document), "Configurations").Single();
    }

    private static string Device(string operation, string content) =>
        $"<{operation} xmlns=\"{RadarOnvifTest.DeviceNamespace}\">{content}</{operation}>";

    private static string Media2(string operationXml) => WithNamespace(operationXml, RadarOnvifTest.Media2Namespace);

    private static string Analytics(string operationXml) => operationXml;

    private static string WithNamespace(string operationXml, string namespaceUri)
    {
        int end = operationXml.IndexOf('>');
        string head = operationXml[..end];
        if (head.Contains(" xmlns=\"", StringComparison.Ordinal)) return operationXml;
        int insert = operationXml[end - 1] == '/' ? end - 1 : end;
        return operationXml.Insert(insert, $" xmlns=\"{namespaceUri}\"");
    }

    private static string AddConfigurationBody(params (string Type, string? Token)[] configurations)
    {
        string items = string.Concat(configurations.Select(c => c.Token is null
            ? $"<Configuration><Type>{c.Type}</Type></Configuration>"
            : $"<Configuration><Type>{c.Type}</Type><Token>{c.Token}</Token></Configuration>"));
        return $"<AddConfiguration><ProfileToken>{RadarProfileMSupport.ProfileToken}</ProfileToken>{items}</AddConfiguration>";
    }

    private static string RemoveConfigurationBody(params (string Type, string? Token)[] configurations)
    {
        string items = string.Concat(configurations.Select(c => $"<Configuration><Type>{c.Type}</Type></Configuration>"));
        return $"<RemoveConfiguration><ProfileToken>{RadarProfileMSupport.ProfileToken}</ProfileToken>{items}</RemoveConfiguration>";
    }

    private static string SetMetadataBody(bool analytics, string? name = null, string? eventExpression = null)
    {
        string events = eventExpression == null
            ? ""
            : $"<tt:Events><tt:Filter><wsnt:TopicExpression Dialect=\"{RadarProfileMSupport.ConcreteSetDialect}\">{eventExpression}</wsnt:TopicExpression></tt:Filter></tt:Events>";
        string nameXml = name == null ? "" : $"<tt:Name>{name}</tt:Name>";
        return $"<SetMetadataConfiguration xmlns:tt=\"{RadarOnvifTest.SchemaNamespace}\" " +
               $"xmlns:wsnt=\"http://docs.oasis-open.org/wsn/b-2\"><Configuration token=\"{RadarProfileMSupport.MetadataConfigToken}\">" +
               $"{nameXml}<tt:UseCount>1</tt:UseCount>{events}<tt:Analytics>{(analytics ? "true" : "false")}</tt:Analytics>" +
               "</Configuration></SetMetadataConfiguration>";
    }

    private static string SupportedModulesBody() =>
        $"<GetSupportedAnalyticsModules xmlns=\"{RadarOnvifTest.AnalyticsNamespace}\">" +
        $"<ConfigurationToken>{RadarProfileMSupport.AnalyticsConfigToken}</ConfigurationToken></GetSupportedAnalyticsModules>";

    private static string ModulesBody() =>
        $"<GetAnalyticsModules xmlns=\"{RadarOnvifTest.AnalyticsNamespace}\">" +
        $"<ConfigurationToken>{RadarProfileMSupport.AnalyticsConfigToken}</ConfigurationToken></GetAnalyticsModules>";

    private static string ModuleOptionsBody(string type) =>
        $"<GetAnalyticsModuleOptions xmlns=\"{RadarOnvifTest.AnalyticsNamespace}\" xmlns:ons=\"{RadarOnvifTest.ExtensionNamespace}\">" +
        $"<Type>{type}</Type><ConfigurationToken>{RadarProfileMSupport.AnalyticsConfigToken}</ConfigurationToken></GetAnalyticsModuleOptions>";

    private static string CreateModuleBody(string name, string type, string extraNamespaces = "") =>
        $"<CreateAnalyticsModules xmlns=\"{RadarOnvifTest.AnalyticsNamespace}\" xmlns:ons=\"{RadarOnvifTest.ExtensionNamespace}\" {extraNamespaces}>" +
        $"<ConfigurationToken>{RadarProfileMSupport.AnalyticsConfigToken}</ConfigurationToken>" +
        $"<AnalyticsModule Name=\"{name}\" Type=\"{type}\" /></CreateAnalyticsModules>";

    private static string ModifyModuleBody(string name, string type, string extraNamespaces = "") =>
        $"<ModifyAnalyticsModules xmlns=\"{RadarOnvifTest.AnalyticsNamespace}\" xmlns:ons=\"{RadarOnvifTest.ExtensionNamespace}\" {extraNamespaces}>" +
        $"<ConfigurationToken>{RadarProfileMSupport.AnalyticsConfigToken}</ConfigurationToken>" +
        $"<AnalyticsModule Name=\"{name}\" Type=\"{type}\" /></ModifyAnalyticsModules>";

    private static string DeleteModuleBody(string name) =>
        $"<DeleteAnalyticsModules xmlns=\"{RadarOnvifTest.AnalyticsNamespace}\">" +
        $"<ConfigurationToken>{RadarProfileMSupport.AnalyticsConfigToken}</ConfigurationToken>" +
        $"<AnalyticsModuleName>{name}</AnalyticsModuleName></DeleteAnalyticsModules>";

    private async Task<XDocument> PostMedia2(string body) =>
        await RadarOnvifTest.PostXmlAsync(factory, RadarId, WithNamespace(body, RadarOnvifTest.Media2Namespace), path: RadarProfileMSupport.Media2Path);

    private async Task<XDocument> PostAnalytics(string body) =>
        await RadarOnvifTest.PostXmlAsync(factory, RadarId, WithNamespace(body, RadarOnvifTest.AnalyticsNamespace), path: RadarProfileMSupport.AnalyticsPath);

    private Task<HttpResponseMessage> PostAnalyticsRaw(string body) =>
        RadarOnvifTest.PostAsync(factory, RadarId, WithNamespace(body, RadarOnvifTest.AnalyticsNamespace), path: RadarProfileMSupport.AnalyticsPath);

    private async Task<XDocument> PostXmlAsync(string body) =>
        await RadarOnvifTest.PostXmlAsync(factory, RadarId, body);

    private async Task WaitForRadarAsync()
    {
        for (int i = 0; i < 100; i++)
        {
            try
            {
                int port = RadarOnvifTest.PortOf(factory);
                using var client = new HttpClient();
                var content = new StringContent(
                    RadarOnvifTest.Envelope($"<GetDeviceInformation xmlns=\"{RadarOnvifTest.DeviceNamespace}\"/>"), Encoding.UTF8);
                content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/soap+xml; charset=utf-8");
                var response = await client.PostAsync($"http://127.0.0.1:{port}/onvif/device_service", content);
                if (response.StatusCode == HttpStatusCode.OK) return;
            }
            catch (HttpRequestException) { }
            catch (InvalidOperationException) { }
            await Task.Delay(50);
        }
        Assert.Fail("The radar did not come back after SystemReboot.");
    }
}

public class RadarProfileMDiscoveryTests(RadarDiscoverySimFactory factory) : IClassFixture<RadarDiscoverySimFactory>, IAsyncLifetime
{
    private static readonly XNamespace Disc = "http://schemas.xmlsoap.org/ws/2005/04/discovery";
    private const string RadarId = RadarProfileMSupport.RadarId;

    public async Task InitializeAsync()
    {
        _ = factory.Services;
        await RadarProfileMSupport.ResetRadarAsync(factory);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task NonDiscoverableRadar_StopsAnsweringProbes_UntilDiscoverableAgain()
    {
        Assert.NotEmpty(await RadarProbeMatchesAsync());

        await RadarOnvifTest.PostXmlAsync(factory, RadarId,
            $"<SetDiscoveryMode xmlns=\"{RadarOnvifTest.DeviceNamespace}\"><DiscoveryMode>NonDiscoverable</DiscoveryMode></SetDiscoveryMode>");
        var mode = await RadarOnvifTest.PostXmlAsync(factory, RadarId,
            $"<GetDiscoveryMode xmlns=\"{RadarOnvifTest.DeviceNamespace}\"/>");
        Assert.Equal("NonDiscoverable", RadarOnvifTest.ResponseBody(mode).Value);
        Assert.Empty(await RadarProbeMatchesAsync());

        await RadarOnvifTest.PostXmlAsync(factory, RadarId,
            $"<SetDiscoveryMode xmlns=\"{RadarOnvifTest.DeviceNamespace}\"><DiscoveryMode>Discoverable</DiscoveryMode></SetDiscoveryMode>");
        Assert.NotEmpty(await RadarProbeMatchesAsync());
    }

    private const string CourtScope = "onvif://www.onvif.org/location/court";

    [Fact]
    public async Task ProbeByProfileMScope_FindsTheRadar()
    {
        Assert.NotEmpty(await ProbeMatchesAsync(DeviceIdentity.ProfileMScope));
    }

    [Fact]
    public async Task ProbeByConfiguredScope_FollowsSetAddAndRemoveScopes()
    {
        try
        {
            await RadarOnvifTest.PostXmlAsync(factory, RadarId,
                $"<SetScopes xmlns=\"{RadarOnvifTest.DeviceNamespace}\"><Scopes>{CourtScope}</Scopes></SetScopes>");
            Assert.NotEmpty(await ProbeMatchesAsync(CourtScope));
            await RadarOnvifTest.PostXmlAsync(factory, RadarId,
                $"<RemoveScopes xmlns=\"{RadarOnvifTest.DeviceNamespace}\"><ScopeItem>{CourtScope}</ScopeItem></RemoveScopes>");
            Assert.Empty(await ProbeMatchesAsync(CourtScope));
        }
        finally
        {
            await RadarProfileMSupport.ResetRadarAsync(factory);
        }
    }

    private async Task<List<XElement>> ProbeMatchesAsync(string scope)
    {
        var probe = "<s:Envelope xmlns:s=\"http://www.w3.org/2003/05/soap-envelope\" xmlns:a=\"http://schemas.xmlsoap.org/ws/2004/08/addressing\" " +
                    $"xmlns:d=\"{Disc}\"><s:Header><a:MessageID>urn:uuid:{Guid.NewGuid()}</a:MessageID>" +
                    "<a:Action>http://schemas.xmlsoap.org/ws/2005/04/discovery/Probe</a:Action></s:Header>" +
                    $"<s:Body><d:Probe><d:Scopes>{scope}</d:Scopes></d:Probe></s:Body></s:Envelope>";
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await client.SendAsync(Encoding.UTF8.GetBytes(probe), new IPEndPoint(IPAddress.Loopback, factory.Port));
        var matches = new List<XElement>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            while (true)
            {
                var reply = await client.ReceiveAsync(timeout.Token);
                matches.AddRange(XDocument.Parse(Encoding.UTF8.GetString(reply.Buffer)).Descendants(Disc + "ProbeMatch"));
            }
        }
        catch (OperationCanceledException) { }
        return matches.Where(m => m.Element(Disc + "XAddrs")!.Value.Contains(
            $":{RadarOnvifTest.PortOf(factory)}/onvif/device_service")).ToList();
    }

    private async Task<List<XElement>> RadarProbeMatchesAsync()
    {
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        string probe =
            "<s:Envelope xmlns:s=\"http://www.w3.org/2003/05/soap-envelope\" xmlns:a=\"http://schemas.xmlsoap.org/ws/2004/08/addressing\" " +
            $"xmlns:d=\"{Disc}\"><s:Header><a:MessageID>urn:uuid:{Guid.NewGuid()}</a:MessageID>" +
            "<a:Action>http://schemas.xmlsoap.org/ws/2005/04/discovery/Probe</a:Action></s:Header>" +
            "<s:Body><d:Probe /></s:Body></s:Envelope>";
        await client.SendAsync(Encoding.UTF8.GetBytes(probe), new IPEndPoint(IPAddress.Loopback, factory.Port));
        var matches = new List<XElement>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            while (true)
            {
                var reply = await client.ReceiveAsync(timeout.Token);
                matches.AddRange(XDocument.Parse(Encoding.UTF8.GetString(reply.Buffer)).Descendants(Disc + "ProbeMatch"));
            }
        }
        catch (OperationCanceledException) { }
        return matches.Where(m => m.Element(Disc + "XAddrs")!.Value.Contains(
            $":{RadarOnvifTest.PortOf(factory)}/onvif/device_service")).ToList();
    }
}
