using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace HPD.Agent;

/// <summary>Selects the direct child declarations affected by one run configuration entry.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(AllSubAgentTarget), "all")]
[JsonDerivedType(typeof(AgentIdSubAgentTarget), "agent")]
[JsonDerivedType(typeof(DeclaredSubAgentTarget), "declared")]
public abstract record SubAgentTarget
{
    /// <summary>Applies to every direct child as the shared baseline.</summary>
    public static SubAgentTarget All { get; } = new AllSubAgentTarget();

    /// <summary>Selects the declaration with exactly one matching durable agent identifier.</summary>
    public static SubAgentTarget Agent(string agentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        return new AgentIdSubAgentTarget(agentId.Trim());
    }

    /// <summary>Selects one source declaration owned by the specified ToolHarness type.</summary>
    public static SubAgentTarget Declared<T>(string memberName) =>
        new DeclaredSubAgentTarget(
            SubAgentDeclarationIdentity.OwnerIdentity(typeof(T)),
            ValidateMember(memberName));

    internal abstract string CanonicalKey { get; }

    internal static string ValidateMember(string memberName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(memberName);
        return memberName.Trim();
    }
}

/// <summary>Targets the shared direct-child baseline.</summary>
public sealed record AllSubAgentTarget : SubAgentTarget
{
    internal override string CanonicalKey => "all";
}

/// <summary>Targets one durable child definition identifier.</summary>
public sealed record AgentIdSubAgentTarget(string AgentId) : SubAgentTarget
{
    internal override string CanonicalKey => "agent:" + AgentId;
}

/// <summary>Targets one source declaration using stable owner and member identity.</summary>
public sealed record DeclaredSubAgentTarget(
    string OwnerHarnessIdentity,
    string MemberName) : SubAgentTarget
{
    internal override string CanonicalKey => "declared:" + OwnerHarnessIdentity + "\n" + MemberName;
}

/// <summary>Structured identity of one subagent declaration.</summary>
public sealed record SubAgentDeclarationIdentity
{
    public required string OwnerHarnessIdentity { get; init; }
    public required string MemberName { get; init; }

    internal string CanonicalValue => OwnerHarnessIdentity + "\n" + MemberName;

    public CapabilityId CreateCapabilityId() =>
        CreateCapabilityId(OwnerHarnessIdentity, MemberName);

    /// <summary>Creates the canonical capability identifier for a stable declaration identity.</summary>
    public static CapabilityId CreateCapabilityId(string ownerHarnessIdentity, string memberName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerHarnessIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(memberName);
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                ownerHarnessIdentity + "\n" + memberName)))
            .ToLowerInvariant();
        return CapabilityId.Create("subagent:" + digest);
    }

    internal static string OwnerIdentity(Type ownerType)
    {
        ArgumentNullException.ThrowIfNull(ownerType);
        var assembly = ownerType.Assembly.GetName().Name
            ?? throw new InvalidOperationException("subagent_owner_assembly_missing");
        return assembly + ":" + (ownerType.Namespace ?? string.Empty) + ":" + ownerType.Name;
    }
}
