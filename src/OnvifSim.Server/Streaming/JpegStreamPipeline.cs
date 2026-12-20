using System.Threading.Channels;
using OnvifSim.World;

namespace OnvifSim.Streaming;

// CaptureTimestamp is the Stopwatch timestamp the frame was scheduled for: monotonic, so RTP time
// derived from it never jumps when the wall clock is adjusted, and evenly spaced at the frame rate.
public sealed record EncodedFrame(byte[] Jpeg, int Width, int Height, long CaptureTimestamp);

// A pipeline serving one JPEG stream. Every subscriber gets the same encoded frames through a
// one-slot channel that drops stale frames, so a slow client never holds back the others. Encoding is
// cached by frame content version and quality, so an unchanged camera frame keeps the same JPEG bytes.
public sealed class JpegStreamPipeline : VideoStreamPipeline
{
    private readonly List<Channel<EncodedFrame>> _subscribers = [];
    private readonly Lock _jpegGate = new();
    private byte[] _jpeg = [];
    private (long Version, int Width, int Height, int Quality)? _jpegKey;

    public JpegStreamPipeline(
        string deviceId, string streamToken, SceneState scene, IVideoFrameSource source, TimeProvider time, ILogger logger)
        : base(deviceId, streamToken, StreamCodec.Jpeg, scene, source, time, logger)
    {
    }

    public int SubscriberCount
    {
        get { lock (Gate) return _subscribers.Count; }
    }

    public Subscription Subscribe()
    {
        var channel = Channel.CreateBounded<EncodedFrame>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true,
        });
        lock (Gate)
        {
            _subscribers.Add(channel);
            EnsureLoopStartedLocked();
        }
        return new Subscription(this, channel);
    }

    private void Unsubscribe(Channel<EncodedFrame> channel)
    {
        lock (Gate)
        {
            if (!_subscribers.Remove(channel)) return;
            channel.Writer.TryComplete();
            if (_subscribers.Count == 0) StopLoopLocked();
        }
    }

    protected override int SubscriberCountLocked() => _subscribers.Count;

    protected override void CompleteAllLocked()
    {
        foreach (var subscriber in _subscribers) subscriber.Writer.TryComplete();
        _subscribers.Clear();
    }

    protected override Task PublishAsync(
        SceneState.Snapshot snapshot, VideoEncodingSettings settings, CapturedFrame frame, long captureTimestamp, CancellationToken token)
    {
        var encoded = new EncodedFrame(EncodeJpeg(frame, settings), settings.Width, settings.Height, captureTimestamp);
        lock (Gate)
            foreach (var subscriber in _subscribers)
                subscriber.Writer.TryWrite(encoded);
        return Task.CompletedTask;
    }

    // The current frame encoded as JPEG through this pipeline's source and encoder cache: the camera
    // snapshot and the radar snapshot use the same source the running stream uses.
    public byte[]? SnapshotJpeg()
    {
        if (CaptureNow() is not { } captured) return null;
        return EncodeJpeg(captured.Frame, captured.Settings);
    }

    private byte[] EncodeJpeg(CapturedFrame frame, VideoEncodingSettings settings)
    {
        lock (_jpegGate)
        {
            var key = (frame.Version, settings.Width, settings.Height, settings.Quality);
            if (_jpegKey != key)
            {
                _jpeg = JpegEncoder.Encode(frame.Frame, settings.Quality);
                _jpegKey = key;
            }
            return _jpeg;
        }
    }

    public sealed class Subscription(JpegStreamPipeline pipeline, Channel<EncodedFrame> channel) : IDisposable
    {
        public ChannelReader<EncodedFrame> Frames => channel.Reader;
        public void Dispose() => pipeline.Unsubscribe(channel);
    }
}
