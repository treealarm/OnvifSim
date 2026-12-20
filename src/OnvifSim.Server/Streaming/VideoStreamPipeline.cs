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

    // Starts this pipeline's single loop when it is not running; called with Gate held.
    protected void EnsureLoopStartedLocked()
    {
        if (_cts != null) return;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _ = Task.Run(() => RunAsync(token), CancellationToken.None);
    }

    // Stops the loop when the last subscriber leaves; called with Gate held.
    protected void StopLoopLocked()
    {
        _cts?.Cancel();
        _cts = null;
    }

    protected abstract int SubscriberCountLocked();
    protected abstract void CompleteAllLocked();
    protected abstract Task PublishAsync(
        SceneState.Snapshot snapshot, VideoEncodingSettings settings, CapturedFrame frame, long captureTimestamp, CancellationToken token);

    // Lets a subclass dispose a codec-owned resource (the H.264 encoder) when a loop ends.
    protected virtual ValueTask OnLoopFinishedAsync() => ValueTask.CompletedTask;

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

    private async Task RunAsync(CancellationToken token)
    {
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
            await OnLoopFinishedAsync().ConfigureAwait(false);
        }
        // Cancelled means the last subscriber left, and a new one may already have started the next
        // run; only a loop that ended by itself has subscribers to let go.
        if (!token.IsCancellationRequested) CompleteAllFromLoop();
        Logger.LogInformation("Stream {Device}/{Stream}: stopped", DeviceId, StreamToken);
    }

    private void CompleteAllFromLoop()
    {
        lock (Gate)
        {
            CompleteAllLocked();
            _cts?.Cancel();
            _cts = null;
        }
    }
}
