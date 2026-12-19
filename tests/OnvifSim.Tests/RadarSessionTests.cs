using System.Text;
using System.Threading.Channels;
using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnvifSim.Analytics;
using OnvifSim.GroundTruth;
using OnvifSim.Onvif;
using OnvifSim.World;

namespace OnvifSim.Tests;

// One producer per radar: a session starts with the first subscriber of either track, ticks once per
// frame, gives ObjectIds that are never reused while it lives, carries the session-wide
// SetSynchronizationPoint flag, and stops cleanly so a new subscriber gets a fresh session.
public class RadarSessionTests
{
    private const string RadarId = "radar1";
    private const string RadarName = "virtual radar";
    private const string SecondPersonId = "walker-2";
    private const float WorldSize = 100f;
    private const float WalkerSpeed = 1.4f;
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    // One radar frame at 10 fps: advancing by one period ticks the session exactly once.
    private static readonly TimeSpan TickStep = TimeSpan.FromSeconds(1.0 / OnvifSim.Onvif.Services.RadarMedia.Fps);

    private static (WorldStore Store, GroundTruthProvider Provider, FakeTimeProvider Time, RadarSessionManager Manager) CreateSim(
        TempDir dir, Action<WorldModel>? change = null)
    {
        var world = new WorldModel
        {
            Geo = new GeoModel { Latitude = 39.2, Longitude = -77.35, Elevation = 10 },
            Terrain = new TerrainModel { Size = WorldSize, Resolution = 1, Heights = [0, 0, 0, 0] },
        };
        world.Radars.Add(new RadarModel { Id = RadarId, Name = RadarName });
        change?.Invoke(world);
        var store = new WorldStore(dir.Path);
        store.Replace(world);
        var scene = new SceneState(store);
        var time = new FakeTimeProvider(Start);
        var provider = new GroundTruthProvider();
        var manager = new RadarSessionManager(scene, provider, time, store, NullLoggerFactory.Instance);
        return (store, provider, time, manager);
    }

    private static WalkerModel Walker(string id, float x = 0, float z = 0, float speed = WalkerSpeed) => new()
    {
        Id = id,
        Route = [new GroundPoint(x, z), new GroundPoint(x + 20, z)],
        Speed = speed,
    };

    private static async Task<RadarFrame> FirstFrameAsync(RadarSession.Subscription subscription) =>
        await subscription.Frames.ReadAsync().AsTask().WaitAsync(RadarTestSupport.WaitTimeout);

    // Waits for the loop to arm its timer, advances the fake clock and reads one frame from every
    // subscription, all from the same tick.
    private static async Task<RadarFrame[]> NextTickAsync(FakeTimeProvider time, params RadarSession.Subscription[] subscriptions)
    {
        await Task.Delay(50);
        time.Advance(TickStep);
        var reads = subscriptions.Select(s => s.Frames.ReadAsync().AsTask()).ToArray();
        return await Task.WhenAll(reads).WaitAsync(RadarTestSupport.WaitTimeout);
    }

    private static XElement XmlFrame(RadarFrame frame) =>
        RadarTestSupport.FrameOf(XDocument.Parse(Encoding.UTF8.GetString(frame.Metadata!)));

    private static Dictionary<string, int> ObjectIds(XElement frame) =>
        frame.Elements(RadarTestSupport.Tt + "Object")
            .ToDictionary(o => o.Attribute("UUID")!.Value, o => int.Parse(o.Attribute("ObjectId")!.Value));

