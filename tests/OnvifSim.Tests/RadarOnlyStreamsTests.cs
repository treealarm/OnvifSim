using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using OnvifSim.Onvif;
using OnvifSim.Streaming;
using OnvifSim.World;
using StbImageSharp;

namespace OnvifSim.Tests;

// A radar with no cameras: its ONVIF and RTSP listeners come up, its stream plays, the snapshot is the
// synthetic view, and an empty world keeps the metadata track alive with a one-second heartbeat while
// SetSynchronizationPoint sends a document to every subscriber at once.
public class RadarOnlyStreamsTests(SimFactory factory) : IClassFixture<SimFactory>, IAsyncLifetime
{
    private const string RadarId = "radar-only";
    private const string RadarName = "virtual radar";
    private const int HeartbeatSlackMs = 400;
    private const int HeartbeatExtraMaxSeconds = 2;
    private const int SynchronizationMaxMs = 800;
    private static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(1);

    private WorldStore Store => factory.Services.GetRequiredService<WorldStore>();
    private OnvifHost Onvif => factory.Services.GetRequiredService<OnvifHost>();
    private RtspEndpoints Endpoints => factory.Services.GetRequiredService<RtspEndpoints>();

    public async Task InitializeAsync()
    {
        Store.Update(w =>
        {
            w.Cameras.Clear();
            w.Wires.Clear();
            w.Walkers.Clear();
            w.Vehicles.Clear();
            w.Objects.Clear();
            w.Radars.Clear();
            w.Radars.Add(new RadarModel { Id = RadarId, Name = RadarName });
        });
        await WaitFor(() => Onvif.PortOf(RadarId) != null && Endpoints.PortOf(RadarId) != null);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static async Task WaitFor(Func<bool> condition)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail("The listeners did not follow the world in time.");
    }

    [Fact]
    public async Task RadarWithoutCameras_ServesVideoMetadataAndSnapshot()
    {
        Assert.Empty(Store.Current.Cameras);
        int port = Endpoints.PortOf(RadarId)!.Value;

        await using var client = await RtspTestClient.ConnectAsync(port);
        var describe = await client.RequestAsync("DESCRIBE", RtspTestClient.Url(port, RadarId));
        Assert.Equal(200, describe.Status);

        var setup = await client.RequestAsync("SETUP", RtspTestClient.Url(port, $"{RadarId}/{RadarTestSupport.VideoTrack}"),
            ("Transport", "RTP/AVP/TCP;unicast;interleaved=0-1"));
        Assert.Equal(200, setup.Status);
        var metadataSetup = await client.RequestAsync("SETUP", RtspTestClient.Url(port, $"{RadarId}/{RadarTestSupport.MetadataTrack}"),
            ("Transport", "RTP/AVP/TCP;unicast;interleaved=2-3"), ("Session", setup.SessionId!));
        Assert.Equal(200, metadataSetup.Status);
        Assert.Equal(200, (await client.RequestAsync("PLAY", RtspTestClient.Url(port, RadarId),
            ("Session", setup.SessionId!))).Status);

        var frames = new RadarTestSupport.InterleavedFrames(client);
        var videoPackets = await frames.ReadFrameAsync(0);
        var metadataPackets = await frames.ReadFrameAsync(2);

        var image = RadarTestSupport.DecodeJpeg(videoPackets);
        Assert.Equal((OnvifSim.World.RadarStreamsModel.DefaultWidth, OnvifSim.World.RadarStreamsModel.DefaultHeight), (image.Width, image.Height));
        Assert.True(image.Data.Distinct().Count() > 4, "the synthetic frame is not a flat colour");

        var document = RadarTestSupport.ParseMetadata(metadataPackets);
        RadarTestSupport.ValidateAgainstSchema(RadarTestSupport.PacketXml(metadataPackets));
        var frame = RadarTestSupport.FrameOf(document);
        Assert.Empty(frame.Elements(RadarTestSupport.Tt + "Object"));
        Assert.Null(frame.Element(RadarTestSupport.Tt + "ObjectTree"));

        using var http = new HttpClient();
        var snapshot = await http.GetByteArrayAsync($"http://127.0.0.1:{Onvif.PortOf(RadarId)}/onvif/snapshot.jpg");
        var snapshotImage = ImageResult.FromMemory(snapshot, ColorComponents.RedGreenBlue);
        Assert.Equal((OnvifSim.World.RadarStreamsModel.DefaultWidth, OnvifSim.World.RadarStreamsModel.DefaultHeight),
            (snapshotImage.Width, snapshotImage.Height));
    }

