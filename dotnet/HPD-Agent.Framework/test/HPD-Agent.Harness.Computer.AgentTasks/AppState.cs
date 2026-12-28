using System.Text.Json;
using System.Text.Json.Nodes;

namespace HPD.Agent.ToolHarness.Computer.AgentTasks;

internal static class AppState
{
    /// <summary>The app's state; null when it never wrote any. A read can meet a write in progress: again until it parses.</summary>
    public static async Task<JsonNode?> ReadAsync(TaskApp app, string dir, CancellationToken ct = default)
    {
        for (var i = 0; i < 50; i++)
        {
            try { if (app.State(dir) is { } s) return s; }
            catch (Exception e) when (e is JsonException or System.Xml.XmlException or IOException) { }
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
        return null;
    }

    /// <summary>The state for a report: the log when the app keeps one, else all of it.</summary>
    public static string Shown(JsonNode? state) => (state is JsonObject o && o["log"] is { } log ? log : state)?.ToJsonString() ?? "none";
}