    [Fact]
    public async Task FirstFrameIsImmediateAndFull_AndVideoAndMetadataShareOneTick()
    {
        using var dir = new TempDir();
        var (_, _, time, manager) = CreateSim(dir, w =>
        {
            w.Walkers.Add(Walker(RadarTestSupport.PersonId, -10, 0));
            w.Vehicles.Add(new VehicleModel { Id = RadarTestSupport.CarId, Route = [new GroundPoint(10, 0), new GroundPoint(20, 0)], Speed = 8 });
        });

        using var metadata = manager.Subscribe(RadarId, RadarTrack.Metadata);
        Assert.NotNull(metadata);
        var first = await FirstFrameAsync(metadata!);
        Assert.Equal(Start, first.UtcTime);
        Assert.NotNull(first.Metadata);
        Assert.Null(first.Jpeg); // only metadata is watched, so no video is encoded
        Assert.Equal(2, first.ObjectCount);
        Assert.Equal(0, first.DeleteCount);
        Assert.Equal(Start, RadarTestSupport.UtcTimeOf(XmlFrame(first)));
        RadarTestSupport.ValidateAgainstSchema(first.Metadata!);

        using var video = manager.Subscribe(RadarId, RadarTrack.Video);
        Assert.NotNull(video);
        var frames = await NextTickAsync(time, metadata!, video!);
        var metadataFrame = frames[0];
        var videoFrame = frames[1];
        Assert.Same(metadataFrame, videoFrame);
        Assert.NotNull(metadataFrame.Jpeg);
        Assert.NotNull(metadataFrame.Metadata);
        Assert.Equal(metadataFrame.CaptureTimestamp, videoFrame.CaptureTimestamp);
        Assert.Equal(metadataFrame.UtcTime, videoFrame.UtcTime);
        Assert.Equal(metadataFrame.UtcTime, RadarTestSupport.UtcTimeOf(XmlFrame(metadataFrame)));
        Assert.True(metadataFrame.CaptureTimestamp > first.CaptureTimestamp, "the second tick is later on the capture grid");
        RadarTestSupport.ValidateAgainstSchema(metadataFrame.Metadata!);
    }

    [Fact]
    public async Task ObjectIds_StayWhilePresent_AreNotReused_AndReturningUuidGetsANewId()
    {
        using var dir = new TempDir();
        var (store, _, time, manager) = CreateSim(dir, w =>
        {
            w.Walkers.Add(Walker(RadarTestSupport.PersonId));
            w.Walkers.Add(Walker(SecondPersonId, 5, 5));
        });
        using var subscription = manager.Subscribe(RadarId, RadarTrack.Metadata)!;
        var first = ObjectIds(XmlFrame(await FirstFrameAsync(subscription)));
        Assert.Equal([1, 2], first.Values.Order());
        Assert.Equal([RadarTestSupport.PersonId, SecondPersonId], first.Keys.Order());

        // The first walker leaves: its ObjectId is deleted and never handed out again.
        store.Update(w => w.Walkers.RemoveAll(walker => walker.Id == RadarTestSupport.PersonId));
        var leaveFrame = (await NextTickAsync(time, subscription))[0];
        var afterLeave = XmlFrame(leaveFrame);
        var deleted = Assert.Single(afterLeave.Element(RadarTestSupport.Tt + "ObjectTree")!.Elements(RadarTestSupport.Tt + "Delete"));
        Assert.Equal(RadarTestSupport.PersonId, deleted.Attribute("UUID")!.Value);
        Assert.Equal(first[RadarTestSupport.PersonId].ToString(), deleted.Attribute("ObjectId")!.Value);
        var remaining = ObjectIds(afterLeave);
        Assert.Equal(first[SecondPersonId], remaining[SecondPersonId]);

        // The same world id comes back: same UUID, a fresh ObjectId.
        store.Update(w => w.Walkers.Add(Walker(RadarTestSupport.PersonId)));
        var afterReturn = XmlFrame((await NextTickAsync(time, subscription))[0]);
        var returned = ObjectIds(afterReturn);
        Assert.Equal(3, returned[RadarTestSupport.PersonId]);
        Assert.NotEqual(first[RadarTestSupport.PersonId], returned[RadarTestSupport.PersonId]);
        Assert.Equal(first[SecondPersonId], returned[SecondPersonId]);
        RadarTestSupport.ValidateAgainstSchema(leaveFrame.Metadata!);
    }

    [Fact]
    public async Task SetSynchronizationPoint_ReachesEverySubscriber_AndKeepsObjectIds()
    {
        using var dir = new TempDir();
        var (_, _, time, manager) = CreateSim(dir, w => w.Walkers.Add(Walker(RadarTestSupport.PersonId)));
        using var first = manager.Subscribe(RadarId, RadarTrack.Metadata)!;
        using var second = manager.Subscribe(RadarId, RadarTrack.Metadata)!;
        await FirstFrameAsync(first);
        await FirstFrameAsync(second);

        var ids = ObjectIds(XmlFrame((await NextTickAsync(time, first, second))[0]));
        Assert.Equal(1, ids[RadarTestSupport.PersonId]);

        manager.RequestSynchronizationPoint(RadarId);
        var synchronized = await NextTickAsync(time, first, second);
        Assert.Same(synchronized[0], synchronized[1]);
        Assert.True(synchronized[0].SynchronizationPoint);
        Assert.Equal(ids, ObjectIds(XmlFrame(synchronized[0])));

        var next = await NextTickAsync(time, first, second);
        Assert.False(next[0].SynchronizationPoint);
    }

