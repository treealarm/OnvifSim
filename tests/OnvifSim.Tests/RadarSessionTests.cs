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
// frame, carries the session-wide SetSynchronizationPoint flag and stops cleanly when the last
// subscriber leaves. ObjectIds belong to the world's target registry and survive session pauses.
public class RadarSessionTests
{
    private const string RadarId = "radar1";
    private const string RadarName = "virtual radar";
    private const string SecondPersonId = "walker-2";
    private const float WorldSize = 100f;
    private const float WalkerSpeed = 1.4f;
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    // One radar frame at 10 fps: advancing by one period ticks the session exactly once.
    private static readonly TimeSpan TickStep = RadarSession.MetadataInterval;

    private static (WorldStore Store, GroundTruthProvider Provider, FakeTimeProvider Time, RadarSessionManager Manager) CreateSim(
        TempDir dir, Action<WorldModel>? change = null, float worldSize = WorldSize)
    {
        var world = new WorldModel
        {
            Geo = new GeoModel { Latitude = 39.2, Longitude = -77.35, Elevation = 10 },
            Terrain = new TerrainModel { Size = worldSize, Resolution = 1, Heights = [0, 0, 0, 0] },
        };
        world.Radars.Add(new RadarModel { Id = RadarId, Name = RadarName });
        change?.Invoke(world);
        var store = new WorldStore(dir.Path);
        store.Replace(world);
        var scene = new SceneState(store);
        var time = new FakeTimeProvider(Start);
        var provider = new GroundTruthProvider();
        var targets = new RadarTargetRegistry(store);
        var manager = new RadarSessionManager(scene, provider, targets, time, store, NullLoggerFactory.Instance);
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
        RadarTestSupport.FrameOf(XDocument.Parse(Encoding.UTF8.GetString(frame.Metadata)));

    private static Dictionary<string, int> ObjectIds(XElement frame) =>
        frame.Elements(RadarTestSupport.Tt + "Object")
            .ToDictionary(o => o.Attribute("UUID")!.Value, o => int.Parse(o.Attribute("ObjectId")!.Value));

    [Fact]
    public async Task FirstFrameIsImmediateAndFull_AndSubscribersShareOneTick()
    {
        using var dir = new TempDir();
        var (_, _, time, manager) = CreateSim(dir, w =>
        {
            w.Walkers.Add(Walker(RadarTestSupport.PersonId, -10, 0));
            w.Vehicles.Add(new VehicleModel { Id = RadarTestSupport.CarId, Route = [new GroundPoint(10, 0), new GroundPoint(20, 0)], Speed = 8 });
        });

        using var metadata = manager.Subscribe(RadarId)!;
        Assert.NotNull(metadata);
        var first = await FirstFrameAsync(metadata);
        Assert.Equal(Start, first.UtcTime);
        Assert.Equal(2, first.ObjectCount);
        Assert.Equal(0, first.DeleteCount);
        Assert.Equal(Start, RadarTestSupport.UtcTimeOf(XmlFrame(first)));
        RadarTestSupport.ValidateAgainstSchema(first.Metadata);

        using var second = manager.Subscribe(RadarId)!;
        Assert.NotNull(second);
        var frames = await NextTickAsync(time, metadata, second);
        Assert.Same(frames[0], frames[1]);
        Assert.Equal(frames[0].CaptureTimestamp, frames[1].CaptureTimestamp);
        Assert.Equal(frames[0].UtcTime, frames[1].UtcTime);
        Assert.Equal(Start + TickStep, frames[0].UtcTime);
        Assert.True(frames[0].CaptureTimestamp > first.CaptureTimestamp, "the second tick is later than the first");
        RadarTestSupport.ValidateAgainstSchema(frames[0].Metadata);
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
        using var subscription = manager.Subscribe(RadarId)!;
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
        using var first = manager.Subscribe(RadarId)!;
        using var second = manager.Subscribe(RadarId)!;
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
    public async Task PausedStream_StopsTheSession_ButKeepsObjectIdsAcrossSubscribers()
    {
        using var dir = new TempDir();
        var (store, _, time, manager) = CreateSim(dir, w =>
        {
            w.Walkers.Add(Walker(RadarTestSupport.PersonId));
            w.Walkers.Add(Walker(SecondPersonId, 5, 5));
        });

        var first = manager.Subscribe(RadarId)!;
        Assert.Equal(1, manager.ActiveSessionCount);
        var firstFrame = await FirstFrameAsync(first);
        var ids = ObjectIds(XmlFrame(firstFrame));
        Assert.Equal([1, 2], ids.Values.Order());
        first.Dispose();
        Assert.Equal(0, manager.ActiveSessionCount);

        // An object added while nobody watches continues the world's counter; existing ids stay.
        store.Update(w => w.Walkers.Add(Walker("walker-3", -5, -5)));
        using var second = manager.Subscribe(RadarId)!;
        Assert.Equal(1, manager.ActiveSessionCount);
        var secondFrame = ObjectIds(XmlFrame(await FirstFrameAsync(second)));
        Assert.Equal(ids[RadarTestSupport.PersonId], secondFrame[RadarTestSupport.PersonId]);
        Assert.Equal(ids[SecondPersonId], secondFrame[SecondPersonId]);
        Assert.Equal(3, secondFrame["walker-3"]);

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
    public async Task ConcurrentWorldUpdates_DuringFrameBuild_ReportEachDeletionOnce()
    {
        using var dir = new TempDir();
        var (store, _, time, manager) = CreateSim(dir, w =>
        {
            w.Walkers.Add(Walker(RadarTestSupport.PersonId));
            for (int i = 0; i < 100; i++)
                w.Walkers.Add(Walker($"extra-{i}", i % 10, i / 10, 0));
        });
        using var subscription = manager.Subscribe(RadarId)!;
        await FirstFrameAsync(subscription);

        using var stop = new CancellationTokenSource();
        var updater = Task.Run(async () =>
        {
            for (int i = 0; i < 100 && !stop.IsCancellationRequested; i++)
            {
                string id = $"extra-{i}";
                store.Update(w => w.Walkers.RemoveAll(walker => walker.Id == id));
                await Task.Delay(5);
            }
        });
        var deleted = new Dictionary<string, int>(StringComparer.Ordinal);
        int stableId = 0;
        try
        {
            for (int tick = 0; tick < 15; tick++)
            {
                var frame = XmlFrame((await NextTickAsync(time, subscription))[0]);
                var objects = frame.Elements(RadarTestSupport.Tt + "Object").ToList();
                var stable = objects.Single(o => o.Attribute("UUID")!.Value == RadarTestSupport.PersonId);
                int id = int.Parse(stable.Attribute("ObjectId")!.Value);
                if (stableId == 0) stableId = id;
                Assert.Equal(stableId, id);
                foreach (var deletion in frame.Element(RadarTestSupport.Tt + "ObjectTree")?.Elements(RadarTestSupport.Tt + "Delete") ?? [])
                {
                    string uuid = deletion.Attribute("UUID")!.Value;
                    int objectId = int.Parse(deletion.Attribute("ObjectId")!.Value);
                    // A stale world snapshot must never make the same target disappear twice.
                    Assert.True(deleted.TryAdd(uuid, objectId), $"Target {uuid} was deleted more than once.");
                }
            }
        }
        finally
        {
            stop.Cancel();
            await updater;
        }
    }

    [Fact]
    public async Task RapidUnsubscribeAndResubscribe_NeverLeavesTwoSessionsForOneRadar()
    {
        using var dir = new TempDir();
        var (_, _, _, manager) = CreateSim(dir, w => w.Walkers.Add(Walker(RadarTestSupport.PersonId)));

        for (int attempt = 0; attempt < 20; attempt++)
        {
            using var subscription = manager.Subscribe(RadarId);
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
        var subscription = manager.Subscribe(RadarId)!;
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
        using var subscription = manager.Subscribe(RadarId)!;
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
        using var metadata = manager.Subscribe(RadarId)!;
        var first = ObjectIds(XmlFrame(await FirstFrameAsync(metadata)));

        store.Update(w => w.Walkers.RemoveAll(w => w.Id == RadarTestSupport.PersonId));
        // Two ticks pass while the metadata subscriber reads nothing: the first frame has the deletion,
        // the second replaces it. The deletion must survive in the frame the subscriber finally reads.
        await Task.Delay(50);
        time.Advance(TickStep);
        await Task.Delay(50);
        time.Advance(TickStep);

        var frame = await FirstFrameAsync(metadata);
        Assert.Equal(1, frame.DeleteCount);
        var document = XmlFrame(frame);
        var deleted = Assert.Single(document.Element(RadarTestSupport.Tt + "ObjectTree")!.Elements(RadarTestSupport.Tt + "Delete"));
        Assert.Equal(RadarTestSupport.PersonId, deleted.Attribute("UUID")!.Value);
        Assert.Equal(first[RadarTestSupport.PersonId].ToString(), deleted.Attribute("ObjectId")!.Value);
        Assert.Empty(ObjectIds(document));
    }

    [Fact]
    public async Task OverlappingMarkers_StayInTheDocumentWithDistinctIds()
    {
        using var dir = new TempDir();
        var (_, _, time, manager) = CreateSim(dir, w =>
        {
            w.Walkers.Add(Walker(RadarTestSupport.PersonId, 0, 0));
            w.Walkers.Add(Walker(SecondPersonId, 0, 0));
        });
        using var subscription = manager.Subscribe(RadarId)!;
        var first = ObjectIds(XmlFrame(await FirstFrameAsync(subscription)));
        Assert.Equal([1, 2], first.Values.Order());
        Assert.Equal(2, first.Count);

        var next = ObjectIds(XmlFrame((await NextTickAsync(time, subscription))[0]));
        Assert.Equal(first, next);
    }

    [Fact]
    public async Task MovingObject_KeepsTheSameMapScale_AndANewObjectOutsideExpandsItBeforeDrawing()
    {
        using var dir = new TempDir();
        var (store, _, time, manager) = CreateSim(dir, w =>
        {
            w.Walkers.Add(new WalkerModel
            {
                Id = RadarTestSupport.PersonId,
                Route = [new GroundPoint(-20, 0), new GroundPoint(20, 0)],
                Speed = 2,
            });
        }, worldSize: 10f);
        using var subscription = manager.Subscribe(RadarId)!;

        var first = XmlFrame(await FirstFrameAsync(subscription));
        var second = XmlFrame((await NextTickAsync(time, subscription))[0]);
        var firstBox = BoxOf(first, RadarTestSupport.PersonId);
        var secondBox = BoxOf(second, RadarTestSupport.PersonId);
        // Moving along the route does not change the map bounds: marker size and scale stay the same.
        Assert.Equal(firstBox.Right - firstBox.Left, secondBox.Right - secondBox.Left, 4);
        Assert.Equal(firstBox.Top - firstBox.Bottom, secondBox.Top - secondBox.Bottom, 4);
        Assert.NotEqual(firstBox.Left, secondBox.Left, 4);

        // A new object far outside the old bounds expands them before the next frame is drawn.
        store.Update(w => w.Walkers.Add(Walker("walker-far", 300, 0)));
        var expanded = XmlFrame((await NextTickAsync(time, subscription))[0]);
        var farBox = BoxOf(expanded, "walker-far");
        Assert.InRange(farBox.Left, -1f, 1f);
        Assert.InRange(farBox.Right, -1f, 1f);
        Assert.True(farBox.Left < 0.9f && farBox.Right > -0.9f);
        Assert.Equal(2, ObjectIds(expanded).Count);
    }

    private static FrameBox BoxOf(XElement frame, string uuid)
    {
        var obj = frame.Elements(RadarTestSupport.Tt + "Object").Single(o => o.Attribute("UUID")!.Value == uuid);
        var bounds = obj.Descendants(RadarTestSupport.Tt + "BoundingBox").Single();
        float Attr(string name) => float.Parse(bounds.Attribute(name)!.Value, System.Globalization.CultureInfo.InvariantCulture);
        return new FrameBox(Attr("left"), Attr("top"), Attr("right"), Attr("bottom"));
    }

    [Fact]
    public async Task WholeWorldReplacement_StartsANewIdPeriod_AndServesTheFullDocument()
    {
        using var dir = new TempDir();
        var (store, _, _, manager) = CreateSim(dir, w =>
        {
            w.Walkers.Add(Walker(RadarTestSupport.PersonId));
            w.Walkers.Add(Walker(SecondPersonId, 5, 5));
        });
        var old = manager.Subscribe(RadarId)!;
        Assert.Equal([1, 2], ObjectIds(XmlFrame(await FirstFrameAsync(old))).Values.Order());
        old.Dispose();

        var replacement = new WorldModel
        {
            Geo = new GeoModel { Latitude = 39.2, Longitude = -77.35, Elevation = 10 },
            Terrain = new TerrainModel { Size = WorldSize, Resolution = 1, Heights = [0, 0, 0, 0] },
        };
        replacement.Radars.Add(new RadarModel { Id = RadarId, Name = RadarName });
        replacement.Walkers.Add(Walker(SecondPersonId, 2, 2));
        store.Replace(replacement);

        using var fresh = manager.Subscribe(RadarId)!;
        var frame = ObjectIds(XmlFrame(await FirstFrameAsync(fresh)));
        // Same world id, new period: the counter starts again from one.
        Assert.Equal(1, frame[SecondPersonId]);
        Assert.Single(frame);
    }

    // Element and attribute names, recursively, without values: the shape a client reads.
    private static string Structure(XElement element) =>
        $"{element.Name.LocalName}(" +
        $"{string.Join(",", element.Attributes().Select(a => a.Name.LocalName).Order())})" +
        $"[{string.Join(",", element.Elements().Select(Structure))}]";
}
