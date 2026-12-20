using System.Diagnostics;
using OnvifSim.GroundTruth;
using OnvifSim.Onvif;
using OnvifSim.Onvif.Services;
using OnvifSim.Streaming;
using OnvifSim.World;

namespace OnvifSim.Analytics;

// Which track of a radar a subscriber watches.
public enum RadarTrack { Video, Metadata }

// One tick of a radar session: video and metadata built from the same world snapshot at the same
// moment, so both carry the same UtcTime and capture timestamp. Jpeg is null when nobody watches
// video, Metadata when nobody watches metadata; ObjectCount and DeleteCount let a metadata track
// decide when a document is worth sending without parsing it.
public sealed record RadarFrame(
    DateTimeOffset UtcTime,
    long CaptureTimestamp,
    byte[]? Jpeg,
    byte[]? Metadata,
    int ObjectCount,
    int DeleteCount,
    bool SynchronizationPoint);

// The one producer of radar frames: the first subscriber of any track starts the loop, the last one
// leaving stops it. Every tick takes one world snapshot and one moment, captures the ground truth,
// renders the synthetic view once, encodes video and builds the XML only for the tracks that are
// watched, and publishes one frame to everyone.
//
// The targets and their ObjectIds belong to the world's RadarTargetRegistry, never to this session:
// every object the world has is captured and drawn, and the document lists all of them whether or
// not a marker was visible or anybody was watching. The session only consumes the registry's
// deletions when a metadata track is connected, so a metadata gap is bridged by the queue.
public sealed class RadarSession
{
    private readonly string _radarId;
    private readonly SceneState _scene;
    private readonly GroundTruthProvider _provider;
    private readonly RadarTargetRegistry _targets;
    private readonly TimeProvider _time;
    private readonly Action<RadarSession> _onStopped;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly List<RadarFrameQueue> _videoSubscribers = [];
    private readonly List<RadarFrameQueue> _metadataSubscribers = [];
    private readonly RadarMapLayer _mapLayer = new();
    private CancellationTokenSource? _cts;
    private bool _stopped;
    private long? _metadataCursor;
    private int _synchronizationPoint;
    // The bounds belong to one world copy and only expand while that world lives: normal motion never
    // shifts the map, and a new world starts from its own bounds.
    private WorldModel? _boundsWorld;
    private RadarBounds _bounds;

    internal RadarSession(
        string radarId, SceneState scene, GroundTruthProvider provider, RadarTargetRegistry targets, TimeProvider time,
        Action<RadarSession> onStopped, ILogger logger)
    {
        _radarId = radarId;
        _scene = scene;
        _provider = provider;
        _targets = targets;
        _time = time;
        _onStopped = onStopped;
        _logger = logger;
    }

    public string RadarId => _radarId;

    // Media2 SetSynchronizationPoint: the next tick tells every metadata track to send its document
    // at once, even if the stream would wait for a change or the heartbeat. The flag is per session.
    public void RequestSynchronizationPoint() => Interlocked.Exchange(ref _synchronizationPoint, 1);

    public bool TrySubscribe(RadarTrack track, out Subscription subscription)
    {
        var queue = new RadarFrameQueue();
        lock (_gate)
        {
            if (_stopped)
            {
                subscription = null!;
                return false;
            }
            if (track == RadarTrack.Video) _videoSubscribers.Add(queue);
            else
            {
                // A metadata stream that starts now gets a full document of the current targets; it
                // must not be told about deletions that happened before it connected.
                if (_metadataSubscribers.Count == 0) _metadataCursor = null;
                _metadataSubscribers.Add(queue);
            }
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
    }

    private void Unsubscribe(RadarFrameQueue queue)
    {
        bool stopped = false;
        lock (_gate)
        {
            bool wasVideo = _videoSubscribers.Remove(queue);
            bool wasMetadata = _metadataSubscribers.Remove(queue);
            if (!wasVideo && !wasMetadata) return;
            queue.Complete();
            if (wasMetadata && _metadataSubscribers.Count == 0) _metadataCursor = null;
            if (_videoSubscribers.Count == 0 && _metadataSubscribers.Count == 0 && !_stopped)
            {
                _stopped = true;
                _cts?.Cancel();
                _cts = null;
                ResetStateLocked();
                stopped = true;
            }
        }
        if (stopped) _onStopped(this);
    }

    // Stops a session whose loop ended by itself: the radar left the world or a tick failed.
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
        if (stopped) _onStopped(this);
    }

