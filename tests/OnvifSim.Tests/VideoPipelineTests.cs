using System.Net;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnvifSim.Ptz;
using OnvifSim.Rendering;
using OnvifSim.Streaming;
using OnvifSim.Streaming.H264;
using OnvifSim.World;

namespace OnvifSim.Tests;

// The common video pipeline: one loop and one source per stream regardless of subscribers, shared
// encoded frames and timestamps, live settings changes, lazy start/stop, snapshots through the same
// source, and H.264 encoder restarts without ending a subscription.
public class VideoPipelineTests
{
    private sealed class FakeSource : IVideoFrameSource
    {
        private long _version = 1;
        private int _captureCount;
        private Frame? _frame;

        public StreamCodec Codec { get; set; } = StreamCodec.Jpeg;
        public int Width { get; set; } = 64;
        public int Height { get; set; } = 48;
        public int Fps { get; set; } = 20;
        public int Quality { get; set; } = 70;
        public int BitrateKbps { get; set; } = 256;
        public int GovLength { get; set; } = 5;
        public byte Fill { get; set; } = 40;
        public volatile bool Missing;
        public int CaptureCount => Volatile.Read(ref _captureCount);
        public long Version
        {
            get => Interlocked.Read(ref _version);
            set => Interlocked.Exchange(ref _version, value);
        }

        public VideoEncodingSettings? SettingsOf(WorldModel world) =>
            Missing ? null : new VideoEncodingSettings(Codec, Width, Height, Fps, Quality, BitrateKbps, GovLength);

        public CapturedFrame Capture(SceneState.Snapshot snapshot, VideoEncodingSettings settings, DateTimeOffset now)
        {
            Interlocked.Increment(ref _captureCount);
            if (_frame == null || _frame.Width != settings.Width || _frame.Height != settings.Height)
                _frame = new Frame(settings.Width, settings.Height);
            for (int i = 0; i < _frame.Rgba.Length; i += 4)
            {
                _frame.Rgba[i] = Fill;
                _frame.Rgba[i + 1] = (byte)(Fill + 20);
                _frame.Rgba[i + 2] = (byte)(Fill + 40);
                _frame.Rgba[i + 3] = 255;
            }
            return new CapturedFrame(_frame, Version);
        }
    }

    private static (WorldStore Store, SceneState Scene) CreateWorld()
    {
        var dir = new TempDir();
        var store = new WorldStore(dir.Path);
        return (store, new SceneState(store));
    }

