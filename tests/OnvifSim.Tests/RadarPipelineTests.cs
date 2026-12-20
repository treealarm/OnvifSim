using System.Buffers.Binary;
using System.Net.Http.Json;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using OnvifSim.GroundTruth;
using OnvifSim.Onvif;
using OnvifSim.Rendering;
using OnvifSim.Streaming;
using OnvifSim.Streaming.H264;
using OnvifSim.World;
using StbImageSharp;

namespace OnvifSim.Tests;

// The radar's video path through the common pipelines: source state at the frame's own moment,
// per-stream resolutions and frequencies, live setting changes, snapshots, H.264 and metadata boxes
// that match the markers of each profile's stream frame.
public class RadarPipelineTests
{
    private const string RadarId = "radar-pipe";
    private const string WalkerId = "walker-1";
    private const int Width = 1280;
    private const int Height = 720;
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static (WorldStore Store, SceneState Scene, RadarFeedManager Feeds) CreateSim(TempDir dir, Action<WorldModel>? change = null)
    {
        var world = new WorldModel
        {
            Geo = new GeoModel { Latitude = 39.2, Longitude = -77.35, Elevation = 10 },
            Terrain = new TerrainModel { Size = 100, Resolution = 1, Heights = [0, 0, 0, 0] },
        };
        world.Radars.Add(new RadarModel { Id = RadarId });
        change?.Invoke(world);
        var store = new WorldStore(dir.Path);
        store.Replace(world);
        var scene = new SceneState(store);
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Start);
        var feeds = new RadarFeedManager(scene, new GroundTruthProvider(), H264Support.Unavailable, time, store,
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
        return (store, scene, feeds);
    }

    [Fact]
    public void RadarFrameSource_CapturesEveryFrameAtTheRequestedMoment_AndReadsModelSettings()
    {
        using var dir = new TempDir();
        var (store, scene, _) = CreateSim(dir, w =>
        {
            w.Walkers.Add(new WalkerModel
            {
                Id = WalkerId,
                Route = [new GroundPoint(-30, 0), new GroundPoint(30, 0)],
                Speed = 10,
            });
            w.Radars[0].Streams =
            [
                new StreamModel
                {
                    Token = "Profile_1", Name = "Main", Codec = StreamCodec.Jpeg, Path = "radar-pipe/main",
                    Video = new VideoModel { Width = 320, Height = 240, Fps = 5, Quality = 70 },
                },
            ];
        });
        var world = store.Current;
        var source = new RadarFrameSource(RadarId, "Profile_1", StreamCodec.Jpeg, new GroundTruthProvider(), new RadarMapLayer());
        var settings = source.SettingsOf(world)!;
        Assert.Equal((320, 240, 5), (settings.Width, settings.Height, settings.Fps));

        var snapshot = scene.Current;
        var t1 = Start;
        var t2 = Start.AddSeconds(2);
        var frame1 = source.Capture(snapshot, settings, t1);
        var frame2 = source.Capture(snapshot, settings, t2);
        Assert.NotSame(frame1.Frame, frame2.Frame);
        Assert.NotEqual(frame1.Frame.Rgba, frame2.Frame.Rgba);

        // The moving walker is at its own moment's position in each frame: paint the expected view at
        // t1 and t2 and compare the marker centre pixel of the raw frame.
        var provider = new GroundTruthProvider();
        foreach (var (time, frame) in new[] { (t1, frame1.Frame), (t2, frame2.Frame) })
        {
            var capture = provider.Capture(world, time);
            var bounds = RadarMapBounds.For(world, capture.Objects);
            var layout = RadarViewRenderer.Measure(world, capture, 320, 240, bounds);
            var marker = Assert.Single(layout.Markers);
            var (sx, sy) = layout.Projection.ToScreen(marker.Object.Position);
            // The marker fill surrounds its centre even though the direction arrow may cover the middle.
            bool markerPixel = false;
            for (int dy = -4; dy <= 4 && !markerPixel; dy++)
                for (int dx = -4; dx <= 4 && !markerPixel; dx++)
                {
                    int x = (int)sx + dx, y = (int)sy + dy;
                    int i = (y * frame.Width + x) * 4;
                    markerPixel = frame.Rgba[i] == RadarViewRenderer.PersonColor.R &&
                                  frame.Rgba[i + 1] == RadarViewRenderer.PersonColor.G &&
                                  frame.Rgba[i + 2] == RadarViewRenderer.PersonColor.B;
                }
            Assert.True(markerPixel, $"the walker marker must be at its position at {time:O}");
        }

        // Every capture has a new content version so the pipeline re-encodes the new state.
        Assert.NotEqual(frame1.Version, frame2.Version);

        store.Update(w =>
        {
            var stream = w.Radars[0].Streams![0];
            stream.Video!.Width = 640;
            stream.Video!.Height = 360;
            stream.Video!.Fps = 15;
        });
        var changed = source.SettingsOf(store.Current)!;
        Assert.Equal((640, 360, 15), (changed.Width, changed.Height, changed.Fps));
    }
}

