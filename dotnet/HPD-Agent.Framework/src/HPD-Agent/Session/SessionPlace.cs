namespace HPD.Agent;

/// <summary>
/// Where the agents of a session work when their own definition names no environment and no sandbox:
/// <c>new("gpu", Sandbox: "train")</c>. It gives no rights: an agent gets what its definition takes of what the place offers.
/// </summary>
/// <param name="Environment">The environment's name in the runtime; null is the default one.</param>
/// <param name="Sandbox">The sandbox in it; null is the environment's default one.</param>
public sealed record SessionPlace(string? Environment = null, string? Sandbox = null);