    [Fact]
    public async Task LastSubscriberLeavingStopsTheSession_AndTheNextSubscriberStartsAFreshOne()
    {
        using var dir = new TempDir();
        var (_, _, time, manager) = CreateSim(dir, w => w.Walkers.Add(Walker(RadarTestSupport.PersonId)));

        var first = manager.Subscribe(RadarId, RadarTrack.Metadata)!;
        Assert.Equal(1, manager.ActiveSessionCount);
        var firstFrame = await FirstFrameAsync(first);
        Assert.Equal(1, ObjectIds(XmlFrame(firstFrame))[RadarTestSupport.PersonId]);
        first.Dispose();
        Assert.Equal(0, manager.ActiveSessionCount);

        using var second = manager.Subscribe(RadarId, RadarTrack.Metadata)!;
        Assert.Equal(1, manager.ActiveSessionCount);
        var newSessionFrame = await FirstFrameAsync(second);
        Assert.Equal(1, ObjectIds(XmlFrame(newSessionFrame))[RadarTestSupport.PersonId]);

        // One loop: advancing the clock once gives one frame, and no second frame arrives until the
        // clock advances again.
        var tick = (await NextTickAsync(time, second))[0];
        Assert.NotNull(tick.Metadata);
        var waiting = second.Frames.ReadAsync().AsTask();
        await Task.Delay(150);
        Assert.False(waiting.IsCompleted, "a second loop ticked without the clock advancing");
        second.Dispose();
        await Assert.ThrowsAnyAsync<Exception>(() => waiting);
        Assert.Equal(0, manager.ActiveSessionCount);
    }

    [Fact]
    public async Task RapidUnsubscribeAndResubscribe_NeverLeavesTwoSessionsForOneRadar()
    {
        using var dir = new TempDir();
        var (_, _, _, manager) = CreateSim(dir, w => w.Walkers.Add(Walker(RadarTestSupport.PersonId)));

        for (int attempt = 0; attempt < 20; attempt++)
        {
            using var subscription = manager.Subscribe(RadarId, RadarTrack.Metadata);
            Assert.NotNull(subscription);
            Assert.Equal(1, manager.ActiveSessionCount);
            var frame = await FirstFrameAsync(subscription!);
            Assert.Equal(1, ObjectIds(XmlFrame(frame))[RadarTestSupport.PersonId]);
        }
        Assert.Equal(0, manager.ActiveSessionCount);
    }

    [Fact]
    public async Task RadarLeavingTheWorld_EndsItsSession()
    {
        using var dir = new TempDir();
        var (store, _, time, manager) = CreateSim(dir, w => w.Walkers.Add(Walker(RadarTestSupport.PersonId)));
        var subscription = manager.Subscribe(RadarId, RadarTrack.Metadata)!;
        await FirstFrameAsync(subscription);

        store.Update(w => w.Radars.Clear());
        await Task.Delay(50);
        time.Advance(TickStep);

        await Assert.ThrowsAsync<ChannelClosedException>(() => subscription.Frames.ReadAsync().AsTask().WaitAsync(RadarTestSupport.WaitTimeout));
        Assert.Equal(0, manager.ActiveSessionCount);
    }

    [Fact]
    public async Task SampleFrameAndStream_AreValidByOfficialXsd_AndHaveOneStructure()
    {
        var sample = MetadataDocument.WriteSampleFrame();
        RadarTestSupport.ValidateAgainstSchema(sample);

        using var dir = new TempDir();
        var (store, _, time, manager) = CreateSim(dir, w =>
        {
            w.Walkers.Add(Walker(RadarTestSupport.PersonId, -10, 0));
            w.Vehicles.Add(new VehicleModel { Id = RadarTestSupport.CarId, Route = [new GroundPoint(10, 0), new GroundPoint(20, 0)], Speed = 8 });
        });
        using var subscription = manager.Subscribe(RadarId, RadarTrack.Metadata)!;
        var live = (await FirstFrameAsync(subscription)).Metadata!;
        RadarTestSupport.ValidateAgainstSchema(live);

        // A document carrying a deletion is valid too.
        store.Update(w => w.Vehicles.Clear());
        var deleted = (await NextTickAsync(time, subscription))[0].Metadata!;
        RadarTestSupport.ValidateAgainstSchema(deleted);
        Assert.Contains("Delete", Encoding.UTF8.GetString(deleted));

        var sampleRoot = XDocument.Parse(Encoding.UTF8.GetString(sample)).Root!;
        var streamRoot = XDocument.Parse(Encoding.UTF8.GetString(live)).Root!;
        Assert.Equal(Structure(sampleRoot), Structure(streamRoot));
        var samplePerson = sampleRoot.Descendants(RadarTestSupport.Tt + "Object").First();
        var streamPerson = streamRoot.Descendants(RadarTestSupport.Tt + "Object").First();
        Assert.Equal(Structure(samplePerson), Structure(streamPerson));

        // Negative control: the schema rejects a class outside the ONVIF enumeration.
        string invalid = Encoding.UTF8.GetString(live).Replace(">Human<", ">Bogus<", StringComparison.Ordinal);
        Assert.ThrowsAny<Exception>(() => RadarTestSupport.ValidateAgainstSchema(invalid));
    }

