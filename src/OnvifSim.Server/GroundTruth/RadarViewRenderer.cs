using OnvifSim.Analytics;
using OnvifSim.Rendering;
using OnvifSim.World;

namespace OnvifSim.GroundTruth;

// A colour of the synthetic radar view, RGB bytes.
public readonly record struct RadarColor(byte R, byte G, byte B);

// An object placed in the synthetic view: its ground-truth state and the normalized frame box of the
// marker actually drawn for it.
public sealed record RadarMarker(GroundTruthObject Object, FrameBox Box);

// One rendered view: the RGBA frame and every object with its box. There is one marker for every
// object of the ground-truth frame; the renderer may not leave a target out.
public sealed record RadarView(Frame Frame, IReadOnlyList<RadarMarker> Markers);

// The projection and marker boxes of a view without the pixels: what the metadata stream needs to
// describe boxes in the coordinates of its profile's stream frame without rendering video.
public sealed record RadarLayout(RadarProjection Projection, IReadOnlyList<RadarMarker> Markers);

// The world in frame pixels: an orthogonal top-down projection of a world rectangle with north at the
// top (-Z up the screen). The whole rectangle is fitted into the frame with its proportions kept and
// letterboxed; a fixed pixel margin keeps a minimum-size marker on the rectangle's edge inside the
// frame.
public readonly record struct RadarProjection(int Width, int Height, float Scale, float OffsetX, float OffsetY, RadarBounds Bounds)
{
    public static RadarProjection For(WorldModel world, int width, int height) =>
        For(RadarMapBounds.For(world), width, height);

    public static RadarProjection For(RadarBounds bounds, int width, int height)
    {
        float widthM = MathF.Max(bounds.Width, 0.001f);
        float depthM = MathF.Max(bounds.Depth, 0.001f);
        float padding = MathF.Min(RadarViewRenderer.EdgePaddingPx, MathF.Min(width, height) / 4f);
        float availableW = MathF.Max(1, width - 2 * padding);
        float availableH = MathF.Max(1, height - 2 * padding);
        float scale = MathF.Min(availableW / widthM, availableH / depthM);
        float drawnW = widthM * scale, drawnH = depthM * scale;
        return new(width, height, scale, (width - drawnW) / 2f, (height - drawnH) / 2f, bounds);
    }

    // World metres (X east, Z south) to frame pixels (X right, Y down). North (-Z) is at the top.
    public (float X, float Y) ToScreen(float worldX, float worldZ) =>
        (OffsetX + (worldX - Bounds.MinX) * Scale, OffsetY + (worldZ - Bounds.MinZ) * Scale);

    public (float X, float Y) ToScreen(Vec3 position) => ToScreen(position.X, position.Z);

    // Pixel edges to ONVIF's normalized frame coordinates: x from -1 left to 1 right, y from -1
    // bottom to 1 top. A pixel at x covers [x, x + 1) of the frame.
    public FrameBox ToFrameBox(int minX, int minY, int maxX, int maxY) => new(
        2f * minX / Width - 1f,
        1f - 2f * minY / Height,
        2f * (maxX + 1) / Width - 1f,
        1f - 2f * (maxY + 1) / Height);
}

// Renders a radar's synthetic top-down view in layers: the cached static map (terrain, grid, roads,
// building outlines and other static objects) under a marker for every moving object of the
// ground-truth frame. The world model defines which objects exist; the renderer only projects their
// canonical state and boxes the pixels it actually paints.
public static class RadarViewRenderer
{
    // The smallest marker fill size, pixels: every marker is at least this wide and tall, with its
    // centre kept on the object. Every marker is outlined in a contrasting colour, so its box is
    // larger by OutlinePx on every side.
    public const int MinMarkerPx = 12;
    public const int OutlinePx = 2;
    // Room around the map for a minimum-size outlined marker at the edge of the bounds.
    public const int EdgePaddingPx = MinMarkerPx / 2 + OutlinePx + 2;
    // Grid spacing inside the world, metres.
    public const float GridStepM = 50f;

    public static readonly RadarColor Background = new(0x16, 0x1b, 0x20);
    public static readonly RadarColor MapBackground = new(0x1f, 0x26, 0x2d);
    public static readonly RadarColor GridColor = new(0x2e, 0x39, 0x44);
    public static readonly RadarColor BorderColor = new(0x46, 0x52, 0x5e);
    public static readonly RadarColor PersonColor = new(0x00, 0xe5, 0xff);
    public static readonly RadarColor VehicleColor = new(0xff, 0xb3, 0x00);
    public static readonly RadarColor AircraftColor = new(0x7d, 0xff, 0x6a);
    public static readonly RadarColor DirectionColor = new(0xff, 0xff, 0xff);
    public static readonly RadarColor OutlineColor = new(0x0a, 0x0d, 0x11);
    // Default colours of the map layer when a road or building names none of its own.
    public static readonly RadarColor RoadColor = new(0x55, 0x57, 0x5a);
    public static readonly RadarColor BuildingColor = new(0xa8, 0xad, 0xb4);
    public static readonly RadarColor BuildingOutlineColor = new(0x6f, 0x74, 0x7c);
    public static readonly RadarColor TreeColor = new(0x26, 0x52, 0x30);
    public static readonly RadarColor RockColor = new(0x76, 0x70, 0x68);
    public static readonly RadarColor LampColor = new(0xff, 0xd8, 0x66);

