using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// What a successful chat model call recorded about its request so that the call's provider-reported input size can
/// anchor the measurement of a later request (proposal 059). Fingerprints are hashes of message identities, instruction
/// text and tool schemas; the record never holds message text, tool output or credentials.
/// </summary>
/// <param name="MessageCount">Messages in the request, in order.</param>
/// <param name="MessagePrefixFingerprint">Hash over the ordered message IDs sent.</param>
/// <param name="InstructionsFingerprint">Hash of the instructions sent.</param>
/// <param name="InstructionsEstimate">Estimated tokens of the instructions, in <paramref name="EstimatorVersion"/> units.</param>
/// <param name="ToolSetFingerprint">Hash over the visible tool names, descriptions and schemas after projection.</param>
/// <param name="ToolSchemaEstimate">Estimated tokens of the tool declarations, in <paramref name="EstimatorVersion"/> units.</param>
/// <param name="EstimatorVersion">The estimator version the two estimates were made with.</param>
/// <param name="ProviderKey">Provider the request was sent to. The event's own model fields carry the response-reported
/// model, whose spelling can differ from the requested one, so the anchor records the requested identity itself.</param>
/// <param name="ModelId">Model the request asked for.</param>
public sealed record ContextAnchor(
    int MessageCount,
    string MessagePrefixFingerprint,
    string InstructionsFingerprint,
    long InstructionsEstimate,
    string ToolSetFingerprint,
    long ToolSchemaEstimate,
    string EstimatorVersion,
    string ProviderKey,
    string ModelId)
{
    /// <summary>
    /// Describes a request as an anchor, or returns null when the request cannot serve as one: some message has no
    /// identity, so a later request's prefix could not be matched against it.
    /// </summary>
    public static ContextAnchor? Create(
        IReadOnlyList<ChatMessage> messages,
        string? instructions,
        IEnumerable<AITool>? tools,
        string? providerKey,
        string? modelId)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (string.IsNullOrWhiteSpace(providerKey) || string.IsNullOrWhiteSpace(modelId))
            return null;
        var prefix = ContextFingerprints.MessagePrefix(messages, messages.Count);
        if (prefix is null)
            return null;
        var toolList = tools as IReadOnlyList<AITool> ?? tools?.ToList() ?? [];
        return new ContextAnchor(
            messages.Count,
            prefix,
            ContextFingerprints.Instructions(instructions),
            ChatRequestTokenEstimator.EstimateInstructions(instructions),
            ContextFingerprints.ToolSet(toolList),
            ChatRequestTokenEstimator.EstimateTools(toolList),
            ChatRequestTokenEstimator.FallbackVersion,
            providerKey,
            modelId);
    }
}

internal static class ContextFingerprints
{
    /// <summary>Hash over the IDs of the first <paramref name="count"/> messages; null if any has no ID or too few exist.</summary>
    public static string? MessagePrefix(IReadOnlyList<ChatMessage> messages, int count)
    {
        if (count < 0 || count > messages.Count)
            return null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var i = 0; i < count; i++)
        {
            var id = messages[i].MessageId;
            if (string.IsNullOrEmpty(id))
                return null;
            hash.AppendData(Encoding.UTF8.GetBytes(id));
            hash.AppendData("\n"u8);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public static string Instructions(string? instructions) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(instructions ?? "")));

    public static string ToolSet(IReadOnlyList<AITool> tools)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var tool in tools)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(tool.Name ?? ""));
            hash.AppendData("\0"u8);
            hash.AppendData(Encoding.UTF8.GetBytes(tool.Description ?? ""));
            hash.AppendData("\0"u8);
            if (tool is AIFunctionDeclaration { JsonSchema.ValueKind: not JsonValueKind.Undefined } declaration)
                hash.AppendData(Encoding.UTF8.GetBytes(declaration.JsonSchema.GetRawText()));
            hash.AppendData("\n"u8);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
