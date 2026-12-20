using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using OnvifSim.Onvif;
using OnvifSim.Streaming;
using OnvifSim.World;
using StbImageSharp;

namespace OnvifSim.Tests;

// The radar preview over HTTP Motion JPEG: frames come from the stream's common pipeline (the same
// one RTSP and snapshots use), the selected JPEG stream token is honoured, live settings changes
// show up without reconnecting, and removing a stream ends its connection cleanly.
public class RadarPreviewApiTests(SimFactory factory) : IClassFixture<SimFactory>, IAsyncLifetime
{
    private const string RadarId = "radar-preview";
    private const string WalkerId = "walker-preview";

    private WorldStore Store => factory.Services.GetRequiredService<WorldStore>();
    private RadarFeedManager Feeds => factory.Services.GetRequiredService<RadarFeedManager>();
    private RtspEndpoints Endpoints => factory.Services.GetRequiredService<RtspEndpoints>();

    public async Task InitializeAsync()
    {
        Reset(Store);
        await WaitFor(() => Endpoints.PortOf(RadarId) != null);
    }

    public async Task DisposeAsync()
    {
        Store.Update(w => w.Radars.RemoveAll(r => r.Id == RadarId));
        await WaitFor(() => Endpoints.PortOf(RadarId) == null);
    }

    private static void Reset(WorldStore store)
    {
        store.Update(w =>
        {
            w.Cameras.Clear();
            w.Wires.Clear();
            w.Objects = [];
            w.Roads = [];
            w.Walkers = [new WalkerModel { Id = WalkerId, Route = [new GroundPoint(0, 0)], Speed = 0 }];
            w.Vehicles = [];
            w.Aircraft = [];
            w.Radars.RemoveAll(r => r.Id == RadarId);
            w.Radars.Add(new RadarModel
            {
                Id = RadarId,
                Streams =
                [
                    new StreamModel
                    {
                        Token = "Profile_1", Name = "Main", Codec = StreamCodec.Jpeg, Path = $"{RadarId}/main",
                        Video = new VideoModel { Width = 640, Height = 360, Fps = 10, Quality = 70 },
                    },
                    new StreamModel
                    {
                        Token = "Profile_2", Name = "Small", Codec = StreamCodec.Jpeg, Path = $"{RadarId}/small",
                        Video = new VideoModel { Width = 320, Height = 240, Fps = 10, Quality = 80 },
                    },
                ],
            });
        });
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail("The condition did not become true in time.");
    }

    [Fact]
    public async Task PreviewAndSnapshot_UseTheSelectedJpegStreamPipeline_AndTwoTabsShareIt()
    {
        using var client = factory.CreateClient();
        var snapshot = await client.GetByteArrayAsync($"/api/radars/{RadarId}/snapshot.jpg?token=Profile_2");
        var cold = ImageResult.FromMemory(snapshot, ColorComponents.RedGreenBlue);
        Assert.Equal((320, 240), (cold.Width, cold.Height));

        using var response1 = await client.GetAsync($"/api/radars/{RadarId}/mjpeg?token=Profile_2", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response1.StatusCode);
        Assert.StartsWith("multipart/x-mixed-replace", response1.Content.Headers.ContentType!.ToString());
        using var owner1 = new MjpegConnection(response1);
        var frame1 = ImageResult.FromMemory(await owner1.NextFrameAsync(), ColorComponents.RedGreenBlue);
        Assert.Equal((320, 240), (frame1.Width, frame1.Height));

        using var response2 = await client.GetAsync($"/api/radars/{RadarId}/mjpeg?token=Profile_2", HttpCompletionOption.ResponseHeadersRead);
        using var owner2 = new MjpegConnection(response2);
        var frame2 = ImageResult.FromMemory(await owner2.NextFrameAsync(), ColorComponents.RedGreenBlue);
        Assert.Equal((320, 240), (frame2.Width, frame2.Height));

        var pipeline = Feeds.Get(RadarId, "Profile_2");
        Assert.NotNull(pipeline);
        Assert.Same(Feeds.Preview(RadarId), Feeds.Get(RadarId, "Profile_1"));
        Assert.Equal(2, pipeline!.SubscriberCount);

        // The first JPEG stream remains the default when no token is named.
        var defaultSnapshot = ImageResult.FromMemory(await client.GetByteArrayAsync($"/api/radars/{RadarId}/snapshot.jpg"),
            ColorComponents.RedGreenBlue);
        Assert.Equal((640, 360), (defaultSnapshot.Width, defaultSnapshot.Height));

        owner1.Dispose();
        owner2.Dispose();
        await WaitFor(() => pipeline.SubscriberCount == 0);
    }

