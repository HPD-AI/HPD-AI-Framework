namespace HPD.Environment.Contracts;

/// <summary>Short ways to use what an agent was given of its environment. They work for every environment, also one of your own.</summary>
public static class AgentEnvironmentExtensions
{
    /// <summary>
    /// Gets a service of the environment, such as a database, started when it was not. Every agent given it gets the same object.
    /// An agent is given what its harness needs, and what its definition names.
    /// </summary>
    /// <typeparam name="T">What the service's definition starts (<see cref="ServiceDefinition{T}"/>), or a type it has.</typeparam>
    /// <param name="environment">What the agent was given.</param>
    /// <param name="name">The service's name; null when only one of this type was given.</param>
    /// <param name="cancellationToken">A token that stops the start.</param>
    /// <exception cref="AgentEnvironmentException">No such service was given, or several and none was named.</exception>
    public static async ValueTask<T> OpenServiceAsync<T>(
        this IAgentEnvironmentAccess environment, string? name = null, CancellationToken cancellationToken = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(environment);
        var found = environment.Services.Where(service => service.Type.IsAssignableTo(typeof(T)) && (name is null || service.Name == name)).ToArray();
        return found.Length == 1
            ? (T)await found[0].OpenAsync(cancellationToken).ConfigureAwait(false)
            : throw new AgentEnvironmentException(EnvironmentErrorCodes.PartMissing, found.Length > 1
                ? $"Several services of type '{typeof(T).Name}' were given. Name one of them: {string.Join(", ", found.Select(static service => service.Name))}."
                : $"No service of type '{typeof(T).Name}'{(name is null ? "" : $" named '{name}'")} was given. A harness says that it needs one, or the agent's settings name it.");
    }
}
