using OnvifSim.Analytics;
using OnvifSim.GroundTruth;
using OnvifSim.World;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace OnvifSim.Tests;

// The radar target registry owns ObjectIds per world period: ordinary edits keep surviving ids,
// removals produce one deletion and ids are never reused; a new period resets the counter.
public class RadarTargetRegistryTests
{
    private const float WorldSize = 100f;
    private const string RadarId = "radar1";

    private static WorldModel World(params string[] walkers)
    {
        var world = new WorldModel
        {
            Terrain = new TerrainModel { Size = WorldSize, Resolution = 1, Heights = [0, 0, 0, 0] },
        };
        world.Radars.Add(new RadarModel { Id = RadarId });
        foreach (var id in walkers)
            world.Walkers.Add(new WalkerModel { Id = id, Route = [new GroundPoint(0, 0)], Speed = 0 });
        return world;
    }

    [Fact]
    public void OrdinaryEdits_KeepIds_AndDeletionsAreReportedOnceAndNeverReused()
    {
        using var dir = new TempDir();
        var store = new WorldStore(dir.Path);
        store.Replace(World("w1", "w2"));
        var registry = new RadarTargetRegistry(store);
        var observer = new object();

        var initial = registry.Observe(store.Current, null, observer)!;
        Assert.Equal(1, initial.ObjectIds["w1"]);
        Assert.Equal(2, initial.ObjectIds["w2"]);
        Assert.Empty(initial.Deletions);

        store.Update(w => w.Walkers.RemoveAll(walker => walker.Id == "w1"));
        var afterRemove = registry.Observe(store.Current, initial.Version, observer)!;
        var deletion = Assert.Single(afterRemove.Deletions);
        Assert.Equal(("w1", 1), (deletion.Uuid, deletion.ObjectId));
        Assert.False(afterRemove.ObjectIds.ContainsKey("w1"));
        Assert.Equal(2, afterRemove.ObjectIds["w2"]);
        Assert.Empty(registry.Observe(store.Current, afterRemove.Version, observer)!.Deletions);

        // The same world id comes back as a new target with a fresh id.
        store.Update(w => w.Walkers.Add(new WalkerModel { Id = "w1", Route = [new GroundPoint(5, 5)], Speed = 0 }));
        var afterReturn = registry.Observe(store.Current, afterRemove.Version, observer)!;
        Assert.Equal(3, afterReturn.ObjectIds["w1"]);
        Assert.Equal(2, afterReturn.ObjectIds["w2"]);
        Assert.Empty(afterReturn.Deletions);
        registry.Release(observer);
    }

    [Fact]
    public void ReplacingTheWorld_StartsANewPeriod()
    {
        using var dir = new TempDir();
        var store = new WorldStore(dir.Path);
        store.Replace(World("w1", "w2"));
        var registry = new RadarTargetRegistry(store);
        var observer = new object();
        var before = registry.Observe(store.Current, null, observer)!;
        Assert.Equal(2, before.ObjectIds["w2"]);

        store.Replace(World("w2", "w3"));

        var after = registry.Observe(store.Current, null, observer)!;
        Assert.Equal(1, after.ObjectIds["w2"]);
        Assert.Equal(2, after.ObjectIds["w3"]);
        Assert.Empty(after.Deletions);
        registry.Release(observer);
    }

    [Fact]
    public void DeletionHistory_IsKeptOnlyForActiveObservers_AndClearedWhenNoneNeedsIt()
    {
        using var dir = new TempDir();
        var store = new WorldStore(dir.Path);
        store.Replace(World("w1", "w2"));
        var registry = new RadarTargetRegistry(store);
        var fast = new object();
        var slow = new object();
        var initial = registry.Observe(store.Current, null, fast)!;
        Assert.NotNull(registry.Observe(store.Current, null, slow));

        store.Update(w => w.Walkers.RemoveAll(walker => walker.Id == "w1"));
        var fastAfter = registry.Observe(store.Current, initial.Version, fast)!;
        Assert.Single(fastAfter.Deletions);

        // The slow observer still has not consumed the deletion, so it is kept for that observer.
        var slowAfter = registry.Observe(store.Current, initial.Version, slow)!;
        Assert.Single(slowAfter.Deletions);

        // Every observer has passed the deletion: a new observer must not see it any more, even if it
        // asks from the start of the period.
        var late = new object();
        Assert.Empty(registry.Observe(store.Current, 0, late)!.Deletions);

        // With no observers left the history is dropped at once; new streams get a full document.
        registry.Release(fast);
        registry.Release(slow);
        registry.Release(late);
        store.Update(w => w.Walkers.RemoveAll(walker => walker.Id == "w2"));
        var fresh = registry.Observe(store.Current, 0, new object())!;
        Assert.Empty(fresh.Deletions);
    }

