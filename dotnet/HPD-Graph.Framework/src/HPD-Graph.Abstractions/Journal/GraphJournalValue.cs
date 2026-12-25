using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Serialization;

namespace HPD.Graph.Abstractions.Journal;

/// <summary>
/// A value in a journal entry. While an execution runs it holds the value itself; written by a durable store it is
/// JSON, or a reference to content the store keeps apart when the value is large.
/// </summary>
/// <remarks>
/// Values are written with <see cref="TypedValue"/>: primitives, enums, arrays, dictionaries with string keys,
/// <see cref="JsonElement"/>, and node results. They are read back as the types they had; an enum as its name. A value of any other type cannot be written by a durable store, and
/// the append that carries it fails the execution.
/// </remarks>
[JsonConverter(typeof(GraphJournalValueConverter))]
public sealed class GraphJournalValue
{
    private const string ReferenceProperty = "$ref";
    private const string ResultProperty = "$nodeResult";

    private readonly object? _value;
    private readonly bool _live;

    private GraphJournalValue(object? value, bool live, JsonElement json, string? reference)
    {
        _value = value;
        _live = live;
        Json = json;
        ContentReference = reference;
    }

    /// <summary>Wraps a value as it is.</summary>
    public static GraphJournalValue Of(object? value) => new(value, live: true, default, null);

    /// <summary>A value read from JSON.</summary>
    public static GraphJournalValue FromJson(JsonElement json) => new(null, live: false, json.Clone(), null);

