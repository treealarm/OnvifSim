using System.Collections.Concurrent;
using System.Globalization;
using System.Xml;
using OnvifSim.Rendering;
using OnvifSim.Streaming;
using OnvifSim.World;

namespace OnvifSim.Spike;

// M0 spike only (docs/plans/30-onvifsim-virtual-radar.md): the synthetic top-down view and the
// Profile M-shaped metadata document of the virtual radar variant D. Nothing here is meant for the
// MVP; the real radar is built in M1-M4.
public static class SpikeRadar
{
    // Size of the smallest visible marker, pixels. A marker is never smaller than this in either
    // direction; its centre stays exactly on the object.
    public const int MinMarkerPx = 12;

    private const string OnvifSchema = "http://www.onvif.org/ver10/schema";
    private const string ExtensionNamespace = "urn:onvifsim";

    private static readonly ConcurrentDictionary<string, SpikeRadarFeed> Feeds = new(StringComparer.OrdinalIgnoreCase);
    private static SceneState? _scene;
    private static TimeProvider _time = TimeProvider.System;
    private static ILoggerFactory? _loggers;

    public static void Configure(SceneState scene, TimeProvider time, ILoggerFactory loggers)
    {
        _scene = scene;
        _time = time;
        _loggers = loggers;
    }

    public static SpikeRadarFeed Feed(string cameraId)
    {
        if (_scene == null || _loggers == null)
            throw new InvalidOperationException("SpikeRadar.Configure was not called.");
        return Feeds.GetOrAdd(cameraId, id => new SpikeRadarFeed(id, _scene, _time, _loggers.CreateLogger<SpikeRadarFeed>()));
    }

    public static void RequestSynchronizationPoint(string cameraId)
    {
        if (Feeds.TryGetValue(cameraId, out var feed)) feed.RequestSynchronizationPoint();
    }

    public static byte[]? Snapshot(SceneState.Snapshot snapshot, CameraModel camera, VideoModel video)
    {
        var objects = ComputeObjects(snapshot.World, snapshot.World.Terrain, _time.GetUtcNow());
        var (frame, _) = RenderFrame(snapshot.World, objects, video);
        return JpegEncoder.Encode(frame, video.Quality);
    }

    public sealed record SpikeRadarObject(
        string Id,
        bool Vehicle,
        Vec3 Position,
        Vec3 Velocity,
        float Yaw,
        float Pitch,
        float Roll,
        Vec3 Dimensions,
        GeoPosition Geo,
        float Speed,
        float? DirectionYaw);

    public readonly record struct SpikeRadarBox(float Left, float Top, float Right, float Bottom)
    {
        public float CenterX => (Left + Right) / 2f;
        public float CenterY => (Top + Bottom) / 2f;
    }

    public sealed record PlacedObject(SpikeRadarObject Object, SpikeRadarBox Box);

    // Ground truth for every walker and vehicle in the world, at one moment. No visibility or
    // Detectable filter: the radar reports the world, not what a camera sees.
    public static List<SpikeRadarObject> ComputeObjects(WorldModel world, TerrainModel terrain, DateTimeOffset now)
    {
        var height = new Terrain(terrain);
        var objects = new List<SpikeRadarObject>();
        foreach (var walker in world.Walkers)
        {
            var pose = WalkerMotion.PoseAt(walker, now);
            bool moving = HasMotion(walker.Route, walker.Speed, walker.Return);
            var velocity = VelocityOf(pose.Heading, moving ? walker.Speed : 0);
            var position = new Vec3(pose.X, height.HeightAt(pose.X, pose.Z), pose.Z);
            var dimensions = new Vec3(0.5f, walker.Height, 0.3f);
            objects.Add(new SpikeRadarObject(
                walker.Id, false, position, velocity, pose.Heading, 0, 0, dimensions,
                WorldGeo.ToGeo(world, position), moving ? walker.Speed : 0,
                moving ? DirectionYawOf(pose.Heading) : null));
        }
        foreach (var vehicle in world.Vehicles)
        {
            var pose = VehicleMotion.PoseAt(vehicle, now);
            bool moving = HasMotion(vehicle.Route, vehicle.Speed, vehicle.Return);
            var velocity = VelocityOf(pose.Heading, moving ? vehicle.Speed : 0);
            var position = new Vec3(pose.X, height.HeightAt(pose.X, pose.Z), pose.Z);
            var dimensions = new Vec3(vehicle.Width, vehicle.Height, vehicle.Length);
            objects.Add(new SpikeRadarObject(
                vehicle.Id, true, position, velocity, pose.Heading, 0, 0, dimensions,
                WorldGeo.ToGeo(world, position), moving ? vehicle.Speed : 0,
                moving ? DirectionYawOf(pose.Heading) : null));
        }
        return objects;
    }