    [Fact]
    public async Task PreviewAndRtsp_SeeTheSamePictureAndShareOnePipeline()
    {
        using var client = factory.CreateClient();
        int port = Endpoints.PortOf(RadarId)!.Value;
        using var response = await client.GetAsync($"/api/radars/{RadarId}/mjpeg?token=Profile_1", HttpCompletionOption.ResponseHeadersRead);
        using var mjpeg = new MjpegConnection(response);
        var previewJpeg = await mjpeg.NextFrameAsync();

        await using (var rtsp = await RtspTestClient.ConnectAsync(port))
        {
            var setup = await rtsp.RequestAsync("SETUP", RtspTestClient.Url(port, $"{RadarId}/main/{RadarTestSupport.VideoTrack}"),
                ("Transport", "RTP/AVP/TCP;unicast;interleaved=0-1"));
            Assert.Equal(200, setup.Status);
            Assert.Equal(200, (await rtsp.RequestAsync("PLAY", RtspTestClient.Url(port, $"{RadarId}/main"),
                ("Session", setup.SessionId!))).Status);
            var packets = await rtsp.ReadFrameAsync();
            var rtspJpeg = Rfc2435Reference.Depacketize(packets);
            var previewImage = ImageResult.FromMemory(previewJpeg, ColorComponents.RedGreenBlue);
            var rtspImage = ImageResult.FromMemory(rtspJpeg, ColorComponents.RedGreenBlue);
            Assert.Equal((previewImage.Width, previewImage.Height), (rtspImage.Width, rtspImage.Height));
            // The world is static, so the shared source paints the same picture for preview and RTSP.
            Assert.Equal(previewImage.Data, rtspImage.Data);
            var pipeline = Feeds.Get(RadarId, "Profile_1");
            Assert.NotNull(pipeline);
            Assert.Equal(2, pipeline!.SubscriberCount);
        }
        mjpeg.Dispose();
        await WaitFor(() => Feeds.Get(RadarId, "Profile_1")!.SubscriberCount == 0);
    }

    [Fact]
    public async Task ChangingStreamSettings_ChangesTheLivePreviewWithoutReconnecting()
    {
        using var client = factory.CreateClient();
        using var response = await client.GetAsync($"/api/radars/{RadarId}/mjpeg?token=Profile_2", HttpCompletionOption.ResponseHeadersRead);
        using var mjpeg = new MjpegConnection(response);
        var before = ImageResult.FromMemory(await mjpeg.NextFrameAsync(), ColorComponents.RedGreenBlue);
        Assert.Equal((320, 240), (before.Width, before.Height));

        Store.Update(w =>
        {
            var stream = w.Radars.Single(r => r.Id == RadarId).Streams!.Single(s => s.Token == "Profile_2");
            stream.Video!.Width = 160;
            stream.Video!.Height = 120;
            stream.Video!.Fps = 20;
        });
        ImageResult after = before;
        for (int attempt = 0; attempt < 60 && (after.Width != 160 || after.Height != 120); attempt++)
            after = ImageResult.FromMemory(await mjpeg.NextFrameAsync(), ColorComponents.RedGreenBlue);
        Assert.Equal((160, 120), (after.Width, after.Height));
    }

    [Fact]
    public async Task RemovingTheSelectedStream_ClosesItsPreviewConnection()
    {
        using var client = factory.CreateClient();
        using var response = await client.GetAsync($"/api/radars/{RadarId}/mjpeg?token=Profile_2", HttpCompletionOption.ResponseHeadersRead);
        using var mjpeg = new MjpegConnection(response);
        await mjpeg.NextFrameAsync();

        Store.Update(w =>
        {
            var radar = w.Radars.Single(r => r.Id == RadarId);
            radar.Streams = radar.Streams!.Where(s => s.Token != "Profile_2").ToList();
        });
        // The removed stream ends the pipeline, which completes the MJPEG response instead of hanging.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var buffer = new byte[4096];
        while (true)
        {
            int read = await mjpeg.Stream.ReadAsync(buffer, timeout.Token);
            if (read == 0) break;
        }
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/radars/{RadarId}/snapshot.jpg?token=Profile_2")).StatusCode);
        using var remaining = await client.GetAsync($"/api/radars/{RadarId}/mjpeg?token=Profile_1", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, remaining.StatusCode);
    }

    [Fact]
    public async Task RadarWithoutJpegStreams_HasNoPreviewOrSnapshot()
    {
        using var client = factory.CreateClient();
        var put = await client.PutAsync($"/api/radars/{RadarId}", JsonContent.Create(new
        {
            name = "H.264 only",
            streams = new object[]
            {
                new
                {
                    token = "Profile_1", name = "H.264", codec = "h264", path = $"{RadarId}/h264",
                    h264 = new { width = 320, height = 240, fps = 10, bitrateKbps = 256, govLength = 10 },
                },
            },
        }, options: WorldStore.Json));
        Assert.True(put.StatusCode == HttpStatusCode.NoContent, await put.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/radars/{RadarId}/mjpeg")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/radars/{RadarId}/snapshot.jpg")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/radars/{RadarId}/mjpeg?token=Profile_1")).StatusCode);
        Reset(Store);
        await WaitFor(() => Endpoints.PortOf(RadarId) != null);
    }

    private sealed class MjpegConnection(HttpResponseMessage response) : IDisposable
    {
        private readonly Stream _stream = response.Content.ReadAsStream();
        public Stream Stream => _stream;

        public async Task<byte[]> NextFrameAsync()
        {
            var header = new List<byte>();
            var single = new byte[1];
            while (true)
            {
                int read = await _stream.ReadAsync(single);
                Assert.True(read > 0, "the preview stream ended before the next frame");
                header.Add(single[0]);
                int count = header.Count;
                if (count >= 4 && header[^4] == '\r' && header[^3] == '\n' && header[^2] == '\r' && header[^1] == '\n') break;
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
                int read = await _stream.ReadAsync(jpeg.AsMemory(offset, length - offset));
                Assert.True(read > 0, "the preview stream ended inside a frame");
                offset += read;
            }
            return jpeg;
        }

        public void Dispose() => response.Dispose();
    }
}
