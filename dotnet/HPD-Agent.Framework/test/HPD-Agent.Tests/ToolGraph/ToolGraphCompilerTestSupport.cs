using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using HPD.Agent.Tests.SourceGenerator;
using HPD.Agent.ToolGraph;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Serialization;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>Real generated tools: reads (declared read-only), writes, and one idempotent write.</summary>
internal sealed class ToolGraphCompilerCatalog : IToolGraphCatalog
{
    private const string Source = """
        using System.Collections.Generic;
        using System.Threading.Tasks;
        using HPD.Agent;

        namespace CompilerTools;

        public enum BuildState { Succeeded, Failed }
        public sealed record Issue(string Id, string Title, IReadOnlyList<string> Labels);
        public sealed record Page { public required IReadOnlyList<Issue> Items { get; init; } public int Total { get; init; } }
        public sealed record Build { public BuildState Status { get; init; } public string? Url { get; init; } }
        public sealed record Done(string Id);
        public sealed record TestResults(int Passed, int Failed);
        public sealed record BuildLogs(string Text);

        public partial class CompilerHarness
        {
            [AIFunction(ReadOnly = true)] public Task<Page> SearchIssues(string query, string? state = null) => Task.FromResult(new Page { Items = [] });
            [AIFunction(ReadOnly = true)] public Task<Build> GetBuildStatus(string buildId) => Task.FromResult(new Build());
            [AIFunction(ReadOnly = true)] public Task<TestResults> GetTestResults(string buildId) => Task.FromResult(new TestResults(1, 0));
            [AIFunction(ReadOnly = true)] public Task<BuildLogs> GetBuildLogs(string buildId, int tail = 100) => Task.FromResult(new BuildLogs(""));
            [AIFunction] public Task<Done> AddComment(string id, string text) => Task.FromResult(new Done(id));
            [AIFunction] public Task<Done> SetLabels(string id, IReadOnlyList<string> labels, int priority = 1) => Task.FromResult(new Done(id));
            [AIFunction(Replay = ReplayPolicy.Idempotent)] public Task<Done> NotifyTeam(string message) => Task.FromResult(new Done(message));
            [AIFunction(ReadOnly = true, Replay = ReplayPolicy.Idempotent)] public Task<Build> GetBuildStatusSafe(string buildId) => Task.FromResult(new Build());
        }
        """;

    private static readonly Lazy<IReadOnlyDictionary<string, AIFunction>> Tools = new(() =>
    {
        var assembly = GeneratedContractAssembly.Load(Source, new global::HPDToolSourceGenerator().AsSourceGenerator());
        var harness = Activator.CreateInstance(assembly.GetType("CompilerTools.CompilerHarness", throwOnError: true)!)!;
        var registration = assembly.GetTypes().Single(static type => type.Name == "CompilerHarnessRegistration");
        var create = registration.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(static method => method.Name == "CreateToolHarness" && method.GetParameters().Length == 3);
        return ((IEnumerable<AIFunction>)create.Invoke(null, [harness, null, null])!).ToDictionary(static f => f.Name, StringComparer.Ordinal);
    });

    public static ToolGraphCompilerCatalog Instance { get; } = new();

    public AIFunction? Find(string name) => Tools.Value.GetValueOrDefault(name);
}

/// <summary>Compiles plans written as step lists and renders the compilation as the text the golden files hold.</summary>
internal static class ToolGraphCompilerHarness
{
    public static JsonElement Plan(string steps, string tail = "")
    {
        using var document = JsonDocument.Parse("{\"steps\":[" + steps + "]" + tail + "}");
        return document.RootElement.Clone();
    }

    /// <summary>Checks the plan (it must be valid) and compiles it.</summary>
    public static ToolGraphCompilation Compile(string steps, string tail = "", ToolGraphConfig? config = null)
    {
        config ??= new ToolGraphConfig();
        var plan = Plan(steps, tail);
        var errors = ToolGraphPlanChecker.Check(plan, ToolGraphCompilerCatalog.Instance, config, ToolGraphPlanChecker.DefaultExcluded);
        Assert.True(errors.Count == 0, "The plan does not check: " + string.Join("; ", errors.Select(static e => $"{e.Path}: {e.Message}")));
        return ToolGraphCompiler.Compile(plan, ToolGraphCompilerCatalog.Instance, new ToolGraphCompileOptions { Config = config });
    }

