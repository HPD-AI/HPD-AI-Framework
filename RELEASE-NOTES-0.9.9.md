# HPD-Agent 0.9.9

HPD-Agent 0.9.9 continues pre-1.0 development. It changes the public API, the run wire format, the hosted HTTP API, the generated TypeScript client, and the HPD-Graph condition syntax. No removal or rename has an alias, shim, or migration tool. See the changelog for the full lists.

## Highlights

- **An environment is a place where agents work.** The application gives the runtime one, and every agent in it works there with its own rights: `new AgentRuntimeBuilder().WithEnvironment(new LocalEnvironment("."))`, `new DockerEnvironment(...)`, or `AppleVirtualizationEnvironment` for a Linux guest on a Mac. It holds folders, sandboxes, desktops, programs, and services such as a database.
- **The operating system's sandbox works in all of them**, with limits for files and internet (`SandboxInternet.Only("example.com")`) for each agent: on Linux, macOS and Windows, and inside a container or guest.
- **A harness is also the permission.** An agent gets what its harnesses need, and is refused when the runtime is built if the environment does not have it. `UseEnvironment` takes some of it away, or names another place.
- **A harness is a few lines.** `await context.Environment.RunAsync("git", ["status"])` runs where the agent works, the same in every environment. `ReadTextAsync`, `EditTextAsync`, `StartAsync` and `OpenServiceAsync<T>` go with it. See [Write a harness](dotnet/HPD-Agent.Framework/src/HPD-Agent.Harness/README.md).
- **Agents can use desktop apps.** The new package `HPD-Agent.ToolHarness.Computer` reads what is on the screen from the system's accessibility and acts on it, on Linux, Windows and macOS: `new AgentConfig().WithToolHarness<ComputerToolHarness>()` and a desktop in the environment.
- **Language servers, debuggers and build tools work in the sandbox**, with a place for what they download. Windows needs to be prepared once by an administrator: `hpd-session-launcher sandbox setup`.
- **Local MCP servers run where their agent works**, in a sandbox of their own, and no longer see the application's environment variables.
- **One settings type per setting.** The agent definition, a run, subagents, workflows, harnesses and middleware use the same record, and a run changes exactly the members marked `[RunConfig]`.
- **Calls carry video**: camera and shared screen with its sound, for browsers and LiveKit, in several sizes, with an avatar's voice and picture in step. `CallBridge` joins any two calls with everything they have.
- **HPD-Graph conditions are expressions** with references (`${ticket.status}`), join modes, polling loops and enforced retry limits.
- **Evaluations can be trusted as a gate.** `MustAlwaysPass` fails when an agent or an evaluator failed, a metric says itself whether it is good, and a sandbox that did not start is not taken for the agent's failure.
- **Decision clients** (`IDecisionClient`) are a new provider family, with `HPD-Agent.Providers.TypeSafe`.
- **Each request is read from the provider's cache** up to where the last one ended, because what was sent to the model is only added to.

## Breaking changes and migration

1. **Replace `WithSandbox` by an environment.** There is no other way to give agents files or commands.

   ```csharp
   // 0.9.8: new AgentRuntimeBuilder().WithSandbox(...)
   var runtime = await new AgentRuntimeBuilder()
       .WithEnvironment(new LocalEnvironment("."))
       .WithPermissions()
       .AddAgent("coder", new AgentConfig().WithToolHarness<CodingToolHarness>(), isDefault: true)
       .AddAgent("reviewer", new AgentConfig().WithToolHarness<CodingToolHarness>()
           .UseEnvironment(e => e.Files(readOnly: true).Commands(false)))
       .BuildAsync();
   ```

   A harness that needs files, commands or a desktop is refused in a runtime without an environment. A client no longer chooses the sandbox of a run: `AgentRunConfig.Workspace` and `workspace` in the HTTP API are gone.
2. **List the variables that commands need.** What runs in an environment no longer gets the application's environment variables, only basic ones such as `PATH` and `HOME`. Name others: `new LocalEnvironment(".") { Variables = { "MY_SETTING" } }`. The same goes for local MCP servers, which get those in their `environment`.
3. **Check where your MCP servers run.** A local one needs its program where its agent works, for example Node in the container. To run one on the application's machine, allow it by name in code: `WithMcpOptions(o => o.AllowOnHost("github"))`.
4. **Use `context.Environment` in your own harnesses**, and say so with `[UsesEnvironment(...)]`. `RuntimeWorkspaceBinding` and `RuntimeProcessExecutionBinding` are gone. The compiler warns when a harness works past the environment (`HPDENV001`) or does not declare it (`HPDENV002`).
5. **Rename the environment's files.** They are no longer called a workspace:

   | 0.9.8 | 0.9.9 |
   | --- | --- |
   | `IWorkspaceFileStore` | `IEnvironmentFileStore` |
   | `WorkspacePath` | `EnvironmentPath` |
   | `WorkspaceFileInfo`, `WorkspaceSearchRequest`, and the other `Workspace…` types of files | `EnvironmentFileInfo`, `EnvironmentSearchRequest`, `Environment…` |
   | `WorkspaceRootBinding`, `WorkspaceRootId` | `EnvironmentFolder`, `EnvironmentFolderId` |
   | `SandboxWorkspaceRequest`, `Workspaces` of a sandbox request | `SandboxFolderRequest`, `Folders` |
   | `SandboxServiceRequest`, `SandboxServiceState`, `ISandboxServiceMonitor`, and the other `SandboxService…` types | `SandboxProcessRequest`, `SandboxProcessState`, `ISandboxProcessMonitor`, `SandboxProcess…` |
   | `HPD.Environment.HostProcess`: `SandboxDefaults`, `PathNormalizer`, `SandboxIsolationManager` | `HPD.Environment.Sandboxing` |
   | `HPD.Agent.Sandbox`: `SandboxCapabilityAdmission` and the others that open a sandbox | `HPD.Environment.Runtime` |

