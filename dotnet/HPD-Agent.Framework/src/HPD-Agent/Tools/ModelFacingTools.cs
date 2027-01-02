using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// The tools of a model-turn request as the model is to see them: a <c>Returns:</c> line on the description when result shapes are on (058),
/// the input schema middleware shows in place of the whole one (<see cref="HPDAIFunctionFactory.HPDAIFunction.ShownAs"/>), and that in the tool's <see cref="InputSchemaMode"/> (065). A function that is shown differently from how it is declared is
/// replaced, for that request only, by a wrapper; the function keeps its own schema, binding and invocation. Wrappers are cached per
/// function, so repeated requests and reply speculation send the same tools.
/// </summary>
internal sealed class ModelFacingTools
{
    private readonly ConditionalWeakTable<AIFunctionDeclaration, ConcurrentDictionary<(bool Returns, InputSchemaMode Mode), AIFunctionDeclaration>> _shown = new();

    /// <summary>The options to send: <paramref name="options"/> itself when every tool is shown as it is declared, otherwise a copy.</summary>
    public ChatOptions Apply(ChatOptions options, AgentConfig? agent, AgentRunConfig? run)
    {
        if (options.Tools is not { Count: > 0 } tools)
            return options;
        var returns = ResultShapeSetting.ResultShapesOn(agent, run);
        var inputs = RunSections.ToolInputs.Resolve(agent?.ToolInputs, run);
        AITool[]? shown = null;
        for (var index = 0; index < tools.Count; index++)
        {
            if (tools[index] is not AIFunctionDeclaration declaration)
                continue;
            var tool = Show(declaration, returns, inputs.ModeOf(declaration.Name, (declaration as HPDAIFunctionFactory.HPDAIFunction)?.HPDOptions.InputSchema));
            if (ReferenceEquals(tool, declaration))
                continue;
            shown ??= [.. tools];
            shown[index] = tool;
        }
        if (shown is null)
            return options;
        var copy = options.Clone();
        copy.Tools = shown;
        return copy;
    }

    private AIFunctionDeclaration Show(AIFunctionDeclaration declaration, bool returns, InputSchemaMode mode) =>
        _shown.GetValue(declaration, static _ => new()).GetOrAdd((returns, mode), static (key, declaration) =>
            {
                var whole = key.Mode == InputSchemaMode.Full;
                var smaller = (declaration as HPDAIFunctionFactory.HPDAIFunction)?.ShownSchema;
                var own = smaller ?? declaration.JsonSchema;
                var schema = (whole ? InputSchemaText.DescribedOnce(own) : InputSchemaText.Shown(own, key.Mode)) ?? smaller;
                if (!key.Returns && schema is null)
                    return declaration;
                var face = new Face(
                    key.Returns ? WithReturns(declaration) : declaration.Description,
                    schema ?? declaration.JsonSchema,
                    schema is null || whole ? declaration.AdditionalProperties : NotStrict(declaration.AdditionalProperties));
                return declaration is AIFunction function ? new ShownFunction(function, face) : new ShownDeclaration(declaration, face);
            }, declaration);

    private static string WithReturns(AIFunctionDeclaration declaration)
    {
        var line = ResultShapeText.DescriptionLine(declaration.ReturnJsonSchema);
        return string.IsNullOrEmpty(declaration.Description) ? line : declaration.Description + "\n" + line;
    }

    // A provider's strict mode holds calls to the schema it is sent, which is not the whole contract here.
    private static Dictionary<string, object?> NotStrict(IReadOnlyDictionary<string, object?> properties) =>
        new(properties, StringComparer.Ordinal) { ["strict"] = false };

    private sealed record Face(string Description, JsonElement Schema, IReadOnlyDictionary<string, object?> Properties);

    private sealed class ShownFunction(AIFunction inner, Face face) : DelegatingAIFunction(inner)
    {
        public override string Description => face.Description;
        public override JsonElement JsonSchema => face.Schema;
        public override IReadOnlyDictionary<string, object?> AdditionalProperties => face.Properties;
    }

    private sealed class ShownDeclaration(AIFunctionDeclaration inner, Face face) : AIFunctionDeclaration
    {
        public override string Name => inner.Name;
        public override string Description => face.Description;
        public override JsonElement JsonSchema => face.Schema;
        public override JsonElement? ReturnJsonSchema => inner.ReturnJsonSchema;
        public override IReadOnlyDictionary<string, object?> AdditionalProperties => face.Properties;
        public override object? GetService(Type serviceType, object? serviceKey = null) =>
            base.GetService(serviceType, serviceKey) ?? inner.GetService(serviceType, serviceKey);
    }
}
