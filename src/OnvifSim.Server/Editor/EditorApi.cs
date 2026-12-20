using System.Net.ServerSentEvents;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using OnvifSim.Analytics;
using OnvifSim.Geometry;
using OnvifSim.Onvif;
using OnvifSim.Onvif.Services;
using OnvifSim.Ptz;
using OnvifSim.Recording;
using OnvifSim.Rendering;
using OnvifSim.Streaming;
using OnvifSim.Rtsp;
using OnvifSim.World;

namespace OnvifSim.Editor;

// The HTTP API under /api: what the browser editor reads and edits, and the camera previews any browser
// can open. Edits go to one part of the world at a time (an object, a camera, the terrain), each applied
// to the current world atomically, so the editor never overwrites what ONVIF clients changed elsewhere
// meanwhile. Every change is validated first; an invalid one is refused with 400 and the reason.
public static class EditorApi
{
    internal static readonly JsonSerializerOptions CompactJson = new(WorldStore.Json) { WriteIndented = false };
    // How often the event stream looks for changes: often enough for a moving PTZ head to look smooth.
    private static readonly TimeSpan EventInterval = TimeSpan.FromMilliseconds(100);
    // A joystick move lasts this long unless the editor renews it, so a camera stops soon after a tab
    // closes mid-move.
    private static readonly TimeSpan JoystickTimeout = TimeSpan.FromSeconds(1);

    public static void MapEditorApi(this WebApplication app)
    {
        MapWorld(app);
        MapGroundMap(app);
        MapOsm(app);
        WorldLibraryApi.MapWorldLibrary(app);
        MapCameraStreams(app);
        MapDeviceIo(app);
        MapLamps(app);
        MapPtz(app);
        MapAnalytics(app);
        MapGroundTruth(app);
        MapRecording(app);

        // The About box: which release this server is and when it was built.
        app.MapGet("/api/about", () => Results.Json(new
        {
            version = BuildInfo.Version,
            revision = BuildInfo.Revision,
            builtAt = BuildInfo.BuiltAt,
        }, CompactJson));

        app.MapPost("/api/meshes", (List<WorldObject> objects) =>
            objects.DistinctBy(o => o.Id).ToDictionary(o => o.Id, o => MeshData.From(SceneBuilder.ObjectMesh(o))));

        // Aircraft meshes for the editor: built from the aircraft's own settings, keyed by the ids sent.
        app.MapPost("/api/aircraft/meshes", (List<AircraftModel> aircraft) =>
            aircraft.DistinctBy(a => a.Id).ToDictionary(a => a.Id, a => MeshData.From(AircraftMesh.Build(a))));

        // The response enumerates the events with the request's own cancellation; shutdown ends them too.
        app.MapGet("/api/events", (WorldStore store, PtzSimulator ptz, OnvifHost onvif, RtspServer rtsp, RtspEndpoints rtspEndpoints,
                FeedManager feeds, RecordingLog recordings, IHostApplicationLifetime lifetime) =>
            TypedResults.ServerSentEvents(Events(store, ptz, onvif, rtsp, rtspEndpoints, feeds, recordings, lifetime.ApplicationStopping)));
    }

