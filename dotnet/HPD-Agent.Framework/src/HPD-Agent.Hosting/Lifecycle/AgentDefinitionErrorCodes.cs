namespace HPD.Agent.Hosting.Lifecycle;

/// <summary>The error codes the agent definition routes return besides the definition's own validation codes.</summary>
public static class AgentDefinitionErrorCodes
{
    /// <summary>The id belongs to a code agent, which cannot be created over, changed, or deleted.</summary>
    public const string ReadOnly = "agent_definition_read_only";

    /// <summary>A stored agent already has the id.</summary>
    public const string Exists = "agent_definition_exists";

    /// <summary>The stored agent changed after it was read; read it again and retry.</summary>
    public const string Changed = "agent_definition_changed";

    /// <summary>The key of a validation error that carries no code of its own, such as a limit the definition exceeds.</summary>
    public const string Config = "config";
}
