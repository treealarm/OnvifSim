using System.Text.Json.Serialization;

namespace OnvifSim.World;

// The whole simulated world as stored in a world file. Coordinates follow three.js so the editor needs
// no conversion: X east, Y up, Z south (north is -Z), metres. Object and camera Y is the height above
// the terrain surface, not an absolute altitude, so sculpting the ground carries everything with it.
public sealed class WorldModel
{
    public int Version { get; set; } = 1;
    // Where the world sits on the Earth and which way is true north. Old world files without it load
    // as the equator with world -Z as north, which is a valid place to simulate.
    public GeoModel Geo { get; set; } = new();
    public TerrainModel Terrain { get; set; } = new();
    public EnvironmentModel Environment { get; set; } = new();
    public List<WorldObject> Objects { get; set; } = [];
    public List<RoadModel> Roads { get; set; } = [];
    public List<WalkerModel> Walkers { get; set; } = [];
    public List<VehicleModel> Vehicles { get; set; } = [];
    // Aircraft flying 3D routes: their route Y is absolute altitude in world metres.
    public List<AircraftModel> Aircraft { get; set; } = [];
    public List<CameraModel> Cameras { get; set; } = [];
    // Virtual ONVIF radars: analytics devices of their own, not cameras and not placed in the world.
    public List<RadarModel> Radars { get; set; } = [];
    // Lamps a relay drives: actuators standing in the world, not parts of a camera.
    public List<LampModel> Lamps { get; set; } = [];
    // Wires between a camera's relay output and a digital input of any camera or a lamp of the world.
    // Each device also knows its own wiring through these; keeping them here lets a wire join two
    // cameras in one place.
    public List<WireModel> Wires { get; set; } = [];
}

public sealed class TerrainModel
{
    // Side of the square terrain in metres, centred on the origin.
    public float Size { get; set; } = 400;
    // Cells per side; the heightmap holds (Resolution + 1)^2 samples, row-major from -X,-Z.
    public int Resolution { get; set; } = 128;
    [JsonConverter(typeof(FloatArrayBase64Converter))]
    public float[] Heights { get; set; } = [];
    // Grass colour; steep slopes still turn to rock and a little variation keeps the ground readable.
    public string Color { get; set; } = "#5c803c";
    // The surface pattern: null or "grass" for the patches and the rock on slopes, "none" for one
    // flat colour. Cheap either way — it is drawn from the colour, never from a picture.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Texture { get; set; }
    // A raster map drawn under the world, named as the editor's bake names it: the picture itself is a
    // local cache under the data directory and never part of a world file or a repository.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Map { get; set; }
    // Where that map's edges lie on the Earth, so a moved anchor or another terrain size shows up as a
    // map that no longer fits, rather than as a map drawn in the wrong place.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MapBoundsModel? MapBounds { get; set; }
    // The credit the map's provider requires, shown by the editor wherever the map is.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MapAttribution { get; set; }
    // Whether the map is drawn under the world; null means it is (a map that is named and fits is
    // meant to be seen). A world without a map ignores it.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ShowMap { get; set; }
}

// The WGS84 rectangle a ground map covers: its south-west and north-east corners.
public sealed class MapBoundsModel
{
    public double South { get; set; }
    public double West { get; set; }
    public double North { get; set; }
    public double East { get; set; }
}

// The geographic anchor of the world's metres: X east, Y up, Z south, and North is the true bearing
// of the world's -Z direction (degrees clockwise from true north). A point's latitude and longitude
// are its east/north offset from the anchor; elevation is Elevation plus its absolute Y.
public sealed class GeoModel
{
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public float Elevation { get; set; }
    public float North { get; set; }
}

public sealed class EnvironmentModel
{
    // Compass direction the sunlight comes from (degrees clockwise from north) and its elevation.
    public float SunAzimuth { get; set; } = 135;
    public float SunElevation { get; set; } = 45;
    public string SkyZenith { get; set; } = "#4a7fc1";
    public string SkyHorizon { get; set; } = "#c9dcef";
    // Distances (m) where fog starts and where it fully hides geometry.
    public float FogStart { get; set; } = 150;
    public float FogEnd { get; set; } = 600;
    // Whether every camera's picture shows the other cameras: a mast, a body and a lens.
    public bool ShowCameras { get; set; } = true;
    // Whether the pictures also show where each camera looks: its field of view as see-through faces
    // and edges, and the patch of ground it covers. Costs render time; for finding one's way.
    public bool ShowFrustums { get; set; }
    // How far a field of view reaches where it meets no ground (above the horizon), in metres.
    public float FrustumLength { get; set; } = 40;
}

