using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using OnvifSim.Onvif;
using OnvifSim.Streaming;
using OnvifSim.World;
using StbImageSharp;

namespace OnvifSim.Tests;

// Media2 on a multi-stream radar: profiles and configuration tokens follow the model streams, encoder
// settings are readable/settable in both directions, H.264 is hidden without ffmpeg, and no camera-only
// capability is advertised.
public class RadarMedia2Tests(H264SimFactory factory) : IClassFixture<H264SimFactory>, IAsyncLifetime
{
    private const string RadarId = "radar-media2";
    private const string MainPath = "radar-media2/main";
    private const string H264Path = "radar-media2/h264";
    private const int MainWidth = 640;
    private const int MainHeight = 360;
    private const int H264Width = 320;
    private const int H264Height = 240;

    private WorldStore Store => factory.Services.GetRequiredService<WorldStore>();
    private OnvifHost Onvif => factory.Services.GetRequiredService<OnvifHost>();

    public async Task InitializeAsync()
    {
        Store.Update(w =>
        {
            w.Radars.RemoveAll(r => r.Id == RadarId);
            w.Radars.Add(new RadarModel
            {
                Id = RadarId,
                Streams =
                [
                    new StreamModel
                    {
                        Token = "Profile_1", Name = "Main", Codec = StreamCodec.Jpeg, Path = MainPath,
                        Video = new VideoModel { Width = MainWidth, Height = MainHeight, Fps = 5, Quality = 70 },
                    },
                    new StreamModel
                    {
                        Token = "Profile_2", Name = "H.264", Codec = StreamCodec.H264, Path = H264Path,
                        H264 = new H264Model { Width = H264Width, Height = H264Height, Fps = 10, BitrateKbps = 256, GovLength = 5 },
                    },
                ],
            });
        });
        await RadarOnvifTest.WaitForPortAsync(factory, RadarId);
    }

    public async Task DisposeAsync()
    {
        Store.Update(w => w.Radars.RemoveAll(r => r.Id == RadarId));
        await Task.Delay(50);
    }

    private Task<HttpResponseMessage> PostMedia2Raw(string body) =>
        RadarOnvifTest.PostAsync(factory, RadarId, body, path: "media2_service");

    private Task<XDocument> PostMedia2(string body) =>
        RadarOnvifTest.PostXmlAsync(factory, RadarId, body, path: "media2_service");

    private static string Media2(string body) => body;

    private static IEnumerable<XElement> Local(XElement root, string name) =>
        root.Descendants().Where(e => e.Name.LocalName == name);

    [Fact]
    public async Task Media2Profiles_AndConfigurationTokens_FollowTheRadarStreamList()
    {
        var document = await PostMedia2(Media2(@"<GetProfiles xmlns=""http://www.onvif.org/ver20/media/wsdl""><Type>All</Type></GetProfiles>"));
        var profiles = Local(RadarOnvifTest.ResponseBody(document), "Profiles").ToList();
        Assert.Equal(["Profile_1", "Profile_2"], profiles.Select(p => p.Attribute("token")!.Value));
        Assert.Equal(["Main", "H.264"], profiles.Select(p => p.Elements().Single(e => e.Name.LocalName == "Name").Value));

        var first = profiles[0];
        var second = profiles[1];
        Assert.Equal("VideoSourceConfig_1", Local(first, "VideoSource").Single().Attribute("token")!.Value);
        Assert.Equal("VideoEncoder_1", Local(first, "VideoEncoder").Single().Attribute("token")!.Value);
        Assert.Equal("JPEG", Local(first, "VideoEncoder").Single().Elements().Single(e => e.Name.LocalName == "Encoding").Value);
        Assert.Equal("Metadata_1", Local(first, "Metadata").Single().Attribute("token")!.Value);
        Assert.Equal("VideoAnalytics_1", Local(first, "Analytics").Single(e => e.Attribute("token") != null).Attribute("token")!.Value);
        Assert.Equal("VideoEncoder_2", Local(second, "VideoEncoder").Single().Attribute("token")!.Value);
        Assert.Equal("H264", Local(second, "VideoEncoder").Single().Elements().Single(e => e.Name.LocalName == "Encoding").Value);
        Assert.Equal("Metadata_2", Local(second, "Metadata").Single().Attribute("token")!.Value);
        Assert.Equal("VideoAnalytics_2", Local(second, "Analytics").Single(e => e.Attribute("token") != null).Attribute("token")!.Value);
        Assert.Null(Local(RadarOnvifTest.ResponseBody(document), "PTZ").FirstOrDefault());
        Assert.Null(Local(RadarOnvifTest.ResponseBody(document), "Imaging").FirstOrDefault());

        // Configurations and options describe the stream's actual settings and valid ranges.
        var encoders = await PostMedia2(Media2(@"<GetVideoEncoderConfigurations xmlns=""http://www.onvif.org/ver20/media/wsdl""/>"));
        var configs = Local(RadarOnvifTest.ResponseBody(encoders), "Configurations").ToList();
        Assert.Equal(["VideoEncoder_1", "VideoEncoder_2"], configs.Select(c => c.Attribute("token")!.Value));
        Assert.Equal(($"{MainWidth}", $"{MainHeight}", "5"),
            (Local(configs[0], "Width").First().Value, Local(configs[0], "Height").First().Value,
                Local(configs[0], "FrameRateLimit").First().Value));
        Assert.Equal("256", Local(configs[1], "BitrateLimit").First().Value);
        Assert.Equal("5", configs[1].Attribute("GovLength")!.Value);

        var jpegOptions = await PostMedia2(Media2(
            @"<GetVideoEncoderConfigurationOptions xmlns=""http://www.onvif.org/ver20/media/wsdl"">" +
            @"<ConfigurationToken>VideoEncoder_1</ConfigurationToken></GetVideoEncoderConfigurationOptions>"));
        var jpeg = Local(RadarOnvifTest.ResponseBody(jpegOptions), "Options").Single();
        Assert.Equal("JPEG", jpeg.Elements().Single(e => e.Name.LocalName == "Encoding").Value);
        var resolutions = Local(jpeg, "ResolutionsAvailable").Select(r =>
            (Local(r, "Width").First().Value, Local(r, "Height").First().Value)).ToList();
        // The current resolution comes first, and the standard sizes remain valid choices.
        Assert.Equal(($"{MainWidth}", $"{MainHeight}"), resolutions[0]);
        Assert.Contains(("1280", "720"), resolutions);
        Assert.NotEmpty(jpeg.Attribute("FrameRatesSupported")!.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries));

