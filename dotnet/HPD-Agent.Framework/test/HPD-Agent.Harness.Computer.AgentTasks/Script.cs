using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace HPD.Agent.ToolHarness.Computer.AgentTasks;

/// <summary>
/// Runs written calls against the desktop, to repeat without a model what a model did. In a call, <c>@window:Budget</c> is the
/// ref of the window whose title contains it, <c>@element:paragraph = 'Main idea'</c> that of the first element whose line in
/// the answers so far contains it, with double quotes for the single ones (refs differ from run to run), and <c>@capture</c> the last capture's id.
/// <c>{"Was": [["e12", "button \"OK\""]]}</c> after a call says which refs its answer gave when it was recorded, in order: the
/// calls that follow keep the recorded refs, and each is taken as the one the same element has now.
/// Captures are saved beside the script.
/// </summary>
internal static partial class Script
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) } };

    [GeneratedRegex("@window:([^\"]*)")]
    private static partial Regex Window();

    [GeneratedRegex("@element:([^\"]*)")]
    private static partial Regex Element();

    [GeneratedRegex(@"\be\d+\b")]
    private static partial Regex Ref();

    public static async Task RunAsync(ComputerDesk desk, string path)
    {
        var capture = "";
        var shots = 0;
        var lines = new List<string>();
        var now = new Dictionary<string, string>();
        string[] last = [];
        foreach (var line in (await File.ReadAllLinesAsync(path)).Where(l => l.Trim() is { Length: > 0 } t && t[0] != '#'))
        {
            var call = line.Replace("@capture", capture);
            if (Window().Match(call) is { Success: true } named)
            {
                string? found = null;
                for (var i = 0; i < 40 && found is null; i++)
                {
                    found = (await desk.ObserveAsync(new ObserveWindows())).Windows?.FirstOrDefault(w => w.Title?.Contains(named.Groups[1].Value, StringComparison.OrdinalIgnoreCase) == true)?.Ref;
                    if (found is null) await Task.Delay(500);
                }
                call = Window().Replace(call, found ?? "no-such-window");
            }
            call = Element().Replace(call, m => lines.FirstOrDefault(l => l.Contains(m.Groups[1].Value.Replace('\'', '"'), StringComparison.Ordinal) && Ref().IsMatch(l)) is { } shown ? Ref().Match(shown).Value : "no-such-element");
            if (call.StartsWith("{\"Was\"", StringComparison.Ordinal))
            {
                Align(call, last, now);
                continue;
            }
            call = Ref().Replace(call, m => now.GetValueOrDefault(m.Value, m.Value));
            Console.WriteLine($"-> {call}");
            using var document = JsonDocument.Parse(call);
            var (tool, request) = document.RootElement.EnumerateObject().Select(p => (p.Name, p.Value)).First();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            string answer;
            try
            {
                switch (tool)
                {
                    case "Observe": answer = JsonSerializer.Serialize(await desk.ObserveAsync(request.Deserialize<ObserveRequest>(Json)!), Json); break;
                    case "Act":
                        var acted = await desk.ActAsync(request.Deserialize<ActRequest>(Json)!);
                        if (acted.Picture is { Capture: { } shot } with) { capture = shot.Id; await File.WriteAllBytesAsync($"{path}.{++shots}.png", with.Image.ToArray()); }
                        answer = $"{JsonSerializer.Serialize(acted with { View = null }, Json)}\n{acted.View}";
                        break;
                    // The first look of automatic views: {"Open": "both"}.
                    case "Open":
                        var opening = await desk.OpenAsync(Enum.Parse<OpeningView>(request.GetString()!, ignoreCase: true));
                        capture = opening.Picture?.Capture?.Id ?? capture;
                        answer = opening.Text;
                        break;
                    case "Capture":
                        var taken = await desk.CaptureAsync(request.Deserialize<CaptureRequest>(Json)!);
                        capture = taken.Capture?.Id ?? capture;
                        if (taken.Capture is not null) await File.WriteAllBytesAsync($"{path}.{++shots}.png", taken.Image.ToArray());
                        answer = JsonSerializer.Serialize(taken with { Image = default }, Json);
                        break;
                    // What an agent with this setting would be told now: {"Note": "full"}.
                    case "Note": answer = await desk.NoteAsync(Enum.Parse<DesktopAwareness>(request.GetString()!, ignoreCase: true)) ?? "(nothing)"; break;
                    case "Sleep": await Task.Delay(request.GetInt32()); answer = ""; break;
                    default: throw new InvalidDataException($"no tool '{tool}'");
                }
            }
            catch (Exception e) when (e is not InvalidDataException) { answer = $"{e.GetType().Name}: {e.Message}"; }
            var readable = answer.Replace("\\n", "\n").Replace("\\u0022", "\"");
            last = readable.Split('\n');
            lines.AddRange(last);
            Console.WriteLine($"<- {clock.ElapsedMilliseconds} ms {readable}\n");
        }
    }

    /// <summary>Pairs recorded refs with those of the answer just given: the next line that names the same element.</summary>
    private static void Align(string call, string[] answer, Dictionary<string, string> now)
    {
        using var document = JsonDocument.Parse(call);
        var from = 0;
        foreach (var pair in document.RootElement.GetProperty("Was").EnumerateArray())
        {
            var (was, label) = (pair[0].GetString()!, pair[1].GetString()!);
            for (var i = from; i < answer.Length; i++)
            {
                if (Ref().Match(answer[i]) is not { Success: true } found || !answer[i][(found.Index + found.Length)..].TrimStart().StartsWith(label, StringComparison.Ordinal)) continue;
                (now[was], from) = (found.Value, i + 1);
                break;
            }
        }
    }
}