public sealed class WorldObject
{
    public string Id { get; set; } = "";
    // tree.pine, tree.oak, house, rock, box
    public string Type { get; set; } = "";
    public Vec3 Position { get; set; }
    // Rotation around the vertical axis, degrees clockwise seen from above.
    public float RotationY { get; set; }
    // Overall size; its meaning depends on the type (for a tree Y is the height, for a house the box).
    public Vec3 Scale { get; set; } = new(1, 1, 1);
    public string? Color { get; set; }
    public string? Color2 { get; set; }
    public int Seed { get; set; }
    // The surface pattern the mesh builder draws on it: null for the type's own ("tiles" for a floor,
    // "grain" for a box or a building's walls, nothing for a tree, a rock or a car), "none" for a
    // smooth surface, or "grain"/"tiles" to choose. Drawn from the colours, never from a picture.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Texture { get; set; }
    // A car's licence plate text: null keeps the car's default, an empty string leaves the plate blank.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Plate { get; set; }
    // A prism's footprint in its own metres, before its rotation: a closed ring, the first point not
    // repeated. The outline is stored counter-clockwise as the renderer draws it (see Polygon). Null
    // for every other type.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<GroundPoint>? Points { get; set; }
    // A prism's courtyard, and any other hole in its footprint: closed rings inside Points, stored the
    // other way round so that their walls face into the hole (see Polygon.NormalizeHole). Each ring is
    // in the object's own metres, before its rotation. Null for every object without a hole.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<List<GroundPoint>>? Holes { get; set; }
    // Holes cut in a prism's walls: a door is an opening whose sill is nought.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<OpeningModel>? Openings { get; set; }
    // The OSM element an imported object was built from, "way/24303349": provenance, so a repeated
    // import updates the object instead of adding a second one. The object's own id never depends on it.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceOsm { get; set; }
}

// A hole in one wall of a prism: on segment `Edge` of the footprint (counting from nought), `Offset`
// metres along it from the segment's first point, `Width` wide, `Height` tall, its bottom `Sill`
// metres above the base. Sill nought is a doorway; a raised sill is how a window will be cut.
public sealed class OpeningModel
{
    public int Edge { get; set; }
    public float Offset { get; set; }
    public float Width { get; set; } = 1;
    public float Height { get; set; } = 2;
    public float Sill { get; set; }
}

// A road or a footpath: a strip of the given width laid on the ground along a line of points.
public sealed class RoadModel
{
    public string Id { get; set; } = "";
    public List<GroundPoint> Points { get; set; } = [];
    public float Width { get; set; } = 4;
    public string? Color { get; set; }
    // The surface pattern: null or "asphalt" for a darker crown and a shift of shade from metre to
    // metre, "none" for one flat colour.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Texture { get; set; }
    // Join the last point to the first: the road goes round as a ring instead of ending.
    public bool Closed { get; set; }
}

// A person walking a route over and over, at a steady pace. Where they are follows from the clock, so
// every camera and every client sees them at the same spot.
public sealed class WalkerModel
{
    public string Id { get; set; } = "";
    // One point is a person standing still.
    public List<GroundPoint> Route { get; set; } = [];
    // Metres per second; 1.4 is an ordinary walk.
    public float Speed { get; set; } = 1.4f;
    // Back from the last point to the first and round again, or there and back the same way.
    public RouteReturn Return { get; set; } = RouteReturn.Loop;
    public float Height { get; set; } = 1.75f;
    // Clothes: the top and the trousers.
    public string? Color { get; set; }
    public string? Color2 { get; set; }
    // Whether cameras' analytics report this person; off, they are only seen in the picture.
    public bool Detectable { get; set; } = true;
}

public enum RouteReturn { Loop, Reverse }

