using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OnvifSim.Editor;
using OnvifSim.World;

namespace OnvifSim.Tests;

// The radar's stream description: the legacy computed default, explicit stream lists, validation of
// every inapplicable field, H.264 availability, and preservation of fields an old editor does not send.
public class RadarStreamModelTests
{
    private const string RadarId = "radar-streams";
    private const string SecondRadarId = "radar-streams-2";
    private const int OnvifBasePort = 8001;
    private const int DefaultRtspPort = 8554;

    private static WorldModel WorldWith(params RadarModel[] radars)
    {
        var world = DefaultWorld.Create();
        world.Radars.AddRange(radars);
        return world;
    }

    private static RadarModel Radar(Action<RadarModel>? change = null)
    {
        var radar = new RadarModel { Id = RadarId };
        change?.Invoke(radar);
        return radar;
    }

    private static StreamModel Jpeg(string token = "Profile_1", string path = "radar-streams/stream1") => new()
    {
        Token = token,
        Name = "JPEG " + token,
        Codec = StreamCodec.Jpeg,
        Path = path,
        Video = new VideoModel { Width = 640, Height = 360, Fps = 5, Quality = 80 },
    };

    private static StreamModel H264(string token = "Profile_2", string path = "radar-streams/h264") => new()
    {
        Token = token,
        Name = "H.264 " + token,
        Codec = StreamCodec.H264,
        Path = path,
        H264 = new H264Model { Width = 640, Height = 360, Fps = 10, BitrateKbps = 512, GovLength = 20 },
    };

    private static void Check(RadarModel radar) =>
        WorldValidation.Check(WorldWith(radar), OnvifBasePort, DefaultRtspPort);

    [Fact]
    public void OldRadarWithoutStreams_LoadsWithTheComputedLegacyStream()
    {
        var radar = JsonSerializer.Deserialize<RadarModel>($"{{\"id\":\"{RadarId}\"}}", WorldStore.Json)!;

        Assert.Null(radar.Streams);
        var stream = Assert.Single(RadarStreamsModel.Effective(radar));
        Assert.Equal(("Profile_1", "Radar View", StreamCodec.Jpeg, RadarId),
            (stream.Token, stream.Name, stream.Codec, stream.Path));
        Assert.Equal((1280, 720, 10, 70, 0),
            (stream.Video!.Width, stream.Video.Height, stream.Video.Fps, stream.Video.Quality, stream.Video.Rotate));
        Assert.Equal("VideoEncoder_1", RadarStreamsModel.EncoderTokenOf(stream));
        Check(radar);
    }

    [Fact]
    public void LegacyDefault_IsComputed_AndNeverWrittenIntoTheWorldJson()
    {
        var world = WorldWith(Radar());
        var json = JsonSerializer.Serialize(world, WorldStore.Json);

        Assert.DoesNotContain("\"streams\"", json);
        WorldValidation.Check(world, OnvifBasePort, DefaultRtspPort);
    }

    [Fact]
    public void ExplicitStreams_RoundTripAndKeepOldProfileSettings()
    {
        var radar = Radar(r =>
        {
            r.Streams = [Jpeg(), H264()];
            r.ProfileName = "Custom view";
            r.ProfileConfigurations = ["VideoSource", "VideoEncoder", "Metadata"];
            r.Metadata = new RadarMetadataModel { Name = "Custom metadata", Analytics = false };
        });
        var world = WorldWith(radar);

        var back = JsonSerializer.Deserialize<WorldModel>(JsonSerializer.Serialize(world, WorldStore.Json), WorldStore.Json)!
            .Radars.Single();
        Assert.Equal(["Profile_1", "Profile_2"], RadarStreamsModel.Effective(back).Select(s => s.Token));
        Assert.Equal("Custom view", back.ProfileName);
        Assert.False(back.Metadata!.Analytics);
        Assert.Equal(["VideoSource", "VideoEncoder", "Metadata"], back.ProfileConfigurations);
        Check(back);
    }