    private async Task RunAsync(CancellationToken token)
    {
        _logger.LogInformation("Radar {Radar}: session started", _radarId);
        try
        {
            using var timer = new PeriodicTimer(FrameInterval, _time);
            do
            {
                var snapshot = _scene.Current;
                var radar = snapshot.World.Radars.FirstOrDefault(r => string.Equals(r.Id, _radarId, StringComparison.OrdinalIgnoreCase));
                if (radar == null)
                {
                    StopFromLoop();
                    return;
                }

                RadarFrameQueue[] videoTargets;
                RadarFrameQueue[] metadataTargets;
                lock (_gate)
                {
                    if (_stopped) return;
                    videoTargets = [.. _videoSubscribers];
                    metadataTargets = [.. _metadataSubscribers];
                }
                if (videoTargets.Length > 0 || metadataTargets.Length > 0)
                {
                    var built = BuildFrame(snapshot, Stopwatch.GetTimestamp(),
                        needVideo: videoTargets.Length > 0, needMetadata: metadataTargets.Length > 0);
                    lock (_gate)
                    {
                        if (_stopped) return;
                        foreach (var queue in videoTargets) queue.Publish(built.Frame);
                        foreach (var queue in metadataTargets) queue.PublishMetadata(built.Frame, built.Objects, built.Deleted);
                    }
                }
            }
            while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Radar {Radar}: session failed", _radarId);
            StopFromLoop();
        }
        _logger.LogInformation("Radar {Radar}: session stopped", _radarId);
    }

    private static TimeSpan FrameInterval => TimeSpan.FromSeconds(1.0 / RadarMedia.Fps);

    private sealed record BuiltFrame(
        RadarFrame Frame, IReadOnlyList<RadarDocumentObject> Objects, IReadOnlyList<GroundTruthDeletion> Deleted);

    private BuiltFrame BuildFrame(SceneState.Snapshot snapshot, long captureTimestamp, bool needVideo, bool needMetadata)
    {
        var now = _time.GetUtcNow();
        var world = snapshot.World;
        var capture = _provider.Capture(world, now);
        var bounds = ReferenceEquals(_boundsWorld, world) ? _bounds : RadarMapBounds.For(world);
        bounds = RadarMapBounds.IncludeCurrent(bounds, capture.Objects);
        _bounds = bounds;
        _boundsWorld = world;
        var view = RadarViewRenderer.Render(world, capture, RadarMedia.Width, RadarMedia.Height, bounds, _mapLayer);

        // The renderer draws every target of the frame; its boxes only say where the markers landed.
        var boxes = new Dictionary<string, FrameBox>(view.Markers.Count, StringComparer.Ordinal);
        foreach (var marker in view.Markers)
        {
            if (!boxes.TryAdd(marker.Object.Id, marker.Box))
                throw new InvalidOperationException($"Radar marker for object '{marker.Object.Id}' was drawn twice.");
        }
        foreach (var truth in capture.Objects)
        {
            if (!boxes.ContainsKey(truth.Id))
                throw new InvalidOperationException($"Radar view has no marker for object '{truth.Id}'.");
        }

        var documentObjects = new List<RadarDocumentObject>(capture.Objects.Count);
        IReadOnlyList<GroundTruthDeletion> deleted = [];
        if (needMetadata)
        {
            long since;
            lock (_gate)
            {
                _metadataCursor ??= _targets.Version;
                since = _metadataCursor.Value;
            }
            var targets = _targets.Observe(world, since);
            lock (_gate)
            {
                if (_metadataCursor is not null) _metadataCursor = targets.Version;
            }
            deleted = targets.Deletions;
            foreach (var truth in capture.Objects)
            {
                if (!targets.ObjectIds.TryGetValue(truth.Id, out int id))
                    throw new InvalidOperationException($"World object '{truth.Id}' has no target id in the active world.");
                documentObjects.Add(new RadarDocumentObject(id, truth, boxes[truth.Id]));
            }
        }

        byte[]? jpeg = needVideo ? JpegEncoder.Encode(view.Frame, RadarMedia.Quality) : null;
        byte[]? metadata = null;
        if (needMetadata)
        {
            // The frame carries the deletions beside the current objects; both go into one document.
            metadata = MetadataDocument.WriteRadar(now, documentObjects, deleted);
        }
        bool synchronize = Interlocked.Exchange(ref _synchronizationPoint, 0) != 0;
        var frame = new RadarFrame(now, captureTimestamp, jpeg, metadata, documentObjects.Count, deleted.Count, synchronize);
        return new BuiltFrame(frame, documentObjects, deleted);
    }

    private void CompleteAllLocked()
    {
        foreach (var queue in _videoSubscribers) queue.Complete();
        foreach (var queue in _metadataSubscribers) queue.Complete();
        _videoSubscribers.Clear();
        _metadataSubscribers.Clear();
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