    [Fact]
    public async Task EmptyWorld_HeartbeatsOncePerSecond_AndSynchronizationPointSendsToAllAtOnce()
    {
        int port = Endpoints.PortOf(RadarId)!.Value;
        await using var first = await RadarTestSupport.MetadataClient.PlayAsync(port, RadarId);
        await using var second = await RadarTestSupport.MetadataClient.PlayAsync(port, RadarId);
        foreach (var client in new[] { first, second })
        {
            RadarTestSupport.ValidateAgainstSchema(RadarTestSupport.PacketXml(client.Document));
            Assert.Empty(RadarTestSupport.FrameOf(RadarTestSupport.ParseMetadata(client.Document)).Elements(RadarTestSupport.Tt + "Object"));
        }

        // With nothing to report the track only sends a heartbeat, once a second.
        var stopwatch = Stopwatch.StartNew();
        var firstBeat = first.NextDocumentAsync();
        var secondBeat = second.NextDocumentAsync();
        var beats = await Task.WhenAll(firstBeat, secondBeat).WaitAsync(RadarTestSupport.WaitTimeout);
        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed >= Heartbeat - TimeSpan.FromMilliseconds(HeartbeatSlackMs),
            $"the heartbeat came too soon: {stopwatch.Elapsed.TotalMilliseconds} ms");
        Assert.True(stopwatch.Elapsed <= Heartbeat + TimeSpan.FromSeconds(HeartbeatExtraMaxSeconds),
            $"the heartbeat came too late: {stopwatch.Elapsed.TotalMilliseconds} ms");
        foreach (var document in beats)
        {
            RadarTestSupport.ValidateAgainstSchema(RadarTestSupport.PacketXml(document));
            Assert.Null(RadarTestSupport.FrameOf(RadarTestSupport.ParseMetadata(document)).Element(RadarTestSupport.Tt + "ObjectTree"));
        }

        // One client asks for a synchronization point; both receive a document on the next tick, well
        // before the next heartbeat.
        string body = $"<SetSynchronizationPoint xmlns=\"{RadarOnvifTest.Media2Namespace}\">" +
                      $"<ProfileToken>{RadarTestSupport.ProfileToken}</ProfileToken></SetSynchronizationPoint>";
        var response = await RadarOnvifTest.PostAsync(factory, RadarId, body, path: "media2_service");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        stopwatch.Restart();
        var syncFirst = first.NextDocumentAsync();
        var syncSecond = second.NextDocumentAsync();
        var synchronized = await Task.WhenAll(syncFirst, syncSecond).WaitAsync(RadarTestSupport.WaitTimeout);
        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed <= TimeSpan.FromMilliseconds(SynchronizationMaxMs),
            $"the synchronization document took {stopwatch.Elapsed.TotalMilliseconds} ms, as if only the heartbeat sent it");
        var firstFrame = RadarTestSupport.FrameOf(RadarTestSupport.ParseMetadata(synchronized[0]));
        var secondFrame = RadarTestSupport.FrameOf(RadarTestSupport.ParseMetadata(synchronized[1]));
        Assert.Equal(RadarTestSupport.UtcTimeOf(firstFrame), RadarTestSupport.UtcTimeOf(secondFrame));
        RadarTestSupport.ValidateAgainstSchema(RadarTestSupport.PacketXml(synchronized[0]));
        RadarTestSupport.ValidateAgainstSchema(RadarTestSupport.PacketXml(synchronized[1]));
    }
}