    private static bool HasMotion(IReadOnlyList<GroundPoint> route, float speed, RouteReturn returnMode)
    {
        if (speed <= 0 || route.Count < 2) return false;
        for (int i = 1; i < route.Count; i++)
            if (route[i].X != route[i - 1].X || route[i].Z != route[i - 1].Z) return true;
        return returnMode == RouteReturn.Loop && (route[0].X != route[^1].X || route[0].Z != route[^1].Z);
    }

    private static Vec3 VelocityOf(float headingDeg, float speed)
    {
        if (speed <= 0) return new Vec3(0, 0, 0);
        float h = headingDeg * MathF.PI / 180f;
        return new Vec3(MathF.Sin(h) * speed, 0, -MathF.Cos(h) * speed);
    }

    // Direction/yaw is in the device frame: 0 is right (east), 90 is forward (north).
    private static float DirectionYawOf(float headingDeg)
    {
        float yaw = 90f - headingDeg;
        while (yaw > 180f) yaw -= 360f;
        while (yaw <= -180f) yaw += 360f;
        return yaw;
    }

    private readonly record struct Mapping(int Width, int Height, float Scale, float OffsetX, float OffsetY, float Half)
    {
        public (float X, float Y) ToScreen(float x, float z) =>
            (OffsetX + (x + Half) * Scale, OffsetY + (z + Half) * Scale);
    }

    private static Mapping MappingOf(VideoModel video, WorldModel world)
    {
        float half = world.Terrain.Size / 2f;
        float scale = MathF.Min(video.Width / world.Terrain.Size, video.Height / world.Terrain.Size);
        float side = world.Terrain.Size * scale;
        return new Mapping(video.Width, video.Height, scale, (video.Width - side) / 2f, (video.Height - side) / 2f, half);
    }

    // Orthogonal top-down view, north up, whole world letterboxed into the frame. Markers are drawn
    // first and their boxes measured from the pixels actually painted, so BoundingBox and the drawn
    // marker are the same rectangle.
    public static (Frame Frame, List<PlacedObject> Placed) RenderFrame(
        WorldModel world, IReadOnlyList<SpikeRadarObject> objects, VideoModel video)
    {
        var frame = new Frame(video.Width, video.Height);
        Fill(frame, 0x16, 0x1b, 0x20);
        var map = MappingOf(video, world);
        int side = (int)MathF.Round(world.Terrain.Size * map.Scale);
        int x0 = (int)MathF.Round(map.OffsetX), y0 = (int)MathF.Round(map.OffsetY);
        FillRect(frame, x0, y0, x0 + side - 1, y0 + side - 1, 0x1f, 0x26, 0x2d);
        // Grid every 50 m inside the world, plus its border.
        for (float g = -map.Half; g <= map.Half + 0.01f; g += 50f)
        {
            var (gx, gy) = map.ToScreen(g, g);
            int ix = (int)MathF.Round(gx), iy = (int)MathF.Round(gy);
            FillRect(frame, ix, y0, ix, y0 + side - 1, 0x2e, 0x39, 0x44);
            FillRect(frame, x0, iy, x0 + side - 1, iy, 0x2e, 0x39, 0x44);
        }
        Border(frame, x0, y0, x0 + side - 1, y0 + side - 1, 0x46, 0x52, 0x5e);

        var placed = new List<PlacedObject>(objects.Count);
        foreach (var obj in objects)
        {
            var (sx, sy) = map.ToScreen(obj.Position.X, obj.Position.Z);
            (int MinX, int MinY, int MaxX, int MaxY)? pixels = obj.Vehicle
                ? DrawVehicle(frame, obj, map, sx, sy)
                : DrawPerson(frame, obj, map, sx, sy);
            if (pixels is not { } p) continue;
            // Pixel edges: a pixel at index x covers [x, x + 1) in the frame.
            float left = 2f * p.MinX / video.Width - 1f;
            float right = 2f * (p.MaxX + 1) / video.Width - 1f;
            float top = 1f - 2f * p.MinY / video.Height;
            float bottom = 1f - 2f * (p.MaxY + 1) / video.Height;
            placed.Add(new PlacedObject(obj, new SpikeRadarBox(left, top, right, bottom)));
        }
        return (frame, placed);
    }

