using System.Net;
using System.Text.RegularExpressions;
using OnvifSim.Geometry;
using OnvifSim.Onvif;
using OnvifSim.Onvif.Services;
using OnvifSim.World;

namespace OnvifSim.Editor;

// Checks a world before it replaces the current one, so a change from the editor (or a hand-written
// PUT) cannot hand the renderer, the encoders or the listeners something they cannot work with. The
// video ranges are the ones the Media service holds ONVIF clients to.
public static partial class WorldValidation
{
    private const int MinVideoSide = 16;
    // RTP/JPEG carries sizes in 8-pixel blocks up to 2040 (RFC 2435); H.264 is held to the same sizes.
    private const int MaxVideoSide = 2040;
    private const float MaxObjectSize = 1000;
    private const int MaxTerrainResolution = 1024;
    // A footprint of a few thousand points is a county, not a building; a prism of a hundred metres
    // is already a tower. Beyond these the renderer stops being the right tool.
    private const int MaxPrismPoints = 2000;
    private const float MaxPrismHeightM = 200;
    private const int MaxStreamPathLength = 128;
    private const int MaxEventTopicExpressions = 16;
    private const int MaxEventTopicExpressionLength = 1024;
    private const int MaxEventTopicDialectLength = 256;
    private const int MaxEventTopicNamespaces = 32;

    // Camera ids and device tokens stay URL-safe: they are RTSP paths, and appear in editor API URLs.
    [GeneratedRegex("^[A-Za-z0-9_-]{1,32}$")]
    private static partial Regex TokenPattern();