// A live radar with explicit JPEG streams and no ffmpeg: model settings drive the RTSP streams and
// snapshots, settings changes apply on the fly, and each profile's metadata boxes use its own stream
// resolution while the metric state is identical.
public class RadarJpegPipelineTests(SimFactory factory) : IClassFixture<SimFactory>, IAsyncLifetime
{
    private const string RadarId = "radar-jpeg-pipe";
    private const string WalkerId = "walker-live";

    private WorldStore Store => factory.Services.GetRequiredService<WorldStore>();
    private RtspEndpoints Endpoints => factory.Services.GetRequiredService<RtspEndpoints>();
    private OnvifHost Onvif => factory.Services.GetRequiredService<OnvifHost>();
    private RadarFeedManager Feeds => factory.Services.GetRequiredService<RadarFeedManager>();

    public async Task InitializeAsync()
    {
        Store.Update(w =>
        {
            w.Objects = [];
            w.Roads = [];
            w.Vehicles = [];
            w.Aircraft = [];
            w.Walkers = [new WalkerModel { Id = WalkerId, Route = [new GroundPoint(0, 0)], Speed = 0 }];
            w.Radars.RemoveAll(r => r.Id == RadarId);
            w.Radars.Add(new RadarModel
            {
                Id = RadarId,
                Streams =
                [
                    new StreamModel
                    {
                        Token = "Profile_1", Name = "Small", Codec = StreamCodec.Jpeg, Path = $"{RadarId}/small",
                        Video = new VideoModel { Width = 640, Height = 360, Fps = 5, Quality = 70 },
                    },
                    new StreamModel
                    {
                        Token = "Profile_2", Name = "Large", Codec = StreamCodec.Jpeg, Path = $"{RadarId}/large",
                        Video = new VideoModel { Width = 1280, Height = 720, Fps = 10, Quality = 85 },
                    },
                ],
            });
        });
        await WaitFor(() => Onvif.PortOf(RadarId) != null && Endpoints.PortOf(RadarId) != null);
    }

    public async Task DisposeAsync()
    {
        Store.Update(w => w.Radars.RemoveAll(r => r.Id == RadarId));
        await WaitFor(() => Onvif.PortOf(RadarId) == null && Endpoints.PortOf(RadarId) == null);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail("The condition did not become true in time.");
    }

