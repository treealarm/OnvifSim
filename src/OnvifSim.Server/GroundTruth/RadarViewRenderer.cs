using OnvifSim.Analytics;
using OnvifSim.Rendering;
using OnvifSim.World;

namespace OnvifSim.GroundTruth;

// A colour of the synthetic radar view, RGB bytes.
public readonly record struct RadarColor(byte R, byte G, byte B);

// An object placed in the synthetic view: its ground-truth state and the normalized frame box of the
// marker actually drawn for it.
public sealed record RadarMarker(GroundTruthObject Object, FrameBox Box);

// One rendered view: the RGBA frame and every object whose marker was drawn, with its box.
public sealed record RadarView(Frame Frame, IReadOnlyList<RadarMarker> Markers);

// The world in frame pixels: an orthogonal top-down projection of the square terrain with north at
// the top (-Z up the screen) and the whole terrain fitted into the frame, letterboxed to keep its
// proportions. The mapping is fixed for the world's terrain and the frame size.
public readonly record struct RadarProjection(int Width, int Height, float Scale, float OffsetX, float OffsetY, float Half)
{
    public static RadarProjection For(WorldModel world, int width, int height)
    {
        float size = world.Terrain.Size;
        float half = size / 2f;
        float scale = MathF.Min(width / size, height / size);
        float side = size * scale;
        return new RadarProjection(width, height, scale, (width - side) / 2f, (height - side) / 2f, half);
    }

    // World metres (X east, Z south) to frame pixels (X right, Y down). North (-Z) is at the top.
    public (float X, float Y) ToScreen(float worldX, float worldZ) =>
        (OffsetX + (worldX + Half) * Scale, OffsetY + (worldZ + Half) * Scale);

    public (float X, float Y) ToScreen(Vec3 position) => ToScreen(position.X, position.Z);

    // Pixel edges to ONVIF's normalized frame coordinates: x from -1 left to 1 right, y from -1
    // bottom to 1 top. A pixel at x covers [x, x + 1) of the frame.
    public FrameBox ToFrameBox(int minX, int minY, int maxX, int maxY) => new(
        2f * minX / Width - 1f,
        1f - 2f * minY / Height,
        2f * (maxX + 1) / Width - 1f,
        1f - 2f * (maxY + 1) / Height);
}

// The synthetic top-down view of a radar: a neutral background with the world's square, a coordinate
// grid, the terrain border and a marker for every person, car and aircraft of the ground-truth frame.
// It is a visualization only: the world model is the source of truth, and boxes come from the pixels
// actually painted so BoundingBox and the marker are one rectangle. The orientation of an oriented
// marker is its body Orientation.Yaw; the direction arrow uses Velocity through Direction, so the two
// can differ.
public static class RadarViewRenderer
{
    // The smallest marker size, pixels: every marker is at least this wide and tall, with its centre
    // kept on the object.
    public const int MinMarkerPx = 12;
    // Grid spacing inside the world square, metres.
    public const float GridStepM = 50f;

    public static readonly RadarColor Background = new(0x16, 0x1b, 0x20);
    public static readonly RadarColor MapBackground = new(0x1f, 0x26, 0x2d);
    public static readonly RadarColor GridColor = new(0x2e, 0x39, 0x44);
    public static readonly RadarColor BorderColor = new(0x46, 0x52, 0x5e);
    public static readonly RadarColor PersonColor = new(0x00, 0xe5, 0xff);
    public static readonly RadarColor VehicleColor = new(0xff, 0xb3, 0x00);
    public static readonly RadarColor AircraftColor = new(0x7d, 0xff, 0x6a);
    public static readonly RadarColor DirectionColor = new(0xff, 0xff, 0xff);