    private static async Task<EncodedFrame> NextAsync(JpegStreamPipeline.Subscription subscription, int timeoutMs = 3000) =>
        await subscription.Frames.ReadAsync().AsTask().WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) Assert.Fail("The condition did not become true in time.");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task TwoSubscribers_ShareEncodedFramesAndTimestamps_AndASlowReaderDoesNotBlockTheFastOne()
    {
        var (_, scene) = CreateWorld();
        var source = new FakeSource { Fps = 25 };
        var pipeline = new JpegStreamPipeline("dev", "Profile_1", scene, source, TimeProvider.System, NullLogger.Instance);

        using var first = pipeline.Subscribe();
        using var second = pipeline.Subscribe();
        var firstFrames = new List<EncodedFrame>();
        var secondFrames = new List<EncodedFrame>();
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var readFirst = Task.Run(async () =>
        {
            try
            {
                await foreach (var frame in first.Frames.ReadAllAsync(stop.Token)) firstFrames.Add(frame);
            }
            catch (OperationCanceledException) { }
        });
        var readSecond = Task.Run(async () =>
        {
            try
            {
                await foreach (var frame in second.Frames.ReadAllAsync(stop.Token)) secondFrames.Add(frame);
            }
            catch (OperationCanceledException) { }
        });
        await Task.WhenAll(readFirst, readSecond);

        Assert.True(firstFrames.Count >= 4, $"expected several frames, got {firstFrames.Count}");
        Assert.True(secondFrames.Count >= 4, $"expected several frames, got {secondFrames.Count}");
        // One loop captured and encoded once per tick, not once per subscriber.
        Assert.True(source.CaptureCount <= Math.Max(firstFrames.Count, secondFrames.Count) + 5,
            $"{source.CaptureCount} captures for {firstFrames.Count}/{secondFrames.Count} received frames");

        var shared = firstFrames.Select(f => f.CaptureTimestamp).Intersect(secondFrames.Select(f => f.CaptureTimestamp)).ToList();
        Assert.NotEmpty(shared);
        var byTimeFirst = firstFrames.ToDictionary(f => f.CaptureTimestamp);
        var byTimeSecond = secondFrames.ToDictionary(f => f.CaptureTimestamp);
        var timestamp = shared[^1];
        Assert.Same(byTimeFirst[timestamp].Jpeg, byTimeSecond[timestamp].Jpeg);
        Assert.Equal((64, 48), (byTimeFirst[timestamp].Width, byTimeFirst[timestamp].Height));

        // A subscriber that never reads does not block a reading one.
        using var slow = pipeline.Subscribe();
        using var reader = pipeline.Subscribe();
        for (int i = 0; i < 4; i++) await NextAsync(reader);
    }

    [Fact]
    public async Task SettingsChanges_ApplyWithoutRestartingTheSubscription()
    {
        var (_, scene) = CreateWorld();
        var source = new FakeSource { Width = 64, Height = 48 };
        var pipeline = new JpegStreamPipeline("dev", "Profile_1", scene, source, TimeProvider.System, NullLogger.Instance);
        using var subscription = pipeline.Subscribe();
        var before = await NextAsync(subscription);
        Assert.Equal((64, 48), (before.Width, before.Height));

        source.Width = 128;
        source.Height = 96;
        source.Quality = 55;
        source.Fps = 30;
        EncodedFrame after = before;
        for (int attempt = 0; attempt < 40 && (after.Width != 128 || after.Height != 96); attempt++)
            after = await NextAsync(subscription);
        Assert.Equal((128, 96), (after.Width, after.Height));
        Assert.True(after.CaptureTimestamp > before.CaptureTimestamp);
        Assert.True(after.Jpeg.Length > 0);
    }

    private sealed class ProbePipeline : VideoStreamPipeline
    {
        private readonly TaskCompletionSource _firstPublishEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseFirstPublish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finishSignaled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _subscribers;
        private int _publishes;
        private int _concurrentPublishes;
        private int _overlap;
        private int _failNextFinish;

        public ProbePipeline(SceneState scene, IVideoFrameSource source)
            : base("dev", "Profile_1", StreamCodec.Jpeg, scene, source, TimeProvider.System, NullLogger.Instance)
        {
        }

        public Task FirstPublishEntered => _firstPublishEntered.Task;
        public Task FinishSignaled => _finishSignaled.Task;
        public int PublishCount => Volatile.Read(ref _publishes);
        public bool OverlapDetected => Volatile.Read(ref _overlap) != 0;

        public void ReleaseFirstPublish() => _releaseFirstPublish.TrySetResult();
        public void FailNextFinish() => Interlocked.Exchange(ref _failNextFinish, 1);

        protected override ValueTask OnLoopFinishedAsync()
        {
            if (Interlocked.Exchange(ref _failNextFinish, 0) == 1)
            {
                _finishSignaled.TrySetResult();
                return ValueTask.FromException(new InvalidOperationException("cleanup failed"));
            }
            return ValueTask.CompletedTask;
        }

        public void AddSubscriber()
        {
            lock (Gate)
            {
                _subscribers++;
                EnsureLoopStartedLocked();
            }
        }

        public void RemoveSubscriber()
        {
            lock (Gate)
            {
                _subscribers--;
                if (_subscribers == 0) StopLoopLocked();
            }
        }

        protected override int SubscriberCountLocked() => _subscribers;

        protected override void CompleteAllLocked() => _subscribers = 0;

        protected override async Task PublishAsync(
            SceneState.Snapshot snapshot, VideoEncodingSettings settings, CapturedFrame frame, long captureTimestamp, CancellationToken token)
        {
            if (Interlocked.Increment(ref _concurrentPublishes) > 1) Volatile.Write(ref _overlap, 1);
            if (Interlocked.Increment(ref _publishes) == 1)
            {
                _firstPublishEntered.TrySetResult();
                await _releaseFirstPublish.Task;
            }
            Interlocked.Decrement(ref _concurrentPublishes);
        }
    }

    [Fact]
    public async Task UnsubscribeThenSubscribe_WaitsForTheOldLoopToFinishBeforeStartingTheNext()
    {
        var (_, scene) = CreateWorld();
        var source = new FakeSource { Fps = 30 };
        var pipeline = new ProbePipeline(scene, source);

        pipeline.AddSubscriber();
        await pipeline.FirstPublishEntered.WaitAsync(TimeSpan.FromSeconds(5));
        // The old loop is still inside PublishAsync when the last subscriber leaves and a new one
        // arrives: the new subscriber must not start a second loop beside it.
        pipeline.RemoveSubscriber();
        pipeline.AddSubscriber();
        await Task.Delay(150);
        Assert.Equal(1, pipeline.PublishCount);
        Assert.False(pipeline.OverlapDetected);

        pipeline.ReleaseFirstPublish();
        await WaitUntilAsync(() => pipeline.PublishCount >= 2, timeoutMs: 3000);
        Assert.False(pipeline.OverlapDetected);
        pipeline.RemoveSubscriber();
    }

    [Fact]
    public async Task LoopCleanupFailure_StillReleasesRegistration_SoTheNextSubscriberStartsALoop()
    {
        var (_, scene) = CreateWorld();
        var source = new FakeSource { Fps = 30 };
        var pipeline = new ProbePipeline(scene, source);

        pipeline.AddSubscriber();
        await pipeline.FirstPublishEntered.WaitAsync(TimeSpan.FromSeconds(5));
        pipeline.FailNextFinish();
        pipeline.RemoveSubscriber();
        pipeline.ReleaseFirstPublish();
        await pipeline.FinishSignaled.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);

        pipeline.AddSubscriber();
        await WaitUntilAsync(() => pipeline.PublishCount >= 2, timeoutMs: 3000);
        Assert.False(pipeline.OverlapDetected);
        pipeline.RemoveSubscriber();
    }

    [Fact]
    public async Task ActiveStream_SnapshotReturnsTheLastPublishedFrame_WithoutCapturingOrEncodingAgain()
    {
        var (_, scene) = CreateWorld();
        var source = new FakeSource { Fps = 1 };
        var pipeline = new JpegStreamPipeline("dev", "Profile_1", scene, source, TimeProvider.System, NullLogger.Instance);
        using var subscription = pipeline.Subscribe();
        var frame = await NextAsync(subscription);
        int captures = source.CaptureCount;

        var snapshot = pipeline.SnapshotJpeg();

        Assert.NotNull(snapshot);
        Assert.Same(frame.Jpeg, snapshot);
        Assert.Equal(captures, source.CaptureCount);
    }

    [Fact]
    public async Task LastSubscriberLeaving_StopsCapture_AndSnapshotUsesTheSameSourceAndCache()
    {
        var (_, scene) = CreateWorld();
        var source = new FakeSource();
        var pipeline = new JpegStreamPipeline("dev", "Profile_1", scene, source, TimeProvider.System, NullLogger.Instance);

        var first = pipeline.Subscribe();
        await NextAsync(first);
        first.Dispose();
        await Task.Delay(100);
        int stoppedAt = source.CaptureCount;
        await Task.Delay(250);
        Assert.Equal(stoppedAt, source.CaptureCount);

        var snapshot1 = pipeline.SnapshotJpeg();
        var snapshot2 = pipeline.SnapshotJpeg();
        Assert.NotNull(snapshot1);
        Assert.Same(snapshot1, snapshot2);
        Assert.Equal(stoppedAt + 2, source.CaptureCount);

        // A changed content version re-encodes even with the same settings.
        source.Fill = 120;
        source.Version = 2;
        var changed = pipeline.SnapshotJpeg();
        Assert.NotNull(changed);
        Assert.NotSame(snapshot1, changed);
        Assert.NotEqual(snapshot1, changed);
    }

    [Fact]
    public async Task StreamDisappearing_CompletesSubscribersAndStopsTheLoop()
    {
        var (_, scene) = CreateWorld();
        var source = new FakeSource();
        var pipeline = new JpegStreamPipeline("dev", "Profile_1", scene, source, TimeProvider.System, NullLogger.Instance);
        using var subscription = pipeline.Subscribe();
        await NextAsync(subscription);

        source.Missing = true;
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            while (true)
                await subscription.Frames.ReadAsync(timeout.Token).AsTask().WaitAsync(timeout.Token);
        });
        int captures = source.CaptureCount;
        await Task.Delay(150);
        Assert.Equal(captures, source.CaptureCount);
    }

    [Fact]
    public async Task CameraPipeline_ReadsLiveSettings_AndPreviewSnapshotShareTheRenderer()
    {
        using var dir = new TempDir();
        var store = new WorldStore(dir.Path);
        var scene = new SceneState(store);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var ptz = new PtzSimulator(store, time, NullLogger<PtzSimulator>.Instance);
        var manager = new FeedManager(scene, ptz, H264Support.Unavailable, time, store, NullLoggerFactory.Instance);

        var preview = manager.Preview("cam1");
        Assert.NotNull(preview);
        Assert.Same(preview, manager.Get("cam1", "Profile_1"));
        Assert.Equal(0, manager.RendererOf("cam1", "Profile_1").RenderCount);

        var snapshot = manager.Snapshot("cam1");
        Assert.NotNull(snapshot);
        using var subscription = preview!.Subscribe();
        var frame = await NextAsync(subscription);
        Assert.Same(snapshot, frame.Jpeg);
        Assert.Equal(1, manager.RendererOf("cam1", "Profile_1").RenderCount);
        Assert.Same(snapshot, manager.Snapshot("cam1"));

        // A live setting change is read on the next tick without a new subscription.
        store.Update(w =>
        {
            var camera = w.Cameras.Single(c => c.Id == "cam1");
            camera.Video.Width = 320;
            camera.Video.Height = 240;
        });
        EncodedFrame resized = frame;
        await WaitUntilAsync(() =>
        {
            if (subscription.Frames.TryRead(out var next)) resized = next;
            return resized.Width == 320 && resized.Height == 240;
        }, timeoutMs: 3000);
        Assert.Equal((320, 240), (resized.Width, resized.Height));
    }

    [FfmpegFact]
    public async Task H264Pipeline_RestartsItsEncoderOnSettingsChange_WithoutEndingTheSubscription()
    {
        var ffmpeg = H264Support.Detect(new SimOptions(), NullLogger.Instance).FfmpegPath!;
        var (_, scene) = CreateWorld();
        var source = new FakeSource { Codec = StreamCodec.H264, Width = 64, Height = 48, Fps = 10, BitrateKbps = 128, GovLength = 5 };
        var pipeline = new H264StreamPipeline("dev", "Profile_1", scene, source, ffmpeg, TimeProvider.System, NullLogger.Instance);

        using var first = pipeline.Subscribe();
        var unit = await first.Frames.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(unit.IsKeyFrame);
        Assert.Equal(1, pipeline.EncoderStartCount);

        using var second = pipeline.Subscribe();
        var secondUnit = await second.Frames.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(secondUnit.IsKeyFrame);
        Assert.Equal(1, pipeline.EncoderStartCount);

        source.BitrateKbps = 512;
        source.Width = 80;
        source.Height = 48;
        await WaitUntilAsync(() => pipeline.EncoderStartCount >= 2, timeoutMs: 5000);
        // The same subscription keeps receiving access units after the encoder restarted.
        var after = await first.Frames.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotEmpty(after.Nals);
        Assert.True(after.CaptureTimestamp > unit.CaptureTimestamp);
    }

    [FfmpegFact]
    public async Task H264Pipeline_RapidUnsubscribeAndResubscribe_UsesOneLoopAndEncoderPerRun()
    {
        var ffmpeg = H264Support.Detect(new SimOptions(), NullLogger.Instance).FfmpegPath!;
        var (_, scene) = CreateWorld();
        var source = new FakeSource { Codec = StreamCodec.H264, Width = 64, Height = 48, Fps = 30, BitrateKbps = 128, GovLength = 5 };
        var pipeline = new H264StreamPipeline("dev", "Profile_1", scene, source, ffmpeg, TimeProvider.System, NullLogger.Instance);

        for (int cycle = 1; cycle <= 5; cycle++)
        {
            var subscription = pipeline.Subscribe();
            try
            {
                var unit = await subscription.Frames.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                Assert.True(unit.IsKeyFrame);
                Assert.Equal(cycle, pipeline.EncoderStartCount);
            }
            finally
            {
                // The next cycle resubscribes at once, while the cancelled loop is still unwinding.
                subscription.Dispose();
            }
        }
    }

    [Fact]
    public async Task CameraPreviewAndRtsp_ReceiveTheSameEncodedFrameFromOnePipeline()
    {
        using var factory = new SimFactory();
        _ = factory.Services;
        var store = factory.Services.GetRequiredService<WorldStore>();
        var scene = factory.Services.GetRequiredService<SceneState>();
        // A scene with nothing moving makes every frame identical, so the preview and the RTSP client
        // must receive the very same cached JPEG generated once for the shared stream pipeline.
        store.Update(w =>
        {
            w.Walkers.Clear();
            w.Vehicles.Clear();
            w.Aircraft.Clear();
            foreach (var camera in w.Cameras) camera.MountedOnVehicleId = null;
        });
        await WaitForCamera(factory);
        var endpoints = factory.Services.GetRequiredService<RtspEndpoints>();
        int port = endpoints.PortOf("cam1")!.Value;

        using var http = factory.CreateClient();
        using var response = await http.GetAsync("/api/cameras/cam1/mjpeg", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var stream = await response.Content.ReadAsStreamAsync();
        var previewJpeg = await ReadMjpegFrameAsync(stream);

        await using var rtsp = await RtspTestClient.ConnectAsync(port);
        rtsp.Username = "admin";
        rtsp.Password = "admin";
        var setup = await rtsp.RequestAsync("SETUP", RtspTestClient.Url(port, "cam1/track1"),
            ("Transport", "RTP/AVP/TCP;unicast;interleaved=0-1"));
        Assert.Equal(200, setup.Status);
        Assert.Equal(200, (await rtsp.RequestAsync("PLAY", RtspTestClient.Url(port, "cam1"), ("Session", setup.SessionId!))).Status);
        var packets = await rtsp.ReadFrameAsync();
        var rtspJpeg = Rfc2435Reference.Depacketize(packets);
        // RTP/JPEG builds its own headers around the scan data, so compare the decoded pictures.
        var previewImage = StbImageSharp.ImageResult.FromMemory(previewJpeg, StbImageSharp.ColorComponents.RedGreenBlue);
        var rtspImage = StbImageSharp.ImageResult.FromMemory(rtspJpeg, StbImageSharp.ColorComponents.RedGreenBlue);
        Assert.Equal((previewImage.Width, previewImage.Height), (rtspImage.Width, rtspImage.Height));
        Assert.Equal(previewImage.Data, rtspImage.Data);
        Assert.Same(factory.Services.GetRequiredService<FeedManager>().Get("cam1", "Profile_1"),
            factory.Services.GetRequiredService<FeedManager>().Preview("cam1"));
    }

    private static async Task WaitForCamera(SimFactory factory)
    {
        var endpoints = factory.Services.GetRequiredService<RtspEndpoints>();
        for (int attempt = 0; attempt < 100 && endpoints.PortOf("cam1") is null; attempt++) await Task.Delay(50);
        Assert.NotNull(endpoints.PortOf("cam1"));
    }

    private static async Task<byte[]> ReadMjpegFrameAsync(Stream stream)
    {
        // Read until the blank line ending one part's headers, then its Content-Length bytes.
        var header = new List<byte>();
        var buffer = new byte[1];
        while (true)
        {
            int read = await stream.ReadAsync(buffer);
            Assert.True(read > 0, "the preview stream ended before the first frame");
            header.Add(buffer[0]);
            int count = header.Count;
            if (count >= 4 && header[^4] == '\r' && header[^3] == '\n' && header[^2] == '\r' && header[^1] == '\n')
                break;
        }
        string headers = Encoding.ASCII.GetString(header.ToArray());
        const string lengthHeader = "Content-Length: ";
        int at = headers.IndexOf(lengthHeader, StringComparison.OrdinalIgnoreCase);
        Assert.True(at >= 0, "the MJPEG part has no Content-Length header");
        int end = headers.IndexOf("\r\n", at, StringComparison.Ordinal);
        int length = int.Parse(headers[(at + lengthHeader.Length)..end], System.Globalization.CultureInfo.InvariantCulture);
        var jpeg = new byte[length];
        int offset = 0;
        while (offset < length)
        {
            int read = await stream.ReadAsync(jpeg.AsMemory(offset, length - offset));
            Assert.True(read > 0, "the preview stream ended inside a frame");
            offset += read;
        }
        return jpeg;
    }

}
