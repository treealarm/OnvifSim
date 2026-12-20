using System.Diagnostics;
using OnvifSim.World;

namespace OnvifSim.Streaming;

// What every video stream pipeline shares, whatever device produced the frames: one loop per device
// stream, started by its first subscriber and stopped by its last, an evenly spaced schedule that
// skips ahead instead of bursting, and per-tick settings read from the live world. The codec-specific
// output (JPEG frames or H.264 access units) and subscriber queues live in the two subclasses.
public abstract class VideoStreamPipeline
{
    private readonly IVideoFrameSource _source;
    private readonly StreamCodec _codec;
    private readonly Lock _captureGate = new();
    private CancellationTokenSource? _cts;

    protected VideoStreamPipeline(
        string deviceId, string streamToken, StreamCodec codec, SceneState scene, IVideoFrameSource source,
        TimeProvider time, ILogger logger)
    {
        DeviceId = deviceId;
        StreamToken = streamToken;
        _codec = codec;
        Scene = scene;
        _source = source;
        Time = time;
        Logger = logger;
    }

    protected string DeviceId { get; }
    protected string StreamToken { get; }
    protected SceneState Scene { get; }
    protected TimeProvider Time { get; }
    protected ILogger Logger { get; }
    protected Lock Gate { get; } = new();
    public StreamCodec Codec => _codec;

    protected bool IsRunningLocked => _cts != null;

    // Starts this pipeline's single loop when it is not running; called with Gate held. While the
    // previous loop is unwinding after a cancel, _cts stays set: a subscriber arriving in that
    // window does not start a second loop beside it. RunAsync starts the next loop once the old one
    // has completely finished, encoder disposal included.
    protected void EnsureLoopStartedLocked()
    {
        if (_cts != null) return;
        var cts = new CancellationTokenSource();
        _cts = cts;
        _ = Task.Run(() => RunAsync(cts), CancellationToken.None);
    }

    // Stops the loop when the last subscriber leaves; called with Gate held. Cancellation is not
    // completion: the loop remains registered until RunAsync has unwound and cleaned up.
    protected void StopLoopLocked()
    {
        _cts?.Cancel();
    }

    protected abstract int SubscriberCountLocked();
    protected abstract void CompleteAllLocked();
    protected abstract Task PublishAsync(
        SceneState.Snapshot snapshot, VideoEncodingSettings settings, CapturedFrame frame, long captureTimestamp, CancellationToken token);

    // Lets a subclass dispose a codec-owned resource (the H.264 encoder) when a loop ends.
    protected virtual ValueTask OnLoopFinishedAsync() => ValueTask.CompletedTask;

    // Lets a subclass react when a loop has completely stopped and its registration is cleared,
    // for example to wake threads waiting for a frame from that loop; called with Gate held.
    protected virtual void OnLoopStoppedLocked()
    {
    }

    // Captures the current frame at the current moment for a snapshot, serialised with the loop's
    // own captures because the source buffer belongs to the source. Null when the stream is gone.
    protected (VideoEncodingSettings Settings, CapturedFrame Frame)? CaptureNow()
    {
        var snapshot = Scene.Current;
        var settings = _source.SettingsOf(snapshot.World);
        if (settings == null || settings.Codec != _codec) return null;
        lock (_captureGate)
        {
            var frame = _source.Capture(snapshot, settings, Time.GetUtcNow());
            return (settings, frame);
        }
    }

    protected virtual void OnLoopFailed(Exception exception)
    {
    }

    private async Task RunAsync(CancellationTokenSource cts)
    {
        var token = cts.Token;
        Logger.LogInformation("Stream {Device}/{Stream}: started", DeviceId, StreamToken);
        // Stopwatch timestamp the next frame is due at, and the one it is stamped with: frames sit on an
        // even grid like a real camera's, whatever the scheduling jitter.
        long next = Stopwatch.GetTimestamp();
        try
        {
            while (!token.IsCancellationRequested)
            {
                var snapshot = Scene.Current;
                var settings = _source.SettingsOf(snapshot.World);
                if (settings == null || settings.Codec != _codec) break;
                CapturedFrame frame;
                lock (_captureGate)
                    frame = _source.Capture(snapshot, settings, Time.GetUtcNow());
                await PublishAsync(snapshot, settings, frame, next, token).ConfigureAwait(false);

                // Fixed-rate schedule; if rendering or encoding falls behind, skip ahead instead of bursting.
                next += Stopwatch.Frequency / Math.Clamp(settings.Fps, 1, 60);
                long now = Stopwatch.GetTimestamp();
                if (next < now) next = now;
                await Task.Delay(Stopwatch.GetElapsedTime(now, next), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            OnLoopFailed(ex);
            Logger.LogError(ex, "Stream {Device}/{Stream}: failed", DeviceId, StreamToken);
        }
        finally
        {
            try
            {
                await OnLoopFinishedAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // A failed cleanup must still release the loop registration, so a later subscriber
                // can start a fresh loop instead of finding a pipeline that never stops.
                Logger.LogError(ex, "Stream {Device}/{Stream}: cleanup failed", DeviceId, StreamToken);
            }
        }

        lock (Gate)
        {
            if (ReferenceEquals(_cts, cts))
            {
                // Cancelled means the last subscriber left; a new one may have arrived while this
                // loop was unwinding, in which case the next loop starts now that this one is done.
                // A loop that ended by itself has subscribers to let go.
                if (!token.IsCancellationRequested) CompleteAllLocked();
                _cts = null;
                if (token.IsCancellationRequested && SubscriberCountLocked() > 0) EnsureLoopStartedLocked();
                OnLoopStoppedLocked();
            }
        }
        Logger.LogInformation("Stream {Device}/{Stream}: stopped", DeviceId, StreamToken);
    }
}
