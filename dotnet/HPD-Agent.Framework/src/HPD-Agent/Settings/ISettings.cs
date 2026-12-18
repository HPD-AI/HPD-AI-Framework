namespace HPD.Agent;

/// <summary>Implemented by the generator on every <c>[AgentConfig]</c> record; exposes the table the runtime walks.</summary>
public interface ISettings<TSelf> where TSelf : class, ISettings<TSelf>
{
    /// <summary>Gets one entry per settable member, in declaration order.</summary>
    static abstract IReadOnlyList<SettingsMember<TSelf>> Members { get; }
}
