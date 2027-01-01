# HPD Environment Host Process

`HPD-Environment.HostProcess` executes sandboxed processes directly on the
current host. It owns runtime-host and execution-unit identity, process launch,
and the initial host-path content-projection behavior. The operating system's
sandbox around each process comes from `HPD-Environment.Sandboxing`.

## Agent environment

```csharp
using HPD.Environment.HostProcess;

builder.WithEnvironment(new LocalEnvironment(workspacePath));
```

`LocalEnvironment` gives the runtime's agents live host directories. Give an
agent `UseEnvironment(e => e.Files(readOnly: true))` for a workspace that its
file tools and sandboxed processes can only read.

What runs in it does not get the application's environment variables, because
they often hold keys. It has basic ones such as `PATH` and `HOME`, and those
its own command or a service's program names. List others that a build needs by name:

```csharp
new LocalEnvironment(workspacePath) { Variables = { "JAVA_HOME", "DOTNET_ROOT" } };
```

This goes for commands, also ones allowed to run without the sandbox, for services,
desktops and MCP servers. Behind a company's proxy, `HTTPS_PROXY` and
`SSL_CERT_FILE` may have to be listed too.

## Security posture

- macOS uses Seatbelt through `sandbox-exec` when dependency checks pass.
- Linux uses bubblewrap, namespaces, seccomp, and provider-mediated networking
  when the required kernel and executable features are available.
- Windows uses a container of Windows 11 where there are any, and an AppContainer
  elsewhere. Which one it is needs no setting:

  | | Container | AppContainer |
  | --- | --- | --- |
  | Needs | Windows 11 24H2 or later, kept up to date | nothing |
  | Git, Node.js, npm, Python, .NET, PowerShell | work | only after an administrator has run `hpd-session-launcher sandbox setup` once |
  | Programs that start others and read what they say (`child_process`, `multiprocessing`) | work | often wait for ever |
  | The folders above a project | the names in them can be seen | only that they are there |
  | Access lists of the granted folders | unchanged | an entry for the sandbox, taken back at its end |

  In a container a program that connects to a port of `127.0.0.1` where nobody
  listens is not refused at once: Windows tries for 21 seconds.

  Both have no network but among their own programs, and one way out, to the
  filter. Git Bash works in neither. Apps with windows, such as
  a full browser or the programs of a desktop, always get an AppContainer.
- For either of them network egress must be blocked or filtered, filesystem rules
  and authority bindings must be empty, TLS interception and interactive features
  must be disabled, and the process violation action must be `ObserveOnly`.
  Unsupported policies fail capability admission unless provider-degraded
  execution is explicitly allowed; degraded execution has no OS filesystem,
  network, or process-tree confinement.
- Agent permissions remain a separate decision layer. This provider enforces
  the compiled Environment isolation plan and does not inspect Agent prompts,
  tools, or conversation state.
- A host-path projection cannot be remapped to a different destination path.
  Writable host-path projections require explicit direct-source mutation
  authorization.

## Provider identity

```text
hpd.execution.host-process
```

The provider supports the common `RuntimeHost`, `ExecutionUnit`,
`ProcessInvocation`, `ProcessIsolation`, and `ContentProjection` contracts.
Feature support is reported through `ProviderCapabilityReport`; required
unsupported capabilities make the request fail before anything is created.

## Lifecycle

1. Ensure the current host as a logical `RuntimeHost`.
2. Ensure a logical `ExecutionUnit` attached to that host.
3. Compile and apply the requested isolation policy when a process starts.
4. Return the process handle and bounded output.
5. Stop and delete processes, projections, the execution unit, and the host in
   dependency order.
