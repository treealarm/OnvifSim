namespace OnvifSim.World;

// Where a walker is on the ground, which way they face (degrees clockwise from north), how far
// through a stride they are (0..1: a full cycle of both legs) and whether they are actually moving.
public readonly record struct WalkerPose(float X, float Z, float Heading, float StridePhase, bool Moving);

// Where something travelling a route is at a moment, how far it has travelled since the clock began
// and whether it is moving at all. Walkers use the distance for their stride; vehicles only need the
// place and the heading.
public readonly record struct RoutePose(float X, float Z, float Heading, double Walked, bool Moving);

// A route walked at a steady pace from the start of the clock, so the same moment always gives the same
// place, wherever it is asked. A single point stands still; a loop comes back to the start, a reverse
// route goes back the same way. Walkers and vehicles share it, so both move by one rule.
public static class RouteMotion
{
    public static RoutePose PoseAt(IReadOnlyList<GroundPoint> route, float speed, RouteReturn returnMode, DateTimeOffset time)
    {
        var path = new RoutePath([.. route.Select(p => new Vec3(p.X, 0, p.Z))], returnMode);
        double length = path.Length;
        if (length == 0 || speed <= 0) return Standing(route);

        double walked = time.ToUnixTimeMilliseconds() / 1000.0 * speed;
        double along = walked % length;
        var (index, t) = path.Locate(along);
        var from = path.Points[index];
        var to = path.Points[index + 1];
        return new RoutePose(from.X + (to.X - from.X) * t, from.Z + (to.Z - from.Z) * t,
            HeadingOf(from.X, from.Z, to.X, to.Z), walked, Moving: true);
    }

    // At the first point, facing the second if there is one.
    private static RoutePose Standing(IReadOnlyList<GroundPoint> route)
    {
        if (route.Count == 0) return default;
        float heading = route.Count > 1 ? HeadingOf(route[0].X, route[0].Z, route[1].X, route[1].Z) : 0;
        return new RoutePose(route[0].X, route[0].Z, heading, 0, Moving: false);
    }

    // North is -Z, east +X.
    private static float HeadingOf(float fromX, float fromZ, float toX, float toZ) =>
        MathF.Atan2(toX - fromX, -(toZ - fromZ)) * 180 / MathF.PI;
}

// A walker's place at a moment: the route walked at a steady pace, plus which part of a stride they are
// in. Ground covered by one full stride (a step of each leg).
public static class WalkerMotion
{
    private const double StrideLength = 1.5;

    public static WalkerPose PoseAt(WalkerModel walker, DateTimeOffset time)
    {
        var pose = RouteMotion.PoseAt(walker.Route, walker.Speed, walker.Return, time);
        return new WalkerPose(pose.X, pose.Z, pose.Heading, (float)(pose.Walked / StrideLength % 1), pose.Moving);
    }
}

// A vehicle's place at a moment, by the same route rule. Its heading follows the segment it is on.
public static class VehicleMotion
{
    public static RoutePose PoseAt(VehicleModel vehicle, DateTimeOffset time) =>
        RouteMotion.PoseAt(vehicle.Route, vehicle.Speed, vehicle.Return, time);
}
