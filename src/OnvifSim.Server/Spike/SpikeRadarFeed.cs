using System.Diagnostics;
using System.Threading.Channels;
using OnvifSim.Streaming;
using OnvifSim.World;

namespace OnvifSim.Spike;

public sealed record SpikeRadarDocument(
    byte[] Xml, long CaptureTimestamp, DateTimeOffset UtcTime, int ObjectCount, int DeleteCount, bool AfterSyncPoint);

// M0 spike only: one producer per radar camera. Video and metadata are built from one snapshot at
// one moment per tick and carry the same capture timestamp, so the two tracks describe the same
// state. Runs while any track has a subscriber.
public sealed class SpikeRadarFeed
{
    private readonly string _cameraId;
    private readonly SceneState _scene;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly List<Channel<EncodedFrame>> _videoSubscribers = [];
    private readonly List<Channel<SpikeRadarDocument>> _metadataSubscribers = [];
    private CancellationTokenSource? _cts;
    private Dictionary<string, int> _activeIds = [];
    private int _nextId = 1;
    private volatile bool _syncRequested;

    public SpikeRadarFeed(string cameraId, SceneState scene, TimeProvider time, ILogger logger)
    {
        _cameraId = cameraId;
        _scene = scene;
        _time = time;
        _logger = logger;
    }

    public string CameraId => _cameraId;

    public void RequestSynchronizationPoint()
    {
        _syncRequested = true;
        _logger.LogInformation("Spike radar {Camera}: SetSynchronizationPoint requested; next document carries full state", _cameraId);
    }

    public VideoSubscription SubscribeVideo()
    {
        var channel = Channel.CreateBounded<EncodedFrame>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true,
        });
        lock (_gate)
        {
            _videoSubscribers.Add(channel);
            EnsureRunningLocked();
        }
        return new VideoSubscription(this, channel);
    }

    public MetadataSubscription SubscribeMetadata()
    {
        var channel = Channel.CreateBounded<SpikeRadarDocument>(new BoundedChannelOptions(4)
        {
            FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true,
        });
        lock (_gate)
        {
            _metadataSubscribers.Add(channel);
            EnsureRunningLocked();
        }
        return new MetadataSubscription(this, channel);
    }

    private void EnsureRunningLocked()
    {
        if (_cts != null || (_videoSubscribers.Count == 0 && _metadataSubscribers.Count == 0)) return;
        _activeIds = [];
        _nextId = 1;
        _syncRequested = false;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _ = Task.Run(() => RunAsync(token), CancellationToken.None);
    }

    private void UnsubscribeVideo(Channel<EncodedFrame> channel)
    {
        lock (_gate)
        {
            if (!_videoSubscribers.Remove(channel)) return;
            channel.Writer.TryComplete();
            StopIfIdleLocked();
        }
    }

    private void UnsubscribeMetadata(Channel<SpikeRadarDocument> channel)
    {
        lock (_gate)
        {
            if (!_metadataSubscribers.Remove(channel)) return;
            channel.Writer.TryComplete();
            StopIfIdleLocked();
        }
    }

    private void StopIfIdleLocked()
    {
        if (_videoSubscribers.Count > 0 || _metadataSubscribers.Count > 0) return;
        _cts?.Cancel();
        _cts = null;
    }

    private async Task RunAsync(CancellationToken token)
    {
        _logger.LogInformation("Spike radar {Camera}: session started", _cameraId);
        long next = Stopwatch.GetTimestamp();
        try
        {
            while (!token.IsCancellationRequested)
            {
                var snap = _scene.Current;
                var camera = snap.World.Cameras.FirstOrDefault(c => string.Equals(c.Id, _cameraId, StringComparison.OrdinalIgnoreCase));
                if (camera == null || !camera.SpikeRadar) break;
                var stream = CameraStreamsModel.Effective(camera).FirstOrDefault(s => s.Codec == StreamCodec.Jpeg);
                if (stream == null) break;
                var video = CameraStreamsModel.VideoOf(camera, stream);
                var now = _time.GetUtcNow();

                var objects = SpikeRadar.ComputeObjects(snap.World, snap.World.Terrain, now);
                var (frame, placed) = SpikeRadar.RenderFrame(snap.World, objects, video);

                var active = new Dictionary<string, int>(StringComparer.Ordinal);
                var entries = new List<(SpikeRadar.SpikeRadarObject, int, SpikeRadar.SpikeRadarBox)>(placed.Count);
                foreach (var p in placed)
                {
                    if (!_activeIds.TryGetValue(p.Object.Id, out int id)) id = _nextId++;
                    active[p.Object.Id] = id;
                    entries.Add((p.Object, id, p.Box));
                }
                var deletes = new List<(int, string)>();
                foreach (var (uuid, id) in _activeIds)
                    if (!active.ContainsKey(uuid)) deletes.Add((id, uuid));
                _activeIds = active;

                bool afterSync = _syncRequested;
                _syncRequested = false;
                var xml = SpikeRadar.WriteDocument(now, entries, deletes);
                var jpeg = JpegEncoder.Encode(frame, video.Quality);
                var encoded = new EncodedFrame(jpeg, video.Width, video.Height, next);
                var document = new SpikeRadarDocument(xml, next, now, entries.Count, deletes.Count, afterSync);

                lock (_gate)
                {
                    foreach (var s in _videoSubscribers) s.Writer.TryWrite(encoded);
                    foreach (var s in _metadataSubscribers) s.Writer.TryWrite(document);
                }
                if (afterSync)
                    _logger.LogInformation(
                        "Spike radar {Camera}: full document sent after SetSynchronizationPoint (objects={Objects}, deletes={Deletes})",
                        _cameraId, entries.Count, deletes.Count);

                next += Stopwatch.Frequency / Math.Clamp(video.Fps, 1, 60);
                long nowStopwatch = Stopwatch.GetTimestamp();
                if (next < nowStopwatch) next = nowStopwatch;
                await Task.Delay(Stopwatch.GetElapsedTime(nowStopwatch, next), token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Spike radar {Camera}: session failed", _cameraId);
        }
        CompleteAll();
        _logger.LogInformation("Spike radar {Camera}: session stopped", _cameraId);
    }

    private void CompleteAll()
    {
        lock (_gate)
        {
            foreach (var s in _videoSubscribers) s.Writer.TryComplete();
            foreach (var s in _metadataSubscribers) s.Writer.TryComplete();
            _videoSubscribers.Clear();
            _metadataSubscribers.Clear();
            _cts?.Cancel();
            _cts = null;
        }
    }

    public sealed class VideoSubscription(SpikeRadarFeed feed, Channel<EncodedFrame> channel) : IDisposable
    {
        public ChannelReader<EncodedFrame> Frames => channel.Reader;
        public void Dispose() => feed.UnsubscribeVideo(channel);
    }

    public sealed class MetadataSubscription(SpikeRadarFeed feed, Channel<SpikeRadarDocument> channel) : IDisposable
    {
        public ChannelReader<SpikeRadarDocument> Documents => channel.Reader;
        public void Dispose() => feed.UnsubscribeMetadata(channel);
    }
}