    // The picture of the ground under the world: a local cache, fetched once, never part of the world
    // file. The editor shows it under the terrain and bakes it again on request.
    private static void MapGroundMap(WebApplication app)
    {
        app.MapGet("/api/maps/{name}", (string name, TerrainMaps maps, HttpContext http) =>
        {
            var path = maps.PictureFile(name);
            if (path is null) return Results.NotFound(new { error = $"No map '{name}' is cached." });
            // The picture is this machine's cache and is baked again in place under the same name: a
            // browser must ask for it again rather than keep the one it already has.
            http.Response.Headers.CacheControl = "no-cache";
            return Results.File(path, "image/png");
        });

        app.MapGet("/api/maps/{name}/meta", (string name, TerrainMaps maps) =>
        {
            var meta = maps.ReadMeta(name);
            return meta is null ? Results.NotFound() : Results.Json(meta);
        });

        app.MapPost("/api/terrain/map/bake", async (BakeRequest? request, TerrainMaps maps, WorldStore store, CancellationToken cancellationToken) =>
        {
            var world = store.Current;
            // A world that names no map gets one under the editor's name; the world is told about it
            // afterwards, when the editor writes the terrain back.
            var name = string.IsNullOrWhiteSpace(request?.Name) ? world.Terrain.Map : request!.Name;
            if (string.IsNullOrWhiteSpace(name))
                return Results.BadRequest(new { error = "The world names no ground map (terrain.map)." });
            try
            {
                return Results.Json(await maps.BakeAsync(world, name, cancellationToken));
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });
    }

    // A bake may name the map itself, so a world without one yet can be given its first picture.
    public sealed record BakeRequest(string? Name);

    // The real world around a world: read once for its whole extent, then read from this machine.
    private static void MapOsm(WebApplication app)
    {
        // What is kept for this world already, if it still matches the world's extent.
        app.MapGet("/api/osm/area", (OsmService osm, WorldStore store) =>
            Results.Json(new { area = Summary(osm.Cached(store.Current, store.ActiveName)) }));

        // One request for the whole extent; after it a click costs nothing.
        app.MapPost("/api/osm/area", async (OsmService osm, WorldStore store, CancellationToken cancellationToken) =>
        {
            try
            {
                return Results.Json(new { area = Summary(await osm.DownloadAsync(store.Current, store.ActiveName, cancellationToken)) });
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The query's own deadline, not the browser hanging up: say what it means rather than
                // relaying "The operation was canceled".
                return Results.Json(
                    new { error = "OpenStreetMap did not answer in time; try again, or point ONVIFSIM_OSM_URL at a nearer Overpass server." },
                    statusCode: StatusCodes.Status502BadGateway);
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
            }
        });

        // What of the real world lies under a point of this one, out of what was kept.
        app.MapPost("/api/osm/pick", (OsmPick request, OsmService osm, WorldStore store) =>
        {
            var area = osm.Cached(store.Current, store.ActiveName);
            if (area is null)
                return Results.Json(new { error = "This world has no objects of the real world yet." },
                    statusCode: StatusCodes.Status409Conflict);
            return Results.Json(new { candidates = OsmService.Pick(area, request.X, request.Z) });
        });
    }

    private static object? Summary(OsmService.Area? area) => area is null
        ? null
        : new { area.South, area.West, area.North, area.East, area.FetchedAt, Count = area.Objects.Count };

    // A click on the ground, in the world's own metres.
    public sealed record OsmPick(float X, float Z);

    private static void MapWorld(WebApplication app)
    {        app.MapGet("/api/world", (WorldStore store) => Results.Json(store.Current, WorldStore.Json));

        app.MapPut("/api/world", (JsonElement body, WorldStore store, SimOptions options) =>
        {
            WorldModel? world;
            try
            {
                world = body.Deserialize<WorldModel>(WorldStore.Json);
            }
            catch (JsonException ex)
            {
                return Invalid(new InvalidWorldException($"The world cannot be read: {ex.Message}"));
            }
            if (world == null) return Invalid(new InvalidWorldException("The request has no world."));
            try
            {
                // An editor from before device streams and per-profile settings leaves those fields
                // out of its full-world save; keep the stored values unless the request clears them.
                PreserveDeviceFieldsMissingFromRequest(world, body, store.Current);
                foreach (var radar in world.Radars) RadarMedia.PruneProfileSettings(radar);
                WorldValidation.Check(world, options.OnvifBasePort, options.RtspPort);
            }
            catch (InvalidWorldException ex)
            {
                return Invalid(ex);
            }
            store.Replace(world);
            return Results.NoContent();
        });

        app.MapPut("/api/terrain", (TerrainModel terrain, WorldStore store, SimOptions options) =>
            Change(store, options, world => world.Terrain = terrain));

        app.MapPut("/api/environment", (EnvironmentModel environment, WorldStore store, SimOptions options) =>
            Change(store, options, world => world.Environment = environment));

        app.MapPut("/api/geo", (GeoModel geo, WorldStore store, SimOptions options) =>
            Change(store, options, world => world.Geo = geo));

        // PUT adds the object (road, walker, camera) or replaces the one with that id.
        app.MapPut("/api/objects/{id}", (string id, WorldObject obj, WorldStore store, SimOptions options) =>
        {
            obj.Id = id;
            return Change(store, options, world => Upsert(world.Objects, obj, o => o.Id == id));
        });

        app.MapDelete("/api/objects/{id}", (string id, WorldStore store, SimOptions options) =>
            Remove(store, options, world => world.Objects, o => o.Id == id));

        app.MapPut("/api/roads/{id}", (string id, RoadModel road, WorldStore store, SimOptions options) =>
        {
            road.Id = id;
            return Change(store, options, world => Upsert(world.Roads, road, r => r.Id == id));
        });

        app.MapDelete("/api/roads/{id}", (string id, WorldStore store, SimOptions options) =>
            Remove(store, options, world => world.Roads, r => r.Id == id));

        app.MapPut("/api/walkers/{id}", (string id, WalkerModel walker, WorldStore store, SimOptions options) =>
        {
            walker.Id = id;
            return Change(store, options, world => Upsert(world.Walkers, walker, w => w.Id == id));
        });

        app.MapDelete("/api/walkers/{id}", (string id, WorldStore store, SimOptions options) =>
            Remove(store, options, world => world.Walkers, w => w.Id == id));

        app.MapPut("/api/vehicles/{id}", (string id, VehicleModel vehicle, WorldStore store, SimOptions options) =>
        {
            vehicle.Id = id;
            return Change(store, options, world => Upsert(world.Vehicles, vehicle, v => v.Id == id));
        });

        app.MapDelete("/api/vehicles/{id}", (string id, WorldStore store, SimOptions options) =>
            Remove(store, options, world => world.Vehicles, v => v.Id == id));

        app.MapPut("/api/aircraft/{id}", (string id, AircraftModel aircraft, WorldStore store, SimOptions options) =>
        {
            aircraft.Id = id;
            return Change(store, options, world => Upsert(world.Aircraft, aircraft, a => a.Id == id));
        });

        app.MapDelete("/api/aircraft/{id}", (string id, WorldStore store, SimOptions options) =>
            Remove(store, options, world => world.Aircraft, a => a.Id == id));

        app.MapPut("/api/cameras/{id}", (string id, CameraModel camera, WorldStore store, SimOptions options) =>
        {
            camera.Id = id;
            return Change(store, options, world =>
            {
                var stored = world.Cameras.FirstOrDefault(c => SameId(c.Id, id));
                // Where the head points, its home and its presets belong to the PTZ simulator and ONVIF
                // clients; the editor turns the head with PTZ commands, so its copy may be out of date.
                if (stored?.Ptz != null && camera.Ptz != null)
                {
                    camera.Ptz.Position = stored.Ptz.Position;
                    camera.Ptz.Home = stored.Ptz.Home;
                    camera.Ptz.Presets = stored.Ptz.Presets;
                }
                // An editor too old to know about streams leaves the field out; it must not erase them.
                if (stored?.Streams != null && camera.Streams == null) camera.Streams = stored.Streams;
                // Relays, inputs and lamps are edited through /io, and their state changes on its own; a
                // saved panel must not put a stale switch position back.
                if (stored != null)
                {
                    camera.RelayOutputs = stored.RelayOutputs;
                    camera.DigitalInputs = stored.DigitalInputs;
                }
                Upsert(world.Cameras, camera, c => SameId(c.Id, id));
            });
        });

        // A camera's wires go with it; other cameras' wires into its devices would dangle.
        app.MapDelete("/api/cameras/{id}", (string id, WorldStore store, SimOptions options) =>
            store.Current.Cameras.Any(c => SameId(c.Id, id))
                ? Change(store, options, world =>
                {
                    world.Cameras.RemoveAll(c => SameId(c.Id, id));
                    world.Wires.RemoveAll(w => SameId(w.RelayCameraId, id) || SameId(w.InputCameraId, id));
                })
                : Results.NotFound());

        app.MapPut("/api/radars/{id}", (string id, JsonElement body, WorldStore store, SimOptions options) =>
        {
            RadarModel? radar;
            try
            {
                radar = body.Deserialize<RadarModel>(WorldStore.Json);
            }
            catch (JsonException ex)
            {
                return Invalid(new InvalidWorldException($"Radar {id}: the request cannot be read: {ex.Message}"));
            }
            if (radar == null) return Invalid(new InvalidWorldException($"Radar {id}: the request has no radar."));
            radar.Id = id;
            return Change(store, options, world =>
            {
                var stored = world.Radars.FirstOrDefault(r => SameId(r.Id, id));
                // An editor too old to know about streams leaves the field out; it must not erase
                // them. An explicit null clears the list back to the legacy stream.
                if (stored?.Streams != null && !HasProperty(body, "streams")) radar.Streams = stored.Streams;
                // Profile M settings of additional profiles are new too; an old editor must not erase them.
                if (stored?.ProfileSettings != null && !HasProperty(body, "profileSettings"))
                    radar.ProfileSettings = stored.ProfileSettings;
                // Removing a stream removes its Profile M settings: a new stream with the same token
                // gets the defaults, whether the editor sent the stale entry or left the field out.
                RadarMedia.PruneProfileSettings(radar);
                Upsert(world.Radars, radar, r => SameId(r.Id, id));
            });
        });

        app.MapDelete("/api/radars/{id}", (string id, WorldStore store, SimOptions options) =>
            Remove(store, options, world => world.Radars, r => SameId(r.Id, id)));
    }

    // A camera's relay outputs, digital inputs and the wires running from its relays.
    public sealed record CameraIoModel(
        List<RelayOutputModel>? RelayOutputs,
        List<DigitalInputModel>? DigitalInputs,
        List<WireModel>? Wires);

    public sealed record RelaySwitch(bool Active);

    // Relays, inputs and wires are saved apart from the camera: a switch or a wire changes what other
    // cameras' inputs read, and the live relay state must survive a save of the panel that shows it.
    private static void MapDeviceIo(WebApplication app)
    {
        app.MapPut("/api/cameras/{id}/io", (string id, CameraIoModel io, WorldStore store, SimOptions options) =>
        {
            if (!store.Current.Cameras.Any(c => SameId(c.Id, id))) return Results.NotFound();
            return Change(store, options, world =>
            {
                var camera = world.Cameras.First(c => SameId(c.Id, id));
                var relays = io.RelayOutputs ?? [];
                var inputs = io.DigitalInputs ?? [];
                // The state belongs to the event stream, not to a saved copy of the panel.
                foreach (var relay in relays)
                    relay.Active = camera.RelayOutputs.FirstOrDefault(r => DeviceIo.Same(r.Token, relay.Token))?.Active ?? false;
                camera.RelayOutputs = relays;
                camera.DigitalInputs = inputs;
                // This camera's wires are exactly what it sends; a wire into a device that is gone goes too.
                world.Wires.RemoveAll(w => DeviceIo.Same(w.RelayCameraId, id));
                world.Wires.RemoveAll(w => DeviceIo.Same(w.InputCameraId, id) && !inputs.Any(i => DeviceIo.Same(i.Token, w.InputToken)));
                foreach (var wire in io.Wires ?? [])
                {
                    wire.RelayCameraId = id;
                    world.Wires.Add(wire);
                }
            });
        });

        app.MapPut("/api/cameras/{id}/relays/{token}", (string id, string token, RelaySwitch body, DeviceIoController switches) =>
            switches.SetRelay(id, token, body.Active) ? Results.NoContent() : Results.NotFound());
    }

    // Lamps are actuators of the world, not of a camera: they are created, moved and deleted here, and
    // a wire from a relay reaches them by id.
    private static void MapLamps(WebApplication app)
    {
        app.MapPut("/api/lamps/{id}", (string id, LampModel lamp, WorldStore store, SimOptions options) =>
        {
            lamp.Id = id;
            return Change(store, options, world => Upsert(world.Lamps, lamp, l => SameId(l.Id, id)));
        });

        app.MapDelete("/api/lamps/{id}", (string id, WorldStore store, SimOptions options) =>
            store.Current.Lamps.Any(l => SameId(l.Id, id))
                ? Change(store, options, world =>
                {
                    world.Lamps.RemoveAll(l => SameId(l.Id, id));
                    world.Wires.RemoveAll(w => DeviceIo.Same(w.LampId, id));
                })
                : Results.NotFound());
    }

    private static void MapCameraStreams(WebApplication app)
    {
        app.MapGet("/api/cameras", (SceneState s) =>
            s.Current.World.Cameras.Select(c => new { c.Id, c.Name, c.Kind, c.Video }));

        app.MapGet("/api/cameras/{id}/snapshot.jpg", (string id, FeedManager feeds) =>
            feeds.Snapshot(id) is { } jpeg ? Results.Bytes(jpeg, "image/jpeg") : Results.NotFound());

        // Motion JPEG over HTTP: what the editor's camera preview shows, and any browser can open directly.
        app.MapGet("/api/cameras/{id}/mjpeg", async (string id, HttpContext ctx, FeedManager feeds, IHostApplicationLifetime lifetime) =>
            await ServeMjpegAsync(ctx, feeds.Preview(id), lifetime));

        // Radar preview: the selected JPEG stream's pipeline, the same one RTSP and snapshots use.
        app.MapGet("/api/radars/{id}/mjpeg", async (string id, string? token, HttpContext ctx, SceneState scene,
                RadarFeedManager feeds, IHostApplicationLifetime lifetime) =>
        {
            var streamToken = RadarPreviewToken(scene, id, token);
            await ServeMjpegAsync(ctx, streamToken == null ? null : feeds.Get(id, streamToken), lifetime);
        });

        app.MapGet("/api/radars/{id}/snapshot.jpg", (string id, string? token, SceneState scene, RadarFeedManager feeds) =>
        {
            var streamToken = RadarPreviewToken(scene, id, token);
            var jpeg = streamToken == null ? null : feeds.Get(id, streamToken)?.SnapshotJpeg();
            return jpeg is null ? Results.NotFound() : Results.Bytes(jpeg, "image/jpeg");
        });
    }

    // The radar stream a preview names: the requested token when it is a JPEG stream of this radar,
    // otherwise the first JPEG stream; null when the radar is absent or has no JPEG stream.
    private static string? RadarPreviewToken(SceneState scene, string radarId, string? token)
    {
        var radar = scene.FindRadar(radarId);
        if (radar == null) return null;
        var stream = string.IsNullOrWhiteSpace(token)
            ? RadarStreamsModel.PreviewStream(radar)
            : RadarStreamsModel.Find(radar, token);
        return stream is { Codec: StreamCodec.Jpeg } ? stream.Token : null;
    }

    // Streams already-encoded JPEG frames of one pipeline as multipart MJPEG. The subscription ends
    // when the browser closes the connection, the pipeline stops or the host shuts down.
    private static async Task ServeMjpegAsync(HttpContext ctx, JpegStreamPipeline? feed, IHostApplicationLifetime lifetime)
    {
        if (feed == null)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        const string boundary = "onvifsimframe";
        ctx.Response.ContentType = $"multipart/x-mixed-replace; boundary={boundary}";
        ctx.Response.Headers.CacheControl = "no-store";
        using var sub = feed.Subscribe();
        var body = ctx.Response.Body;
        // The stream never ends by itself, so end it on shutdown too; otherwise the host waits for it.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, lifetime.ApplicationStopping);
        try
        {
            await foreach (var frame in sub.Frames.ReadAllAsync(stop.Token))
            {
                var header = Encoding.ASCII.GetBytes(
                    $"--{boundary}\r\nContent-Type: image/jpeg\r\nContent-Length: {frame.Jpeg.Length}\r\n\r\n");
                await body.WriteAsync(header, stop.Token);
                await body.WriteAsync(frame.Jpeg, stop.Token);
                await body.WriteAsync("\r\n"u8.ToArray(), stop.Token);
                await body.FlushAsync(stop.Token);
            }
        }
        catch (OperationCanceledException) { }
    }

    // What the camera's analytics sees, look by look: the boxes and object ids its metadata stream sends,
    // for the editor to draw over the camera's picture. Each box also says where on the ground the walker
    // stands (x, z) and which way they face, which the metadata stream does not: ground truth for
    // checking what a client made of the box.
    private static void MapAnalytics(WebApplication app) =>
        app.MapGet("/api/cameras/{id}/analytics", (string id, AnalyticsManager analytics, IHostApplicationLifetime lifetime, CancellationToken requestAborted) =>
            analytics.Get(id) is { } camera
                ? (IResult)TypedResults.ServerSentEvents(Looks(camera, lifetime.ApplicationStopping, requestAborted))
                : Results.NotFound());

    private static async IAsyncEnumerable<SseItem<string>> Looks(
        CameraAnalytics camera, CancellationToken stopping, [EnumeratorCancellation] CancellationToken requestAborted = default)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, stopping);
        using var looks = camera.Subscribe();
        while (await WaitToReadAsync(looks.Frames, stop.Token))
            while (looks.Frames.TryRead(out var frame))
                yield return new SseItem<string>(JsonSerializer.Serialize(
                    frame.Objects.Select(o => new
                    {
                        id = o.ObjectId,
                        kind = o.Kind switch
                        {
                            DetectionKind.Vehicle => "vehicle",
                            DetectionKind.Aircraft => "aircraft",
                            DetectionKind.Drone => "drone",
                            _ => "person",
                        },
                        objectId = o.ObjectKey,
                        o.Box.Left, o.Box.Top, o.Box.Right, o.Box.Bottom,
                        x = o.Pose.X, z = o.Pose.Z, heading = o.Pose.Heading,
                    }),
                    CompactJson), "objects");
    }

    private static async Task<bool> WaitToReadAsync<T>(ChannelReader<T> reader, CancellationToken cancellationToken)
    {
        try
        {
            return await reader.WaitToReadAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    // Ground truth for tests outside the simulator: where a camera stands and looks, and where a walker is,
    // at this moment. A client that calibrates a camera or aims one at a person can be checked against
    // these; the editor does not use them. A camera's position is absolute (the terrain under it plus its
    // own height), its heading and pitch include the PTZ head, and hfov follows the zoom. forward, right
    // and up are the picture's own unit vectors in world space (rotation and all): with them a client
    // projects a point into the picture without knowing how the camera is mounted.
    private static void MapGroundTruth(WebApplication app)
    {
        app.MapGet("/api/cameras/{id}/pose", (string id, SceneState scene, PtzSimulator ptz, TimeProvider time) =>
        {
            var camera = scene.FindCamera(id);
            if (camera == null) return Results.NotFound();
            var head = camera.Kind == CameraKind.Ptz && camera.Ptz != null ? ptz.StateOf(camera) : (PtzState?)null;
            var pose = CameraPose.From(camera, scene.Current.World, time.GetUtcNow(), head?.Position ?? default);
            return Results.Json(new
            {
                utcTime = time.GetUtcNow(),
                position = new { x = pose.Position.X, y = pose.Position.Y, z = pose.Position.Z },
                heading = pose.Heading, pitch = pose.Pitch, roll = pose.Roll, hfov = pose.HFov,
                forward = Xyz(pose.Forward), right = Xyz(pose.Right), up = Xyz(pose.Up),
                pan = head?.Position.Pan, tilt = head?.Position.Tilt, zoom = head?.Position.Zoom,
                moving = head is { } h ? h.PanTiltMoving || h.ZoomMoving : (bool?)null,
            }, CompactJson);
        });

        // Turns a PTZ head until its picture is centred on a point of the world (absolute coordinates, as
        // pose reports them): an operator with a joystick putting a landmark in the crosshair. Answers
        // the pan and tilt it goes to, in degrees relative to the mount; a point the head cannot reach
        // within its limits is refused with 409.
        app.MapPost("/api/cameras/{id}/ptz/aim", (string id, Vec3 target, SceneState scene, PtzSimulator ptz, TimeProvider time) =>
        {
            var camera = scene.FindCamera(id);
            if (camera == null) return Results.NotFound();
            if (camera.Kind != CameraKind.Ptz || camera.Ptz is not { } limits)
                return Results.Problem($"Camera {camera.Id} has no PTZ head.", statusCode: StatusCodes.Status409Conflict);
            var now = time.GetUtcNow();
            var eye = CameraPose.From(camera, scene.Current.World, now, default).Position;
            var direction = new Vector3(target.X, target.Y, target.Z) - eye;
            if (direction.LengthSquared() < 1e-6f)
                return Results.Problem("The point is where the camera is.", statusCode: StatusCodes.Status409Conflict);
            var host = CameraPose.HostOf(camera, scene.Current.World, now);
            var (pan, tilt) = host is { } h
                ? CameraPose.PanTiltTowards(camera, direction, h.Orientation)
                : CameraPose.PanTiltTowards(camera, direction);
            if (!limits.EndlessPan)
            {
                // The same direction one turn either way may be the one inside the limits.
                pan = new[] { pan, pan - 360, pan + 360 }.FirstOrDefault(p => p >= limits.PanMin && p <= limits.PanMax, float.NaN);
                if (float.IsNaN(pan))
                    return Results.Problem($"Pan to that point is outside {limits.PanMin}..{limits.PanMax}.", statusCode: StatusCodes.Status409Conflict);
            }
            if (tilt < limits.TiltMin || tilt > limits.TiltMax)
                return Results.Problem($"Tilt {tilt:0.##} to that point is outside {limits.TiltMin}..{limits.TiltMax}.", statusCode: StatusCodes.Status409Conflict);
            ptz.MoveTo(camera, new PtzAxes(pan, tilt, null), default);
            return Results.Json(new { pan, tilt }, CompactJson);
        });

        app.MapGet("/api/walkers/{id}/pose", (string id, SceneState scene, TimeProvider time) =>
        {
            var snapshot = scene.Current;
            var walker = snapshot.World.Walkers.FirstOrDefault(w => SameId(w.Id, id));
            if (walker == null) return Results.NotFound();
            var now = time.GetUtcNow();
            var walk = WalkerMotion.PoseAt(walker, now);
            return Results.Json(new
            {
                utcTime = now, x = walk.X, y = snapshot.Scene.Terrain.HeightAt(walk.X, walk.Z), z = walk.Z, heading = walk.Heading,
            }, CompactJson);
        });

        app.MapGet("/api/vehicles/{id}/pose", (string id, SceneState scene, TimeProvider time) =>
        {
            var snapshot = scene.Current;
            var vehicle = snapshot.World.Vehicles.FirstOrDefault(v => SameId(v.Id, id));
            if (vehicle == null) return Results.NotFound();
            var now = time.GetUtcNow();
            var drive = VehicleMotion.PoseAt(vehicle, now);
            return Results.Json(new
            {
                utcTime = now, x = drive.X, y = snapshot.Scene.Terrain.HeightAt(drive.X, drive.Z), z = drive.Z, heading = drive.Heading,
            }, CompactJson);
        });

        app.MapGet("/api/aircraft/{id}/pose", (string id, SceneState scene, TimeProvider time) =>
        {
            var aircraft = scene.Current.World.Aircraft.FirstOrDefault(a => SameId(a.Id, id));
            if (aircraft == null) return Results.NotFound();
            var now = time.GetUtcNow();
            var flight = AircraftMotion.PoseAt(aircraft, now);
            return Results.Json(new
            {
                utcTime = now,
                x = flight.Position.X, y = flight.Position.Y, z = flight.Position.Z,
                yaw = flight.Yaw, pitch = flight.Pitch, roll = flight.Roll,
                speed = flight.Speed, moving = flight.Moving, velocity = Xyz(flight.Velocity),
            }, CompactJson);
        });
    }

    // The editor's joystick, sliders and home button drive the same simulator as ONVIF clients do.
    // Velocities are fractions of the top speed (-1..1), positions are degrees and zoom 0..1.
    private static void MapPtz(WebApplication app)
    {
        app.MapPost("/api/cameras/{id}/ptz/move", (string id, PtzAxes velocity, SceneState scene, PtzSimulator ptz) =>
            WithHead(scene, id, camera => ptz.MoveContinuously(camera, velocity, JoystickTimeout)));

        app.MapPost("/api/cameras/{id}/ptz/goto", (string id, PtzAxes position, SceneState scene, PtzSimulator ptz) =>
            WithHead(scene, id, camera => ptz.MoveTo(camera, position, default)));

        app.MapPost("/api/cameras/{id}/ptz/home", (string id, SceneState scene, PtzSimulator ptz) =>
            WithHead(scene, id, camera =>
            {
                var home = camera.Ptz!.Home;
                ptz.MoveTo(camera, new PtzAxes(home.Pan, home.Tilt, home.Zoom), default);
            }));

        app.MapPost("/api/cameras/{id}/ptz/stop", (string id, SceneState scene, PtzSimulator ptz) =>
            WithHead(scene, id, camera => ptz.Stop(camera, panTilt: true, zoom: true)));
    }

    public sealed record RecordingSwitch(bool Recording);
    public sealed record NetworkSwitch(bool Online);

    // A camera's own recording (its SD card) and its network, for tests of what a client does when a
    // camera drops off the network and comes back: the footage recorded meanwhile is what Profile G
    // replay then has to recover. Neither is part of the world: the recording is the simulator's
    // runtime state (recordings.json), and a restart brings every camera back online.
    private static void MapRecording(WebApplication app)
    {
        app.MapGet("/api/cameras/{id}/recording", (string id, SceneState scene, RecordingLog recordings, CameraNetwork network) =>
        {
            var camera = scene.FindCamera(id);
            if (camera == null) return Results.NotFound();
            return Results.Json(new
            {
                recording = recordings.IsRecording(camera.Id),
                online = network.IsOnline(camera.Id),
                retentionHours = camera.RecordingRetentionHours,
                spans = recordings.SpansOf(camera).Select(s => new { from = s.From, to = s.To }),
            }, CompactJson);
        });

        app.MapPut("/api/cameras/{id}/recording", (string id, RecordingSwitch body, SceneState scene, RecordingLog recordings) =>
        {
            var camera = scene.FindCamera(id);
            if (camera == null) return Results.NotFound();
            recordings.SetRecording(camera.Id, body.Recording);
            return Results.NoContent();
        });

        app.MapPut("/api/cameras/{id}/network", (string id, NetworkSwitch body, SceneState scene, CameraNetwork network) =>
        {
            var camera = scene.FindCamera(id);
            if (camera == null) return Results.NotFound();
            network.SetOnline(camera.Id, body.Online);
            return Results.NoContent();
        });
    }

    private static object Xyz(Vector3 v) => new { x = v.X, y = v.Y, z = v.Z };

    private static object Xyz(Vec3 v) => new { x = v.X, y = v.Y, z = v.Z };

    private static IResult WithHead(SceneState scene, string id, Action<CameraModel> command)
    {
        var camera = scene.FindCamera(id);
        if (camera == null) return Results.NotFound();
        if (camera.Kind != CameraKind.Ptz || camera.Ptz == null)
            return Results.Problem($"Camera {camera.Id} has no PTZ head.", statusCode: StatusCodes.Status409Conflict);
        command(camera);
        return Results.NoContent();
    }

    private static IResult Change(WorldStore store, SimOptions options, Action<WorldModel> change)
    {
        try
        {
            store.Update(world =>
            {
                change(world);
                WorldValidation.Check(world, options.OnvifBasePort, options.RtspPort);
            });
        }
        catch (InvalidWorldException ex)
        {
            return Invalid(ex);
        }
        return Results.NoContent();
    }

    // Deleting what is not there is a 404 that leaves the active world file alone.
    private static IResult Remove<T>(WorldStore store, SimOptions options, Func<WorldModel, List<T>> items, Predicate<T> match) =>
        items(store.Current).Exists(match)
            ? Change(store, options, world => items(world).RemoveAll(match))
            : Results.NotFound();

    private static IResult Invalid(InvalidWorldException ex) =>
        Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest, title: "The change was refused");

    private static void Upsert<T>(List<T> items, T item, Predicate<T> isSame)
    {
        int index = items.FindIndex(isSame);
        if (index < 0) items.Add(item);
        else items[index] = item;
    }

    private static bool SameId(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // Whether a JSON object names a property, ignoring case as the world serializer does. A missing
    // property and an explicit null mean different things to an update from an older editor.
    private static bool HasProperty(JsonElement body, string name) =>
        body.ValueKind == JsonValueKind.Object &&
        body.EnumerateObject().Any(property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase));

    // Fields an old editor did not know about are absent from its full-world request; the stored
    // device keeps them. A property present with null is an explicit clear and is left alone.
    private static void PreserveDeviceFieldsMissingFromRequest(WorldModel world, JsonElement body, WorldModel stored)
    {
        foreach (var element in ArrayProperty(body, "radars"))
        {
            string? id = StringProperty(element, "id");
            var radar = id == null ? null : world.Radars.FirstOrDefault(r => SameId(r.Id, id));
            var previous = id == null ? null : stored.Radars.FirstOrDefault(r => SameId(r.Id, id));
            if (radar == null || previous == null) continue;
            if (!HasProperty(element, "streams")) radar.Streams = previous.Streams;
            if (!HasProperty(element, "profileSettings")) radar.ProfileSettings = previous.ProfileSettings;
        }
        foreach (var element in ArrayProperty(body, "cameras"))
        {
            string? id = StringProperty(element, "id");
            var camera = id == null ? null : world.Cameras.FirstOrDefault(c => SameId(c.Id, id));
            var previous = id == null ? null : stored.Cameras.FirstOrDefault(c => SameId(c.Id, id));
            if (camera == null || previous == null) continue;
            if (!HasProperty(element, "streams")) camera.Streams = previous.Streams;
        }
    }

    private static IEnumerable<JsonElement> ArrayProperty(JsonElement body, string name)
    {
        if (body.ValueKind != JsonValueKind.Object) yield break;
        foreach (var property in body.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase) || property.Value.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var item in property.Value.EnumerateArray()) yield return item;
        }
    }

    private static string? StringProperty(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String)
                return property.Value.GetString();
        }
        return null;
    }

    // What the editor keeps in sync with: the world whenever it changes ("world"), the ONVIF ports and
    // streams on offer ("status") and where the PTZ heads point while they move ("ptz"). Each comes
    // first on connecting, then only when it changed.
    private static async IAsyncEnumerable<SseItem<string>> Events(WorldStore store, PtzSimulator ptz, OnvifHost onvif, RtspServer rtsp,
        RtspEndpoints rtspEndpoints, FeedManager feeds, RecordingLog recordings, CancellationToken stopping,
        [EnumeratorCancellation] CancellationToken requestAborted = default)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, stopping);
        using var timer = new PeriodicTimer(EventInterval);
        WorldModel? sentWorld = null;
        string? sentWorlds = null, sentStatus = null, sentHeads = null;
        // A switch from before the client connected is already reflected in world and worlds; only the
        // ones that happen while it watches are sent as events.
        long sentSwitchVersion = store.LastSwitch?.Version ?? 0;
        do
        {
            var (world, activeName, lastSwitch) = store.Snapshot();
            if (lastSwitch != null && lastSwitch.Version > sentSwitchVersion)
            {
                sentSwitchVersion = lastSwitch.Version;
                yield return new SseItem<string>(JsonSerializer.Serialize(new
                {
                    active = activeName,
                    previous = lastSwitch.Previous,
                    clearRecordings = lastSwitch.ClearRecordings,
                    switchVersion = lastSwitch.Version,
                }, CompactJson), "world-switched");
            }
            if (!ReferenceEquals(world, sentWorld))
            {
                sentWorld = world;
                yield return new SseItem<string>(JsonSerializer.Serialize(world, CompactJson), "world");
            }
            var worlds = JsonSerializer.Serialize(WorldLibraryApi.ListingOf(store, recordings), CompactJson);
            if (worlds != sentWorlds)
            {
                sentWorlds = worlds;
                yield return new SseItem<string>(worlds, "worlds");
            }
            var status = JsonSerializer.Serialize(new
            {
                rtspPort = rtsp.Port,
                rtspPorts = world.Cameras.ToDictionary(c => c.Id, c => rtspEndpoints.PortOf(c.Id)),
                h264 = feeds.H264Available,
                onvifPorts = world.Cameras.ToDictionary(c => c.Id, c => onvif.PortOf(c.Id)),
                radarPorts = world.Radars.ToDictionary(r => r.Id, r => onvif.PortOf(r.Id)),
                radarRtspPorts = world.Radars.ToDictionary(r => r.Id, r => rtspEndpoints.PortOf(r.Id)),
            }, CompactJson);
            if (status != sentStatus)
            {
                sentStatus = status;
                yield return new SseItem<string>(status, "status");
            }
            var heads = JsonSerializer.Serialize(
                world.Cameras.Where(c => c.Kind == CameraKind.Ptz && c.Ptz != null).ToDictionary(c => c.Id, c => HeadEvent.Of(ptz.StateOf(c))),
                CompactJson);
            if (heads != sentHeads)
            {
                sentHeads = heads;
                yield return new SseItem<string>(heads, "ptz");
            }
        }
        while (await NextTickAsync(timer, stop.Token));
    }

    private static async Task<bool> NextTickAsync(PeriodicTimer timer, CancellationToken cancellationToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private sealed record HeadEvent(float Pan, float Tilt, float Zoom, bool Moving)
    {
        public static HeadEvent Of(PtzState state) =>
            new(state.Position.Pan, state.Position.Tilt, state.Position.Zoom, state.PanTiltMoving || state.ZoomMoving);
    }

    // An object's mesh in its own coordinates, as base64 of little-endian float32 xyz triples (rgb 0..1
    // for colours) and uint32 triangle indices: what a three.js BufferGeometry takes as it is.
    public sealed record MeshData(string Positions, string Normals, string Colors, string Indices)
    {
        public static MeshData From(Mesh mesh) => new(
            Base64(mesh.Positions), Base64(mesh.Normals), Base64(mesh.Colors),
            Convert.ToBase64String(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(mesh.Indices))));

        // Vector3 is three consecutive floats, and every platform .NET runs the simulator on is little-endian.
        private static string Base64(List<Vector3> values) =>
            Convert.ToBase64String(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(values)));
    }
}
