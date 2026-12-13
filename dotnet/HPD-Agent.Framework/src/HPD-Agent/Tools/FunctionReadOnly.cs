using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>Resolves whether a function or action is declared read-only.</summary>
public static class FunctionReadOnly
{
    /// <summary>
    /// Resolves the read-only declaration of a function or one of its actions. Read-only is only what the
    /// function declares; replay safety does not imply it. Undeclared and external functions (for example MCP)
    /// change state.
    /// </summary>
    /// <param name="function">The HPD or external function.</param>
    /// <param name="action">The validated action discriminator, when present.</param>
    /// <returns><see langword="true"/> only when the function or action is declared read-only.</returns>
    public static bool Resolve(AIFunction function, string? action = null)
    {
        ArgumentNullException.ThrowIfNull(function);
        if (function is not HPDAIFunctionFactory.HPDAIFunction hpdFunction)
            return false;

        if (!string.IsNullOrWhiteSpace(action) &&
            hpdFunction.OperationContract?.Actions.TryGetValue(action, out var actionPolicy) == true)
        {
            return actionPolicy.ReadOnly;
        }

        return hpdFunction.ReadOnly;
    }
}
