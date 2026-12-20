using System.Numerics;
using OnvifSim.Rendering;
using OnvifSim.World;

namespace OnvifSim.GroundTruth;

// What an object is, as the radar and the camera report it: a person, a vehicle, a fixed-wing aircraft
// or a quadcopter. The names match between the radar and the camera.
public enum GroundTruthClass { Person, Vehicle, Aircraft, Drone }

// Body orientation in degrees: yaw clockwise from world -Z (north), pitch up from the horizon, roll
// clockwise seen from behind. The same convention and order as Rendering.Orientation.FromAngles.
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
// ahead (north), in [-180°, 180°]; aircraft also report pitch (positive climbing). A component is
// absent when it has nothing to point along: a ground object has only yaw, an aircraft climbing
// straight up has only pitch, and a resting object has no direction at all.
public readonly record struct GroundTruthDirection(float? Yaw, float? Pitch)
{
    // From a velocity vector; a ground object reports only yaw, an aircraft both yaw and pitch.
    public static GroundTruthDirection? FromVelocity(Vec3 velocity, bool airborne = false)
    {
        float speed = MathF.Sqrt(velocity.X * velocity.X + velocity.Y * velocity.Y + velocity.Z * velocity.Z);
        if (speed <= 0) return null;
        float horizontal = MathF.Sqrt(velocity.X * velocity.X + velocity.Z * velocity.Z);
        float? yaw = null;
        if (horizontal > 1e-5f * speed)
        {
            float heading = MathF.Atan2(velocity.X, -velocity.Z) * 180 / MathF.PI;
            float value = 90 - heading;
            if (value > 180) value -= 360;
            else if (value < -180) value += 360;
            yaw = value;
        }
        if (!airborne)
            return yaw is null ? null : new GroundTruthDirection(yaw, null);
        float pitch = MathF.Asin(Math.Clamp(velocity.Y / speed, -1f, 1f)) * 180 / MathF.PI;
        return new GroundTruthDirection(yaw, pitch);
    }
}

// One object's ground-truth state at a moment. Position is the centre of the base (on the ground for
// ground objects, absolute world metres for aircraft), Velocity the vector the base moves with,
// Orientation the body's, and Dimensions width, height and length/depth in metres. TrueHeading is the
// body's true azimuth on the Earth (degrees clockwise from true north, including the world anchor's
// north offset), CourseOverGround the true azimuth of horizontal travel (null when there is none),
// HeightAboveGround the base's height over the terrain under it and VerticalSpeed the vertical part
// of Velocity.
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

    public bool Airborne => Class is GroundTruthClass.Aircraft or GroundTruthClass.Drone;

    // The direction of travel, or null when the object stands still. It comes from Velocity, never from
    // Orientation: an aircraft flying sideways can have the two differ.
    public GroundTruthDirection? Direction => GroundTruthDirection.FromVelocity(Velocity, Airborne);

    // True azimuth of the body's forward axis, degrees clockwise from true north. Without a world geo
    // offset this equals Orientation.Yaw.
    public float TrueHeading { get; init; } = Orientation.Yaw;

    // True azimuth of the horizontal velocity, degrees clockwise from true north; null when the object
    // has no horizontal motion.
    public float? CourseOverGround { get; init; }

    // Height of the base above the terrain directly beneath it, metres. A ground object sits at zero.
    public float HeightAboveGround { get; init; }

    // Vertical component of the velocity vector, metres per second.
    public float VerticalSpeed => Velocity.Y;
}
