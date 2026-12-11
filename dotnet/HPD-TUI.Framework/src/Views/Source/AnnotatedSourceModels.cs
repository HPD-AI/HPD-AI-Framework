namespace HPD.TUI.Views;

/// <summary>Excerpts of one file to show in an <see cref="AnnotatedSourceView"/>.</summary>
public sealed record AnnotatedSourceDocument(
    string? DisplayPath,
    string? Language,
    IReadOnlyList<AnnotatedSourceHunk> Hunks,
    bool Truncated = false,
    string? TruncationReason = null);

public sealed record AnnotatedSourceHunk(
    IReadOnlyList<AnnotatedSourceLine> Lines);

public sealed record AnnotatedSourceLine(
    int LineNumber,
    string Text,
    IReadOnlyList<SourceAnnotation> Annotations,
    string? TrailingText = null,
    SourceLineEmphasis Emphasis = SourceLineEmphasis.None);

public sealed record SourceAnnotation(
    string Marker,
    SourceAnnotationTone Tone,
    string? Description = null);

public enum SourceAnnotationTone
{
    Neutral,
    Added,
    Removed,
    Information,
    Success,
    Warning,
    Error,
    Current
}

public enum SourceLineEmphasis
{
    None,
    Subtle,
    Added,
    Removed,
    Warning,
    Error,
    Current
}
