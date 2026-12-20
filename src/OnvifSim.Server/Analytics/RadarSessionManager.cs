using OnvifSim.GroundTruth;
using OnvifSim.Streaming;
using OnvifSim.World;

namespace OnvifSim.Analytics;

// Owns the metadata sessions of every radar stream/profile, keyed by radar id and stream token: a
// subscriber asks for one and gets a subscription on the radar's current session for that stream,
// created on the spot. The manager only manages lifetimes: it hands out subscriptions, forwards
// SetSynchronizationPoint to the active session and shuts every session down when the world's period
// changes (a switch or a whole-file replacement). ObjectIds live in the world's RadarTargetRegistry
// and are not reset by a session stopping or a radar rebooting.
public sealed class RadarSessionManager
{
    private readonly SceneState _scene;
    private readonly GroundTruthProvider _provider;
    private readonly RadarTargetRegistry _targets;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, RadarSession> _sessions = new(StringComparer.OrdinalIgnoreCase);

    public RadarSessionManager(
        SceneState scene, GroundTruthProvider provider, RadarTargetRegistry targets, TimeProvider time, WorldStore store, ILoggerFactory loggers)
    {
        _scene = scene;
        _provider = provider;
        _targets = targets;
        _time = time;
        _logger = loggers.CreateLogger<RadarSession>();
        store.Switched += _ => ShutdownAll();
        store.Reset += ShutdownAll;
    }

    // Subscribes to the metadata of a radar stream (its profile token), starting a session if none is
    // running; null when the world has no such radar or stream.
    public RadarSession.Subscription? Subscribe(string radarId, string streamToken)
    {
        lock (_gate)
        {
            var radar = _scene.FindRadar(radarId);
            if (radar == null || RadarStreamsModel.Find(radar, streamToken) == null) return null;
            var key = KeyOf(radarId, streamToken);
            if (_sessions.TryGetValue(key, out var existing))
            {
                if (existing.TrySubscribe(out var subscription)) return subscription;
                // The session stopped while it was still in the map (the last subscriber left just now):
                // start a fresh one, never attach to a stopped session.
                _sessions.Remove(key);
            }
            var session = new RadarSession(radarId, streamToken, _scene, _provider, _targets, _time, OnSessionStopped, _logger);
            if (!session.TrySubscribe(out var created)) return null;
            _sessions[key] = session;
            return created;
        }
    }

    // Subscribes to the default legacy profile's metadata, for callers that name no stream.
    public RadarSession.Subscription? Subscribe(string radarId) => Subscribe(radarId, RadarStreamsModel.DefaultToken);

    // Media2 SetSynchronizationPoint for a radar profile: a no-op success when no session is active,
    // because a new connection's first frame is full anyway.
    public void RequestSynchronizationPoint(string radarId, string streamToken = RadarStreamsModel.DefaultToken)
    {
        RadarSession? session;
        lock (_gate) _sessions.TryGetValue(KeyOf(radarId, streamToken), out session);
        session?.RequestSynchronizationPoint();
    }

    // Ends every session (the world is being switched or replaced).
    public void ShutdownAll()
    {
        List<RadarSession> sessions;
        lock (_gate)
        {
            sessions = [.. _sessions.Values];
            _sessions.Clear();
        }
        foreach (var session in sessions) session.Shutdown();
    }

    // Ends all sessions of one radar (SystemReboot): its subscribers end, a later subscriber starts a
    // fresh session; ObjectIds belong to the world registry and are untouched.
    public void ShutdownRadar(string radarId)
    {
        List<RadarSession> sessions;
        lock (_gate)
        {
            sessions = [.. _sessions.Values.Where(s => string.Equals(s.RadarId, radarId, StringComparison.OrdinalIgnoreCase))];
            foreach (var session in sessions) _sessions.Remove(KeyOf(session.RadarId, session.StreamToken));
        }
        foreach (var session in sessions) session.Shutdown();
    }

    // How many sessions are alive, for diagnostics and tests.
    public int ActiveSessionCount
    {
        get { lock (_gate) return _sessions.Count; }
    }

    private void OnSessionStopped(RadarSession session)
    {
        lock (_gate)
        {
            var key = KeyOf(session.RadarId, session.StreamToken);
            if (_sessions.TryGetValue(key, out var current) && ReferenceEquals(current, session))
                _sessions.Remove(key);
        }
    }

    private static string KeyOf(string radarId, string streamToken) => $"{radarId}|{streamToken}";
}