    private static (int MinX, int MinY, int MaxX, int MaxY)? DrawPerson(Frame frame, SpikeRadarObject obj, Mapping map, float sx, float sy)
    {
        float diameter = MathF.Max(MathF.Max(obj.Dimensions.X, obj.Dimensions.Z) * map.Scale, MinMarkerPx);
        float radius = diameter / 2f;
        float r2 = radius * radius;
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        int cx0 = Math.Max(0, (int)MathF.Floor(sx - radius - 1));
        int cx1 = Math.Min(frame.Width - 1, (int)MathF.Ceiling(sx + radius + 1));
        int cy0 = Math.Max(0, (int)MathF.Floor(sy - radius - 1));
        int cy1 = Math.Min(frame.Height - 1, (int)MathF.Ceiling(sy + radius + 1));
        for (int y = cy0; y <= cy1; y++)
            for (int x = cx0; x <= cx1; x++)
            {
                float dx = x + 0.5f - sx, dy = y + 0.5f - sy;
                if (dx * dx + dy * dy > r2) continue;
                SetPixel(frame, x, y, 0x00, 0xe5, 0xff);
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            }
        return minX == int.MaxValue ? null : (minX, minY, maxX, maxY);
    }

    private static (int MinX, int MinY, int MaxX, int MaxY)? DrawVehicle(Frame frame, SpikeRadarObject obj, Mapping map, float sx, float sy)
    {
        float yaw = obj.Yaw * MathF.PI / 180f;
        // Screen axes: +X east (right), +Y south (down); heading is clockwise from north (-Z).
        float fx = MathF.Sin(yaw), fy = -MathF.Cos(yaw);
        float rx = MathF.Cos(yaw), ry = MathF.Sin(yaw);
        float length = MathF.Max(obj.Dimensions.Z * map.Scale, MinMarkerPx);
        float width = MathF.Max(obj.Dimensions.X * map.Scale, MinMarkerPx);
        float bboxW = MathF.Abs(fx) * length + MathF.Abs(rx) * width;
        float bboxH = MathF.Abs(fy) * length + MathF.Abs(ry) * width;
        if (bboxW < MinMarkerPx || bboxH < MinMarkerPx)
        {
            float grow = MathF.Max(MinMarkerPx / MathF.Max(bboxW, 1e-3f), MinMarkerPx / MathF.Max(bboxH, 1e-3f));
            length *= grow;
            width *= grow;
            bboxW *= grow;
            bboxH *= grow;
        }
        float halfL = length / 2f, halfW = width / 2f;
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        int cx0 = Math.Max(0, (int)MathF.Floor(sx - bboxW / 2f - 1));
        int cx1 = Math.Min(frame.Width - 1, (int)MathF.Ceiling(sx + bboxW / 2f + 1));
        int cy0 = Math.Max(0, (int)MathF.Floor(sy - bboxH / 2f - 1));
        int cy1 = Math.Min(frame.Height - 1, (int)MathF.Ceiling(sy + bboxH / 2f + 1));
        for (int y = cy0; y <= cy1; y++)
            for (int x = cx0; x <= cx1; x++)
            {
                float dx = x + 0.5f - sx, dy = y + 0.5f - sy;
                if (MathF.Abs(dx * fx + dy * fy) > halfL) continue;
                if (MathF.Abs(dx * rx + dy * ry) > halfW) continue;
                SetPixel(frame, x, y, 0xff, 0xb3, 0x00);
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            }
        return minX == int.MaxValue ? null : (minX, minY, maxX, maxY);
    }