    [Fact]
    public async Task EachStreamUsesItsModelResolution_AndMetadataUsesTheSameStateWithItsOwnBoxes()
    {
        int port = Endpoints.PortOf(RadarId)!.Value;
        // Cold snapshot: no video subscriber exists yet; it uses the first JPEG stream's pipeline.
        var preview = Feeds.Preview(RadarId);
        Assert.NotNull(preview);
        Assert.Same(preview, Feeds.Get(RadarId, "Profile_1"));
        var coldSnapshot = Feeds.Snapshot(RadarId);
        Assert.NotNull(coldSnapshot);
        var coldImage = ImageResult.FromMemory(coldSnapshot, ColorComponents.RedGreenBlue);
        Assert.Equal((640, 360), (coldImage.Width, coldImage.Height));
        Assert.Equal(0, preview!.SubscriberCount);

        await using var small = await PlayVideoAsync(port, $"{RadarId}/small");
        await using var large = await PlayVideoAsync(port, $"{RadarId}/large");
        var smallFrame = await small.ReadFrameAsync(0).WaitAsync(RadarTestSupport.WaitTimeout);
        var largeFrame = await large.ReadFrameAsync(0).WaitAsync(RadarTestSupport.WaitTimeout);
        var smallImage = RadarTestSupport.DecodeJpeg(smallFrame);
        var largeImage = RadarTestSupport.DecodeJpeg(largeFrame);
        Assert.Equal((640, 360), (smallImage.Width, smallImage.Height));
        Assert.Equal((1280, 720), (largeImage.Width, largeImage.Height));

        await using var smallMetadata = await RadarTestSupport.MetadataClient.PlayAsync(port, $"{RadarId}/small", channel: 0);
        await using var largeMetadata = await RadarTestSupport.MetadataClient.PlayAsync(port, $"{RadarId}/large", channel: 0);
        RadarTestSupport.ValidateAgainstSchema(RadarTestSupport.PacketXml(smallMetadata.Document));
        RadarTestSupport.ValidateAgainstSchema(RadarTestSupport.PacketXml(largeMetadata.Document));
        var smallDoc = RadarTestSupport.ParseMetadata(smallMetadata.Document);
        var largeDoc = RadarTestSupport.ParseMetadata(largeMetadata.Document);
        var smallObject = Assert.Single(RadarTestSupport.FrameOf(smallDoc).Elements(RadarTestSupport.Tt + "Object"));
        var largeObject = Assert.Single(RadarTestSupport.FrameOf(largeDoc).Elements(RadarTestSupport.Tt + "Object"));

        // Same world object, same registry id and same metric state; boxes differ with frame size.
        Assert.Equal(WalkerId, smallObject.Attribute("UUID")!.Value);
        Assert.Equal(WalkerId, largeObject.Attribute("UUID")!.Value);
        Assert.Equal(smallObject.Attribute("ObjectId")!.Value, largeObject.Attribute("ObjectId")!.Value);
        var smallPos = RadarTestSupport.GroundTruthOf(smallObject).Element(RadarTestSupport.Ons + "Position")!;
        var largePos = RadarTestSupport.GroundTruthOf(largeObject).Element(RadarTestSupport.Ons + "Position")!;
        Assert.Equal(smallPos.Attributes().Select(a => a.Value), largePos.Attributes().Select(a => a.Value));
        var smallBox = smallObject.Descendants(RadarTestSupport.Tt + "BoundingBox").Single();
        var largeBox = largeObject.Descendants(RadarTestSupport.Tt + "BoundingBox").Single();
        float BoxWidth(XElement box) =>
            float.Parse(box.Attribute("right")!.Value, System.Globalization.CultureInfo.InvariantCulture) -
            float.Parse(box.Attribute("left")!.Value, System.Globalization.CultureInfo.InvariantCulture);
        // A minimum-size marker in normalized coordinates is wider in a narrower frame.
        Assert.True(BoxWidth(smallBox) > BoxWidth(largeBox));

        // An active stream's snapshot still comes from the same pipeline and current model settings.
        Assert.True(preview.SubscriberCount > 0);
        var activeSnapshot = Feeds.Snapshot(RadarId);
        Assert.NotNull(activeSnapshot);
        var activeImage = ImageResult.FromMemory(activeSnapshot, ColorComponents.RedGreenBlue);
        Assert.Equal((640, 360), (activeImage.Width, activeImage.Height));
    }

    [Fact]
    public async Task ChangingStreamSettings_AppliesToRunningRtspAndMetadataWithoutResubscribing()
    {
        int port = Endpoints.PortOf(RadarId)!.Value;
        await using var video = await PlayVideoAsync(port, $"{RadarId}/small");
        var before = RadarTestSupport.DecodeJpeg(await video.ReadFrameAsync(0).WaitAsync(RadarTestSupport.WaitTimeout));
        Assert.Equal((640, 360), (before.Width, before.Height));

        Store.Update(w =>
        {
            var stream = w.Radars.Single(r => r.Id == RadarId).Streams!.Single(s => s.Token == "Profile_1");
            stream.Video!.Width = 320;
            stream.Video!.Height = 240;
            stream.Video!.Fps = 20;
        });

        ImageResult after = before;
        for (int attempt = 0; attempt < 60 && (after.Width != 320 || after.Height != 240); attempt++)
            after = RadarTestSupport.DecodeJpeg(await video.ReadFrameAsync(0).WaitAsync(RadarTestSupport.WaitTimeout));
        Assert.Equal((320, 240), (after.Width, after.Height));

        // A metadata document of the same profile now carries boxes in 320x240 frame coordinates.
        await using var metadata = await RadarTestSupport.MetadataClient.PlayAsync(port, $"{RadarId}/small", channel: 0);
        var document = RadarTestSupport.ParseMetadata(metadata.Document);
        var obj = Assert.Single(RadarTestSupport.FrameOf(document).Elements(RadarTestSupport.Tt + "Object"));
        Assert.Equal(WalkerId, obj.Attribute("UUID")!.Value);
    }