6. **Look at the result for a missing program.** A process whose program is not there ends with `ProcessCompletionKind.FailedToStart` and the reason in `Diagnostics`, in every environment. It was an exception or exit code 127.
7. **Handle the environment's errors.** They have the category `ErrorCategory.Environment` (was `Unknown`), and `MessageTurnErrorEvent.ErrorCode` says which, such as `environment_lost`. They are not tried again.
8. **Move to one settings type.** `ToolOutputConfig` is `ToolOutputSettings`, `VoiceConfig` is `VoiceSettings`, and every `*Overrides` and `*RunPolicy` type is gone. Mark what a run may change in your own settings with `[RunConfig(Combine.Replace | Narrow | Subset)]` in place of `[RunOverridable]`. The changelog has the full list.
9. **Update run documents.** `systemInstructions` is an object (`{ "text", "append" }`), `toolSelection` is `tools`, `permissions.overrides` is `security.permissionOverrides`, and `coalesceDeltas` is `streaming.coalesceDeltas`. Enums are camel-case strings. An unknown or repeated member is refused with a code and its path. Regenerate clients.
10. **Rewrite graph conditions** as expressions (`Edge.When`, in files `when`). A condition that cannot be evaluated stops the run and is no longer taken as false.
11. **Keep workflow and agent permissions apart.** A workflow's shared run settings refuse the `security` section.
12. **Check filters for user messages.** A message written with `AppendUserMessageAsync` runs no turn hooks; check it in `BeforeInputAsync`. Notifications have the `User` role and the source `BackgroundNotification`: check `GetSource()`, not the role, for what the user said.
13. **Run your evaluations again.** A batch that was green can now report violations. Metrics are named by the ids of `EvaluatorCatalog` (`tool-was-called:search`), dataset files use the same ids, and a number that nobody called good or bad no longer passes from 0.5 on: say `AtLeast(0.7)` or `AtMost(...)`. Two checks of one run with the same name are refused; `As` names one. Runs that were not tested, such as when a sandbox did not start, fail the gate unless `AllowedInfrastructureErrors` allows a share of them. `HallucinationEvaluator` passes when nothing is contradicted; it was the wrong way round. A report has one list, `Runs`, in place of `Cases` and `Failures`, and `ThrowIfFailed()` replaces `ThrowIfPolicyViolations()`. It also throws when nothing passed or failed, so a batch that only measures does not call it. `EvalEnvironment.Agent` is `Runtime`. Stored scores and live evaluation change once more in the next version.
14. **Update calls.** `AudioBridge` is `CallBridge`. `WebRtcCall` descriptions are `WebRtcCallDescription` with named sections. `RtpSender` members are per encoding, and `SendAsync` is `Send`. `CallAudio.CanReceive` and `CanSend` are `CallAudio.State`. LiveKit's `PublishAudioTrackAsync` is `PublishTrackAsync`, and its subscriptions are `LiveKitRoomOptions.Subscriptions`. In the TypeScript client `track` gives `{ kind, stream }`, and `stats()` has `audio`, `video` and `screen`.
15. **Allow commands again.** Commands allowed for good are saved with the names of their environment and sandbox. Rules saved by 0.9.8 no longer match.

## New packages

- `HPD-Agent.ToolHarness.Computer`, `HPD-Agent.Studio`
- `HPD-Environment.Sandboxing`, `HPD-Environment.Sandboxing.Programs`, `HPD-Environment.Containers.Docker`
- `HPD-Calls.Rtp`, `HPD-Media.Congestion`, `HPD-Media.RtpTransport`, `HPD-Media.Rtp.Video`, `HPD-Media.Rtp.Video.Sdp`
- `HPD-Video.Primitives`, `HPD-Video.Codecs`, `.Codecs.Vpx`, `.Codecs.Vpx.Native`, `.Codecs.OpenH264`, `.Pipeline`

`HPD-Environment.HostProcess`, `HPD-Environment.Virtualization.Apple` and `HPD-Agent.ToolHarness.Computer` carry the programs they start, for each system. Nothing has to be built or downloaded.

## Retired packages

These have no 0.9.9 version and will be deprecated on NuGet.org as Legacy:

| Retired | Use instead |
| --- | --- |
| `HPD-Agent.ToolHarness.FileSystem` | `HPD-Agent.ToolHarness.Coding` |
| `HPD-Environment.HostContainers` | `HPD-Environment.Containers.Docker` |
| `HPD-Audio.Calls`, `HPD-Audio.WebRTC` | `HPD-Calls`, `HPD-Calls.WebRTC` |
| `HPD-Audio.Bridging`, `.Carriers`, `.Carriers.Twilio`, `.LiveKit`, `.Sip` | `HPD-Calls.Bridging`, `.Carriers`, `.Carriers.Twilio`, `.LiveKit`, `.Sip` |

## Known limits

- **Windows:** in the sandbox, Git Bash, `pip download`, and Python programs that start others through `multiprocessing` or `asyncio` do not work. Go's language server `gopls` does not either.
- **Podman** cannot give a running container a network, so sandboxes in it have no internet. Use Docker.
- **macOS:** an offline restore of npm or NuGet packages needs `npm_config_cache` or `NUGET_PACKAGES` to point at the existing cache.
