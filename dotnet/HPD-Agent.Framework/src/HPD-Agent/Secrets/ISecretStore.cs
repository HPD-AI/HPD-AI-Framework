namespace HPD.Agent.Secrets;

/// <summary>
/// A secret resolver whose secrets can be saved and removed, for example API keys a user enters in a dashboard.
/// Values go in and are resolved by the runtime; the store never returns them to the caller that saved them.
/// </summary>
public interface ISecretStore : ISecretResolver
{
    /// <summary>Saves or replaces the secret named <paramref name="key"/>. Names compare case-insensitively.</summary>
    ValueTask SaveAsync(string key, ReadOnlyMemory<char> value, CancellationToken cancellationToken = default);

    /// <summary>Removes the secret named <paramref name="key"/>; false when there was none.</summary>
    ValueTask<bool> DeleteAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Lists the names of the saved secrets, never their values.</summary>
    ValueTask<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default);
}
