using System;

/// <summary>
/// Says that a function asks for permission while it runs, for something that is only known then, with <c>context.AskPermissionAsync(authority, ...)</c>.
/// What it asks is decided as every other permission is: by the policy, by what was allowed before, and by a person.
/// </summary>
/// <param name="authority">The stable name of what is asked for, e.g. <c>browser/sending</c>. An agent's definition uses it to switch the question off or to have another policy decide.</param>
/// <param name="policy">Decides when nothing else was said. It implements <c>IPermissionPolicy</c> and has <c>[PermissionPolicyDefinition]</c>.</param>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class AsksPermissionAttribute(string authority, Type policy) : Attribute
{
    /// <summary>Gets the stable name of what is asked for.</summary>
    public string Authority { get; } = authority;

    /// <summary>Gets the policy that decides.</summary>
    public Type Policy { get; } = policy;
}