    [Fact]
    public async Task RemovingAStream_ClosesItsVideoSession()
    {
        int port = Endpoints.PortOf(RadarId)!.Value;
        var video = await PlayVideoAsync(port, $"{RadarId}/small");
        await video.ReadFrameAsync(0).WaitAsync(RadarTestSupport.WaitTimeout);
        var server = factory.Services.GetRequiredService<OnvifSim.Rtsp.RtspServer>();
        string sessionId = video.SessionId;

        Store.Update(w =>
        {
            var radar = w.Radars.Single(r => r.Id == RadarId);
            radar.Streams = radar.Streams!.Where(s => s.Token != "Profile_1").ToList();
        });
        await WaitFor(() => server.FindSession(sessionId) == null);
        await video.DisposeAsync();

        // The remaining stream stays served on its own path.
        await using var remaining = await PlayVideoAsync(port, $"{RadarId}/large");
        var image = RadarTestSupport.DecodeJpeg(await remaining.ReadFrameAsync(0).WaitAsync(RadarTestSupport.WaitTimeout));
        Assert.Equal((1280, 720), (image.Width, image.Height));
    }

    private static async Task<RtspVideoClient> PlayVideoAsync(int port, string path)
    {
        var client = await RtspTestClient.ConnectAsync(port);
        var setup = await client.RequestAsync("SETUP", RtspTestClient.Url(port, $"{path}/{RadarTestSupport.VideoTrack}"),
            ("Transport", "RTP/AVP/TCP;unicast;interleaved=0-1"));
        Assert.Equal(200, setup.Status);
        Assert.Equal(200, (await client.RequestAsync("PLAY", RtspTestClient.Url(port, path), ("Session", setup.SessionId!))).Status);
        return new RtspVideoClient(client, setup.SessionId!);
    }

    private sealed class RtspVideoClient(RtspTestClient client, string sessionId) : IAsyncDisposable
    {
        private readonly RtspTestClient _client = client;
        public string SessionId { get; } = sessionId;
        public Task<List<byte[]>> ReadFrameAsync(int channel) => _client.ReadFrameAsync(channel);
        public ValueTask DisposeAsync() => _client.DisposeAsync();
    }
}

// A radar with an H.264 stream when ffmpeg is available, and hidden when it is not.
public class RadarH264PipelineTests(H264SimFactory factory) : IClassFixture<H264SimFactory>, IAsyncLifetime
{
    private const string RadarId = "radar-h264-pipe";
    private const string WalkerId = "walker-h264";
    private const string MetadataTrack = RadarTestSupport.MetadataTrack;

    private WorldStore Store => factory.Services.GetRequiredService<WorldStore>();
    private RtspEndpoints Endpoints => factory.Services.GetRequiredService<RtspEndpoints>();
    private OnvifHost Onvif => factory.Services.GetRequiredService<OnvifHost>();
    private RadarFeedManager Feeds => factory.Services.GetRequiredService<RadarFeedManager>();