    [Fact]
    public void Observe_WithAStaleWorldSnapshot_IsRefusedAndDoesNotRollTheRegistryBack()
    {
        using var dir = new TempDir();
        var store = new WorldStore(dir.Path);
        store.Replace(World("w1", "w2"));
        var registry = new RadarTargetRegistry(store);
        var observer = new object();
        var stale = store.Current;
        var initial = registry.Observe(stale, null, observer)!;
        Assert.Equal(1, initial.ObjectIds["w1"]);

        store.Update(w => w.Walkers.RemoveAll(walker => walker.Id == "w1"));

        // The stale world still contains w1. Observing it must not re-register w1 or create a second id.
        Assert.Null(registry.Observe(stale, initial.Version, observer));
        Assert.Null(registry.ObjectIdOf("w1"));
        var after = registry.Observe(store.Current, initial.Version, observer)!;
        var deletion = Assert.Single(after.Deletions);
        Assert.Equal(("w1", 1), (deletion.Uuid, deletion.ObjectId));
        Assert.False(after.ObjectIds.ContainsKey("w1"));
        Assert.Equal(2, after.ObjectIds["w2"]);
        Assert.Empty(registry.Observe(store.Current, after.Version, observer)!.Deletions);
    }

    [Fact]
    public async Task TwoRadars_ShareTheWorldRegistryAndRebootDoesNotResetIds()
    {
        using var dir = new TempDir();
        var world = World("w1");
        world.Radars.Add(new RadarModel { Id = "radar2" });
        var store = new WorldStore(dir.Path);
        store.Replace(world);
        var scene = new SceneState(store);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var provider = new GroundTruthProvider();
        var registry = new RadarTargetRegistry(store);
        var manager = new RadarSessionManager(scene, provider, registry, time, store, NullLoggerFactory.Instance);

        using (var first = manager.Subscribe(RadarId)!)
        using (var second = manager.Subscribe("radar2")!)
        {
            var firstFrame = await first.Frames.ReadAsync().AsTask().WaitAsync(RadarTestSupport.WaitTimeout);
            var secondFrame = await second.Frames.ReadAsync().AsTask().WaitAsync(RadarTestSupport.WaitTimeout);
            var idsA = ObjectIds(firstFrame);
            var idsB = ObjectIds(secondFrame);
            Assert.Equal(idsA, idsB);
            Assert.Equal(1, idsA["w1"]);
        }

        // A radar reboot ends its sessions but does not start a new world period.
        store.Update(w => w.Walkers.Add(new WalkerModel { Id = "w2", Route = [new GroundPoint(0, 0)], Speed = 0 }));
        manager.ShutdownRadar(RadarId);
        using var resumed = manager.Subscribe(RadarId)!;
        var frame = await resumed.Frames.ReadAsync().AsTask().WaitAsync(RadarTestSupport.WaitTimeout);
        var ids = ObjectIds(frame);
        Assert.Equal(1, ids["w1"]);
        Assert.Equal(2, ids["w2"]);
    }

    private static Dictionary<string, int> ObjectIds(RadarFrame frame) =>
        System.Xml.Linq.XDocument.Parse(System.Text.Encoding.UTF8.GetString(frame.Metadata))
            .Descendants(RadarTestSupport.Tt + "Object")
            .ToDictionary(o => o.Attribute("UUID")!.Value, o => int.Parse(o.Attribute("ObjectId")!.Value));
}
