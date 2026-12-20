using OnvifSim.Geometry;
using OnvifSim.Rendering;
using OnvifSim.World;

namespace OnvifSim.GroundTruth;

// The static layer of a radar map: terrain, grid, roads, building outlines and other static objects
// drawn as contours or symbols. It depends only on the world model, the map bounds and the frame size,
// so it is cached between frames; moving targets are drawn over a copy of it every frame. Static
// objects never enter the metadata.
public sealed class RadarMapLayer
{
    private readonly Lock _gate = new();
    private Frame? _frame;
    private WorldModel? _world;
    private RadarBounds _bounds;
    private int _width;
    private int _height;
    private long _buildCount;

    // How many times the static layer was painted, for tests and diagnostics.
    public long BuildCount
    {
        get { lock (_gate) return _buildCount; }
    }

    public void PaintInto(Frame target, WorldModel world, RadarBounds bounds, RadarProjection projection)
    {
        Frame cached;
        lock (_gate)
        {
            if (!ReferenceEquals(_world, world) || _bounds != bounds || _width != target.Width || _height != target.Height)
            {
                var frame = new Frame(target.Width, target.Height);
                Draw(frame, world, projection);
                _frame = frame;
                _world = world;
                _bounds = bounds;
                _width = target.Width;
                _height = target.Height;
                _buildCount++;
            }
            cached = _frame!;
        }
        Buffer.BlockCopy(cached.Rgba, 0, target.Rgba, 0, cached.Rgba.Length);
    }

    private static void Draw(Frame image, WorldModel world, RadarProjection projection)
    {
        Fill(image, RadarViewRenderer.Background);
        DrawTerrain(image, world, projection);
        foreach (var road in world.Roads) DrawRoad(image, road, projection);
        foreach (var obj in world.Objects) DrawStaticObject(image, obj, projection);
        foreach (var lamp in world.Lamps) DrawLamp(image, lamp, projection);
    }

    private static void DrawTerrain(Frame image, WorldModel world, RadarProjection projection)
    {
        float half = world.Terrain.Size / 2;
        var (x0, y0) = projection.ToScreen(-half, -half);
        var (x1, y1) = projection.ToScreen(half, half);
        int left = (int)MathF.Floor(x0), top = (int)MathF.Floor(y0);
        int right = (int)MathF.Ceiling(x1), bottom = (int)MathF.Ceiling(y1);
        FillRect(image, left, top, right, bottom, RadarViewRenderer.MapBackground);
        for (float g = -half; g <= half + 0.01f; g += RadarViewRenderer.GridStepM)
        {
            var (gx, _) = projection.ToScreen(g, 0);
            var (_, gy) = projection.ToScreen(0, g);
            int ix = (int)MathF.Round(gx), iy = (int)MathF.Round(gy);
            FillRect(image, ix, top, ix, bottom, RadarViewRenderer.GridColor);
            FillRect(image, left, iy, right, iy, RadarViewRenderer.GridColor);
        }
        Border(image, left, top, right, bottom, RadarViewRenderer.BorderColor);
    }

    private static void DrawRoad(Frame image, RoadModel road, RadarProjection projection)
    {
        if (road.Points.Count < 2) return;
        var color = RadarViewRenderer.ParseColor(road.Color, RadarViewRenderer.RoadColor);
        float width = MathF.Max(road.Width * projection.Scale, 1f);
        int segments = road.Closed ? road.Points.Count : road.Points.Count - 1;
        for (int i = 0; i < segments; i++)
        {
            var a = road.Points[i];
            var b = road.Points[(i + 1) % road.Points.Count];
            var (ax, ay) = projection.ToScreen(a.X, a.Z);
            var (bx, by) = projection.ToScreen(b.X, b.Z);
            DrawSegment(image, ax, ay, bx, by, width, color);
        }
    }

