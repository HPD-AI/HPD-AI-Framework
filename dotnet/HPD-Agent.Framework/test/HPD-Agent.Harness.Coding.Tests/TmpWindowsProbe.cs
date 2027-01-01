using System.Runtime.CompilerServices; using System.Text.Json; using HPD.Agent.Permissions; using HPD.Agent.Tests.Shared; using HPD.Agent.ToolHarness.Coding.Tests; using HPD.Environment.Runtime; using Microsoft.Extensions.AI; using Xunit; using Xunit.Abstractions;
namespace HPD.Agent.Harness.Coding.Tests;
public sealed class TmpWindowsProbe(ITestOutputHelper o)
{
    [Fact]
    public async Task Look()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory("hpd-tmp-");
        string home = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), go = Path.Combine(home, "go", "bin");
        File.WriteAllText(Path.Combine(dir.FullName, "t.cmd"), "@echo off\r\necho one> \"%~dp0used\"\r\necho two\r\ngopls version\r\necho three %errorlevel%\r\n");
        string[] commands = ["cmd /c ver", "cmd /c gopls version", "cmd /c t.cmd", "cmd /c \"echo x > nul & echo code %errorlevel%\"", "cmd /c \"echo x > nul && echo good || echo bad\"", "cmd /c \"type nul && echo good || echo bad\"",
            "'x' > $null; $?", "python3 -c \"open('nul','w')\"", "python3 -c \"open('nul','r')\"", "python3 -c \"import os;print(os.environ['PATH'])\"", "where.exe gopls", "where.exe python3", "where.exe ruby",
            "cmd /c \"echo %PATH%\"", "(Get-Acl \\\\.\\nul).Sddl", "git --version", "npm --version", "Get-Command node | fl Source"];
        var script = new S(commands);
        var environment = RealTools.Environment("here", dir.FullName);
        o.WriteLine(string.Join("\n", environment.Programs.Select(p => $"{p.Key}: {p.Value.Path} [{string.Join(",", p.Value.Commands.Take(12))}]")));
        await using (var runtime = await new AgentRuntimeBuilder(ScriptedProvider.Composition(script)).WithEventComposition(CodingEventTestCodec.Composition).WithPermissions(AuthorizationMode.Bypass)
            .WithEnvironment(environment).AddAgent("c", new AgentConfig { Name = "c", MaxAgenticIterations = 60 }.WithToolHarness<CodingToolHarness>().WithProvider(ScriptedProvider.Key, "m", "k")).BuildAsync())
            await runtime.RunAsync("Go.", (await runtime.CreateSessionAsync()).SessionId);
        for (var k = 0; k < script.A.Count - 1; k++)
            o.WriteLine($"=== {commands[k]}\n" + System.Text.RegularExpressions.Regex.Match(script.A[k + 1].Replace("\\r",""), "\"summary\": \"(.*?)\",\\s*\"command\"", System.Text.RegularExpressions.RegexOptions.Singleline).Groups[1].Value.Replace("\\u003C", "<").Replace("\\u003E", ">").Replace("\\u0022", "\"").Replace("\\n", "\n").Replace("\\r", "") is var t && t.Length > 1800 ? t[..1800] : t);
    }
    sealed class S(string[] c) : IChatClient
    {
        int n = -1; public List<string> A = [];
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> m, ChatOptions? x = null, [EnumeratorCancellation] CancellationToken t = default)
        {
            await Task.Yield(); var i = n++;
            A = [.. m.SelectMany(q => q.Contents).OfType<FunctionResultContent>().Select(q => q.Result?.ToString() ?? "")];
            if (i < 0) yield return new(ChatRole.Assistant, [new FunctionCallContent("o", nameof(CodingToolHarness), new Dictionary<string, object?>())]);
            else if (i < c.Length) yield return new(ChatRole.Assistant, [new FunctionCallContent("c" + i, "ExecuteCommand", new Dictionary<string, object?> { ["request"] = new Dictionary<string, object?> { ["action"] = "run", ["command"] = c[i] } })]);
            else yield return new(ChatRole.Assistant, "done");
        }
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> m, ChatOptions? x = null, CancellationToken t = default) => throw new NotSupportedException();
        public object? GetService(Type t, object? k = null) => null; public void Dispose() { }
    }
}
