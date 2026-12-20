namespace OnvifSim.GroundTruth;

// An object that left the world: its world UUID and the integer ObjectId the world's target registry
// gave it.
public sealed record GroundTruthDeletion(string Uuid, int ObjectId);

// The world's ground truth at one instant: the objects present then and the deletions since the
// previous frame the radar reports.
public sealed record GroundTruthFrame(
    DateTimeOffset UtcTime,
    IReadOnlyList<GroundTruthObject> Objects)
{
    public IReadOnlyList<GroundTruthDeletion> Deleted { get; init; } = [];
}
