using OnvifSim.World;

namespace OnvifSim.GroundTruth;

// The frozen view a radar session takes of the registry: the active object ids, the deletions since
// the session's previous view and the registry version the next view starts from.
public sealed record TargetRegistrySnapshot(
    IReadOnlyDictionary<string, int> ObjectIds,
    IReadOnlyList<GroundTruthDeletion> Deletions,
    long Version);

// The moving objects of the active world and the ObjectIds radars report for them. It belongs to the
// world period, not to a radar, a stream or a subscriber: an id exists while its object exists in the
// world, is never reused within the period, and survives paused streams and radar reboots. Ordinary
// world edits (WorldStore.Update) keep the ids of objects that stayed; switching worlds or replacing
// the active world from a file starts a new period with a fresh counter.
public sealed class RadarTargetRegistry
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _objectIds = new(StringComparer.Ordinal);
    private readonly List<(long Version, GroundTruthDeletion Deletion)> _deletions = [];
    private WorldModel? _world;
    private int _nextId = 1;
    private long _version;

    public RadarTargetRegistry(WorldStore store)
    {
        store.Changed += OnWorldChanged;
        store.Switched += _ => ResetPeriod();
        store.Reset += ResetPeriod;
        lock (_gate) SyncLocked(store.Current);
    }

    // The version current at this moment: a new metadata stream starts observing deletions from here,
    // so it does not receive deletions of objects it has never seen.
    public long Version
    {
        get { lock (_gate) return _version; }
    }

    public TargetRegistrySnapshot Observe(WorldModel world, long sinceVersion)
    {
        lock (_gate)
        {
            SyncLocked(world);
            var deletions = new List<GroundTruthDeletion>();
            foreach (var (version, deletion) in _deletions)
                if (version > sinceVersion) deletions.Add(deletion);
            return new TargetRegistrySnapshot(
                new Dictionary<string, int>(_objectIds, StringComparer.Ordinal), deletions, _version);
        }
    }

    // The id of an object in the active world, or null when it is not a target there.
    public int? ObjectIdOf(string worldId)
    {
        lock (_gate) return _objectIds.TryGetValue(worldId, out int id) ? id : null;
    }

    private void OnWorldChanged(WorldModel world)
    {
        lock (_gate) SyncLocked(world);
    }

    private void ResetPeriod()
    {
        lock (_gate)
        {
            _objectIds.Clear();
            _deletions.Clear();
            _nextId = 1;
            _version++;
            _world = null;
        }
    }

    // Synchronises the active targets with a world. The world instance is the identity of a world
    // copy: the store builds a new one for every change, so an unchanged instance is already synced.
    private void SyncLocked(WorldModel world)
    {
        if (ReferenceEquals(_world, world)) return;
        _world = world;
        var present = new List<string>(world.Walkers.Count + world.Vehicles.Count + world.Aircraft.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in world.Walkers.Select(w => w.Id)
                     .Concat(world.Vehicles.Select(v => v.Id))
                     .Concat(world.Aircraft.Select(a => a.Id)))
        {
            if (!seen.Add(id)) continue;
            present.Add(id);
            if (_objectIds.ContainsKey(id)) continue;
            _objectIds[id] = _nextId++;
            _version++;
        }

        foreach (var (id, objectId) in _objectIds.Where(pair => !seen.Contains(pair.Key)).ToList())
        {
            _objectIds.Remove(id);
            _version++;
            _deletions.Add((_version, new GroundTruthDeletion(id, objectId)));
        }
    }
}
