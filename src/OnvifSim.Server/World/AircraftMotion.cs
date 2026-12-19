namespace OnvifSim.World;

// Where an aircraft is at a moment: its base centre in world metres (Y is absolute altitude), its
// velocity, and the body orientation as angles (yaw clockwise from north, pitch up, roll clockwise
// seen from behind) — the same convention as Rendering.Orientation.FromAngles.
public readonly record struct AircraftPose(
    Vec3 Position, Vec3 Velocity, float Speed, float Yaw, float Pitch, float Roll, bool Moving)
{
    public OnvifSim.Rendering.Orientation Orientation =>
        OnvifSim.Rendering.Orientation.FromAngles(Yaw, Pitch, Roll);
}

// An aircraft's flight along its 3D route, deterministic by the same clock and route rule as
// WalkerMotion and VehicleMotion. A fixed-wing aircraft points along its flight path: its pitch is
// the climb angle of the segment and its roll banks into the turn towards the next segment. A
// quadcopter keeps its own body heading (Heading, or the route's when none is set) and leans into
// horizontal movement in its own frame, so a drone flying sideways faces elsewhere than it travels.
public static class AircraftMotion
{
    public const float FixedWingMaxBank = 45f;
    public const float QuadcopterMaxTilt = 30f;
    private const float HorizontalEpsilon = 1e-5f;

    public static AircraftPose PoseAt(AircraftModel aircraft, DateTimeOffset time)
    {
        var path = new RoutePath(aircraft.Route, aircraft.Return);
        if (path.Points.Count == 0) return new AircraftPose(default, default, 0, 0, 0, 0, false);
        if (path.Length == 0 || aircraft.Speed <= 0) return Standing(aircraft, path);

        var headings = Headings(path);
        double walked = time.ToUnixTimeMilliseconds() / 1000.0 * aircraft.Speed;
        double along = walked % path.Length;
        var (index, t) = path.Locate(along);
        var from = path.Points[index];
        var to = path.Points[index + 1];
        var position = new Vec3(
            from.X + (to.X - from.X) * t,
            from.Y + (to.Y - from.Y) * t,
            from.Z + (to.Z - from.Z) * t);

        float dx = to.X - from.X, dy = to.Y - from.Y, dz = to.Z - from.Z;
        double distance = RoutePath.Distance(from, to);
        var velocity = distance > 0
            ? new Vec3(
                (float)(dx / distance * aircraft.Speed),
                (float)(dy / distance * aircraft.Speed),
                (float)(dz / distance * aircraft.Speed))
            : default;
        float climbPitch = ClimbPitch(dx, dy, dz);
        float courseYaw = headings[index];
        float yaw, pitch, roll;
        if (aircraft.Kind == AircraftKind.FixedWing)
        {
            yaw = courseYaw;
            pitch = climbPitch;
            float nextYaw = path.SegmentCount > 0 ? headings[(index + 1) % path.SegmentCount] : courseYaw;
            roll = Math.Clamp(NormalizeYaw(nextYaw - courseYaw), -FixedWingMaxBank, FixedWingMaxBank);
        }
        else
        {
            yaw = aircraft.Heading ?? courseYaw;
            float horizontal = MathF.Sqrt(dx * dx + dz * dz);
            float lean = horizontal > 0 && distance > 0
                ? QuadcopterMaxTilt * horizontal / (float)distance
                : 0;
            float forwardShare = 0, rightShare = 0;
            if (horizontal > 0)
            {
                float yawRad = yaw * MathF.PI / 180;
                float fx = MathF.Sin(yawRad), fz = -MathF.Cos(yawRad);
                float rx = MathF.Cos(yawRad), rz = MathF.Sin(yawRad);
                forwardShare = (dx * fx + dz * fz) / horizontal;
                rightShare = (dx * rx + dz * rz) / horizontal;
            }
            pitch = Math.Clamp(climbPitch - lean * forwardShare, -90f, 90f);
            roll = lean * rightShare;
        }
        return new AircraftPose(position, velocity, aircraft.Speed, yaw, pitch, roll, Moving: true);
    }

    // At its first point: a fixed-wing faces the way the first segment goes, a quadcopter hovers level
    // facing its own heading (or the first segment when none is given).
    private static AircraftPose Standing(AircraftModel aircraft, RoutePath path)
    {
        var first = path.Points[0];
        float courseYaw = 0, climbPitch = 0;
        if (path.SegmentCount > 0)
        {
            var second = path.Points[1];
            float dx = second.X - first.X, dy = second.Y - first.Y, dz = second.Z - first.Z;
            if (MathF.Sqrt(dx * dx + dz * dz) > HorizontalEpsilon) courseYaw = YawOf(dx, dz);
            climbPitch = ClimbPitch(dx, dy, dz);
        }
        return aircraft.Kind == AircraftKind.FixedWing
            ? new AircraftPose(first, default, 0, courseYaw, climbPitch, 0, false)
            : new AircraftPose(first, default, 0, aircraft.Heading ?? courseYaw, 0, 0, false);
    }

    // The horizontal heading of every segment in travel order; a segment straight up or down keeps the
    // heading before it, or the first heading there is.
    private static float[] Headings(RoutePath path)
    {
        int segments = path.SegmentCount;
        var headings = new float[segments];
        var known = new bool[segments];
        for (int i = 0; i < segments; i++)
        {
            var (from, to) = (path.Points[i], path.Points[i + 1]);
            float dx = to.X - from.X, dz = to.Z - from.Z;
            if (MathF.Sqrt(dx * dx + dz * dz) > HorizontalEpsilon)
            {
                headings[i] = YawOf(dx, dz);
                known[i] = true;
            }
        }
        int first = Array.IndexOf(known, true);
        for (int i = 0; i < segments; i++)
            if (!known[i]) headings[i] = i > 0 ? headings[i - 1] : first >= 0 ? headings[first] : 0;
        return headings;
    }

    // North is -Z, east +X.
    private static float YawOf(float dx, float dz) => MathF.Atan2(dx, -dz) * 180 / MathF.PI;

    private static float ClimbPitch(float dx, float dy, float dz)
    {
        if (dx == 0 && dy == 0 && dz == 0) return 0;
        return MathF.Atan2(dy, MathF.Sqrt(dx * dx + dz * dz)) * 180 / MathF.PI;
    }

    private static float NormalizeYaw(float degrees)
    {
        degrees = (degrees + 180f) % 360f;
        if (degrees < 0) degrees += 360f;
        return degrees - 180f;
    }
}