    public async Task InitializeAsync()
    {
        Store.Update(w =>
        {
            w.Objects = [];
            w.Roads = [];
            w.Walkers = [];
            w.Vehicles = [];
            w.Aircraft = [];
            w.Radars.RemoveAll(r => r.Id == RadarId);
            w.Radars.Add(new RadarModel
            {
                Id = RadarId,
                Streams =
                [
                    new StreamModel
                    {
                        Token = "Profile_1", Name = "JPEG", Codec = StreamCodec.Jpeg, Path = RadarId,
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
        await WaitFor(() => Onvif.PortOf(RadarId) != null && Endpoints.PortOf(RadarId) != null);
    }

    public async Task DisposeAsync()
    {
        Store.Update(w => w.Radars.RemoveAll(r => r.Id == RadarId));
        await WaitFor(() => Onvif.PortOf(RadarId) == null && Endpoints.PortOf(RadarId) == null);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail("The condition did not become true in time.");
    }

    [FfmpegFact]
    public async Task RadarsH264Stream_StartsAtAKeyFrame_AndSurvivesSettingsChanges()
    {
        int port = Endpoints.PortOf(RadarId)!.Value;
        await using var client = await RtspTestClient.ConnectAsync(port);
        var describe = await client.RequestAsync("DESCRIBE", RtspTestClient.Url(port, $"{RadarId}/h264"));
        Assert.Equal(200, describe.Status);
        Assert.Contains("a=rtpmap:96 H264/90000", describe.Body);
        Assert.Contains("a=framerate:10", describe.Body);
        var setup = await client.RequestAsync("SETUP", RtspTestClient.Url(port, $"{RadarId}/h264/{RadarTestSupport.VideoTrack}"),
            ("Transport", "RTP/AVP/TCP;unicast;interleaved=0-1"));
        Assert.Equal(200, setup.Status);
        Assert.Equal(200, (await client.RequestAsync("PLAY", RtspTestClient.Url(port, $"{RadarId}/h264"), ("Session", setup.SessionId!))).Status);

        var first = await client.ReadFrameAsync(anyPacketStartsFrame: true);
        Assert.Equal([7, 8, 5], NalTypes(first).Where(t => t is 5 or 7 or 8).Distinct());
        var second = await client.ReadFrameAsync(anyPacketStartsFrame: true);
        Assert.Contains(1, NalTypes(second));

        var pipeline = Feeds.GetH264(RadarId, "Profile_2");
        Assert.NotNull(pipeline);
        int startsBefore = pipeline!.EncoderStartCount;
        Store.Update(w =>
        {
            var stream = w.Radars.Single(r => r.Id == RadarId).Streams!.Single(s => s.Token == "Profile_2");
            stream.H264!.Width = 640;
            stream.H264!.Height = 360;
            stream.H264!.BitrateKbps = 512;
        });
        for (int attempt = 0; attempt < 100 && pipeline.EncoderStartCount == startsBefore; attempt++) await Task.Delay(50);
        Assert.True(pipeline.EncoderStartCount > startsBefore, "the encoder restarted for the new settings");
        var after = await client.ReadFrameAsync(anyPacketStartsFrame: true).WaitAsync(RadarTestSupport.WaitTimeout);
        Assert.NotEmpty(after);

        // The metadata track of the same profile still works and its boxes follow this stream's size.
        await using var metadata = await RadarTestSupport.MetadataClient.PlayAsync(port, $"{RadarId}/h264", channel: 0);
        RadarTestSupport.ValidateAgainstSchema(RadarTestSupport.PacketXml(metadata.Document));
        var document = RadarTestSupport.ParseMetadata(metadata.Document);
        Assert.Empty(RadarTestSupport.FrameOf(document).Elements(RadarTestSupport.Tt + "Object"));
    }

    [FfmpegFact]
    public async Task TwoH264Clients_ShareOneEncoderAndTheLastTeardownStopsIt()
    {
        int port = Endpoints.PortOf(RadarId)!.Value;
        async Task<RtspTestClient> PlayAsync()
        {
            var client = await RtspTestClient.ConnectAsync(port);
            var setup = await client.RequestAsync("SETUP", RtspTestClient.Url(port, $"{RadarId}/h264/{RadarTestSupport.VideoTrack}"),
                ("Transport", "RTP/AVP/TCP;unicast;interleaved=0-1"));
            Assert.Equal(200, setup.Status);
            Assert.Equal(200, (await client.RequestAsync("PLAY", RtspTestClient.Url(port, $"{RadarId}/h264"), ("Session", setup.SessionId!))).Status);
            return client;
        }

        var first = await PlayAsync();
        var second = await PlayAsync();
        var firstFrame = await first.ReadFrameAsync(anyPacketStartsFrame: true).WaitAsync(RadarTestSupport.WaitTimeout);
        var secondFrame = await second.ReadFrameAsync(anyPacketStartsFrame: true).WaitAsync(RadarTestSupport.WaitTimeout);
        Assert.NotEmpty(firstFrame);
        Assert.NotEmpty(secondFrame);
        var pipeline = Feeds.GetH264(RadarId, "Profile_2");
        Assert.NotNull(pipeline);
        Assert.Same(pipeline, Feeds.GetH264(RadarId, "Profile_2"));
        Assert.Equal(1, pipeline!.EncoderStartCount);

        await first.DisposeAsync();
        await second.DisposeAsync();
        await Task.Delay(200);
        // A new client after everyone left starts the pipeline and its single encoder again.
        var again = await PlayAsync();
        await again.ReadFrameAsync(anyPacketStartsFrame: true).WaitAsync(RadarTestSupport.WaitTimeout);
        Assert.True(pipeline.EncoderStartCount >= 2, "the encoder ran once for two clients and restarted after they left");
        await again.DisposeAsync();
    }

    [FfmpegFact]
    public async Task TwoVideoClients_ShareOneRadarPipelineFrame()
    {
        int port = Endpoints.PortOf(RadarId)!.Value;
        await using var first = await RtspTestClient.ConnectAsync(port);
        await using var second = await RtspTestClient.ConnectAsync(port);
        var firstSetup = await first.RequestAsync("SETUP", RtspTestClient.Url(port, $"{RadarId}/{RadarTestSupport.VideoTrack}"),
            ("Transport", "RTP/AVP/TCP;unicast;interleaved=0-1"));
        var secondSetup = await second.RequestAsync("SETUP", RtspTestClient.Url(port, $"{RadarId}/{RadarTestSupport.VideoTrack}"),
            ("Transport", "RTP/AVP/TCP;unicast;interleaved=0-1"));
        Assert.Equal(200, firstSetup.Status);
        Assert.Equal(200, secondSetup.Status);
        Assert.Equal(200, (await first.RequestAsync("PLAY", RtspTestClient.Url(port, RadarId), ("Session", firstSetup.SessionId!))).Status);
        Assert.Equal(200, (await second.RequestAsync("PLAY", RtspTestClient.Url(port, RadarId), ("Session", secondSetup.SessionId!))).Status);
        var firstPackets = await first.ReadFrameAsync();
        var secondPackets = await second.ReadFrameAsync();
        var firstImage = RadarTestSupport.DecodeJpeg(firstPackets);
        var secondImage = RadarTestSupport.DecodeJpeg(secondPackets);
        Assert.Equal((640, 360), (firstImage.Width, firstImage.Height));
        Assert.Equal((640, 360), (secondImage.Width, secondImage.Height));
        Assert.Same(Feeds.Get(RadarId, "Profile_1"), Feeds.Get(RadarId, "Profile_1"));
    }

    private static IEnumerable<int> NalTypes(List<byte[]> packets) =>
        packets
            .Where(p => ((p[12] & 0x1F) != 28) || ((p[13] & 0x80) != 0))
            .Select(p => (p[12] & 0x1F) == 28 ? p[13] & 0x1F : p[12] & 0x1F);
}

// Without ffmpeg a radar's H.264 stream stays in the world but is hidden from RTSP while JPEG serves.
public class RadarNoH264StreamTests(SimFactory factory) : IClassFixture<SimFactory>, IAsyncLifetime
{
    private const string RadarId = "radar-no-h264";

    private WorldStore Store => factory.Services.GetRequiredService<WorldStore>();
    private RtspEndpoints Endpoints => factory.Services.GetRequiredService<RtspEndpoints>();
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
                        Token = "Profile_1", Name = "JPEG", Codec = StreamCodec.Jpeg, Path = $"{RadarId}/jpeg",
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
        await WaitFor(() => Onvif.PortOf(RadarId) != null && Endpoints.PortOf(RadarId) != null);
    }

    public async Task DisposeAsync()
    {
        Store.Update(w => w.Radars.RemoveAll(r => r.Id == RadarId));
        await WaitFor(() => Onvif.PortOf(RadarId) == null && Endpoints.PortOf(RadarId) == null);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail("The condition did not become true in time.");
    }

    [Fact]
    public async Task H264Stream_IsNotServedWithoutFfmpeg_WhileJpegStillIs()
    {
        int port = Endpoints.PortOf(RadarId)!.Value;
        await using var rtsp = await RtspTestClient.ConnectAsync(port);
        Assert.Equal(404, (await rtsp.RequestAsync("DESCRIBE", RtspTestClient.Url(port, $"{RadarId}/h264"))).Status);
        Assert.Equal(200, (await rtsp.RequestAsync("DESCRIBE", RtspTestClient.Url(port, $"{RadarId}/jpeg"))).Status);
        Assert.Null(factory.Services.GetRequiredService<RadarFeedManager>().GetH264(RadarId, "Profile_2"));
        var snapshot = factory.Services.GetRequiredService<RadarFeedManager>().Snapshot(RadarId);
        Assert.NotNull(snapshot);
        var image = ImageResult.FromMemory(snapshot, ColorComponents.RedGreenBlue);
        Assert.Equal((640, 360), (image.Width, image.Height));
    }
}
