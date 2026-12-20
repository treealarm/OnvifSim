using System.Threading.Channels;
using OnvifSim.World;

namespace OnvifSim.Streaming.H264;

// A pipeline serving one H.264 stream. Frames are captured on the same evenly spaced grid as JPEG,
// piped to ffmpeg as RGBA, and a change of H.264 settings restarts the encoder without ending the
// stream. Access units depend on the ones before them, so a new subscriber starts at the next key
// frame and one too slow for its queue skips to the next key frame rather than decoding garbage.
public sealed class H264StreamPipeline : VideoStreamPipeline
{
    // About two seconds at 30 fps; a reader that falls further behind skips ahead.
    private const int SubscriberQueueLength = 64;

    private readonly string _ffmpegPath;
    private readonly List<Subscriber> _subscribers = [];
    private FfmpegH264Encoder? _encoder;
    private (H264Model Settings, byte[] Sps, byte[] Pps)? _parameterSets;
    private int _encoderStarts;

    public H264StreamPipeline(
        string deviceId, string streamToken, SceneState scene, IVideoFrameSource source, string ffmpegPath,
        TimeProvider time, ILogger logger)
        : base(deviceId, streamToken, StreamCodec.H264, scene, source, time, logger)
    {
        _ffmpegPath = ffmpegPath;
    }

    // SPS and PPS of the last key frame encoded at these settings, for the SDP; null until one exists.
    public (byte[] Sps, byte[] Pps)? ParameterSetsFor(H264Model settings)
    {
        lock (Gate)
            return _parameterSets is { } p && p.Settings == settings ? (p.Sps, p.Pps) : null;
    }

    // How many ffmpeg processes this pipeline started, for diagnostics and tests.
    public int EncoderStartCount => Volatile.Read(ref _encoderStarts);

    public Subscription Subscribe()
    {
        var subscriber = new Subscriber();
        lock (Gate)
        {
            _subscribers.Add(subscriber);
            EnsureLoopStartedLocked();
        }
        return new Subscription(this, subscriber);
    }

    private void Unsubscribe(Subscriber subscriber)
    {
        lock (Gate)
        {
            if (!_subscribers.Remove(subscriber)) return;
            subscriber.Channel.Writer.TryComplete();
            if (_subscribers.Count == 0) StopLoopLocked();
        }
    }

    protected override int SubscriberCountLocked() => _subscribers.Count;

    protected override void CompleteAllLocked()
    {
        foreach (var subscriber in _subscribers) subscriber.Channel.Writer.TryComplete();
        _subscribers.Clear();
    }

    protected override async Task PublishAsync(
        SceneState.Snapshot snapshot, VideoEncodingSettings settings, CapturedFrame frame, long captureTimestamp, CancellationToken token)
    {
        var h264 = settings.ToH264Model();
        if (_encoder == null || _encoder.Settings != h264 || _encoder.HasExited)
        {
            if (_encoder != null) await _encoder.DisposeAsync().ConfigureAwait(false);
            _encoder = new FfmpegH264Encoder(_ffmpegPath, h264, unit => Publish(unit, h264), Logger);
            Interlocked.Increment(ref _encoderStarts);
        }
        await _encoder.WriteFrameAsync(frame.Frame.Rgba, captureTimestamp, token).ConfigureAwait(false);
    }

    protected override async ValueTask OnLoopFinishedAsync()
    {
        if (_encoder == null) return;
        var encoder = _encoder;
        _encoder = null;
        await encoder.DisposeAsync().ConfigureAwait(false);
    }

    // Runs on the encoder's output reader, one access unit at a time. TryWrite fails only on a full
    // queue (FullMode.Wait), which is what sends a subscriber back to waiting for a key frame.
    private void Publish(H264AccessUnit unit, H264Model settings)
    {
        bool key = unit.IsKeyFrame;
        lock (Gate)
        {
            if (key) RememberParameterSets(unit, settings);
            foreach (var subscriber in _subscribers)
            {
                if (subscriber.WaitingForKeyFrame && !key) continue;
                subscriber.WaitingForKeyFrame = !subscriber.Channel.Writer.TryWrite(unit);
            }
        }
    }

    private void RememberParameterSets(H264AccessUnit unit, H264Model settings)
    {
        var sps = unit.Nals.FirstOrDefault(n => AnnexB.NalType(n.Span) == AnnexB.Sps);
        var pps = unit.Nals.FirstOrDefault(n => AnnexB.NalType(n.Span) == AnnexB.Pps);
        if (sps.IsEmpty || pps.IsEmpty) return;
        _parameterSets = (settings, sps.ToArray(), pps.ToArray());
    }

    internal sealed class Subscriber
    {
        public Channel<H264AccessUnit> Channel { get; } = System.Threading.Channels.Channel.CreateBounded<H264AccessUnit>(
            new BoundedChannelOptions(SubscriberQueueLength) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = true });
        public bool WaitingForKeyFrame { get; set; } = true;
    }

    public sealed class Subscription : IDisposable
    {
        private readonly H264StreamPipeline _pipeline;
        private readonly Subscriber _subscriber;

        internal Subscription(H264StreamPipeline pipeline, Subscriber subscriber)
        {
            _pipeline = pipeline;
            _subscriber = subscriber;
        }

        public ChannelReader<H264AccessUnit> Frames => _subscriber.Channel.Reader;
        public void Dispose() => _pipeline.Unsubscribe(_subscriber);
    }
}