        var h264Options = await PostMedia2(Media2(
            @"<GetVideoEncoderConfigurationOptions xmlns=""http://www.onvif.org/ver20/media/wsdl"">" +
            @"<ConfigurationToken>VideoEncoder_2</ConfigurationToken></GetVideoEncoderConfigurationOptions>"));
        var h264 = Local(RadarOnvifTest.ResponseBody(h264Options), "Options").Single();
        Assert.Equal("H264", h264.Elements().Single(e => e.Name.LocalName == "Encoding").Value);
        Assert.Equal(("64", "16384"),
            (Local(h264, "BitrateRange").Single().Elements().First(e => e.Name.LocalName == "Min").Value,
                Local(h264, "BitrateRange").Single().Elements().First(e => e.Name.LocalName == "Max").Value));
        Assert.Equal("1 300", h264.Attribute("GovLengthRange")!.Value);
        Assert.Equal("Baseline", h264.Attribute("ProfilesSupported")!.Value);
    }

    [Fact]
    public async Task StreamUris_PointAtEachStreamsRtspPath_AndRtspOverHttpUsesThatPathToo()
    {
        foreach (var (profile, path) in new[] { ("Profile_1", MainPath), ("Profile_2", H264Path) })
        {
            var rtsp = await PostMedia2(Media2(
                @"<GetStreamUri xmlns=""http://www.onvif.org/ver20/media/wsdl"">" +
                $"<Protocol>RtspUnicast</Protocol><ProfileToken>{profile}</ProfileToken></GetStreamUri>"));
            var uri = Local(RadarOnvifTest.ResponseBody(rtsp), "Uri").Single().Value;
            int rtspPort = factory.Services.GetRequiredService<OnvifSim.Rtsp.RtspServer>().Port;
            Assert.Equal($"rtsp://127.0.0.1:{rtspPort}/{path}", uri);
        }
        var overHttp = await PostMedia2(Media2(
            @"<GetStreamUri xmlns=""http://www.onvif.org/ver20/media/wsdl"">" +
            "<Protocol>RtspOverHttp</Protocol><ProfileToken>Profile_2</ProfileToken></GetStreamUri>"));
        Assert.Equal($"http://127.0.0.1:{RadarOnvifTest.PortOf(factory, RadarId)}/{H264Path}",
            Local(RadarOnvifTest.ResponseBody(overHttp), "Uri").Single().Value);
    }

    [Fact]
    public async Task SetVideoEncoderConfiguration_ChangesTheModelAndIsVisibleThroughMedia2AndTheApi()
    {
        using var client = factory.CreateClient();
        // JPEG settings: resolution, frame rate and quality.
        var setJpeg = await PostMedia2Raw(
            @"<SetVideoEncoderConfiguration xmlns=""http://www.onvif.org/ver20/media/wsdl"" xmlns:tt=""http://www.onvif.org/ver10/schema"">" +
            @"<Configuration token=""VideoEncoder_1""><tt:Name>VideoEncoder</tt:Name><tt:UseCount>1</tt:UseCount><tt:Encoding>JPEG</tt:Encoding>" +
            "<tt:Resolution><tt:Width>1280</tt:Width><tt:Height>720</tt:Height></tt:Resolution>" +
            "<tt:RateControl><tt:FrameRateLimit>15</tt:FrameRateLimit><tt:BitrateLimit>1000</tt:BitrateLimit></tt:RateControl>" +
            "<tt:Quality>55</tt:Quality></Configuration></SetVideoEncoderConfiguration>");
        Assert.Equal(HttpStatusCode.OK, setJpeg.StatusCode);
        var video = Store.Current.Radars.Single(r => r.Id == RadarId).Streams!.Single(s => s.Token == "Profile_1").Video!;
        Assert.Equal((1280, 720, 15, 55), (video.Width, video.Height, video.Fps, video.Quality));

        // H.264 settings: resolution and bitrate, with GOV length as an attribute.
        var setH264 = await PostMedia2Raw(
            @"<SetVideoEncoderConfiguration xmlns=""http://www.onvif.org/ver20/media/wsdl"" xmlns:tt=""http://www.onvif.org/ver10/schema"">" +
            @"<Configuration token=""VideoEncoder_2"" GovLength=""8""><tt:Name>VideoEncoderH264</tt:Name><tt:UseCount>1</tt:UseCount><tt:Encoding>H264</tt:Encoding>" +
            "<tt:Resolution><tt:Width>640</tt:Width><tt:Height>360</tt:Height></tt:Resolution>" +
            "<tt:RateControl><tt:FrameRateLimit>12</tt:FrameRateLimit><tt:BitrateLimit>2048</tt:BitrateLimit></tt:RateControl>" +
            "</Configuration></SetVideoEncoderConfiguration>");
        Assert.Equal(HttpStatusCode.OK, setH264.StatusCode);
        var h264 = Store.Current.Radars.Single(r => r.Id == RadarId).Streams!.Single(s => s.Token == "Profile_2").H264!;
        Assert.Equal((640, 360, 12, 2048, 8), (h264.Width, h264.Height, h264.Fps, h264.BitrateKbps, h264.GovLength));

        // Reading back over Media2 sees the model values written by ONVIF.
        var configs = await PostMedia2(Media2(@"<GetVideoEncoderConfigurations xmlns=""http://www.onvif.org/ver20/media/wsdl""/>"));
        var read = Local(RadarOnvifTest.ResponseBody(configs), "Configurations").ToList();
        Assert.Equal("1280", Local(read[0], "Width").First().Value);
        Assert.Equal("55", Local(read[0], "Quality").First().Value);
        Assert.Equal("2048", Local(read[1], "BitrateLimit").First().Value);

        // The editor API sees the same model, and an API change shows up over ONVIF.
        var world = (await client.GetFromJsonAsync<WorldModel>("/api/world", WorldStore.Json))!;
        var radar = world.Radars.Single(r => r.Id == RadarId);
        radar.Streams!.Single(s => s.Token == "Profile_1").Video!.Quality = 33;
        radar.Streams!.Single(s => s.Token == "Profile_1").Video!.Width = 320;
        radar.Streams!.Single(s => s.Token == "Profile_1").Video!.Height = 240;
        var put = await client.PutAsync($"/api/radars/{RadarId}",
            JsonContent.Create(new { radar.Name, radar.Streams, radar.Users }, options: WorldStore.Json));
        Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);
        var reread = await PostMedia2(Media2(@"<GetVideoEncoderConfigurations xmlns=""http://www.onvif.org/ver20/media/wsdl"">" +
                                              @"<ConfigurationToken>VideoEncoder_1</ConfigurationToken></GetVideoEncoderConfigurations>"));
        var first = Local(RadarOnvifTest.ResponseBody(reread), "Configurations").Single();
        Assert.Equal(("320", "240", "33"), (Local(first, "Width").First().Value, Local(first, "Height").First().Value,
            Local(first, "Quality").First().Value));

        // Out-of-range and wrong-encoding values are refused with ConfigModify and change nothing.
        var badResolution = await PostMedia2Raw(
            @"<SetVideoEncoderConfiguration xmlns=""http://www.onvif.org/ver20/media/wsdl"" xmlns:tt=""http://www.onvif.org/ver10/schema"">" +
            @"<Configuration token=""VideoEncoder_1""><tt:Name>VideoEncoder</tt:Name><tt:UseCount>1</tt:UseCount><tt:Encoding>JPEG</tt:Encoding>" +
            "<tt:Resolution><tt:Width>1000</tt:Width><tt:Height>500</tt:Height></tt:Resolution>" +
            "<tt:RateControl><tt:FrameRateLimit>15</tt:FrameRateLimit><tt:BitrateLimit>1000</tt:BitrateLimit></tt:RateControl>" +
            "<tt:Quality>55</tt:Quality></Configuration></SetVideoEncoderConfiguration>");
        Assert.Equal(HttpStatusCode.BadRequest, badResolution.StatusCode);
        Assert.Contains(await RadarOnvifTest.SubcodesAsync(badResolution), code => code.EndsWith("ConfigModify", StringComparison.Ordinal));
        var badEncoding = await PostMedia2Raw(
            @"<SetVideoEncoderConfiguration xmlns=""http://www.onvif.org/ver20/media/wsdl"" xmlns:tt=""http://www.onvif.org/ver10/schema"">" +
            @"<Configuration token=""VideoEncoder_2""><tt:Name>VideoEncoderH264</tt:Name><tt:UseCount>1</tt:UseCount><tt:Encoding>JPEG</tt:Encoding>" +
            "<tt:Resolution><tt:Width>640</tt:Width><tt:Height>360</tt:Height></tt:Resolution>" +
            "<tt:RateControl><tt:FrameRateLimit>12</tt:FrameRateLimit><tt:BitrateLimit>2048</tt:BitrateLimit></tt:RateControl>" +
            "</Configuration></SetVideoEncoderConfiguration>");
        Assert.Equal(HttpStatusCode.BadRequest, badEncoding.StatusCode);
        Assert.Contains(await RadarOnvifTest.SubcodesAsync(badEncoding), code => code.EndsWith("ConfigModify", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LegacyRadar_SettingEncoderMaterializesStreams_AndKeepsProfileMSettings()
    {
        Store.Update(w =>
        {
            var radar = w.Radars.Single(r => r.Id == RadarId);
            radar.Streams = null;
            radar.ProfileName = "Legacy custom";
            radar.ProfileConfigurations = ["VideoSource", "VideoEncoder", "Metadata"];
        });
        var profiles = await PostMedia2(Media2(@"<GetProfiles xmlns=""http://www.onvif.org/ver20/media/wsdl""><Type>All</Type></GetProfiles>"));
        var profile = Local(RadarOnvifTest.ResponseBody(profiles), "Profiles").Single();
        Assert.Equal("Legacy custom", profile.Elements().Single(e => e.Name.LocalName == "Name").Value);
        Assert.Null(Local(profile, "Analytics").FirstOrDefault(e => e.Attribute("token") != null));

        var response = await PostMedia2Raw(
            @"<SetVideoEncoderConfiguration xmlns=""http://www.onvif.org/ver20/media/wsdl"" xmlns:tt=""http://www.onvif.org/ver10/schema"">" +
            @"<Configuration token=""VideoEncoder_1""><tt:Name>VideoEncoder</tt:Name><tt:UseCount>1</tt:UseCount><tt:Encoding>JPEG</tt:Encoding>" +
            "<tt:Resolution><tt:Width>640</tt:Width><tt:Height>360</tt:Height></tt:Resolution>" +
            "<tt:RateControl><tt:FrameRateLimit>7</tt:FrameRateLimit><tt:BitrateLimit>1000</tt:BitrateLimit></tt:RateControl>" +
            "<tt:Quality>60</tt:Quality></Configuration></SetVideoEncoderConfiguration>");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var radar = Store.Current.Radars.Single(r => r.Id == RadarId);
        var stream = Assert.Single(radar.Streams!);
        Assert.Equal(("Profile_1", "Radar View", RadarId, 640, 360, 7, 60),
            (stream.Token, stream.Name, stream.Path, stream.Video!.Width, stream.Video.Height, stream.Video.Fps, stream.Video.Quality));
        Assert.Equal("Legacy custom", radar.ProfileName);
        Assert.Equal(["VideoSource", "VideoEncoder", "Metadata"], radar.ProfileConfigurations);
    }

    [Fact]
    public async Task Media2Capabilities_DoNotAdvertiseCameraOnlyFeatures()
    {
        var services = await RadarOnvifTest.PostXmlAsync(factory, RadarId,
            $"<GetServices xmlns=\"{RadarOnvifTest.DeviceNamespace}\"><IncludeCapability>false</IncludeCapability></GetServices>");
        var namespaces = Local(services.Root!, "Service")
            .Select(s => s.Elements().Single(e => e.Name.LocalName == "Namespace").Value).ToList();
        Assert.DoesNotContain("http://www.onvif.org/ver20/imaging/wsdl", namespaces);
        Assert.DoesNotContain("http://www.onvif.org/ver20/ptz/wsdl", namespaces);
        Assert.DoesNotContain(RadarOnvifTest.Media1Namespace, namespaces);

        var caps = await PostMedia2(Media2(@"<GetServiceCapabilities xmlns=""http://www.onvif.org/ver20/media/wsdl""/>"));
        var body = RadarOnvifTest.ResponseBody(caps);
        var profileCaps = Local(body, "ProfileCapabilities").Single();
        Assert.Equal("2", profileCaps.Attribute("MaximumNumberOfProfiles")!.Value);
        Assert.Equal("false", Local(body, "StreamingCapabilities").Single().Attribute("RTPMulticast")!.Value);
        var capabilitiesElement = Local(body, "Capabilities").Single();
        Assert.Equal("false", capabilitiesElement.Attribute("OSD")!.Value);
        Assert.Equal("false", capabilitiesElement.Attribute("Rotation")!.Value);
        Assert.DoesNotContain(Local(body, "ConfigurationSet").SelectMany(e => e.Elements()), e => e.Name.LocalName == "PTZ");
    }
}

// A radar with an H.264 stream when no ffmpeg is available: that profile and its encoder are hidden
// from Media2 and RTSP, while the JPEG stream keeps working.
public class RadarMedia2WithoutH264Tests(SimFactory factory) : IClassFixture<SimFactory>, IAsyncLifetime
{
    private const string RadarId = "radar-media2-no-h264";

    private WorldStore Store => factory.Services.GetRequiredService<WorldStore>();
    private OnvifHost Onvif => factory.Services.GetRequiredService<OnvifHost>();

    public async Task InitializeAsync()
    {
        Store.Update(w =>
        {
            w.Radars.RemoveAll(r => r.Id == RadarId);
            w.Radars.Add(new RadarModel
            {
                Id = RadarId,
                Streams =
                [
                    new StreamModel
                    {
                        Token = "Profile_1", Name = "JPEG", Codec = StreamCodec.Jpeg, Path = $"{RadarId}/main",
                        Video = new VideoModel { Width = 640, Height = 360, Fps = 10, Quality = 70 },
                    },
                    new StreamModel
                    {
                        Token = "Profile_2", Name = "H.264", Codec = StreamCodec.H264, Path = $"{RadarId}/h264",
                        H264 = new H264Model { Width = 320, Height = 240, Fps = 10, BitrateKbps = 256, GovLength = 5 },
                    },
                ],
            });
        });
        await RadarOnvifTest.WaitForPortAsync(factory, RadarId);
    }

    public async Task DisposeAsync()
    {
        Store.Update(w => w.Radars.RemoveAll(r => r.Id == RadarId));
        await Task.Delay(50);
    }

    private Task<HttpResponseMessage> PostMedia2Raw(string body) =>
        RadarOnvifTest.PostAsync(factory, RadarId, body, path: "media2_service");

    private Task<XDocument> PostMedia2(string body) =>
        RadarOnvifTest.PostXmlAsync(factory, RadarId, body, path: "media2_service");

    private static IEnumerable<XElement> Local(XElement root, string name) =>
        root.Descendants().Where(e => e.Name.LocalName == name);

    [Fact]
    public async Task HiddenH264Profile_IsNotOfferedOrSettable_WhileJpegIs()
    {
        var profiles = await PostMedia2(@"<GetProfiles xmlns=""http://www.onvif.org/ver20/media/wsdl""><Type>All</Type></GetProfiles>");
        var offered = Local(RadarOnvifTest.ResponseBody(profiles), "Profiles").ToList();
        Assert.Equal(["Profile_1"], offered.Select(p => p.Attribute("token")!.Value));

        var hiddenProfile = await PostMedia2Raw(
            @"<GetStreamUri xmlns=""http://www.onvif.org/ver20/media/wsdl""><Protocol>RtspUnicast</Protocol><ProfileToken>Profile_2</ProfileToken></GetStreamUri>");
        Assert.Equal(HttpStatusCode.BadRequest, hiddenProfile.StatusCode);
        Assert.Contains(await RadarOnvifTest.SubcodesAsync(hiddenProfile), code => code.EndsWith("NoProfile", StringComparison.Ordinal));

        var configs = await PostMedia2(@"<GetVideoEncoderConfigurations xmlns=""http://www.onvif.org/ver20/media/wsdl""/>");
        Assert.Equal(["VideoEncoder_1"], Local(RadarOnvifTest.ResponseBody(configs), "Configurations").Select(c => c.Attribute("token")!.Value));

        var hiddenEncoder = await PostMedia2Raw(
            @"<SetVideoEncoderConfiguration xmlns=""http://www.onvif.org/ver20/media/wsdl"" xmlns:tt=""http://www.onvif.org/ver10/schema"">" +
            @"<Configuration token=""VideoEncoder_2""><tt:Name>VideoEncoderH264</tt:Name><tt:UseCount>1</tt:UseCount><tt:Encoding>H264</tt:Encoding>" +
            "<tt:Resolution><tt:Width>320</tt:Width><tt:Height>240</tt:Height></tt:Resolution>" +
            "<tt:RateControl><tt:FrameRateLimit>10</tt:FrameRateLimit><tt:BitrateLimit>256</tt:BitrateLimit></tt:RateControl>" +
            "</Configuration></SetVideoEncoderConfiguration>");
        Assert.Equal(HttpStatusCode.BadRequest, hiddenEncoder.StatusCode);
        Assert.Contains(await RadarOnvifTest.SubcodesAsync(hiddenEncoder), code => code.EndsWith("NoConfig", StringComparison.Ordinal));

        // RTSP still serves the JPEG stream and hides the H.264 path.
        int port = factory.Services.GetRequiredService<RtspEndpoints>().PortOf(RadarId)!.Value;
        await using var rtsp = await RtspTestClient.ConnectAsync(port);
        Assert.Equal(200, (await rtsp.RequestAsync("DESCRIBE", RtspTestClient.Url(port, $"{RadarId}/main"))).Status);
        Assert.Equal(404, (await rtsp.RequestAsync("DESCRIBE", RtspTestClient.Url(port, $"{RadarId}/h264"))).Status);
    }
}

// Profile M settings, metadata configuration and analytics modules are stored per profile; the old
// radar fields remain the settings of Profile_1, and an old editor update does not erase the new
// per-profile section.
public class RadarProfileMProfilesTests(SimFactory factory) : IClassFixture<SimFactory>, IAsyncLifetime
{
    private const string RadarId = "radar-profile-m-profiles";
    private const string FirstPath = "radar-profile-m-profiles/first";
    private const string SecondPath = "radar-profile-m-profiles/second";

    private WorldStore Store => factory.Services.GetRequiredService<WorldStore>();
    private OnvifHost Onvif => factory.Services.GetRequiredService<OnvifHost>();

    public async Task InitializeAsync()
    {
        Store.Update(w =>
        {
            w.Objects = [];
            w.Roads = [];
            w.Walkers = [new WalkerModel { Id = "w1", Route = [new GroundPoint(0, 0)], Speed = 0 }];
            w.Vehicles = [];
            w.Aircraft = [];
            w.Cameras.Clear();
            w.Wires.Clear();
            w.Radars.RemoveAll(r => r.Id == RadarId);
            w.Radars.Add(new RadarModel
            {
                Id = RadarId,
                Streams =
                [
                    new StreamModel
                    {
                        Token = "Profile_1", Name = "Main", Codec = StreamCodec.Jpeg, Path = FirstPath,
                        Video = new VideoModel { Width = 640, Height = 360, Fps = 10, Quality = 70 },
                    },
                    new StreamModel
                    {
                        Token = "Profile_2", Name = "Second", Codec = StreamCodec.Jpeg, Path = SecondPath,
                        Video = new VideoModel { Width = 320, Height = 240, Fps = 5, Quality = 80 },
                    },
                ],
            });
        });
        await RadarOnvifTest.WaitForPortAsync(factory, RadarId);
    }

    public async Task DisposeAsync()
    {
        Store.Update(w => w.Radars.RemoveAll(r => r.Id == RadarId));
        await Task.Delay(50);
    }

    private Task<HttpResponseMessage> PostMedia2Raw(string body) =>
        RadarOnvifTest.PostAsync(factory, RadarId, body, path: "media2_service");

    private Task<XDocument> PostMedia2(string body) =>
        RadarOnvifTest.PostXmlAsync(factory, RadarId, body, path: "media2_service");

    private Task<XDocument> PostAnalytics(string body) =>
        RadarOnvifTest.PostXmlAsync(factory, RadarId, body, path: "analytics_service");

    private static IEnumerable<XElement> Local(XElement root, string name) =>
        root.Descendants().Where(e => e.Name.LocalName == name);

    [Fact]
    public async Task RenameAndConfigurationComposition_ApplyToTheNamedProfileOnly()
    {
        var rename = await PostMedia2(
            @"<AddConfiguration xmlns=""http://www.onvif.org/ver20/media/wsdl"">" +
            "<ProfileToken>Profile_2</ProfileToken><Name>Second renamed</Name>" +
            "<Configuration><Type>Metadata</Type><Token>Metadata_2</Token></Configuration></AddConfiguration>");
        Assert.NotNull(rename);
        var profiles = await PostMedia2(@"<GetProfiles xmlns=""http://www.onvif.org/ver20/media/wsdl""><Type>All</Type></GetProfiles>");
        var list = Local(RadarOnvifTest.ResponseBody(profiles), "Profiles").ToList();
        Assert.Equal("Main", list[0].Elements().Single(e => e.Name.LocalName == "Name").Value);
        Assert.Equal("Second renamed", list[1].Elements().Single(e => e.Name.LocalName == "Name").Value);
        var stored = Store.Current.Radars.Single(r => r.Id == RadarId);
        Assert.Equal("Second renamed", stored.ProfileSettings!["Profile_2"].Name);
        Assert.Null(stored.ProfileName);

        // Remove Metadata from Profile_2 only: its RTSP stream loses track2, Profile_1 keeps it.
        var remove = await PostMedia2(
            @"<RemoveConfiguration xmlns=""http://www.onvif.org/ver20/media/wsdl"">" +
            "<ProfileToken>Profile_2</ProfileToken><Configuration><Type>Metadata</Type><Token>Metadata_2</Token></Configuration></RemoveConfiguration>");
        Assert.NotNull(remove);
        var afterRemove = await PostMedia2(@"<GetProfiles xmlns=""http://www.onvif.org/ver20/media/wsdl""><Type>Metadata</Type></GetProfiles>");
        var afterList = Local(RadarOnvifTest.ResponseBody(afterRemove), "Profiles").ToList();
        Assert.NotNull(Local(afterList[0], "Metadata").FirstOrDefault());
        Assert.Null(Local(afterList[1], "Metadata").FirstOrDefault());
        var secondWithout = await PostMedia2(
            @"<GetMetadataConfigurations xmlns=""http://www.onvif.org/ver20/media/wsdl"">" +
            "<ProfileToken>Profile_2</ProfileToken></GetMetadataConfigurations>");
        Assert.Empty(Local(RadarOnvifTest.ResponseBody(secondWithout), "Configurations"));
        var firstStill = await PostMedia2(
            @"<GetMetadataConfigurations xmlns=""http://www.onvif.org/ver20/media/wsdl"">" +
            "<ProfileToken>Profile_1</ProfileToken></GetMetadataConfigurations>");
        var firstConfig = Local(RadarOnvifTest.ResponseBody(firstStill), "Configurations").Single();
        Assert.Equal("Metadata_1", firstConfig.Attribute("token")!.Value);

        int port = factory.Services.GetRequiredService<RtspEndpoints>().PortOf(RadarId)!.Value;
        await using var rtsp = await RtspTestClient.ConnectAsync(port);
        Assert.Contains(RadarTestSupport.MetadataTrack, (await rtsp.RequestAsync("DESCRIBE", RtspTestClient.Url(port, FirstPath))).Body);
        Assert.DoesNotContain(RadarTestSupport.MetadataTrack, (await rtsp.RequestAsync("DESCRIBE", RtspTestClient.Url(port, SecondPath))).Body);

        // Wrong token for the second profile is refused.
        var wrong = await PostMedia2Raw(
            @"<GetStreamUri xmlns=""http://www.onvif.org/ver20/media/wsdl""><Protocol>RtspUnicast</Protocol><ProfileToken>Profile_2</ProfileToken></GetStreamUri>");
        Assert.Equal(HttpStatusCode.OK, wrong.StatusCode); // VideoSource + VideoEncoder still configure it
        var missingProfile = await PostMedia2Raw(
            @"<GetProfiles xmlns=""http://www.onvif.org/ver20/media/wsdl""><Type>All</Type><Token>Profile_9</Token></GetProfiles>");
        Assert.Equal(HttpStatusCode.BadRequest, missingProfile.StatusCode);
        Assert.Contains(await RadarOnvifTest.SubcodesAsync(missingProfile), code => code.EndsWith("NoProfile", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MetadataConfiguration_AndAnalyticsModule_AreStoredPerProfile()
    {
        // Metadata_2 changes only Profile_2; Profile_1 keeps the defaults.
        var set = await PostMedia2(
            @"<SetMetadataConfiguration xmlns=""http://www.onvif.org/ver20/media/wsdl"" xmlns:tt=""http://www.onvif.org/ver10/schema"">" +
            "<Configuration token=\"Metadata_2\"><tt:Name>Metadata second</tt:Name><tt:UseCount>1</tt:UseCount>" +
            "<tt:Analytics>true</tt:Analytics></Configuration></SetMetadataConfiguration>");
        Assert.NotNull(set);
        var second = await PostMedia2(@"<GetMetadataConfigurations xmlns=""http://www.onvif.org/ver20/media/wsdl"">" +
                                       "<ConfigurationToken>Metadata_2</ConfigurationToken></GetMetadataConfigurations>");
        var secondConfig = Local(RadarOnvifTest.ResponseBody(second), "Configurations").Single();
        Assert.Equal("Metadata_2", secondConfig.Attribute("token")!.Value);
        Assert.Equal("Metadata second", secondConfig.Elements().Single(e => e.Name.LocalName == "Name").Value);
        var first = await PostMedia2(@"<GetMetadataConfigurations xmlns=""http://www.onvif.org/ver20/media/wsdl"">" +
                                      "<ProfileToken>Profile_1</ProfileToken></GetMetadataConfigurations>");
        Assert.Equal("Metadata", Local(RadarOnvifTest.ResponseBody(first), "Configurations").Single()
            .Elements().Single(e => e.Name.LocalName == "Name").Value);
        Assert.Equal("Metadata second", Store.Current.Radars.Single(r => r.Id == RadarId).ProfileSettings!["Profile_2"].Metadata!.Name);

        // Analytics module on VideoAnalytics_2 exists only on Profile_2.
        var create = await PostAnalytics(
            @"<CreateAnalyticsModules xmlns=""http://www.onvif.org/ver20/analytics/wsdl"" xmlns:ons=""urn:onvifsim"" xmlns:tt=""http://www.onvif.org/ver10/schema"">" +
            "<ConfigurationToken>VideoAnalytics_2</ConfigurationToken>" +
            @"<AnalyticsModule Name=""gt-two"" Type=""ons:GroundTruth""><tt:Parameters /></AnalyticsModule></CreateAnalyticsModules>");
        Assert.NotNull(create);
        var modulesSecond = await PostAnalytics(
            @"<GetAnalyticsModules xmlns=""http://www.onvif.org/ver20/analytics/wsdl"">" +
            "<ConfigurationToken>VideoAnalytics_2</ConfigurationToken></GetAnalyticsModules>");
        Assert.Equal("gt-two", Local(RadarOnvifTest.ResponseBody(modulesSecond), "AnalyticsModule").Single().Attribute("Name")!.Value);
        var modulesFirst = await PostAnalytics(
            @"<GetAnalyticsModules xmlns=""http://www.onvif.org/ver20/analytics/wsdl"">" +
            "<ConfigurationToken>VideoAnalytics_1</ConfigurationToken></GetAnalyticsModules>");
        Assert.Empty(Local(RadarOnvifTest.ResponseBody(modulesFirst), "AnalyticsModule"));
        var analyticsSecond = await PostMedia2(
            @"<GetAnalyticsConfigurations xmlns=""http://www.onvif.org/ver20/media/wsdl"">" +
            "<ProfileToken>Profile_2</ProfileToken></GetAnalyticsConfigurations>");
        Assert.Equal("gt-two", Local(Local(RadarOnvifTest.ResponseBody(analyticsSecond), "Configurations").Single(), "AnalyticsModule")
            .Single().Attribute("Name")!.Value);

        var delete = await PostAnalytics(
            @"<DeleteAnalyticsModules xmlns=""http://www.onvif.org/ver20/analytics/wsdl"">" +
            "<ConfigurationToken>VideoAnalytics_2</ConfigurationToken><AnalyticsModuleName>gt-two</AnalyticsModuleName></DeleteAnalyticsModules>");
        Assert.NotNull(delete);
        var stored = Store.Current.Radars.Single(r => r.Id == RadarId);
        Assert.Null(stored.ProfileSettings!["Profile_2"].AnalyticsModuleName);
        Assert.Null(stored.AnalyticsModuleName);
    }

    [Fact]
    public async Task RemovingAStream_DropsItsProfileMSettings_SoARecreatedTokenStartsFromDefaults()
    {
        using var client = factory.CreateClient();
        var setMetadata = await PostMedia2(
            @"<SetMetadataConfiguration xmlns=""http://www.onvif.org/ver20/media/wsdl"" xmlns:tt=""http://www.onvif.org/ver10/schema"">" +
            "<Configuration token=\"Metadata_2\"><tt:Name>Old metadata</tt:Name><tt:UseCount>1</tt:UseCount>" +
            "<tt:Analytics>false</tt:Analytics></Configuration></SetMetadataConfiguration>");
        Assert.NotNull(setMetadata);
        var rename = await PostMedia2(
            @"<AddConfiguration xmlns=""http://www.onvif.org/ver20/media/wsdl"">" +
            "<ProfileToken>Profile_2</ProfileToken><Name>Old second</Name></AddConfiguration>");
        Assert.NotNull(rename);
        var stored = Store.Current.Radars.Single(r => r.Id == RadarId);
        Assert.Equal("Old second", stored.ProfileSettings!["Profile_2"].Name);
        Assert.Equal("Old metadata", stored.ProfileSettings["Profile_2"].Metadata!.Name);

        // Removing Profile_2 in the editor must drop its settings, even when the editor sends the
        // stale dictionary back with the update.
        var firstStream = stored.Streams!.Single(s => s.Token == "Profile_1");
        var remove = await client.PutAsync($"/api/radars/{RadarId}", JsonContent.Create(new
        {
            name = stored.Name,
            streams = new[] { firstStream },
            profileSettings = stored.ProfileSettings,
        }, options: WorldStore.Json));
        Assert.Equal(HttpStatusCode.NoContent, remove.StatusCode);
        var removed = Store.Current.Radars.Single(r => r.Id == RadarId);
        Assert.Null(removed.ProfileSettings);

        // Adding a new stream under the same token gives it fresh defaults, not the deleted settings.
        var recreated = new StreamModel
        {
            Token = "Profile_2", Name = "Recreated", Codec = StreamCodec.Jpeg, Path = SecondPath,
            Video = new VideoModel { Width = 640, Height = 360, Fps = 5, Quality = 75 },
        };
        var add = await client.PutAsync($"/api/radars/{RadarId}", JsonContent.Create(new
        {
            name = stored.Name,
            streams = new[] { firstStream, recreated },
        }, options: WorldStore.Json));
        Assert.Equal(HttpStatusCode.NoContent, add.StatusCode);
        var restored = Store.Current.Radars.Single(r => r.Id == RadarId);
        Assert.Null(restored.ProfileSettings);

        var profiles = await PostMedia2(
            @"<GetProfiles xmlns=""http://www.onvif.org/ver20/media/wsdl""><Type>All</Type></GetProfiles>");
        var list = Local(RadarOnvifTest.ResponseBody(profiles), "Profiles").ToList();
        Assert.Equal("Recreated", list[1].Elements().Single(e => e.Name.LocalName == "Name").Value);
        var metadata = await PostMedia2(
            @"<GetMetadataConfigurations xmlns=""http://www.onvif.org/ver20/media/wsdl"">" +
            "<ProfileToken>Profile_2</ProfileToken></GetMetadataConfigurations>");
        var configuration = Local(RadarOnvifTest.ResponseBody(metadata), "Configurations").Single();
        Assert.Equal("Metadata_2", configuration.Attribute("token")!.Value);
        Assert.Equal("Metadata", configuration.Elements().Single(e => e.Name.LocalName == "Name").Value);
        Assert.Equal("true", configuration.Elements().Single(e => e.Name.LocalName == "Analytics").Value);
    }

    [Fact]
    public async Task EditorUpdate_WithoutProfileSettings_KeepsThem_AndExplicitNullClearsThem()
    {
        using var client = factory.CreateClient();
        var add = await PostMedia2(
            @"<AddConfiguration xmlns=""http://www.onvif.org/ver20/media/wsdl"">" +
            "<ProfileToken>Profile_2</ProfileToken><Name>Custom second</Name></AddConfiguration>");
        Assert.NotNull(add);
        Assert.NotNull(Store.Current.Radars.Single(r => r.Id == RadarId).ProfileSettings!["Profile_2"]);

        // An editor that does not know the field leaves it out; the per-profile settings survive.
        var oldUpdate = await client.PutAsync($"/api/radars/{RadarId}", JsonContent.Create(new
        {
            name = "Renamed radar",
            streams = Store.Current.Radars.Single(r => r.Id == RadarId).Streams,
        }, options: WorldStore.Json));
        Assert.Equal(HttpStatusCode.NoContent, oldUpdate.StatusCode);
        var stored = Store.Current.Radars.Single(r => r.Id == RadarId);
        Assert.Equal("Renamed radar", stored.Name);
        Assert.Equal("Custom second", stored.ProfileSettings!["Profile_2"].Name);

        // An explicit null clears the dictionary.
        var cleared = await client.PutAsync($"/api/radars/{RadarId}", new StringContent(
            "{\"name\":\"Renamed radar\",\"profileSettings\":null}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.NoContent, cleared.StatusCode);
        Assert.Null(Store.Current.Radars.Single(r => r.Id == RadarId).ProfileSettings);
    }
}
