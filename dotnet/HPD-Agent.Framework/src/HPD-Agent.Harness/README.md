# Write a harness

A harness is a class with tools for an agent. This is a whole one:

```csharp
using HPD.Agent;
using HPD.Agent.Middleware;
using HPD.Environment.Contracts;

[UsesEnvironment(EnvironmentFeatureIds.Files, EnvironmentFeatureIds.Commands)]
public sealed class GitToolHarness
{
    [AIFunction]
    [AIDescription("Shows what was changed.")]
    public async Task<string> Changes(FunctionExecutionContext context, CancellationToken cancellationToken)
    {
        var result = await context.Environment.RunAsync("git", ["status", "--short"], cancellationToken: cancellationToken);
        return result.Succeeded ? result.Output : $"git failed: {result.Error}{string.Join(" ", result.Notes)}";
    }
}
```

An agent gets it with `new AgentConfig().WithToolHarness<GitToolHarness>()`, and the application gives the runtime an environment with `WithEnvironment(...)`.

## The one rule

**Use `context.Environment`, and never `System.IO.File`, `Directory` or `Process.Start`.** Those work on the computer of the application. The agent may work in a container or in a virtual machine, and in a sandbox that keeps it from
your other files. `context.Environment` is where the agent works, with the rights it has, and nothing more.

The compiler warns you (`HPDENV001`) when a class with `[UsesEnvironment]` does it all the same, and names what to use instead. It sees the harness and the types inside it, and not the other classes it calls.
Now and then a harness does mean the computer of the application, for a file of its own. Say so there:

```csharp
#pragma warning disable HPDENV001 // the license is a file of the application
var license = File.ReadAllText(licensePath);
#pragma warning restore HPDENV001
```

`[UsesEnvironment]` says what the harness cannot work without. An agent that does not get it is refused when the runtime is built, and not in the middle of a run.
The compiler warns you (`HPDENV002`) when a harness uses `context.Environment` and does not say so: it would work only beside another harness that has the attribute.

## Commands

| | |
|---|---|
| `RunAsync("git", ["status"])` | runs a program and waits for its end |
| `StartAsync("npm", ["run", "dev"])` | starts a program that stays |
| `PrepareCommand(...)` | what `RunAsync` would start, for the full API |

- Arguments go to the program as they are. No shell reads them, so nobody can smuggle a second command into one. When you want a shell, run one: `RunAsync("sh", ["-c", script])`.
- **A program that fails is no exception.** Look at `Succeeded`, `ExitCode`, `Output` and `Error`. `Ended` says how it ended, and `Notes` has what the environment says, such as why a program could not be started.
- After two minutes it is ended. `new() { Timeout = TimeSpan.FromMinutes(10) }` gives it more, `Timeout.InfiniteTimeSpan` all the time there is.
- `CommandOptions` also has the folder, input, variables, and how much output is kept.

A program that stays:

```csharp
await using var server = await context.Environment.StartAsync("npm", ["run", "dev"], cancellationToken: cancellationToken);
await server.WaitForOutputAsync("ready", cancellationToken);
await server.WriteAsync("r\n", cancellationToken);
var end = await server.StopAsync(cancellationToken);
```

It ends when it is disposed, so `await using` is all you need. One that is to go on after the tool has answered belongs to an operation: `context.StartOperationAsync`.

## Files

| | |
|---|---|
| `ReadTextAsync("src/a.cs")` | the text, or null when the file is not there |
| `WriteTextAsync("src/a.cs", text)` | writes the file, whatever was in it |
| `EditTextAsync("src/a.cs", text => text.Replace("a", "b"))` | changes a file, and does not overwrite what somebody else changed in between |
| `ListAsync("src")`, `SearchAsync("TODO")` | what is there. `Status` says when the list is not complete |

Paths are below the folder the agent works in. `@docs/a.md` is a file in another folder of the agent, by the folder's name. A path outside is refused.
A program needs the full path as it is there: `context.Environment.ExecutionPath("src/a.cs")`.

Binary files, parts of large files and searches with patterns: `context.Environment.Files!.Store`, with `ResolvePath` for the address.

## Services and the desktop

`await context.Environment.OpenServiceAsync<IDatabase>()` gives what the application has declared in `environment.Services`, started when it was not. Say that you need it: `[UsesEnvironment("database")]`.
`context.Environment.Desktop` is the desktop, when the agent has one.

## When the agent has less

`context.Environment` throws when the agent has no environment at all. `context.TryGetEnvironment(out var environment)` asks first. `Files`, `Commands` and `Desktop` are null when they were not given.

Middleware (`HookContext`) and permission policies (`PermissionEvaluationContext`) have `Environment` too, null when there is none. `EnvironmentName` tells two environments apart, for a permission that is saved.

## Test it

Give the runtime a `LocalEnvironment` with a temporary folder, and call the agent. What works there works in `DockerEnvironment` as well: the same tests run against every environment.