    private static void Fill(Frame frame, byte r, byte g, byte b)
    {
        for (int i = 0; i < frame.Rgba.Length; i += 4)
        {
            frame.Rgba[i] = r; frame.Rgba[i + 1] = g; frame.Rgba[i + 2] = b; frame.Rgba[i + 3] = 255;
        }
    }

    private static void FillRect(Frame frame, int x0, int y0, int x1, int y1, byte r, byte g, byte b)
    {
        x0 = Math.Max(0, x0); y0 = Math.Max(0, y0);
        x1 = Math.Min(frame.Width - 1, x1); y1 = Math.Min(frame.Height - 1, y1);
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++) SetPixel(frame, x, y, r, g, b);
    }

    private static void Border(Frame frame, int x0, int y0, int x1, int y1, byte r, byte g, byte b)
    {
        FillRect(frame, x0, y0, x1, y0, r, g, b);
        FillRect(frame, x0, y1, x1, y1, r, g, b);
        FillRect(frame, x0, y0, x0, y1, r, g, b);
        FillRect(frame, x1, y0, x1, y1, r, g, b);
    }

    private static void SetPixel(Frame frame, int x, int y, byte r, byte g, byte b)
    {
        int i = (y * frame.Width + x) * 4;
        frame.Rgba[i] = r; frame.Rgba[i + 1] = g; frame.Rgba[i + 2] = b; frame.Rgba[i + 3] = 255;
    }

    // One metadata document: every active object and the objects removed since the previous tick.
    public static byte[] WriteDocument(
        DateTimeOffset utcTime,
        IReadOnlyList<(SpikeRadarObject Object, int ObjectId, SpikeRadarBox Box)> objects,
        IReadOnlyList<(int ObjectId, string Uuid)> deletes,
        bool full = true)
    {
        var buffer = new MemoryStream();
        var settings = new XmlWriterSettings { Encoding = new System.Text.UTF8Encoding(false), Indent = false };
        using (var w = XmlWriter.Create(buffer, settings))
        {
            w.WriteStartDocument();
            w.WriteStartElement("tt", "MetadataStream", OnvifSchema);
            w.WriteAttributeString("xmlns", "ons", null, ExtensionNamespace);
            w.WriteStartElement("VideoAnalytics", OnvifSchema);
            w.WriteStartElement("Frame", OnvifSchema);
            w.WriteAttributeString("UtcTime", utcTime.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
            if (full)
            {
                foreach (var (obj, id, box) in objects) WriteObject(w, obj, id, box);
            }
            if (deletes.Count > 0)
            {
                w.WriteStartElement("ObjectTree", OnvifSchema);
                foreach (var (id, uuid) in deletes)
                {
                    w.WriteStartElement("Delete", OnvifSchema);
                    w.WriteAttributeString("ObjectId", id.ToString(CultureInfo.InvariantCulture));
                    w.WriteAttributeString("UUID", uuid);
                    w.WriteEndElement();
                }
                w.WriteEndElement();
            }
            w.WriteEndElement();
            w.WriteEndElement();
            w.WriteEndElement();
        }
        return buffer.ToArray();
    }

    private static void WriteObject(XmlWriter w, SpikeRadarObject obj, int objectId, SpikeRadarBox box)
    {
        w.WriteStartElement("Object", OnvifSchema);
        w.WriteAttributeString("ObjectId", objectId.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("UUID", obj.Id);

        w.WriteStartElement("Appearance", OnvifSchema);

        w.WriteStartElement("Shape", OnvifSchema);
        w.WriteStartElement("BoundingBox", OnvifSchema);
        w.WriteAttributeString("left", Number(box.Left));
        w.WriteAttributeString("top", Number(box.Top));
        w.WriteAttributeString("right", Number(box.Right));
        w.WriteAttributeString("bottom", Number(box.Bottom));
        w.WriteEndElement();
        w.WriteStartElement("CenterOfGravity", OnvifSchema);
        w.WriteAttributeString("x", Number(box.CenterX));
        w.WriteAttributeString("y", Number(box.CenterY));
        w.WriteEndElement();
        w.WriteEndElement();

        string candidateType = obj.Vehicle ? "Vehical" : "Human";
        string typeName = obj.Vehicle ? "Vehicle" : "Human";
        w.WriteStartElement("Class", OnvifSchema);
        w.WriteStartElement("ClassCandidate", OnvifSchema);
        w.WriteElementString("Type", OnvifSchema, candidateType);
        w.WriteElementString("Likelihood", OnvifSchema, "1");
        w.WriteEndElement();
        w.WriteStartElement("Type", OnvifSchema);
        w.WriteAttributeString("Likelihood", "1");
        w.WriteString(typeName);
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteStartElement("Extension", OnvifSchema);
        w.WriteStartElement("GroundTruth", ExtensionNamespace);
        WriteVec(w, "Position", obj.Position);
        WriteVec(w, "Velocity", obj.Velocity);
        w.WriteStartElement("Dimensions", ExtensionNamespace);
        w.WriteAttributeString("width", Number(obj.Dimensions.X));
        w.WriteAttributeString("height", Number(obj.Dimensions.Y));
        w.WriteAttributeString("depth", Number(obj.Dimensions.Z));
        w.WriteEndElement();
        w.WriteStartElement("Orientation", ExtensionNamespace);
        w.WriteAttributeString("yaw", Number(obj.Yaw));
        w.WriteAttributeString("pitch", Number(obj.Pitch));
        w.WriteAttributeString("roll", Number(obj.Roll));
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteStartElement("GeoLocation", OnvifSchema);
        w.WriteAttributeString("lat", Geo(obj.Geo.Latitude));
        w.WriteAttributeString("lon", Geo(obj.Geo.Longitude));
        w.WriteAttributeString("elevation", Number((float)obj.Geo.Elevation));
        w.WriteEndElement();

        w.WriteEndElement(); // Appearance

        w.WriteStartElement("Behaviour", OnvifSchema);
        w.WriteElementString("Speed", OnvifSchema, Number(obj.Speed));
        if (obj.DirectionYaw is { } yaw)
        {
            w.WriteStartElement("Direction", OnvifSchema);
            w.WriteAttributeString("yaw", Number(yaw));
            w.WriteEndElement();
        }
        w.WriteEndElement();

        w.WriteEndElement(); // Object
    }

    private static void WriteVec(XmlWriter w, string name, Vec3 v)
    {
        w.WriteStartElement(name, ExtensionNamespace);
        w.WriteAttributeString("x", Number(v.X));
        w.WriteAttributeString("y", Number(v.Y));
        w.WriteAttributeString("z", Number(v.Z));
        w.WriteEndElement();
    }

    // A deterministic document for schema checks, as GetSupportedMetadata's SampleFrame will use
    // once the Analytics service is added in M3.
    public static byte[] SampleFrameXml()
    {
        var walker = new SpikeRadarObject("walker-1", false,
            new Vec3(-10, 0, 0), new Vec3(1.4f, 0, 0), 90, 0, 0, new Vec3(0.5f, 1.75f, 0.3f),
            new GeoPosition(39.2, -77.35, 0), 1.4f, 0);
        var vehicle = new SpikeRadarObject("vehicle-1", true,
            new Vec3(10, 0, 0), new Vec3(8, 0, 0), 90, 0, 0, new Vec3(1.8f, 1.45f, 4.4f),
            new GeoPosition(39.2, -77.35, 0), 8, 0);
        var entries = new List<(SpikeRadarObject, int, SpikeRadarBox)>
        {
            (walker, 1, new SpikeRadarBox(-0.2f, -0.1f, -0.18f, -0.05f)),
            (vehicle, 2, new SpikeRadarBox(0.1f, 0.05f, 0.12f, 0.09f)),
        };
        return WriteDocument(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), entries, []);
    }

    private static string Number(float value) => value.ToString("0.###", CultureInfo.InvariantCulture);
    private static string Geo(double value) => value.ToString("0.##########", CultureInfo.InvariantCulture);
}
