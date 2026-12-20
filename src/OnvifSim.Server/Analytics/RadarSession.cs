using System.Diagnostics;
using OnvifSim.GroundTruth;
using OnvifSim.Onvif;
using OnvifSim.Streaming;
using OnvifSim.World;

namespace OnvifSim.Analytics;

// One metadata tick of a radar profile: the ground-truth document for the world state at one moment,
// with marker boxes measured in the coordinates of that profile's video stream frame. The timestamp
// is the monotonic sample moment used for the metadata RTP track. ObjectCount and DeleteCount let a
// metadata track decide when a document is worth sending without parsing it.
public sealed record RadarFrame(
    DateTimeOffset UtcTime,
    long CaptureTimestamp,
    byte[] Metadata,
    int ObjectCount,
    int DeleteCount,
    bool SynchronizationPoint);

// The metadata producer of one radar stream/profile: the first subscriber starts the loop, the last
// one leaving stops it. It never renders a video frame or encodes video: the target state and marker
// boxes come from the same world model and projection the video stream uses, measured without
// painting pixels. Target identity belongs to the world's RadarTargetRegistry, so a session only
// consumes deletions for the metadata stream it serves.
public sealed class RadarSession
{
    // The metadata stream has its own fixed cadence, independent of any video stream's frame rate.
    public static readonly TimeSpan MetadataInterval = TimeSpan.FromSeconds(0.1);

    private readonly string _radarId;
    private readonly string _streamToken;
    private readonly SceneState _scene;
    private readonly GroundTruthProvider _provider;
    private readonly RadarTargetRegistry _targets;
    private readonly TimeProvider _time;
    private readonly Action<RadarSession> _onStopped;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly List<RadarFrameQueue> _subscribers = [];
    // Identity token of this session in the world's target registry's observer list.
    private readonly object _observer = new();
    private CancellationTokenSource? _cts;
    private bool _stopped;
    private long? _metadataCursor;
    private int _synchronizationPoint;
    // The bounds belong to one world copy and only expand while that world lives: normal motion never
    // shifts the map, and a new world starts from its own bounds.
    private WorldModel? _boundsWorld;
    private RadarBounds _bounds;

    internal RadarSession(
        string radarId, string streamToken, SceneState scene, GroundTruthProvider provider, RadarTargetRegistry targets,
        TimeProvider time, Action<RadarSession> onStopped, ILogger logger)
    {
        _radarId = radarId;
        _streamToken = streamToken;
        _scene = scene;
        _provider = provider;
        _targets = targets;
        _time = time;
        _onStopped = onStopped;
        _logger = logger;
    }

    public string RadarId => _radarId;
    public string StreamToken => _streamToken;

    // Media2 SetSynchronizationPoint: the next tick sends the document at once, even if the stream
    // would wait for a change or the heartbeat. The flag is per session/profile.
    public void RequestSynchronizationPoint() => Interlocked.Exchange(ref _synchronizationPoint, 1);

    public bool TrySubscribe(out Subscription subscription)
    {
        var queue = new RadarFrameQueue();
        lock (_gate)
        {
            if (_stopped)
            {
                subscription = null!;
                return false;
            }
            // A metadata stream that starts now gets a full document of the current targets; it must
            // not be told about deletions that happened before it connected.
            if (_subscribers.Count == 0) _metadataCursor = null;
            _subscribers.Add(queue);
            if (_cts == null)
            {
                _cts = new CancellationTokenSource();
                var token = _cts.Token;
                _ = Task.Run(() => RunAsync(token), CancellationToken.None);
            }
        }
        subscription = new Subscription(this, queue);
        return true;
    }

    // Stops the session and lets every subscriber's stream end: used when the world switches. The
    // manager has already dropped this session, so the manager is not told again.
    public void Shutdown()
    {
        lock (_gate)
        {
            if (_stopped) return;
            _stopped = true;
            _cts?.Cancel();
            _cts = null;
            CompleteAllLocked();
            ResetStateLocked();
        }
        ReleaseObserver();
    }

    private void Unsubscribe(RadarFrameQueue queue)
    {
        bool stopped = false;
        lock (_gate)
        {
            if (!_subscribers.Remove(queue)) return;
            queue.Complete();
            if (_subscribers.Count == 0 && !_stopped)
            {
                _stopped = true;
                _cts?.Cancel();
                _cts = null;
                ResetStateLocked();
                stopped = true;
            }
        }
        if (stopped)
        {
            ReleaseObserver();
            _onStopped(this);
        }
    }

    // Stops a session whose loop ended by itself: the radar or its stream left the world, or a tick failed.
    private void StopFromLoop()
    {
        bool stopped = false;
        lock (_gate)
        {
            if (!_stopped)
            {
                _stopped = true;
                _cts?.Cancel();
                _cts = null;
                CompleteAllLocked();
                ResetStateLocked();
                stopped = true;
            }
        }
        if (stopped)
        {
            ReleaseObserver();
            _onStopped(this);
        }
    }

