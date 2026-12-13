namespace HPD.Agent.ToolGraph;

/// <summary>
/// A plan-checking problem with a stable code (<c>invalid_path</c>, <c>invalid_reference</c>,
/// <c>unknown_shape</c>, <c>type_mismatch</c>) and a message written for the model.
/// </summary>
/// <param name="Code">The stable error code.</param>
/// <param name="Message">The explanation.</param>
/// <param name="Expected">The type the value was expected to have, when the issue is a type mismatch.</param>
internal sealed record ToolGraphIssue(string Code, string Message, string? Expected = null)
{
    internal const string InvalidPath = "invalid_path";
    internal const string InvalidReference = "invalid_reference";
    internal const string UnknownShape = "unknown_shape";
    internal const string TypeMismatch = "type_mismatch";
}