// A car driving a route over and over, at a steady pace. Like a walker, where it is follows from the
// clock, so every camera and every client sees it at the same spot; the plate turns with it.
public sealed class VehicleModel
{
    public string Id { get; set; } = "";
    // One point is a car parked with its engine running.
    public List<GroundPoint> Route { get; set; } = [];
    // Metres per second; 8 is about 29 km/h.
    public float Speed { get; set; } = 8;
    public RouteReturn Return { get; set; } = RouteReturn.Loop;
    // Body size: width across, height up, length along the way it faces.
    public float Width { get; set; } = 1.8f;
    public float Height { get; set; } = 1.45f;
    public float Length { get; set; } = 4.4f;
    // Paint, and the plate's background.
    public string? Color { get; set; }
    public string? Color2 { get; set; }
    // The licence plate text; null keeps the car's default, an empty string leaves the plate blank.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Plate { get; set; }
    // Whether cameras' analytics report this car; off, it is only seen in the picture.
    public bool Detectable { get; set; } = true;
}

public enum AircraftKind { FixedWing, Quadcopter }

// An aircraft flying a 3D route over and over, at a steady pace. Its Y is absolute altitude in world
// metres, not height above the terrain: the route gives the altitude of every point. One point is a
// hover (a quadcopter) or an aircraft standing at its first point.
public sealed class AircraftModel
{
    public string Id { get; set; } = "";
    public AircraftKind Kind { get; set; } = AircraftKind.FixedWing;
    // Points are X east, Y absolute altitude in metres, Z south. Loop joins the last point to the first
    // and flies round; Reverse flies the same route there and back.
    public List<Vec3> Route { get; set; } = [];
    public float Speed { get; set; } = 20;
    public RouteReturn Return { get; set; } = RouteReturn.Loop;
    // Body size: width across (wingspan for a fixed wing, rotor span for a quadcopter), height up,
    // length nose to tail.
    public float Width { get; set; } = 11;
    public float Height { get; set; } = 3;
    public float Length { get; set; } = 8;
    public string? Color { get; set; }
    // Whether cameras' analytics report this aircraft; off, it is only seen in the picture.
    public bool Detectable { get; set; } = true;
    // A quadcopter's body heading in degrees clockwise from north, independent of the way it flies
    // (a drone can fly sideways). Null follows the route. A fixed-wing aircraft always faces its flight.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? Heading { get; set; }
}

public enum CameraKind { Fixed, Ptz }

public enum StreamCodec { Jpeg, H264 }

// One video stream of a camera. Its Token is the ONVIF profile token (Profile_1, Profile_2, ...), and
// the matching encoder token is derived from it; Path is the RTSP path that serves it, without a leading
// slash. Video carries the JPEG settings, H264 the H.264 ones; the other is null. Source-level rotation
// stays on CameraModel.Video.Rotate, so every stream of a camera turns together.
public sealed class StreamModel
{
    public string Token { get; set; } = "";
    public string Name { get; set; } = "";
    public StreamCodec Codec { get; set; }
    public string Path { get; set; } = "";
    public VideoModel? Video { get; set; }
    public H264Model? H264 { get; set; }
}

