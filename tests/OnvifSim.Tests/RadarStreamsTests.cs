using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using OnvifSim.Analytics;
using OnvifSim.GroundTruth;
using OnvifSim.Onvif;
using OnvifSim.Onvif.Services;
using OnvifSim.Rtsp;
using OnvifSim.Streaming;
using OnvifSim.World;
using StbImageSharp;

namespace OnvifSim.Tests;

// A radar's RTSP stream: its path on its own port, track1 synthetic JPEG video and track2 ground-truth
// metadata from one session, delivered over RTP/RTSP/TCP and RTP/UDP, with authentication, snapshot,
// multiple clients and the world's own ids and coordinates.
public class RadarStreamsTests(SimFactory factory) : IClassFixture<SimFactory>
{
    private const string RadarId = "radar-streams";
    private const string CameraId = "cam1";
    private const string WorldWalkerId = "w1";
    private const string WorldVehicleId = "v1";
    private const string RadarName = "virtual radar";
    private const string RadarUser = "radar";
    private const string RadarPassword = "secret";
    private const string CameraUser = "admin";
    private const string CameraPassword = "admin";
    private const string Track1 = RadarTestSupport.VideoTrack;
    private const string Track2 = RadarTestSupport.MetadataTrack;

    private WorldStore Store => factory.Services.GetRequiredService<WorldStore>();
    private OnvifHost Onvif => factory.Services.GetRequiredService<OnvifHost>();
    private RtspEndpoints Endpoints => factory.Services.GetRequiredService<RtspEndpoints>();
    private RtspServer Server => factory.Services.GetRequiredService<RtspServer>();
    private RadarSessionManager Sessions => factory.Services.GetRequiredService<RadarSessionManager>();

