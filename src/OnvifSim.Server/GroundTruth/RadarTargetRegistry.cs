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
    private readonly WorldStore _store;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _objectIds = new(StringComparer.Ordinal);
    private readonly List<(long Version, GroundTruthDeletion Deletion)> _deletions = [];
    // Metadata sessions observing deletions and the version each one has consumed. History is kept
    // only while an observer still needs it: from the oldest cursor on, and none when no observer is
    // active, because a new subscriber receives a full document of the current world.
    private readonly Dictionary<object, long> _observers = new(ReferenceEqualityComparer.Instance);
    private WorldModel? _world;
    private int _nextId = 1;
    private long _version;

    public RadarTargetRegistry(WorldStore store)
    {
        _store = store;
        store.Changed += OnWorldChanged;
        store.Switched += _ => ResetPeriod();
        store.Reset += ResetPeriod;
        _store.ReadCurrent(world =>
        {
            lock (_gate) SyncLocked(world);
            return true;
        });
    }

    // The version current at this moment.
    public long Version
    {
        get { lock (_gate) return _version; }
    }

    // Observes the active world for one metadata session. Returns null when the passed world is no
    // longer the active one: a stale snapshot must not roll the registry back to an earlier world.
    // A null sinceVersion starts a new observer at the current version with a full document and no
    // older deletions; the observer's cursor then advances to the returned version.
    public TargetRegistrySnapshot? Observe(WorldModel world, long? sinceVersion, object observer)
    {
        return _store.ReadCurrent(active =>
        {
            if (!ReferenceEquals(active, world)) return null;
            lock (_gate)
            {
                SyncLocked(world);
                var deletions = new List<GroundTruthDeletion>();
                if (sinceVersion is { } since)
                    foreach (var (version, deletion) in _deletions)
                        if (version > since) deletions.Add(deletion);
                _observers[observer] = _version;
                PruneDeletionsLocked();
                return new TargetRegistrySnapshot(
                    new Dictionary<string, int>(_objectIds, StringComparer.Ordinal), deletions, _version);
            }
        });
    }

    // Ends an observer's interest in deletion history when its metadata session stops.
    public void Release(object observer)
    {
        lock (_gate)
        {
            if (_observers.Remove(observer)) PruneDeletionsLocked();
        }
    }

    // The id of an object in the active world, or null when it is not a target there.
    public int? ObjectIdOf(string worldId)
    {
        lock (_gate) return _objectIds.TryGetValue(worldId, out int id) ? id : null;
    }

    private void OnWorldChanged(WorldModel world)
    {
        lock (_gate)
        {
            SyncLocked(world);
            PruneDeletionsLocked();
        }
    }

    private void ResetPeriod()
    {
        lock (_gate)
        {
            _objectIds.Clear();
            _deletions.Clear();
            _observers.Clear();
            _nextId = 1;
            _version++;
            _world = null;
        }
    }

    // Drops deletions every active observer has already consumed; with no observers none are needed.
    private void PruneDeletionsLocked()
    {
        if (_observers.Count == 0)
        {
            _deletions.Clear();
            return;
        }
        long oldest = long.MaxValue;
        foreach (long cursor in _observers.Values)
            if (cursor < oldest) oldest = cursor;
        int consumed = 0;
        while (consumed < _deletions.Count && _deletions[consumed].Version <= oldest) consumed++;
        if (consumed > 0) _deletions.RemoveRange(0, consumed);
    }

    // Synchronises the active targets with a world. The world instance is the identity of a world
    // copy: the store builds a new one for every change, so an unchanged instance is already synced.
    private void SyncLocked(WorldModel world)
    {
        if (ReferenceEquals(_world, world)) return;
        _world = world;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in world.Walkers.Select(w => w.Id)
                     .Concat(world.Vehicles.Select(v => v.Id))
                     .Concat(world.Aircraft.Select(a => a.Id)))
        {
            if (!seen.Add(id)) continue;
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
