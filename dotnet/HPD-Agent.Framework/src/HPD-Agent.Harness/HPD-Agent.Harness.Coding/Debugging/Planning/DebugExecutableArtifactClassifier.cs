using System.Text.RegularExpressions;

namespace HPD.Agent.ToolHarness.Coding.Debugging;

internal enum DebugExecutableArtifactKind
{
    Unassociated,
    Application,
    Test
}

internal sealed record DebugExecutableArtifactClassification(
    DebugExecutableArtifactKind Kind,
    string? ProjectPath = null);

internal interface IDebugExecutableArtifactClassifier
{
    ValueTask<DebugExecutableArtifactClassification> ClassifyAsync(
        DebugExecutionPlanningContext context,
        CancellationToken cancellationToken);
}

/// <summary>
/// Associates a managed artifact only when its canonical path exactly matches evaluated project output.
/// </summary>
internal sealed partial class DotNetDebugExecutableArtifactClassifier(
    IDotNetDebugProjectEvaluator evaluator) : IDebugExecutableArtifactClassifier
{
    public async ValueTask<DebugExecutableArtifactClassification> ClassifyAsync(
        DebugExecutionPlanningContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var directCandidates = context.Evidence.MatchedPaths
            .Where(DotNetDebugProjectEvaluator.IsProject)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        var candidates = directCandidates.Length > 0
            ? directCandidates
            : await DotNetProjectSelection.CandidatesAsync(
                context,
                cancellationToken).ConfigureAwait(false);
        if (candidates.Count == 0)
            return new(DebugExecutableArtifactKind.Unassociated);
        var process = context.Runtime.ProcessExecution ??
            throw new InvalidOperationException(
                "Executable artifact classification requires process execution.");
        var matches = new List<DotNetDebugProjectEvaluation>();
        foreach (var project in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Only the folders of its output say how it was built: those above the project may have any name.
            var output = Path.GetRelativePath(Path.GetDirectoryName(project)!, context.CanonicalTargetPath);
            var evaluation = await evaluator.EvaluateAsync(new()
            {
                CanonicalProjectPath = project,
                Configuration = InferConfiguration(output),
                TargetFramework = InferTargetFramework(output),
                ProcessExecution = process,
                ProcessSandbox = context.Runtime.ProcessSandbox,
                RuntimeWorkspace = context.RuntimeWorkspace,
            }, cancellationToken).ConfigureAwait(false);
            if (SamePath(context.CanonicalTargetPath, evaluation.TargetPath) ||
                evaluation.AppHostPath is not null &&
                SamePath(context.CanonicalTargetPath, evaluation.AppHostPath))
                matches.Add(evaluation);
        }

        if (matches.Count == 0)
            return new(DebugExecutableArtifactKind.Unassociated);
        if (matches.Count > 1)
            throw new DebugStartPlanningException(
                "debug_artifact_project_ambiguous",
                "Multiple evaluated projects produce the requested executable artifact.");
        var match = matches[0];
        return new(
            match.ProjectKind == DotNetDebugProjectKind.Test
                ? DebugExecutableArtifactKind.Test
                : match.ProjectKind == DotNetDebugProjectKind.Application
                    ? DebugExecutableArtifactKind.Application
                    : DebugExecutableArtifactKind.Unassociated,
            match.ProjectPath);
    }

    private static string InferConfiguration(string artifact)
    {
        var segments = Segments(artifact);
        return segments.FirstOrDefault(segment =>
                   segment.Equals("Release", StringComparison.OrdinalIgnoreCase))
               ?? "Debug";
    }

    private static string? InferTargetFramework(string artifact)
        => Segments(artifact).LastOrDefault(static segment => TargetFrameworkName().IsMatch(segment));

    /// <summary>Such as net10.0, net10.0-windows, net48, netcoreapp3.1.</summary>
    [GeneratedRegex(@"^net(coreapp|standard)?\d+(\.\d+)*(-[a-z]+[\d.]*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TargetFrameworkName();

    private static IReadOnlyList<string> Segments(string path)
        => path.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

    private static bool SamePath(string left, string right)
        => string.Equals(
            Path.GetFullPath(left),
            Path.GetFullPath(right),
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);
}
