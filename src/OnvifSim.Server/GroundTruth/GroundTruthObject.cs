using System.Numerics;
using OnvifSim.Rendering;
using OnvifSim.World;

namespace OnvifSim.GroundTruth;

// What an object is, as the radar reports it. More kinds (aircraft) arrive in M7.
public enum GroundTruthClass { Person, Vehicle }

// Body orientation in degrees: yaw clockwise from world -Z (north), pitch up from the horizon, roll
// clockwise seen from behind. The same convention and order as Rendering.Orientation.FromAngles. In
// the MVP only yaw is filled; pitch and roll are zero.
public readonly record struct Orientation3D(float Yaw, float Pitch, float Roll)
{
    // The same orientation as the renderer's and a camera's frame.
    public Orientation ToOrientation() => Orientation.FromAngles(Yaw, Pitch, Roll);

    // The inverse of ToOrientation: yaw and pitch from forward, roll from right against the level frame.
    public static Orientation3D FromOrientation(Orientation orientation)
    {
        var forward = orientation.Forward;
        float yaw = MathF.Atan2(forward.X, -forward.Z) * 180 / MathF.PI;
        float pitch = MathF.Asin(Math.Clamp(forward.Y, -1, 1)) * 180 / MathF.PI;
        var level = Orientation.FromAngles(yaw, pitch, 0);
        float roll = MathF.Atan2(-Vector3.Dot(orientation.Right, level.Up), Vector3.Dot(orientation.Right, level.Right))
            * 180 / MathF.PI;
        return new Orientation3D(yaw, pitch, roll);
    }
}

// Direction of travel in the radar's fixed device frame: yaw 0° is right of the device (east), 90° is
// ahead (north), in [-180°, 180°]. Aircraft add pitch in M7.
public readonly record struct GroundTruthDirection(float Yaw)
{
    // From a velocity vector, or null when it has no horizontal component to point anywhere. The
    // heading is degrees clockwise from north (-Z), as RouteMotion computes it.
    public static GroundTruthDirection? FromVelocity(Vec3 velocity)
    {
        if (velocity.X == 0 && velocity.Z == 0) return null;
        float heading = MathF.Atan2(velocity.X, -velocity.Z) * 180 / MathF.PI;
        float yaw = 90 - heading;
        if (yaw > 180) yaw -= 360;
        else if (yaw < -180) yaw += 360;
        return new GroundTruthDirection(yaw);
    }
}

// One object's ground-truth state at a moment. Position is the centre of the base (on the ground for
// ground objects, absolute for aircraft in M7), Velocity the vector the base moves with, Orientation
// the body's, and Dimensions width, height and length/depth in metres.
public sealed record GroundTruthObject(
    string Id,
    GroundTruthClass Class,
    Vec3 Position,
    Vec3 Velocity,
    Orientation3D Orientation,
    Vec3 Dimensions,
    GeoPosition Geo)
{
    // The length of the velocity vector: horizontal for ground objects, since their Velocity.Y is zero.
    public float Speed => MathF.Sqrt(Velocity.X * Velocity.X + Velocity.Y * Velocity.Y + Velocity.Z * Velocity.Z);

    // The direction of travel, or null when the object stands still. It comes from Velocity, never from
    // Orientation: an aircraft flying sideways can have the two differ (M7).
    public GroundTruthDirection? Direction => GroundTruthDirection.FromVelocity(Velocity);
}
