using OnvifSim.Geometry;
using OnvifSim.World;

namespace OnvifSim.GroundTruth;

// The radar's ground truth: everywhere every person, car and aircraft in the world is at one moment,
// whatever the cameras see and whatever Detectable says. A pure function of the world and the clock,
// with no subscriptions or caches; registered as a singleton so several radars can share it.
public sealed class GroundTruthProvider
{
    public GroundTruthFrame Capture(WorldModel world, DateTimeOffset now)
    {
        var terrain = new Terrain(world.Terrain);
        var objects = new List<GroundTruthObject>(world.Walkers.Count + world.Vehicles.Count + world.Aircraft.Count);
        foreach (var walker in world.Walkers)
            objects.Add(CaptureWalker(walker, terrain, world, now));
        foreach (var vehicle in world.Vehicles)
            objects.Add(CaptureVehicle(vehicle, terrain, world, now));
        foreach (var aircraft in world.Aircraft)
            objects.Add(CaptureAircraft(aircraft, terrain, world, now));
        return new GroundTruthFrame(now, objects);
    }

    private static GroundTruthObject CaptureWalker(WalkerModel walker, Terrain terrain, WorldModel world, DateTimeOffset now)
    {
        var pose = WalkerMotion.PoseAt(walker, now);
        var position = new Vec3(pose.X, terrain.HeightAt(pose.X, pose.Z), pose.Z);
        var velocity = VelocityOf(pose.Heading, walker.Speed, pose.Moving);
        return new GroundTruthObject(
            walker.Id,
            GroundTruthClass.Person,
            position,
            velocity,
            new Orientation3D(pose.Heading, 0, 0),
            PersonMesh.Dimensions(walker.Height),
            WorldGeo.ToGeo(world, position))
        {
            TrueHeading = WorldGeo.TrueHeading(world, pose.Heading),
            CourseOverGround = WorldGeo.TrueCourse(world.Geo, velocity),
            HeightAboveGround = HeightAboveGround(position, terrain),
        };
    }

    private static GroundTruthObject CaptureVehicle(VehicleModel vehicle, Terrain terrain, WorldModel world, DateTimeOffset now)
    {
        var pose = VehicleMotion.PoseAt(vehicle, now);
        var position = new Vec3(pose.X, terrain.HeightAt(pose.X, pose.Z), pose.Z);
        var velocity = VelocityOf(pose.Heading, vehicle.Speed, pose.Moving);
        return new GroundTruthObject(
            vehicle.Id,
            GroundTruthClass.Vehicle,
            position,
            velocity,
            new Orientation3D(pose.Heading, 0, 0),
            new Vec3(vehicle.Width, vehicle.Height, vehicle.Length),
            WorldGeo.ToGeo(world, position))
        {
            TrueHeading = WorldGeo.TrueHeading(world, pose.Heading),
            CourseOverGround = WorldGeo.TrueCourse(world.Geo, velocity),
            HeightAboveGround = HeightAboveGround(position, terrain),
        };
    }

    private static GroundTruthObject CaptureAircraft(AircraftModel aircraft, Terrain terrain, WorldModel world, DateTimeOffset now)
    {
        var pose = AircraftMotion.PoseAt(aircraft, now);
        var cls = aircraft.Kind == AircraftKind.Quadcopter ? GroundTruthClass.Drone : GroundTruthClass.Aircraft;
        return new GroundTruthObject(
            aircraft.Id,
            cls,
            pose.Position,
            pose.Velocity,
            new Orientation3D(pose.Yaw, pose.Pitch, pose.Roll),
            new Vec3(aircraft.Width, aircraft.Height, aircraft.Length),
            WorldGeo.ToGeo(world, pose.Position))
        {
            TrueHeading = WorldGeo.TrueHeading(world, pose.Yaw),
            CourseOverGround = WorldGeo.TrueCourse(world.Geo, pose.Velocity),
            HeightAboveGround = HeightAboveGround(pose.Position, terrain),
        };
    }

    private static float HeightAboveGround(Vec3 position, Terrain terrain) =>
        position.Y - terrain.HeightAt(position.X, position.Z);

    // Heading is degrees clockwise from north (-Z), so north is (0, -1) and east is (+1, 0).
    private static Vec3 VelocityOf(float heading, float speed, bool moving)
    {
        if (!moving) return default;
        float radians = heading * MathF.PI / 180;
        return new Vec3(MathF.Sin(radians) * speed, 0, -MathF.Cos(radians) * speed);
    }
}
