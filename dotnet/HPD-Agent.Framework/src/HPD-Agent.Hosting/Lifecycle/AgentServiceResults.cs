namespace HPD.Agent.Hosting.Lifecycle;

public enum AgentServiceStatus
{
    Success,
    NotFound,
    Conflict,
    ValidationError
}

public sealed record AgentServiceResult(
    AgentServiceStatus Status,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    IReadOnlyList<string>? ErrorMessages = null)
{
    public static AgentServiceResult Success { get; } = new(AgentServiceStatus.Success);
    public static AgentServiceResult NotFound { get; } = new(AgentServiceStatus.NotFound);
    public static AgentServiceResult Conflict { get; } = new(AgentServiceStatus.Conflict);

    public static AgentServiceResult NotFoundWith(string errorCode, string errorMessage) =>
        new(AgentServiceStatus.NotFound, errorCode, errorMessage);

    public static AgentServiceResult ConflictWith(string errorCode, string errorMessage) =>
        new(AgentServiceStatus.Conflict, errorCode, errorMessage);

    public static AgentServiceResult Validation(string errorCode, string errorMessage) =>
        new(AgentServiceStatus.ValidationError, errorCode, errorMessage);

    public static AgentServiceResult Validation(string errorCode, IReadOnlyList<string> errorMessages) =>
        new(AgentServiceStatus.ValidationError, errorCode, null, errorMessages);

    /// <summary>
    /// The validation errors by error key, set when the refusal is created from keyed errors. Otherwise null, and
    /// <see cref="ErrorCode"/> and <see cref="ErrorMessages"/> hold the one key and its errors.
    /// </summary>
    public IReadOnlyDictionary<string, string[]>? Errors { get; init; }

    /// <summary>Creates a validation refusal with errors under one or more keys.</summary>
    public static AgentServiceResult Validation(IReadOnlyDictionary<string, string[]> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        var first = errors.First();
        return new(AgentServiceStatus.ValidationError, first.Key, null, errors.SelectMany(static pair => pair.Value).ToList())
        {
            Errors = errors
        };
    }
}

public sealed record AgentServiceResult<T>(
    AgentServiceStatus Status,
    T? Value,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    IReadOnlyList<string>? ErrorMessages = null)
{
    public static AgentServiceResult<T> Success(T value) =>
        new(AgentServiceStatus.Success, value);

    public static AgentServiceResult<T> NotFound { get; } =
        new(AgentServiceStatus.NotFound, default);

    public static AgentServiceResult<T> Conflict { get; } =
        new(AgentServiceStatus.Conflict, default);

    public static AgentServiceResult<T> NotFoundWith(string errorCode, string errorMessage) =>
        new(AgentServiceStatus.NotFound, default, errorCode, errorMessage);

    public static AgentServiceResult<T> ConflictWith(string errorCode, string errorMessage) =>
        new(AgentServiceStatus.Conflict, default, errorCode, errorMessage);

    public static AgentServiceResult<T> Validation(string errorCode, string errorMessage) =>
        new(AgentServiceStatus.ValidationError, default, errorCode, errorMessage);

    public static AgentServiceResult<T> Validation(string errorCode, IReadOnlyList<string> errorMessages) =>
        new(AgentServiceStatus.ValidationError, default, errorCode, null, errorMessages);

    /// <summary>
    /// The validation errors by error key, set when the refusal is created from keyed errors. Otherwise null, and
    /// <see cref="ErrorCode"/> and <see cref="ErrorMessages"/> hold the one key and its errors.
    /// </summary>
    public IReadOnlyDictionary<string, string[]>? Errors { get; init; }

    /// <summary>Creates a validation refusal with errors under one or more keys.</summary>
    public static AgentServiceResult<T> Validation(IReadOnlyDictionary<string, string[]> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        var first = errors.First();
        return new(AgentServiceStatus.ValidationError, default, first.Key, null, errors.SelectMany(static pair => pair.Value).ToList())
        {
            Errors = errors
        };
    }
}
