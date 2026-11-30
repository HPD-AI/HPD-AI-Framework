#nullable enable

namespace HPD.Media.LiveKit.Tests;

/// <summary>Paths of the checked-in contracts and generated code.</summary>
internal static class RepositoryPaths
{
    public static readonly string RealtimeMedia = FindRealtimeMedia();

    public static readonly string Contracts = Path.Combine(RealtimeMedia, "contracts", "livekit");

    public static readonly string Vectors = Path.Combine(Contracts, "vectors");

    public static readonly string GeneratedRuntime = Path.Combine(RealtimeMedia, "src", "HPD-Media.LiveKit", "Protocol", "Generated");

    public static readonly string GeneratedTests = Path.Combine(RealtimeMedia, "..", "..", "test", "HPD-RealtimeMedia", "HPD.Media.LiveKit.Tests", "Generated");

    private static string FindRealtimeMedia()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            string candidate = Path.Combine(current.FullName, "dotnet", "shared", "src", "HPD-RealtimeMedia");
            if (Directory.Exists(Path.Combine(candidate, "contracts", "livekit")))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate dotnet/shared/src/HPD-RealtimeMedia with contracts/livekit.");
    }
}
