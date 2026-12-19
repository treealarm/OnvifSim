namespace OnvifSim.GroundTruth;

// An object that left the world since the previous frame: its world UUID and the integer ObjectId the
// radar session had given it. RadarSession fills these; the provider reports only the current set.
public sealed record GroundTruthDeletion(string Uuid, int ObjectId);

// The world's ground truth at one instant: the objects present then and, once RadarSession has
// assigned ObjectIds, the deletions since the previous frame.
public sealed record GroundTruthFrame(
    DateTimeOffset UtcTime,
    IReadOnlyList<GroundTruthObject> Objects)
{
    public IReadOnlyList<GroundTruthDeletion> Deleted { get; init; } = [];
}
