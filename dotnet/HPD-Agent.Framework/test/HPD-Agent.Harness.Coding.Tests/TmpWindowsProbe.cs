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
        File.WriteAllText(Path.Combine(dir.FullName, "find1.cmd"), "@echo off\r\nfor %%i in (gopls.exe gopls.cmd python3.exe yarn.cmd ruby.exe) do echo [%%~$PATH:i]\r\n");
        File.WriteAllText(Path.Combine(dir.FullName, "find2.cmd"), "@echo off\r\nfor %%i in (gopls python3 yarn ruby) do for %%d in (\"%PATH:;=\" \"%\") do for %%e in (.exe .cmd .bat) do if exist \"%%~d\\%%i%%e\" echo %%~d\\%%i%%e\r\n");
        Directory.CreateDirectory(Path.Combine(dir.FullName, "bin")); File.WriteAllText(Path.Combine(dir.FullName, "bin", "gopls.cmd"), "@echo off\r\necho used> \"%~dp0used\"\r\ngopls %*\r\n");
        string[] commands = ["cmd /c ver", "cmd /c find1.cmd", "cmd /c find2.cmd", "where.exe cmd", "where.exe git", "where.exe /R " + go + " gopls.exe", "cmd /c dir " + go, "cmd /c if exist " + go + "\\gopls.exe echo there",
            "cmd /c echo %PATH%", "cmd /c bin\\gopls.cmd version", "& " + Path.Combine(dir.FullName, "bin", "gopls.cmd") + " version", "cmd /c dir C:\\Users", "node --version", "npm --version", "cmd /c node --version", "cmd /c npm --version", "Get-Command gopls,node | fl Source",
            "$env:PATH"];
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