    public static string Render(ToolGraphCompilation compilation)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("graph");
            using (var graph = JsonDocument.Parse(GraphConfigSerializer.SerializeConfig(compilation.Graph)))
                graph.RootElement.WriteTo(writer);

            writer.WriteStartArray("steps");
            foreach (var entry in compilation.Steps.Entries)
            {
                writer.WriteStartObject();
                writer.WriteString("path", entry.Path);
                Optional(writer, "id", entry.Id);
                writer.WriteString("node", entry.NodeId);
                writer.WriteString("kind", entry.Kind.ToString());
                writer.WriteString("place", entry.Place.ToString());
                Optional(writer, "parent", entry.ParentPath);
                if (entry.Branch is { } branch)
                    writer.WriteNumber("branch", branch);
                if (entry.Index is { } index)
                    writer.WriteNumber("index", index);
                writer.WriteString("graph", entry.GraphId);
                Optional(writer, "tool", entry.Tool);
                if (entry.Each)
                    writer.WriteBoolean("each", true);
                if (entry.Repeat)
                    writer.WriteBoolean("repeat", true);
                Optional(writer, "result", entry.ResultNodeId);
                Optional(writer, "resultKey", entry.ResultKey);
                Optional(writer, "fallback", entry.FallbackNodeId);
                if (entry.BranchNodeIds is { } branches)
                {
                    writer.WriteStartArray("branches");
                    foreach (var node in branches)
                        writer.WriteStringValue(node);
                    writer.WriteEndArray();
                }
                Optional(writer, "join", entry.JoinNodeId);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WritePropertyName("schedule");
            WriteSchedule(writer, compilation.Schedule);

            writer.WriteStartObject("show");
            foreach (var (node, show) in compilation.Show.OrderBy(static p => p.Key, StringComparer.Ordinal))
            {
                if (show.All)
                    writer.WriteBoolean(node, true);
                else
                {
                    writer.WriteStartArray(node);
                    foreach (var path in show.Paths)
                        writer.WriteStringValue(path);
                    writer.WriteEndArray();
                }
            }
            writer.WriteEndObject();

            writer.WriteStartArray("notices");
            foreach (var notice in compilation.Notices)
                writer.WriteStringValue(notice);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray()).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }

    private static void Optional(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
            writer.WriteString(name, value);
    }

    private static void WriteSchedule(Utf8JsonWriter writer, ToolGraphSchedule schedule)
    {
        writer.WriteStartObject();
        writer.WriteStartArray("waves");
        foreach (var wave in schedule.Waves)
        {
            writer.WriteStartObject();
            writer.WriteNumber("wave", wave.Index);
            writer.WriteStartArray("steps");
            foreach (var step in wave.Steps)
            {
                writer.WriteStartObject();
                writer.WriteString("step", step.Step);
                if (step.Waits.Count != 0)
                {
                    writer.WriteStartArray("waits");
                    foreach (var wait in step.Waits)
                        writer.WriteStringValue(wait);
                    writer.WriteEndArray();
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        if (schedule.Nested.Count != 0)
        {
            writer.WriteStartObject("inside");
            foreach (var (group, nested) in schedule.Nested.OrderBy(static p => p.Key, StringComparer.Ordinal))
            {
                writer.WritePropertyName(group);
                WriteSchedule(writer, nested);
            }
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }

    /// <summary>
    /// Compares the rendered compilation with <c>Golden/{name}.json</c>. Setting <c>HPD_TOOLGRAPH_GOLDEN=update</c> rewrites the
    /// files instead (off by default); a missing file fails the test.
    /// </summary>
    public static void AssertGolden(string name, ToolGraphCompilation compilation, [CallerFilePath] string source = "")
    {
        var path = Path.Combine(Path.GetDirectoryName(source)!, "Golden", name + ".json");
        var actual = Render(compilation);
        if (System.Environment.GetEnvironmentVariable("HPD_TOOLGRAPH_GOLDEN") == "update")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, actual);
            return;
        }
        Assert.True(File.Exists(path), $"The golden file {path} is missing; run with HPD_TOOLGRAPH_GOLDEN=update to write it.");
        Assert.Equal(File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal), actual);
    }
}