    [Fact]
    public void H264Visibility_FollowsEncoderAvailability_WhileJpegStaysOffered()
    {
        var radar = Radar(r => r.Streams = [Jpeg(), H264()]);

        var without = RadarStreamsModel.VisibleStreams(radar, hasH264: false);
        Assert.Equal(["Profile_1"], without.Select(s => s.Token));
        var with = RadarStreamsModel.VisibleStreams(radar, hasH264: true);
        Assert.Equal(["Profile_1", "Profile_2"], with.Select(s => s.Token));
        Assert.Equal("Profile_1", RadarStreamsModel.PreviewStream(radar)!.Token);

        // A radar may configure only H.264 streams; nothing is offered without an encoder and preview
        // reports no suitable stream rather than creating its own renderer.
        var h264Only = Radar(r => r.Streams = [H264()]);
        Assert.Empty(RadarStreamsModel.VisibleStreams(h264Only, hasH264: false));
        Assert.Null(RadarStreamsModel.PreviewStream(h264Only));
        Check(h264Only);
    }

    [Fact]
    public void InvalidStreamDefinitions_AreRefused()
    {
        void Invalid(Action<RadarModel> change) => Assert.Throws<InvalidWorldException>(() => Check(Radar(change)));

        Invalid(r => r.Streams = []);
        Invalid(r => r.Streams = [new StreamModel { Token = "Profile_1", Name = "No video", Codec = StreamCodec.Jpeg, Path = "radar-streams/a" }]);
        Invalid(r => r.Streams = [new StreamModel { Token = "Profile_1", Name = "No h264", Codec = StreamCodec.H264, Path = "radar-streams/a" }]);

        var badJpeg = Jpeg();
        badJpeg.Video!.Width = 1279;
        Invalid(r => r.Streams = [badJpeg]);
        var tooSmall = Jpeg();
        tooSmall.Video!.Height = 8;
        Invalid(r => r.Streams = [tooSmall]);
        var badFps = Jpeg();
        badFps.Video!.Fps = 31;
        Invalid(r => r.Streams = [badFps]);
        var badQuality = Jpeg();
        badQuality.Video!.Quality = 101;
        Invalid(r => r.Streams = [badQuality]);
        var rotated = Jpeg();
        rotated.Video!.Rotate = 90;
        Invalid(r => r.Streams = [rotated]);

        var badBitrate = H264();
        badBitrate.H264!.BitrateKbps = 16385;
        Invalid(r => r.Streams = [Jpeg(), badBitrate]);
        var badGov = H264();
        badGov.H264!.GovLength = 0;
        Invalid(r => r.Streams = [Jpeg(), badGov]);

        Invalid(r => r.Streams = [Jpeg("Profile_1", "radar-streams/a"), Jpeg("Profile_1", "radar-streams/b")]);
        Invalid(r => r.Streams = [Jpeg("Profile_1", "radar-streams/a"), Jpeg("Profile_2", "radar-streams/a")]);
        Invalid(r => r.Streams = [Jpeg("Profile_1", "cam1")]); // a camera already owns this RTSP path
        Invalid(r => r.Streams = [Jpeg("Profile_1", "radar-streams/track1")]);
        Invalid(r => r.Streams = [Jpeg("Main", "radar-streams/a")]);
        var longName = Jpeg("Profile_1", "radar-streams/a");
        longName.Name = new string('n', 65);
        Invalid(r => r.Streams = [longName]);
        Invalid(r => r.Streams = Enumerable.Range(1, 9).Select(i => Jpeg($"Profile_{i}", $"radar-streams/s{i}")).ToList());

        // Two radars cannot claim the same path either.
        var first = Radar();
        var second = new RadarModel { Id = SecondRadarId, Streams = [Jpeg(path: RadarId)] };
        Assert.Throws<InvalidWorldException>(() =>
            WorldValidation.Check(WorldWith(first, second), OnvifBasePort, DefaultRtspPort));
    }

