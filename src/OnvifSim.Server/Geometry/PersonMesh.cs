using System.Numerics;
using OnvifSim.World;

namespace OnvifSim.Geometry;

// A low-poly person of the given height facing north (-Z), feet on y = 0, caught at a point of their
// stride: legs swing from the hips and arms from the shoulders, each arm against its leg.
public static class PersonMesh
{
    private const float LegSwing = 28 * MathF.PI / 180;
    private const float ArmSwing = 22 * MathF.PI / 180;

    // Body proportions as fractions of the person's height. The mesh and the static body dimensions
    // (Dimensions) are both built from these, so the two cannot drift apart.
    private const float HipHeight = 0.48f;
    private const float ShoulderHeight = 0.8f;
    private const float TorsoOverlap = 0.02f;
    private const float TorsoWidth = 0.23f;
    private const float TorsoDepth = 0.13f;
    private const float LegOffset = 0.06f;
    private const float LegThickness = 0.075f;
    private const float LegLength = 0.47f;
    private const float ArmOffset = 0.16f;
    private const float ArmDrop = 0.01f;
    private const float ArmThickness = 0.06f;
    private const float ArmLength = 0.36f;
    private const float NeckWidth = 0.06f;
    private const float NeckHeight = 0.04f;
    private const float NeckDepth = 0.06f;
    private const float HeadRadiusX = 0.065f;
    private const float HeadRadiusY = 0.075f;
    private const float HeadRadiusZ = 0.07f;
    private const float HeadHeight = 0.915f;

    private static readonly Vector3 Skin = ColorUtil.Rgb(214, 170, 130);
    private static readonly Vector3 Shoes = ColorUtil.Rgb(40, 36, 34);

    // The static size of a standing person's body: width across the shoulders with the arms hanging at
    // the sides, depth front to back, and height. The swing of arms and legs during a stride is
    // animation and does not change it.
    public static Vec3 Dimensions(float height) => new(
        (2 * ArmOffset + ArmThickness) * height,
        height,
        MathF.Max(TorsoDepth, 2 * HeadRadiusZ) * height);

    public static Mesh Build(float height, float stridePhase, Vector3 top, Vector3 trousers)
    {
        var m = new Mesh();
        float h = height;
        float swing = MathF.Sin(stridePhase * MathF.Tau);
        float hip = HipHeight * h, shoulder = ShoulderHeight * h;

        Limb(m, new Vector3(-LegOffset * h, hip, 0), LegThickness * h, LegLength * h, swing * LegSwing, trousers, Shoes);
        Limb(m, new Vector3(LegOffset * h, hip, 0), LegThickness * h, LegLength * h, -swing * LegSwing, trousers, Shoes);
        Primitives.Box(m, TorsoWidth * h, shoulder - hip + TorsoOverlap * h, TorsoDepth * h, top, hip - TorsoOverlap * h);
        Limb(m, new Vector3(-ArmOffset * h, shoulder - ArmDrop * h, 0), ArmThickness * h, ArmLength * h, -swing * ArmSwing, top, Skin);
        Limb(m, new Vector3(ArmOffset * h, shoulder - ArmDrop * h, 0), ArmThickness * h, ArmLength * h, swing * ArmSwing, top, Skin);
        Primitives.Box(m, NeckWidth * h, NeckHeight * h, NeckDepth * h, Skin, shoulder);
        Primitives.Blob(m, new Vector3(HeadRadiusX * h, HeadRadiusY * h, HeadRadiusZ * h), new Vector3(0, HeadHeight * h, 0), 0, 0, Skin, Vector3.Zero);
        return m;
    }

    // An arm or a leg hanging from a joint, turned forward by angle (radians; positive moves the end
    // north), with its last tenth in the end colour: a hand or a shoe.
    private static void Limb(Mesh m, Vector3 joint, float thickness, float length, float angle, Vector3 color, Vector3 endColor)
    {
        var limb = new Mesh();
        Primitives.Box(limb, thickness, length * 0.9f, thickness, color, -length * 0.9f);
        Primitives.Box(limb, thickness * 1.05f, length * 0.1f, thickness * 1.3f, endColor, -length);
        m.Append(limb, Matrix4x4.CreateRotationX(angle) * Matrix4x4.CreateTranslation(joint));
    }
}
