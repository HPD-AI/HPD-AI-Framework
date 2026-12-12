using System.Text.Json;
using FluentAssertions;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Hosting.Serialization;

namespace HPD.Agent.Hosting.Remote.Tests;

/// <summary>Compares what a remote service answers with what the in-process service answers over the same runtime.</summary>
internal static class Parity
{
    /// <summary>
    /// The refusal is the same: status, error code, messages and keyed errors. A single message is compared the same
    /// whether the service answered it as <c>ErrorMessage</c> or as a one-item <c>ErrorMessages</c> (the HTTP encoding
    /// carries both as one list).
    /// </summary>
    internal static void SameRefusal(
        AgentServiceStatus inProcessStatus, string? inProcessCode, string? inProcessMessage, IReadOnlyList<string>? inProcessMessages,
        IReadOnlyDictionary<string, string[]>? inProcessErrors,
        AgentServiceStatus remoteStatus, string? remoteCode, string? remoteMessage, IReadOnlyList<string>? remoteMessages,
        IReadOnlyDictionary<string, string[]>? remoteErrors,
        string because)
    {
        remoteStatus.Should().Be(inProcessStatus, because);
        remoteCode.Should().Be(inProcessCode, because);
        Messages(remoteMessage, remoteMessages).Should().Equal(Messages(inProcessMessage, inProcessMessages), because);
        Keyed(remoteCode, remoteMessage, remoteMessages, remoteErrors).Should().BeEquivalentTo(
            Keyed(inProcessCode, inProcessMessage, inProcessMessages, inProcessErrors), because);
    }

    internal static void Same(AgentServiceResult inProcess, AgentServiceResult remote, string because = "") =>
        SameRefusal(
            inProcess.Status, inProcess.ErrorCode, inProcess.ErrorMessage, inProcess.ErrorMessages, inProcess.Errors,
            remote.Status, remote.ErrorCode, remote.ErrorMessage, remote.ErrorMessages, remote.Errors,
            because);

    /// <summary>Same refusal, and when both succeed the same value as the server serializes it.</summary>
    internal static void Same<T>(AgentServiceResult<T> inProcess, AgentServiceResult<T> remote, string because = "")
    {
        SameRefusal(
            inProcess.Status, inProcess.ErrorCode, inProcess.ErrorMessage, inProcess.ErrorMessages, inProcess.Errors,
            remote.Status, remote.ErrorCode, remote.ErrorMessage, remote.ErrorMessages, remote.Errors,
            because);
        if (inProcess.Status == AgentServiceStatus.Success)
            Wire(remote.Value).Should().Be(Wire(inProcess.Value), because);
        else
            remote.Value.Should().BeNull(because);
    }

    /// <summary>A value as the hosting JSON contexts write it, so DTOs compare by content.</summary>
    internal static string Wire<T>(T? value) =>
        value is null
            ? "null"
            : JsonSerializer.Serialize(value, value.GetType(), WireOptions);

    private static readonly JsonSerializerOptions WireOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolverChain =
        {
            HPDAgentApiJsonSerializerContext.Default,
            HPD.Agent.Serialization.AgentEventJsonContext.Default,
            HPDJsonContext.Default
        }
    };

    // A refusal with one key and no Errors map is the same as the map holding that key: Errors is documented null
    // exactly when ErrorCode and the messages hold "the one key and its errors".
    private static IReadOnlyDictionary<string, string[]> Keyed(
        string? code, string? message, IReadOnlyList<string>? messages, IReadOnlyDictionary<string, string[]>? errors) =>
        errors ?? (code is null
            ? new Dictionary<string, string[]>()
            : new Dictionary<string, string[]> { [code] = Messages(message, messages) });

    private static string[] Messages(string? message, IReadOnlyList<string>? messages) =>
        messages is { Count: > 0 } ? [.. messages] : message is null ? [] : [message];
}