    private void ReleaseObserver() => _targets.Release(_observer);

    private async Task RunAsync(CancellationToken token)
    {
        _logger.LogInformation("Radar {Radar}/{Stream}: metadata session started", _radarId, _streamToken);
        try
        {
            using var timer = new PeriodicTimer(MetadataInterval, _time);
            do
            {
                RadarFrameQueue[] targets;
                lock (_gate)
                {
                    if (_stopped) return;
                    targets = [.. _subscribers];
                }
                if (targets.Length == 0) continue;
                BuiltFrame built;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var snapshot = _scene.Current;
                    var radar = snapshot.World.Radars.FirstOrDefault(r => string.Equals(r.Id, _radarId, StringComparison.OrdinalIgnoreCase));
                    var stream = radar == null ? null : RadarStreamsModel.Find(radar, _streamToken);
                    if (radar == null || stream == null)
                    {
                        StopFromLoop();
                        return;
                    }
                    // The registry returns null when the snapshot is no longer the active world: the
                    // frame is rebuilt from the current world instead of mixing two world copies.
                    if (BuildFrame(snapshot, stream, Stopwatch.GetTimestamp()) is { } builtFrame)
                    {
                        built = builtFrame;
                        break;
                    }
                }
                lock (_gate)
                {
                    if (_stopped) return;
                    foreach (var queue in targets) queue.PublishMetadata(built.Frame, built.Objects, built.Deleted);
                }
            }
            while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Radar {Radar}/{Stream}: metadata session failed", _radarId, _streamToken);
            StopFromLoop();
        }
        finally
        {
            ReleaseObserver();
        }
        _logger.LogInformation("Radar {Radar}/{Stream}: metadata session stopped", _radarId, _streamToken);
    }

    private sealed record BuiltFrame(
        RadarFrame Frame, IReadOnlyList<RadarDocumentObject> Objects, IReadOnlyList<GroundTruthDeletion> Deleted);

    private BuiltFrame? BuildFrame(SceneState.Snapshot snapshot, StreamModel stream, long captureTimestamp)
    {
        var now = _time.GetUtcNow();
        var world = snapshot.World;
        var capture = _provider.Capture(world, now);
        var bounds = ReferenceEquals(_boundsWorld, world) ? _bounds : RadarMapBounds.For(world);
        bounds = RadarMapBounds.IncludeCurrent(bounds, capture.Objects);
        _bounds = bounds;
        _boundsWorld = world;
        var (width, height) = RadarStreamsModel.ResolutionOf(stream);
        var layout = RadarViewRenderer.Measure(world, capture, width, height, bounds);

        // The layout measures every target of the frame; its boxes only say where the markers belong.
        var boxes = new Dictionary<string, FrameBox>(layout.Markers.Count, StringComparer.Ordinal);
        foreach (var marker in layout.Markers)
        {
            if (!boxes.TryAdd(marker.Object.Id, marker.Box))
                throw new InvalidOperationException($"Radar marker for object '{marker.Object.Id}' was measured twice.");
        }
        foreach (var truth in capture.Objects)
        {
            if (!boxes.ContainsKey(truth.Id))
                throw new InvalidOperationException($"Radar view has no marker for object '{truth.Id}'.");
        }

        long? since;
        lock (_gate) since = _metadataCursor;
        var targets = _targets.Observe(world, since, _observer);
        if (targets == null) return null;
        lock (_gate)
        {
            if (!_stopped) _metadataCursor = targets.Version;
        }
        var deleted = targets.Deletions;

        var documentObjects = new List<RadarDocumentObject>(capture.Objects.Count);
        foreach (var truth in capture.Objects)
        {
            if (!targets.ObjectIds.TryGetValue(truth.Id, out int id))
                throw new InvalidOperationException($"World object '{truth.Id}' has no target id in the active world.");
            documentObjects.Add(new RadarDocumentObject(id, truth, boxes[truth.Id]));
        }

        var metadata = MetadataDocument.WriteRadar(now, documentObjects, deleted);
        bool synchronize = Interlocked.Exchange(ref _synchronizationPoint, 0) != 0;
        var frame = new RadarFrame(now, captureTimestamp, metadata, documentObjects.Count, deleted.Count, synchronize);
        return new BuiltFrame(frame, documentObjects, deleted);
    }

    private void CompleteAllLocked()
    {
        foreach (var queue in _subscribers) queue.Complete();
        _subscribers.Clear();
    }

    private void ResetStateLocked()
    {
        _metadataCursor = null;
        Interlocked.Exchange(ref _synchronizationPoint, 0);
    }

    public sealed class Subscription(RadarSession session, RadarFrameQueue queue) : IDisposable
    {
        public RadarFrameQueue Frames => queue;
        public void Dispose() => session.Unsubscribe(queue);
    }
}
