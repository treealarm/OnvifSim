using OnvifSim.GroundTruth;
using OnvifSim.Onvif.Services;
using OnvifSim.Streaming;
using OnvifSim.World;

namespace OnvifSim.Analytics;

// Owns the radar sessions, one per radar id: a subscriber asks for one and gets a subscription on the
// radar's current session, created on the spot. The manager only manages lifetimes: it hands out
// subscriptions, forwards SetSynchronizationPoint to the active session, renders a snapshot and
// shuts every session down when the world's period changes (a switch or a whole-file replacement),
// so streams of the old period end. ObjectIds live in the world's RadarTargetRegistry and are not
// reset by a session stopping or a radar rebooting.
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

    // Subscribes to a track of the radar's session, starting a session if none is running; null when
    // the world has no such radar.
    public RadarSession.Subscription? Subscribe(string radarId, RadarTrack track)
    {
        lock (_gate)
        {
            if (_scene.FindRadar(radarId) == null) return null;
            if (_sessions.TryGetValue(radarId, out var existing))
            {
                if (existing.TrySubscribe(track, out var subscription)) return subscription;
                // The session stopped while it was still in the map (the last subscriber left just now):
                // start a fresh one, never attach to a stopped session.
                _sessions.Remove(radarId);
            }
            var session = new RadarSession(radarId, _scene, _provider, _targets, _time, OnSessionStopped, _logger);
            if (!session.TrySubscribe(track, out var created)) return null;
            _sessions[radarId] = session;
            return created;
        }
    }

    // Media2 SetSynchronizationPoint for a radar: a no-op success when no session is active, because a
    // new connection's first frame is full anyway.
    public void RequestSynchronizationPoint(string radarId)
    {
        RadarSession? session;
        lock (_gate) _sessions.TryGetValue(radarId, out session);
        session?.RequestSynchronizationPoint();
    }

    // Ends every session (the world is being switched). Subscribers see their channels complete and
    // their RTSP sessions end; new subscriptions start new sessions with fresh counters.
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

    // Ends the one radar's session (SystemReboot): its subscribers end, a later subscriber starts a
    // fresh session with ObjectIds counted from one again.
    public void ShutdownRadar(string radarId)
    {
        RadarSession? session;
        lock (_gate)
        {
            _sessions.TryGetValue(radarId, out session);
            _sessions.Remove(radarId);
        }
        session?.Shutdown();
    }

    // The synthetic top-down JPEG of the radar's view at the current moment, for snapshot.jpg.
    public byte[]? Snapshot(string radarId)
    {
        var snapshot = _scene.Current;
        if (!snapshot.World.Radars.Any(r => string.Equals(r.Id, radarId, StringComparison.OrdinalIgnoreCase))) return null;
        var now = _time.GetUtcNow();
        var capture = _provider.Capture(snapshot.World, now);
        var view = RadarViewRenderer.Render(snapshot.World, capture, RadarMedia.Width, RadarMedia.Height);
        return JpegEncoder.Encode(view.Frame, RadarMedia.Quality);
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
            if (_sessions.TryGetValue(session.RadarId, out var current) && ReferenceEquals(current, session))
                _sessions.Remove(session.RadarId);
        }
    }
}