    private static void DrawStaticObject(Frame image, WorldObject obj, RadarProjection projection)
    {
        if (obj.Points is { Count: >= 3 } points)
        {
            var outline = TransformRing(points, obj, projection);
            var holes = obj.Holes?.Select(hole => TransformRing(hole, obj, projection)).ToList();
            var fill = RadarViewRenderer.ParseColor(obj.Color, RadarViewRenderer.BuildingColor);
            var edge = RadarViewRenderer.ParseColor(obj.Color2, RadarViewRenderer.BuildingOutlineColor);
            FillPolygon(image, outline, holes, fill);
            DrawRing(image, outline, edge, 1.2f);
            if (holes != null)
                foreach (var hole in holes) DrawRing(image, hole, edge, 1.2f);
            return;
        }

        var (sx, sy) = projection.ToScreen(obj.Position);
        switch (obj.Type)
        {
            case "tree.pine":
            case "tree.oak":
            {
                float radius = MathF.Max(obj.Scale.X / 2 * projection.Scale, 2.5f);
                DrawCircle(image, sx, sy, radius + 1, RadarViewRenderer.OutlineColor);
                DrawCircle(image, sx, sy, radius, RadarViewRenderer.ParseColor(obj.Color, RadarViewRenderer.TreeColor));
                break;
            }
            case "rock":
            {
                float radius = MathF.Max(MathF.Max(obj.Scale.X, obj.Scale.Z) / 2 * projection.Scale, 2f);
                DrawCircle(image, sx, sy, radius + 1, RadarViewRenderer.OutlineColor);
                DrawCircle(image, sx, sy, radius, RadarViewRenderer.ParseColor(obj.Color, RadarViewRenderer.RockColor));
                break;
            }
            case "house":
            case "office":
            case "box":
            case "floor":
            case "car":
            {
                float hx = obj.Scale.X / 2, hz = obj.Scale.Z / 2;
                var corners = new List<GroundPoint>
                {
                    new(-hx, -hz), new(hx, -hz), new(hx, hz), new(-hx, hz),
                };
                var outline = TransformRing(corners, obj, projection);
                var fill = RadarViewRenderer.ParseColor(obj.Color, obj.Type switch
                {
                    "house" => new RadarColor(0xd8, 0xc9, 0xa8),
                    "office" => new RadarColor(0x9a, 0xa3, 0xb0),
                    "car" => new RadarColor(0x3a, 0x6e, 0xa5),
                    _ => RadarViewRenderer.BuildingColor,
                });
                var edge = RadarViewRenderer.ParseColor(obj.Color2, RadarViewRenderer.BuildingOutlineColor);
                FillPolygon(image, outline, null, fill);
                DrawRing(image, outline, edge, 1.2f);
                break;
            }
            default:
                DrawCircle(image, sx, sy, 2, RadarViewRenderer.BuildingColor);
                break;
        }
    }

    private static void DrawLamp(Frame image, LampModel lamp, RadarProjection projection)
    {
        var (sx, sy) = projection.ToScreen(lamp.Position);
        var color = RadarViewRenderer.ParseColor(lamp.Color, RadarViewRenderer.LampColor);
        DrawCircle(image, sx, sy, 3, RadarViewRenderer.OutlineColor);
        DrawCircle(image, sx, sy, 2, color);
    }

    private static List<GroundPoint> TransformRing(IReadOnlyList<GroundPoint> ring, WorldObject obj, RadarProjection projection)
    {
        float radians = obj.RotationY * MathF.PI / 180;
        float cos = MathF.Cos(radians), sin = MathF.Sin(radians);
        var screen = new List<GroundPoint>(ring.Count);
        foreach (var point in ring)
        {
            // RotationY is clockwise seen from above: north (-Z) turns to east (+X).
            float worldX = obj.Position.X + point.X * cos - point.Z * sin;
            float worldZ = obj.Position.Z + point.X * sin + point.Z * cos;
            var (sx, sy) = projection.ToScreen(worldX, worldZ);
            screen.Add(new GroundPoint(sx, sy));
        }
        return screen;
    }

