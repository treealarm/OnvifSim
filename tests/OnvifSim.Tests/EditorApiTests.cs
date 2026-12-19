using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OnvifSim.Editor;
using OnvifSim.Onvif;
using OnvifSim.Streaming;
using OnvifSim.World;

namespace OnvifSim.Tests;

// The API the browser editor works with. Each test uses its own objects and cameras, or puts back
// what it changed, as the class shares one simulator.
public class EditorApiTests(SimFactory factory) : IClassFixture<SimFactory>
{
    private WorldStore Store => factory.Services.GetRequiredService<WorldStore>();

    private static JsonContent Json(object value) => JsonContent.Create(value, options: WorldStore.Json);

    private static async Task<string> ReasonOf(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("detail").GetString()!;

    [Fact]
    public async Task About_ReportsTheVersionAndTheBuildDate()
    {
        var client = factory.CreateClient();
        var about = await GetJson(client, "/api/about");
        Assert.Equal(DeviceIdentity.FirmwareVersion, about.GetProperty("version").GetString());
        var builtAt = about.GetProperty("builtAt").GetString();
        Assert.True(DateTimeOffset.TryParse(builtAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _),
            $"builtAt '{builtAt}' is not an ISO time");
    }

    [Fact]
    public async Task Objects_AreAddedReplacedAndDeleted_ByTheirId()
    {
        var client = factory.CreateClient();
        var added = await client.PutAsync("/api/objects/test-pine", Json(new { type = "tree.pine", position = new { x = 5, y = 0, z = 5 }, scale = new { x = 4, y = 12, z = 4 } }));
        Assert.Equal(HttpStatusCode.NoContent, added.StatusCode);
        Assert.Equal("tree.pine", Store.Current.Objects.Single(o => o.Id == "test-pine").Type);

        await client.PutAsync("/api/objects/test-pine", Json(new { type = "rock", scale = new { x = 2, y = 2, z = 2 } }));
        Assert.Equal("rock", Assert.Single(Store.Current.Objects, o => o.Id == "test-pine").Type);

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/objects/test-pine")).StatusCode);
        Assert.DoesNotContain(Store.Current.Objects, o => o.Id == "test-pine");
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync("/api/objects/test-pine")).StatusCode);
    }

    [Fact]
    public async Task RoadsAndWalkers_AreAddedAndDeleted_ByTheirId()
    {
        var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsync("/api/roads/test-road", Json(new { points = new[] { new { x = 0, z = 0 }, new { x = 20, z = 5 } }, width = 3 }))).StatusCode);
        Assert.Equal(3, Store.Current.Roads.Single(r => r.Id == "test-road").Width);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsync("/api/roads/test-road", Json(new { points = new[] { new { x = 0, z = 0 }, new { x = 20, z = 5 } }, closed = true }))).StatusCode);
        Assert.True(Store.Current.Roads.Single(r => r.Id == "test-road").Closed);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsync("/api/walkers/test-walker", Json(new { route = new[] { new { x = 1, z = 2 } }, @return = "reverse" }))).StatusCode);
        Assert.Equal(RouteReturn.Reverse, Store.Current.Walkers.Single(w => w.Id == "test-walker").Return);

        // A road of one point is no road.
        var single = await client.PutAsync("/api/roads/test-road", Json(new { points = new[] { new { x = 0, z = 0 } } }));
        Assert.Equal(HttpStatusCode.BadRequest, single.StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/roads/test-road")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/walkers/test-walker")).StatusCode);
        Assert.DoesNotContain(Store.Current.Roads, r => r.Id == "test-road");
        Assert.DoesNotContain(Store.Current.Walkers, w => w.Id == "test-walker");
    }

    [Fact]
    public async Task Vehicles_DriveTheirRoute_AndAreAddedAndDeleted_ByTheirId()
    {
        var client = factory.CreateClient();
        var put = await client.PutAsync("/api/vehicles/test-car", Json(new
        {
            route = new[] { new { x = 0, z = 20 }, new { x = 30, z = 20 } }, speed = 10, plate = "B777AA",
        }));
        Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);
        var car = Store.Current.Vehicles.Single(v => v.Id == "test-car");
        Assert.Equal("B777AA", car.Plate);

        var pose = await GetJson(client, "/api/vehicles/test-car/pose");
        Assert.False(string.IsNullOrEmpty(pose.GetProperty("utcTime").GetString()));
        Assert.InRange(pose.GetProperty("x").GetSingle(), 0, 30);

        var badPlate = await client.PutAsync("/api/vehicles/test-car", Json(new { route = new[] { new { x = 0, z = 20 } }, plate = "Ж777АА" }));
        Assert.Equal(HttpStatusCode.BadRequest, badPlate.StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/vehicles/test-car")).StatusCode);
        Assert.DoesNotContain(Store.Current.Vehicles, v => v.Id == "test-car");
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/vehicles/test-car/pose")).StatusCode);
    }

    [Fact]
    public async Task AnInvalidChange_IsRefusedWithTheReason_AndChangesNothing()
    {
        var client = factory.CreateClient();
        var before = Store.Current;

        var unknownType = await client.PutAsync("/api/objects/test-ufo", Json(new { type = "ufo", scale = new { x = 1, y = 1, z = 1 } }));
        Assert.Equal(HttpStatusCode.BadRequest, unknownType.StatusCode);
        Assert.Contains("unknown type 'ufo'", await ReasonOf(unknownType));

        var camera = JsonSerializer.Deserialize<WorldModel>(await client.GetStringAsync("/api/world"), WorldStore.Json)!.Cameras.Single(c => c.Id == "cam1");
        camera.Video.Width = 641;
        var oddSize = await client.PutAsync("/api/cameras/cam1", Json(camera));
        Assert.Equal(HttpStatusCode.BadRequest, oddSize.StatusCode);
        Assert.Contains("641x360", await ReasonOf(oddSize));

        // Camera ids are RTSP paths.
        var badId = await client.PutAsync("/api/cameras/no.dots", Json(new { kind = "fixed" }));
        Assert.Equal(HttpStatusCode.BadRequest, badId.StatusCode);

        Assert.Same(before, Store.Current);
    }

    [Fact]
    public async Task EditingACamera_KeepsWhereItsPtzHeadPoints()
    {
        var client = factory.CreateClient();
        var stale = JsonSerializer.Deserialize<WorldModel>(await client.GetStringAsync("/api/world"), WorldStore.Json)!.Cameras.Single(c => c.Id == "cam2");
        try
        {
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync("/api/cameras/cam2/ptz/goto", Json(new { pan = 20 }))).StatusCode);
            for (int i = 0; i < 50 && Store.Current.Cameras.Single(c => c.Id == "cam2").Ptz!.Pan != 20; i++) await Task.Delay(100);

            // The editor's copy still says pan 0; only the name is meant to change.
            stale.Name = "Renamed tower";
            Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsync("/api/cameras/cam2", Json(stale))).StatusCode);

            var saved = Store.Current.Cameras.Single(c => c.Id == "cam2");
            Assert.Equal(("Renamed tower", 20f), (saved.Name, saved.Ptz!.Pan));
        }
        finally
        {
            Store.Update(w =>
            {
                var cam2 = w.Cameras.Single(c => c.Id == "cam2");
                cam2.Name = "Tower PTZ";
                cam2.Ptz!.Position = new PtzPosition(0, -10, 0);
            });
        }
    }

    [Fact]
    public async Task Ptz_DrivesOnlyCamerasWithAHead()
    {
        var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync("/api/cameras/cam1/ptz/stop", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/cameras/nope/ptz/stop", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync("/api/cameras/cam2/ptz/stop", null)).StatusCode);
    }

    [Fact]
    public async Task Meshes_AreIndexedTriangles_KeyedByTheIdsSent()
    {
        var response = await factory.CreateClient().PostAsync("/api/meshes",
            Json(new[] { new { id = "a", type = "box", scale = new { x = 2, y = 2, z = 2 } }, new { id = "b", type = "house", scale = new { x = 8, y = 5, z = 10 } } }));
        var meshes = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        var box = meshes.GetProperty("a");
        int vertices = Convert.FromBase64String(box.GetProperty("positions").GetString()!).Length / 12;
        var indices = Convert.FromBase64String(box.GetProperty("indices").GetString()!);
        // A flat-shaded box: 6 faces of 2 triangles, each with vertices of its own.
        Assert.Equal((36, 36 * 4), (vertices, indices.Length));
        Assert.Equal(vertices * 12, Convert.FromBase64String(box.GetProperty("colors").GetString()!).Length);
        Assert.True(meshes.TryGetProperty("b", out _));
    }

    private static async Task<JsonElement> GetJson(HttpClient client, string url) =>
        JsonDocument.Parse(await client.GetStringAsync(url)).RootElement;

    [Fact]
    public async Task CameraPose_IsTheMountPlusTheHeadOnTopOfTheTerrain()
    {
        var client = factory.CreateClient();
        var cam1 = await GetJson(client, "/api/cameras/cam1/pose");
        var ground = new Terrain(Store.Current.Terrain).HeightAt(0, 60);
        Assert.Equal(6 + ground, cam1.GetProperty("position").GetProperty("y").GetSingle(), 3);
        Assert.Equal((0f, -8f, 75f), (cam1.GetProperty("heading").GetSingle(), cam1.GetProperty("pitch").GetSingle(), cam1.GetProperty("hfov").GetSingle()));
        Assert.Equal(JsonValueKind.Null, cam1.GetProperty("pan").ValueKind);

        await client.PutAsync("/api/cameras/test-pose", Json(new { name = "pose", kind = "ptz", position = new { x = 10, y = 5, z = 10 }, heading = 100, pitch = 0, ptz = new { } }));
        try
        {
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync("/api/cameras/test-pose/ptz/goto", Json(new { pan = 20, tilt = -10, zoom = 0 }))).StatusCode);
            JsonElement pose;
            var deadline = DateTime.UtcNow.AddSeconds(5);
            do
            {
                await Task.Delay(50);
                pose = await GetJson(client, "/api/cameras/test-pose/pose");
            }
            while (pose.GetProperty("moving").GetBoolean() && DateTime.UtcNow < deadline);

            Assert.False(pose.GetProperty("moving").GetBoolean());
            Assert.Equal(20f, pose.GetProperty("pan").GetSingle(), 3);
            Assert.Equal(120f, pose.GetProperty("heading").GetSingle(), 3);
            Assert.Equal(-10f, pose.GetProperty("pitch").GetSingle(), 3);
            Assert.Equal(60f, pose.GetProperty("hfov").GetSingle(), 3);
            // The picture's own axes, for a client that projects without knowing the mount.
            var forward = pose.GetProperty("forward");
            float h = 120 * MathF.PI / 180, p = -10 * MathF.PI / 180;
            Assert.Equal(MathF.Sin(h) * MathF.Cos(p), forward.GetProperty("x").GetSingle(), 4);
            Assert.Equal(MathF.Sin(p), forward.GetProperty("y").GetSingle(), 4);
            Assert.Equal(-MathF.Cos(h) * MathF.Cos(p), forward.GetProperty("z").GetSingle(), 4);
            Assert.Equal(0f, pose.GetProperty("right").GetProperty("y").GetSingle(), 4);
        }
        finally
        {
            await client.DeleteAsync("/api/cameras/test-pose");
        }
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/cameras/test-pose/pose")).StatusCode);
    }

    [Fact]
    public async Task Aim_CentresThePointWhateverTheMount_AndRefusesWhatTheHeadCannotReach()
    {
        var client = factory.CreateClient();
        // On its side ("on a fence"): pan sweeps up and down, tilt across.
        await client.PutAsync("/api/cameras/test-aim", Json(new
        {
            name = "aim", kind = "ptz", position = new { x = -20, y = 4, z = 30 }, heading = 30, pitch = 0, roll = 90,
            ptz = new { tiltMin = -90, tiltMax = 90 },
        }));
        try
        {
            var ground = new Terrain(Store.Current.Terrain);
            var target = new System.Numerics.Vector3(-8, ground.HeightAt(-8, 12), 12);
            var aimed = await client.PostAsync("/api/cameras/test-aim/ptz/aim", Json(new { x = target.X, y = target.Y, z = target.Z }));
            Assert.Equal(HttpStatusCode.OK, aimed.StatusCode);
            JsonElement pose;
            var deadline = DateTime.UtcNow.AddSeconds(10);
            do
            {
                await Task.Delay(50);
                pose = await GetJson(client, "/api/cameras/test-aim/pose");
            }
            while (pose.GetProperty("moving").GetBoolean() && DateTime.UtcNow < deadline);

            var eye = pose.GetProperty("position");
            var toTarget = System.Numerics.Vector3.Normalize(target - new System.Numerics.Vector3(
                eye.GetProperty("x").GetSingle(), eye.GetProperty("y").GetSingle(), eye.GetProperty("z").GetSingle()));
            var forward = pose.GetProperty("forward");
            var axis = new System.Numerics.Vector3(forward.GetProperty("x").GetSingle(), forward.GetProperty("y").GetSingle(), forward.GetProperty("z").GetSingle());
            double miss = Math.Acos(Math.Clamp(System.Numerics.Vector3.Dot(System.Numerics.Vector3.Normalize(axis), toTarget), -1, 1)) * 180 / Math.PI;
            Assert.True(miss < 0.05, $"the head looks {miss:0.###} degrees off the point");

            // Straight up is beyond a head that tilts at most 20 degrees above its mount's horizon.
            await client.PutAsync("/api/cameras/test-aim", Json(new
            {
                name = "aim", kind = "ptz", position = new { x = -20, y = 4, z = 30 }, heading = 30, ptz = new { },
            }));
            var refused = await client.PostAsync("/api/cameras/test-aim/ptz/aim", Json(new { x = -20, y = 500, z = 30 }));
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        }
        finally
        {
            await client.DeleteAsync("/api/cameras/test-aim");
        }
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync("/api/cameras/cam1/ptz/aim", Json(new { x = 0, y = 0, z = 0 }))).StatusCode);
    }

    [Fact]
    public async Task WalkerPose_IsWhereTheRouteSaysAtThisMoment()
    {
        var client = factory.CreateClient();
        await client.PutAsync("/api/walkers/test-standing", Json(new { route = new[] { new { x = 3, z = -4 } } }));
        try
        {
            var pose = await GetJson(client, "/api/walkers/test-standing/pose");
            Assert.Equal((3f, -4f), (pose.GetProperty("x").GetSingle(), pose.GetProperty("z").GetSingle()));
            Assert.Equal(new Terrain(Store.Current.Terrain).HeightAt(3, -4), pose.GetProperty("y").GetSingle(), 3);
        }
        finally
        {
            await client.DeleteAsync("/api/walkers/test-standing");
        }
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/walkers/test-standing/pose")).StatusCode);
    }

    [Fact]
    public async Task AnalyticsBoxes_SayWhereTheWalkerStands()
    {
        var client = factory.CreateClient();
        await client.PutAsync("/api/walkers/test-seen", Json(new { route = new[] { new { x = 2, z = 45 } } }));
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var response = await client.GetAsync("/api/cameras/cam1/analytics", HttpCompletionOption.ResponseHeadersRead, cts.Token);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));
            JsonElement? seen = null;
            while (seen == null && await reader.ReadLineAsync(cts.Token) is { } line)
            {
                if (!line.StartsWith("data: ")) continue;
                foreach (var o in JsonDocument.Parse(line["data: ".Length..]).RootElement.EnumerateArray())
                    if (o.GetProperty("objectId").GetString() == "test-seen") seen = o;
            }
            Assert.NotNull(seen);
            Assert.Equal((2f, 45f), (seen.Value.GetProperty("x").GetSingle(), seen.Value.GetProperty("z").GetSingle()));
        }
        finally
        {
            await client.DeleteAsync("/api/walkers/test-seen");
        }
    }

    [Fact]
    public async Task Events_StartWithTheWorld_TheServicesAndThePtzHeads()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var response = await factory.CreateClient().GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));

        var events = new Dictionary<string, JsonElement>();
        string? name = null;
        while (events.Count < 4 && await reader.ReadLineAsync(cts.Token) is { } line)
        {
            if (line.StartsWith("event: ")) name = line["event: ".Length..];
            else if (line.StartsWith("data: ") && name != null) events[name] = JsonDocument.Parse(line["data: ".Length..]).RootElement;
        }

        Assert.Equal(Store.Current.Cameras.Count, events["world"].GetProperty("cameras").GetArrayLength());
        Assert.Equal(Store.ActiveName, events["worlds"].GetProperty("active").GetString());
        Assert.Equal(factory.Services.GetRequiredService<OnvifHost>().PortOf("cam1"), events["status"].GetProperty("onvifPorts").GetProperty("cam1").GetInt32());
        Assert.Equal(factory.Services.GetRequiredService<RtspEndpoints>().PortOf("cam1"), events["status"].GetProperty("rtspPorts").GetProperty("cam1").GetInt32());
        Assert.True(events["ptz"].TryGetProperty("cam2", out var head));
        Assert.False(head.GetProperty("moving").GetBoolean());
    }

    [Fact]
    public async Task Radars_AreAddedReplacedAndDeleted_ByTheirId()
    {
        var client = factory.CreateClient();
        const string radarId = "test-radar";
        const string radarName = "test radar";
        const string renamed = "renamed radar";
        try
        {
            var put = await client.PutAsync($"/api/radars/{radarId}", Json(new { name = radarName }));
            Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);
            Assert.Equal(radarName, Store.Current.Radars.Single(r => r.Id == radarId).Name);

            var replace = await client.PutAsync($"/api/radars/{radarId}", Json(new { name = renamed }));
            Assert.Equal(HttpStatusCode.NoContent, replace.StatusCode);
            Assert.Equal(renamed, Assert.Single(Store.Current.Radars, r => r.Id == radarId).Name);

            var invalid = await client.PutAsync($"/api/radars/{radarId}", Json(new { bindAddress = "127.0.0.1" }));
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Contains("RTSP port", await ReasonOf(invalid));
            Assert.Equal(renamed, Store.Current.Radars.Single(r => r.Id == radarId).Name);

            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/radars/{radarId}")).StatusCode);
            Assert.DoesNotContain(Store.Current.Radars, r => r.Id == radarId);
            Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/radars/{radarId}")).StatusCode);
        }
        finally
        {
            await client.DeleteAsync($"/api/radars/{radarId}");
        }
    }

    [Fact]
    public async Task Events_ReportThePortsOfRadars()
    {
        var client = factory.CreateClient();
        const string radarId = "test-radar-ports";
        await client.PutAsync($"/api/radars/{radarId}", Json(new { name = "test radar" }));
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var response = await client.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead, cts.Token);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));

            JsonElement? status = null;
            string? name = null;
            while (status == null && await reader.ReadLineAsync(cts.Token) is { } line)
            {
                if (line.StartsWith("event: ")) name = line["event: ".Length..];
                else if (line.StartsWith("data: ") && name == "status") status = JsonDocument.Parse(line["data: ".Length..]).RootElement;
            }

            Assert.NotNull(status);
            Assert.True(status.Value.GetProperty("radarPorts").TryGetProperty(radarId, out _));
            Assert.True(status.Value.GetProperty("radarRtspPorts").TryGetProperty(radarId, out _));
        }
        finally
        {
            await client.DeleteAsync($"/api/radars/{radarId}");
        }
    }

    [Fact]
    public async Task TheGeoOrigin_IsEditedAsAWhole()
    {
        var client = factory.CreateClient();
        var before = Store.Current.Geo;
        var changed = new GeoModel { Latitude = 12.5, Longitude = -45, Elevation = 120, North = 90 };

        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsync("/api/geo", Json(changed))).StatusCode);
        Assert.Equal(12.5, Store.Current.Geo.Latitude);
        Assert.Equal(-45, Store.Current.Geo.Longitude);
        Assert.Equal(120, Store.Current.Geo.Elevation);
        Assert.Equal(90, Store.Current.Geo.North);

        var invalid = await client.PutAsync("/api/geo", Json(new GeoModel { Latitude = 91 }));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        await client.PutAsync("/api/geo", Json(before));
    }
}