    // An XML namespace prefix used by a topic expression.
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_.-]*$")]
    private static partial Regex NamespacePrefixPattern();

    // Profile_1 ... Profile_8, and the legacy two.
    [GeneratedRegex("^Profile_[0-9]{1,3}$")]
    private static partial Regex StreamTokenPattern();

    // Up to four URL-safe path segments, e.g. cam1 or gate/lpr/main.
    [GeneratedRegex("^[A-Za-z0-9_.-]{1,32}(/[A-Za-z0-9_.-]{1,32}){0,3}$")]
    private static partial Regex StreamPathPattern();

    public static void Check(WorldModel world, int onvifBasePort, int defaultRtspPort = 8554)
    {
        CheckGeo(world.Geo);
        CheckTerrain(world.Terrain);
        CheckEnvironment(world.Environment);
        foreach (var obj in world.Objects) CheckObject(obj);
        RequireUnique(world.Objects.Select(o => o.Id), "Object id");
        foreach (var road in world.Roads) CheckRoad(road);
        RequireUnique(world.Roads.Select(r => r.Id), "Road id");
        foreach (var walker in world.Walkers) CheckWalker(walker);
        foreach (var vehicle in world.Vehicles) CheckVehicle(vehicle);
        foreach (var aircraft in world.Aircraft) CheckAircraft(aircraft);
        // The world id becomes the object's UUID, so walkers, vehicles and aircraft share one namespace.
        RequireUnique(
            world.Walkers.Select(w => w.Id).Concat(world.Vehicles.Select(v => v.Id)).Concat(world.Aircraft.Select(a => a.Id)),
            "Tracked entity id");
        foreach (var camera in world.Cameras)
        {
            CheckCamera(camera);
            bool onVehicle = !string.IsNullOrEmpty(camera.MountedOnVehicleId);
            bool onAircraft = !string.IsNullOrEmpty(camera.MountedOnAircraftId);
            Require(!(onVehicle && onAircraft),
                $"Camera {camera.Id}: it cannot be mounted on a vehicle and an aircraft at once.");
            if (onVehicle)
                Require(world.Vehicles.Any(v => string.Equals(v.Id, camera.MountedOnVehicleId, StringComparison.OrdinalIgnoreCase)),
                    $"Camera {camera.Id}: no vehicle with id '{camera.MountedOnVehicleId}'.");
            if (onAircraft)
                Require(world.Aircraft.Any(a => string.Equals(a.Id, camera.MountedOnAircraftId, StringComparison.OrdinalIgnoreCase)),
                    $"Camera {camera.Id}: no aircraft with id '{camera.MountedOnAircraftId}'.");
        }
        foreach (var radar in world.Radars) CheckRadar(radar);
        // Cameras and radars are ONVIF devices of one world: their ids address both devices and
        // RTSP paths, so they are unique together.
        RequireUnique(world.Cameras.Select(c => c.Id).Concat(world.Radars.Select(r => r.Id)), "Device id");
        CheckLamps(world);
        CheckStreams(world);
        CheckWires(world);
        CheckEndpoints(world, onvifBasePort, defaultRtspPort);
    }

    private static void CheckTerrain(TerrainModel terrain)
    {
        Require(terrain.Size is >= 10 and <= 10000, $"Terrain size {terrain.Size} m is outside 10..10000.");
        Require(terrain.Resolution is >= 1 and <= MaxTerrainResolution, $"Terrain resolution {terrain.Resolution} is outside 1..{MaxTerrainResolution}.");
        int samples = (terrain.Resolution + 1) * (terrain.Resolution + 1);
        // No heights at all is a flat terrain.
        Require(terrain.Heights.Length is 0 || terrain.Heights.Length == samples,
            $"Terrain of resolution {terrain.Resolution} needs {samples} heights, got {terrain.Heights.Length}.");
        Require(terrain.Heights.All(float.IsFinite), "Terrain heights must be finite numbers.");
        RequireTexture("Terrain", terrain.Texture, ["grass", "none"]);
    }

    // A surface's pattern is a word the mesh builder knows; an unknown one would silently draw a
    // smooth surface, so it is refused when the world is written.
    private static void RequireTexture(string what, string? texture, string[] allowed)
    {
        if (texture is null) return;
        Require(allowed.Contains(texture, StringComparer.OrdinalIgnoreCase),
            $"{what}: unknown texture '{texture}', expected one of {string.Join(", ", allowed)} or nothing.");
    }

    private static void CheckGeo(GeoModel geo)
    {
        Require(double.IsFinite(geo.Latitude) && geo.Latitude is >= -90 and <= 90,
            $"Latitude {geo.Latitude} is outside -90..90.");
        Require(double.IsFinite(geo.Longitude) && geo.Longitude is >= -180 and <= 180,
            $"Longitude {geo.Longitude} is outside -180..180.");
        Require(float.IsFinite(geo.Elevation), "The world's elevation must be a finite number.");
        Require(float.IsFinite(geo.North) && geo.North is >= 0 and <= 360,
            $"North {geo.North} is outside 0..360.");
    }

    private static void CheckEnvironment(EnvironmentModel env)
    {
        Require(env.SunElevation is >= -90 and <= 90, $"Sun elevation {env.SunElevation} is outside -90..90.");
        Require(env.FogStart >= 0 && env.FogEnd > env.FogStart, "Fog must start at 0 m or further and end beyond its start.");
        Require(env.FrustumLength is >= 1 and <= 1000, $"The field of view's length {env.FrustumLength} m is outside 1..1000.");
    }

    private static void CheckObject(WorldObject obj)
    {
        Require(obj.Id.Length > 0, "An object has no id.");
        Require(SceneBuilder.ObjectTypes.Contains(obj.Type), $"Object {obj.Id}: unknown type '{obj.Type}', expected one of {string.Join(", ", SceneBuilder.ObjectTypes)}.");
        Require(IsFinite(obj.Position) && float.IsFinite(obj.RotationY), $"Object {obj.Id}: position and rotation must be finite.");
        Require(obj.Scale is { X: > 0 and <= MaxObjectSize, Y: > 0 and <= MaxObjectSize, Z: > 0 and <= MaxObjectSize },
            $"Object {obj.Id}: every size must be above 0 and at most {MaxObjectSize} m.");
        RequireTexture($"Object {obj.Id}", obj.Texture, ["none", "grain", "tiles", "parking"]);
        if (obj.Type == "car") CheckPlate($"Object {obj.Id}", obj.Plate);
        if (obj.Type == "prism") CheckPrism(obj);
    }

    // A prism is any footprint extruded: the outline has to be the normalised one the renderer folds
    // into walls (see Polygon.Normalize), so that an opening's edge index means what it says. Editors
    // and importers normalise before they write; a hand-written outline that does not is refused here
    // rather than drawn inside out.
    private static void CheckPrism(WorldObject obj)
    {
        var points = obj.Points;
        Require(points is { Count: >= 3 }, $"Object {obj.Id}: a prism needs a footprint of at least three points.");
        int totalPoints = points!.Count + (obj.Holes?.Sum(h => h.Count) ?? 0);
        Require(totalPoints <= MaxPrismPoints,
            $"Object {obj.Id}: a footprint of {totalPoints} points, holes included, is beyond {MaxPrismPoints}.");
        Require(points.All(p => float.IsFinite(p.X) && float.IsFinite(p.Z)), $"Object {obj.Id}: every footprint point must be finite.");
        Require(MathF.Abs(obj.Scale.X - 1) < 1e-3f && MathF.Abs(obj.Scale.Z - 1) < 1e-3f,
            $"Object {obj.Id}: a prism's scale.x and scale.z must be 1 — its size is the footprint, not a stretch.");
        Require(obj.Scale.Y is >= 0.01f and <= MaxPrismHeightM,
            $"Object {obj.Id}: a prism's height {obj.Scale.Y} m is outside 0.01..{MaxPrismHeightM}.");

        var ring = Polygon.Normalize(points);
        Require(ring.Count == points.Count && SameRing(ring, points),
            $"Object {obj.Id}: the footprint must be normalised — counter-clockwise, without repeated or collinear points.");
        Require(Polygon.IsSimple(points), $"Object {obj.Id}: the footprint crosses itself, so it has no inside.");
        Require(MathF.Abs(Polygon.SignedArea(points)) >= Polygon.MinAreaM2,
            $"Object {obj.Id}: the footprint covers less than {Polygon.MinAreaM2} m².");

        CheckHoles(obj, points);

        foreach (var opening in obj.Openings ?? [])
        {
            Require(opening.Edge >= 0 && opening.Edge < points.Count,
                $"Object {obj.Id}: an opening names segment {opening.Edge}, beyond the footprint's {points.Count} segments.");
            var a = points[opening.Edge];
            var b = points[(opening.Edge + 1) % points.Count];
            float length = MathF.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Z - a.Z) * (b.Z - a.Z));
            Require(opening.Width > 0 && opening.Height > 0, $"Object {obj.Id}: an opening must have a positive width and height.");
            Require(opening.Sill >= 0, $"Object {obj.Id}: an opening's sill cannot be below the base.");
            Require(opening.Offset >= 0 && opening.Offset + opening.Width <= length + 1e-3f,
                $"Object {obj.Id}: an opening reaches past its segment ({length:0.##} m).");
            Require(opening.Sill + opening.Height <= obj.Scale.Y + 1e-3f,
                $"Object {obj.Id}: an opening is taller than the prism.");
        }
    }

    // A courtyard, and any other hole in a footprint: normalised the other way round from the outline
    // (see Polygon.NormalizeHole), simple, wholly inside it, touching neither the walls nor another
    // hole, and leaving enough material around it to be a building.
    private static void CheckHoles(WorldObject obj, IReadOnlyList<GroundPoint> points)
    {
        var holes = obj.Holes;
        if (holes is null || holes.Count == 0) return;

        for (int h = 0; h < holes.Count; h++)
        {
            string where = $"Object {obj.Id}: hole {h + 1}";
            var hole = holes[h];
            Require(hole is { Count: >= 3 }, $"{where} needs at least three points.");
            Require(hole.All(p => float.IsFinite(p.X) && float.IsFinite(p.Z)), $"{where}: every point must be finite.");

            var normalized = Polygon.NormalizeHole(hole);
            Require(normalized.Count == hole.Count && SameRing(normalized, hole),
                $"{where} must be normalised the other way round from the outline, without repeated or collinear points.");
            Require(Polygon.IsSimple(hole), $"{where} crosses itself, so it has no inside.");
            Require(MathF.Abs(Polygon.SignedArea(hole)) >= Polygon.MinAreaM2,
                $"{where} covers less than {Polygon.MinAreaM2} m².");
            Require(Polygon.HoleFits(points, hole), $"{where} is not inside the outline, or touches it.");

            for (int other = 0; other < holes.Count; other++)
            {
                if (other == h) continue;
                Require(!Polygon.RingsCross(hole, holes[other]), $"{where} crosses hole {other + 1}.");
                Require(!Polygon.Contains(holes[other], hole[0]), $"{where} lies inside hole {other + 1}.");
            }
        }

        float net = MathF.Abs(Polygon.SignedArea(points)) - holes.Sum(h => MathF.Abs(Polygon.SignedArea(h)));
        Require(net >= Polygon.MinAreaM2,
            $"Object {obj.Id}: the footprint leaves less than {Polygon.MinAreaM2} m² around its holes.");
    }

    private static bool SameRing(IReadOnlyList<GroundPoint> a, IReadOnlyList<GroundPoint> b)
    {
        for (int i = 0; i < a.Count; i++)
            if (MathF.Abs(a[i].X - b[i].X) > 1e-3f || MathF.Abs(a[i].Z - b[i].Z) > 1e-3f)
                return false;
        return true;
    }

    private static void CheckRoad(RoadModel road)
    {
        Require(road.Id.Length > 0, "A road has no id.");
        Require(road.Points.Count >= 2, $"Road {road.Id} needs at least two points.");
        Require(road.Points.All(IsFinite), $"Road {road.Id}: points must be finite.");
        Require(road.Width is >= 0.5f and <= 50, $"Road {road.Id}: width {road.Width} m is outside 0.5..50.");
        RequireTexture($"Road {road.Id}", road.Texture, ["asphalt", "none"]);
    }

    private static void CheckWalker(WalkerModel walker)
    {
        Require(walker.Id.Length > 0, "A walker has no id.");
        Require(walker.Route.Count >= 1, $"Walker {walker.Id} needs at least one point to stand on.");
        Require(walker.Route.All(IsFinite), $"Walker {walker.Id}: route points must be finite.");
        Require(walker.Speed is >= 0 and <= 10, $"Walker {walker.Id}: speed {walker.Speed} m/s is outside 0..10.");
        Require(walker.Height is >= 0.5f and <= 3, $"Walker {walker.Id}: height {walker.Height} m is outside 0.5..3.");
    }

    private static void CheckVehicle(VehicleModel vehicle)
    {
        Require(vehicle.Id.Length > 0, "A vehicle has no id.");
        Require(vehicle.Route.Count >= 1, $"Vehicle {vehicle.Id} needs at least one point to stand on.");
        Require(vehicle.Route.All(IsFinite), $"Vehicle {vehicle.Id}: route points must be finite.");
        Require(vehicle.Speed is >= 0 and <= 50, $"Vehicle {vehicle.Id}: speed {vehicle.Speed} m/s is outside 0..50.");
        Require(vehicle.Width is >= 0.5f and <= 5, $"Vehicle {vehicle.Id}: width {vehicle.Width} m is outside 0.5..5.");
        Require(vehicle.Height is >= 0.5f and <= 5, $"Vehicle {vehicle.Id}: height {vehicle.Height} m is outside 0.5..5.");
        Require(vehicle.Length is >= 1 and <= 15, $"Vehicle {vehicle.Id}: length {vehicle.Length} m is outside 1..15.");
        CheckPlate($"Vehicle {vehicle.Id}", vehicle.Plate);
    }

    private static void CheckAircraft(AircraftModel aircraft)
    {
        Require(aircraft.Id.Length > 0, "An aircraft has no id.");
        Require(Enum.IsDefined(aircraft.Kind),
            $"Aircraft {aircraft.Id}: kind {aircraft.Kind} is not one of {string.Join(", ", Enum.GetNames<AircraftKind>())}.");
        Require(Enum.IsDefined(aircraft.Return),
            $"Aircraft {aircraft.Id}: return mode {aircraft.Return} is not one of {string.Join(", ", Enum.GetNames<RouteReturn>())}.");
        Require(aircraft.Route.Count >= 1, $"Aircraft {aircraft.Id} needs at least one point to fly to.");
        Require(aircraft.Route.All(IsFinite), $"Aircraft {aircraft.Id}: route points must be finite.");
        Require(aircraft.Speed is >= 0 and <= 400, $"Aircraft {aircraft.Id}: speed {aircraft.Speed} m/s is outside 0..400.");
        Require(aircraft.Width is >= 0.1f and <= 100, $"Aircraft {aircraft.Id}: width {aircraft.Width} m is outside 0.1..100.");
        Require(aircraft.Height is >= 0.1f and <= 50, $"Aircraft {aircraft.Id}: height {aircraft.Height} m is outside 0.1..50.");
        Require(aircraft.Length is >= 0.1f and <= 100, $"Aircraft {aircraft.Id}: length {aircraft.Length} m is outside 0.1..100.");
        if (aircraft.Heading is { } heading)
            Require(float.IsFinite(heading), $"Aircraft {aircraft.Id}: heading must be finite.");
    }

    // A licence plate is Latin letters, digits, spaces and hyphens, at most eight characters.
    private static void CheckPlate(string what, string? plate)
    {
        if (plate != null)
            Require(plate.Length <= 8 && plate.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-'),
                $"{what}: the plate must be at most 8 Latin letters, digits, spaces or hyphens.");
    }

    private static void CheckCamera(CameraModel camera)
    {
        string id = camera.Id;
        Require(TokenPattern().IsMatch(id), $"Camera id '{id}' must be 1..32 letters, digits, '-' or '_'.");
        CheckDevices(camera);
        Require(IsFinite(camera.Position) && float.IsFinite(camera.Heading) && float.IsFinite(camera.Pitch) && float.IsFinite(camera.Roll),
            $"Camera {id}: position and orientation must be finite.");
        Require(camera.HFov is >= 1 and <= 170, $"Camera {id}: field of view {camera.HFov} is outside 1..170.");
        Require(camera.OnvifPort is >= 0 and <= 65535, $"Camera {id}: ONVIF port {camera.OnvifPort} is outside 0..65535.");
        CheckBindAddress($"Camera {id}", camera.BindAddress, camera.RtspPort);
        Require(camera.RtspPort is >= 0 and <= 65535, $"Camera {id}: RTSP port {camera.RtspPort} is outside 0..65535.");
        Require(camera.RecordingRetentionHours is >= 1 and <= 8760,
            $"Camera {id}: recording retention {camera.RecordingRetentionHours} h is outside 1..8760 (a year).");

        var video = camera.Video;
        CheckVideoSize($"Camera {id}", "JPEG", video.Width, video.Height);
        CheckRange($"Camera {id}", "JPEG frame rate", video.Fps, CameraMedia.MinFrameRate, CameraMedia.MaxFrameRate);
        CheckRange($"Camera {id}", "JPEG quality", video.Quality, CameraMedia.MinQuality, CameraMedia.MaxQuality);
        Require(video.Rotate is 0 or 90 or 180 or 270, $"Camera {id}: picture rotation {video.Rotate} is not 0, 90, 180 or 270.");

        var h264 = camera.H264;
        CheckVideoSize($"Camera {id}", "H.264", h264.Width, h264.Height);
        CheckRange($"Camera {id}", "H.264 frame rate", h264.Fps, CameraMedia.MinFrameRate, CameraMedia.MaxFrameRate);
        CheckRange($"Camera {id}", "H.264 bitrate", h264.BitrateKbps, CameraMedia.MinBitrateKbps, CameraMedia.MaxBitrateKbps);
        CheckRange($"Camera {id}", "H.264 GOV length", h264.GovLength, CameraMedia.MinGovLength, CameraMedia.MaxGovLength);

        var imaging = camera.Imaging;
        Require(new[] { imaging.Brightness, imaging.Contrast, imaging.ColorSaturation }.All(v => v is >= 0 and <= 100),
            $"Camera {id}: brightness, contrast and saturation must be within 0..100.");

        CheckUsers($"Camera {id}", camera.Users);

        if (camera.Kind == CameraKind.Ptz)
        {
            Require(camera.Ptz != null, $"Camera {id} is a PTZ camera without PTZ settings.");
            CheckPtz(id, camera.Ptz!);
        }
    }

    // A radar is an ONVIF device of the world, not a camera: its id and users follow the same rules,
    // and its endpoints take part in the world's endpoint checks beside the cameras'.
    private static void CheckRadar(RadarModel radar)
    {
        string id = radar.Id;
        Require(TokenPattern().IsMatch(id), $"Radar id '{id}' must be 1..32 letters, digits, '-' or '_'.");
        Require(radar.Name is { Length: <= 64 }, $"Radar {id}: the name must be at most 64 characters.");
        Require(radar.OnvifPort is >= 0 and <= 65535, $"Radar {id}: ONVIF port {radar.OnvifPort} is outside 0..65535.");
        CheckBindAddress($"Radar {id}", radar.BindAddress, radar.RtspPort);
        Require(radar.RtspPort is >= 0 and <= 65535, $"Radar {id}: RTSP port {radar.RtspPort} is outside 0..65535.");
        CheckUsers($"Radar {id}", radar.Users);
        CheckRadarScopes(radar);
        CheckRadarProfile(radar);
        if (radar.Metadata is { } metadata)
        {
            Require(metadata.Name is { Length: >= 1 and <= 64 }, $"Radar {id}: metadata configuration name must be 1..64 characters.");
            if (metadata.EventTopicExpressions is { } expressions)
            {
                Require(expressions.Count is > 0 and <= MaxEventTopicExpressions,
                    $"Radar {id}: the event filter holds 1..{MaxEventTopicExpressions} topic expressions.");
                foreach (var expression in expressions)
                {
                    Require(!string.IsNullOrWhiteSpace(expression) && expression.Length <= MaxEventTopicExpressionLength,
                        $"Radar {id}: every event topic expression must be 1..{MaxEventTopicExpressionLength} characters.");
                }
                Require(metadata.EventTopicDialect is { Length: > 0 and <= MaxEventTopicDialectLength }
                        && !string.IsNullOrWhiteSpace(metadata.EventTopicDialect),
                    $"Radar {id}: the event topic dialect must be 1..{MaxEventTopicDialectLength} characters.");
                Require(RadarMedia.IsSupportedTopicDialect(metadata.EventTopicDialect),
                    $"Radar {id}: event topic dialect '{metadata.EventTopicDialect}' is not supported.");
            }
            else
            {
                Require(metadata.EventTopicDialect is null or { Length: <= MaxEventTopicDialectLength },
                    $"Radar {id}: the event topic dialect must be at most {MaxEventTopicDialectLength} characters.");
            }
            if (metadata.EventTopicNamespaces is { } namespaces)
            {
                Require(namespaces.Count is > 0 and <= MaxEventTopicNamespaces,
                    $"Radar {id}: the event filter declares 1..{MaxEventTopicNamespaces} namespace prefixes.");
                foreach (var (prefix, uri) in namespaces)
                {
                    Require(NamespacePrefixPattern().IsMatch(prefix),
                        $"Radar {id}: event topic namespace prefix '{prefix}' is not an XML prefix.");
                    Require(uri.Length is >= 1 and <= 256 && Uri.TryCreate(uri, UriKind.Absolute, out _),
                        $"Radar {id}: event topic namespace '{uri}' must be an absolute URI of at most 256 characters.");
                }
            }
        }
        if (radar.AnalyticsModuleName is { } module)
            Require(module.Length is >= 1 and <= 64, $"Radar {id}: analytics module name must be 1..64 characters.");
        if (radar.ProfileSettings is { } profiles)
        {
            foreach (var (token, profile) in profiles)
            {
                Require(StreamTokenPattern().IsMatch(token),
                    $"Radar {id}: profile settings token '{token}' must look like Profile_1.");
                if (profile == null) continue;
                Require(profile.Name is null or { Length: >= 1 and <= 64 },
                    $"Radar {id}, profile {token}: the name must be 1..64 characters.");
                if (profile.Configurations is { } configurations)
                {
                    foreach (var type in configurations)
                        Require(RadarMedia.ProfileConfigurationTypes.Contains(type, StringComparer.Ordinal),
                            $"Radar {id}, profile {token}: unknown profile configuration type '{type}'.");
                    RequireUnique(configurations, $"Radar {id}, profile {token}: profile configuration");
                }
                if (profile.AnalyticsModuleName is { } profileModule)
                    Require(profileModule.Length is >= 1 and <= 64,
                        $"Radar {id}, profile {token}: analytics module name must be 1..64 characters.");
                if (profile.Metadata is { } profileMetadata)
                    CheckRadarMetadata(id, token, profileMetadata);
            }
        }
    }

    private static void CheckRadarMetadata(string radarId, string profile, RadarMetadataModel metadata)
    {
        string where = $"Radar {radarId}, profile {profile}";
        Require(metadata.Name is { Length: >= 1 and <= 64 }, $"{where}: metadata configuration name must be 1..64 characters.");
        if (metadata.EventTopicExpressions is { } expressions)
        {
            Require(expressions.Count is > 0 and <= MaxEventTopicExpressions,
                $"{where}: the event filter holds 1..{MaxEventTopicExpressions} topic expressions.");
            foreach (var expression in expressions)
                Require(!string.IsNullOrWhiteSpace(expression) && expression.Length <= MaxEventTopicExpressionLength,
                    $"{where}: every event topic expression must be 1..{MaxEventTopicExpressionLength} characters.");
            Require(metadata.EventTopicDialect is { Length: > 0 and <= MaxEventTopicDialectLength }
                    && !string.IsNullOrWhiteSpace(metadata.EventTopicDialect),
                $"{where}: the event topic dialect must be 1..{MaxEventTopicDialectLength} characters.");
            Require(RadarMedia.IsSupportedTopicDialect(metadata.EventTopicDialect),
                $"{where}: event topic dialect '{metadata.EventTopicDialect}' is not supported.");
        }
        else
        {
            Require(metadata.EventTopicDialect is null or { Length: <= MaxEventTopicDialectLength },
                $"{where}: the event topic dialect must be at most {MaxEventTopicDialectLength} characters.");
        }
        if (metadata.EventTopicNamespaces is { } namespaces)
        {
            Require(namespaces.Count is > 0 and <= MaxEventTopicNamespaces,
                $"{where}: the event filter declares 1..{MaxEventTopicNamespaces} namespace prefixes.");
            foreach (var (prefix, uri) in namespaces)
            {
                Require(NamespacePrefixPattern().IsMatch(prefix),
                    $"{where}: event topic namespace prefix '{prefix}' is not an XML prefix.");
                Require(uri.Length is >= 1 and <= 256 && Uri.TryCreate(uri, UriKind.Absolute, out _),
                    $"{where}: event topic namespace '{uri}' must be an absolute URI of at most 256 characters.");
            }
        }
    }

    // Configurable scopes are RFC 3986 URIs; fixed scopes are computed in DeviceIdentity and never
    // stored, so only the stored ones are checked here.
    private static void CheckRadarScopes(RadarModel radar)
    {
        if (radar.Scopes is not { } scopes) return;
        Require(scopes.Count <= DeviceIdentity.MaxConfigurableScopes,
            $"Radar {radar.Id}: at most {DeviceIdentity.MaxConfigurableScopes} configurable scopes are allowed.");
        foreach (var scope in scopes)
        {
            Require(scope.Length is >= 1 and <= 255 && Uri.TryCreate(scope, UriKind.Absolute, out _),
                $"Radar {radar.Id}: scope '{scope}' must be an absolute URI of at most 255 characters.");
            Require(!DeviceIdentity.IsFixedScope(radar, scope),
                $"Radar {radar.Id}: scope '{scope}' duplicates a fixed scope.");
        }
        RequireUnique(scopes, $"Radar {radar.Id}: scope");
    }

    // The fixed Radar View profile may have any subset of its configurations, each at most once.
    private static void CheckRadarProfile(RadarModel radar)
    {
        Require(radar.ProfileName is null or { Length: >= 1 and <= 64 },
            $"Radar {radar.Id}: profile name must be 1..64 characters.");
        if (radar.ProfileConfigurations is not { } configurations) return;
        foreach (var type in configurations)
            Require(RadarMedia.ProfileConfigurationTypes.Contains(type, StringComparer.Ordinal),
                $"Radar {radar.Id}: unknown profile configuration type '{type}', expected one of {string.Join(", ", RadarMedia.ProfileConfigurationTypes)}.");
        RequireUnique(configurations, $"Radar {radar.Id}: profile configuration");
    }

    // An explicit bind address must be one concrete IP; a specific address needs an RTSP port of its
    // own, because the global one listens on every interface.
    private static void CheckBindAddress(string where, string? bind, int rtspPort)
    {
        string? bindAddress = string.IsNullOrWhiteSpace(bind) ? null : bind.Trim();
        if (bindAddress == null) return;
        Require(IPAddress.TryParse(bindAddress, out var address),
            $"{where}: bind address '{bindAddress}' is not an IP address.");
        Require(!address!.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any),
            $"{where}: leave the bind address empty to listen on every interface.");
        Require(rtspPort != 0, $"{where}: set an RTSP port when binding a specific address.");
    }

    private static void CheckUsers(string where, List<UserModel> users)
    {
        foreach (var user in users)
            Require(user.Username.Length > 0, $"{where}: a user has no name.");
        RequireUnique(users.Select(u => u.Username), $"{where}: user name");
    }

    // Relay outputs and digital inputs: tokens address them in URLs and in ONVIF requests, so they are
    // unique per camera and URL-safe. They are settings of the camera, not things standing in the world.
    private static void CheckDevices(CameraModel camera)
    {
        string id = camera.Id;
        RequireUnique(camera.RelayOutputs.Select(r => r.Token), $"Camera {id}: relay output token");
        RequireUnique(camera.DigitalInputs.Select(i => i.Token), $"Camera {id}: digital input token");
        foreach (var relay in camera.RelayOutputs)
        {
            Require(TokenPattern().IsMatch(relay.Token),
                $"Camera {id}: relay output token '{relay.Token}' must be 1..32 letters, digits, '-' or '_'.");
            Require(relay.Name.Length <= 64, $"Camera {id}: relay output {relay.Token}: the name must be at most 64 characters.");
            Require(relay.Mode == RelayModeModel.Bistable || relay.DelaySeconds is >= 0.05f and <= 3600,
                $"Camera {id}: relay output {relay.Token}: a monostable delay must be within 0.05..3600 s.");
        }
        foreach (var input in camera.DigitalInputs)
        {
            Require(TokenPattern().IsMatch(input.Token),
                $"Camera {id}: digital input token '{input.Token}' must be 1..32 letters, digits, '-' or '_'.");
            Require(input.Name.Length <= 64, $"Camera {id}: digital input {input.Token}: the name must be at most 64 characters.");
        }
    }

    // Lamps are actuators of the world, not of a camera: their ids address them in the editor API and
    // in a wire, and their place is in world coordinates.
    private static void CheckLamps(WorldModel world)
    {
        RequireUnique(world.Lamps.Select(l => l.Id), "Lamp id");
        foreach (var lamp in world.Lamps)
        {
            Require(TokenPattern().IsMatch(lamp.Id),
                $"Lamp id '{lamp.Id}' must be 1..32 letters, digits, '-' or '_'.");
            Require(lamp.Name.Length <= 64, $"Lamp {lamp.Id}: the name must be at most 64 characters.");
            Require(IsFinite(lamp.Position), $"Lamp {lamp.Id}: the position must be finite.");
        }
    }

    // A wire joins a relay output of one camera to one sink — a digital input of any camera or a lamp
    // of the world. Both ends must exist; several relays may drive one sink, the way parallel
    // contacts do.
    private static void CheckWires(WorldModel world)
    {
        var wires = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var wire in world.Wires)
        {
            bool toInput = wire.InputCameraId is not null || wire.InputToken is not null;
            bool toLamp = wire.LampId is not null;
            string sink = toInput ? $"{wire.InputCameraId}/{wire.InputToken}" : $"lamp {wire.LampId}";
            string where = $"Wire {wire.RelayCameraId}/{wire.RelayToken} -> {sink}";
            Require(toInput != toLamp, $"{where}: a wire drives either a digital input or a lamp, not both and not neither.");
            Require(DeviceIo.FindCamera(world, wire.RelayCameraId) != null, $"{where}: no camera '{wire.RelayCameraId}'.");
            Require(DeviceIo.FindRelay(world, wire.RelayCameraId, wire.RelayToken) != null,
                $"{where}: camera {wire.RelayCameraId} has no relay output '{wire.RelayToken}'.");
            if (toInput)
            {
                Require(wire.InputCameraId is not null && wire.InputToken is not null, $"{where}: the digital input is incomplete.");
                Require(DeviceIo.FindCamera(world, wire.InputCameraId) != null, $"{where}: no camera '{wire.InputCameraId}'.");
                Require(DeviceIo.FindInput(world, wire.InputCameraId, wire.InputToken!) != null,
                    $"{where}: camera {wire.InputCameraId} has no digital input '{wire.InputToken}'.");
            }
            else
            {
                Require(DeviceIo.FindLamp(world, wire.LampId) != null, $"{where}: no lamp '{wire.LampId}'.");
            }
            Require(wires.Add(where), $"{where}: the same wire is listed twice.");
        }
    }

    private static void CheckPtz(string id, PtzModel ptz)
    {
        Require(ptz.PanMin < ptz.PanMax && ptz.PanMin >= -360 && ptz.PanMax <= 360, $"Camera {id}: pan limits must satisfy -360 <= min < max <= 360.");
        Require(ptz.TiltMin < ptz.TiltMax && ptz.TiltMin >= -90 && ptz.TiltMax <= 90, $"Camera {id}: tilt limits must satisfy -90 <= min < max <= 90.");
        Require(ptz.FovTele is >= 1 and <= 170 && ptz.FovWide is >= 1 and <= 170 && ptz.FovTele <= ptz.FovWide,
            $"Camera {id}: zoom fields of view must be within 1..170, tele no wider than wide.");
        Require(ptz.PanSpeed > 0 && ptz.TiltSpeed > 0 && ptz.ZoomSpeed > 0, $"Camera {id}: PTZ speeds must be above 0.");
    }

    private static void CheckStreams(WorldModel world)
    {
        // RTSP paths are the whole address of a stream: the first camera to claim one owns it.
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var camera in world.Cameras)
        {
            var streams = CameraStreamsModel.Effective(camera);
            Require(streams.Count is >= 1 and <= CameraStreamsModel.MaxStreams,
                $"Camera {camera.Id}: a camera needs 1..{CameraStreamsModel.MaxStreams} streams, got {streams.Count}.");
            RequireUnique(streams.Select(s => s.Token), $"Camera {camera.Id}: stream token");
            foreach (var stream in streams)
            {
                CheckStream($"Camera {camera.Id}", stream, allowRotation: true);
                ClaimPath(paths, stream.Path, $"Camera {camera.Id}: stream {stream.Token}");
            }
            ClaimPath(paths, CameraStreamsModel.ReplayPath(camera), $"Camera {camera.Id}: replay");
        }
        foreach (var radar in world.Radars)
        {
            var streams = RadarStreamsModel.Effective(radar);
            Require(streams.Count is >= 1 and <= RadarStreamsModel.MaxStreams,
                $"Radar {radar.Id}: a radar needs 1..{RadarStreamsModel.MaxStreams} streams, got {streams.Count}.");
            RequireUnique(streams.Select(s => s.Token), $"Radar {radar.Id}: stream token");
            foreach (var stream in streams)
            {
                CheckStream($"Radar {radar.Id}", stream, allowRotation: false);
                ClaimPath(paths, stream.Path, $"Radar {radar.Id}: stream {stream.Token}");
            }
        }
    }

    private static void CheckStream(string owner, StreamModel stream, bool allowRotation)
    {
        string where = $"{owner}, stream '{stream.Token}'";
        Require(StreamTokenPattern().IsMatch(stream.Token), $"{where}: the token must look like Profile_1.");
        Require(stream.Name.Length is >= 1 and <= 64, $"{where}: the name must be 1..64 characters.");
        Require(stream.Path.Length <= MaxStreamPathLength && StreamPathPattern().IsMatch(stream.Path),
            $"{where}: RTSP path '{stream.Path}' must be up to four URL-safe segments, at most {MaxStreamPathLength} characters.");
        string last = stream.Path.Split('/')[^1];
        Require(!last.Equals("track1", StringComparison.OrdinalIgnoreCase) && !last.Equals("track2", StringComparison.OrdinalIgnoreCase),
            $"{where}: a stream path cannot end in track1 or track2, which name RTSP tracks.");
        if (!allowRotation && stream.Video is { Rotate: not 0 })
            Require(false, $"{where}: a radar has no picture rotation, so rotate must be 0.");
        switch (stream.Codec)
        {
            case StreamCodec.Jpeg:
                Require(stream.Video != null, $"{where}: a JPEG stream needs Video settings.");
                CheckVideoSize(owner, $"{where} (JPEG)", stream.Video!.Width, stream.Video.Height);
                CheckRange(owner, $"{where} JPEG frame rate", stream.Video.Fps, CameraMedia.MinFrameRate, CameraMedia.MaxFrameRate);
                CheckRange(owner, $"{where} JPEG quality", stream.Video.Quality, CameraMedia.MinQuality, CameraMedia.MaxQuality);
                break;
            case StreamCodec.H264:
                Require(stream.H264 != null, $"{where}: an H.264 stream needs H264 settings.");
                CheckVideoSize(owner, $"{where} (H.264)", stream.H264!.Width, stream.H264.Height);
                CheckRange(owner, $"{where} H.264 frame rate", stream.H264.Fps, CameraMedia.MinFrameRate, CameraMedia.MaxFrameRate);
                CheckRange(owner, $"{where} H.264 bitrate", stream.H264.BitrateKbps, CameraMedia.MinBitrateKbps, CameraMedia.MaxBitrateKbps);
                CheckRange(owner, $"{where} H.264 GOV length", stream.H264.GovLength, CameraMedia.MinGovLength, CameraMedia.MaxGovLength);
                break;
            default:
                throw new InvalidWorldException($"{where}: unknown codec {stream.Codec}.");
        }
    }

    private static void ClaimPath(Dictionary<string, string> paths, string path, string owner)
    {
        if (paths.TryGetValue(path, out var existing))
            throw new InvalidWorldException($"{owner}: RTSP path '{path}' is already used by {existing}.");
        paths[path] = owner;
    }

    // One ONVIF listener and one RTSP listener may share a port only when both bind the same address:
    // the wildcard occupies the port, so a specific address cannot be added beside it. Cameras and
    // radars are one pool of devices: their ONVIF endpoints are unique and never collide with an
    // RTSP endpoint, while several RTSP streams may share a port because paths tell them apart.
    private static void CheckEndpoints(WorldModel world, int onvifBasePort, int defaultRtspPort)
    {
        const string wildcard = "*";
        string AddressOf(string? bindAddress) =>
            string.IsNullOrWhiteSpace(bindAddress) ? wildcard : IPAddress.Parse(bindAddress.Trim()).ToString();

        var devices = world.Cameras
            .Select(camera => new Endpoint(camera.Id, AddressOf(camera.BindAddress),
                OnvifHost.RequestedPort(world, camera, onvifBasePort), camera.OnvifPort == 0,
                CameraStreamsModel.EffectiveRtspPort(camera, defaultRtspPort)))
            .Concat(world.Radars
                .Select(radar => new Endpoint(radar.Id, AddressOf(radar.BindAddress),
                    OnvifHost.RequestedPort(world, radar, onvifBasePort), radar.OnvifPort == 0,
                    CameraStreamsModel.EffectiveRtspPort(radar, defaultRtspPort))))
            .ToList();

        // Port 0 asks the OS for an ephemeral port, so it takes part in no conflict.
        var onvif = devices.Where(device => device.OnvifPort != 0).ToList();
        var rtsp = devices.Where(device => device.RtspPort != 0).ToList();

        if (onvifBasePort != 0)
            foreach (var device in devices.Where(device => device.OnvifAutomatic))
                Require(device.OnvifPort is >= 0 and <= 65535,
                    $"Device {device.Id}: automatic ONVIF port {device.OnvifPort} is outside 0..65535.");

        foreach (var group in onvif.GroupBy(endpoint => (endpoint.Address, endpoint.OnvifPort)).Where(group => group.Count() > 1))
            throw new InvalidWorldException(
                $"ONVIF endpoint {Describe(group.Key.Address, group.Key.OnvifPort)} is used by {string.Join(", ", group.Select(e => e.Id))}.");
        foreach (var group in onvif.GroupBy(endpoint => endpoint.OnvifPort))
        {
            var addresses = group.Select(endpoint => endpoint.Address).Distinct().ToList();
            Require(addresses.Count == 1 || !addresses.Contains(wildcard),
                $"ONVIF port {group.Key} is asked for both on every interface and on a specific address.");
        }

        foreach (var group in rtsp.GroupBy(endpoint => endpoint.RtspPort))
        {
            var addresses = group.Select(endpoint => endpoint.Address).Distinct().ToList();
            Require(addresses.Count == 1 || !addresses.Contains(wildcard),
                $"RTSP port {group.Key} is asked for both on every interface and on a specific address.");
        }

        foreach (var onvifDevice in onvif)
        {
            var clash = rtsp.FirstOrDefault(rtspDevice => rtspDevice.RtspPort == onvifDevice.OnvifPort
                && (rtspDevice.Address == onvifDevice.Address || rtspDevice.Address == wildcard || onvifDevice.Address == wildcard));
            Require(clash == null,
                $"ONVIF port {onvifDevice.OnvifPort} of {onvifDevice.Id} conflicts with the RTSP port of {clash?.Id}.");
        }
    }

    private sealed record Endpoint(string Id, string Address, int OnvifPort, bool OnvifAutomatic, int RtspPort);

    private static string Describe(string address, int port) => address == "*" ? $"*:{port}" : $"{address}:{port}";

    private static void CheckVideoSize(string owner, string stream, int width, int height)
    {
        Require(width is >= MinVideoSide and <= MaxVideoSide && height is >= MinVideoSide and <= MaxVideoSide && width % 8 == 0 && height % 8 == 0,
            $"{owner}: {stream} size {width}x{height} must be multiples of 8 within {MinVideoSide}..{MaxVideoSide}.");
    }

    private static void CheckRange(string owner, string what, int value, int min, int max) =>
        Require(value >= min && value <= max, $"{owner}: {what} {value} is outside {min}..{max}.");

    private static void RequireUnique(IEnumerable<string> values, string what)
    {
        var duplicate = values.GroupBy(v => v, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        Require(duplicate == null, $"{what} '{duplicate?.Key}' is used more than once.");
    }

    private static bool IsFinite(Vec3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static bool IsFinite(GroundPoint p) => float.IsFinite(p.X) && float.IsFinite(p.Z);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidWorldException(message);
    }
}
