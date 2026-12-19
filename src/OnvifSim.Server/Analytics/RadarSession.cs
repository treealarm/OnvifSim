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

// The one producer of frames for one radar: the first subscriber of any track starts the loop, the
// last one leaving stops it. Every tick takes one world snapshot and one moment, captures the ground
// truth, renders the synthetic view once, encodes video and builds the XML only for the tracks that
// are watched, and publishes one frame to everyone. ObjectIds live in the session and are never
// reused; they are reset when the session ends (last subscriber leaves, world switches, radar leaves).
public sealed class RadarSession
{
    private readonly string _radarId;
    private readonly SceneState _scene;
    private readonly GroundTruthProvider _provider;
    private readonly TimeProvider _time;
    private readonly Action<RadarSession> _onStopped;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly List<RadarFrameQueue> _videoSubscribers = [];
    private readonly List<RadarFrameQueue> _metadataSubscribers = [];
    private CancellationTokenSource? _cts;
    private bool _stopped;
    private Dictionary<string, int> _ids = new(StringComparer.Ordinal);
    private int _nextId = 1;
    private int _synchronizationPoint;

    internal RadarSession(
        string radarId, SceneState scene, GroundTruthProvider provider, TimeProvider time,
        Action<RadarSession> onStopped, ILogger logger)
    {
        _radarId = radarId;
        _scene = scene;
        _provider = provider;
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
            (track == RadarTrack.Video ? _videoSubscribers : _metadataSubscribers).Add(queue);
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
            if (!_videoSubscribers.Remove(queue) && !_metadataSubscribers.Remove(queue)) return;
            queue.Complete();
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
        var view = RadarViewRenderer.Render(world, capture, RadarMedia.Width, RadarMedia.Height);

        var boxes = new Dictionary<string, FrameBox>(view.Markers.Count, StringComparer.Ordinal);
        foreach (var marker in view.Markers) boxes[marker.Object.Id] = marker.Box;

        // The document and the client's idea of the scene contain the objects whose markers were
        // actually drawn. An object that leaves the picture is deleted like one that left the world,
        // and gets a fresh ObjectId if it comes back into view.
        var active = new Dictionary<string, int>(boxes.Count, StringComparer.Ordinal);
        var documentObjects = new List<RadarDocumentObject>(boxes.Count);
        foreach (var truth in capture.Objects)
        {
            if (!boxes.TryGetValue(truth.Id, out var box)) continue;
            if (!_ids.TryGetValue(truth.Id, out int id)) id = _nextId++;
            active[truth.Id] = id;
            documentObjects.Add(new RadarDocumentObject(id, truth, box));
        }
        var deleted = new List<GroundTruthDeletion>();
        foreach (var (uuid, id) in _ids)
            if (!active.ContainsKey(uuid)) deleted.Add(new GroundTruthDeletion(uuid, id));
        _ids = active;

        byte[]? jpeg = needVideo ? JpegEncoder.Encode(view.Frame, RadarMedia.Quality) : null;
        byte[]? metadata = null;
        if (needMetadata)
        {
            // The frame carries the deletions beside the current objects; both go into one document.
            capture = capture with { Deleted = deleted };
            metadata = MetadataDocument.WriteRadar(now, documentObjects, capture.Deleted);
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
        _ids = new Dictionary<string, int>(StringComparer.Ordinal);
        _nextId = 1;
        Interlocked.Exchange(ref _synchronizationPoint, 0);
    }

    public sealed class Subscription(RadarSession session, RadarFrameQueue queue) : IDisposable
    {
        public RadarFrameQueue Frames => queue;
        public void Dispose() => session.Unsubscribe(queue);
    }
}
