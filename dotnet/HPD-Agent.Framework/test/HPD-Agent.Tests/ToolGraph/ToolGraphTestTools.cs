using System.Reflection;
using HPD.Agent.Tests.SourceGenerator;
using HPD.Agent.ToolGraph;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>Real generated tools (with declared result shapes) behind a fake plan-checker catalog.</summary>
internal sealed class ToolGraphTestCatalog : IToolGraphCatalog
{
    private const string Source = """
        using System.Collections.Generic;
        using System.Threading.Tasks;
        using HPD.Agent;

        namespace PlanTools;

        public enum BuildState { Succeeded, Failed }
        public sealed record Issue(string Id, string Title, IReadOnlyList<string> Labels);
        public sealed record Page { public required IReadOnlyList<Issue> Items { get; init; } public int Total { get; init; } }
        public sealed record Build { public BuildState Status { get; init; } public string? Url { get; init; } }
        public sealed record Done(string Id);
        public sealed record TestResults(int Passed, int Failed);
        public sealed record BuildLogs(string Text);
        public sealed record Owner(string Name, string Email);
        public sealed record Work(string Id, Owner Owner, int? Estimate, System.DateTimeOffset Due);

        [System.Text.Json.Serialization.JsonPolymorphic(TypeDiscriminatorPropertyName = "action")]
        [System.Text.Json.Serialization.JsonDerivedType(typeof(MoveChange), "move")]
        [System.Text.Json.Serialization.JsonDerivedType(typeof(RenameChange), "rename")]
        public abstract record ChangeRequest;
        [AIFunctionAction("move")] public sealed record MoveChange(string Id, int Row) : ChangeRequest;
        [AIFunctionAction("rename")] public sealed record RenameChange(string Id, string Title) : ChangeRequest;

        public partial class PlanHarness
        {
            [AIFunction(ReadOnly = true)] public Task<Page> SearchIssues(string query, string? state = null) => Task.FromResult(new Page { Items = [] });
            [AIFunction(ReadOnly = true)] public Task<Build> GetBuildStatus(string buildId) => Task.FromResult(new Build());
            [AIFunction(ReadOnly = true)] public Task<TestResults> GetTestResults(string buildId) => Task.FromResult(new TestResults(1, 0));
            [AIFunction(ReadOnly = true)] public Task<BuildLogs> GetBuildLogs(string buildId, int tail = 100) => Task.FromResult(new BuildLogs(""));
            [AIFunction(ReadOnly = true)] public Task<IReadOnlyList<Work>> ListWork() => Task.FromResult<IReadOnlyList<Work>>([]);
            [AIFunction] public Task<Done> AddComment(string id, string text) => Task.FromResult(new Done(id));
            [AIFunction] public Task<Done> SetLabels(string id, IReadOnlyList<string> labels, int priority = 1) => Task.FromResult(new Done(id));
            [AIFunction] public Task<Done> CloseAll(IReadOnlyList<string> ids) => Task.FromResult(new Done(""));
            [AIFunction] public object Raw() => 1;
            [AIFunction] public Task<Done> Change(ChangeRequest request) => Task.FromResult(new Done(""));
            [AIFunction(Name = "execute_tool_graph")] public Task<Done> Self(string steps) => Task.FromResult(new Done(""));
            [AIFunction] public Task<Done> Parent(string message) => Task.FromResult(new Done(""));
            [AIFunction] public Task<Done> Secret(string message) => Task.FromResult(new Done(""));
        }
        """;

    private static readonly Lazy<IReadOnlyDictionary<string, AIFunction>> Tools = new(() =>
    {
        var assembly = GeneratedContractAssembly.Load(Source, new global::HPDToolSourceGenerator().AsSourceGenerator());
        var harness = Activator.CreateInstance(assembly.GetType("PlanTools.PlanHarness", throwOnError: true)!)!;
        var registration = assembly.GetTypes().Single(static type => type.Name == "PlanHarnessRegistration");
        var create = registration.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(static method => method.Name == "CreateToolHarness" && method.GetParameters().Length == 3);
        return ((IEnumerable<AIFunction>)create.Invoke(null, [harness, null, null])!).ToDictionary(static f => f.Name, StringComparer.Ordinal);
    });

    public static ToolGraphTestCatalog Instance { get; } = new();

    public AIFunction? Find(string name) => Tools.Value.GetValueOrDefault(name);
}