public sealed class CameraModel
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public CameraKind Kind { get; set; }
    // A camera bolted to a car or an aircraft: Position, Heading, Pitch and Roll are then the mount's
    // offset and orientation in the host's own frame (X right, Y up, Z backwards), not world
    // coordinates. Exactly one of the two host ids is set.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MountedOnVehicleId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MountedOnAircraftId { get; set; }
    public Vec3 Position { get; set; }
    // Mount orientation: compass heading (deg clockwise from north), pitch (deg, up positive), roll
    // (deg, clockwise as seen from behind). For a PTZ camera these are the orientation at
    // pan = tilt = 0, and the head turns with the mount: it pans about the mount's own up axis and tilts
    // about its own right axis, so roll 180 hangs it upside down, roll 90 on its side (pan sweeps up and
    // down, tilt across) and a pitch leans the pan axis.
    public float Heading { get; set; }
    public float Pitch { get; set; }
    public float Roll { get; set; }
    // Horizontal field of view of a fixed camera; a PTZ camera takes it from Ptz.FovWide/FovTele.
    public float HFov { get; set; } = 70;
    // Draws a pan/tilt degree grid over the picture (relative to the mount), for checking where the
    // camera points.
    public bool AngleGrid { get; set; }
    // The camera's colour, its body's and its field of view's, in the editor and in other cameras'
    // pictures ("#rrggbb"); null takes its kind's, orange for PTZ and blue for fixed.
    public string? Color { get; set; }
    public VideoModel Video { get; set; } = new();
    // The H.264 stream, served when ffmpeg is available; its settings are independent of the JPEG ones.
    public H264Model H264 { get; set; } = new();
    public ImagingModel Imaging { get; set; } = new();
    public MetadataModel Metadata { get; set; } = new();
    public PtzModel? Ptz { get; set; }
    // Relay outputs and digital inputs of the camera: settings a client reads and switches, with no
    // place of their own. The wires leaving them are the world's (WorldModel.Wires), and their live
    // state travels as Device/Trigger events.
    public List<RelayOutputModel> RelayOutputs { get; set; } = [];
    public List<DigitalInputModel> DigitalInputs { get; set; } = [];
    // Port of the camera's ONVIF service; 0 means automatic: 8001 for the first camera, 8002 for the
    // second and so on (--onvif-base-port moves the start).
    public int OnvifPort { get; set; }
    // The address the camera's ONVIF listener and its RTSP streams listen on. Null or empty is every
    // interface, as before addresses were editable.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BindAddress { get; set; }
    // The camera's RTSP port; 0 uses the simulator's global --rtsp-port.
    public int RtspPort { get; set; }
    // The camera's video streams, each an ONVIF profile. Null keeps the legacy pair built from Video and
    // H264 (Profile_1 JPEG at /{id}, Profile_2 H.264 at /{id}/h264); an explicit empty list is invalid.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<StreamModel>? Streams { get; set; }
    // Accounts the camera accepts on RTSP (and on ONVIF). No users: the camera asks for no credentials.
    public List<UserModel> Users { get; set; } = [];
    // How far back the camera's own recording (its "SD card", see RecordingLog) reaches: a card is
    // finite and records round, overwriting the oldest footage. One hour by default; 720 hours is 30 days.
    public int RecordingRetentionHours { get; set; } = 1;
}

public enum RadarDiscoveryMode { Discoverable, NonDiscoverable }

// A virtual radar: a separate ONVIF device that publishes ground truth for the whole world. It has no
// place of its own in the world; its video streams are its ONVIF profiles (the legacy default is a
// single top-down JPEG stream), and the ONVIF Profile M settings clients may change are kept here so
// they survive a restart like a camera's ONVIF settings.
public sealed class RadarModel
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "Virtual radar";
    // Port of the radar's ONVIF service; 0 means automatic: after every camera, in radar order
    // (--onvif-base-port moves the start).
    public int OnvifPort { get; set; }
    // The address the radar's ONVIF listener and its RTSP streams listen on. Null or empty is every
    // interface.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BindAddress { get; set; }
    // The radar's RTSP port; 0 uses the simulator's global --rtsp-port.
    public int RtspPort { get; set; }
    // Accounts the radar accepts on RTSP (and on ONVIF). No users: the radar asks for no credentials.
    public List<UserModel> Users { get; set; } = [];
    // The radar's video streams, each an ONVIF profile, of the same kind a camera uses. Null keeps
    // the legacy single JPEG stream (RadarStreamsModel.Effective); an explicit empty list is invalid.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<StreamModel>? Streams { get; set; }
    // Configurable discovery scopes; null keeps the default location scope, an empty list removes it.
    // The fixed scopes (Profile/M, type, hardware, name) are derived from the device and never stored.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Scopes { get; set; }
    public RadarDiscoveryMode DiscoveryMode { get; set; } = RadarDiscoveryMode.Discoverable;
    // Configurations present in the fixed Radar View profile, by Media2 type name. Null means all
    // four (VideoSource, VideoEncoder, Analytics, Metadata), an empty list an empty profile.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ProfileConfigurations { get; set; }
    // The profile's name; null keeps "Radar View".
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProfileName { get; set; }
    // Settings of Metadata_1 changed over ONVIF; null keeps the defaults.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RadarMetadataModel? Metadata { get; set; }
    // Name of the single supported analytics module instance (type urn:onvifsim:GroundTruth); null
    // means the analytics configuration has no module.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AnalyticsModuleName { get; set; }
    // Profile M settings of additional profiles, keyed by the profile (stream) token. The fields
    // above stay the settings of the first legacy profile Profile_1; each entry here overrides the
    // defaults for its profile and survives an update from an editor that does not know it.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, RadarProfileModel>? ProfileSettings { get; set; }
}