    /// <summary>A value whose content a store keeps under <paramref name="reference"/>.</summary>
    public static GraphJournalValue FromReference(string reference)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        return new GraphJournalValue(null, live: false, default, reference);
    }

    /// <summary>The value as JSON; undefined while it is held as a live value or a reference.</summary>
    public JsonElement Json { get; }

    /// <summary>Where a store keeps the value's content, when it keeps it apart.</summary>
    public string? ContentReference { get; }

    /// <summary>Whether the value is held as the object it was created with.</summary>
    public bool IsLive => _live;

    /// <summary>
    /// The value as the execution uses it. A live value is returned as it is; one read from JSON is rebuilt with
    /// the types it was written with.
    /// </summary>
    public object? ToObject()
    {
        if (_live)
            return _value;
        if (ContentReference is not null)
            throw new InvalidOperationException(
                $"Journal value '{ContentReference}' is a content reference that its store did not resolve.");
        return Read(Json);
    }

    /// <summary>Writes the value as JSON.</summary>
    /// <exception cref="InvalidOperationException">The value has a type that cannot be written.</exception>
    public JsonElement ToJson()
    {
        if (!_live)
            return ContentReference is null ? Json : throw new InvalidOperationException("A content reference has no JSON.");
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            Write(writer, _value);
        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

    /// <summary>Writes the value as JSON, or keeps it live when it has a type that cannot be written.</summary>
    public GraphJournalValue Freeze()
    {
        if (!_live)
            return this;
        try
        {
            return FromJson(ToJson());
        }
        catch (InvalidOperationException)
        {
            return this;
        }
    }

    internal void WriteTo(Utf8JsonWriter writer)
    {
        if (ContentReference is not null)
        {
            writer.WriteStartObject();
            writer.WriteString(ReferenceProperty, ContentReference);
            writer.WriteEndObject();
        }
        else if (_live)
        {
            Write(writer, _value);
        }
        else
        {
            Json.WriteTo(writer);
        }
    }

    internal static GraphJournalValue ReadFrom(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(ReferenceProperty, out var reference) &&
            reference.ValueKind == JsonValueKind.String &&
            element.EnumerateObject().Count() == 1)
            return FromReference(reference.GetString()!);
        return FromJson(element);
    }

    private static void Write(Utf8JsonWriter writer, object? value)
    {
        if (value is not NodeExecutionResult result)
        {
            TypedValue.Write(writer, value, exactOnly: false);
            return;
        }

        writer.WriteStartObject();
        writer.WritePropertyName(ResultProperty);
        writer.WriteStartObject();
        switch (result)
        {
            case NodeExecutionResult.Success success:
                writer.WriteString("kind", "success");
                writer.WriteNumber("durationTicks", success.Duration.Ticks);
                writer.WritePropertyName("ports");
                writer.WriteStartObject();
                foreach (var (port, outputs) in success.PortOutputs.OrderBy(pair => pair.Key))
                {
                    writer.WritePropertyName(port.ToString(CultureInfo.InvariantCulture));
                    TypedValue.Write(writer, outputs, exactOnly: false);
                }
                writer.WriteEndObject();
                if (success.Recovery is { } recovery)
                {
                    writer.WriteString("recoveryExecutionId", recovery.ExecutionId);
                    writer.WriteString("recoveryNodeId", recovery.RecoveryNodeId);
                    writer.WriteNumber("recoveryAttempts", recovery.Attempts);
                }
                break;
            case NodeExecutionResult.Failure failure:
                writer.WriteString("kind", "failure");
                writer.WriteString("message", failure.Exception.Message);
                writer.WriteString("errorType", failure.Exception.GetType().FullName);
                writer.WriteString("severity", failure.Severity.ToString());
                writer.WriteBoolean("transient", failure.IsTransient);
                writer.WriteNumber("durationTicks", failure.Duration.Ticks);
                if (failure.ErrorCode is not null)
                    writer.WriteString("errorCode", failure.ErrorCode);
                break;
            case NodeExecutionResult.Skipped skipped:
                writer.WriteString("kind", "skipped");
                writer.WriteString("reason", skipped.Reason.ToString());
                if (skipped.Message is not null)
                    writer.WriteString("message", skipped.Message);
                if (skipped.Dependency is not null)
                    writer.WriteString("upstream", skipped.Dependency);
                break;
            case NodeExecutionResult.Cancelled cancelled:
                writer.WriteString("kind", "cancelled");
                writer.WriteString("reason", cancelled.Reason.ToString());
                if (cancelled.Message is not null)
                    writer.WriteString("message", cancelled.Message);
                break;
            case NodeExecutionResult.Suspended suspended:
                writer.WriteString("kind", "suspended");
                writer.WriteString("token", suspended.SuspendToken);
                writer.WriteString("reason", suspended.Reason.ToString());
                if (suspended.Message is not null)
                    writer.WriteString("message", suspended.Message);
                break;
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static object? Read(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(ResultProperty, out var result) &&
            element.EnumerateObject().Count() == 1)
            return ReadResult(result);
        return TypedValue.Read(element);
    }

    private static NodeExecutionResult ReadResult(JsonElement result)
    {
        string? Text(string name) =>
            result.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        TimeSpan Duration() =>
            result.TryGetProperty("durationTicks", out var ticks) ? TimeSpan.FromTicks(ticks.GetInt64()) : TimeSpan.Zero;

        switch (Text("kind"))
        {
            case "success":
                var ports = new Dictionary<int, Dictionary<string, object>>();
                if (result.TryGetProperty("ports", out var written))
                {
                    foreach (var port in written.EnumerateObject())
                    {
                        ports[int.Parse(port.Name, CultureInfo.InvariantCulture)] =
                            TypedValue.Read(port.Value) as Dictionary<string, object> ?? new();
                    }
                }

                var success = new NodeExecutionResult.Success(ports, Duration(), new NodeExecutionMetadata());
                return Text("recoveryExecutionId") is { } recoveryId
                    ? success with
                    {
                        Recovery = new RecoveryProvenance(
                            recoveryId, Text("recoveryNodeId") ?? string.Empty,
                            result.TryGetProperty("recoveryAttempts", out var attempts) ? attempts.GetInt32() : 1)
                    }
                    : success;
            case "failure":
                return new NodeExecutionResult.Failure(
                    new GraphJournalReplayedException(Text("message") ?? string.Empty, Text("errorType")),
                    Enum.TryParse<ErrorSeverity>(Text("severity"), out var severity) ? severity : ErrorSeverity.Fatal,
                    result.TryGetProperty("transient", out var transient) && transient.GetBoolean(),
                    Duration(),
                    Text("errorCode"));
            case "skipped":
                return new NodeExecutionResult.Skipped(
                    Enum.TryParse<SkipReason>(Text("reason"), out var skip) ? skip : default,
                    Text("message"),
                    Text("upstream"));
            case "cancelled":
                return new NodeExecutionResult.Cancelled(
                    Enum.TryParse<CancellationReason>(Text("reason"), out var cancel) ? cancel : default,
                    Text("message"));
            case "suspended":
                return new NodeExecutionResult.Suspended
                {
                    SuspendToken = Text("token") ?? string.Empty,
                    Reason = Enum.TryParse<SuspendReason>(Text("reason"), out var reason) ? reason : default,
                    Message = Text("message")
                };
            default:
                throw new JsonException("Unknown node result in a journal value.");
        }
    }
}

/// <summary>Reads and writes <see cref="GraphJournalValue"/>.</summary>
public sealed class GraphJournalValueConverter : JsonConverter<GraphJournalValue>
{
    public override GraphJournalValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        return GraphJournalValue.ReadFrom(document.RootElement);
    }

    public override void Write(Utf8JsonWriter writer, GraphJournalValue value, JsonSerializerOptions options) =>
        value.WriteTo(writer);
}

/// <summary>An error a node failed with, rebuilt from the journal.</summary>
public sealed class GraphJournalReplayedException(string message, string? originalType) : Exception(message)
{
    /// <summary>The type of the exception the node failed with.</summary>
    public string? OriginalType { get; } = originalType;
}
