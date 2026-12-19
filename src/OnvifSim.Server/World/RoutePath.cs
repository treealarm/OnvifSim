namespace OnvifSim.World;

// A route expanded into the points in travel order for one full round, and the distance along them.
// Shared by RouteMotion and AircraftMotion so loop and reverse mean the same for both. Ground routes
// pass Y = 0, making their length the horizontal distance.
internal sealed class RoutePath
{
    public IReadOnlyList<Vec3> Points { get; }
    private readonly double[] _cumulative;

    public double Length => _cumulative.Length == 0 ? 0 : _cumulative[^1];
    public int SegmentCount => Math.Max(0, Points.Count - 1);

    public RoutePath(IReadOnlyList<Vec3> route, RouteReturn returnMode)
    {
        if (route.Count < 2)
            Points = [.. route];
        else
            Points = returnMode == RouteReturn.Loop
                ? [.. route, route[0]]
                : [.. route, .. Enumerable.Reverse(route).Skip(1)];
        _cumulative = new double[Points.Count];
        for (int i = 1; i < Points.Count; i++)
            _cumulative[i] = _cumulative[i - 1] + Distance(Points[i - 1], Points[i]);
    }

    public static double Distance(Vec3 a, Vec3 b)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y, dz = b.Z - a.Z;
        return Math.Sqrt(dx * (double)dx + dy * (double)dy + dz * (double)dz);
    }

    // The segment at a distance along the route and the fraction of its length covered.
    public (int Index, float T) Locate(double along)
    {
        for (int i = 1; i < Points.Count; i++)
        {
            double segment = _cumulative[i] - _cumulative[i - 1];
            if (along > segment)
            {
                along -= segment;
                continue;
            }
            float t = segment == 0 ? 0 : (float)(along / segment);
            return (i - 1, t);
        }
        return (Math.Max(0, Points.Count - 2), 0);
    }
}
