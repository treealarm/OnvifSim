using System.Numerics;
using OnvifSim.World;

namespace OnvifSim.Geometry;

// A low-poly aircraft facing north (-Z), its base centre on y = 0, fitted to the model's Width (across),
// Height (up) and Length (nose to tail). A fixed-wing aircraft has a fuselage, wings, tail and a
// propeller; a quadcopter has a body on crossed arms with a rotor disc at each end. The same mesh is
// drawn in the camera pictures and, through the editor API, in the browser.
public static class AircraftMesh
{
    private static readonly Vector3 Dark = ColorUtil.Rgb(48, 52, 58);
    private static readonly Vector3 Glass = ColorUtil.Rgb(32, 42, 52);
    private static readonly Vector3 Rotor = ColorUtil.Rgb(126, 130, 136);

    public static Mesh Build(AircraftModel aircraft)
    {
        var body = ColorUtil.Parse(aircraft.Color,
            aircraft.Kind == AircraftKind.Quadcopter ? ColorUtil.Rgb(70, 74, 82) : ColorUtil.Rgb(232, 235, 240));
        var trim = aircraft.Kind == AircraftKind.Quadcopter ? ColorUtil.Rgb(240, 140, 30) : ColorUtil.Rgb(196, 52, 44);
        return aircraft.Kind == AircraftKind.Quadcopter
            ? Quadcopter(aircraft.Width, aircraft.Height, aircraft.Length, body, trim)
            : FixedWing(aircraft.Width, aircraft.Height, aircraft.Length, body, trim);
    }

    private static Mesh FixedWing(float width, float height, float length, Vector3 body, Vector3 trim)
    {
        var m = new Mesh();
        float w = width, h = height, l = length;

        // Fuselage: a narrow body down the middle, its bottom a little above the base.
        Primitives.Box(m, MathF.Max(0.06f * w, 0.08f * l), 0.3f * h, 0.9f * l, body, 0.12f * h);
        // Wings across the body a little ahead of its middle.
        Primitives.Box(m, w, 0.055f * h, 0.24f * l, trim, 0.34f * h);
        // Tailplane and fin at the back.
        Primitives.Box(m, 0.36f * w, 0.045f * h, 0.12f * l, trim, 0.36f * h);
        var fin = new Mesh();
        Primitives.Box(fin, MathF.Max(0.025f * l, 0.03f * w), 0.42f * h, 0.14f * l, trim, 0.38f * h);
        m.Append(fin, Matrix4x4.CreateTranslation(0, 0, 0.38f * l));
        // Cockpit glazing near the nose.
        var cockpit = new Mesh();
        Primitives.Box(cockpit, 0.1f * w, 0.1f * h, 0.14f * l, Glass, 0.44f * h);
        m.Append(cockpit, Matrix4x4.CreateTranslation(0, 0, -0.2f * l));
        // The propeller at the nose: a thin vertical two-blade bar.
        var propeller = new Mesh();
        Primitives.Box(propeller, 0.02f * l, 0.34f * h, 0.02f * l, Dark, 0.1f * h);
        m.Append(propeller, Matrix4x4.CreateTranslation(0, 0, -0.5f * l - 0.01f * l));
        return m;
    }

    private static Mesh Quadcopter(float width, float height, float length, Vector3 body, Vector3 trim)
    {
        var m = new Mesh();
        float w = width, h = height, l = length;
        float rotorRadius = 0.16f * MathF.Min(w, l);
        float reachX = w / 2 - rotorRadius, reachZ = l / 2 - rotorRadius;

        // The body, with a coloured nose so the way it faces can be told.
        Primitives.Box(m, 0.3f * w, 0.35f * h, 0.32f * l, body, 0.05f * h);
        var nose = new Mesh();
        Primitives.Box(nose, 0.16f * w, 0.16f * h, 0.08f * l, trim, 0.16f * h);
        m.Append(nose, Matrix4x4.CreateTranslation(0, 0, -0.2f * l));

        float armWidth = MathF.Max(0.03f * MathF.Min(w, l), 0.04f * h);
        float armBottom = 0.28f * h;
        foreach (var (sx, sz) in new[] { (-1f, -1f), (1f, -1f), (-1f, 1f), (1f, 1f) })
        {
            float rx = sx * reachX, rz = sz * reachZ;
            float armLength = MathF.Sqrt(rx * rx + rz * rz);
            // A box lies along local Z; turning it about Y points it from the body to the rotor.
            var arm = new Mesh();
            Primitives.Box(arm, armWidth, 0.07f * h, armLength, Dark, armBottom);
            float turn = MathF.Atan2(rx, rz);
            m.Append(arm, Matrix4x4.CreateRotationY(turn) * Matrix4x4.CreateTranslation(rx / 2, 0, rz / 2));

            var disc = new Mesh();
            Primitives.Frustum(disc, rotorRadius, rotorRadius, 0.05f * h, 12, Rotor);
            m.Append(disc, Matrix4x4.CreateTranslation(rx, 0.62f * h, rz));
            var hub = new Mesh();
            Primitives.Box(hub, armWidth * 1.4f, 0.14f * h, armWidth * 1.4f, trim, 0.56f * h);
            m.Append(hub, Matrix4x4.CreateTranslation(rx, 0, rz));
        }
        return m;
    }
}
