using OnvifSim.World;

namespace OnvifSim.GroundTruth;

// The world rectangle a radar map covers, in world metres (X east, Z south). It always includes the
// whole terrain, every static object with its footprint, every route point of every moving object with
// room for its marker, and the current positions as a safeguard against inconsistent data.
public readonly record struct RadarBounds(float MinX, float MaxX, float MinZ, float MaxZ)
{
    public float Width => MaxX - MinX;
    public float Depth => MaxZ - MinZ;

    public RadarBounds Union(float x, float z, float margin = 0) =>
        new(MathF.Min(MinX, x - margin), MathF.Max(MaxX, x + margin),
            MathF.Min(MinZ, z - margin), MathF.Max(MaxZ, z + margin));

    public RadarBounds Union(RadarBounds other) =>
        new(MathF.Min(MinX, other.MinX), MathF.Max(MaxX, other.MaxX),
            MathF.Min(MinZ, other.MinZ), MathF.Max(MaxZ, other.MaxZ));

    public RadarBounds Expand(float margin) =>
        new(MinX - margin, MaxX + margin, MinZ - margin, MaxZ + margin);
}

// Computes the map bounds from the world model alone. The routes give every position a moving object
// can reach, so ordinary movement never changes the bounds; a new static object, an edited route or a
// changed device expands them before the next frame. Bounds are only recomputed when the world changes,
// never from a frame, so a map does not breathe with the motion of its targets.
public static class RadarMapBounds
{
    public static RadarBounds For(WorldModel world, IEnumerable<GroundTruthObject>? current = null)
    {
        float half = world.Terrain.Size / 2;
        var bounds = new RadarBounds(-half, half, -half, half);

        foreach (var obj in world.Objects)
            bounds = IncludeStaticObject(bounds, obj);
        foreach (var road in world.Roads)
            bounds = IncludeRoad(bounds, road);
        foreach (var lamp in world.Lamps)
            bounds = bounds.Union(lamp.Position.X, lamp.Position.Z);

        foreach (var walker in world.Walkers)
        {
            var dims = Geometry.PersonMesh.Dimensions(walker.Height);
            float radius = FootprintRadius(dims.X, dims.Z);
            foreach (var point in walker.Route) bounds = bounds.Union(point.X, point.Z, radius);
        }
        foreach (var vehicle in world.Vehicles)
        {
            float radius = FootprintRadius(vehicle.Width, vehicle.Length);
            foreach (var point in vehicle.Route) bounds = bounds.Union(point.X, point.Z, radius);
        }
        foreach (var aircraft in world.Aircraft)
        {
            float radius = FootprintRadius(aircraft.Width, aircraft.Length);
            foreach (var point in aircraft.Route) bounds = bounds.Union(point.X, point.Z, radius);
        }
        return current is null ? bounds : IncludeCurrent(bounds, current);
    }

    // Expands bounds so the given objects at their current positions, including their whole markers,
    // fit. Union never shrinks: a session keeps the result until the world itself changes.
    public static RadarBounds IncludeCurrent(RadarBounds bounds, IEnumerable<GroundTruthObject> objects)
    {
        foreach (var obj in objects)
        {
            float radius = FootprintRadius(obj.Dimensions.X, obj.Dimensions.Z);
            bounds = bounds.Union(obj.Position.X, obj.Position.Z, radius);
        }
        return bounds;
    }

    private static RadarBounds IncludeRoad(RadarBounds bounds, RoadModel road)
    {
        float margin = road.Width / 2;
        foreach (var point in road.Points) bounds = bounds.Union(point.X, point.Z, margin);
        return bounds;
    }

    private static RadarBounds IncludeStaticObject(RadarBounds bounds, WorldObject obj)
    {
        if (obj.Points is { Count: > 0 } points)
        {
            foreach (var point in points)
            {
                var (x, z) = RotateAndTranslate(point.X, point.Z, obj);
                bounds = bounds.Union(x, z);
            }
            if (obj.Holes is { Count: > 0 } holes)
                foreach (var hole in holes)
                    foreach (var point in hole)
                    {
                        var (x, z) = RotateAndTranslate(point.X, point.Z, obj);
                        bounds = bounds.Union(x, z);
                    }
            return bounds;
        }
        float halfX = obj.Scale.X / 2, halfZ = obj.Scale.Z / 2;
        foreach (var (x, z) in new[] { (-halfX, -halfZ), (halfX, -halfZ), (halfX, halfZ), (-halfX, halfZ) })
        {
            var (wx, wz) = RotateAndTranslate(x, z, obj);
            bounds = bounds.Union(wx, wz);
        }
        return bounds;
    }

    private static (float X, float Z) RotateAndTranslate(float localX, float localZ, WorldObject obj)
    {
        float radians = obj.RotationY * MathF.PI / 180;
        float cos = MathF.Cos(radians), sin = MathF.Sin(radians);
        // WorldModel.RotationY is clockwise seen from above: north (-Z) turns to east (+X).
        return (obj.Position.X + localX * cos - localZ * sin, obj.Position.Z + localX * sin + localZ * cos);
    }

    private static float FootprintRadius(float width, float length) =>
        MathF.Sqrt(width * width + length * length) / 2;
}
