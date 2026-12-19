using OnvifSim.Geometry;
using OnvifSim.World;

namespace OnvifSim.GroundTruth;

// The radar's ground truth: everywhere every person and car in the world is at one moment, whatever
// the cameras see and whatever Detectable says. A pure function of the world and the clock, with no
// subscriptions or caches; registered as a singleton so several radars can share it.
public sealed class GroundTruthProvider
{
    public GroundTruthFrame Capture(WorldModel world, DateTimeOffset now)
    {
        var terrain = new Terrain(world.Terrain);
        var objects = new List<GroundTruthObject>(world.Walkers.Count + world.Vehicles.Count);
        foreach (var walker in world.Walkers)
            objects.Add(CaptureWalker(walker, terrain, world, now));
        foreach (var vehicle in world.Vehicles)
            objects.Add(CaptureVehicle(vehicle, terrain, world, now));
        return new GroundTruthFrame(now, objects);
    }

    private static GroundTruthObject CaptureWalker(WalkerModel walker, Terrain terrain, WorldModel world, DateTimeOffset now)
    {
        var pose = WalkerMotion.PoseAt(walker, now);
        var position = new Vec3(pose.X, terrain.HeightAt(pose.X, pose.Z), pose.Z);
        return new GroundTruthObject(
            walker.Id,
            GroundTruthClass.Person,
            position,
            VelocityOf(pose.Heading, walker.Speed, pose.Moving),
            new Orientation3D(pose.Heading, 0, 0),
            PersonMesh.Dimensions(walker.Height),
            WorldGeo.ToGeo(world, position));
    }

    private static GroundTruthObject CaptureVehicle(VehicleModel vehicle, Terrain terrain, WorldModel world, DateTimeOffset now)
    {
        var pose = VehicleMotion.PoseAt(vehicle, now);
        var position = new Vec3(pose.X, terrain.HeightAt(pose.X, pose.Z), pose.Z);
        return new GroundTruthObject(
            vehicle.Id,
            GroundTruthClass.Vehicle,
            position,
            VelocityOf(pose.Heading, vehicle.Speed, pose.Moving),
            new Orientation3D(pose.Heading, 0, 0),
            new Vec3(vehicle.Width, vehicle.Height, vehicle.Length),
            WorldGeo.ToGeo(world, position));
    }

    // Heading is degrees clockwise from north (-Z), so north is (0, -1) and east is (+1, 0).
    private static Vec3 VelocityOf(float heading, float speed, bool moving)
    {
        if (!moving) return default;
        float radians = heading * MathF.PI / 180;
        return new Vec3(MathF.Sin(radians) * speed, 0, -MathF.Cos(radians) * speed);
    }
}
