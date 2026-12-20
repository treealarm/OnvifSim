using System.Diagnostics;
using System.Threading.Channels;
using OnvifSim.Analytics;
using OnvifSim.Onvif;
using OnvifSim.Onvif.Events;
using OnvifSim.Onvif.Services;
using OnvifSim.Recording;
using OnvifSim.Rtsp;
using OnvifSim.Rtsp.Rtp;
using OnvifSim.Security;
using OnvifSim.Streaming.H264;
using OnvifSim.World;

namespace OnvifSim.Streaming;

// The cameras and radars as the RTSP server streams them. Each stream's own path is its address (by
// default {cameraId} for the JPEG stream, {cameraId}/h264 for the H.264 one); {stream}/track1 is its
// video and {stream}/track2 the ONVIF metadata (analytics boxes, PTZ status for a camera; the synthetic
// view and ground truth for a radar, whose path is {radarId}). {cameraId}/replay is the camera's own
// recording (ReplayStreams). A stream is served only on its device's RTSP listener. Only the device's
// users may play them, and nobody while a camera's network is down.
public sealed class CameraStreams(
    SceneState scene, FeedManager feeds, AnalyticsManager analytics, RadarSessionManager radarSessions, RadarEventStream radarEvents,
    ReplayStreams replay, CameraNetwork network, HttpAuthenticator authenticator, RtspEndpoints endpoints)
    : IRtspMediaSource
{
    private const string VideoTrackName = "track1";
    private const string MetadataTrackName = "track2";
    // Constrained Baseline, level 4.1: what FfmpegH264Encoder asks x264 for. Taken from the SPS itself
    // once the camera has encoded a key frame.
    private const string DefaultProfileLevelId = "42C029";
    // When there is nothing new to tell, the metadata track still sends a document this often: ffmpeg
    // (and so many NVRs) waits for a packet on every track before showing anything.
    private static readonly TimeSpan MetadataHeartbeat = TimeSpan.FromSeconds(1);

    private sealed record Resolved(CameraModel? Camera, RadarModel? Radar, StreamModel? Stream, bool IsReplay)
    {
        public IReadOnlyList<UserModel> Users => Camera?.Users ?? Radar!.Users;
        public string Id => Camera?.Id ?? Radar!.Id;
    }

    public RtspMedia? Find(IReadOnlyList<string> path, int localPort)
    {
        if (Resolve(path, localPort) is not { } resolved) return null;
        if (resolved.Radar is { } radar)
        {
            // The profile's configuration set decides the stream: no VideoEncoder means no video track,
            // no Metadata means no metadata track.
            var tracks = new List<RtspTrack>();
            if (RadarMedia.SendsVideo(radar)) tracks.Add(RadarVideoTrack(radar.Id));
            if (RadarMedia.HasConfiguration(radar, "Metadata")) tracks.Add(RadarMetadataTrack(radar.Id));
            return tracks.Count == 0 ? null : new RtspMedia(DisplayName(radar), tracks);
        }
        var camera = resolved.Camera!;
        if (!network.IsOnline(camera.Id)) return null;
        if (resolved.IsReplay) return new RtspMedia(DisplayName(camera), [replay.VideoTrack(camera)]);
        if (resolved.Stream is not { } stream) return null;
        if (stream.Codec == StreamCodec.H264 && !feeds.H264Available) return null;
        return new RtspMedia(DisplayName(camera), [VideoTrack(camera, stream), MetadataTrack(camera.Id)]);
    }

    public bool IsAuthorized(RtspRequest request, IReadOnlyList<string> path, int localPort)
    {
        var resolved = Resolve(path, localPort);
        return resolved is not null
               && authenticator.IsAuthorized(request.Method, request.Header("Authorization"), resolved.Users);
    }

    public IEnumerable<string> Challenges() => authenticator.Challenges();

    // Which device owns a stream or replay URL on a listener, for a session that must be cut off.
    public string? DeviceIdOf(int localPort, IReadOnlyList<string> path) => Resolve(path, localPort)?.Id;

    // The radar that owns a stream URL on a listener, or null for a camera stream.
    public string? RadarIdOf(int localPort, IReadOnlyList<string> path) => Resolve(path, localPort)?.Radar?.Id;

    // Whether the URL still names a stream, for closing sessions of a stream that was deleted.
    public bool Exists(WorldModel world, int localPort, IReadOnlyList<string> path) => Resolve(world, path, localPort) != null;

    // The camera or radar and stream a URL names on a listener, or null. The replay path is the
    // camera's id followed by replay; stream paths are the ones the camera's world entry gives, and a
    // radar has its one fixed path.
    private Resolved? Resolve(IReadOnlyList<string> path, int localPort) =>
        Resolve(scene.Current.World, path, localPort);

    private Resolved? Resolve(WorldModel world, IReadOnlyList<string> path, int localPort)
    {
        string text = string.Join('/', path);
        foreach (var camera in world.Cameras)
        {
            if (endpoints.PortOf(camera.Id) != localPort) continue;
            if (string.Equals(text, CameraStreamsModel.ReplayPath(camera), StringComparison.OrdinalIgnoreCase))
                return new Resolved(camera, null, null, true);
            var stream = CameraStreamsModel.Effective(camera)
                .FirstOrDefault(candidate => string.Equals(candidate.Path, text, StringComparison.OrdinalIgnoreCase));
            if (stream != null) return new Resolved(camera, null, stream, false);
        }
        foreach (var radar in world.Radars)
        {
            if (endpoints.PortOf(radar.Id) != localPort) continue;
            if (string.Equals(text, DeviceEndpoints.RadarPath(radar), StringComparison.OrdinalIgnoreCase))
                return new Resolved(null, radar, null, false);
        }
        return null;
    }

    private static string DisplayName(CameraModel camera) => camera.Name.Length > 0 ? camera.Name : camera.Id;

    private static string DisplayName(RadarModel radar) => radar.Name.Length > 0 ? radar.Name : radar.Id;

    private RtspTrack VideoTrack(CameraModel camera, StreamModel stream)
    {
        if (stream.Codec == StreamCodec.Jpeg)
        {
            var video = CameraStreamsModel.VideoOf(camera, stream);
            return new RtspTrack(VideoTrackName, "video", JpegPacketizer.PayloadType, "JPEG", (sender, cancellationToken) =>
                feeds.Get(camera.Id, stream.Token) is { } feed ? SendJpegAsync(feed, sender, cancellationToken) : Task.CompletedTask)
            {
                FrameRate = video.Fps,
            };
        }

        // SPS and PPS go into the SDP when the camera has already encoded a key frame at its current
        // settings; before that clients take them from the stream, where they precede every key frame.
        var h264 = CameraStreamsModel.H264Of(camera, stream);
        var parameterSets = feeds.GetH264(camera.Id, stream.Token)?.ParameterSetsFor(h264);
        return new RtspTrack(VideoTrackName, "video", H264Packetizer.PayloadType, "H264", (sender, cancellationToken) =>
            feeds.GetH264(camera.Id, stream.Token) is { } feed ? SendH264Async(feed, sender, cancellationToken) : Task.CompletedTask)
        {
            FormatParameters = parameterSets is var (sps, pps)
                ? H264Packetizer.FormatParameters(sps, pps)
                : H264Packetizer.FormatParameters(DefaultProfileLevelId),
            FrameRate = h264.Fps,
        };
    }

    private RtspTrack MetadataTrack(string cameraId) =>
        new(MetadataTrackName, "application", MetadataPacketizer.PayloadType, MetadataPacketizer.EncodingName, (sender, cancellationToken) =>
            analytics.Get(cameraId) is { } camera ? SendMetadataAsync(camera, sender, cancellationToken) : Task.CompletedTask);

    // A radar has one fixed synthetic JPEG stream and its ground-truth metadata track, from the same
    // session and so the same ticks.
    private RtspTrack RadarVideoTrack(string radarId) =>
        new(VideoTrackName, "video", JpegPacketizer.PayloadType, "JPEG", (sender, cancellationToken) =>
            SendRadarVideoAsync(radarId, sender, cancellationToken))
        {
            FrameRate = RadarMedia.Fps,
        };

    private RtspTrack RadarMetadataTrack(string radarId) =>
        new(MetadataTrackName, "application", MetadataPacketizer.PayloadType, MetadataPacketizer.EncodingName, (sender, cancellationToken) =>
            SendRadarMetadataAsync(radarId, sender, cancellationToken));

    private static async Task SendJpegAsync(JpegStreamPipeline feed, RtpSender sender, CancellationToken cancellationToken)
    {
        using var subscription = feed.Subscribe();
        var batch = new RtpPacketBatch();
        await foreach (var frame in subscription.Frames.ReadAllAsync(cancellationToken))
        {
            batch.Clear();
            JpegPacketizer.Packetize(sender.Stream, frame.Jpeg, frame.CaptureTimestamp, batch);
            await sender.SendAsync(batch, cancellationToken);
        }
    }

    private static async Task SendH264Async(H264StreamPipeline feed, RtpSender sender, CancellationToken cancellationToken)
    {
        using var subscription = feed.Subscribe();
        var batch = new RtpPacketBatch();
        await foreach (var unit in subscription.Frames.ReadAllAsync(cancellationToken))
        {
            batch.Clear();
            H264Packetizer.Packetize(sender.Stream, unit.Nals, unit.CaptureTimestamp, batch);
            await sender.SendAsync(batch, cancellationToken);
        }
    }

    // One document for every look worth telling (IsWorthSending), the first one at once.
    private static async Task SendMetadataAsync(CameraAnalytics camera, RtpSender sender, CancellationToken cancellationToken)
    {
        using var looks = camera.Subscribe();
        var batch = new RtpPacketBatch();
        AnalyticsFrame? previous = null;
        var lastSent = DateTimeOffset.MinValue;
        await foreach (var frame in looks.Frames.ReadAllAsync(cancellationToken))
        {
            bool synchronize = camera.TakeSynchronizationPoint();
            if (synchronize || IsWorthSending(frame, previous, lastSent))
            {
                batch.Clear();
                MetadataPacketizer.Packetize(sender.Stream, MetadataDocument.Write(frame), Stopwatch.GetTimestamp(), batch);
                await sender.SendAsync(batch, cancellationToken);
                lastSent = frame.UtcTime;
            }
            previous = frame;
        }
    }

    // Like a camera, the track talks while there is something to tell: someone in view, someone who has
    // just left (the empty frame says so), a PTZ head on the move or just come to rest. Otherwise it only
    // says once in a while that the scene is empty.
    private static bool IsWorthSending(AnalyticsFrame frame, AnalyticsFrame? previous, DateTimeOffset lastSent) =>
        frame.Objects.Count > 0 || previous?.Objects.Count > 0
        || HeadMoves(frame) || (previous != null && HeadMoves(previous))
        || frame.UtcTime - lastSent >= MetadataHeartbeat;

    private static bool HeadMoves(AnalyticsFrame frame) =>
        frame.Camera.Metadata.PtzStatus && frame.Ptz is { } head && (head.PanTiltMoving || head.ZoomMoving);

    private async Task SendRadarVideoAsync(string radarId, RtpSender sender, CancellationToken cancellationToken)
    {
        if (radarSessions.Subscribe(radarId, RadarTrack.Video) is not { } subscription) return;
        using (subscription)
        {
            var batch = new RtpPacketBatch();
            await foreach (var frame in subscription.Frames.ReadAllAsync(cancellationToken))
            {
                if (frame.Jpeg is not { } jpeg) continue;
                if (scene.FindRadar(radarId) is not { } radar || !RadarMedia.SendsVideo(radar)) continue;
                batch.Clear();
                JpegPacketizer.Packetize(sender.Stream, jpeg, frame.CaptureTimestamp, batch);
                await sender.SendAsync(batch, cancellationToken);
            }
        }
    }

    // A radar's metadata track carries ground-truth documents (when the profile has the Analytics
    // configuration and the metadata configuration's Analytics flag is on) and Media events (when the
    // configuration has Events and the event passes its topic filter). Ground-truth documents go out
    // every tick while there are objects or deletions, the frame that removes the last object included,
    // then only a heartbeat once a second; SetSynchronizationPoint sends the next document at once.
    // Video and metadata of a tick share the capture timestamp, so both tracks are on the same timeline.
    private async Task SendRadarMetadataAsync(string radarId, RtpSender sender, CancellationToken cancellationToken)
    {
        if (radarSessions.Subscribe(radarId, RadarTrack.Metadata) is not { } subscription) return;
        using (subscription)
        using (var events = radarEvents.Subscribe(radarId))
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        using (var sendGate = new SemaphoreSlim(1, 1))
        {
            async Task SendDocumentAsync(byte[] document, long timestamp, CancellationToken token)
            {
                await sendGate.WaitAsync(token);
                try
                {
                    var batch = new RtpPacketBatch();
                    MetadataPacketizer.Packetize(sender.Stream, document, timestamp, batch);
                    await sender.SendAsync(batch, token);
                }
                finally
                {
                    sendGate.Release();
                }
            }
            var frames = SendRadarFramesAsync(radarId, subscription.Frames, SendDocumentAsync, linked.Token);
            var notifications = SendRadarEventsAsync(radarId, events.Reader, SendDocumentAsync, linked.Token);
            await Task.WhenAny(frames, notifications);
            linked.Cancel();
            try
            {
                await Task.WhenAll(frames, notifications);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
            }
        }
    }

    private async Task SendRadarFramesAsync(string radarId, RadarFrameQueue frames,
        Func<byte[], long, CancellationToken, Task> send, CancellationToken cancellationToken)
    {
        RadarFrame? previous = null;
        var lastSent = DateTimeOffset.MinValue;
        await foreach (var frame in frames.ReadAllAsync(cancellationToken))
        {
            if (frame.Metadata is not { } document) continue;
            // A client may remove the Metadata/Analytics configurations or switch the metadata
            // configuration's analytics flag off over Media2; the track sends no ground truth while
            // analytics is off and resumes with the next full document.
            if (scene.FindRadar(radarId) is not { } radar || !RadarMedia.SendsAnalytics(radar))
            {
                previous = null;
                continue;
            }
            bool first = previous == null;
            if (frame.SynchronizationPoint || first || IsWorthSendingRadar(frame, previous, lastSent))
            {
                await send(document, frame.CaptureTimestamp, cancellationToken);
                lastSent = frame.UtcTime;
            }
            previous = frame;
        }
    }

    private async Task SendRadarEventsAsync(string radarId, ChannelReader<RadarEvent> notifications,
        Func<byte[], long, CancellationToken, Task> send, CancellationToken cancellationToken)
    {
        await foreach (var notification in notifications.ReadAllAsync(cancellationToken))
        {
            if (scene.FindRadar(radarId) is not { } radar || !RadarMedia.AcceptsEvent(radar, notification.Topic)) continue;
            var document = MetadataDocument.WriteRadarEvents([notification.Notification]);
            await send(document, Stopwatch.GetTimestamp(), cancellationToken);
        }
    }

    private static bool IsWorthSendingRadar(RadarFrame frame, RadarFrame? previous, DateTimeOffset lastSent) =>
        frame.ObjectCount > 0 || frame.DeleteCount > 0 || previous is { ObjectCount: > 0 }
        || frame.UtcTime - lastSent >= MetadataHeartbeat;
}