// One non-first radar profile's Profile M state: the parts a Media2/Profile M client may change.
// Null fields fall back to the profile's defaults.
public sealed class RadarProfileModel
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Configurations { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RadarMetadataModel? Metadata { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AnalyticsModuleName { get; set; }
}

// The radar's metadata configuration as changed over ONVIF: its name, whether the metadata track
// carries analytics, whether it carries events (the Events element was present; if no topic
// expression is stored, all events are sent), and the event topic filter requested. Expressions are
// normalized to the tns1 prefix for ONVIF topics; EventTopicNamespaces maps any other generated
// prefix back to its XML namespace. Other fields are fixed.
public sealed class RadarMetadataModel
{
    public string Name { get; set; } = "Metadata";
    public bool Analytics { get; set; } = true;
    public bool EventStreamingEnabled { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? EventTopicExpressions { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EventTopicDialect { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? EventTopicNamespaces { get; set; }
}

public sealed class UserModel
{
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
}

public enum RelayModeModel { Bistable, Monostable }

// The state the contact of a relay rests in when the relay is not energised — its polarity: a relay
// with an 'open' idle state is normally open and closes when energised, a 'closed' one is normally
// closed and opens when energised.
public enum IdleStateModel { Closed, Open }

// A relay output of a camera: a switch a client or the editor sets, and which a wire may pass on to a
// digital input of any camera or a lamp of the world. It is a setting of the camera that a client reads
// and writes over ONVIF, not a thing standing in the world, so it has no place of its own.
public sealed class RelayOutputModel
{
    public string Token { get; set; } = "";
    public string Name { get; set; } = "";
    public RelayModeModel Mode { get; set; } = RelayModeModel.Bistable;
    // How long a monostable relay stays energised, seconds; a bistable one ignores it.
    public float DelaySeconds { get; set; } = 5;
    // The contact's rest state, i.e. the relay's polarity. The contact itself is not stored: it follows
    // from this and Active.
    public IdleStateModel IdleState { get; set; } = IdleStateModel.Open;
    // The logical state: whether the coil is energised, which ONVIF's SetRelayOutputState sets. The
    // contact follows from it and IdleState (DeviceIo.ContactClosed): an energised relay closes a
    // normally-open contact and opens a normally-closed one.
    public bool Active { get; set; }
}

// A digital input of a camera. It has no state of its own: a wire from a relay output drives it, and
// without a wire it is simply not wired. Like a relay, it is a setting, not a thing in the world.
// IdleState names the circuit condition it rests in; ONVIF's LogicalState is true when the circuit is
// not in that condition (DeviceIo.InputActive).
public sealed class DigitalInputModel
{
    public string Token { get; set; } = "";
    public string Name { get; set; } = "";
    public IdleStateModel IdleState { get; set; } = IdleStateModel.Open;
}

// A lamp a relay drives: an actuator standing in the world as a lamp post with a shade, not a part of
// a camera and with no ONVIF service of its own. Its state follows the relays wired to it, and its
// wiring may be normally open or normally closed — an NO lamp lights while a linked relay is closed,
// an NC lamp while none is.
public sealed class LampModel
{
    // URL-safe and unique in the world: it addresses the lamp in the editor API and in a wire.
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool NormallyClosed { get; set; }
    // The colour the shade glows in while the lamp is lit, "#rrggbb"; null takes the simulator's warm
    // lamp yellow. An unlit lamp is dark whatever the colour.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Color { get; set; }
    // A place in the world, as WorldObject.Position: X east, Z south, and Y above the ground there —
    // the height of the lamp's post.
    public Vec3 Position { get; set; }
}

// A wire: the relay output of one camera drives one sink — a digital input of any camera or a lamp of
// the world. One relay may drive several sinks, and a sink may be driven by several relays: a closed
// contact pulls an input low, and any closed relay lights a normally-open lamp.
public sealed class WireModel
{
    public string RelayCameraId { get; set; } = "";
    public string RelayToken { get; set; } = "";
    // Exactly one of the two sinks is set: a digital input's camera and token, or a lamp's id.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InputCameraId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InputToken { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LampId { get; set; }
}

// What the camera's metadata track (in both RTSP streams, ONVIF's metadata configuration) carries:
// the people its analytics sees, as boxes with object ids, and where its PTZ head is.
public sealed class MetadataModel
{
    public bool Analytics { get; set; } = true;
    public bool PtzStatus { get; set; }
}

public sealed class VideoModel
{
    public int Width { get; set; } = 640;
    public int Height { get; set; } = 360;
    // 10 fps: ffmpeg-based players (OnvifLib.Gui, NVRs) probe ~20 frames before the first picture,
    // so lower rates make them start slowly; one camera still costs only ~5% of a core.
    public int Fps { get; set; } = 10;
    // JPEG quality 1..100.
    public int Quality { get; set; } = 70;
    // Digital rotation of the picture, degrees clockwise: 0, 90, 180 or 270 (ONVIF's VideoSource
    // Rotate). Both streams and the analytics boxes are turned; Width and Height stay the size of the
    // picture sent, so a camera turned on its side for a corridor gets a tall frame by setting them so.
    public int Rotate { get; set; }
}

// A record: two settings are the same when all their values are, which is how a feed notices a change.
public sealed record H264Model
{
    public int Width { get; set; } = 640;
    public int Height { get; set; } = 360;
    public int Fps { get; set; } = 10;
    public int BitrateKbps { get; set; } = 1024;
    // Frames from one key frame to the next; a client joining the stream waits for the next one.
    public int GovLength { get; set; } = 10;
}

// Image adjustments of the ONVIF Imaging service, 0..100 with 50 leaving the picture as rendered.
public sealed class ImagingModel
{
    public float Brightness { get; set; } = 50;
    public float Contrast { get; set; } = 50;
    public float ColorSaturation { get; set; } = 50;
}

public sealed class PtzModel
{
    // Physical limits in degrees relative to the mount orientation. A pan range of 360 degrees or more
    // is an endless pan: the head turns round and round instead of stopping at a limit.
    public float PanMin { get; set; } = -180;
    public float PanMax { get; set; } = 180;
    public float TiltMin { get; set; } = -90;
    public float TiltMax { get; set; } = 20;
    public float FovWide { get; set; } = 60;
    public float FovTele { get; set; } = 3;
    // Top speeds: degrees per second for pan and tilt, the whole zoom range (0..1) per second for zoom.
    public float PanSpeed { get; set; } = 90;
    public float TiltSpeed { get; set; } = 60;
    public float ZoomSpeed { get; set; } = 0.5f;
    // The direction ONVIF counts an axis in, reversed (ONVIF PTZ's PTControlDirection Reverse, per
    // axis): the generic positions, steps and velocities of that axis change sign, the head itself and
    // the degrees of the editor and the ground truth do not. A camera hung upside down by its installer
    // has both reversed, so its controls feel the right way round.
    public bool PanReverse { get; set; }
    public bool TiltReverse { get; set; }
    // Current position, persisted when a move ends so a restart keeps where the camera looked.
    public float Pan { get; set; }
    public float Tilt { get; set; }
    public float Zoom { get; set; }
    public PtzPosition Home { get; set; }
    public List<PtzPresetModel> Presets { get; set; } = [];

    [JsonIgnore]
    public bool EndlessPan => PanMax - PanMin >= 360;

    [JsonIgnore]
    public PtzPosition Position
    {
        get => new(Pan, Tilt, Zoom);
        set => (Pan, Tilt, Zoom) = (value.Pan, value.Tilt, value.Zoom);
    }
}

public sealed class PtzPresetModel
{
    public string Token { get; set; } = "";
    public string Name { get; set; } = "";
    public PtzPosition Position { get; set; }
}

// Pan and tilt in degrees relative to the mount, zoom 0 (wide) .. 1 (tele).
public readonly record struct PtzPosition(float Pan, float Tilt, float Zoom);

public readonly record struct Vec3(float X, float Y, float Z);

// A spot on the ground: X east, Z south; the height comes from the terrain.
public readonly record struct GroundPoint(float X, float Z);