    // Draws the world and the objects of the frame; pure, so the same world and moment give the same
    // picture and boxes.
    public static RadarView Render(WorldModel world, GroundTruthFrame frame, int width, int height)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "The frame size must be positive.");
        var image = new Frame(width, height);
        var projection = RadarProjection.For(world, width, height);
        DrawBase(image, world, projection);

        var markers = new List<RadarMarker>(frame.Objects.Count);
        foreach (var obj in frame.Objects)
        {
            var (sx, sy) = projection.ToScreen(obj.Position);
            var pixels = obj.Class switch
            {
                GroundTruthClass.Person => DrawPerson(image, obj, projection, sx, sy),
                GroundTruthClass.Vehicle => DrawOriented(image, obj, projection, sx, sy, VehicleColor),
                _ => DrawOriented(image, obj, projection, sx, sy, AircraftColor),
            };
            // Every object in the frame must be visible: a marker that cannot be drawn is a renderer
            // defect, never a reason to leave a target out of the picture or the metadata.
            if (pixels is not { } box)
                throw new InvalidOperationException($"The radar marker for object '{obj.Id}' could not be drawn in the {width}x{height} frame.");
            if (obj.Direction?.Yaw is { } yaw) DrawDirection(image, sx, sy, yaw);
            markers.Add(new RadarMarker(obj, projection.ToFrameBox(box.MinX, box.MinY, box.MaxX, box.MaxY)));
        }
        return new RadarView(image, markers);
    }

    private static void DrawBase(Frame image, WorldModel world, RadarProjection projection)
    {
        Fill(image, Background);
        int side = (int)MathF.Round(world.Terrain.Size * projection.Scale);
        int x0 = (int)MathF.Round(projection.OffsetX);
        int y0 = (int)MathF.Round(projection.OffsetY);
        FillRect(image, x0, y0, x0 + side - 1, y0 + side - 1, MapBackground);
        for (float g = -projection.Half; g <= projection.Half + 0.01f; g += GridStepM)
        {
            var (gx, gy) = projection.ToScreen(g, g);
            int ix = (int)MathF.Round(gx), iy = (int)MathF.Round(gy);
            FillRect(image, ix, y0, ix, y0 + side - 1, GridColor);
            FillRect(image, x0, iy, x0 + side - 1, iy, GridColor);
        }
        FillRect(image, x0, y0, x0 + side - 1, y0, BorderColor);
        FillRect(image, x0, y0 + side - 1, x0 + side - 1, y0 + side - 1, BorderColor);
        FillRect(image, x0, y0, x0, y0 + side - 1, BorderColor);
        FillRect(image, x0 + side - 1, y0, x0 + side - 1, y0 + side - 1, BorderColor);
    }

    private static (int MinX, int MinY, int MaxX, int MaxY)? DrawPerson(Frame image, GroundTruthObject obj, RadarProjection projection, float sx, float sy)
    {
        float footprint = MathF.Max(obj.Dimensions.X, obj.Dimensions.Z) * projection.Scale;
        float radius = MathF.Max(footprint, MinMarkerPx) / 2f;
        float r2 = radius * radius;
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        int cx0 = Math.Max(0, (int)MathF.Floor(sx - radius - 1));
        int cx1 = Math.Min(image.Width - 1, (int)MathF.Ceiling(sx + radius + 1));
        int cy0 = Math.Max(0, (int)MathF.Floor(sy - radius - 1));
        int cy1 = Math.Min(image.Height - 1, (int)MathF.Ceiling(sy + radius + 1));
        for (int y = cy0; y <= cy1; y++)
            for (int x = cx0; x <= cx1; x++)
            {
                float dx = x + 0.5f - sx, dy = y + 0.5f - sy;
                if (dx * dx + dy * dy > r2) continue;
                SetPixel(image, x, y, PersonColor);
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            }
        return minX == int.MaxValue ? null : (minX, minY, maxX, maxY);
    }

    private static (int MinX, int MinY, int MaxX, int MaxY)? DrawOriented(Frame image, GroundTruthObject obj, RadarProjection projection, float sx, float sy, RadarColor color)
    {
        // Orientation.Yaw is the body's heading clockwise from north; north is up the screen (-Y).
        float yaw = obj.Orientation.Yaw * MathF.PI / 180f;
        float fx = MathF.Sin(yaw), fy = -MathF.Cos(yaw);
        float rx = MathF.Cos(yaw), ry = MathF.Sin(yaw);
        float length = MathF.Max(obj.Dimensions.Z * projection.Scale, MinMarkerPx);
        float width = MathF.Max(obj.Dimensions.X * projection.Scale, MinMarkerPx);
        float halfLength = length / 2f, halfWidth = width / 2f;
        float reachX = MathF.Abs(fx) * halfLength + MathF.Abs(rx) * halfWidth;
        float reachY = MathF.Abs(fy) * halfLength + MathF.Abs(ry) * halfWidth;
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        int cx0 = Math.Max(0, (int)MathF.Floor(sx - reachX - 1));
        int cx1 = Math.Min(image.Width - 1, (int)MathF.Ceiling(sx + reachX + 1));
        int cy0 = Math.Max(0, (int)MathF.Floor(sy - reachY - 1));
        int cy1 = Math.Min(image.Height - 1, (int)MathF.Ceiling(sy + reachY + 1));
        for (int y = cy0; y <= cy1; y++)
            for (int x = cx0; x <= cx1; x++)
            {
                float dx = x + 0.5f - sx, dy = y + 0.5f - sy;
                if (MathF.Abs(dx * fx + dy * fy) > halfLength) continue;
                if (MathF.Abs(dx * rx + dy * ry) > halfWidth) continue;
                SetPixel(image, x, y, color);
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            }
        return minX == int.MaxValue ? null : (minX, minY, maxX, maxY);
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

    private static void Fill(Frame image, RadarColor color)
    {
        var rgba = image.Rgba;
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = color.R;
            rgba[i + 1] = color.G;
            rgba[i + 2] = color.B;
            rgba[i + 3] = 255;
        }
    }

    private static void FillRect(Frame image, int x0, int y0, int x1, int y1, RadarColor color)
    {
        x0 = Math.Max(0, x0); y0 = Math.Max(0, y0);
        x1 = Math.Min(image.Width - 1, x1); y1 = Math.Min(image.Height - 1, y1);
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++) SetPixel(image, x, y, color);
    }

    private static void SetPixel(Frame image, int x, int y, RadarColor color)
    {
        int i = (y * image.Width + x) * 4;
        image.Rgba[i] = color.R;
        image.Rgba[i + 1] = color.G;
        image.Rgba[i + 2] = color.B;
        image.Rgba[i + 3] = 255;
    }
}
