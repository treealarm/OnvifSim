using System.Reflection;

namespace OnvifSim;

// What the About box shows: the release version, the commit the build came from and when it was built.
// The SDK writes the commit after '+' of the informational version; the build date is stamped into the
// assembly by the WriteBuildDate target in OnvifSim.Server.csproj.
public static class BuildInfo
{
    private const string BuildDateKey = "OnvifSim.BuildDate";

    private static readonly string Informational =
        typeof(BuildInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0";

    // "0.1.0": the informational version without the "+<commit>" suffix the SDK appends.
    public static string Version { get; } = Informational.Split('+')[0];

    // The full commit hash; empty when the build had no source revision (for example, outside a checkout).
    public static string Revision { get; } = RevisionOf(Informational);

    // ISO 8601 UTC, or empty when the build did not stamp a date.
    public static string BuiltAt { get; } =
        typeof(BuildInfo).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == BuildDateKey)?.Value ?? "";

    private static string RevisionOf(string informational)
    {
        int plus = informational.IndexOf('+');
        return plus < 0 ? "" : informational[(plus + 1)..];
    }
}