    private static void FillPolygon(Frame image, IReadOnlyList<GroundPoint> outline, IReadOnlyList<IReadOnlyList<GroundPoint>>? holes, RadarColor color)
    {
        if (outline.Count < 3) return;
        float minX = outline.Min(p => p.X), maxX = outline.Max(p => p.X);
        float minY = outline.Min(p => p.Z), maxY = outline.Max(p => p.Z);
        int x0 = Math.Max(0, (int)MathF.Floor(minX));
        int x1 = Math.Min(image.Width - 1, (int)MathF.Ceiling(maxX));
        int y0 = Math.Max(0, (int)MathF.Floor(minY));
        int y1 = Math.Min(image.Height - 1, (int)MathF.Ceiling(maxY));
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
                if (Polygon.Contains(outline, holes, new GroundPoint(x + 0.5f, y + 0.5f)))
                    RadarViewRenderer.SetPixel(image, x, y, color);
    }

    private static void DrawRing(Frame image, IReadOnlyList<GroundPoint> ring, RadarColor color, float width)
    {
        for (int i = 0; i < ring.Count; i++)
        {
            var a = ring[i];
            var b = ring[(i + 1) % ring.Count];
            DrawSegment(image, a.X, a.Z, b.X, b.Z, width, color);
        }
    }

    private static void DrawSegment(Frame image, float ax, float ay, float bx, float by, float width, RadarColor color)
    {
        float dx = bx - ax, dy = by - ay;
        float lengthSquared = dx * dx + dy * dy;
        float radius = width / 2f;
        if (lengthSquared < 1e-6f)
        {
            DrawCircle(image, ax, ay, radius, color);
            return;
        }
        float reach = radius + 0.75f;
        int x0 = Math.Max(0, (int)MathF.Floor(MathF.Min(ax, bx) - reach));
        int x1 = Math.Min(image.Width - 1, (int)MathF.Ceiling(MathF.Max(ax, bx) + reach));
        int y0 = Math.Max(0, (int)MathF.Floor(MathF.Min(ay, by) - reach));
        int y1 = Math.Min(image.Height - 1, (int)MathF.Ceiling(MathF.Max(ay, by) + reach));
        float radius2 = (radius <= 1f ? 1.05f : radius) * (radius <= 1f ? 1.05f : radius) + 0.5f;
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                float px = x + 0.5f - ax, py = y + 0.5f - ay;
                float t = Math.Clamp((px * dx + py * dy) / lengthSquared, 0, 1);
                float ex = px - dx * t, ey = py - dy * t;
                if (ex * ex + ey * ey <= radius2) RadarViewRenderer.SetPixel(image, x, y, color);
            }
    }

    private static void DrawCircle(Frame image, float cx, float cy, float radius, RadarColor color)
    {
        float r2 = radius * radius;
        int x0 = Math.Max(0, (int)MathF.Floor(cx - radius - 1));
        int x1 = Math.Min(image.Width - 1, (int)MathF.Ceiling(cx + radius + 1));
        int y0 = Math.Max(0, (int)MathF.Floor(cy - radius - 1));
        int y1 = Math.Min(image.Height - 1, (int)MathF.Ceiling(cy + radius + 1));
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                float dx = x + 0.5f - cx, dy = y + 0.5f - cy;
                if (dx * dx + dy * dy <= r2) RadarViewRenderer.SetPixel(image, x, y, color);
            }
    }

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
            for (int x = x0; x <= x1; x++) RadarViewRenderer.SetPixel(image, x, y, color);
    }

    private static void Border(Frame image, int left, int top, int right, int bottom, RadarColor color)
    {
        FillRect(image, left, top, right, top, color);
        FillRect(image, left, bottom, right, bottom, color);
        FillRect(image, left, top, left, bottom, color);
        FillRect(image, right, top, right, bottom, color);
    }
}