    [Fact]
    public void IndependentRadars_KeepTheirOwnStreamLists()
    {
        var first = Radar(r => r.Streams = [Jpeg()]);
        var second = new RadarModel { Id = SecondRadarId, Streams = [Jpeg(path: "radar-streams-2/main")] };
        Check(first);
        WorldValidation.Check(WorldWith(first, second), OnvifBasePort, DefaultRtspPort);

        Assert.Equal("radar-streams/stream1", RadarStreamsModel.Effective(first).Single().Path);
        Assert.Equal("radar-streams-2/main", RadarStreamsModel.Effective(second).Single().Path);
    }
}

// The editor API for a radar: explicit streams are stored, an update from an editor that does not
// send the field leaves them alone, an explicit null returns to the legacy stream, and invalid
// definitions are refused without touching the world.
public class RadarStreamApiTests(SimFactory factory) : IClassFixture<SimFactory>
{
    private const string RadarId = "radar-stream-api";

    [Fact]
    public async Task PutRadar_PreservesAbsentStreams_AndClearsOnExplicitNull()
    {
        using var client = factory.CreateClient();
        try
        {
            var created = await client.PutAsync($"/api/radars/{RadarId}", JsonContent.Create(new
            {
                name = "Stream radar",
                users = Array.Empty<object>(),
                streams = new object[]
                {
                    new
                    {
                        token = "Profile_1", name = "Main JPEG", codec = "jpeg", path = $"{RadarId}/main",
                        video = new { width = 640, height = 360, fps = 5, quality = 80, rotate = 0 },
                    },
                    new
                    {
                        token = "Profile_2", name = "H.264", codec = "h264", path = $"{RadarId}/h264",
                        h264 = new { width = 640, height = 360, fps = 10, bitrateKbps = 512, govLength = 20 },
                    },
                },
            }, options: WorldStore.Json));
            Assert.Equal(HttpStatusCode.NoContent, created.StatusCode);

            var stored = await GetRadarAsync(client);
            Assert.Equal(2, stored.Streams!.Count);
            Assert.Equal(["Profile_1", "Profile_2"], stored.Streams.Select(s => s.Token));

            // An old editor replaces the radar without mentioning streams: they must survive.
            var oldUpdate = await client.PutAsync($"/api/radars/{RadarId}", JsonContent.Create(new
            {
                name = "Renamed by old editor",
                users = Array.Empty<object>(),
            }, options: WorldStore.Json));
            Assert.Equal(HttpStatusCode.NoContent, oldUpdate.StatusCode);
            stored = await GetRadarAsync(client);
            Assert.Equal("Renamed by old editor", stored.Name);
            Assert.Equal(2, stored.Streams!.Count);

            // An explicit null clears the list back to the computed legacy stream.
            var cleared = await client.PutAsync($"/api/radars/{RadarId}",
                new StringContent($"{{\"name\":\"Legacy again\",\"streams\":null}}", System.Text.Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.NoContent, cleared.StatusCode);
            stored = await GetRadarAsync(client);
            Assert.Null(stored.Streams);
            Assert.Equal("radar-stream-api", Assert.Single(RadarStreamsModel.Effective(stored)).Path);
        }
        finally
        {
            await client.DeleteAsync($"/api/radars/{RadarId}");
        }
    }

    [Fact]
    public async Task PutRadar_RefusesInvalidStreams_AndKeepsThePreviousWorld()
    {
        using var client = factory.CreateClient();
        try
        {
            var initial = await client.PutAsync($"/api/radars/{RadarId}", JsonContent.Create(new { name = "Valid" }, options: WorldStore.Json));
            Assert.Equal(HttpStatusCode.NoContent, initial.StatusCode);

            var invalid = await client.PutAsync($"/api/radars/{RadarId}", JsonContent.Create(new
            {
                name = "Broken",
                streams = new object[]
                {
                    new
                    {
                        token = "Profile_1", name = "Bad rotation", codec = "jpeg", path = $"{RadarId}/bad",
                        video = new { width = 640, height = 360, fps = 10, quality = 70, rotate = 90 },
                    },
                },
            }, options: WorldStore.Json));
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            var stored = await GetRadarAsync(client);
            Assert.Equal("Valid", stored.Name);
            Assert.Null(stored.Streams);
        }
        finally
        {
            await client.DeleteAsync($"/api/radars/{RadarId}");
        }
    }

    [Fact]
    public async Task PutWorld_PreservesAbsentStreamAndProfileFields_AndClearsOnExplicitNull()
    {
        using var client = factory.CreateClient();
        try
        {
            var created = await client.PutAsync($"/api/radars/{RadarId}", JsonContent.Create(new
            {
                name = "Stream radar",
                users = Array.Empty<object>(),
                streams = new object[]
                {
                    new
                    {
                        token = "Profile_1", name = "Main JPEG", codec = "jpeg", path = $"{RadarId}/main",
                        video = new { width = 640, height = 360, fps = 5, quality = 80, rotate = 0 },
                    },
                    new
                    {
                        token = "Profile_2", name = "H.264", codec = "h264", path = $"{RadarId}/h264",
                        h264 = new { width = 640, height = 360, fps = 10, bitrateKbps = 512, govLength = 20 },
                    },
                },
            }, options: WorldStore.Json));
            Assert.Equal(HttpStatusCode.NoContent, created.StatusCode);

            var stored = await GetRadarAsync(client);
            stored.ProfileSettings = new Dictionary<string, RadarProfileModel>(StringComparer.OrdinalIgnoreCase)
            {
                ["Profile_2"] = new()
                {
                    Name = "Old second",
                    Metadata = new RadarMetadataModel { Name = "Old metadata", Analytics = false },
                },
            };
            var putSettings = await client.PutAsync($"/api/radars/{RadarId}", JsonContent.Create(stored, options: WorldStore.Json));
            Assert.Equal(HttpStatusCode.NoContent, putSettings.StatusCode);

            // A full-world save from an editor that does not know streams or profileSettings.
            var oldRoot = JsonNode.Parse(await client.GetStringAsync("/api/world"))!.AsObject();
            var oldRadar = RadarNode(oldRoot);
            oldRadar.Remove("streams");
            oldRadar.Remove("profileSettings");
            var oldSave = await client.PutAsync("/api/world",
                new StringContent(oldRoot.ToJsonString(), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.NoContent, oldSave.StatusCode);

            var preserved = await GetRadarAsync(client);
            Assert.Equal(["Profile_1", "Profile_2"], preserved.Streams!.Select(s => s.Token));
            Assert.Equal("Old second", preserved.ProfileSettings!["Profile_2"].Name);
            Assert.Equal("Old metadata", preserved.ProfileSettings["Profile_2"].Metadata!.Name);

            // An explicit null in a full-world save clears them back to the legacy stream.
            var clearRoot = JsonNode.Parse(await client.GetStringAsync("/api/world"))!.AsObject();
            var clearRadar = RadarNode(clearRoot);
            clearRadar["streams"] = null;
            clearRadar["profileSettings"] = null;
            string clearText = clearRoot.ToJsonString();
            Assert.Contains("\"streams\":null", clearText);
            Assert.Contains("\"profileSettings\":null", clearText);
            var cleared = await client.PutAsync("/api/world", new StringContent(clearText, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.NoContent, cleared.StatusCode);

            var after = await GetRadarAsync(client);
            Assert.Null(after.Streams);
            Assert.Null(after.ProfileSettings);
            Assert.Single(RadarStreamsModel.Effective(after));
        }
        finally
        {
            await client.DeleteAsync($"/api/radars/{RadarId}");
        }
    }

    private static JsonObject RadarNode(JsonObject world) =>
        world["radars"]!.AsArray()
            .Single(node => node!["id"]!.GetValue<string>() == RadarId)!
            .AsObject();

    private static async Task<RadarModel> GetRadarAsync(HttpClient client)
    {
        var world = (await client.GetFromJsonAsync<WorldModel>("/api/world", WorldStore.Json))!;
        return world.Radars.Single(r => r.Id == RadarId);
    }
}