    [Fact]
    public async Task AnUnreadDeletion_IsCarriedIntoTheNextMetadataFrame()
    {
        using var dir = new TempDir();
        var (store, _, time, manager) = CreateSim(dir, w => w.Walkers.Add(Walker(RadarTestSupport.PersonId)));
        using var metadata = manager.Subscribe(RadarId, RadarTrack.Metadata)!;
        var first = ObjectIds(XmlFrame(await FirstFrameAsync(metadata)));
        using var video = manager.Subscribe(RadarId, RadarTrack.Video)!;

        store.Update(w => w.Walkers.RemoveAll(w => w.Id == RadarTestSupport.PersonId));
        // Two ticks pass while the metadata subscriber reads nothing: the first frame has the deletion,
        // the second replaces it. The deletion must survive in the frame the subscriber finally reads.
        await NextTickAsync(time, video);
        await NextTickAsync(time, video);

        var frame = await FirstFrameAsync(metadata);
        Assert.Equal(1, frame.DeleteCount);
        var document = XmlFrame(frame);
        var deleted = Assert.Single(document.Element(RadarTestSupport.Tt + "ObjectTree")!.Elements(RadarTestSupport.Tt + "Delete"));
        Assert.Equal(RadarTestSupport.PersonId, deleted.Attribute("UUID")!.Value);
        Assert.Equal(first[RadarTestSupport.PersonId].ToString(), deleted.Attribute("ObjectId")!.Value);
        Assert.Empty(ObjectIds(document));
    }

    [Fact]
    public async Task AnObjectLeavingThePicture_IsDeleted_AndGetsAFreshIdWhenItReturns()
    {
        using var dir = new TempDir();
        var (store, _, time, manager) = CreateSim(dir, w => w.Walkers.Add(Walker(RadarTestSupport.PersonId)));
        using var subscription = manager.Subscribe(RadarId, RadarTrack.Metadata)!;
        var first = ObjectIds(XmlFrame(await FirstFrameAsync(subscription)));
        int originalId = first[RadarTestSupport.PersonId];

        // Still in the world, but far outside the rendered terrain and so outside the picture.
        store.Update(w => w.Walkers.Single(walker => walker.Id == RadarTestSupport.PersonId).Route =
            [new GroundPoint(1000, 0), new GroundPoint(1000, 0)]);
        var left = (await NextTickAsync(time, subscription))[0];
        var leftDocument = XmlFrame(left);
        Assert.Empty(ObjectIds(leftDocument));
        var deleted = Assert.Single(leftDocument.Element(RadarTestSupport.Tt + "ObjectTree")!.Elements(RadarTestSupport.Tt + "Delete"));
        Assert.Equal(RadarTestSupport.PersonId, deleted.Attribute("UUID")!.Value);
        Assert.Equal(originalId.ToString(), deleted.Attribute("ObjectId")!.Value);

        // Back in view: the same world UUID returns with a new ObjectId, never the deleted one.
        store.Update(w => w.Walkers.Single(walker => walker.Id == RadarTestSupport.PersonId).Route =
            [new GroundPoint(0, 0), new GroundPoint(20, 0)]);
        var returned = ObjectIds(XmlFrame((await NextTickAsync(time, subscription))[0]));
        Assert.NotEqual(originalId, returned[RadarTestSupport.PersonId]);
    }

    // Element and attribute names, recursively, without values: the shape a client reads.
    private static string Structure(XElement element) =>
        $"{element.Name.LocalName}(" +
        $"{string.Join(",", element.Attributes().Select(a => a.Name.LocalName).Order())})" +
        $"[{string.Join(",", element.Elements().Select(Structure))}]";
}