    private async Task AddRadarAsync(string id = RadarId, int rtspPort = 0, params UserModel[] users)
    {
        Store.Update(w =>
        {
            w.Radars.RemoveAll(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
            w.Radars.Add(new RadarModel { Id = id, Name = RadarName, RtspPort = rtspPort, Users = [.. users] });
        });
        await WaitFor(() => Onvif.PortOf(id) != null && Endpoints.PortOf(id) != null);
    }

    private async Task RemoveRadarAsync(string id = RadarId)
    {
        if (Store.Current.Radars.Any(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)))
            Store.Update(w => w.Radars.RemoveAll(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)));
        await WaitFor(() => Onvif.PortOf(id) == null && Endpoints.PortOf(id) == null);
    }

    private static int FreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail("The listeners did not follow the world in time.");
    }

    private static float Attr(XElement element, string name) =>
        float.Parse(element.Attribute(name)!.Value, CultureInfo.InvariantCulture);

    private static double DoubleAttr(XElement element, string name) =>
        double.Parse(element.Attribute(name)!.Value, CultureInfo.InvariantCulture);

    [Fact]
    public async Task Describe_HasVideoAndMetadataTracks_OnTheRadarsOwnPort()
    {
        int port = FreeTcpPort();
        await AddRadarAsync(rtspPort: port);
        try
        {
            Assert.Equal(port, Endpoints.PortOf(RadarId));
            await using var rtsp = await RtspTestClient.ConnectAsync(port);
            var response = await rtsp.RequestAsync("DESCRIBE", RtspTestClient.Url(port, RadarId));
            Assert.Equal(200, response.Status);
            Assert.Equal("application/sdp", response.Header("Content-Type"));
            Assert.Equal(RtspTestClient.Url(port, RadarId) + "/", response.Header("Content-Base"));

            Assert.Contains("m=video 0 RTP/AVP 26\r\n", response.Body);
            Assert.Contains("a=rtpmap:26 JPEG/90000\r\n", response.Body);
            Assert.Contains("a=framerate:10\r\n", response.Body);
            Assert.Contains($"a=control:{RtspTestClient.Url(port, RadarId)}/{Track1}\r\n", response.Body);
            Assert.Contains("m=application 0 RTP/AVP 107\r\n", response.Body);
            Assert.Contains("a=rtpmap:107 vnd.onvif.metadata/90000\r\n", response.Body);
            Assert.Contains($"a=control:{RtspTestClient.Url(port, RadarId)}/{Track2}\r\n", response.Body);

            await using var shared = await RtspTestClient.ConnectAsync(Server.Port);
            Assert.Equal(404, (await shared.RequestAsync("DESCRIBE", RtspTestClient.Url(Server.Port, RadarId))).Status);
        }
        finally
        {
            await RemoveRadarAsync();
        }
    }

    [Fact]
    public async Task PlayOverTcp_DeliversJpegAndXml_ReassembledByMarker_AndXmlMatchesGroundTruth()
    {
        await AddRadarAsync();
        try
        {
            int port = Endpoints.PortOf(RadarId)!.Value;
            await using var client = await RtspTestClient.ConnectAsync(port);
            var videoSetup = await client.RequestAsync("SETUP", RtspTestClient.Url(port, $"{RadarId}/{Track1}"),
                ("Transport", "RTP/AVP/TCP;unicast;interleaved=0-1"));
            Assert.Equal(200, videoSetup.Status);
            var metadataSetup = await client.RequestAsync("SETUP", RtspTestClient.Url(port, $"{RadarId}/{Track2}"),
                ("Transport", "RTP/AVP/TCP;unicast;interleaved=2-3"), ("Session", videoSetup.SessionId!));
            Assert.Equal(200, metadataSetup.Status);
            Assert.Equal(200, (await client.RequestAsync("PLAY", RtspTestClient.Url(port, RadarId),
                ("Session", videoSetup.SessionId!))).Status);

            var frames = new RadarTestSupport.InterleavedFrames(client);
            var videoPackets = await frames.ReadFrameAsync(0);
            var metadataPackets = await frames.ReadFrameAsync(2);

            // Fragmentation: the marker bit is set on the last packet of a frame and nowhere else.
            Assert.True(videoPackets.Count > 1, "a 1280x720 JPEG spans several RTP packets");
            Assert.All(videoPackets[..^1], packet => Assert.Equal(0, packet[1] & 0x80));
            Assert.NotEqual(0, videoPackets[^1][1] & 0x80);
            Assert.All(metadataPackets[..^1], packet => Assert.Equal(0, packet[1] & 0x80));
            Assert.NotEqual(0, metadataPackets[^1][1] & 0x80);
            Assert.Equal(26, videoPackets[0][1] & 0x7f);
            Assert.Equal(107, metadataPackets[0][1] & 0x7f);

            var image = RadarTestSupport.DecodeJpeg(videoPackets);
            Assert.Equal((RadarStreamsModel.DefaultWidth, RadarStreamsModel.DefaultHeight), (image.Width, image.Height));

            var xml = RadarTestSupport.PacketXml(metadataPackets);
            RadarTestSupport.ValidateAgainstSchema(xml);
            var document = XDocument.Parse(xml);
            var frame = RadarTestSupport.FrameOf(document);
            var utcTime = RadarTestSupport.UtcTimeOf(frame);
            var world = Store.Current;
            var truth = factory.Services.GetRequiredService<GroundTruthProvider>().Capture(world, utcTime);
            var xmlObjects = frame.Elements(RadarTestSupport.Tt + "Object").ToList();
            Assert.Equal(truth.Objects.Select(o => o.Id).Order(), xmlObjects.Select(o => o.Attribute("UUID")!.Value).Order());
            foreach (var obj in xmlObjects)
            {
                string uuid = obj.Attribute("UUID")!.Value;
                Assert.Contains(truth.Objects, o => o.Id == uuid);
                int objectId = int.Parse(obj.Attribute("ObjectId")!.Value, CultureInfo.InvariantCulture);
                Assert.True(objectId > 0);
                AssertMatchesTruth(obj, truth.Objects.Single(o => o.Id == uuid));
            }
            Assert.Contains(WorldWalkerId, xmlObjects.Select(o => o.Attribute("UUID")!.Value));
            Assert.Contains(WorldVehicleId, xmlObjects.Select(o => o.Attribute("UUID")!.Value));
        }
        finally
        {
            await RemoveRadarAsync();
        }
    }

    [Fact]
    public async Task PlayOverUdp_DeliversVideoAndMetadata()
    {
        await AddRadarAsync();
        try
        {
            int port = Endpoints.PortOf(RadarId)!.Value;
            using var videoRtp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            using var videoRtcp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            using var metadataRtp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            using var metadataRtcp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            int videoPort = ((IPEndPoint)videoRtp.Client.LocalEndPoint!).Port;
            int videoRtcpPort = ((IPEndPoint)videoRtcp.Client.LocalEndPoint!).Port;
            int metadataPort = ((IPEndPoint)metadataRtp.Client.LocalEndPoint!).Port;
            int metadataRtcpPort = ((IPEndPoint)metadataRtcp.Client.LocalEndPoint!).Port;

            await using var client = await RtspTestClient.ConnectAsync(port);
            var videoSetup = await client.RequestAsync("SETUP", RtspTestClient.Url(port, $"{RadarId}/{Track1}"),
                ("Transport", $"RTP/AVP;unicast;client_port={videoPort}-{videoRtcpPort}"));
            Assert.Equal(200, videoSetup.Status);
            var metadataSetup = await client.RequestAsync("SETUP", RtspTestClient.Url(port, $"{RadarId}/{Track2}"),
                ("Transport", $"RTP/AVP;unicast;client_port={metadataPort}-{metadataRtcpPort}"), ("Session", videoSetup.SessionId!));
            Assert.Equal(200, metadataSetup.Status);
            Assert.Equal(200, (await client.RequestAsync("PLAY", RtspTestClient.Url(port, RadarId),
                ("Session", videoSetup.SessionId!))).Status);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var videoPackets = await ReadUdpFrameAsync(videoRtp, timeout.Token);
            var metadataPackets = await ReadUdpFrameAsync(metadataRtp, timeout.Token);

            var image = RadarTestSupport.DecodeJpeg(videoPackets);
            Assert.Equal((RadarStreamsModel.DefaultWidth, RadarStreamsModel.DefaultHeight), (image.Width, image.Height));
            var document = RadarTestSupport.ParseMetadata(metadataPackets);
            RadarTestSupport.ValidateAgainstSchema(RadarTestSupport.PacketXml(metadataPackets));
            var objects = RadarTestSupport.FrameOf(document).Elements(RadarTestSupport.Tt + "Object").ToList();
            Assert.Contains(objects, o => o.Attribute("UUID")!.Value == WorldWalkerId);
            Assert.Equal(200, (await client.RequestAsync("TEARDOWN", RtspTestClient.Url(port, RadarId),
                ("Session", videoSetup.SessionId!))).Status);
        }
        finally
        {
            await RemoveRadarAsync();
        }
    }

    [Fact]
    public async Task SetSynchronizationPoint_FromOneClient_ReachesAllMetadataSubscribers_AndKeepsObjectIds()
    {
        await AddRadarAsync();
        try
        {
            int port = Endpoints.PortOf(RadarId)!.Value;
            await using var first = await RadarTestSupport.MetadataClient.PlayAsync(port, RadarId, channel: 0);
            await using var second = await RadarTestSupport.MetadataClient.PlayAsync(port, RadarId, channel: 0);

            var firstIds = ObjectIds(RadarTestSupport.ParseMetadata(first.Document));
            var secondIds = ObjectIds(RadarTestSupport.ParseMetadata(second.Document));
            Assert.Equal(firstIds, secondIds);
            Assert.NotEmpty(firstIds);

            string body = $"<SetSynchronizationPoint xmlns=\"{RadarOnvifTest.Media2Namespace}\">" +
                          $"<ProfileToken>{RadarTestSupport.ProfileToken}</ProfileToken></SetSynchronizationPoint>";
            var response = await RadarOnvifTest.PostAsync(factory, RadarId, body, path: "media2_service");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            var nextFirst = first.NextDocumentAsync();
            var nextSecond = second.NextDocumentAsync();
            var firstDocument = await nextFirst.WaitAsync(RadarTestSupport.WaitTimeout);
            var secondDocument = await nextSecond.WaitAsync(RadarTestSupport.WaitTimeout);
            Assert.Equal(firstIds, ObjectIds(RadarTestSupport.ParseMetadata(firstDocument)));
            Assert.Equal(firstIds, ObjectIds(RadarTestSupport.ParseMetadata(secondDocument)));
            RadarTestSupport.ValidateAgainstSchema(RadarTestSupport.PacketXml(firstDocument));
            RadarTestSupport.ValidateAgainstSchema(RadarTestSupport.PacketXml(secondDocument));
        }
        finally
        {
            await RemoveRadarAsync();
        }
    }

    [Fact]
    public async Task Snapshot_IsTheSyntheticTopDownView_WithMarkers()
    {
        await AddRadarAsync();
        try
        {
            string snapshotUri = await SnapshotUriAsync();
            using var http = new HttpClient();
            var jpeg = await http.GetByteArrayAsync(snapshotUri);
            var image = ImageResult.FromMemory(jpeg, ColorComponents.RedGreenBlue);
            Assert.Equal((RadarStreamsModel.DefaultWidth, RadarStreamsModel.DefaultHeight), (image.Width, image.Height));

            // The world's people and car are drawn as cyan circles and orange rectangles, not an empty frame.
            int personPixels = 0, vehiclePixels = 0;
            for (int i = 0; i < image.Data.Length; i += 3)
            {
                byte r = image.Data[i], g = image.Data[i + 1], b = image.Data[i + 2];
                if (r < 100 && g > 120 && b > 150) personPixels++;
                if (r > 150 && g > 80 && b < 100) vehiclePixels++;
            }
            Assert.True(personPixels > 20, $"expected person markers in the snapshot, got {personPixels} cyan pixels");
            Assert.True(vehiclePixels > 10, $"expected vehicle markers in the snapshot, got {vehiclePixels} orange pixels");
        }
        finally
        {
            await RemoveRadarAsync();
        }
    }

    [Fact]
    public async Task MultipleClients_ShareOneSession_AndSeeConsistentVideoAndMetadata()
    {
        await AddRadarAsync();
        try
        {
            int port = Endpoints.PortOf(RadarId)!.Value;
            await using var videoClient = await RtspTestClient.ConnectAsync(port);
            var videoSetup = await videoClient.RequestAsync("SETUP", RtspTestClient.Url(port, $"{RadarId}/{Track1}"),
                ("Transport", "RTP/AVP/TCP;unicast;interleaved=0-1"));
            Assert.Equal(200, videoSetup.Status);
            var metadataSetup = await videoClient.RequestAsync("SETUP", RtspTestClient.Url(port, $"{RadarId}/{Track2}"),
                ("Transport", "RTP/AVP/TCP;unicast;interleaved=2-3"), ("Session", videoSetup.SessionId!));
            Assert.Equal(200, metadataSetup.Status);
            Assert.Equal(200, (await videoClient.RequestAsync("PLAY", RtspTestClient.Url(port, RadarId),
                ("Session", videoSetup.SessionId!))).Status);

            var a = new RadarTestSupport.InterleavedFrames(videoClient);
            var videoPackets = await a.ReadFrameAsync(0);
            var metadataA = await a.ReadFrameAsync(2);

            await using var secondClient = await RadarTestSupport.MetadataClient.PlayAsync(port, RadarId, channel: 0);
            var metadataB = secondClient.Document;
            Assert.Equal(1, Sessions.ActiveSessionCount);

            var idsA = ObjectIds(RadarTestSupport.ParseMetadata(metadataA));
            var idsB = ObjectIds(RadarTestSupport.ParseMetadata(metadataB));
            Assert.Equal(idsA, idsB);
            var image = RadarTestSupport.DecodeJpeg(videoPackets);
            Assert.Equal((RadarStreamsModel.DefaultWidth, RadarStreamsModel.DefaultHeight), (image.Width, image.Height));
            RadarTestSupport.ValidateAgainstSchema(RadarTestSupport.PacketXml(metadataA));
            RadarTestSupport.ValidateAgainstSchema(RadarTestSupport.PacketXml(metadataB));
        }
        finally
        {
            await RemoveRadarAsync();
        }
    }

    [Fact]
    public async Task RemovingTheRadar_ClosesItsRtspSession()
    {
        await AddRadarAsync();
        int port = Endpoints.PortOf(RadarId)!.Value;
        var client = await RadarTestSupport.MetadataClient.PlayAsync(port, RadarId);
        try
        {
            string session = client.SessionId;
            Assert.NotNull(Server.FindSession(session));
            await RemoveRadarAsync();
            await WaitFor(() => Server.FindSession(session) == null && Sessions.ActiveSessionCount == 0);
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task DigestAuthenticatesRadarRtsp_AndNoUsersIsOpenMode()
    {
        await AddRadarAsync(users: [new UserModel { Username = RadarUser, Password = RadarPassword }]);
        try
        {
            int port = Endpoints.PortOf(RadarId)!.Value;
            await using (var anonymous = await RtspTestClient.ConnectAsync(port))
            {
                var challenged = await anonymous.RequestAsync("DESCRIBE", RtspTestClient.Url(port, RadarId));
                Assert.Equal(401, challenged.Status);
                Assert.Contains(challenged.Headers("WWW-Authenticate"), h => h.StartsWith("Digest ", StringComparison.Ordinal));
            }
            await using (var authorized = await RtspTestClient.ConnectAsync(port))
            {
                authorized.Username = RadarUser;
                authorized.Password = RadarPassword;
                Assert.Equal(200, (await authorized.RequestAsync("DESCRIBE", RtspTestClient.Url(port, RadarId))).Status);
            }
            await using (var wrong = await RtspTestClient.ConnectAsync(port))
            {
                wrong.Username = RadarUser;
                wrong.Password = "wrong";
                Assert.Equal(401, (await wrong.RequestAsync("DESCRIBE", RtspTestClient.Url(port, RadarId))).Status);
            }

            Store.Update(w => w.Radars.Single(r => r.Id == RadarId).Users = []);
            await using var open = await RtspTestClient.ConnectAsync(port);
            Assert.Equal(200, (await open.RequestAsync("DESCRIBE", RtspTestClient.Url(port, RadarId))).Status);
        }
        finally
        {
            await RemoveRadarAsync();
        }
    }

    [Fact]
    public async Task CameraAndRadar_ShareOneUuid_AndAgreeOnCoordinates()
    {
        const string walkerId = "walker-cam";
        const float walkerX = 3f, walkerZ = 40f, tolerance = 0.05f;
        var original = Store.Current;
        await AddRadarAsync();
        try
        {
            Store.Update(w =>
            {
                w.Objects = [];
                w.Vehicles = [];
                w.Walkers = [new WalkerModel { Id = walkerId, Route = [new GroundPoint(walkerX, walkerZ)] }];
            });
            await WaitFor(() => Endpoints.PortOf(CameraId) != null && Endpoints.PortOf(RadarId) != null);

            // Camera analytics (the same looks the camera's metadata stream carries) sees the person.
            var analytics = factory.Services.GetRequiredService<AnalyticsManager>().Get(CameraId);
            Assert.NotNull(analytics);
            using var looks = analytics!.Subscribe();
            var look = await looks.Frames.ReadAsync().AsTask().WaitAsync(RadarTestSupport.WaitTimeout);
            var sighting = Assert.Single(look.Objects, o => o.ObjectKey == walkerId);
            Assert.Equal((walkerX, walkerZ), (sighting.Pose.X, sighting.Pose.Z));
            Assert.Equal(1, sighting.ObjectId);

            // The camera's RTSP metadata document names the same world UUID beside its integer ObjectId.
            int cameraPort = Endpoints.PortOf(CameraId)!.Value;
            await using var cameraClient = await RtspTestClient.ConnectAsync(cameraPort);
            cameraClient.Username = CameraUser;
            cameraClient.Password = CameraPassword;
            var setup = await cameraClient.RequestAsync("SETUP", RtspTestClient.Url(cameraPort, $"{CameraId}/track2"),
                ("Transport", "RTP/AVP/TCP;unicast;interleaved=0-1"));
            Assert.Equal(200, setup.Status);
            Assert.Equal(200, (await cameraClient.RequestAsync("PLAY", RtspTestClient.Url(cameraPort, CameraId),
                ("Session", setup.SessionId!))).Status);
            var cameraDocument = RadarTestSupport.ParseMetadata(await new RadarTestSupport.InterleavedFrames(cameraClient).ReadFrameAsync(0));
            var cameraObject = Assert.Single(RadarTestSupport.FrameOf(cameraDocument).Elements(RadarTestSupport.Tt + "Object"),
                o => o.Attribute("UUID")?.Value == walkerId);
            Assert.Equal("1", cameraObject.Attribute("ObjectId")!.Value);

            // The radar stream has the same UUID and the same world position.
            int radarPort = Endpoints.PortOf(RadarId)!.Value;
            await using var radarClient = await RadarTestSupport.MetadataClient.PlayAsync(radarPort, RadarId, channel: 0);
            var radarDocument = RadarTestSupport.ParseMetadata(radarClient.Document);
            var radarObject = Assert.Single(RadarTestSupport.FrameOf(radarDocument).Elements(RadarTestSupport.Tt + "Object"),
                o => o.Attribute("UUID")?.Value == walkerId);
            var position = RadarTestSupport.GroundTruthOf(radarObject).Element(RadarTestSupport.Ons + "Position")!;
            Assert.InRange(MathF.Abs(Attr(position, "x") - sighting.Pose.X), 0, tolerance);
            Assert.InRange(MathF.Abs(Attr(position, "z") - sighting.Pose.Z), 0, tolerance);
            // The radar gives the target its world-registry id; the camera tracker numbers its own view.
            Assert.True(int.Parse(radarObject.Attribute("ObjectId")!.Value, CultureInfo.InvariantCulture) > 0);
        }
        finally
        {
            Store.Replace(original);
            await WaitFor(() => Endpoints.PortOf(RadarId) == null && Onvif.PortOf(RadarId) == null);
        }
    }

    private static void AssertMatchesTruth(XElement obj, GroundTruthObject truth)
    {
        var appearance = obj.Element(RadarTestSupport.Tt + "Appearance")!;
        var pos = RadarTestSupport.GroundTruthOf(obj).Element(RadarTestSupport.Ons + "Position")!;
        Assert.InRange(MathF.Abs(Attr(pos, "x") - truth.Position.X), 0, 0.01f);
        Assert.InRange(MathF.Abs(Attr(pos, "y") - truth.Position.Y), 0, 0.01f);
        Assert.InRange(MathF.Abs(Attr(pos, "z") - truth.Position.Z), 0, 0.01f);

        var velocity = RadarTestSupport.GroundTruthOf(obj).Element(RadarTestSupport.Ons + "Velocity")!;
        Assert.InRange(MathF.Abs(Attr(velocity, "x") - truth.Velocity.X), 0, 0.01f);
        Assert.InRange(MathF.Abs(Attr(velocity, "y") - truth.Velocity.Y), 0, 0.01f);
        Assert.InRange(MathF.Abs(Attr(velocity, "z") - truth.Velocity.Z), 0, 0.01f);

        var dimensions = RadarTestSupport.GroundTruthOf(obj).Element(RadarTestSupport.Ons + "Dimensions")!;
        Assert.InRange(MathF.Abs(Attr(dimensions, "width") - truth.Dimensions.X), 0, 0.01f);
        Assert.InRange(MathF.Abs(Attr(dimensions, "height") - truth.Dimensions.Y), 0, 0.01f);
        Assert.InRange(MathF.Abs(Attr(dimensions, "depth") - truth.Dimensions.Z), 0, 0.01f);

        var orientation = RadarTestSupport.GroundTruthOf(obj).Element(RadarTestSupport.Ons + "Orientation")!;
        Assert.InRange(MathF.Abs(Attr(orientation, "yaw") - truth.Orientation.Yaw), 0, 0.01f);
        Assert.InRange(MathF.Abs(Attr(orientation, "pitch") - truth.Orientation.Pitch), 0, 0.01f);
        Assert.InRange(MathF.Abs(Attr(orientation, "roll") - truth.Orientation.Roll), 0, 0.01f);
        var trueHeading = RadarTestSupport.GroundTruthOf(obj).Element(RadarTestSupport.Ons + "TrueHeading")!;
        Assert.Equal("deg", trueHeading.Attribute("unit")!.Value);
        Assert.Equal("trueNorth", trueHeading.Attribute("reference")!.Value);
        Assert.InRange(MathF.Abs(AngleDelta(float.Parse(trueHeading.Value, CultureInfo.InvariantCulture), truth.TrueHeading)), 0, 0.01f);
        var height = RadarTestSupport.GroundTruthOf(obj).Element(RadarTestSupport.Ons + "HeightAboveGround")!;
        Assert.Equal("m", height.Attribute("unit")!.Value);
        Assert.InRange(MathF.Abs(float.Parse(height.Value, CultureInfo.InvariantCulture) - truth.HeightAboveGround), 0, 0.01f);
        var vertical = RadarTestSupport.GroundTruthOf(obj).Element(RadarTestSupport.Ons + "VerticalSpeed")!;
        Assert.Equal("m/s", vertical.Attribute("unit")!.Value);
        Assert.InRange(MathF.Abs(float.Parse(vertical.Value, CultureInfo.InvariantCulture) - truth.VerticalSpeed), 0, 0.01f);
        var course = RadarTestSupport.GroundTruthOf(obj).Element(RadarTestSupport.Ons + "CourseOverGround");
        if (truth.CourseOverGround is { } expectedCourse)
        {
            Assert.NotNull(course);
            Assert.Equal("trueNorth", course!.Attribute("reference")!.Value);
            Assert.InRange(MathF.Abs(AngleDelta(float.Parse(course.Value, CultureInfo.InvariantCulture), expectedCourse)), 0, 0.01f);
        }
        else
        {
            Assert.Null(course);
        }

        var geo = appearance.Element(RadarTestSupport.Tt + "GeoLocation")!;
        Assert.InRange(Math.Abs(DoubleAttr(geo, "lat") - truth.Geo.Latitude), 0, 1e-6);
        Assert.InRange(Math.Abs(DoubleAttr(geo, "lon") - truth.Geo.Longitude), 0, 1e-6);
        Assert.InRange(Math.Abs(Attr(geo, "elevation") - (float)truth.Geo.Elevation), 0, 0.01f);

        var behaviour = obj.Element(RadarTestSupport.Tt + "Behaviour")!;
        var speed = float.Parse(behaviour.Element(RadarTestSupport.Tt + "Speed")!.Value, CultureInfo.InvariantCulture);
        Assert.InRange(MathF.Abs(speed - truth.Speed), 0, 0.01f);
        var direction = behaviour.Element(RadarTestSupport.Tt + "Direction");
        if (truth.Direction is { } expected)
        {
            Assert.NotNull(direction);
            if (expected.Yaw is { } yaw)
                Assert.InRange(MathF.Abs(AngleDelta(Attr(direction!, "yaw"), yaw)), 0, 0.01f);
            else
                Assert.Null(direction!.Attribute("yaw"));
            if (expected.Pitch is { } pitch)
                Assert.InRange(MathF.Abs(Attr(direction!, "pitch") - pitch), 0, 0.01f);
            else
                Assert.Null(direction!.Attribute("pitch"));
        }
        else
        {
            Assert.Null(direction);
        }
    }

    private static float AngleDelta(float a, float b) => (a - b + 540f) % 360f - 180f;

    private static Dictionary<string, int> ObjectIds(XDocument document) =>
        RadarTestSupport.FrameOf(document).Elements(RadarTestSupport.Tt + "Object")
            .ToDictionary(o => o.Attribute("UUID")!.Value, o => int.Parse(o.Attribute("ObjectId")!.Value, CultureInfo.InvariantCulture));

    private static async Task<List<byte[]>> ReadUdpFrameAsync(UdpClient socket, CancellationToken cancellationToken)
    {
        var packets = new List<byte[]>();
        while (true)
        {
            var datagram = (await socket.ReceiveAsync(cancellationToken)).Buffer;
            packets.Add(datagram);
            if ((datagram[1] & 0x80) != 0) return packets;
        }
    }

    private async Task<string> SnapshotUriAsync()
    {
        string body = $"<GetSnapshotUri xmlns=\"{RadarOnvifTest.Media2Namespace}\">" +
                      $"<ProfileToken>{RadarTestSupport.ProfileToken}</ProfileToken></GetSnapshotUri>";
        var document = await RadarOnvifTest.PostXmlAsync(factory, RadarId, body, path: "media2_service");
        return RadarOnvifTest.ByLocalName(RadarOnvifTest.ResponseBody(document), "Uri").Value;
    }
}
