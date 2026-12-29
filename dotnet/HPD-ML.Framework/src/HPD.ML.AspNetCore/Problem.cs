namespace HPD.ML.AspNetCore;

/// <summary>Why a request is refused, with the status that says so.</summary>
internal sealed class Problem(int status, string detail, IReadOnlyList<string>? errors = null) : Exception(detail)
{
    public int Status => status;
    public IReadOnlyList<string>? Errors => errors;
}