public class WorldValidationTests
{
    [Fact]
    public void TheDefaultWorld_IsValid()
    {
        WorldValidation.Check(DefaultWorld.Create(), onvifBasePort: 8001);
    }

    [Fact]
    public void TwoCamerasOnOnePort_AreRefused_EvenWhenOneOfThemGetsItAutomatically()
    {
        var world = DefaultWorld.Create();
        // cam2 is second, so it gets 8002 automatically.
        world.Cameras.Single(c => c.Id == "cam1").OnvifPort = 8002;
        var error = Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: 8001));
        Assert.Contains("8002", error.Message);
    }

    [Fact]
    public void APtzCamera_NeedsPtzSettings()
    {
        var world = DefaultWorld.Create();
        world.Cameras.Single(c => c.Id == "cam2").Ptz = null;
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: 8001));
    }

    [Fact]
    public void ACarPlate_IsHeldToWhatTheFontCanDraw()
    {
        var world = DefaultWorld.Create();
        world.Objects.Add(new WorldObject { Id = "car1", Type = "car", Scale = new(1.8f, 1.45f, 4.4f), Plate = "A123BC" });
        WorldValidation.Check(world, onvifBasePort: 8001);

        world.Objects[^1].Plate = "ABCDEFGHI";
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: 8001));
        world.Objects[^1].Plate = "A123BC!";
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: 8001));
    }

    [Fact]
    public void AnAircraft_WithAnUnknownKindOrReturnMode_IsRefused()
    {
        const string aircraftId = "aircraft-1";
        var world = DefaultWorld.Create();
        var aircraft = new AircraftModel { Id = aircraftId, Route = [new Vec3(0, 50, 0)] };
        world.Aircraft.Add(aircraft);
        WorldValidation.Check(world, onvifBasePort: OnvifBasePort);

        aircraft.Kind = (AircraftKind)99;
        var kindError = Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: OnvifBasePort));
        Assert.Contains(aircraftId, kindError.Message);
        Assert.Contains("kind", kindError.Message, StringComparison.OrdinalIgnoreCase);

        aircraft.Kind = AircraftKind.FixedWing;
        aircraft.Return = (RouteReturn)99;
        var returnError = Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: OnvifBasePort));
        Assert.Contains(aircraftId, returnError.Message);
        Assert.Contains("return", returnError.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AStreamPath_IsUniqueAcrossTheWholeWorld()
    {
        var world = DefaultWorld.Create();
        world.Cameras.Single(c => c.Id == "cam1").Streams =
        [
            JpegStream("Profile_1", "Main", "cam1"),
            JpegStream("Profile_3", "Clash", "cam2"),
        ];

        var error = Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: 8001));
        Assert.Contains("already used", error.Message);
    }

    [Fact]
    public void AStreamPath_MustBeUrlSafeAndNotNameATrack()
    {
        foreach (var path in new[] { "bad path", "cam1/track1", "cam1/track2", "a/b/c/d/e" })
        {
            var world = DefaultWorld.Create();
            world.Cameras.Single(c => c.Id == "cam1").Streams = [JpegStream("Profile_1", "Main", path)];
            Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: 8001));
        }
    }

    [Fact]
    public void AStreamPath_CannotTakeTheReplayPath()
    {
        var world = DefaultWorld.Create();
        world.Cameras.Single(c => c.Id == "cam1").Streams = [JpegStream("Profile_1", "Main", "cam1/replay")];

        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: 8001));
    }

    [Fact]
    public void ACameraNeedsAtLeastOneStream_WithASettingsObjectOfItsCodec()
    {
        var world = DefaultWorld.Create();
        var camera = world.Cameras.Single(c => c.Id == "cam1");
        camera.Streams = [];
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: 8001));

        camera.Streams = [new StreamModel { Token = "Profile_1", Name = "Main", Codec = StreamCodec.Jpeg, Path = "cam1" }];
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: 8001));
    }

    [Fact]
    public void StreamTokens_AreUniqueWithinACamera()
    {
        var world = DefaultWorld.Create();
        world.Cameras.Single(c => c.Id == "cam1").Streams =
        [
            JpegStream("Profile_1", "Main", "cam1"),
            JpegStream("Profile_1", "Second", "cam1/second"),
        ];

        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: 8001));
    }

    [Fact]
    public void ABindAddress_NeedsAnIpAndAnExplicitRtspPort()
    {
        var world = DefaultWorld.Create();
        var camera = world.Cameras.Single(c => c.Id == "cam1");
        camera.BindAddress = "not-an-ip";
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: 8001));

        camera.BindAddress = "127.0.0.1";
        camera.RtspPort = 0;
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: 8001));

        camera.BindAddress = "0.0.0.0";
        camera.RtspPort = 8555;
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: 8001));
    }

    [Fact]
    public void AWildcardAndASpecificListener_CannotShareAPort()
    {
        var world = DefaultWorld.Create();
        var camera = world.Cameras.Single(c => c.Id == "cam1");
        camera.BindAddress = "127.0.0.1";
        camera.RtspPort = 8554;

        var error = Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: 8001, defaultRtspPort: 8554));
        Assert.Contains("8554", error.Message);
    }

    [Fact]
    public void TwoCameras_MayShareAPortWhenTheirAddressesDiffer()
    {
        var world = DefaultWorld.Create();
        var cam1 = world.Cameras.Single(c => c.Id == "cam1");
        var cam2 = world.Cameras.Single(c => c.Id == "cam2");
        cam1.BindAddress = "127.0.0.1";
        cam1.OnvifPort = 8001;
        cam1.RtspPort = 8601;
        cam2.BindAddress = "127.0.0.2";
        cam2.OnvifPort = 8001;
        cam2.RtspPort = 8601;

        WorldValidation.Check(world, onvifBasePort: 8001, defaultRtspPort: 8554);
    }

    private const string RadarId = "radar1";
    private const string SecondRadarId = "radar2";
    private const string CameraId = "cam1";
    private const int OnvifBasePort = 8001;
    private const int DefaultRtspPort = 8554;

    [Fact]
    public void ACameraAndARadar_CannotShareAnId()
    {
        var world = DefaultWorld.Create();
        world.Radars.Add(new RadarModel { Id = CameraId });

        var error = Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: OnvifBasePort));
        Assert.Contains(CameraId, error.Message);
    }

    [Fact]
    public void AWalkerAndAVehicle_CannotShareAnId()
    {
        var world = DefaultWorld.Create();
        const string sharedId = "w1";
        world.Vehicles.Add(new VehicleModel { Id = sharedId, Route = [new GroundPoint(0, 0)] });

        var error = Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: OnvifBasePort));
        Assert.Contains(sharedId, error.Message);
    }

    [Fact]
    public void ARadar_MustHaveASafeId_AShortName_ValidPortsAndUniqueUsers()
    {
        var world = DefaultWorld.Create();
        var radar = new RadarModel { Id = RadarId };
        world.Radars.Add(radar);
        WorldValidation.Check(world, onvifBasePort: OnvifBasePort);

        radar.Id = "bad.id";
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: OnvifBasePort));
        radar.Id = RadarId;

        radar.Name = new string('a', 65);
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: OnvifBasePort));
        radar.Name = new string('a', 64);
        WorldValidation.Check(world, onvifBasePort: OnvifBasePort);
        radar.Name = "Virtual radar";

        radar.OnvifPort = 65536;
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: OnvifBasePort));
        radar.OnvifPort = -1;
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: OnvifBasePort));
        radar.OnvifPort = 0;

        radar.RtspPort = 65536;
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: OnvifBasePort));
        radar.RtspPort = -1;
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: OnvifBasePort));
        radar.RtspPort = 0;

        radar.Users = [new UserModel { Username = "" }];
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: OnvifBasePort));
        radar.Users = [new UserModel { Username = "admin" }, new UserModel { Username = "ADMIN" }];
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: OnvifBasePort));
        radar.Users = [];

        WorldValidation.Check(world, onvifBasePort: OnvifBasePort);
    }

    [Fact]
    public void AnAutomaticOnvifPort_Beyond65535_IsRefused()
    {
        var world = DefaultWorld.CreateEmpty();
        world.Radars.Add(new RadarModel { Id = RadarId });
        world.Radars.Add(new RadarModel { Id = SecondRadarId });
        const int lastPort = 65535;

        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: lastPort));

        world.Radars.RemoveAt(1);
        WorldValidation.Check(world, onvifBasePort: lastPort);
    }

    [Fact]
    public void ARadarOnvifPort_CannotClashWithACameraOrAnotherRadar()
    {
        var world = DefaultWorld.Create();
        var radar = new RadarModel { Id = RadarId, OnvifPort = OnvifBasePort };
        world.Radars.Add(radar);
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: OnvifBasePort));

        radar.OnvifPort = OnvifBasePort + world.Cameras.Count;
        WorldValidation.Check(world, onvifBasePort: OnvifBasePort);

        world.Radars.Add(new RadarModel { Id = SecondRadarId, OnvifPort = radar.OnvifPort });
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: OnvifBasePort));
    }

    [Fact]
    public void AnOnvifPort_CannotClashWithAnRtspPort()
    {
        // A radar's ONVIF port against the cameras' RTSP port.
        var radarOnvif = DefaultWorld.Create();
        radarOnvif.Radars.Add(new RadarModel { Id = RadarId, OnvifPort = DefaultRtspPort });
        Assert.Throws<InvalidWorldException>(() =>
            WorldValidation.Check(radarOnvif, onvifBasePort: OnvifBasePort, defaultRtspPort: DefaultRtspPort));

        // A camera's ONVIF port against a radar's RTSP port.
        var radarRtsp = DefaultWorld.Create();
        radarRtsp.Radars.Add(new RadarModel { Id = RadarId, RtspPort = OnvifBasePort });
        Assert.Throws<InvalidWorldException>(() =>
            WorldValidation.Check(radarRtsp, onvifBasePort: OnvifBasePort, defaultRtspPort: DefaultRtspPort));

        // Two cameras.
        var cameras = DefaultWorld.Create();
        const int sharedPort = 8321;
        cameras.Cameras.Single(c => c.Id == CameraId).OnvifPort = sharedPort;
        cameras.Cameras.Single(c => c.Id == "cam2").RtspPort = sharedPort;
        Assert.Throws<InvalidWorldException>(() =>
            WorldValidation.Check(cameras, onvifBasePort: OnvifBasePort, defaultRtspPort: DefaultRtspPort));

        // Two radars.
        var radars = DefaultWorld.Create();
        radars.Radars.Add(new RadarModel { Id = RadarId, OnvifPort = sharedPort });
        radars.Radars.Add(new RadarModel { Id = SecondRadarId, RtspPort = sharedPort });
        Assert.Throws<InvalidWorldException>(() =>
            WorldValidation.Check(radars, onvifBasePort: OnvifBasePort, defaultRtspPort: DefaultRtspPort));
    }

    [Fact]
    public void ARadarBindAddress_NeedsAnIpAndAnExplicitRtspPort()
    {
        var world = DefaultWorld.Create();
        var radar = new RadarModel { Id = RadarId };
        world.Radars.Add(radar);

        radar.BindAddress = "not-an-ip";
        radar.RtspPort = 8601;
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: OnvifBasePort));

        radar.BindAddress = "127.0.0.1";
        radar.RtspPort = 0;
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: OnvifBasePort));

        radar.BindAddress = "0.0.0.0";
        radar.RtspPort = 8601;
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: OnvifBasePort));

        radar.BindAddress = "::";
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: OnvifBasePort));

        radar.BindAddress = "127.0.0.1";
        WorldValidation.Check(world, onvifBasePort: OnvifBasePort);
    }

    [Fact]
    public void AWildcardAndASpecificListener_CannotShareAPortWithARadar()
    {
        var world = DefaultWorld.Create();
        var radar = new RadarModel { Id = RadarId, BindAddress = "127.0.0.1", RtspPort = 8601 };
        world.Radars.Add(radar);

        radar.OnvifPort = OnvifBasePort;
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: OnvifBasePort));

        radar.OnvifPort = 0;
        radar.RtspPort = DefaultRtspPort;
        Assert.Throws<InvalidWorldException>(() =>
            WorldValidation.Check(world, onvifBasePort: OnvifBasePort, defaultRtspPort: DefaultRtspPort));

        radar.RtspPort = 8601;
        WorldValidation.Check(world, onvifBasePort: OnvifBasePort, defaultRtspPort: DefaultRtspPort);
    }

    [Fact]
    public void ARadarMayShareAPortWithACameraWhenTheirAddressesDiffer()
    {
        var world = DefaultWorld.Create();
        const int sharedPort = 8601;
        var camera = world.Cameras.Single(c => c.Id == CameraId);
        camera.BindAddress = "127.0.0.1";
        camera.OnvifPort = OnvifBasePort;
        camera.RtspPort = sharedPort;
        var radar = new RadarModel { Id = RadarId, BindAddress = "127.0.0.2", OnvifPort = OnvifBasePort, RtspPort = sharedPort };
        world.Radars.Add(radar);

        WorldValidation.Check(world, onvifBasePort: OnvifBasePort, defaultRtspPort: DefaultRtspPort);
    }

    [Fact]
    public void ARadarPath_IsClaimedInTheSharedPathTable()
    {
        var world = DefaultWorld.Create();
        world.Cameras.Single(c => c.Id == CameraId).Streams = [JpegStream("Profile_1", "Main", RadarId)];
        world.Radars.Add(new RadarModel { Id = RadarId });

        var error = Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: OnvifBasePort));
        Assert.Contains("already used", error.Message);
    }

    [Fact]
    public void ARadarPath_IsOneSafeSegment_SoItCannotTakeACameraReplayPath()
    {
        var world = DefaultWorld.Create();
        world.Radars.Add(new RadarModel { Id = CameraId + "/replay" });

        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(world, onvifBasePort: OnvifBasePort));
    }

    private static StreamModel JpegStream(string token, string name, string path) => new()
    {
        Token = token, Name = name, Codec = StreamCodec.Jpeg, Path = path, Video = new VideoModel(),
    };
}