    // Draws the map and every object of the frame. Without an explicit bounds the bounds are computed
    // from the world and the frame's current positions; a layer may be reused to cache the static map
    // between frames of the same world, bounds and size. Pure apart from the layer's cache.
    public static RadarView Render(
        WorldModel world, GroundTruthFrame frame, int width, int height,
        RadarBounds? bounds = null, RadarMapLayer? mapLayer = null)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "The frame size must be positive.");
        var mapBounds = bounds ?? RadarMapBounds.For(world, frame.Objects);
        var projection = RadarProjection.For(mapBounds, width, height);
        var image = new Frame(width, height);
        (mapLayer ?? new RadarMapLayer()).PaintInto(image, world, mapBounds, projection);

        var markers = new List<RadarMarker>(frame.Objects.Count);
        foreach (var obj in frame.Objects)
        {
            var box = DrawMarker(image, width, height, obj, projection);
            if (box is not { } drawn)
                throw new InvalidOperationException($"The radar marker for object '{obj.Id}' could not be drawn in the {width}x{height} frame.");
            markers.Add(new RadarMarker(obj, drawn));
        }
        return new RadarView(image, markers);
    }

    // Computes the same projection and marker boxes without painting any pixels. The metadata session
    // uses it to describe a profile's stream frame without rendering or encoding video.
    public static RadarLayout Measure(
        WorldModel world, GroundTruthFrame frame, int width, int height, RadarBounds? bounds = null)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "The frame size must be positive.");
        var mapBounds = bounds ?? RadarMapBounds.For(world, frame.Objects);
        var projection = RadarProjection.For(mapBounds, width, height);
        var markers = new List<RadarMarker>(frame.Objects.Count);
        foreach (var obj in frame.Objects)
        {
            var box = DrawMarker(null, width, height, obj, projection);
            if (box is not { } drawn)
                throw new InvalidOperationException($"The radar marker for object '{obj.Id}' could not be measured in the {width}x{height} frame.");
            markers.Add(new RadarMarker(obj, drawn));
        }
        return new RadarLayout(projection, markers);
    }

    private static FrameBox? DrawMarker(Frame? image, int width, int height, GroundTruthObject obj, RadarProjection projection)
    {
        var (sx, sy) = projection.ToScreen(obj.Position);
        var pixels = new PixelBounds();
        if (obj.Class == GroundTruthClass.Person)
        {
            float footprint = MathF.Max(obj.Dimensions.X, obj.Dimensions.Z) * projection.Scale;
            float radius = MathF.Max(footprint, MinMarkerPx) / 2f;
            DrawCircle(image, width, height, sx, sy, radius + OutlinePx, OutlineColor, ref pixels);
            DrawCircle(image, width, height, sx, sy, radius, PersonColor, ref pixels);
        }
        else
        {
            var color = obj.Class == GroundTruthClass.Vehicle ? VehicleColor : AircraftColor;
            float yaw = obj.Orientation.Yaw * MathF.PI / 180f;
            float fx = MathF.Sin(yaw), fy = -MathF.Cos(yaw);
            float rx = MathF.Cos(yaw), ry = MathF.Sin(yaw);
            float length = MathF.Max(obj.Dimensions.Z * projection.Scale, MinMarkerPx);
            float markerWidth = MathF.Max(obj.Dimensions.X * projection.Scale, MinMarkerPx);
            DrawOrientedRect(image, width, height, sx, sy, fx, fy, rx, ry, length / 2f + OutlinePx, markerWidth / 2f + OutlinePx, OutlineColor, ref pixels);
            DrawOrientedRect(image, width, height, sx, sy, fx, fy, rx, ry, length / 2f, markerWidth / 2f, color, ref pixels);
        }
        if (image != null && obj.Direction?.Yaw is { } directionYaw) DrawDirection(image, sx, sy, directionYaw);
        return pixels.Any ? projection.ToFrameBox(pixels.MinX, pixels.MinY, pixels.MaxX, pixels.MaxY) : null;
    }

    private static void DrawCircle(
        Frame? image, int width, int height, float cx, float cy, float radius, RadarColor color, ref PixelBounds pixels)
    {
        float r2 = radius * radius;
        int x0 = Math.Max(0, (int)MathF.Floor(cx - radius - 1));
        int x1 = Math.Min(width - 1, (int)MathF.Ceiling(cx + radius + 1));
        int y0 = Math.Max(0, (int)MathF.Floor(cy - radius - 1));
        int y1 = Math.Min(height - 1, (int)MathF.Ceiling(cy + radius + 1));
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                float dx = x + 0.5f - cx, dy = y + 0.5f - cy;
                if (dx * dx + dy * dy > r2) continue;
                if (image != null) SetPixel(image, x, y, color);
                pixels.Add(x, y);
            }
    }

    private static void DrawOrientedRect(
        Frame? image, int width, int height, float sx, float sy, float fx, float fy, float rx, float ry,
        float halfLength, float halfWidth, RadarColor color, ref PixelBounds pixels)
    {
        float reachX = MathF.Abs(fx) * halfLength + MathF.Abs(rx) * halfWidth;
        float reachY = MathF.Abs(fy) * halfLength + MathF.Abs(ry) * halfWidth;
        int x0 = Math.Max(0, (int)MathF.Floor(sx - reachX - 1));
        int x1 = Math.Min(width - 1, (int)MathF.Ceiling(sx + reachX + 1));
        int y0 = Math.Max(0, (int)MathF.Floor(sy - reachY - 1));
        int y1 = Math.Min(height - 1, (int)MathF.Ceiling(sy + reachY + 1));
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                float dx = x + 0.5f - sx, dy = y + 0.5f - sy;
                if (MathF.Abs(dx * fx + dy * fy) > halfLength) continue;
                if (MathF.Abs(dx * rx + dy * ry) > halfWidth) continue;
                if (image != null) SetPixel(image, x, y, color);
                pixels.Add(x, y);
            }
    }

    // A small arrowhead near the centre pointing along Direction (device frame: 0° right/east, 90°
    // ahead/north). It stays inside the marker, so the box of the drawn marker is unchanged.
    private static void DrawDirection(Frame image, float sx, float sy, float yaw)
    {
        float radians = yaw * MathF.PI / 180f;
        float dx = MathF.Cos(radians), dy = -MathF.Sin(radians);
        float px = -dy, py = dx;
        const float tipDistance = 4.8f;
        const float baseBack = 0f;
        const float baseHalfWidth = 2.2f;
        float tipX = sx + dx * tipDistance, tipY = sy + dy * tipDistance;
        float baseX = sx - dx * baseBack, baseY = sy - dy * baseBack;
        float leftX = baseX + px * baseHalfWidth, leftY = baseY + py * baseHalfWidth;
        float rightX = baseX - px * baseHalfWidth, rightY = baseY - py * baseHalfWidth;
        int cx0 = Math.Max(0, (int)MathF.Floor(MathF.Min(tipX, MathF.Min(leftX, rightX)) - 1));
        int cx1 = Math.Min(image.Width - 1, (int)MathF.Ceiling(MathF.Max(tipX, MathF.Max(leftX, rightX)) + 1));
        int cy0 = Math.Max(0, (int)MathF.Floor(MathF.Min(tipY, MathF.Min(leftY, rightY)) - 1));
        int cy1 = Math.Min(image.Height - 1, (int)MathF.Ceiling(MathF.Max(tipY, MathF.Max(leftY, rightY)) + 1));
        for (int y = cy0; y <= cy1; y++)
            for (int x = cx0; x <= cx1; x++)
            {
                float pxx = x + 0.5f, pyy = y + 0.5f;
                if (InTriangle(pxx, pyy, tipX, tipY, leftX, leftY, rightX, rightY))
                    SetPixel(image, x, y, DirectionColor);
            }
    }

    private static bool InTriangle(float x, float y, float ax, float ay, float bx, float by, float cx, float cy)
    {
        float d1 = Edge(x, y, ax, ay, bx, by);
        float d2 = Edge(x, y, bx, by, cx, cy);
        float d3 = Edge(x, y, cx, cy, ax, ay);
        bool negative = d1 < 0 || d2 < 0 || d3 < 0;
        bool positive = d1 > 0 || d2 > 0 || d3 > 0;
        return !(negative && positive);
    }

    private static float Edge(float px, float py, float ax, float ay, float bx, float by) =>
        (px - ax) * (by - ay) - (py - ay) * (bx - ax);

    internal static void SetPixel(Frame image, int x, int y, RadarColor color)
    {
        int i = (y * image.Width + x) * 4;
        image.Rgba[i] = color.R;
        image.Rgba[i + 1] = color.G;
        image.Rgba[i + 2] = color.B;
        image.Rgba[i + 3] = 255;
    }

    internal static RadarColor ParseColor(string? hex, RadarColor fallback)
    {
        if (hex is { Length: 7 } && hex[0] == '#' &&
            int.TryParse(hex.AsSpan(1), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int value))
            return new RadarColor((byte)((value >> 16) & 0xff), (byte)((value >> 8) & 0xff), (byte)(value & 0xff));
        return fallback;
    }

    private struct PixelBounds
    {
        public int MinX, MinY, MaxX, MaxY;
        public bool Any;

        public void Add(int x, int y)
        {
            if (!Any)
            {
                MinX = MaxX = x;
                MinY = MaxY = y;
                Any = true;
                return;
            }
            MinX = Math.Min(MinX, x);
            MaxX = Math.Max(MaxX, x);
            MinY = Math.Min(MinY, y);
            MaxY = Math.Max(MaxY, y);
        }
    }
}
