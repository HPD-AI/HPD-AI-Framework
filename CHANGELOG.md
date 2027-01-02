# Changelog

All notable changes to the HPD AI Framework are documented in this file.

## Unreleased

### Highlights

- **Browser calls carry the sound of a shared screen** (contract 3.3.0): `call.ScreenAudio` receives a tab's or a window's sound in stereo and `call.PlayScreenAsync` plays sound and picture in step. It is on wherever video is on (`RtpVideoOptions.ScreenAudio`), apart from the voice: no phone keys, no speech detection. An offer names its sections (`sections`: `voice`, `camera`, `screen`, `screenAudio`). `WebRtcTransceiver.SetFormatParameters` states `a=fmtp` parameters for one section. The TypeScript client (0.3.0) names its sections, shares a screen with its sound unless told not to (`shareScreen({ audio: false })`, or a stream of the page's own), and plays the server's in an element of its own; its kinds are `audio`, `video`, `screen` and `screenAudio`.
- **A call's picture can be ended, and a call says what the other side asks of it.** `CallVideo.EndPicture()` drops what waits and shows no picture until the next frame written: a LiveKit track is muted, and a browser page is told over the data channel `hpd` (`video-picture`), where the TypeScript client's `track` event gives a null stream and then the stream again. `CallVideoState.PeerRequest` is the other side's wish: a page's receive request, or the largest size a LiveKit room watches. The room client adds `LiveKitLocalTrack.LargestWatchedEncoding`. For call kinds, `CallVideoRoute` adds `SetPeerRequest`, `AttachPictureEnded`, `AttachSourceReduced` and a `forgetPicture` argument to `AttachSender`, `RtpVideoChannel` takes a `pictureEnded` callback, and `VideoPipeline.ForgetPicture` is new. For bridges, `CallBridgeLeg` takes a call for one bridge and `PairClock` keeps a picture in step with its sound.
- **Two calls can be joined with everything they have.** `CallBridge` (`HPD-Calls.Bridging`) passes the voice, the camera, the shared screen and its sound between any two calls, wherever both carry them, also when one turns something on later: `CallBridgeOptions.Media` says which. A picture waits until the sound of its moment has left, ends on the other side when it ends, and no more of it is asked of the sender than the other side watches. A running playback goes first, a second bridge on a call is refused, and `ICallBridgeTap` lends what passes. The other page must ask to receive video to be shown any. The `listen-to-tab.cs` example is an agent that hears a shared browser tab apart from the person's voice.
- **A browser call comes back from more.** A call whose page lost its network waits for it `WebRtcCallOptions.ReconnectTimeout` (30 s) and sends no RTP meanwhile: playbacks go on where they were, and pictures start again with a keyframe. The TypeScript client opens a camera or microphone again when its device is gone, unless the permission was taken away; says so when the system mutes one for a while (`interrupted` on `local`); asks for no pictures while the page is hidden (`pauseWhenHidden`); and tries to reconnect at once when the browser is online again. When the server no longer has the call it starts a new one and raises `restarted`.
- **Video loses no picture after a gap in its source.** A picture that came more than one interval late made the limit of the frame rate (`VideoSendOptions.MaxFrameRate`, `VideoReceiveRequest.MaxFrameRate`) skip the next one that came on time. The limit now holds the average, and a source that was late may catch up 250 ms.
- **A phone hears uneven sound without holes.** Where a call sends silence while nothing is written (`RtpIdleFill.Silence`, SIP's default), sound that came in unevenly, as a browser's through a bridge, got 20 ms of silence for every late frame. The first such hole now leaves the sound a packet behind, and that is kept for the next late frames.
- **A lossy network no longer stops a browser call for seconds.** A call stops sending while its path gives no answer, and two lost consent checks were enough to look like that: checks meant for every 3 s went every 4. They now go on time, and every half second as soon as an answer is missing. Picture and sound stood still for about 3 s otherwise.
- **A browser call survives its connection** (contract 3.4.0). A call waits `WebRtcCallOptions.ReturnTimeout` (60 s) for a page that lost its network, or whose connection broke, and the page comes back to **the same call** over a new connection: its handler, an agent's conversation, a playback and a `CallBridge` go on. Before, the page got a new call after 30 s, in Firefox often sooner, and a bridge hung up the other person. The page proves that the call is its own with a token (`resume_token`), and HPD's client sends it with every request; the server then refuses one without it (`resume_denied`, 403). New: `WebRtcCall.ReturnAsync` and `CanReturn`.
  - **Breaking:** an id of a call that is gone is not taken from the client: the new call has one the server makes. A `connection_lost` refusal is HTTP 409. A fatal DTLS alert no longer ends a call as a hang-up.
  - What the page set on a sender of `peerConnection` (a bitrate limit, `degradationPreference`) goes on with the new connection. Before, it was lost, and Chrome then sent a camera of 320x180 where it had sent 1280x720.
- **A bridge shows no frozen picture of a person who is away.** Their camera and screen end at the other side when their call is `Disconnected`, and come back with them.
- **The browser client does not give up for good.** After two minutes of tries it ignored that the network was back. The browser being online, or the page waking or being seen, now starts them anew. The waits are random around their length, so that pages that lost the same server do not all return at once, and `stats().reconnects` says what happened.
- A call without a network ends when its 30 seconds (`ReconnectTimeout`) are over, not up to half a second later.
- **Sound and picture stay in step after a stall of the server.** Sound that is more than 60 ms late goes on later instead of catching up, and the other side only learned of it with the next regular sender report; until then it played the picture out of step by the length of the stall. The report now goes at once (`RtpSender.RequestSenderReport()`, at most four a second).
- A connection that was gone for a while no longer ends reduced-size RTCP for the rest of the call. Repeated NACKs count against the peer only once it has reported on RTCP sent after them.
- **The bandwidth is shared out while a sender is added.** That step could fail with a logged `ArgumentException` and was skipped once. New: `BitrateAllocator.TryAllocate`.
- **LiveKit calls carry video.** `LiveKitCallOptions.Video` (null by default, which keeps calls audio): `call.Video` is the participant's camera and `call.Screen` their screen share, and what the call writes is published with its first frame, with one codec. The receive request and an unread video go to the server as `UpdateTrackSettings`; a muted track leaves `CanReceive` false; tracks are published and subscribed again after a rejoin, and a still picture comes back without being written again. Received voice and picture have `CaptureTime`, on one line in a room created with `sync_streams`; without it a LiveKit server names each track's RTCP source by track, and only one of a participant's tracks has it.
- **LiveKit pictures go out in several sizes.** A camera is published in up to three sizes and a screen in up to two, by the size of its first frame, and again as a new track when what is written has outgrown them for 2 s. The server asks for the sizes somebody watches and the rest are not sent; `CallVideoState.SendPause` is `NotWatched` when nobody watches. The room client adds `LiveKitVideoSize`, `LiveKitLocalTrack.IsWatched` and `LiveKitLocalTrackWatchedChangedEvent`.
- **A broadcast to a LiveKit room**: `LiveKitRoom.OpenBroadcastAsync` gives a `LiveKitRoomBroadcast`, a call that only sends, whose tracks every selected participant and recorder may subscribe to, encoded once for any number of viewers. Its tracks are named `hpd-broadcast`; the `livekit-broadcast.cs` example shows a page taking them by that name.
- **The LiveKit room client does video**: `LiveKitVideoTrackOptions`, subscriptions of cameras and screen shares, `SetTrackSettingsAsync` (`LiveKitTrackSettings`), `LiveKitRemoteTrackMutedEvent` and `LiveKitTrackStreamStateChangedEvent`. With video codecs it asks the server to pause pictures a link cannot carry (`subscriber_allow_pause`). A server joined over one peer connection pauses without saying so; the call finds that out from `LiveKitRoomConnection.IsReceiveBandwidthLimited` and `VideoPipeline.ReceivedMediaPackets` (both new; the second does not count padding).
- Two new examples: `livekit-avatar.cs`, a face and a voice in step broadcast to a room, and `livekit-watch-screen.cs`, an agent that watches a shared screen at one picture a second.
- HPD-RealtimeMedia sends and receives video over an `RtpTransport` with `VideoPipeline` (`HPD-Video.Pipeline`): VP8 by default, H.264 with an OpenH264 library the application supplies. There is no scalable video coding.
- **A browser call sends only the video that is wanted, both ways** (contract 3.2.0). A call with video has the data channel `hpd` (negotiated, id 100), over which each side says what it wants of the other's camera and screen: the call sends `call.Video.ReceiveRequest` and whether the video is read, and the page's `call.setVideoRequest` sets the size, frame rate and pause of what the call sends (`SendPause = Requested`). An audio call's SDP is unchanged. The page's own data channels get no answer. The TypeScript client also has `setReceiveVideo` and `setReceiveAudio`, which change during a call what it receives, without an ICE restart.
- **Browser calls carry video**: a camera (`call.Video`) and a screen share (`call.Screen`), both ways, VP8, off by default. Turn it on with `RealtimeMediaDefaults.WebRtc with { Video = RealtimeMediaDefaults.Video }` or, for an ASP.NET Core route, `WebRtc:Video:Enabled` (with `MaxFrameRate` and `MaxBitrate`). A call may be video only, gain or lose audio, camera and screen by renegotiation, and renegotiate before it connects. SIP calls do not carry video.
- **An avatar's voice and picture play in step** with `call.PlayAsync(audio, video)`: each frame's `CaptureTime` counts from the first audio sample of that playback, and the frame leaves when its sample does. `BoundedVideoFramePipe.WriteAsync` waits for room, for a renderer faster than real time.
- **The TypeScript client** (`@hpd/realtime-media-client`) captures and plays camera and screen: `camera`, `receiveVideo`, `videoElement`, `screenElement`, `setCamera`, `setMicrophone`, `shareScreen` and `startPlayback`.
- The video packages are packable: `HPD-Video.Primitives`, `HPD-Video.Codecs`, `HPD-Video.Codecs.Vpx`, `HPD-Video.Codecs.Vpx.Native`, `HPD-Video.Codecs.OpenH264`, `HPD-Video.Pipeline`, `HPD-Media.Rtp.Video` and `HPD-Media.Rtp.Video.Sdp`. `HPD-Video.Codecs.OpenH264` ships no binary.
- **A video can be sent in several sizes from a `VideoPipeline`.** A sender with two or three encodings gets one encoder per size, each scaled from the next larger one, with one timestamp for one source frame. The largest sizes go first when the rate or the processor does not carry them, and a size the source is too small for is off. `VideoSendSizes` (new) gives the sizes and bitrates of a source, `VideoSendOptions.MaxEncodings` limits them, and `VideoPipelineOptions.KeepSizesAlive` keeps each at 15 pictures a second or more for a server that drops a quiet one. For call kinds, `RtpVideoChannel` gains `SizesFor`, an `outgrown` callback for a source that no longer fits what was published, and `keepSizesAlive`; `CallVideoRoute.AttachSourceSize` is new.
- **A still picture survives a replaced sender.** When a video moves to a new sender (a rejoin, another section), the newest picture is sent there as a keyframe without being written again; a video that had no section in between starts with the next frame written. `VideoPipeline.DisposeTakingPictureAsync` and `TrySendAgain`, and `CallVideoRoute.CarryPicture`, `PictureMark` and `ForgetPicture`, are new for call kinds.
- **A call's video says what is wanted of it and why it stands still.** `CallVideo.ReceiveRequest` (`VideoReceiveRequest`: paused, largest size, highest frame rate) and `RtpVideoOptions.Receive`, `ScreenReceive` and `UnreadTimeout`; `CallVideoState.ReceivePause` and `SendPause` (`VideoPause`). `VideoPipeline.SetReceiving` pauses decoding and caps the delivered frame rate.
- **HPD says how much it can receive (REMB).** Where `goog-remb` and `abs-send-time` are negotiated for video that is received, `RtpTransport` estimates what the path to it carries from the packets' send times and tells the sender: a high value while the path is healthy, the estimate after an overload that lasts, its first values falling half a percent each so that a LiveKit server acts on it in about 1 s; when the media stops, as when a server pauses the video, a few values that settle it, so that the server does not start over. `RtpTransportStatistics.ReceiveBandwidthEstimate` and `IsReceiveBandwidthLimited` report it. `HPD-Media.Congestion` adds `ReceiveSideEstimator` and `RembPolicy`. A peer that sends transport-wide sequence numbers, as a browser does, gets transport-wide feedback as before and no REMB.
- **An environment is a place where agents work.** `AgentRuntimeBuilder.WithEnvironment(new LocalEnvironment("."))` or `new DockerEnvironment(...)` holds named folders and sandboxes; `AgentConfig.UseEnvironment(e => e.Files("docs", readOnly: true).Commands(false))` says what one agent gets of them, and is stored with its definition. What is left out is as the environment offers it. It is enforced for file operations and commands, or the definition is refused when the runtime is built or the agent is saved. Of what the agent gets, a run may only take away (`AgentRunConfig.Environment`), for itself and the subagents it starts. The environment opens when an agent with a harness marked `[UsesEnvironment]` first runs; `AgentRuntime.Environment` opens or stops it by hand.
- **A harness is also the permission.** An agent with a harness that needs a desktop, or a service such as a database, gets it from the environment without another line: `WithToolHarness<ComputerToolHarness>()` is enough. With several it gets the one named `default`; if none is, the definition names one (`UseEnvironment(e => e.Desktop("qa"))`), and the error lists them. What a definition writes holds exactly, so `Desktop(false)` still means none.
- **A runtime can have several environments.** `AddEnvironment("gpu", new DockerEnvironment(...))` adds one beside the default, and `UseEnvironment("gpu")` (`environment.name`) puts an agent there. `AgentRuntime.Environments` has them all, and each opens when it is first used. `EnvironmentPartReplacedEvent.EnvironmentName` says which one lost a sandbox.
- **A run works where its run configuration says, then where its agent does.** `AgentRunConfig.Environment` with a `Name` or `Sandbox` chooses for one run and the work it starts, and `SubAgentRunConfig.Environment` for its subagents. Otherwise the agent's definition names them (`UseEnvironment("gpu", e => e.Sandbox("train"))`). One that names neither works where the run that started it does, so a subagent stays with its caller, also after a restart, and otherwise in the default environment. Only code can choose for a run: a run configuration sent over the web API that names a place is refused (400). `MessageTurnStartedEvent.Place` says where a run works when that is not the default. A place that is gone, or lacks what the agent needs, fails the run. A session stores a conversation and knows no environment.
- **Environments, sandboxes and desktops can be added while the runtime runs**, by application code. `runtime.Environments.Add("anna", new DockerEnvironment(...))` adds a place, and `runtime.Environment.Sandboxes.CreateAsync("anna", new() { Folders = ["docs"] })` a sandbox in one (`Desktops` likewise). What is added gives nobody access: a run, or an agent saved after it, must name it. It lasts as long as the runtime. `RemoveAsync` and `DeleteAsync` refuse what was declared in code (`environment_part_declared`), and what a run or its background work uses (`environment_part_in_use`, which names them), unless `force` is set; `RestartAsync` ends what runs in a part. A folder cannot be added to an open environment: add another environment that has it.
- **A harness runs a command and works with files in one line**, in every environment and with the rights of its agent: `await context.Environment.RunAsync("git", ["status"])`, `ReadTextAsync`, `WriteTextAsync`, `EditTextAsync`, `ListAsync`,
  `SearchAsync`. `StartAsync` starts a program that stays: `WaitForOutputAsync("ready")`, `WriteAsync`, `StopAsync`, and it ends when it is disposed. `PrepareCommand` and `ResolvePath` lead to the full API.
- **`context.Environment` is what the agent was given of its environment**: files, commands, a desktop and services. Tools have it on `FunctionExecutionContext`, middleware on its hook contexts and permission policies on theirs, each with
  `EnvironmentName` and `EnvironmentId`. A tool of an agent without an environment gets an error that says so; `TryGetEnvironment` asks first. `RuntimeCapabilities` no longer has an `IAgentEnvironmentAccess`.
- **The compiler warns when a harness goes past its environment** (`HPDENV001`): a class with `[UsesEnvironment]` that uses `File`, `Directory` or `Process.Start`, or opens a file by its path in another way, works on the computer of the application. The warning names what to use instead.
- **On a Mac, stopping a command no longer risks ending the application's own terminal.** .NET 10's `Process.Kill(entireProcessTree: true)` can tell everything in the caller's process group to end as well. Commands, MCP servers, helpers and container command lines are now ended one process at a time there.
- **An environment can have services**, such as a database or a browser of your own. Derive a record from `ServiceDefinition<T>` whose `StartAsync` returns the `T` that tools get, and add it: `Services = { ["db"] = new ShopDatabase() }`. A tool opens it with `await context.Environment.OpenServiceAsync<IDatabase>()`. A service that says what it is (`Feature => "database"`) goes to every agent whose harness is marked `[UsesEnvironment("database")]`; another agent names it with `UseEnvironment(e => e.Services("db"))` (`environment.services`). It starts at its first use, is shared by the agents that may use it, and ends with the environment; one with a `Sandbox` can start programs in a sandbox of its own. A run can take services away and add none. They can be created, restarted and deleted while the runtime runs (`runtime.Environment.Services`).
- **An environment can bring programs**, which its sandboxes run by name: `environment.Programs["ffmpeg"] = "/opt/ffmpeg/bin/ffmpeg"`, or a folder that says what runs in it, `new ProgramDefinition("/opt/company-cli") { Commands = ["bin/company"] }`. It works on this machine, in a container and in a Mac's guest, where `For` can name a build per system. Nobody in a sandbox can change a program, and it brings no rights: it runs under the limits of whoever starts it. A sandbox has all of them unless it names its own (`SandboxDefinition.Programs`, `[]` for none). A program that is missing or made for another system is refused with its name before an agent runs. The coding harness tells its agent which ones there are. On macOS a login shell puts the system's own programs of the same name first.
- **`rg` is the first of these programs**, so agents can use it in their commands, also on Windows and where the machine or image has none. `environment.Programs["rg"]` replaces it, `Programs.Remove("rg")` takes it out, and the search then reads the files itself. It is unpacked once, on this machine, and no longer into each sandbox. `BundledRipgrepToolProvisioner`, `IWorkspaceRipgrepToolProvisioner` and the parameters that took one are gone.
- **A service can talk to a program in its own sandbox through a pipe**, in every environment and on every system. The program's `SandboxProcessRequest` says `Pipe = true`, and `sandbox.OpenPipe("browser")` gives the service's code a stream of what the program writes and reads. No port is involved, and nothing else can use the pipe: not this machine's programs, not another sandbox, not an agent. A program that writes faster than the service reads waits.
- **A service can connect to a port of its own sandbox**, for a database or any other server in it. The program's request names its ports, `Ports = [5432]`, it is ready when they answer, and `sandbox.ConnectAsync(5432)` gives the service's code a stream. No port is opened on this machine, and neither agents nor other sandboxes get in. That needs a sandbox with a network of its own: a `LocalEnvironment` on Linux, a `DockerEnvironment` or an `AppleVirtualizationEnvironment`, and less than all of the internet. Elsewhere a service with ports is refused.
- **`SandboxInternet.Only` works in a `LocalEnvironment` on Windows.** The sandbox's only way out is a small program in it, which passes connections to the filter outside. The programs in the sandbox find it through `HTTP_PROXY` and `HTTPS_PROXY`; one that ignores those reaches nothing. No administrator rights are needed.
- **`DockerEnvironment` runs on Windows**, with the engine for Linux containers of Docker Desktop or Podman. An application writes nothing different: the engine is found at its named pipe, and a folder is mounted from its drive. `DockerContainersProviderOptions.EngineSocketPath` also takes a pipe (`\\.\pipe\docker_engine`). Windows containers are refused with what to do, and so are sandboxes with internet on Podman, which cannot give a running container a network.
- **A sandbox on Linux and in a container can write in the home folder.** It reads the user's own, and what it writes belongs to the sandbox: its next command sees it, no other sandbox does, and it is deleted with the sandbox. `go build`, `gradle`, `npm` and language servers keep their caches there, and failed. The user's own home folder is never changed, and folders the agent was given in it stay the real ones. Where the system allows no such layer (it needs Linux 5.11, and except for root outside a container nothing else mounted inside the home folder; an Ubuntu that restricts user namespaces also needs bubblewrap 0.11, which can make the layer itself), the home folder can only be read, as before, and the log says why. What is written is kept in `/var/tmp`, in a container in a volume that is removed with it. macOS and Windows are as before.
- **What a command makes in a container belongs to the owner of the project**, and not to root, whose files you could not change or delete without `sudo`. In the container the command is still root, and `git` takes the project for its own. It needs no setting; with several folders it is the owner of the one without a name, else of the first; only folders count that are mounted, not copied, and can be written. An image that runs as a user of its own (`USER`) keeps that user.
- `DOTNET_ROOT` and `JAVA_HOME` are among the variables a program in a `LocalEnvironment` gets without being listed. They name a folder, and programs built with a toolchain in a folder of its own do not find it without them.
- **`git`, Node.js, npm and Python can work in the sandbox on Windows** once an administrator has prepared the machine: `hpd-session-launcher sandbox setup`, which shows its script first, or the script of `WindowsSandboxSetup` in your own installer. It opens the null device, the attributes of the top folders and, with `--tools <folder>`, folders with tools, all to HPD's sandboxes only. `check` says what is missing and `remove` takes it back. The program comes with the package: it is in `runtimes/win-x64/native` or `runtimes/win-arm64/native` beside your application, or in the application's own folder when that is published for one system. The messages name its full path. Without it the sandbox holds just the same, and the log says once what does not work in it.
- **Build tools have a place for what they download and compile in the sandbox on macOS and Windows**, deleted with the sandbox. On macOS Go, npm, Yarn, pip, uv, NuGet, Gradle and Maven are told of it by their own variables, and NuGet, Gradle and Maven still read what the user has; what the application sets itself stays. On Windows a sandbox has a home folder of its own (`USERPROFILE`, `APPDATA`, `LOCALAPPDATA`, `TEMP`), because it cannot read the user's, and its processes share it.
- **The packages carry the programs they need.** `HPD-Environment.HostProcess` has `hpd-session-launcher` for Windows and macOS, `HPD-Environment.Virtualization.Apple` has `hpd-vz` for both kinds of Mac and, in `hpd-guest-agent`, what is installed in the guest's image, and `HPD-Agent.ToolHarness.Computer` has `hpd-computer-helper` for six systems. `HelperPath` of the Apple provider finds its program there by itself.
- **An agent is told when a command failed because the Windows machine was not prepared**, and what the user can run, in an `environment_note` of the command's result. Any environment can say something there, as a warning among the diagnostics of a process result.
- **On macOS, `SandboxInternet.All` no longer opens the Unix sockets of the user's programs** to a sandbox, such as those of Docker and of the SSH agent, and a sandbox can no longer read or change the temporary files of another one.
- **A command in a Linux sandbox and the programs it starts can use Unix sockets among each other**, as language servers for C# and Biome need. Sockets that were made outside stay out of reach. That needs Linux 5.9 (6.12 with Landlock in a container) and less than all of the internet. Datagram sockets are still refused. **Two limits come with it**, also for TCP: a program that forbids others to look into it, as `ssh-agent` does, can connect to nothing in such a sandbox, and Landlock rules a program makes for its own connections have no effect.
- **Programs of a service can use Unix sockets among each other**, as a browser does, when it asks with `UnixSockets = true`. On this machine its sandbox then sees only its folders and the system's programs. That needs Linux, and less than all of the internet.
- **Programs of a service can find each other by name on macOS**, as those of a browser do: `OwnMachNames = ["org.example.Browser.Rendezvous.*"]` lets them register these names and look them up, and no others.
- **A local MCP server runs where its agent works**, with the same folders and internet access, in a sandbox of its own there, so the agent's commands cannot read its keys. Before, it ran on the application's machine, also when its agent was limited to a container. A run in another place, or with less access, gets a server of its own. One that ended is started again at the next call, and the error says why it ended. An environment of your own offers this with `IAgentCompanionHost` (feature `companions`).
- **`environment.browser` is gone**, with `EnvironmentFeatureIds.Browser`: no environment offered one. A browser is a service of your own.
- **A sandbox can have fewer rights than its environment**: `SandboxDefinition.Folders` and `ReadOnly`, for every agent in it. A `DockerEnvironment` whose sandboxes may not use the internet has a container without a network.
- **A sandbox that ended is replaced before the next run.** A container that was killed or removed no longer breaks every later run. The thread gets an `EnvironmentPartReplacedEvent` (family `environment`), and its agent is told, before it answers, that files outside the environment's folders and running commands are gone. `IEnvironmentSession.Health` names a sandbox that could not be replaced. A run whose sandbox ends while it works fails with `environment_lost` before the next model call; it is not repeated, and the thread's next run gets a new sandbox.

- **Desktops are part of the environment.** `Desktops = { ["editor"] = new() { Apps = [...] } }` on a `LocalEnvironment` (Linux, Windows, or an agent account on macOS) or a `DockerEnvironment`; an agent with the computer harness gets it. Agents given the same desktop share its screen and apps, and can undo each other's work between two steps. The computer harness needs a desktop and stays connected to it between runs.
- **`AppleVirtualizationEnvironment`** runs a runtime's agents in one Linux guest on a Mac, with a sandbox of the operating system for each set of rights in it, as in a container. The internet is blocked unless `Internet` allows it, and `SandboxInternet.Only` works. Tested with the real guest agent and sandbox programs in a container that stands in for the guest; not yet run on a real Mac.
- **A command allowed for good is saved with the names of its environment and sandbox** (`ExecuteCommandPermissionWorkspaceScope.Environment` and `Sandbox`, in place of `EnvironmentId`). It stays allowed when the environment opens again, and is asked about again in another sandbox. Rules saved before no longer match, so those commands are asked about once more.
- **What a run was limited to holds for the runs it causes.** A run that a function or a workflow step starts, and the turn that reports finished background work, keep the caller's `Security` and `Environment` settings. A config of their own can only take more away. Automatic approval and waived permission checks are not passed on. They ran without those limits. `MessageTurnStartedEvent` has the two settings, so work that goes on after a restart keeps them too: the turn that reports it, a resumed plan and a goal. Work started by an earlier version has none.

### Breaking changes

- **A program that is not there is a result, in every environment**: `ProcessCompletionKind.FailedToStart`, with the reason in `Diagnostics`. It was an exception without a sandbox and on Windows, and exit code 127 or 71 elsewhere.
- **Disposing a process ends it and frees what is kept of it, in every environment.** In a Mac's guest it went on, and Docker kept its output.
- **On macOS a command is started directly**, and no longer by the user's shell, whose own `echo` and `test` came first.
- **`RuntimeWorkspaceBinding` and `RuntimeProcessExecutionBinding` are gone.** They were copies of what `context.Environment` has as `Files` and `Commands`. The coding harness keeps commands that outlive a call as `EnvironmentExecution`.
  `ILanguageServerWorkspaceRegistry.Acquire` takes a `LanguageServerWorkspaceKey`, and a debug plan has no `EnvironmentRevision`, which was always 1.
- **The environment's files are no longer called a workspace.** `IWorkspaceFileStore`, `WorkspacePath`, `WorkspaceFileInfo`, `WorkspaceSearchRequest` and the other types of files are `IEnvironmentFileStore`, `EnvironmentPath`,
  `EnvironmentFileInfo`, `EnvironmentSearchRequest`. `WorkspaceRootBinding` is `EnvironmentFolder`, `WorkspaceRootId` is `EnvironmentFolderId`, `SandboxWorkspaceRequest` is `SandboxFolderRequest`, and a sandbox request has `Folders`.
  The capabilities are named `hpd.environment.files.*`. What language servers call a workspace keeps its name.
- **The package `HPD-Agent.Harness.FileSystem` is gone**, with `FileSystemTools` and `FileSystemContext`. It was deprecated, and read and wrote past the runtime's environment and its sandbox. Use `HPD-Agent.Harness.Coding`.
- **`AudioBridge` and the package `HPD-Audio.Bridging` are replaced by `CallBridge` in `HPD-Calls.Bridging`** (namespace `HPD.Calls.Bridging`). `AudioBridgeOptions` and `AudioBridgeDtmf` are `CallBridgeOptions` and `CallBridgeDtmf`. `CallBridgeStatistics` counts per direction and medium: `Statistics.FirstToSecond.Voice.Frames` in place of `FirstToSecondFrames`. A call no longer needs audio both ways to be bridged, and a call that is bridged already is refused with `InvalidOperationException`. `CallBridgeLeg` adds `TimeProvider`. The voice agent's handoff (`ICallControl.BridgeAsync`) passes the voice only.
- **A browser call's sections are told apart by name, not by order.** `WebRtcCall.LocalDescription` and `RenegotiateAsync` give a `WebRtcCallDescription` (`Sdp`, `Sections`), and `AnswerAsync`, `AcceptAnswerAsync` and `RenegotiateAsync` take one; the string forms are gone. A page that shares a screen must send `sections` naming it: an unnamed second video section is answered inactive. Signaling contract 3.3.0: `WebRtcOfferRequest.Sections` and `WebRtcOfferResponse.Sections`.
- **`LiveKitAudioTrackOptions` is `LiveKitTrackOptions`** (with `LiveKitVideoTrackOptions` derived from it), and `PublishAudioTrackAsync` is `PublishTrackAsync`.
- **`LiveKitRoomOptions.SubscribeAudio`, `SubscribedAudioSources` and `AudioTrackSelection` are `LiveKitRoomOptions.Subscriptions`** (`LiveKitSubscriptions` with a `LiveKitTrackSubscription` for `Audio` and `Video`), `LiveKitAudioTrackSelection` is `LiveKitTrackSelection`, and `SetAudioSelectionAsync` is `SetSubscriptionsAsync`.
- **`LiveKitVideoTrackOptions` takes `Sizes`** (`LiveKitVideoSize`, one to three, smallest first) instead of `Width`, `Height` and `Bitrate`.
- **A LiveKit room adds the video receive sections the server asks for**; the log event 5445 is gone. A track's `AddTrackRequest` names its stream when `StreamId` is set.
- **`CallVideoRoute.WaitForFrameToSendAsync` returns the frame's size**, or null once the video sends nothing, and `RtpVideoChannel.UpdateAsync` takes the sending and the receiving section each with its own media map.
- **Simulcast on `RtpTransport` and the peer connection.** A video sender takes one to three encodings (`RtpSenderInit.Encodings`, `WebRtcTransceiverInit.SendEncodings`), each with a rid when there are several. The offer names them (`a=rid`, `a=simulcast:send`, and the `rtp-stream-id` extensions); an answer without `a=simulcast:recv` gets the largest size alone, and HPD's own answers agree to none. Receiving simulcast is not supported.
- **`RtpSender.UpdateEncodings`** changes a sender's encodings in one step. Between `GetParameters` and `SetParameters` a renegotiation can make what was read stale; that ended a LiveKit call's screen or camera for good when a participant published at the same moment, and could leave an audio sender without its bitrate maximum.
- **A sender that sends nothing takes no share of the bandwidth.** A camera that is off, a screen nobody shares or an audio nobody writes to leaves its share to the others after 2 s, and has it again with its next packet. The estimate of the network stays what it was meanwhile (`AllocationConfig.Idle`).
- **A LiveKit room's events come after its lists.** Who hears of a participant or a remote track now finds `Participants` and `RemoteTracks` already so; on a busy machine the event could come first.
- **A sender has no `Allocation` before it is negotiated.** It could read as paused for want of bandwidth for a moment as a call began.
- **A picture that is sent no longer reports `SendPause = Bandwidth`.** The value could be read while a size came back and before its share did, and nobody heard that it was over.
- **`RtpSender` members are per encoding.** `Send(encoding, payload)`, `DiscardQueued(encoding)`, `QueuedDuration(encoding)`, `RetransmittedBitrate(encoding)`, `ReplaceSsrc(encoding, ssrc)`, `CurrentEncoding(encoding)` and `GetStatistics(encoding)` replace the members without an index; `Ssrc`, `RtxSsrc` and `Statistics` are gone (`CurrentEncoding(i).Ssrc` and `.RtxSsrc`). `RtpTransport.ReserveRtxSsrc` returns nothing and reserves one for every encoding. `RtpKeyFrameRequest` names the encoding. `RtpEncodingParameters.Ssrc` is new and read-only.
- **New on `RtpSender`:** `SetSuspended(encoding, RtpSuspendReason, bool)` turns an encoding off for a reason of its own while `Active` stays the application's; `MaxTotalBitrate` limits the encodings together; `PeerRequest` holds a peer's scale and frame rate; `EncodingCount` and `LargestEncoding`.
- **The bitrate allocator gives a sender's encodings a minimum, a target and a maximum.** `EncodingRange(minBitrate, targetBitrate, maxBitrate, active)`; `new BitrateAllocator(TimeProvider, logger)`; `Allocate` returns when a further encoding turns on, or null. Encodings get their target from the smallest up and the rest goes to the largest that is on; a larger one is turned on only after the rate has covered it for 2 s; one that was on when its owner turned it off is on at once when the rate covers it within 2 s of its return. A probe cluster that arrived as fast as it was sent no longer lowers the delay-based estimate to its own rate. A sender with one encoding is allocated as before.
- **When a path's rate falls, the smallest size keeps arriving.** New video of a smaller size leaves the pacer ahead of resends of a larger one; a size the allocator turns off leaves the pacer, is not resent, and no longer counts in the resend budget; and a standing queue is drained at the first feedback report that shows it when that report lost more packets than it delivered.
- **`RtpAllocationParameters` has `Encodings` (`RtpEncodingBitrates` per encoding) and `ScreenContent`**, and a sender competes at the highest priority of its encodings.
- **`VideoSendStatistics` is per size.** `FramesEncoded`, `KeyFramesEncoded`, `FramesSent`, `HugeFramesSent`, `FrameWidth`, `FrameHeight`, `TargetBitrate`, `TotalEncodeTime` and the quality limitation members moved to `Encodings` (`VideoSendEncodingStatistics`); a sender with one encoding has one entry. A `VideoPipeline` no longer refuses a sender with several encodings.
- **A call's video budget sets `RtpSender.MaxTotalBitrate`**, not the encoding's `MaxBitrate`, so after the start only the application calls `SetParameters`.
- **`RtpTransportLimits.MaxOutboundContexts` is 384** (was 128).
- **`WithSandbox` is gone**, with `EnvironmentSandboxMiddleware`, `ISandboxSession`, `ISandboxBackendFactory`, `HostProcessSandbox`, `DockerContainersSandbox`, `AppleVirtualizationSandbox` and `ISandboxProvisioningProvider.CreateSessionProvider`. Use `WithEnvironment` with a `LocalEnvironment`, `DockerEnvironment` or `AppleVirtualizationEnvironment`. The default folder is called `default`, not `workspace`. `RuntimeWorkspaceBinding` moved to `HPD.Agent.Middleware`; `RuntimeProcessExecutionBinding.EnvironmentRuntime` and `DebugRuntimeBinding.Capabilities` are gone.
- **A local MCP server needs its program where its agent works**, for example Node in the container for `npx`. A server that cannot run there is refused. To run it on the application's machine, allow it by name in code: `WithMcpOptions(o => o.AllowOnHost("github"))`; a manifest cannot. In a runtime without an environment it runs there as before.
- **A local MCP server no longer gets the application's environment variables**, only basic ones such as `PATH` and those in its `environment`. `inheritEnvironmentVariables`, `useDefaultEnvironmentVariables` and `processIsolation` in the manifest are gone, with `McpProcessIsolationOptions` and `McpOptions.ProcessProvider`.
- **What runs in a `LocalEnvironment` no longer gets the application's environment variables**, which often hold keys: only basic ones such as `PATH` and `HOME`, the ones a command or a service's program names itself, and those listed in `new LocalEnvironment(".") { Variables = { "JAVA_HOME" } }`. That goes for commands, also without the sandbox, for services, desktops and MCP servers, on every system. A build that needs another variable fails until it is listed. `InheritEnvironment` is gone from `ProcessCommandSpec` and `SandboxProcessRequest`, and `EnvironmentAccessPolicy` is followed everywhere.
- **MCP servers that a harness declares follow the agent's `McpOptions`**, which they ignored before.
- **A harness that needs files, commands or a desktop is refused in a runtime without an environment**, when the runtime is built. The coding harness needs files.
- **A client no longer chooses the sandbox of a run.** `AgentRunConfig.Workspace`, `AgentWorkspaceReference`, and `workspace` in the HTTP API and the TypeScript client are gone. Give each agent its environment and its access there with `UseEnvironment`, and take some of it away for a run with `AgentRunConfig.Environment`. A run that still sends `workspace` over HTTP is refused (400).
- **The programs a sandbox keeps running are called processes**, because a service is now something an environment has: `SandboxServiceRequest`, `SandboxServiceRestart`, `SandboxServiceState`, `SandboxServiceStatus` and `ISandboxServiceMonitor` are `SandboxProcess…` and `ISandboxProcessMonitor`.
- **The types that open a sandbox moved from `HPD.Agent.Sandbox` to `HPD.Environment.Runtime`** (package `HPD-Environment.Runtime`): `SandboxCapabilityAdmission`, `SandboxCapabilitiesQuery`, `SandboxBackendCapabilities` and `EnvironmentSandboxBackendDefinition`.
- **`DockerEnvironment` has one container with a sandbox for each set of rights**, not a container for each. The operating system's sandbox now works inside the container, so `SandboxInternet.Only` does too, and agents with different rights can share a copied folder. A desktop runs there too, and can have a copied folder. On a machine with AppArmor (Ubuntu), load the profile that comes with `HPD-Environment.Containers.Docker` once; the error gives the command. A process that asks for other limits than its sandbox has is refused.
- **A sandbox no longer has an image, a start command, a user, scratch mounts or shared memory of its own.** `SandboxUnitRequest` and `SandboxImageRequest` are gone; what is left are the `Processes` of a `SandboxSessionRequest`. `DesktopDefinition.HomeSize`, `SharedMemory` and `SecurityProfile`, `DockerContainersProviderOptions.AllowUnpinnedImages` and `AllowedImageRepositories` are gone too. A browser on a container's desktop must be started with `--no-sandbox`; the desktop's own sandbox confines it.
- **A folder with `Copy = true` can be in one open environment at a time** (`folder_in_use`), because each would write its copy back over the other's.
- **The Apple provider alone no longer isolates a process.** Only the guest of an `AppleVirtualizationEnvironment` has sandboxes; `ProcessIsolationMode.Isolated` elsewhere is refused. The guest agent's own bubblewrap code is gone, and so are the helper operations `projection.configure` and `projection.release`: a folder is shared with a guest before it starts.
- **No sandbox on Linux can open a virtual machine socket** (`AF_VSOCK`), because one leads past the sandbox to the machine or guest that runs it.
- **`SandboxProvisioningPlan.InitializeWorkspace` and `FinalizeWorkspace` are gone**: a copied folder belongs to the environment, and is written back when it closes.
- **A sandboxed command does not start when its working directory is hidden from it** on Linux. It ran in another one.
- **The operating system's sandbox has its own package, `HPD-Environment.Sandboxing`**, which `HPD-Environment.HostProcess` depends on. Its public types, such as `SandboxDefaults`, `PathNormalizer` and `SandboxIsolationManager`, moved from `HPD.Environment.HostProcess` to `HPD.Environment.Sandboxing`.
- **`HostProcessProviderModule.BindWindowsWorkspaces` is gone.** `PrepareSandbox` no longer changes anything: on Windows each execution unit is let into its own folders, under an account of its own, until it is deleted.
- **The Linux sandbox no longer needs `socat`, nor a C compiler.** `HPD-Environment.Sandboxing` brings a small program, `hpd-sandbox-init`, which is the first process in every sandbox. `bwrap` is all that has to be installed. `BubblewrapBuilder` is internal.
- **`IRtpSenderClock.TryGetRtpTimestamp` takes a `TimeProvider` timestamp**, not a `DateTimeOffset`; only the RTCP scheduler turns it into NTP time, from one anchor. Sender clocks read `RtpSender.TimeProvider`.
- **A received video frame's `CaptureTime`** is no longer time since the stream started: it is time since the call connected, by the sender's clock, with `VideoPipelineOptions.CaptureTimeline`, and null without it. Audio frames have it with `AudioPipelineOptions.CaptureTimeline`.
- **Sent video timestamps** keep the spacing of the source's `CaptureTime` near the sender report line; a capture time that does not rise no longer drops the frame, and `VideoSendStatistics.FramesSkippedTimestamp` is gone.
- **The bitrate allocator, below the minimums**, serves every sender of a higher `RtpPriority`, running or paused, before any of a lower one.
- **`AudioPipeline.InboundAudio` and `OutboundAudio`** appear with the first media map that receives or sends, so a pipeline can widen; `UpdateMediaMap` accepts a map that opens a direction when the pipeline was given its sender and receivers.
- **`RtpSender.SendAsync` is `Send`.** It never waits and returns `RtpSendResult.Queued` or `Suppressed`; `CanSend` says which to expect.
- **Packets are numbered when they leave the pacer**, not when they are queued, and `RtpSenderStatistics.PacketCount` counts what left.
- **`ReceiveCapacity` is `AudioReceiveCapacity` (256) and `VideoReceiveCapacity` (2048)** on `RtpTransportOptions` and `WebRtcTransportOptions`.
- **`RtpReceiver.RequestKeyFrame` sends one PLI**, at most every 200 ms or round trip, and no longer repeats it. A sender drops a PLI while a keyframe is queued and for 500 ms or a round trip after one left; a new FIR in that time is served once, at its end.
- **Receiver reports, RTCP bandwidth and the circuit breaker.** A packet that RTX recovered no longer counts as received, so it no longer lowers the loss in receiver reports. RTCP bandwidth follows the received media rate too. The circuit breaker judges the current send rate. One loss lowers the bandwidth target once.
- **Video senders and receivers are accepted by `RtpTransport`**, peer connections carry video, and WebRTC calls do when given `WebRtcCallOptions.Video`. The video retransmission store keeps packets 3 s (was 1 s).
- **`Call.Video` and `Call.Screen` (`CallVideo`)** are on every call. `IsSupported` is true on a WebRTC call configured for video, and false elsewhere.
- **`HPD-RealtimeMedia` references `HPD-Video.Codecs.Vpx` and `HPD-Video.Codecs.Vpx.Native`**, so an application that installs it also ships libvpx. libvpx loads only when a call asks for video.
- **`WebRtcCall.RenegotiateAsync` works from the first exchange**, not only once connected. `WebRtcCall.OfferAsync` throws `ArgumentException` when the options offer neither audio (`OfferAudio`) nor video.
- **`RtpCall.SetPipeline` takes only the pipeline**; the transport is set with `SetTransport`, and a call without audio has a transport and no pipeline.
- **`VideoSendOptions.ContentHint` is nullable**: null is the source's own default (`Detail` for `Call.Screen`).
- **A transport sends no padding or probes until a video sender has sent media**, so a video section without frames has no packet of any kind.
- **`CallAudio.CanReceive` and `CanSend` are `CallAudio.State`** with `ReadStatesAsync`: a direction can go off and come back. Audio endpoints are completed only when the call ends. While a direction is off, a reader waits and writes are dropped.
- **Bandwidth and refused packets are on `CallStatistics`** (`AvailableBitrate`, `TargetBitrate`, `RefusedPackets`), no longer on `AudioStatistics`, whose `DroppedPackets` counts audio only. Both records have named properties instead of positional parameters.
- **`Call.RestrictAudioDirections` is `SetAudioDirections`** for call kinds, and goes both ways.
- **TypeScript client.** `track` gives `{ kind, stream }` instead of a `MediaStream`, fires when media arrives, and also reports the end. `stats()` returns `{ roundTripTime, audio, video, screen }`; `packetsLost`, `packetsReceived`, `packetsSent`, `jitter` and `codec` moved into `audio` (`lostPackets`, `receivedPackets`, `sentPackets`). `remoteAudio` holds the voice's track alone. A custom `createPeerConnection` must provide transceivers.
- **`RtpCodecParameters` and `RtpCodecCapability` derive from the new `RtpCodec`**, and `RtpEncodingParameters.Codec` is an `RtpCodec`.
- **A voice agent hangs up a call without audio both ways** once it connects. A direction that goes off later is waited for, as an audio bridge does.
- **`CongestionControllerOptions.PeriodicAlrProbing` is removed.** The controller always probes, every 5 to 10 s, while its estimate is below the most the senders can use, whether or not it is application limited.
- **A browser call's video that nobody reads is no longer sent** by a page with the TypeScript client; before, it arrived and was not decoded. The first picture after the first read takes a round trip and a keyframe.
- **TypeScript client, video requests.** On a call with video a custom `createPeerConnection` must provide `createDataChannel`, and its senders `getParameters` and `setParameters`. The offer of a call with video has a data channel section.
- **`WebRtcPeerConnectionOptions.DataChannelSectionRequiresVideo`** is new (false): with it, the data channel section is offered and accepted only beside video.
- **`RtpVideoChannel.SetPeerRequest`** is new for call kinds.
- **A call's video that nobody reads is not decoded**: nothing until the first read, and nothing again once no read was pending or made for `RtpVideoOptions.UnreadTimeout` (60 s; null never pauses). Frames are no longer kept for a reader that has not come. After a pause of this side, no frame from before it is read.
- **`CallVideoState.IsReceivePaused` and `IsSendPaused` are `ReceivePause` and `SendPause`** (`VideoPause`). For call kinds, `CallVideoRoute.SetState` is `SetDirections` with `SetReceivePaused` and `SetSendPaused`, one owner per reason, and `InboundSink` is a new object after each pause of this side.
- **Video offers ask for REMB.** `VideoSdpCapabilities.RtcpFeedback` includes `goog-remb`, so video sections of a `WebRtcPeerConnection` offer carry it, and those that receive also ask for the `abs-send-time` extension; `RtpHeaderExtensionCapability.Standard` no longer lists `abs-send-time` as answer-only. `RtpTransportStatistics.FeedbackPacketsSent` counts REMB packets too. A `WebRtcPeerConnection` never sends video under `goog-remb`: a REMB from the peer does not bound its rate, also where an application listed `goog-remb` in its video capabilities.

### Fixes

- HPD-TUI: after the terminal could not take a frame at once, the next key press or message could go unnoticed until something else came. The same in `TuiApplication`.
- **On Windows `npm` is found as it is in a terminal**, also as `npm.cmd` and the other kinds of program, and a program without a window is ended after a second instead of ten.
- **What a stopped program had started ends with it**, also on macOS, where it could go on.
- **In a Mac's guest a long output is complete**, also of a command that writes faster than it is read: its beginning was lost after about a megabyte.
- **Large files can be read in a container and in a Mac's guest.** A text file of more than three megabytes failed there, and parts of a file were read byte by byte, which took more than half a minute for five megabytes.
- **The coding harness keeps the mark at the start of a file that says UTF-8 (BOM)** when it edits or writes the file. It took the mark away.
- **An agent with files and no commands is told nothing about a system.** It was told that of the application's computer, also when its files were in a container.
- **The language server middleware reads only the agent's files**, and no longer those of the application's computer when there was no environment.
- **A file keeps its rights and its owner when an agent changes it.** On Linux and macOS, and in containers, a changed script could no longer be started, and a file that only its owner may read became one that every user of the machine can read.
- **A command that was given no input has none.** On Linux and macOS without a container it had the application's own: it could wait for it, or take what the user typed into a terminal application.
- A program need not read its input. One that ended early made the call fail, and in a container the time limit began only when the program had read everything.
- **A WebRTC answer whose bundled sections list different RTCP feedback is accepted.** A LiveKit server lists `transport-cc` only on the video it receives, so a connection that sent and received video with one payload type refused its answer.
- **Commands took a second each on Windows while eight or more programs ran and said nothing**, with .NET 10, and with later versions for programs in a sandbox. Each of them kept threads the whole application shares.
- **Linux sandboxes shared System V shared memory with each other and with the machine.** Each process an agent starts now has its own, also apart from the agent's other commands. Desktops on Linux no longer offer the X extension MIT-SHM, because an app in a sandbox of its own could be shown the memory of another. Apps draw without it; `ffmpeg -f x11grab` cannot record such a desktop.
- **A service or desktop could stay "starting" until its time ran out, without a reason,** when one check of its readiness could not be made. It is checked again now, and the error says why it could not be.
- **A command that succeeds in a container or an Apple guest is no longer reported to the agent as faulted.** Those providers said `ProcessCompletionKind.Exited` for every exit code. All of them now say `Completed` for exit code 0 and `Exited` for another.
- **A command in a Linux sandbox could send messages to Unix sockets outside** with a pair of raw sockets, for example to the system's log. They are refused like those for datagrams.
- **32-bit programs in a Linux sandbox could open Unix sockets**, and through one reach a program outside, such as a container engine. The rule covered only 64-bit programs. Programs that use `io_uring`, or 32-bit pointers on x64, are covered too.
- **Searching file contents gave wrong paths** on this machine and in a container: a search that started in a subfolder left that folder out, and `.github/x` came back as `github/x`. In a container the fast search never ran.
- **The session launcher on Windows stopped for good** when a client connected and left before it was served, and an agent's desktop session then had no launcher until its next logon. One that stops now also ends its open connections, so another can start at once.
- **A tool's result of several texts changed between turns**: the model got the texts joined one way in the turn of the call and another way in later ones, which cost the provider's cache everything after it. It is the same text now, also after a reload.
- **An MCP server's answer was sent to the model twice** when its structured content only wraps the text in an object of one property, as many servers do. The model gets the text.
- **A collapsed group that the model opened with arguments was shown as a failed call** although it was opened. It is opened without them.
- **An MCP server that ended while it started did not say why.** The error has its last words again.
- **`new DockerEnvironment("image")` was refused unless `EngineSocketPath` was set.** It finds the engine by itself, also where `/var/run` is a link to `/run`, and the refusal without one says so.
- **PowerShell did not find its own commands in the Windows sandbox**, such as `Get-ChildItem`, and took up to 20 seconds to say so on a machine with many modules. It now looks in its own folder first; name `PSModulePath` in `Variables`, or for a command, to choose otherwise.
- **Typed text could be reported as missing on a busy computer** by the computer harness, after a single look at the field.
- **A copied folder that could not be written back was not reported.**
- **A command that root ran in a Linux sandbox kept root's powers**, and could unmount what hid a folder from it. It keeps only the ones over files.
- **Programs that start their children through a socket pair**, such as Node, work in a Linux sandbox. Only a pair that can send to any path is refused.
- **Internet access by name on Linux** (`SandboxInternet.Only`) works on machines and in containers without IPv6, where every request failed. The first command that used it no longer takes it away from the others when it is cancelled, and a command no longer starts before its proxy answers. A proxy ends with the last sandbox that used it.
- **Keys in `appsettings.json` went missing in an application with many open agent runtimes**, on .NET 10 on Linux, and nothing was logged. Each runtime watched the files itself and used up the user's 128 inotify instances. Runtimes that are open together now share one configuration. A file that cannot be watched is read once, with a warning, and one that cannot be read is logged as an error by name, without its text; an unreadable file no longer hides the others.
- **An agent runtime asks the application's own `IConfiguration` for secrets**, when its services have one, before `appsettings.json` and the user secrets it loads itself. Hosted runtimes therefore see sources such as `appsettings.Development.json`.
- **The SQLite store of HPD-Base left a database connection open** when a call was cancelled, or failed, while the connection was being checked. The connections added up, and on Windows the database file stayed in use after the store was disposed.
- **Saving a session with `FileSessionStore` on Windows** no longer fails at once when another program, such as a virus scanner, has the file open; it is tried again for under a second. A save that fails leaves no temporary file behind.
- **Restoring an HPD-Base SQLite backup on Windows, and making one on Intel Macs, failed every time.** On Windows, a restored database keeps the owner and access of the original, but not audit entries set on the file itself. The log now says why a backup or restore failed.
- **A failed restore of an HPD-Base SQLite store** no longer leaves the store refusing every call when nothing was replaced, and no longer deletes the original database when it can't be moved back. A start after an interrupted restore puts the original back whatever is at the store's path, and never opens it with the replacement's WAL.
- **In Agent Studio, opening a session, thread, execution or trace showed "Couldn't load this page"** until Refresh was pressed, and going from one thread to another kept showing the first. A page now reads its record once Studio knows which one it is. Reviewing the deletion of a session or thread no longer fails when its page has been open for more than half a minute.
- **What a caller says last before hanging up is saved.** Words already recognised are in the conversation, once and after the heard part of a reply they cut off, and nobody answers them. The hang-up waits at most 5 s for that; when another client's turn holds the thread longer, they are written after it. A word recognised in the last few milliseconds before the hang-up can still be missed. A caller who hangs up in mid-sentence is waited for: speech-to-text gets up to 2 s of those 5 to finish the sentence, while the agent stops at once. Of words it has not finished by then, the text it had so far is kept. Those of a realtime call whose transcript had not arrived are not.
- **A message sent right after another no longer replaces it.** With `AgentBusyBehavior.Interrupt` (every voice call), a second message could cancel the first one's turn before its text was written, and the text was lost. The first message now goes through its hooks and filters and is written, for at most 5 s each, and only then does the second take over; the agent answers once, with both in the conversation. Of several messages in quick succession only the last is answered. A message a hook refuses stays out, and stopping a turn is still immediate.
- **A sentence whose end was found after the last audio had been sent** to speech-to-text was transcribed only once more audio came. It is now asked for at once.
- **Private data inside other private data could be shown.** `PIIMiddleware` replaced overlapping finds one after another, so a card number inside something like an email address could stay readable when addresses are masked, and digits of a card number written with spaces could be left. Such finds are now replaced as one, and redacted when they ask for different strategies.
- **An interrupted preemptive reply stops at the model.** Cancelling a turn that had taken over a prepared reply could leave its model call running to the end, unheard.
- **Hanging up cancels only the turn the caller asked for**, not another client's turn running on the same thread.
- **A voice call that is hung up** closes its speech-to-text session before it reports its end; it could end while the session was still open. It waits 2 s for a provider that does not close; that session then closes in the background, and the agent's clients are held for it until it has.
- **A background plan of tool calls that was resumed after a restart could get more time than its deadline left it.** A step that ended just after the plan had stopped could record the time used as less than it was. A run that is over now writes nothing more to the plan's record.
- **An execution that ended at the moment it was looked up could be reported as `interrupted`**, by `AgentExecutions` and in `WaitForFinishAsync`, and its thread's activity as `runtime unavailable`. Both now report how it ended.
- **HPD-TUI: a command that went on after an await could change the screen while it was being drawn**, which could end the app. `CheckAccess` is now true only during work the event loop is running. Dialogs and `InvokeAsync` therefore hand such changes to the loop. **Code of your own that changes a component directly after an await now throws**: wrap the change in `Post` or `InvokeAsync`. If you use a `CommandRouter`, set its new `Dispatcher` to the application: commands that waited for `MarkReady` then start on the event loop, and `Failed` is raised there. Do not let an async `InvokeAsync` callback wait for work that itself calls `InvokeAsync` after its own turn ended: each would wait for the other.
- **Hanging up no longer brings back a conversation deleted during the call.** What its caller said last is not saved then, unless the caller or someone else has gone on with the conversation since.
- **A card number split over a message's texts could be masked as a phone number instead of blocked**, in a message stored with `AppendUserMessageAsync`. The private-data filter now looks at the texts as they came, alone and joined, before it replaces anything.
- **Lip sync.** Sender reports no longer step with the host's wall clock, the video's report line no longer moves, and a pause in unscheduled audio is carried in its RTP timestamp.
- **Most of a browser's congestion feedback was refused.** Chrome pads a transport-cc packet whose length is not a multiple of four and sets RTCP's padding bit, which the reader took for a malformed packet. The bandwidth estimate of a browser call stayed near its start, or was halved for want of feedback.
- **A padded last RTCP packet was refused** by the readers of reports, names, NACK, PLI, FIR, REMB and RFC 8888 feedback. RFC 3550 allows it. `RtcpPacketReader.TryRemovePadding` is new.
- **The first bandwidth probes wait for the first media.** They were asked for as soon as a video sender existed, and lost, because nothing could carry them.
- **On a narrow network the browser gave the camera more than the shared screen.** The TypeScript client now ranks what it sends as the server does: the voice, then the screen, then the camera.
- **The circuit breaker could pause the video for 13 s and more after a sudden drop of the path**, about 10 s after it, although the sender had cut its rate and lost nothing any more. The newest receiver report must now show the overload too.
- **A video call that lost packets could keep a low rate for good.** On a path that loses 5% at random, what one disturbance took was never won back, because the rate was held between 2% and 10% loss. With congestion feedback a model of the path now tells the loss that the rate causes from the loss that is there anyway. A peer that sends only receiver reports keeps the old rule.
- **A call whose first measurement was low, or whose path was poor for a while, stayed small.** It now probes for a higher rate while its estimate is below what its senders can use.
- **After a sudden drop of the path the queue stayed long**, and audio was lost. The controller now sends well below the delivered rate until the queue is gone, and cuts deeper while a short queue stands.
- **The circuit breaker could pause the video long after the path had recovered**, on a receiver report that arrived late. With congestion feedback a congestion trip now waits 2 s and has to still hold, and a cut ends after 2 s of good feedback (`RtcpCircuitBreaker.OnTransportFeedback`, `CongestionState.FeedbackLossFraction` and `FeedbackRoundTripTime`).
- **A video call could start small and stay small.** The start probes, which find the rate a call begins at, were asked for once; when the machine was held up at that moment, or they were lost, the estimate climbed from 300 kbit/s by a few percent a second. They are repeated, once a second for five seconds, until one gives a result.
- **Video sent to an HPD endpoint could shrink to 320×180 on a good network.** Congestion feedback, due every 50 to 100 ms, came up to two seconds apart, and a sender halves its rate after one second without it. The timer was put off by each packet that arrived, and the interval grew with the number of the peer's streams.
- **Loss on one small stream could cut the rate of the whole call**, with peers that give no congestion feedback. Each block of a receiver report was judged alone; now a report is judged as a whole.
- **An ICE restart over ICE-TCP could lose packets the old connection had already received**, when the restart ended before they were read.
- **SIP calls' received audio has a `CaptureTime`** on the call's one timeline.
- **A video that was off for a while** no longer counts the pause as a freeze.
- **Audio lost its `CaptureTime`** when the pipeline, the call or a regrouping resampler copied it.
- **A stream could stay silent** when its first sequence number was near 65,535 and its first packets were lost: the peer could then never decrypt it. Streams now start in the lower half.
- **A key frame request named the RTX stream too**, which could delay the real one.
- **`WebRtcCall.RenegotiateAsync` threw `OperationCanceledException`** when the call ended while it answered. It throws `CallException` with `InvalidState`.
- **A call that was closed the moment it failed** could report `InvalidState` from `WaitForConnectedAsync` instead of why it failed.
- **An environment that does not start says so.** What an environment throws while it starts, such as an `IOException` or a timeout of its own, ends the run as an `AgentEnvironmentException` with the new code `environment_start_failed` and the original inside. A sandbox that only does not answer during a run has this code too, and is no longer reported as `environment_lost`.
- **A permission check on a function also holds where an authority is waived (security).** A check on `Write` did not hold for a call that another decision waived by its authority, such as `files/write`, because that is more specific. So a run could waive by authority what its agent checks by function, and an agent that waives an authority did not ask where the run that caused its work had to. A run that does so is refused now with `override_narrow_violation`, and the run that was caused asks.
- **A queued or resumed workflow keeps the limits of the run that caused it (security).** An agent that had to ask, could only read, or worked in another environment could queue a workflow whose agents ran without any of that. The security and environment settings and the place of the run are saved with the workflow run now, and hold after a restart; who resumes it can only limit it further. They hold too when the function that starts a workflow does not wait for it. A queued workflow can therefore ask for a permission it did not ask for before. Runs that were queued before this version have no limits saved and run as they did.
- **Listing workflow runs no longer damages one that is running.** `JsonGraphJournalStore.ListUnfinishedAsync` could cut a line another run was still writing to its journal. On Windows, reading or listing journals also failed while a run was writing, and could make that run's write fail.
- **On Windows, concurrent requests on one session could fail** with a file session store, such as creating several threads at once: `FileSessionStore` could read a session while it was being saved.
- **A message could be lost with the HPD-Base session store.** When its receipt could not be written because the database was busy, when the outcome of that write was unknown, or when removing old receipts failed, the message or its retry was refused as a duplicate. The store now tells its own receipt from another writer's, and otherwise reports the error.
- **A client could show a run as working after it had ended.** `Executions.GetStateAsync`, and the thread state clients read, could still name an execution whose finish was already in the journal, until another run started.
- **A cancelled Tool Graph step could be reported as `submit_failed`** instead of `cancelled`, when its call ended before the step saw the cancellation.
- **A process that stood still for more than half a second lost the received audio it held.** The jitter buffer took the stream for idle (`IdleTimeout`) and dropped its packets, in no counter. It now plays them, and goes idle once it is empty.

### HPD-Agent

- **`AppendUserMessageAsync`** on `AgentRuntime` and on a channel writes a user message that nobody answers, such as the last words of a call. It runs no model, waits behind a running turn, and writes nothing when the thread already has a message with its ID. Input hooks see it as an `AppendUserMessageInputEvent` and can change it or drop it. Turn hooks do not run for it: `PIIMiddleware` covers it, but **a filter of your own that checks user messages in `BeforeMessageTurnAsync` must handle this input in `BeforeInputAsync` too**. Voice uses it for a caller's last words.
- `FunctionExecutionContext.UserInputWaiting` tells a running function that the user sent its turn a message the model has not read yet. A function that runs long, or does several things that cannot be undone, can check it between them and end early with what it has done; the model reads the message right after. It is false for notifications and in background operations.
- **Breaking:** an agent notification is no longer sent to the model as an invented `agent_notification` tool call, which providers with thinking refuse. It is labelled text at the end of the last tool result of the turn, or a hidden message of its own when there is none or it carries an image. In middleware it is one message with the `User` role and the source `BackgroundNotification`: check `GetSource()`, not the role, for what the user said.
- **Breaking:** what was sent to the model is never changed or removed afterwards, only added to (compaction is the exception), so each request is read from the provider's cache up to where the last one ended:
  - The model's thinking is always sent back to it during the running turn, and that of earlier turns too unless `IncludeReasoningInModelHistory` is false; its default is now true. Thinking goes back only to the provider that made it (`ReasoningMessageStartEvent.Origin`).
  - Notifications are saved in the thread, hidden and with the source `BackgroundNotification`, and stay in later requests.
  - Automatic compaction asks for the summary at the end of the conversation itself, with the same prompt and tools. Setting `SummarizingCompaction.Summarizer` or `Evidence` (now null by default) asks in a request of its own, as before.
- Thinking that a provider streams as a signature without text is kept. It was dropped, so signed thinking never went back to Anthropic or OpenAI.

### HPD-Agent.Providers

- `OpenAICompatibleRequestProfile.ReasoningHistory` sends the thinking behind an assistant message back as `reasoning_content`. On for DeepSeek and Moonshot, which can refuse a tool call without it.
- **Breaking:** Anthropic prompt caching is on by default. `AnthropicCacheControlConfig` is now `Enabled`, `System` and `Conversation` instead of `SystemMessages` and `LastUserMessage`; cache marks of your own turn it off for that request.
- When Anthropic refuses thinking because the conversation before it changed, the request is sent again asking the API to leave that thinking out.
- OpenAI, Azure OpenAI, Codex and Mistral requests of a thread carry one `prompt_cache_key`, a hash of the session and thread ids. A key you set is kept, and other servers behind a custom OpenAI endpoint get none.
- Anthropic, Bedrock and OpenAI Responses get back only thinking they signed. Mistral, Cohere, Together, HuggingFace, DashScope and ONNX Runtime get none back, also with `IncludeReasoningInModelHistory`.

### HPD-Agent.Harness.Coding

- Language server errors are only in the result of the edit that caused them, no longer also in the system prompt of the next request.
- The environment text (shell, system, workspace) is in every request. It was only in the first one of each turn.
- **Breaking:** the settings of the language servers are in `CodingHarnessConfig.LanguageServers` (`config.languageServers`), no longer in the middleware entry `coding.languageServer`. `IncludeHoverInfo`, `IncludeCodeActions`, `QuickFixesOnly` and `SemanticContextTimeout` did nothing and are gone.
- `CodingHarnessConfig.Debuggers` (`config.debuggers`) turns debuggers on and off: `EnabledAdapters`, `DisabledAdapters`, `EnabledExperimentalAdapters`. An unknown language server or debugger is refused, with the names there are.
- Language servers and debuggers of the project are found on Linux and macOS too, before those on the `PATH`. The links in `.venv/bin` and `node_modules/.bin` were not followed. Python language servers and debugpy work with the project's virtual environment.
- The agent is told what is missing: once when no language server checked a file it edited, and for each debugger that fits a target and cannot be used. **Breaking:** `DebugAdapterInstallGuidanceAttribute` and `InstallGuidanceId` are gone.
- gdb works. It was asked for things in an order it refuses. In a sandbox inside a container it needs Linux 6.12 or later with Landlock. Before, it cannot see its program, and is refused instead of waiting for ever, like every debugger of native programs.
- Debugging a .NET test works in the agent's sandbox on Linux. The debugger and the test were started in two sandboxes, where neither sees the other. They now share one.
- A debugger has the limits of its agent. It asked for others: where an agent may not go past its limits, as in a container, it was refused when the agent had internet, and a .NET test always.
- A refusal of a debugger carries its own words.
- A debugger's declaration says how to connect to it. `DebugAdapterPort` names the port arguments and what connects to it there, `DebugAdapterNeeds` what it needs from the place it runs in, and `DebugAdapterProbe` how to see that it is there. The generator refuses a declaration that contradicts itself. **Breaking:** the factories of netcoredbg, lldb-dap, codelldb, delve and JavaScript are gone, as is `DebugAdapterResolutionContext.ProbeArgumentsOverride`.
- An answer of a language server is not held back by work that our own question started, as pyright reports it. Such a server was asked again and again, for up to 20 s after every edit.
- **Breaking:** the language server `emmet-language-server` is gone. It only completes what is typed and never reports an error, and every edit of a page waited 5 s for it.
- A debugger that numbers its threads from 0 works: `js-debug-adapter` stopped at the breakpoint and the agent was told that nothing had stopped.
- An agent that lets its program end in the debugger, or stops its own background command, is not told of that end once more. It read of it in the answer to its call, and the second message took the place of its real answer. `AgentOperationCompletion.AlreadyAnswered` says so, for any operation. The coding harness's note `operation.notification.suppressed`, which nothing read, is gone.
- `gdb` starts reliably: breakpoints could be sent before its answer to the first request was taken in, and the start failed.
- A program that stops while the agent asks for its threads stays stopped. The debugger's answer could be older than the stop, and the thread that had stopped was forgotten for good.
- A model that calls an open tool group again, such as `CodingToolHarness`, is told so and which tools to call. Its call was taken out of the messages it sees, so that it made the same call again and again.
- The language servers `jdtls`, `kotlin-lsp`, `haskell-language-server` and `elixir-ls` work in a sandbox, now that it can write in the home folder. Where the home folder can only be read, a server still gets another place for its cache, except `elixir-ls`, which has its own parts in the usual one (`LanguageServerTraits.KeepsPartsInCache`).
- On macOS `csharp-ls` no longer passes a broken file as free of errors in a sandbox, where its parts cannot reach each other: the agent is told that nothing checked the file.
- Where programs may open no port, as in a sandbox on macOS, debugpy is refused in words. The first start of a debugger may take 30 seconds.
- On macOS debuggers work in a sandbox without a container: they may debug what they started, and nothing outside or in another sandbox. Programs of a sandbox can use Unix sockets directly in its folder for temporary files, and no socket can be moved there or from there.
- A language server gets up to 15 seconds for its first answer, such as ESLint in a folder that a container has mounted from Windows.
- The answers of many language servers were lost on Windows, among them pyright, ESLint and bash: they write the drive of a file in another way.
- Debuggers start in the sandbox on Windows: the folder they work in was refused because it was written in two ways. `debugpy` and `codelldb` work there. `codelldb` speaks over a connection of its own, because the program writes into its output on Windows. `netcoredbg` is refused in words, as it makes named pipes.
- A language server that cannot work in a sandbox on Windows is refused at once, and the agent is told why: `csharp` and `biome` make named pipes, and `pyright`, `basedpyright`, `eslint`, `typescript`, `vue`, `bash-language-server` and `vim-language-server` hang there with Node before version 27, which has the repair. In a container all of them work.
- What a debugger or a language server said before it ended reaches the agent with its beginning and its end, and a debugger whose protocol breaks off is quoted with what came instead.
- `lua-language-server` keeps its log in the folder for temporary files, and no longer where it is installed. `dart` starts where it cannot write into the home folder.
- While a broken `go.mod`, or a `go` that does not run, keeps gopls from checking a Go project, the agent is told so, and not that its files have no errors.
- Language servers and the .NET debugger work in a container on Windows. The container's paths were taken for paths of the current drive, and the agent was told nothing.
- A copied folder on Windows can have files that are read-only or not marked for a backup.
- Batch files, such as those of npm, run in the sandbox on Windows, and programs made with Node start for a language server or debugger also where nobody prepared the machine.
- On Windows the programs that an environment names are found for language servers and debuggers in its sandbox.
- On Windows an agent is told where a language server or debugger is that its sandbox cannot see, and what the application has to do. It read "not on the PATH", although the tool was installed.
- A language server that has just finished its work is no longer taken, for an instant, as one that has been idle for long. Its old answer, often "no errors", then counted as its last word.
- A language server that does not answer the last question about a file in time is no longer taken at its word from before, which could be "no errors" from a time when it still read the project.
- `elixir-ls` is waited for until its build is over, and the agent is told when there was none, for example without the project's packages (`LanguageServerTraits.TellsOfItsBuilds`). `kotlin-lsp` and `haskell-language-server` may pause while they load the project (`PausesWhileItLoads`).
- `haskell-language-server` is told only the new text of a file it has open. When it also heard that the file was saved, it sometimes took back an error it had just found (`LanguageServerTraits.WantsOnlyTheText`, before `LosesSavedText`).
- `kotlin-lsp` no longer passes a file as free of errors when it could not load the project: the agent is told what the server said (`LanguageServerTraits.TellsWhenItCannotCheck`).
- A breakpoint that is set while the program is stopped may be named by a path in the project, as at the start. The debugger was given `main.rb` as it was, and found no such file.
- `stopOnEntry` stops a Ruby program, which ran to its end before, and a Go program in its `main`, where before there was nothing to look at.
- A program that stops at once is started. The start failed at times, when the stop came before the answer to it.
- A .NET program can be debugged by its path when a folder above its project is named like a framework, such as `network2`. Only the folders of the output say how it was built.
- ruby-lsp is asked about a file when it has applied the last change. Asked earlier it answered for the old text, and kept that answer.
- An old error that a language server repeats right after the agent's fix is no longer reported for the fixed text. Errors that are the same as before a change are waited for 2 s.
- A debugger that is slow at its first start is no longer called missing: it has 15 s instead of 3 to show that it is there, and the agent is told when it did not answer. Breakpoints are sent after the start was asked for; rdbg could refuse them on a slow machine.
- **Breaking:** the way to debug a program at a registered remote endpoint is gone. The agent was offered it, and it could not work: nothing implemented the connection. `IDebugApprovedTransportConnector`, `IDebugEndpointResolver`, `AuthorizedDebugEndpointDescriptor`, `DebugAdapterTransportKind`, `DebugTargetKind.RegisteredRemoteEndpoint`, `EndpointDebugAttachTarget` and every `EndpointCatalogRevision` are removed.
- `ReadFile`, `Grep`, `GlobSearch`, `ListDirectory` and the `Debug` actions that only inspect are declared as reading only and safe to repeat.

### HPD-Agent.Evaluations

- **Breaking:** `IEvaluationStore` replaces `IScoreStore`. It writes, finds and deletes two kinds of records: an `EvaluationRunRecord`, a run of a case with its experiment, and an `EvaluationCheckRecord`, what one check said and of whom. Rates, trends, comparisons and red team results are extension methods in `EvaluationAnalytics`, the same for every store. `InMemoryEvaluationStore` and `HpdBaseEvaluationStore` replace `InMemoryScoreStore` and `HpdBaseScoreStore`, and `UseEvaluationStore` replaces `UseScoreStore`. Scores stored before are not read, as they do not say which agent they are of.
- **Breaking:** who was judged is the agent's id, with its name for showing, the session, the thread and the turn's own id, in `TurnEvaluationContext`, the records, the evaluation events and the endpoints. `MessageTurnId` replaces `TurnIndex`. Agents of one name are kept apart. In a batch it is the turn's own session and thread, with `Experiment`, `CaseId` and `Repeat` beside them, and no longer the names of the batch and the case in their place.
- `RunEvalsOptions.Continue` goes on with a batch of the same `Experiment`: it runs what is missing, was not tested, or whose case has changed.
- **Breaking:** `RunEvalsOptions.Store` is enough to store results, and `PersistResults` is gone. `RunEvalsOptions.Experiment` replaces the parameter `experimentName` and `RedTeamRunOptions.ExperimentName`. A store has one batch of a name: a new one takes the place of the last.
- A live check that breaks or takes too long is stored as an error, and no longer only told in an event. A thread that does not say which agent answered a turn is not rescored for it, and the report says so.
- **Breaking:** the endpoints are `/evals/checks`, with filters, in place of the three of `/evals/scores`, and take `checkId` in the query. `/analytics/judge-usage` has the calls and tokens of judges, and replaces `/analytics/cost`, whose price was made up. `/runs/experiments` replaces the names of executions, scenarios and iterations.
- **Breaking:** an annotation is of a check: `TriggerCheckId` and `CheckId` replace `TriggerEvaluatorName`, `EvaluatorName` and `MetricName`.
- `store.AsResultStore()` and `report.ToScenarioRunResults()` show the runs to the tools and reports of Microsoft.Extensions.AI.Evaluation, with a metric `outcome` for a run that was not judged.
- The HTML report has the look of HPD AI Studio, light and dark: what passed, why it failed, every check, and for each case its runs with the question, the tools, the answer and what the checks said, with a search and a filter for what failed. It now holds the conversations, so share it as you would share those.
- The tools of a turn are counted once in the usage of tools, and not once for each check. Runs with what an application noted in `EvalContext` can be stored in HPD Base, and it reads past the first 250 records, in the order of their time.
- **Breaking:** a metric says itself whether it is good, and nobody guesses from a number. The rule that any number passes from 0.5 on is gone. The built-in evaluators that score from 0 to 1 say so themselves, `HallucinationEvaluator` passes at 0, and `TurnRisk`, `TurnAutonomy` and `Latency` only measure. `AtLeast` and `AtMost` say what passes for any evaluator: `Eval.Bleu(text).AtLeast(0.7)`, `new HallucinationEvaluator().AtMost(0.1)`. An evaluator of your own that returns a number has to be given a mark or set `Interpretation`; one that must always pass and only measures is a violation that says so. `ThresholdGate` is gone.
- **Breaking:** `metric.GetStatus()` is `Passed`, `Failed`, `NotApplicable`, `Error` or `Measured`, and live turns, batches, rescored threads, stores and red teaming all read it. Pass rates are of what passed or failed. An evaluator that has nothing to judge, such as grounding without documents, asks no judge and is in no rate. A judge that gave no answer is in no rate either, and still a violation where the check must pass.
- **Breaking:** metrics are named by the ids of `EvaluatorCatalog`, with what they look at: `tool-was-called:search` in place of `Tool Was Called`. `As` names a check, and two checks of one run with one name are refused instead of one writing over the other. Dataset files use the same ids and nothing else (`output-contains`, not `OutputContains` or `icontains`), with `id`, `at_least` and `at_most` beside them. Scores stored under the old names are not read as the new ones.
- **Breaking:** metrics that only repeated another are gone: a `TaskOracleEvaluator` has its score as its one metric, and `<name>:claim`, and a safety evaluator has its score without a second metric `... Passed`.
- **Breaking:** `AnnotationQueueOptions.QueueFailed` queues a turn when an evaluator says that it did not pass. `AutoQueueBelowScore`, which took a low hallucination score for a bad one and queued every turn when it was not set, is gone.
- `WeightedScoreEvaluator` turns a score round that is better when lower.
- `ContextPrecisionEvaluator` took every document for a relevant one, because "NOT_RELEVANT" has "RELEVANT" in it.
- `RunEvalsOptions<T>.PrepareCase` makes a fresh environment (`EvalEnvironment`: its own agent, input, evaluators and cleanup) for every run of a case, repeats and retries included. `RunEvals.ExecuteAsync(dataset, options)` runs a batch in which every case brings its own agent.
- **Breaking:** `OracleResult` has a score from 0 to 1 (`Partial`) and can say a task was impossible (`Impossible`); create it with its factories. With `JudgesClaim`, a `TaskOracleEvaluator` also judges what the agent says of its task, as `<name>:claim`.
- `EvaluationReport.InfrastructureErrorRate` is a share of all runs, those that failed included.
- The evaluators of a conversation (`ConversationCoherenceEvaluator`, `GoalProgressionEvaluator`, `RepetitionDetectionEvaluator`, `MemoryAccuracyEvaluator`) are told of the earlier turns in batches and when a thread is rescored too. Their judge was told that there were none, and scored all the same. The first turn of a conversation has nothing for them to judge, so it is skipped and gets no score, live as well. Scores that `RetroactiveScorer` stored with them before are wrong; `ForceRescore` replaces them.
- **Breaking:** `EvaluationJudgeRunConfig.Timeout`, 30 seconds by default, holds for each call of a judge in batches and rescoring too, where it was ignored. Set it higher for a judge that thinks longer. A call that fails because the provider is overloaded or cannot be reached is tried again, twice by default (`EvaluationJudgeRunConfig.Retry`).
- `NotEvaluator` passes where the evaluator inside it does not, by the same rule as everywhere. It took any number above 0 for a pass. Without an answer from the evaluator inside, it gives none.
- **Breaking:** a sandbox that does not start is no longer the agent's failure, and no longer passed over. Every run has one `RunOutcome`: `Judged`, `AgentFailed`, `EnvironmentLost`, `ConfigurationError` or `InfrastructureError`, and a `RunProblem` with a code says why it was not judged. Runs that were not tested are in no pass rate, and `ThrowIfFailed` throws for them; `RunEvalsOptions.AllowedInfrastructureErrors` is the share that may be lost to the infrastructure, 0 by default. A run that ends with an infrastructure error is tried again once when `TaskRetryPolicy` is not set, and so is one that lost the environment of its own agent. A timeout nobody asked for ends its run and not the batch, a callback that throws does not take a result away, and a red team run that crashed is not a successful attack and is listed in `RedTeamReport.NotJudged`. `RunOutcome` replaces `FailureKind`.
- **Breaking:** `report.Runs` lists every run in the order of the dataset, as a `CaseRun`: its case and repeat, how often it was tried, the agent, the outcome, each check as a `CheckResult` with its `CheckStatus`, and the turn. It replaces `Cases`, `Failures`, `ReportCase`, `ReportCaseFailure` and `EvaluatorFailure`. The checks of a run that ended early are `NotRun`. `OnCaseComplete` gets the `CaseRun`, and is called for runs that were not tested too. `ToJson()` has the same shape.
- **Breaking:** `report.ThrowIfFailed()` replaces `ThrowIfPolicyViolations`, and `FailureReasons` replaces `HasPolicyViolations` and `FormatPolicyViolations`. It also throws when an agent crashed, whatever its checks are, when a report evaluator did not pass, and when no check passed or failed at all.
- `RunEvalsOptions.CaseTimeout` ends a run that hangs, also when the agent does not listen. It counts from when `PrepareCase` is done, and is the agent's failure once the model was called.
- **Breaking:** the rates and findings of a red team report are worked out from the runs, with or without a score store, and with `Repeat`, which found no case before. A finding names the check that failed. `RedTeamReport.NotJudged` has the runs and not their names.
- **Breaking:** `EvalEnvironment.Runtime` was `Agent`, and the parameter of `RunEvals`, `EvaluateAsync`, `CheckAsync` and `RedTeamRunner` is `runtime`. `CheckAsync(prompt, agentId, checks)` asks another agent than the default one. `EvalCase.ReportEvaluators`, which nothing ran, is gone.
- **Breaking:** the `MustAlwaysPass` gate of `RunEvals` no longer passes when something failed, so a batch that was green can now report violations. A case whose agent failed and an evaluator that threw count as not passed; evaluators that share a metric name, such as two `Eval.ToolCalled`, are judged separately; each metric of an evaluator counts, as in live evaluation, such as what an oracle says of the agent's claim; an evaluator that judged no run is not hidden by another with its name, and a batch in which no case ran does not pass; evaluators of a case and of its `EvalEnvironment` are covered; and a `TaskOracleEvaluator` must always pass unless its policy says otherwise. A violation says why.
- `EvaluationReport.PassRate` counts a case whose agent failed as not passed, and `Analyses` has what the dataset's report evaluators found.
- **Breaking:** live evaluation uses the same rules as a batch, and `Latency` and `TurnAutonomy` added for one run are no gate.
- **Breaking:** `HallucinationEvaluator` passes when no claim is contradicted. It was the wrong way round: an answer whose claims were all supported failed and one whose claims were all contradicted passed. Its score is the same as before, 0 for none. Without a verdict of the judge on a claim it gives no answer. Its version is 2.0.0, and scores stored before keep their old reading.
- Live evaluation that is off for a run is off for everything the run causes: subagents, workflows it starts or queues, the turn that reports its background work, and its goals, after a restart too. A batch turns it off, and its subagents were scored all the same, with violations and the cost of judges. **Breaking:** nothing the run causes can turn it on again, and `IAgentRunEvaluationConfig` has `IsOff`. `MessageTurnStartedEvent` has `EvaluationOff`.

## HPD-Agent 0.9.9 - 2026-12-19

HPD-Agent 0.9.9 is a pre-1.0 release. It changes the public API, the run wire format, the generated TypeScript client, and the HPD-Graph condition and reference syntax. None of the removals and renames below has an alias, shim, compatibility reader, or migration.

### Highlights

- One settings type per setting. A setting is one `[AgentConfig]` record that the agent definition, a run, sub-agent defaults, workflows, harnesses and middleware all use. A run can change exactly the members marked `[RunConfig(Combine.Replace | Narrow | Subset)]`, and every `*Overrides` and `*RunPolicy` type is gone.
- Run changes behave the same everywhere: member-by-member layering, resets by RFC 6901 pointer that return a member to the agent's value, and strict errors with a code and the full path.
- A library outside core can add its own settings section (`config.Browser`, `WithBrowser(...)`) with no change to core. The core settings code publishes under NativeAOT with no IL warnings.
- Workflow permissions are two layers that stay apart: a node's approval gate belongs to the workflow, an agent's tool permissions belong to the agent, and a workflow-wide run config can no longer set `security`. A gate can auto-approve.
- HPD-Graph conditions are expressions, with about 130 operators, `${path}` references, join modes, polling loops and enforced retry limits.
- Decision clients (`IDecisionClient`) are a new provider family, with a TypeSafe provider package.
- The .NET client writes the real run shape the server reads.


### Breaking changes

- **One settings type per setting.** A setting is one `sealed partial record` marked `[AgentConfig]`, and the same type is used by `AgentConfig`, `AgentRunConfig`, harnesses and middleware. A member a run may change carries `[RunConfig(Combine.Replace | Narrow | Subset)]`; a member without it is definition-only, and a run that sets it is refused with its path. `[ProcessLocal]` marks members that hold live objects or delegates (code only, never on the wire; it replaces `[SettingsLocal]`), `[SettingsValue]` and `[SettingsJson]` mark a nested value that a run replaces as a unit, and a member whose type is itself an `[AgentConfig]` record is a group that layers member by member. The generator writes the property bodies and the member table; layering, resets, the strict JSON reader, the schema and the TypeScript and OpenAPI output are library code over that table. This replaces the generated `*Overrides` types of the unreleased 056 design, and nothing in 0.9.8 has an alias.
  - **Renamed types.** `ToolOutputConfig` and `ToolOutputRunPolicy` are `ToolOutputSettings`; `VoiceConfig` and `VoiceRunConfig` are `VoiceSettings` (with `VoiceTurnSettings`, `VoiceBargeInSettings`, `VoicePreemptiveSettings`, `VoiceOutputSettings`, `VoiceRecordingSettings`, `VoiceUploadsSettings`); `CompactionConfig` and `CompactionRunPolicy` are `CompactionSettings`; `CollapsingConfig` and `CollapsingRunPolicy` are `CollapsingSettings`; `AgentClientsConfig` is `ClientsSettings`; `ChatClientConfig` and each family record (`RealtimeClientConfig`, `DecisionClientConfig`, ...) are `ChatClientSettings`, `RealtimeClientSettings`, `DecisionClientSettings` and so on, and the abstract `ProviderClientConfig` is the interface `IProviderClientSettings`; `SystemInstructionsRunConfig`, `AgentToolsRunConfig`, `AgentContextRunConfig`, `StreamingRunConfig`, `AgentSecurityRunConfig`, `AgentSandboxRunConfig`, `AgentPermissionsConfig`, `ToolSelectionConfig`, `GoalRunConfig`, `GoalPolicyOverrideConfig`, `ToolGraphConfig` and `ToolGraphRunPolicy` are `SystemInstructionsSettings`, `AgentToolsSettings`, `AgentContextSettings`, `StreamingSettings`, `AgentSecuritySettings`, `AgentSandboxSettings`, `GoalSettings`, `GoalPolicySettings` and `ToolGraphSettings`. `AgentRunConfig` and `AgentConfig` hold the same type for each section, so `new AgentRunConfig { Voice = new VoiceSettings { ... } }` and `config.WithVoice(v => v with { ... })` take one type.
  - **Wire changes.** `systemInstructions` is an object, `{ "text", "append" }` (was a string; a run's `override` is `text`); `toolSelection` is `tools`; `permissions.overrides` is `security.permissionOverrides`; `coalesceDeltas` is `streaming.coalesceDeltas`. Enums are camel-case strings and numbers are refused (`failureMode`, `recoveryHistoryMode`, `approval`, `sandbox.escape`, voice and transport values). Only set members are written to JSON, and an explicit `null` is written. A member left out inherits, a value sets it, and `null` clears a member that allows it. An empty `compaction` object now means no change (before, it switched automatic compaction off; write `"automatic": null`). An unset provider family is an empty record, not `null`.
  - **Resets.** `AgentRunConfig.Resets` (JSON `resets`) holds absolute RFC 6901 pointers that return a member to the agent's value: `/toolOutputs/showResultShape`, `/voice/turn/completeSilence`, `/clients/chat`. A pointer may name a member at any depth of nested groups or a whole group, and a whole top-level section cannot be reset. A reset restores the agent definition's value (for harness and middleware entries too; before, it restored the library default), and it cannot undo a lower layer's narrowing. A harness or middleware run entry keeps its own `resets`, relative to that component's config.
  - **Strict errors.** A run document that names an unknown member, repeats one, gives the wrong type or a number for an enum, sets a definition-only member, sets a process-local member, or resets something unknown is refused with `AgentRunConfigurationException`, a code (`override_unknown_member`, `override_duplicate_member`, `override_invalid_value`, `override_invalid_type`, `override_null_not_allowed`, `override_not_overridable`, `override_reset_unknown`, `override_reset_invalid`, `override_reset_conflict`, `override_narrow_violation`, `override_subset_violation`) and the full path (`voice.turn.bogus`). Before, some sections threw `JsonException`.
  - **Combine rules.** `Combine.Append` is removed; a list that appended is now `Replace`, `Narrow` or `Subset` by its meaning, and layers are no longer joined with newlines (the workflow handoff joins its own text). `Narrow` members only add: `Security.PermissionOverrides` (a run also cannot switch off a check the lower layer requires), `Security.Sandbox.Escape`, `Goals.ToolAccess` and `ToolGraph.ExcludedTools`; a run restates the lower list and may add to it. Layering is member by member, so a run that sets one voice, compaction, tool-output or client member keeps the rest. A run whose `Clients.Chat` names a different provider starts that family fresh, and credentials inherited from a parent forbid changing the endpoint or provider config in a run.
  - **Parents and sub-agents.** A parent's security is layered beneath a child's, so a child cannot loosen what its parent narrowed. Sub-agent descendant defaults carry every run section except `clients`, plus `resets`, `harnesses` and `middlewares`; a workflow run entry layers the same way.
  - **Harnesses and middleware.** A component's config is an `[AgentConfig]` record. A record with no `[RunConfig]` member is taken plainly in the constructor; a record with any is taken as `IConfig<T>` and read with `config.For(context)`, and taking such a record plainly is the compile error `HPDCFG020`. A run entry is `runConfig.Harnesses.For<THarness>().Override(new SearchSettings { MaxResults = 5 }, "/maxResults")` (was `new SearchSettingsOverrides`). `ConfigContract<T>` takes an optional `validate` action; the `readRun`, `layerRun` and `applyRun` delegates, `ConfigSchema`, `ConfigKind` and `GeneratedConfigContract` are gone.
  - **Removed APIs.** `[RunOverridable]` (use `[RunConfig]`), `OverrideValue<T>`, `IConfigOverrides` and `IConfigOverridesReader`, `Combine.Append`, `[SettingsLocal]`, and every `*Overrides` and `*RunPolicy` type. The harness coding types (`CodingHarnessConfig`, `EditFileConfig`, `EditRecoveryConfig`, `EnvironmentContextConfig`, the command, glob and language-server options) are `[AgentConfig]` records; `EnvironmentContextConfig.ShellCommandArgumentsPrefixOverride` is an `ImmutableArray<string>` and `WorkspaceConfiguration` and `DesanitizationMap` are `ImmutableDictionary` values.
  - **Unchanged.** `AgentConfig` stays a mutable class: builders such as `WithVoice` change it and return it, and a built agent works from a copy, so a later edit to your object does not reach it. `AgentConfig.ToPortable()` now also refuses a set process-local member of a settings record (`AgentRunConfigurationException`, code `RuntimeOnlyProviderConfiguration`), as it already did for the other members of the definition.

    ```csharp
    // 0.9.8
    var run = new AgentRunConfig
    {
        ToolOutputs = new ToolOutputRunPolicy { ShowResultShape = false },
        SystemInstructions = new SystemInstructionsRunConfig { Append = "Be brief." },
        Streaming = new StreamingRunConfig { CoalesceDeltas = true },
    };
    run.Harnesses.For<SearchHarness>().Override(new SearchSettingsOverrides { MaxResults = 5 });

    // Next release
    var run = new AgentRunConfig
    {
        ToolOutputs = new ToolOutputSettings { ShowResultShape = false },
        SystemInstructions = new SystemInstructionsSettings { Append = "Be brief." },
        Streaming = new StreamingSettings { CoalesceDeltas = true },
        Resets = ["/toolOutputs/maxInlineResultBytes"],
    };
    run.Harnesses.For<SearchHarness>().Override(new SearchSettings { MaxResults = 5 });
    ```

    ```json
    { "systemInstructions": { "append": "Be brief." },
      "streaming": { "coalesceDeltas": true },
      "resets": ["/toolOutputs/maxInlineResultBytes"] }
    ```
- **HPD-Graph conditions are expressions.** Edge, loop-edge and approval conditions are an `Expression` (`Edge.When`, `BackEdge.When`, `NodeApproval.When`), written in a graph file as `when`: a literal, a `"${path}"` reference, text with `${...}` references among it, or a one-key operator object such as `{"gt": ["${score}", 10]}`. About 130 built-in operators cover comparison, logic, text, exact decimal arithmetic, rounding, conversion, dates and durations, lists, aggregates and objects. A graph is checked when it loads (unknown operators, argument counts, options, the types of literal operands, depth and size limits in `Graph.ExpressionLimits`), and `GraphValidator` reports problems as `EXPRESSION_*` codes. `EdgeCondition`, `ConditionType`, `IGraphCondition`, `ConditionEvaluator` and `WhenCustom` are removed. Upstream conditions are `Edge.Upstream` (`UpstreamRule.OneSuccess`, `AllDone`, `AllDoneOneSuccess`) and the default edge is `Edge.IsDefault`. Graphs and workflows saved with the earlier condition form no longer load.
- **A condition that fails stops the run.** A condition is never taken as false when it cannot be evaluated: a missing path, values of different kinds, or a limit reached raises an `ExpressionException` (`missing_value`, `type_mismatch`, `limit_exceeded`, ...) and the graph stops. Only `exists`, `notExists`, `isNull` and `coalesce` take a missing value. A condition that reads the output of a node that was skipped therefore stops the run unless it guards for it or the node joins with `AllSucceeded`.
- **References are `${path}`.** A path reads the source node's outputs (`${ticket.status}`), another node's (`${$nodes.plan.budget}`), a graph input (`${$input.limit}`) or the current item of a list operator (`${item.id}`). List indexes are `.0` or `[0]`, and a name with other characters is quoted: `${meta["content-type"]}`. A key that contains dots is no longer found by a dotted path; write `${meta["a.b"]}`. A bare string is always literal text, and `$${` writes a literal `${`. A malformed reference is `invalid_reference` and a malformed path `invalid_path`.
- `NodeExecutionResult.Skipped.UpstreamFailedNode` is `Dependency`, and `EdgeConditionFailedEvent` no longer has `ActualValue` and `ExpectedValue`.
- **Workflow permissions: two layers that stay apart.** A node's approval gate (`RequiresApproval`, asked after the node) and its agent's own tool permissions no longer touch. A workflow's shared run config and a run entry for all nodes refuse the `security` section and resets of it with `override_section_not_workflow_settable` (in code, in a graph file and over HTTP); an entry for one node may set it. `RequiresApproval(..., autoApprove: true)` (HPD-Graph `NodeApproval.AutoApprove`, `approval.autoApprove` in a graph file) passes the gate without asking and reports `NodeAutoApprovedEvent` (`WorkflowApprovalAutoApprovedEvent`); it is refused with a timeout. `Combine.Subset` over a list no lower layer set is unrestricted (an explicitly empty list allows nothing). `HpdAgentRunConfig` in `HPD-Agent.Client` now writes the real run wire shape (`clients.chat`, `systemInstructions`, `security`, `streaming`), and `ProviderKey`, `ModelId`, `AdditionalSystemInstructions`, `PermissionOverrides`, `Sandbox`, `SkipTools` and `RunTimeout` are gone.

### Added

- **Settings in a library outside core.** A library that references `HPD-Agent` and the HPD source generator declares `[AgentConfig(Section = "browser", AgentSection = true)] public sealed partial record BrowserSettings { [RunConfig(Combine.Replace)] public partial bool Headless { get; init; } }` and gets, with no change to core, `config.Browser` (plain `BrowserSettings`, the defaults when unset) and `config.WithBrowser(b => b with { ... })` on `AgentConfig`, and `run.Browser` (`BrowserSettings?`) and `run.WithBrowser(...)` on `AgentRunConfig` when the record has a `[RunConfig]` member. The generator writes them as C# 14 extension members, with a `[ModuleInitializer]` that registers the section (`AgentSettingsSections.Register<T>()`), so the library needs LangVersion 14 or later (the default on .NET 10). The section is stored under its name in an immutable keyed store on the definition, the run and `SubAgentRunDefaults`, and is read and written as the member `browser` beside the core sections (`{ "browser": { "headless": true } }`, with strict errors that carry the path, camel-case names, resets such as `/browser/headless`, and `Narrow`/`Subset`/`Replace` layering through sub-agent defaults, workflow entries, nodes and invocations). `AgentSettingsSections.Resolve<T>(config, run)` gives the effective value. A document that names a section no loaded library registered is refused (`unknown section 'browser'`), never dropped. A section name must be unique across loaded libraries and may not be a name core uses: the generator reports `HPDCFG016` (invalid declaration) and `HPDCFG017` (collision with core or another section of the project), and registration refuses a collision between libraries. `[AgentConfig(AgentSection = true)]` is the new switch; a record without it, such as a harness's or middleware's config, gets no extension members. The OpenAPI document lists the sections a host registered; the checked-in TypeScript client is generated from a host that loads none, so it does not describe them. `AgentConfig.Clone()`, `ToPortable()` (which refuses a set process-local member of such a section), run snapshots and `AgentRunConfig.Layer` carry them. Verified with a separate fixture library, a JIT run and a NativeAOT publish with no trim warnings.
- **Workflow functions.** `AddWorkflowFunction(IGraphFunction)` registers a function that workflow expressions call like an operator; one that returns a boolean is a condition. A function declares its contract as an `OperatorDescriptor`. A function that is not deterministic has its result journaled, so a resumed run sees the same value, and `now` reads the run's journaled start time.
- **Expression tooling.** `ExpressionSchema.Generate` returns the JSON Schema of expressions for a registry, built-in operators and registered functions included. `ExpressionReference.Collect` lists the references an expression reads, `ExpressionRegistry.ReturnsBoolean` says whether it is known to produce a boolean, and `ExpressionRegistry.Check` returns each issue with its location in the JSON as written and the operator it concerns. A JSON array in an operand position is a list, `{"in": ["${status}", ["open", "new"]]}`, and an option that takes several values, such as the `options` of `matches`, may be written as a list.
- **Join modes.** `Node.Join` (`NodeJoin`, graph file `"join"`, `JoinAllSucceeded()` on the node builder) is `Any` by default: a node runs when any incoming edge from a completed node holds. With `AllSucceeded`, a node whose dependency was skipped or failed is skipped without evaluating its incoming conditions, as `SkipReason.DependencySkipped` or `SkipReason.DependencyFailed` naming that dependency, and the skip carries on to dependents that join the same way. A node with an `Upstream` rule on an incoming edge is decided by its edges.
- **Polling loops.** `Edge.FollowUnchangedOutput` (graph file `"followUnchangedOutput"`, `FollowUnchangedOutput()` on the edge builder) follows a loop edge whenever its condition holds, even when its source's output is the same as on the previous pass. Without it, a loop ends once its output stops changing. The loop is still bounded by `MaxTraversals` and `MaxIterations`.
- **Skip events.** `NodeSkippedEvent` is raised for every skip, with `Code` (the `SkipReason`) and the `Dependency` that caused it.
- **HPD-Graph edge retry limits.** An edge retry policy's `MaxRetries` (checks after the first failed one), `MaxWaitTime` (from the first failed check; the last wait is shortened to end then) and `ExhaustedBehavior` are enforced. The checks are counted from the execution journal, so a resumed execution carries on. When the policy runs out, `FailGraph` fails the run with `GraphEdgeRetryExhaustedException` and `SkipNode` skips the target node as `SkipReason.MaxAttemptsExceeded`. Before, only the retry interval was used. `EdgeRetryPolicy.Until` (JSON `"until"`) is an expression condition, read like an edge `when` against the source's outputs; `RetryCondition` wins when both are set. It is validated at load (`EXPRESSION_*`), its functions are checked when the run starts, non-deterministic values are journaled per check, and it exports to `GraphConfig` (only a `RetryCondition` delegate is refused).
- **HPD-Graph external task deadlines.** `Suspended.ForExternalTask` with a `maxWaitTime` journals a deadline, which suspending again on resume keeps; a resume after it with no answer fails the node with error code `EXTERNAL_TASK_TIMEOUT`. An answer recorded before the resume still wins.
- **HPD-Graph map and sub-graph references.** A map node can name its item graph by reference (`MapProcessorGraphRef`, `WithMapRef`), and the orchestrator finds it in its `IGraphRegistry`. Without a registry, or for an unknown name, the run fails before any node runs; `GraphValidator` warns `MAP_PROCESSOR_REF_UNCHECKED`. A sub-graph node's `SubGraphRef` (`WithSubGraphRef`, config `subGraphRef`) is resolved the same way, with the warning `SUBGRAPH_REF_UNCHECKED`; references are checked at run start and resume, including those inside nested graphs and graphs found by reference. Before, `SubGraphRef` was never read and such a node failed when reached.
- **HPD-Graph artifact ordering.** A node that requires an artifact (`RequiresArtifacts`) runs after the nodes of its graph that produce it, and materializing includes them. A cycle of edges and artifact requirements is the validation error `ARTIFACT_DEPENDENCY_CYCLE` and stops a run before it starts. Mermaid output draws these dependencies as dotted arrows.
- **HPD-Graph partition dependencies.** A node's `PartitionDependencies` mapping is used: materializing or backfilling partition P runs only the partitions of its partitioned producers that P maps to (within the producer's own partitions), and each partition's lineage records those producer partitions with their versions.

- **Decision clients.** Agents have a tenth provider client family, `ProviderClientFamily.Decision`, for Microsoft.Extensions.AI's `IDecisionClient`: models that answer yes/no, choice and score questions with a probability for every allowed answer instead of generated text. An agent selects one in `AgentClientsConfig.Decision` (`DecisionClientConfig`: provider, model, provider options, a code-supplied `Override`, and `Middleware`, also added with `UseDecisionClientMiddleware`), and code gets it from `AgentClientSet.GetDecisionClientAsync`. It resolves like the other families: the run's selection, then the agent's client object, then its provider configuration, with the agent's client cache, credentials and usage accounting (`ProviderOperationKind.Decision`). Child agents and workflow nodes fall back to the parent's decision client by default (`AgentClientInheritance.Decision`). The `openai` provider creates one from OpenAI's Decisions API. `SystemOneDecisionClient` speaks the System One protocol (`POST /v1/systemone`) that TypeSafe's Jev, OpenRouter, Ollama and self-hosted decision models answer, and the `ollama` and `openrouter` providers now create one for `Clients.Decision`. Images are sent as each backend takes them (`SystemOneMedia.Assets` for TypeSafe and OpenRouter, `SystemOneMedia.Images` for Ollama); OpenRouter decisions use its Decisions API, `/api/alpha/decisions`, and its response `id`, `provider` and `cost` are kept in `DecisionResponse.AdditionalProperties`. The unsupported `temperature` option is gone. `TypeSafeProviderConfig.LongContext` sends Jev's long-context header. `GoogleDecisionClient` (in `HPD.Agent.Providers.GoogleAI`) speaks the Gemini Decisions API through the Google_GenerativeAI SDK's `DecisionsClient`, with text, image, audio, video and document input (as data, HTTPS addresses or Files API files), and the `google-ai` provider now creates it for `Clients.Decision`; the endpoint's limits are checked as `DecisionRequestLimits` before a request is sent, and its unrounded probabilities must sum to one within float error. Input its safety filters block leaves every question unanswered with `GoogleDecisionClient.InputBlocked`. The client sends text only, requires instructions on every question, maps refusals to `UnansweredDecisionAnswer` with the `Refusal` reason, reports cached input tokens, and rejects distributions that leave out an option or do not sum to one within their rounding.
- **Google_GenerativeAI 4.2.0.** The `google-ai` provider moves from Google_GenerativeAI 3.6.8 to 4.2.0 (with `Google_GenerativeAI.Microsoft`), which adds the Decisions API. Chat requests are unchanged; the SDK now reports request errors as its `ApiException`, which `GoogleAIErrorHandler` already classifies.
- **TypeSafe provider.** The new `HPD-Agent.Providers.TypeSafe` package (provider key `typesafe`, `WithTypeSafe(...)`, `TYPESAFE_API_KEY`) gives an agent TypeSafe's Jev as its decision client, with Jev's limits of 255 candidates per choice question and 10 levels per score question checked before a request is sent. It provides no chat family.
- **No `#pragma` for experimental Microsoft.Extensions.AI contracts.** Projects that reference the `HPD-Agent.Framework` package no longer see `MEAI001` when they use the experimental Microsoft.Extensions.AI types in HPD's API (decisions, realtime, hosted files): the package's build targets suppress it. Set `HpdAgentSuppressMeaiExperimentalWarnings` to `false` to see it again.

### Fixed

- **Filtered internet:** a program that reuses its connections, as browsers do, no longer hangs on its second plain `http://` request in a
  sandbox with named domains. The website filter now tells the server that each connection carries one request.
- **A background plan of an agent with a tool harness resumes after a restart.** It failed because functions that must be opened first were counted twice, and its steps had no environment and no harness settings.
- **HPD-Graph upstream rules after a failure.** A node that fails under `ErrorPropagationPolicy.SkipDependents` now counts as finished, so `upstream: AllDone` and `AllDoneOneSuccess` can hold after it. An edge whose only condition is an upstream rule is evaluated even when its source failed or was skipped and has no outputs, so `AllDone` holds when every dependency failed (under `SkipDependents` or `Isolate`). A node with an incoming upstream-rule edge is left to that rule instead of being skipped for a failed dependency, and the nodes after a dependency that succeeded are not skipped for a failure before it.
- **HPD-Graph loop edges.** A loop edge's `Delay` is now waited out before the loop's first node runs again; before, it was never applied. A delay of 30 seconds or more journals its deadline and suspends the run, and a resumed run waits only for what is left of it.
- **HPD-Graph nested graphs.** Sub-graphs and map items run with the ready-set executor given to the orchestrator that contains them. Before, they used only one registered with the service provider. The order is: the executor given to the constructor, else a registered one, else the default.
- **HPD-Graph skip events.** A node skipped because a failed ancestor's error policy skips its dependents, a node a person declined, and a node the ready-set executor blocked now raise `NodeSkippedEvent`.
- **HPD-Graph failure codes.** A node failure that stops the graph now keeps its error code in the journal (`APPROVAL_TIMEOUT`, `effect_unknown`, ...); before, the code was dropped.
- **HPD-Graph partitioned outputs.** A node that runs several partitions writes their results as its own output, so the edges that leave it hold; before, they were written only under an internal node id, and the next node was skipped.
- **Usage of non-chat clients is accounted.** Image-generation, embedding, hosted-file and decision clients that an agent resolves from its provider now report a `ProviderOperationUsageEvent` for every call made inside a message turn, the way chat and realtime model responses already did. Before, the agent built these clients without the accounting wrapper, so their calls reported no usage. The wrapper sits under the agent's own client middleware, so middleware receives an accounted client. A client object the application supplies (`Override`) is not wrapped, and a call made outside a message turn is not accounted.
- **Security.** `HPD-Agent.Framework` references `System.Formats.Cbor` 10.0.16, which fixes the .NET denial-of-service vulnerability CVE-2026-128145 (GHSA-jhxf-6qff-p2jg) in 10.0.15 and earlier. Applications should also run on a patched .NET runtime (10.0.16 or 11.0.1).
- **Security.** A workflow run config that sets the approval policy to auto-approve no longer replaces the security beneath it. Like any other entry that assigns security, it now keeps the definition's sandbox denial and permission overrides and only chooses the approval policy. Before, an auto-approving entry (from code, or from a caller a host's `IRunSecurityLooseningAuthorizer` allowed) also lifted the definition's `Sandbox.Escape = Deny` and dropped its permission overrides.
- **Security.** Packages that brought in a vulnerable dependency now pin a patched one. `Microsoft.Bcl.Cryptography` is 10.0.16 (or 11.0.1 on net11.0) in `HPD.Auth`, `HPD.Gateway.Standalone` and `HPD-Agent.Bots.Teams` (GHSA-jhxf-6qff-p2jg). In the HPD-RAG vector stores, Mongo uses `MongoDB.Driver` 3.14.1, whose `SharpCompress` and `Snappier` are patched (GHSA-6c8g-7p36-r338, GHSA-pggp-6c3x-2xmx), `System.Security.Cryptography.Pkcs` is 10.0.16 / 11.0.1 in SqlServer (GHSA-846f-f764-76mx), `SQLitePCLRaw.lib.e_sqlite3` is 2.1.14 in Sqlite (GHSA-2m69-gcr7-jv3q), and `Microsoft.SemanticKernel.Core` is 1.83.0 in CosmosNoSql, Postgres and Sqlite (GHSA-2ww3-72rp-wpp4). CosmosMongo no longer references the Semantic Kernel connector, which it never used: it references `MongoDB.Driver` 3.14.1 directly (was 2.30.0, through the connector). The HPD-Graph connectors source generator references `System.Text.Json` 10.0.16.

### Changed

- **Dependencies.** No package reference floats any more, so every build of a release resolves the same dependencies. `Microsoft.IdentityModel.Tokens` and `System.IdentityModel.Tokens.Jwt` are 8.25.0 (were `8.*`), `AspNet.Security.OAuth.GitHub` is 10.1.0 (was `10.0.*`), and each Semantic Kernel vector-store connector is pinned to the version `1.*-*` resolved to. Three of those connectors (Postgres, Sqlite, AzureCosmosDBNoSQL) were renamed upstream and stopped at 1.51.0-preview.
- **Dependencies.** The .NET platform packages are aligned on the latest servicing release of each line: 10.0.16 for every `Microsoft.Extensions.*`, `Microsoft.AspNetCore.*`, `Microsoft.Data.Sqlite` and `System.*` 10.0.x reference, and 11.0.1 for the 11.0.x ones. `Microsoft.Extensions.Http.Resilience` and `Microsoft.Extensions.ServiceDiscovery` are 10.11.1, and `Microsoft.OpenApi` is 2.13.1 on net10.0 and 3.11.1 on net11.0.
- **Dependencies.** Microsoft.Extensions.AI is 11.1.0 (was 10.11.0) in every package, `Microsoft.Extensions.AI.Evaluation.NLP` is 11.1.0-preview.1.26607.12, and `OpenAI` is 2.15.0 (was 2.14.0), which Microsoft.Extensions.AI.OpenAI 11.1.0 requires. Microsoft.Extensions.AI 11 depends on the 11.0.1 `Microsoft.Extensions.DependencyInjection.Abstractions`, `Microsoft.Extensions.Logging.Abstractions`, `Microsoft.Extensions.Caching.Abstractions`, `System.Text.Json` and `System.Numerics.Tensors` on net10.0 too, so the packages that reference those directly next to Microsoft.Extensions.AI (`HPD-Agent.Voice`, `HPD-Agent.Workflows`, `HPD.ML.Abstractions`, and `HPD-RAG.Core`, `HPD-RAG.Extensions` and `HPD-RAG.Evaluation`) now reference 11.0.1; the other platform packages stay on 10.0.16. Two behaviour changes come with it: OpenAI Responses clients now report a `FinishReason` on completed responses, where they could report none, and `OpenTelemetryChatClient` records `gen_ai.response.finish_reasons` and `gen_ai.request.stop_sequences` as string arrays rather than JSON-formatted strings.
- **Dependencies.** `HPD-RAG.EmbeddingProviders.Bedrock` uses `AWS.Bedrock.MEAI` 1.1.3 in place of the deprecated `AWSSDK.Extensions.Bedrock.MEAI`. The API is the same.

## HPD-Agent 0.9.8 - 2026-12-10

HPD-Agent 0.9.8 is a pre-1.0 release. It changes the public API, the hosted HTTP API, the generated clients, and the saved formats of session stores, workflows, and graphs. None of the removals and renames below has an alias, shim, compatibility reader, or migration tool.

### Highlights

- The runtime and its agents are separate. `AgentRuntime`, built by `AgentRuntimeBuilder`, runs every agent of an application; an agent is an `AgentConfig` registered with `AddAgent`. `AgentBuilder` is removed and `Agent` is internal.
- Threads belong to no agent. Each run names its agent, or runs the runtime's default agent, and the one guard is one execution per thread. Runs on a busy thread wait, join the running turn, interrupt it, or are refused (`AgentRunOptions.WhenBusy`), and report how they were admitted (`AgentAdmission`).
- Runtime channels connect a conversation on a platform (a Slack thread, a phone call) to the runtime. Every bot adapter runs on them, and bots can now show and answer every request and stop a turn.
- `HPD-Agent.Voice` answers phone and browser calls with a runtime's agents, on chat models (speech-to-text, model, text-to-speech) or realtime models. It replaces `HPD-Agent.Audio`.
- Workflows run on the agent runtime and replace multi-agent orchestration (`HPD-Agent.Workflows` replaces `HPD-Agent.MultiAgent`). HPD-Graph has one document format, new conditions and routing, and node approvals.
- HPD-RealtimeMedia is a managed call stack: WebRTC, SIP, Twilio Media Streams, and LiveKit calls under one handler, with no native WebRTC or SIP dependency.
- `runtime.Observe` reads a whole session, or a thread and its descendants, from a cursor and then live.
- Tool harnesses and middleware receive configuration one way (`IConfig<T>`), and global middleware takes per-run overrides.
- Agent Studio and the TypeScript Studio UI gain chat, provider setup, and model settings; they follow a separate release path.

### Breaking changes

These are the removals and renames that affect most applications. Each area section below lists its own in full.

**Saved data.** Session stores written by 0.9.7 cannot be read by 0.9.8: thread events no longer accept removed fields (`defaultAgentId`, thread kind, visibility, and subagent fields), subagent execution policies are no longer in the journal, and the journal generation is gone. Start with empty file, in-memory, and HPD Base session stores. Also:

- A thread in which an agent called a `[MultiAgent]` tool no longer loads.
- Saved HPD-Graph graphs and queued activations in the old document form no longer load.
- An agent definition with an `audio` section is refused as an unknown field. A `middlewareConfigs` property on a harness reference is refused.
- Authority journal files are no longer read.
- Bot conversations on every platform start over: conversation keys changed (see [Bots](#bots)).
- `FileSessionStore` thread descriptors move to version 3; older descriptors rebuild from the journal on first read.

**The runtime and its agents.**

| Before | After |
| --- | --- |
| `new AgentBuilder()...BuildAsync()` returning `Agent` | `new AgentConfig()` for each agent, `new AgentRuntimeBuilder().AddAgent(id, config).BuildAsync()` returning `AgentRuntime` |
| `WithAgentId(id)` | The `id` argument of `AddAgent` |
| `AgentBuilder.FromFile`, `AgentConfig.BuildFromFileAsync`, `BuildFromFile` | `AddAgent(id, HpdAgentConfigSerializer.ReadFileWithSource(path)!)` |
| `AgentFactory.CreateAsync(config)` | `runtime.Agents.CreateAsync(id, config)` or `AddAgent(id, config)` |
| `WithAPIConfiguration(configuration)` | `AddSecretResolver(new ConfigurationSecretResolver(configuration))` |
| `WithAgentStore(store, persistOnBuild)`, `AgentStoreOptions.PersistOnBuild` | Removed. Code agents are never stored |
| `agent.Definitions` (`AgentDefinitionInfo`) | `runtime.Agents` (`AgentDefinition`) |
| `agent.StartAsync`, `StopAsync`, `IsRunning` | `BuildAsync()` starts the runtime and disposing it stops it |
| `SubscribeAny`, `CreateEventInbox`, `ObserveStruct`, `Func<T, Task>` handlers | `Subscribe<T>(...)` (handler or inbox), `SubscribeStruct`, `Func<T, ValueTask>` |
| `AnswerRequestAsync`, `TryAnswerRequestAsync`, `CancelOperationAsync` | `RunAsync(new RespondInputEvent { ... })`, `RunAsync(new CancelInputEvent { ... })` |
| `Task<AgentInputResult> RunAsync(AgentInputEvent)` | `AgentRun RunAsync(AgentInputEvent, AgentRunOptions?)`; await it for the result |
| `agent.ListSessionsAsync()` | `runtime.SessionStore.SearchSessionsAsync()` |
| `UserMessagesInputEvent.Delivery`, `AgentInputDelivery` | Removed. A message joins the running turn or starts one |

**Hosting.**

| Before | After |
| --- | --- |
| `AddHPDAgentHost`, `AddHPDAgentHostFromConfigFile`, `AddHPDAgentHostFromConfiguration`, `HPDAgentHostOptions` | `AddHPDAgentRuntime(name, runtime => ...)` |
| `MapHPDAgentHostApi` | `MapHPDAgent` |
| `/agents/{agentId}/sessions/{s}/threads/{t}/...` | `/sessions/{s}/threads/{t}/...`; an input names its agent in its body |
| `POST /inputs` returning `disposition` | `{ admission, result }` |
| `GET /event-catalog`, `GET /input-catalog` | `GET /composition/events`, `GET /composition/inputs` |
| `GET /storage` | Removed |
| `GET /sessions/{s}/threads/{t}/subagents`, `POST .../subagents/{localId}/inputs`, `POST .../queue/start` | Removed |

**Packages and namespaces.**

| Before | After |
| --- | --- |
| `HPD-Agent.MultiAgent`, `.AspNetCore`, `.HpdBase` (`HPD.MultiAgent.*`, `HPD.Agent.MultiAgent.*`) | `HPD-Agent.Workflows`, `.AspNetCore`, `.HpdBase` (`HPD.Agent.Workflows.*`) |
| `HPD-Agent.Audio`, `HPD-Agent.Audio.LiveKit`, `HPD-Agent.Audio.LiveKit.NativeAssets` | `HPD-Agent.Voice`, `HPD-Agent.Voice.AspNetCore` |
| `HPD-Audio.Connections` | `HPD-Audio.Calls` |
| `HPD.Agent.Authority` namespace | Removed |

**Run endpoints need their own authentication (security).** A run that sets a provider client's `endpoint` or `providerConfig` without naming its own authentication is refused with a `ClientSetupException` (`RunEndpointRequiresAuthentication` or `RunProviderConfigRequiresAuthentication`, path `clients.{family}.endpoint` or `clients.{family}.providerConfig`). Before, the run's endpoint was combined with the agent's, a profile's, or the default credential, so any HTTP caller of `POST /inputs` could have the host send its provider key to a server of the caller's choosing. The same applies to a caller's subagent run selection over credentials a subagent inherits from its parent. A run may still repeat the endpoint the credentials already go to, change the model, headers, or operation options, and anonymous credentials are not affected. Configure a different endpoint on the agent, a profile, or the subagent's definition, or name authentication in the run (which goes through the host's selection authorizer).

**Callers outside the host cannot loosen security (security).** Run settings that arrive over HTTP (`POST /inputs` and `POST /workflows/{id}/runs`) may make security stricter but not looser. Auto-approval, or a permission override with `requiresPermission: false`, in the run's `security`, in `subAgentRunConfigs[].security` or `descendantDefaults.security`, or in a workflow run config's `run` or `subAgents`, is refused with a 400 naming `RunSecurityLooseningNotAllowed` and the setting's path. Before, any caller could switch off a tool's permission check, for the agent and for every subagent it started. Runs started by application code are unchanged. A host that wants its callers to loosen security registers an `IRunSecurityLooseningAuthorizer`; an application that takes run settings from its own users checks them with `AgentRuntime.AuthorizeRunSecurityAsync` and `RunSecurityLoosenings.Find`.

**Other removals.** Continuation prompts (`ContinuationPermissionMiddleware`) and hard compaction are removed; provider background responses (`WithBackgroundResponses`) are removed; the agent control hooks (`IAgentControlHook`) are removed; run sandbox capability settings are removed; `AgentModelTransportMode.Auto` is removed. The sections below give the full lists.

### The runtime and its agents

`AgentRuntime` is one per application or hosted runtime and answers every runtime-wide question. An agent is an `AgentConfig`, configured with its own `With...` methods and registered with `AddAgent(id, config, isDefault)`. Each `AgentConfig` method keeps the name and parameters of the `AgentBuilder` method it replaces, in the same packages, unless listed here.

```csharp
var assistant = new AgentConfig()
    .WithOpenAI("gpt-5-mini")
    .WithInstructions("Be concise.");

await using var runtime = await new AgentRuntimeBuilder()
    .WithFileSessionStore("./sessions")
    .AddAgent("assistant", assistant)
    .BuildAsync();

var result = await runtime.RunAsync("Hello");
```

- `AgentRuntimeBuilder` holds what every agent shares: session, agent, content, and skill stores; secrets and provider authentication; logging, telemetry, and tracing; event composition and durability; shared middleware (`WithMiddleware`, `ReplaceMiddleware<T>`, and the others); `WithPermissions`, `WithSandbox`, `WithClientTools`; evaluations; `WithToolHarnessCatalogFrom<T>`, `WithStateAssembly`, `WithToolSerializerOptions`, `WithRuntimeRunConfig`, `WithDefinitionValidationLimits`. New: `AddAgent`, `WithInputComposition`, `WithProviderModelCatalog`, and `WithModelsDev(catalog, mappings)` from `HPD-Agent.ModelsDev`.
- `WithOpenAICodex(model, accountId, httpClient, ...)` becomes `AgentConfig.WithOpenAICodex(model, accountId, storeKey)` plus `AgentRuntimeBuilder.WithOpenAICodexExperimentalOAuth(...)`. `WithHuggingFaceOAuth` splits the same way.
- `WithTool(string "Harness.function")` and the qualified form of `WithTool<T>` are removed; use `WithTool<T>("function")`. `WithFunctionRetryStrategy`, `WithModelRetryStrategy`, `WithErrorDetector`, and `WithExternalPIIDetector` take no name. `FinalizeWebSearch()` is removed; the Tavily key is the secret `Tavily:ApiKey`.
- `AgentConfigSnapshot` is replaced by `AgentConfig.Clone()` and `AgentConfig.ToPortable()`. `AgentPolicyExtensionRegistry` and named policy references are removed.
- `BuildAsync()` builds no agent. It fixes the composition, registers and validates the code agents, and runs the shared middleware's start hooks once. Each agent is built on first use; a build failure surfaces at its first run, or from `InspectCapabilitiesAsync(agentId)` as `AgentBuildFailedException`.
- The default agent is the only code agent, or the one registered with `isDefault: true`. A runtime with no code agents has no default, and an input that names no agent throws `NoDefaultAgentException`. A definition with no `Name` takes its id.
- Process-local parts (chat clients, client middleware, native functions, harness instances, capability sources, literal API keys, retry and detector strategies) live on the definition, marked `[ProcessLocal]`, so every agent built from it gets them. `runtime.Agents` returns `AgentDefinition(Id, Source, Config, ProcessLocal)` describing them. `CreateAsync` and `UpdateAsync` refuse them with `AgentDefinitionProcessLocalException` (`agent_definition_process_local`).
- Definitions are checked against the runtime's composition (`runtime.Composition`: `Providers`, `ToolHarnesses`, `Middleware`, `Events`, `Inputs`) at `BuildAsync()` for code agents and on save for stored ones, with `agent_provider_unknown`, `agent_provider_family_unsupported`, `agent_harness_unknown`, `agent_harness_function_unknown`, and `agent_middleware_unknown`. A harness is named by its exact activation identity; class names and case-insensitive matches are refused.
- One agent's settings stay with that agent: retry, circuit breaker, timeouts, error handling, PII protection, image handling, and permission overrides no longer run for every agent of the runtime.
- Typed errors replace message text: `AgentDefinitionExistsException`, `AgentDefinitionReadOnlyException`, `ThreadHasChildrenException`, `ThreadExecutionActiveException`, `ThreadExistsException`. `runtime.Agents.CreateAsync` and `UpdateAsync` validate and throw `ValidationException`; `IAgentStore.CreateAsync` saves atomically. Custom agent stores implement `CreateAsync`.
- A runtime built without an agent store or session store owns an in-memory one; agents in one process no longer share a default store. A hosted runtime uses the stores registered in the application's services unless the recipe names others.
- `runtime.Executions` lists, reads, queries, and waits for executions (`ListAsync`, `GetAsync`, `WaitForFinishAsync`, `QueryAsync`, `GetActiveAsync`, `GetStateAsync`, `GetActivityAsync`). `ThreadExecutionProjection` is renamed `ThreadExecution` and gains `IsTerminal` and `Models`. `ThreadExecutionQuery` finds one agent's runs across sessions; custom session stores implement `ISessionStore.ListExecutionStartsAsync`.
- `runtime.Content` uploads, lists, downloads, and deletes thread content. Deleting a session or thread now deletes its threads' content.
- `runtime.SessionStore` and the store extensions `SearchSessionsAsync`, `UpdateSessionAsync`, `UpdateThreadAsync`, `GetSubAgentsAsync`, and `ReadThreadDeliveriesAsync` are the one path to session and thread data.
- `AgentConfig.PlanMode` (`PlanModeConfig`) holds plan mode; `WithPlanMode` only sets it, and `PlanModeOptions` is removed. `AgentConfig.Shutdown.GracefulDrainTimeout` bounds disposal.
- Packages extend the runtime with features (`GetOrAddFeature`), feature-owned definitions, event roots and labels on runs (`AgentEvent.Labels`), events and requests no agent raised, and input types (`AgentRuntimeFeatureContext.AddInput<TInput>`, `IAgentInputHandler<TInput>`, `AgentInputContext`). `runtime.GetInputRoutingClass(type)` replaces the static `AgentInputEvent.GetRoutingClass`. `AgentRunConfig.FeatureRunConfigs` (`IAgentFeatureRunConfig`) carries a feature's per-run settings.
- `AgentRunOptions.ResponseFormat` sets the form of a run's answers; child agents do not inherit it.
- The iteration limit is a hard stop: a turn ends after `MaxAgenticIterations` model calls (default 10) with the termination reason `Maximum iterations (N) reached`. `ContinuationPermissionMiddleware`, `ContinuationRequestEvent`, `ContinuationResponseEvent`, `AgentConfig.ContinuationExtensionAmount`, and `WithContinuationExtensionAmount` are removed.
- `IAgentControlHook`, `CompositeAgentControlHook`, `AgentControlEnvelope`, and `IAgentToolAuthorizationGate` are removed. Nothing in the framework called them.
- Provider background responses are removed: `AgentConfig.BackgroundResponses`, `BackgroundResponsesConfig`, `WithBackgroundResponses`, `AgentRunConfig.BackgroundResponses`, `BackgroundResponsesRunConfig`. `AgentContextRunConfig.ToolInstances` and `SharedToolInstances`, which had no effect, are removed.
- A native library host sets the `HpdAgentApplication` MSBuild property; `NativeLib` no longer marks an application for the source generators.

Fixed:

- A background operation, including a background subagent, now queues its follow-up turn on the parent.
- `runtime.GetPendingRequests(thread)` returns pending permission requests.
- A turn ended by an output tool (including structured output in tool mode) saves results for its tool calls, so the next provider request is accepted.
- The committed `MessageTurnFinishedEvent` keeps the termination reason and changes made by after-turn middleware. The distributed response cache matches messages that carry thread identities.

### Threads, sessions, and runs

- Threads are not bound to an agent. `THREAD_CREATED` and `THREAD_UPDATED` drop `defaultAgentId` and refuse unknown fields; `Thread.DefaultAgentId`, `ThreadDescriptor.DefaultAgent`, `ThreadDefaultAgentBinding`, and `CreateSessionRequest.AgentId` are removed. A run that names no agent uses the runtime's default agent.
- A thread's record holds only its relations to other threads: `ThreadDescriptor.Parent` (the thread that created it) and the fork it came from. `ThreadKind`, `ThreadVisibility`, `ThreadListRequest.IncludeHidden`, the subagent fields on `Thread`, `ThreadDescriptor.RuntimeChild`, and `SubAgent.Metadata` are removed. HPD reads and writes no thread or session metadata: the fork keys, the reserved-name refusal (`thread_fork_reserved_metadata_key`), and the multi-agent session and thread keys are removed.
- Every run has a session. A run without `sessionId` creates one with its `main` thread (`AgentTurnResult.SessionId`, `ThreadId`). A run that names a session but no thread runs on `main`, creates `main` when the session has no threads, and throws `AmbiguousThreadException` when the session has threads but no `main`. Attached `Session` and `Thread` objects the store lacks are saved.
- `CreateThreadAsync` takes `description`, `tags`, `metadata`, and `parent`, written in one `THREAD_CREATED`; `cancellationToken` now follows `metadata`. `ThreadForkOptions` takes `Name`, `Description`, `Tags`, and `AgentId`. A taken thread id throws `ThreadExistsException`. `CreateSessionAsync` names the `main` thread `main`. Forks take the session lock.
- `runtime.GetThreadGraphAsync(sessionId)` returns `ThreadGraph` (`Threads`, `ForkGroups`) by one rule for the hosted route and the TUI. `ThreadForkGraph` is internal; `ThreadForkGroupMember.Thread` is a `ThreadDescriptor`. A projected thread's `CreatedAt` comes from its creation event.
- A user message whose `MessageId` is already on its thread is refused with `ThreadMessageExistsException`.
- Hard compaction is removed. Compaction is soft only and journals are append-only: `CompactionCommitMode`, `ISessionStore.ReplaceThreadEventsAsync`, `ThreadJournalReplaceResult`, `ThreadJournalReplacedException`, the rebase seed providers, and the journal generation (`ThreadJournalCursor(Generation, SequenceNumber)` becomes `ThreadJournalCursor(SequenceNumber)`) are removed. `CompactAtMessage` and `CompactAtTurn` lose `ExpectedJournalGeneration`. The thread-journal-rebased event is gone.
- `ISessionStore.TryPrepareSessionAsync`, `Session.Preparation`, `SessionPreparationDescriptor`, and `SessionPreparationResult` are removed.

#### Run admission

| Before | After |
| --- | --- |
| A busy thread made a run wait, or failed a second agent's input with `thread_execution_busy` | Every agent on a session store shares one line per thread, in arrival order |
| `AgentBusyBehavior.Wait`, `Reject` | `Join` (default), `Queue`, `Interrupt`, `Reject` |
| — | `AgentConfig.WhenBusy`, the agent's default; `AgentRunOptions.WhenBusy` is nullable and overrides it |
| `AgentRunStart` (`Started`, `Busy`, `NoExecution`) | `AgentAdmission` (`Started`, `Joined`, `Queued`, `Interrupted`, `Rejected`, `Duplicate`, `NoExecution`) on `run.Started` |
| `AgentInputResult.Steered`, `AgentInputResult.Rejected` | `AgentInputResult.NotRun`, carrying the `AgentAdmission` |
| `AgentInputDisposition.Queued` (`"queued"`) | `Started` (`"started"`) |
| A repeated `ClientInputId` ran again | It is admitted as `Duplicate` and does not run. Custom session stores implement `ISessionStore.RecordInputReceiptAsync`; `SessionStoreOptions.InputReceipts` keeps receipts seven days and 10,000 per session by default |
| A repeated cancel answered `NoActiveExecution` | A `CancelInputEvent` with a `ClientInputId` and `SessionId` answers with the first cancel's disposition |

- A user message sent while a turn runs joins that turn when the turn is the same agent's and still accepts input; the turn reads it before its next model request. Messages a cancelled or failed turn had not read are answered in one follow-up turn.
- `RespondInputEvent` answers any waiting request (`AgentInputResult.Responded`); `RespondInputEvent.ResponderId` is stored with the response. `CancelInputEvent` cancels one live execution or runtime-owned operation (`AgentInputResult.Control`). Both run as active control beside the work they target.
- The session store's `IThreadExecutionController` owns every execution, hosted or not. When an execution finishes, requests it left unanswered end with `AgentRequestTerminatedEvent` (`Abandoned`), and execution start and finish events are published live as well as committed. `ThreadExecutionState.Ownership` and `ThreadExecutionOwnership` are removed.
- Disposing the runtime ends inputs still waiting for their thread with `OperationCanceledException`; running turns drain for `GracefulDrainTimeout`.

#### Observation and events

- `runtime.Observe(ThreadSetScope)` replays every thread in a session (`ThreadSetScope.Session`) or a thread and its descendants (`ThreadSetScope.Thread`) from a `ThreadSetCursor`, then follows them live, with no event twice and none missed. `ReadAsync` starts from `ThreadSetReadStart.Beginning`, `After(cursor)`, or `Live`. A reader that falls behind ends its own observation with `ThreadSetObservationFellBehindException` instead of stalling every agent.
- `Observe` is the one routed reader: the routed `Subscribe` overloads returning `DeliveryInbox<AgentEventDelivery>` are removed. `Subscribe` stays for handlers and typed inboxes, live only, and gains a session scope. `runtime.GetPendingRequests(sessionId)` lists a session's waiting requests.
- A live observer reads each streamed message's text once. A replaying observation opened while a message streams reads the message whole.
- `THREAD_EXECUTION_STARTED` carries `Inputs` (`AgentTurnInput(ClientInputId, AuthorId, AuthorName)`), one per input the turn answers. `message.WithAuthorId(id)` sets a user message's author; `USER_MESSAGE` stores `authorId` and `authorName`.
- `runtime.SayAsync(thread, text, options, agentId)` writes an assistant message with no model call, behind a running turn. `SayAsync` on hook, function, and input contexts adds text to the running execution's output. `runtime.ReplaceMessageAsync` replaces a committed message (`ThreadMessageNotFoundException`).
- Events derive from named families (`[EventFamily]`), so one subscription receives a whole kind of activity. The family name appears in the event catalog, OpenAPI (`x-hpd-event-family`), and the generated clients. `ExecuteCommandEvent` becomes `AgentCommandEvent`, `FileMutationAppliedEvent` becomes `AgentFileEvent`, `LanguageServerEvent` becomes `AgentLanguageServerEvent`, and the debug bases become `AgentDebugSessionEvent`, `AgentDebugStateEvent`, and `AgentDebugProgressEvent` (`IDebugEvent` matches all three). An event may not derive from an abstract class that is not a family (`HPDAEVT008`). Regenerate clients.
- A stored event with an unknown name, or one that no longer fits its contract, is kept as `UnrecognizedAgentEvent` and logged; its thread loads, forks, and replays. `UnknownAgentEventDiscriminatorException` and `UnknownDurableAgentEventException` are removed. `FileSessionStore` and `HpdBaseSessionStore` take an optional logger.
- HPD-Events: `EventInboxOptions.FaultWhenFull` and `EventSubscriptionOptions.FaultWhenFull` end a full inbox with `EventInboxOverflowException` instead of making the publisher wait. A handler can dispose its own subscription.

### Runtime channels

A channel connects one conversation on a platform to the runtime. The platform's key finds the session the conversation lives in, so it continues on every message and after a restart.

- `runtime.Channels.GetOrOpenAsync(ChannelKey, ChannelOptions)` opens a channel in session scope; `AttachAsync(key, thread, options)` attaches one to a thread the application owns. `ChannelOptions.Binding` (`ChannelBinding.Agent`, `WorkflowBinding`) or `Route` chooses who answers on each send; `ResolveAsync` reports it. `ChannelOptions.Session` chooses the session of a key's first open.
- `channel.SendAsync(ChannelInput)` runs input; every run a channel starts carries the labels `channel.kind` and `channel.key`. `ChannelSendContext.RunAsync` runs a handler's input as the channel's run.
- `channel.ReadOutputAsync(start)` projects the channel's scope into `ChannelOutput` (turn, text, replacement, request, and `Other` cases) with resumable cursors. Requests carry a `ChannelRequestPrompt`; answer with `channel.RespondAsync`. Packages add prompts with `AddRequestPrompt`. `GetPendingRequests()` returns `ChannelPendingRequest`. `InterruptAsync(interruptId)` cancels the conversation's running turn once per id.
- `CloseAsync(reason, cancelTurnsAfter)` ends every reader. Disposing the runtime closes every channel.
- `IAgentMiddleware.OnChannelOpenedAsync` (`ChannelOpenedContext`) runs once per key before its first input; input waits up to `AgentRuntimeBuilder.WithChannelOpenedTimeout` (5 s). A throwing hook reaches `OnErrorAsync` with `ErrorSource.Channel`.
- `IChannelStore` keeps each key's scope, aliases, and checkpoint: in memory by default, `WithChannelStore(path)` for files, `AddHpdBaseChannelStore()` for HPD Base. A session or thread belongs to at most one channel; a conflicting key is refused with `ChannelScopeInUseException` (`channel_session_in_use`).
- `context.Channel` on hook, function, and input contexts gives the channel's key, scope, sender, and capabilities (`AgentChannel.AddCapability<T>`); subagents see the same channel. `FunctionExecutionContext.Labels` gives the run's labels.
- `WorkflowBinding(WorkflowId, ThreadId)` answers each input with a workflow run whose `Output` is the reply, with no model call (`WorkflowRunFailedException` on failure).
- `AgentInputContext.CommitMessagesAsync` and `Labels`, `AgentInputEvent.UserMessages`, and `ChannelInput.ToUserMessage()` let a package input write messages.
- A forked thread's copied events drop `channel.kind` and `channel.key`.

### Configuration, tool harnesses, and middleware

A tool harness or middleware that takes configuration declares a config record and takes `IConfig<T>` in its constructor. `config.For(context)` returns the run's value; `config.AgentDefaults` the agent's. Global middleware takes per-run overrides (`run.Middlewares.For<M>().Override(...)`, YAML `middlewares:`), and generated `...Overrides` types contain only `[RunOverridable]` properties.

| Before | After |
| --- | --- |
| `IHarnessConfig<T>` | `IConfig<T>` |
| `IHarnessConfigurationContext`, `HarnessConfigurationBinding` | `IConfigContext`, `ConfigBinding` |
| `HarnessRunSettingAttribute` | `RunOverridableAttribute` |
| `IHarnessSettingsValidator.ValidateSettings()` | `IConfigValidator.Validate()` |
| `HarnessConfigurationContract`, `HarnessSettingSchema`, `HarnessSettingKind`, `HarnessConfigJson` | `ConfigContract`, `ConfigSchema`, `ConfigKind`, `ConfigJson` |
| `HarnessOverrideValue<T>`, `IHarnessOverrides` | `OverrideValue<T>`, `IConfigOverrides` |
| `HookContext.Config` (and runtime and input contexts) | `AgentConfig` |
| `ToolHarnessMiddlewareDescriptor.Settings`, `MiddlewareFactory.Settings` | `Config` |

- Removed: `ToolHarnessReference.MiddlewareConfigs` (`middlewareConfigs` is refused), `[HarnessConfigurationSection]`, `[MiddlewareConfiguration]`, `[ToolHarnessJsonContext]`, constructor inference from `Config` or `Options` type names, `MiddlewareFactory.ConfigType` and `CreateFromConfig`, the `ToolHarnessActivationContext.Get*Configuration*` methods, and `ToolHarnessMiddlewareDescriptor.UsesHarnessConfiguration` and `ConfigurationType`.
- `WithMiddleware<M>(config)` and `ConfigureMiddleware<M>(config)` configure middleware. Registering an instance of a configurable middleware, or registering one in DI, fails (`middleware_config_conflict`). `[Middleware]` requires a nonempty, case-sensitive identity.
- The Coding harness `Environment` and `LanguageServer` properties become the `coding.environment` and `coding.languageServer` middleware entries.
- `AgentConfigUpdate` gains `planMode`, `permissions`, `imageHandling`, `whenBusy`, and `voice`.

### Subagents

- Subagents run on the parent's runtime. `SubAgent.FromConfig` registers a code agent; `SubAgent.FromAgentId` names any agent the runtime knows, code or stored. Harness subagents are never written to the agent store. A subagent gets the runtime's shared middleware, including `WithPermissions()` and `WithSandbox(...)`; a middleware its definition declares replaces the shared one of the same type for it.
- A subagent's configuration is resolved on every run, including `continue`, from the runtime, the subagent's `AgentConfig`, and the parent's current subagent run configuration. It is no longer stored: `SubAgentExecutionPolicy`, `SubAgentClientSelectionSource`, the propagation-state records, and the `subagent_*_not_portable` and `subagent_locked_client_override_forbidden` errors are removed. A parent with a literal API key can run subagents, and the key is never journaled.
- `AgentInputEvent.SubAgentRunConfigs` carries subagent run configs for a run, each with a `SubAgentRunConfig.Target` (`SubAgentTarget.All`, `Agent(id)`, or `Declared<T>(member)`); an exact entry keeps its middleware and evaluations. `SubAgentRunConfig.ClientInheritance` (`AgentClientInheritance`) and `PropagationScopes` choose per client family what a child takes from its parent. A subagent now gets its caller's non-chat client objects when it inherits them.
- A subagent and its descendants use the parent run's `Workspace` and `Security` unless a `SubAgentRunConfig` sets them; a child of an `AutoApprove` run auto-approves too.
- A subagent's thread is always in its parent's session, as `Fresh` or `Handoff`; `SubAgentContextPolicy.Isolated` and `context: "isolated"` are removed.
- The runtime composes and does not lock: `AgentRunOptions.SubAgent` and `Controller`, `SubAgentRoute`, controller grants, `SubAgentControllerGrantedEvent`, registry tombstones and availability, `SubAgentForkPolicy`, `SubAgentForkOptions`, `AgentConfig.DefaultSubAgentForkOptions`, and `ThreadForkOptions.SubAgents` are removed. Send input to a subagent's agent and thread like any agent. A fork copies the thread's events, including the children its history names. `GetSubAgentsAsync` returns `SubAgentChildReference` values. `SubAgentActivity` is renamed `ThreadActivity`.

### Agent client access

| Before | After |
| --- | --- |
| `AgentClientSet.Chat`, `TextToSpeech`, `SpeechToText`, `Realtime`, `ImageGenerator`, `EmbeddingGenerator`, `HostedFiles` | `GetChatAsync` (new), `GetTextToSpeechAsync`, `GetSpeechToTextAsync`, `GetRealtimeAsync`, `GetImageGeneratorAsync`, `GetEmbeddingGeneratorAsync`, `GetHostedFilesAsync` |
| `AgentClientSet.GetProviderComponentAsync` | `GetVoiceActivityAsync<T>` and `GetEndOfTurnAsync<T>`, resolved from the agent's configuration |
| `AgentClientSet.Empty`, `ForChat`, public constructor | Removed or internal |
| `ProviderFamilyClientRuntime` (public) | Internal |

`AgentRuntime.AcquireClientsAsync(agentId, run?)` (also on the feature context) returns an agent's clients for work outside a run, resolved as its runs resolve them: run selection, client objects, provider configuration, family middleware, client cache, and credentials. Dispose the set to release them. The old properties were filled only for client objects, so a named provider such as `WithElevenLabsTextToSpeech` was null through them.

### Providers

- Provider validation returns stable `ProviderValidationIssue` values. Client resolution and authentication failures expose `ClientSetupDiagnostic` through typed exceptions and `MessageTurnErrorEvent.ClientSetup`; a direct `RunAsync` caller catches `IClientSetupFailure`. The generated TypeScript event contract includes `clientSetup` on `MESSAGE_TURN_ERROR`.
- `HPD-Agent.AspNetCore` adds a provider credentials store: `AddProviderCredentialStore(directory)` keeps saved API keys (`ISecretStore`) and OAuth authorizations in one Data Protection encrypted file store, and hosted runtimes resolve saved keys through it. The provider account management service lists sign-in methods and accounts, runs browser and device sign-in, signs out, and manages saved connections.

### The model transport is explicit

| Before | After |
| --- | --- |
| `AgentModelTransportMode.Auto = 0`, `Chat = 1`, `Realtime = 2` | `Chat = 0`, `Realtime = 1` |
| `AgentClientsConfig.Transport` was `AgentModelTransportMode`, default `Auto` | `AgentModelTransportMode?`, default `null` (not set) |
| `clients.transport` in JSON was a number | `"chat"` or `"realtime"`. `"auto"`, numbers, and other names are refused |
| A subagent used its parent's transport when it set none | A subagent never inherits its parent's transport |
| A `Realtime` run with no realtime client threw `InvalidOperationException` | It fails with the client setup diagnostic `transport.realtime_client_required` |

A run uses the first transport set: the run's `Clients.Transport`, the agent's, the runtime default, then `Chat`. A configured realtime client never selects `Realtime` by itself. An agent's own `Clients.Transport` now reaches its runs. `AgentConfig.WithTransport` sets an agent's transport; `AgentRuntimeBuilder.WithDefaultTransport` sets it for every agent that sets none. A `Chat` run with no chat client but a realtime client fails with `transport.chat_client_required`. The generated TypeScript `transport` is `"chat" | "realtime"`.

### Workflows replace multi-agent orchestration

| Before | After |
| --- | --- |
| `HPD-Agent.MultiAgent`, `HPD.MultiAgent.*` | `HPD-Agent.Workflows`, `HPD.Agent.Workflows.*` |
| `AgentWorkflow.Create()` ... `BuildAsync()`, `workflow.RunAsync(input)` | `AddWorkflow(id, graph)`, `runtime.RunWorkflowAsync(id, input)` |
| `AgentWorkflow.FromFile(path)` returning a builder | `AgentWorkflow.FromFile(path)` returning a `GraphConfig` for `AddWorkflow` or `runtime.Workflows` |
| `[MultiAgent]`, `[MultiAgent<T>]` returning `AgentWorkflowInstance` | `[Workflow]`, `[Workflow<T>]` returning `GraphBuilder`, `GraphConfig`, or `WorkflowRef` |
| `StreamEvents` on the attribute | Removed. A workflow's events are always seen under the caller's thread |
| `ToolCallType`, `HPDCapabilityKind`, `CapabilityFunctionKind` value `MultiAgent` | `Workflow` |
| `AgentOperationSourceKind.MultiAgent` | Removed. Workflow operations use `Workflow`; `ProviderOperation` keeps its saved value |
| `IMultiAgentWorkflow`, `MultiAgentRuntime` | Removed |
| `WorkflowHostBinding` | The runtime builder |
| `MapHPDMultiAgentApi`, `IHPDMultiAgentWorkflowBackend`, `AddHPDMultiAgentHpdBase` | `MapHPDWorkflowApi`; `AddHpdBaseWorkflowStore`, `AddHpdBaseWorkflowQueue` |
| `WorkflowTracingObserver` | `WorkflowTracing` |
| `MetricsObserver`, `WorkflowMetrics`, conversation policies, router agents, per-layer streaming | Removed. Share a thread, use handoffs, and subscribe to events |

**Saved data:** a thread in which an agent called a `[MultiAgent]` tool no longer loads.

- A workflow tool call returns the output node's answer, not every node's text. A workflow file is an HPD-Graph file. A node names a registered agent (`agentId`), writes its own (`agent`), or names a file beside the workflow file (`agentFile`). Node ids are agent ids in the workflow's runtime.
- An agent node can answer with a JSON schema, one of several named shapes, or a handoff to another node; each property of an answer is an output edge conditions can test. A C# type becomes its schema when the node is added.
- `runtime.Workflows` creates, reads, updates, and deletes saved workflows in an HPD-Graph definition store given with `WithWorkflowStore`; `AddHpdBaseWorkflowStore` is durable. A run keeps the revision it started with. `IGraphDefinitionStore` gains `CreateAsync`, `SaveIfUnchangedAsync`, and `PersistenceCapability`, and also keeps executions, checkpoints, and claims, so custom stores implement them.
- A stopped run can be resumed: `runtime.WorkflowRuns` lists, resumes, and cancels runs. A run keeps its run configs; a workflow and its nodes take subagent run configs as well. Graph checkpoints carry the whole run state.
- `QueueWorkflowAsync` runs a workflow later or in the background, with a due time and an idempotency key. The queue is in memory unless `WithWorkflowQueue` gives another; `AddHpdBaseWorkflowQueue` is durable.
- Workflow runs have a root thread beneath the thread that started them, node threads beneath it, run labels, and one final event for every ending; workflow events are durable. Nodes queue on a shared thread (`WhenBusy = Queue`), and a subagent inside a node counts toward the workflow depth limit.
- Node approvals: a workflow asks as a runtime request on the run's root thread, answered with Approve or Reject. `WorkflowApprovalRequestedEvent` carries the node's output.
- `MapHPDWorkflowApi` maps the workflow routes of a hosted runtime, with `HpdWorkflowClient` for .NET and `WorkflowClient` for TypeScript.

### HPD-Graph

- **Breaking.** Graphs are written in one format: `start`, `output`, node ids as keys, `handler`, `with`, `when`, `limit`, and `cases`. The old member names are refused, so saved graphs and queued activations in the old form no longer load. Settings left out load as their defaults.
- Conditions: `In`, `NotIn`, `IsTrue`, `IsFalse`, named conditions, value paths, nested fields, and `$nodes` and `$input` paths. Comparisons are case-sensitive unless a condition says otherwise, values of different kinds do not compare, and a missing path fails every comparison except not-exists. Routing: ordered case groups and a traversal limit per edge. A default edge is followed only when no other conditional edge from its node is.
- A map node writes its results as the `results` output, not as a bare list, and runs every item at once unless `maxParallel` limits it. A sub-graph or map item returns its output nodes' outputs, and starts without the outer graph's node results.
- **Breaking.** A node asks a person only through `RequiresApproval` (a message, an optional condition, and an optional timeout that fails or approves; saved with the graph). A graph asks through its event coordinator unless an `INodeApprover` is registered. `Suspended.ForHumanApproval`, `SuspendReason.HumanApproval`, `NodeApprovalTimeoutEvent`, `SuspensionOutcome`, and `SuspensionOptions` (with `WithSuspensionOptions`, `WithActiveWait`, `WithImmediateSuspend`, and the `suspensionOptions` document key) are removed. A node that suspends for an external task saves its checkpoint and stops the run; a checkpoint that cannot be saved fails the run. `ExecuteStreamingAsync` and `StreamingOptions` are removed; subscribe to the context's event coordinator.
- **Breaking.** HPD-Graph sets no limits of its own: no iteration limit (it was 10, or 25 with iteration options), no limit on nodes running at once (it was four per processor), and no polling wait limit (it was an hour). `IterationOptions.MaxIterations` is removed. A limit that is set must allow something to happen. `[Workflow]` tools have no timeout unless `TimeoutSeconds` is set (it was 300). A loop whose condition never fails runs until it is cancelled.
- `GraphBuilder` gains `Start`, `Output`, and settings, and validation refuses names that point at nothing.
- Fixed: a node run again by a loop receives the output that sent it round; a node whose outputs a loop cleared no longer counts as having them.

### HPD-Agent.Audio removed; HPD-Agent.Voice is the audio package

**Breaking.** No aliases, no mapping of old fields, no legacy event decoder.

- Deleted packages: `HPD-Agent.Audio`, `HPD-Agent.Audio.LiveKit` and `HPD-Agent.Audio.LiveKit.NativeAssets` (with the LiveKit source generator), and `HPD-Agent.Audio`'s browser and telephony projects. `HPD-Agent.Voice` and `HPD-Agent.Voice.AspNetCore` are the audio packages. `HPD-Agent.Providers.Audio.OpenAI` and `.ElevenLabs` build on `HPD-Agent.Voice`; `HPD-Agent.Providers.Audio.Silero` and `.SmartTurn` build on the HPD-RealtimeMedia detector packages.
- Removed from core: `AgentConfig.Audio` (`AudioConfig`, the `audio` JSON key), `AgentRunConfig.Audio` (`AudioRunConfig`), `WithAudio`, `WithAudioRuntimeAttachment`, `WithLiveKitAudioTransport`, `WithManagedLiveKitAudio`, `AudioInputMode`, `AudioOutputMode`, `AudioTransportConfig`, the audio policy, pacing, and assistant-output types (`HPD.Agent.Audio`, `.Output`, `.Policies`), and the `MaximumAudio*` validation limits. A definition with an `audio` section is refused as an unknown field. `VoiceConfig` (`voice`) is the one audio configuration.
- Removed inputs: `AudioSessionInputEvent` (`AUDIO_SESSION_INPUT`), its handler, `AgentInputResult.AudioSession` (`"audioSession"`), and the `SessionControl` routing class; `AgentInputRoutingClass.ActiveControl` is now `1`.
- Removed events: the `AssistantAudio*` output and playback events, except `AssistantAudioDeltaEvent` (see [Realtime calls](#realtime-calls)). A stored one is read as `UnrecognizedAgentEvent`. The three `UserAudioTranscript*` events stay.
- Removed: the core runtime-participant coordinator (`RuntimeParticipant*V1`), and the `GraphExecutableFactoryCatalog` and `LiveAudioParticipantCatalog` generators (HPDA005 to HPDA007 are removed rules).
- `PushTextInputAggregationMode` moves to `HPD.Agent.Voice.Providers`; `PushTextToSpeechStreamRequest.PacingOptions` is removed (no provider read it).
- `VoiceConfig.Uploads` (`VoiceUploadsConfig`, also on `VoiceRunConfig`) decides what a run does with an audio file in a user message. A chat model is assumed not to hear audio. `UploadedAudioHandling` is `Transcribe` (the default: a transcript from the agent's speech-to-text client; with none the run is refused with `uploaded_audio.no_speech_to_text`), `ReferenceOnly`, `Reject`, or `SendToModel` (the file unchanged, for chat models that take audio). Refusals are `AgentRunConfigurationException`s with codes `uploaded_audio.*`. A realtime run always gets the file as audio. `AudioContent.TranscribedFromPropertyKey` marks a transcript, and `ReadAloud = WhenInputWasAudio` counts it as audio input.

### HPD.Agent.Authority removed

**Breaking.** No aliases or replacement types.

- Deleted the core `HPD.Agent.Authority` namespace: the authority journal (`IAuthorityJournalV1`, file and in-memory journals), the capacity, privacy capture-grant, and copy-reservation ledgers, semantic input acceptance and handoff, session lifecycle admission, the provider catalog (`ProviderCatalogV1` and its contribution types), and their wire codecs. Only the deleted audio stack used them.
- `ProviderComposition.AuthorityCatalog`, `ProviderAuthorityCatalogFactoryV1`, and the generated `GeneratedProviderComposition.AuthorityCatalog` accessor are removed.
- Deleted the `AuthorityId`, `AuthoritySchemaLedger`, `CapacityDimension`, and `CapacityGovernance` source generators and their manifests. HPDA001 to HPDA004 are removed rules.
- Session journals, thread stores, and channel stores are unaffected. Authority journal files written by earlier builds are no longer read.

### Voice calls

`HPD-Agent.Voice` and `HPD-Agent.Voice.AspNetCore` answer phone and browser calls with a runtime's agents.

- `AgentConfig.Voice` (`VoiceConfig`, set with `WithVoice`) holds how an agent behaves on a call: greeting, approvals, read-aloud, barge-in, end of turn, output chunking, recording, and uploads. `AgentRunConfig.Voice` (`VoiceRunConfig`) overrides it for one run, without the greeting. Both are in agent JSON as `voice`, refuse unknown fields, and write enums as names. Hosted `PATCH /agents/{agentId}` takes `voice`.
- `AddVoice` answers calls on the runtime: each caller has one channel, keyed `("call", caller)`, on the default agent unless `VoiceOptions.Binding`, `Route`, or `Session` say otherwise, with `WhenBusy = Interrupt`. `AddWebRtcCalls` and `AddSipCalls` add routes on a call host the runtime owns, `AnswerCallAsync` answers a call from any host, and `DialAsync` places a call.
- In ASP.NET Core, `AddVoiceCalls` adds the application's call host, answered by the hosted runtime, and `MapVoiceCalls` maps its routes.
- On a `Chat` agent a call runs voice activity and end of turn (the agent's `Clients.VoiceActivity` and `Clients.EndOfTurn`, else Silero and Smart Turn), streaming speech-to-text committed at each end of speech, the turn sent to the caller's channel, and the reply spoken with the agent's text-to-speech client as it is synthesized. On a `Realtime` agent the call has one realtime session for the whole call and plays the model's audio. Without a speech-to-text client a chat call is not heard and `UserAudioTranscriptFailedEvent` reports `stt.not_configured`.
- Barge-in pauses the agent's speech after `BargeIn.MinSpeech`. A real turn (at least `MinWords`, not a backchannel) cuts it, interrupts the running turn, and stores what the caller heard as the reply; with no turn, speech resumes after `FalseInterruptionTimeout`. `IPlaybackTracker` reports what was heard. Hanging up keeps what was heard.
- `GreetingMiddleware` says `Greeting` when a call starts, not again within `GreetingRedialWindow` (2 min), and not on a call that continues a conversation (`CallStartedContext.ContinuesConversation`). Permission requests are asked aloud and answered by speech or keypad (`Approvals`, `ApprovalTimeout`). `ReadAloudMiddleware` speaks the replies of runs that are not calls (`ReadAloud`) and stores the audio with `SpeechOutputArtifactCapturedEvent`. `AddVoice` registers both.
- A call's agent is fixed when the call opens: `VoiceOptions.Route` runs once, with no input. Use transfer or bridge to reach another agent or a person.
- `ICallControl.TransferAsync` does a SIP blind transfer (`CallTransferException` on refusal; success ends the call `Transferred`). `BridgeAsync` dials with `VoiceOptions.Dialer` and joins the calls, holding the agent while bridged (`CallBridgeException`). With no `VoiceOptions.Dialer`, `DialAsync` and `BridgeAsync` use the first route added that dials (SIP, Twilio, or LiveKit with SIP). `Recording.CallAudio` stores a stereo WAV of the call; `Recording.ReplyAudio` stores each spoken reply as heard.
- `IVoiceCallMiddleware` adds `OnCallStartedAsync` and `OnCallEndedAsync` hooks to shared middleware. `CallStartedContext` has `CallId`, `AgentId`, `Voice`, `IsFirstCall`, `SinceLastCall`, `ContinuesConversation`, and `SayAsync`; `CallEndedContext` has `CallId`, `AgentId`, `Reason`, and `Duration`.
- Settings: `VoiceBargeInConfig` (`Enabled`, `MinSpeech`, `MinWords`, `ResumeAfterFalseInterruption`, `FalseInterruptionTimeout`), `VoiceTurnConfig` (`CompleteSilence`, `IncompleteSilence`, `CompleteThreshold`, `TranscriptWait`, `Commits`, `CommitTimeout`, `IgnoreBackchannels`, `Preemptive`), `VoiceOutputConfig` (`Chunking`, `MaxChunkCharacters`, `StripMarkdown`, `TranscriptTiming`), `VoiceRecordingConfig` (`CallAudio`, `ReplyAudio`).
- Events: `CallStarted`, `CallEnded` (with `CallerTurns`, `AgentTurns`, `Interruptions`, and `Agents`), `CallTransferred`, `CallBridged`, `CallBridgeEnded`, `CallRecordingCaptured`, and `CallFailed` are durable. `CallerSpeechStarted`, `CallerSpeechEnded`, `CallTurnLatency`, and the `SpeechOutput*` family (including `SpeechOutputPaused` and `SpeechOutputResumed`) are live only, except the durable `SpeechOutputArtifactCaptured`. `CallFailedEvent` hangs up a call that could not be set up, with `Error` (`ProviderErrorInfo`) and the client `Family` that did not resolve.
- **Breaking:** `SpeechOutputFailedEvent` carries `Error` (`ProviderErrorInfo`) in place of the string `ErrorMessage`: the text-to-speech provider's classified error, or a framework code (`tts.not_configured`, `tts.no_audio`, `tts.format_unplayable`, `tts.synthesis_failed`, `speech.playback_failed`). `SpeechOutputFailedEvent` and `CallFailedEvent` implement `IErrorEvent`.
- **Breaking:** `SpeechOutputProgressEvent.HeardTextLength` is replaced by `Text`, the text spoken so far; a last progress event carries the whole message before `SpeechOutputCompletedEvent`. `VoiceOutputConfig.TranscriptTiming` (`Spoken` default, `Generated`) chooses when it is released. `VoiceOutputConfig.FirstChunkMinCharacters` is removed: a sentence goes to speech at its end mark.
- **Behaviour change:** `UserAudioTranscriptDeltaEvent.Text` is the transcript so far, from the start of the message, not an increment.
- Preemptive replies: on a final transcript while the caller is quiet, the reply starts before the end of turn, held unspoken with no tool run; the sent turn adopts it when its text, history, instructions, and tools match, else it is dropped. `VoiceTurnConfig.Preemptive` (`VoicePreemptiveConfig`: `Enabled` true, `MaxAttempts` 3, `MaxSpeechDuration` 10 s, `Timeout` 5 s). Core: `AgentChannel.PrepareReplyAsync`, `ChannelReplyPreparation`, `ChannelReplyPreparationOutcome`.
- Text-to-speech connections are warmed at call open (`ISpeechConnectionWarmup`, implemented by the OpenAI and ElevenLabs clients) and after 45 s idle; synthesis works one sentence ahead, in order, and is cut with the turn (`IOutboundSpeech.CutTurnAsync`).
- A late first interim waits for its final; a turn of several utterances is one transcript under the user message's id; a turn ending in a hesitation waits twice `IncompleteSilence`, and one of only hesitation is not sent; a caller's turn ends on the end-of-turn clock even with no new audio.
- Feature contexts gain `SharedMiddleware`, `ReportErrorAsync`, `WaitForChannelOpenedAsync`, `ResolveTransport`, `AcquireClientsAsync`, and `ContentStore`.
- OpenAI text-to-speech streams `/v1/audio/speech` as it arrives, for every model. OpenAI streaming speech-to-text connects with `intent=transcription`.
- On net10.0, `HPD-Agent` references `System.Text.Json` 11.0.1 (also for consumers, `buildTransitive`): the net10.0 source generator dropped the init defaults of a partly given record section, such as `voice.turn`.

#### Twilio and LiveKit routes

- `AddTwilioCalls(TwilioCarrierOptions, Action<CarrierCallsBuilder>?)` answers Twilio Media Streams calls on a carrier endpoint the runtime owns (`runtime.CarrierCalls`: `HandleWebhookAsync`, `AuthorizeMediaSocket`, `RunMediaSocketAsync`) and dials through Twilio's REST API. Playback is confirmed by Twilio's marks, so an interrupted reply keeps the text the caller heard. It can be added once.
- `AddLiveKitCalls(LiveKitOptions)` answers participants of LiveKit rooms (`runtime.LiveKitCalls`) and dials through LiveKit's SIP trunk when `LiveKitOptions.Sip` is set. It needs libopus (`HPD-Audio.Codecs.Opus.Native` ships it).
- `HPD-Agent.Voice` references `HPD-Audio.Carriers.Twilio` and `HPD-Audio.LiveKit`.

#### Calls on a thread

- `runtime.AnswerCallAsync(call, ThreadKey thread, string? agentId = null, ct)` runs a call on a thread the application owns: the call continues the thread's history, on its own channel `("call", callId)` attached to the thread and not persisted. One live call per thread. A missing session or thread, no agent, or a busy thread throws `InvalidOperationException`; an unknown agent throws `KeyNotFoundException`.
- `runtime.AnswerWebRtcOfferAsync(offer, caller, thread, agentId?, endpoint?, ct)` answers a browser offer with a call on the thread. Refusals are `AudioCallException` (`NotFound`, `InvalidRequest`, `InvalidState`).
- `MapVoiceCalls` also maps `POST`, `PATCH`, and `DELETE /sessions/{sessionId}/threads/{threadId}/voice` when a WebRTC route is added: the offer and an optional `agentId` query parameter in, `{sdp, type, pc_id}` out, refusals as `application/problem+json` (`not_found` 404, `invalid_state` 409, `invalid_request` 400). The caller comes from the WebRTC route's `IdentifyCaller`; `WebRtcRoute` (`GetServices<WebRtcRoute>()`) exposes an `AddWebRtc` route's endpoint, options, and `IdentifyCaller(HttpContext)`.
- TypeScript: `@hpd-research/hpd-agent-client/voice` exports `connectVoice` and `VoiceCall` (`transcript`, `text`, `request`, `state`, `event`; `respond`, `interrupt`, `hangUp`, `thread`). `@hpd/realtime-media-client` is an optional peer dependency used only by that entry point. `HpdTransport` gains `resolveUrl`, `clientHeaders`, and `clientFetch`.

#### Streaming speech-to-text commits

**Breaking.** No aliases or migration.

- The streaming speech-to-text contracts are public in `HPD-Agent.Voice` (`HPD.Agent.Voice.Providers`). The push text-to-speech contracts, `TextToSpeechCapabilityProfile`, `AudioSessionId`, `OutputFlowId`, and `ResponseId` move there from `HPD.Agent.Audio` and `HPD.Agent.Audio.Output`.
- A final transcript names the commit it answers (`StreamingSpeechToTextObservation.CommitOperationId`). A commit with no audio is `StreamingSpeechToTextCommitDispatchOutcome.Empty` and is not an error. Padding a provider adds is `StreamingSpeechToTextCommitDispatch.PaddingSamples`.
- `StreamingSpeechToTextCommitStrategy` means the same for every provider; `Manual` is the default.
- On calls, `VoiceTurnConfig.Commits` (`Local` default, or `Provider`) chooses who commits, and `VoiceTurnConfig.CommitTimeout` (5 s) lets go of a commit whose final never arrives. A final for a turn already sent is dropped.
- OpenAI: provider turn detection on `gpt-transcribe`, tuned with `OpenAISttOptions.ServerVadThreshold`, `ServerVadPrefixPaddingMilliseconds`, and `ServerVadSilenceDurationMilliseconds`; several commits in flight; an empty commit no longer fails the session.
- ElevenLabs: `VadThreshold`, `VadSilenceThresholdSeconds`, `MinSpeechDurationMilliseconds`, and `MinSilenceDurationMilliseconds` are validated; commits shorter than 0.3 s are padded and empty ones skipped.

#### Silero and Smart Turn providers

**Breaking.** No aliases or migration.

- `HPD-Agent.Providers.Audio.Silero` creates `IVoiceActivityDetector` components over `HPD-Audio.VoiceActivity.Silero` and no longer references `HPD-Agent.Audio`. In `WithSileroVoiceActivity(string? modelPath = null, ...)` the model path is optional; null uses the shipped model.
- `SileroModelArtifact` moves to `HPD.Audio.VoiceActivity.Silero`; `OfficialSha256` and `OfficialLength` are `Sha256` and `Length`; `OnnxRuntimeVersion` and `NativeRuntimeAssets` are removed. `SileroAudioProvider` implements `IProviderClientFactory<IVoiceActivityDetector>` instead of `IVoiceActivitySourceProvider`.
- New `HPD-Agent.Providers.Audio.SmartTurn` (provider key `smart-turn`) with `WithSmartTurnEndOfTurn` and `SmartTurnEndOfTurnOptions`.
- `SileroVoiceActivityModel.Shared` and `SmartTurnDetector.Shared` load each model once per process per settings.

#### Realtime calls

- `RealtimeCallSession` holds one realtime provider session for a whole call: a call adds it to its channel as a capability, streams audio with `AppendAudioAsync`, ends turns with `CommitTurnAsync`, and disposes it at hang-up. It is the one reader of its provider session for the call; realtime runs outside a call read the provider session directly.
- A new realtime session is given every message it has not seen (user, assistant, and system text, tool calls, and results), in order, as conversation items before the turn. No response request carries input items. A non-call run about another conversation opens a new session. The OpenAI provider sends assistant items as `output_text`.
- A message ID over 32 characters, or with characters other than letters, digits, `_`, and `-`, is sent to the provider as `item_` plus 27 hex digits of its SHA-256.
- Spoken approvals: while a permission request waits, the caller's speech is committed with `RealtimeCallSession.CommitAnswerAsync`, with no response asked for. Its transcript goes to the returned `RealtimeCallAnswer` (`ReadTranscriptAsync`, `RealtimeCallAnswerTranscript`); `RealtimeCallAnswer.DeleteAsync` removes its item from the model's conversation, and `ContinueAsTurn` keeps it as a turn when the request closed elsewhere first. Keypad answers still work on phone lines.
- The caller's transcript of each turn is published as it arrives (`RealtimeCallSession.PublishesCallerTranscripts`, `ReadCallerTranscriptsAsync`, `RealtimeCallerTranscript`). Call sessions always request caller transcription (OpenAI default `gpt-live-transcribe`), and the agent's speech publishes `SpeechOutputProgressEvent` as on a chat call.
- A realtime turn ended by a denied permission asks the model for no response (`IAgentInteractiveModelTurnExecutor.SubmitToolResultsAsync(results, request, requestResponse, ct)`, a default interface method). A realtime turn that ends in a tool call reads its response to `response.done`.
- `AssistantAudioDeltaEvent` (`ASSISTANT_AUDIO_DELTA`) streams a realtime model's speech for an assistant message. Live only; the generated TypeScript client includes it.
- Realtime runs decode uploaded MP3 and WAV to PCM and refuse other compressed formats. A user message with no text is stored in its place so its transcript can fill it.
- New realtime messages: `DeleteConversationItemRealtimeClientMessage` (`ItemId`) and `ConversationItemDeletedRealtimeServerMessage` (`ItemId`). The OpenAI realtime client sends `conversation.item.delete`, maps `conversation.item.deleted`, and sets `ErrorRealtimeServerMessage.OriginatingMessageId` from the error's `event_id`. A provider that does not support deletion ignores the message.
- On a realtime call, barge-in pauses and cuts playback and replaces the stored reply with what the caller heard, but Microsoft.Extensions.AI 10.11 cannot cancel the provider's response, truncate the model's item, or clear its input buffer: the model's own context keeps its whole reply, and the next turn waits for the running response to end.

### Bots

**Breaking.** No aliases. Bot adapters run on runtime channels; `BotChannels` in `HPD-Agent.Bots.Abstractions` is the shared part every adapter uses.

Conversation keys changed on every platform, so a conversation that talked to the bot before starts a new HPD conversation on its next message:

| Platform | Before | After |
| --- | --- | --- |
| Slack | Session key `slack:{channel}:{thread_ts}` | `slack` / `{team}:{channel}:{thread_ts}` |
| Discord | `discord:{guild}:{channel}:{thread}`; top-level mentions shared the channel's session | `discord` / `{guild}:{channel}:{thread}`; each top-level mention is its own conversation |
| Telegram | `telegram:{chat}` or `telegram:{chat}:{topic}` | `telegram` / `{chat}:{topic}` |
| WhatsApp | `whatsapp:{phone_number_id}:{wa_id}` | `whatsapp` / `{phone_number_id}:{wa_id}` |
| Teams | `teams:{conversation}:{service url}`, base64url-encoded | `teams` / `{conversation id}` |

| Before | After |
| --- | --- |
| `BotStreamingRunner`, `BotStreamingRequest`, `BotStreamingCallbacks` | `BotChannels` and the adapter's `IBotChannelRenderer` |
| `BotThreadGate` (a busy conversation dropped the message) | The channel's admission: `WhenBusy` (`Join` default), `Queue`, or `Reject` |
| `PlatformSessionMapper`, `TryAddPlatformSessionMapper()` | The runtime's channel store; `BotChannelConfig.Session` picks a new conversation's session |
| `BotDebounceTimer`; `BotStreamingOptions.Strategy`, `DebounceMs`; `HpdStreamingAttribute.DebounceMs` | `BotStreamThrottle`; `BotStreamingOptions.EditInterval`; `HpdStreamingAttribute.EditIntervalMs` |
| `*BotConfig.AgentId`, `ResolveAgentId()` | `Binding` or `Route`, from `BotChannelConfig`, which every bot config derives from |
| `SlackBotConfig.StreamingDebounceMs`, `DiscordBotConfig.StreamingDebounceMs`, `TelegramBotConfig.StreamingDebounceMs` | `services.Configure<BotStreamingOptions>("slack" / "discord" / "telegram", o => o.EditInterval = ...)` |
| `SlackBotConfig.PermissionTimeout`, `SlackThreadId`, `SlackPermissionContext` | Removed |
| Bot constructors took `SessionManager`, `AgentManager`, or a session mapper | They take `HPDAgentHost`; each bot exposes `Channels` (`BotChannels`); `TeamsBot` is `IAsyncDisposable` |
| `[HpdPermissionHandler]` was internal | Public; the generator uses it to implement `IBotChannelRenderer.RenderRequestAsync` (HPDA012) |
| Teams permission card data `permissionId`, `sourceName`, `choiceId` | `requestId`, `choiceId` |
| `SlackSelectedOption.Text` was `SlackTextObject` | `SlackPlainText` |

- A message sent while the agent answers the same conversation joins the running turn instead of being dropped, and gets an acknowledgement (a reaction, or a short reply for a Discord slash command).
- One reader per conversation shows its output, checkpointed to the channel store, so a conversation and a running turn continue after a restart. Each message is sent with a `ClientInputId` from the platform's message ID, so a redelivered message is answered once. A turn replies to the first message it answers. Streamed text is throttled: 500 ms between edits on Slack and Telegram, 1000 ms on Discord, whole messages on WhatsApp, and native streaming on Teams. Cards are posted after the text.
- Every request is shown and answerable: Slack buttons and an answer form; Discord buttons and an Answer modal (five questions at most); Telegram inline buttons; WhatsApp reply buttons, or a list message beyond three; Teams Adaptive Cards (`hpd.permission.select`, `hpd.request.answer`). Telegram and WhatsApp answer other questions with the conversation's next message. Buttons carry a stateless token of the request id and the choice index. Requests are no longer denied automatically.
- Stop controls: a Stop button on Slack and on Discord's placeholder, `/stop` on Discord, Telegram, and Teams, and the message `stop` on WhatsApp. Each calls `BotChannels.InterruptAsync`.
- Slack, Discord, Telegram, and WhatsApp download attachments into the input (`MaxAttachmentBytes`, 20 MB on Slack and Discord). Slack streams natively in assistant threads, and Socket Mode handles slash commands and form submissions.
- Teams posts proactively when no Teams turn is open, from each conversation's stored reference. The `[ContinueConversation]` handler opens the conversation's channel. A message with only file uploads is sent to the agent.

### Hosting and the HTTP API

`HPD-Agent.Hosting` and `HPD-Agent.AspNetCore` use only the public API of `HPD-Agent`, so a console app can do everything an HTTP host does.

- `AddHPDAgentRuntime(name, runtime => ...)` (and overloads taking `IServiceProvider`) registers a hosted runtime from the same `AgentRuntimeBuilder` recipe a console app writes. The name is only the key `MapHPDAgent(name)` and keyed services select it by; it is not an agent id. A recipe may register no code agent, and then an input that names no agent returns `400 AgentIdRequired`. `HPDAgentHost(AgentRuntime, ...)` exposes `host.Runtime`. `HpdAgentConfigSerializer.Deserialize(IConfiguration, ProviderComposition)` reads a definition from configuration.
- Removed: `AgentManager`, `SessionManager` and its execution-slot API, `IAgentFactory`, `IAgentRuntimeResolver`, `ConfigureEachAgentBuilder`, `HPDAgentHostOptions`, `HPDAgentHostTransportOptions.ValidationLimits` (use `WithDefinitionValidationLimits`), and the storage report (`GetStorage`, `HPDAgentStorageInfo`, `GET /storage`). `HPDAgentHostTransportOptions` keeps `AllowRecursiveThreadDelete`.
- One runtime per profile runs one input per thread at a time and different threads concurrently. Middleware start and stop hooks run once per process. Hosted session creation with an existing id is a validation error.
- Routes name the thread and only the thread: events, state, executions, answers, cancel, inputs, fork, and context usage move from `/agents/{agentId}/sessions/{s}/threads/{t}/...` to `/sessions/{s}/threads/{t}/...`. Thread create is `POST /sessions/{sessionId}/threads`. An input names its agent in its body; `ForkThreadRequest.AgentId` picks whose fork defaults apply.
- `POST /inputs` returns `InputSubmissionDto(Admission, Result)`: the admission tagged by `type` (`started`, `interrupted`, `joined`, `queued`, `rejected`, `duplicate`, `noExecution`) and a control's `result`. Work on a busy thread is `queued` instead of `409 ThreadExecutionActive`. `AgentInputDisposition` is serialized by name (`accepted`, `no_active_execution`, ...). A user message with a `threadExecutionId` returns `400 ThreadExecutionIdNotAllowed`; an input type the runtime does not run returns `400 UnsupportedInput`; a client tool result needs no `threadExecutionId`. `InputSubmissionDto.ActiveExecution` is removed.
- Every agent route returns `AgentDefinitionDto` (`id`, `source`, `config`, `processLocal`, `isDefault`, `isEditable`, timestamps, `owner`, `metadata`). Refused definitions return `400` with errors keyed by code and path. Writes to a code agent's id return `409 agent_definition_read_only`; a taken id `409 agent_definition_exists`; a stale update `409 agent_definition_changed`.
- `GET /composition/providers`, `/harnesses`, `/middleware`, `/events` (durability by name), and `/inputs` (`MapComposition`, on by default) replace `/event-catalog` and `/input-catalog`.
- `GET /executions?agentId=&sessionId=&limit=` (`QueryExecutions`) lists an agent's executions. `ThreadExecutionDto` gains `models`. `GET /agents/{agentId}/capabilities` groups functions by tool harness; an agent that cannot be built returns `500 agent_build_failed`.
- Removed: `GET /sessions/{s}/threads/{t}/subagents` and `SubAgentDto`, `POST .../subagents/{localId}/inputs`, `POST .../queue/start`, `QueuePromotion` on the cancel result, `ThreadDto.Kind`, `Visibility`, `DefaultAgentId`, and the subagent fields, `ThreadRuntimeChildDto`, and `ThreadGraphDto.RuntimeChildren`. `ThreadDto` gains `ParentSessionId` and `ParentThreadId`. Hosted `forkGroups` follow the runtime rule.
- Cancel waits for the execution to finish instead of polling and answers `409 ThreadExecutionNotActive` for an execution that no longer owns the thread. Control input to a missing session or thread returns `404`. Deleting a thread with a live execution returns `409 ThreadExecutionActive`.
- Server-sent events: `/events?hierarchy=ThreadAndDescendants` replays descendant threads. The SSE `id` is the cursor after each event: the sequence number while only the anchor has a position, otherwise an opaque token clients send back unchanged. A client that falls behind has its stream closed and reconnects from its last id.
- `HpdApiError.code` reads the problem's `code` extension first.
- The OpenAPI document version drops SemVer build metadata, so the contract no longer changes on every commit.

### Generated clients

- The TypeScript client (`@hpd-research/hpd-agent-client`), the C# client (`HPD-Agent.Client`), and the Go and Python generators follow the HTTP changes above. Regenerate clients against the 0.9.8 contract.
- TypeScript: `client.agents.list()`, `get`, `create`, and `update` return `AgentDefinitionDto`; `client.composition.providers()`, `.harnesses()`, `.middleware()`, `.events()`, `.inputs()`; `client.agents.capabilities()` and `client.agents.executions(agentId, { sessionId, limit })`; `send` returns `{ admission, execution }` and takes `SendOptions.clientInputId`; `client.sessions.create(input, { agentId })` and `thread.withAgent(agentId)`; `WorkflowClient`; the `voice` entry point. Removed: `execution.steer()`, `thread.executions.startQueuedWork()`, the `busy` send result, `thread.subagents()`, `client.agents.defaultId()`, and the `agentId` option of `thread.contextUsage()`. `HpdSseAppliedCursor { sequence }` becomes `{ value: string }`.
- C#: `SendTextAsync` and `SendMessagesAsync` replace `SendMessageAsync` and `SteerTextAsync`; `HpdAgentInputSubmissionResult` has `Admission` (`HpdAgentAdmission`: `Type`, `ThreadExecutionId`, `StartedAt`, `ClientInputId`, `IsStarted`, `IsJoined`, `IsQueued`, `IsDuplicate`) and `Result`; `client.Composition`; `HpdWorkflowClient`; `HpdAgentSseAppliedCursor.Value` (string) replaces `SequenceNumber`. Go `HpdSseAppliedCursor{Value}` and Python `HpdSseAppliedCursor(value)` follow.
- Headless UI: `ThreadScope` is `{ sessionId, threadId }` with an optional `runAgentId`; `steer()` and the `busy` submission reason are removed and `sendMessage` works while the agent runs; the subagent-thread selectors and runtime-child groups are replaced by `ThreadBranchNavigationSnapshot.children`. Rehydrated user messages are ordered before their turn's work. A model picker and run-config builder are added.
- The TUI follows the runtime: `InMemoryAgentTuiRuntime(AgentRuntime, ...)`, `ListChildThreadsAsync` and `AgentTuiChildThreadInfo`, `AgentTuiBatch.Cursor`, `ObserveAsync(after: ThreadSetCursor)`, and Enter sends into the running turn (the follow-up queue is removed). `RunEvals` and `RedTeamRunner` take an `AgentRuntime`.

### Coding harness and Environment

- `CodingHarnessConfig.EditFile` (`EditFileConfig`: `MaxEdits`, recovery limits, and `EditRecoveryConfig` strategies) and `CodingHarnessConfig.Files` (`FileMutationConfig`: `MaxMutableFileBytes`, event size limits, `DiffContextLines`) configure edits per run. Edits check the exact source version, batch edits map to the original text, reads handle CR line endings, and create, fill, and rewrite are validated against races.
- Building an agent no longer creates its sandbox session; the first message turn creates it, so `BuildAsync` boots no VM or container.
- Runs no longer define sandbox capabilities: `AgentSandboxRunConfig.Mode`, `AgentSandboxPolicy`, `AgentSandboxRunConfig.Capabilities`, `AgentSandboxConfiguration`, `AgentSandboxPathGrant`, `AgentSandboxPathAccess`, `AgentSecurityRunConfig.CapabilityCeiling`, `AgentSandboxAuthorization`, and `AgentSandboxRuntime` are removed. A run chooses a `Workspace`, `Security.Approval`, and `Security.Sandbox.Escape`; offer each level of access as a workspace in the resolver given to `WithSandbox(...)`.
- HPD-Environment: workspace text reads pipe base64 through stdin, so they work with BSD `base64`; the Apple guest-network preset no longer requires host proxy mediation, which the Apple Virtualization backend does not implement; workspace reads use a shared UTF-8 line reader.

### HPD-RealtimeMedia

HPD-RealtimeMedia is a realtime audio call stack for .NET with no native WebRTC or SIP dependency. One handler (`AddAudioCalls`, `IAudioCallHandler`) runs every call, whatever route it arrives on. See `dotnet/shared/src/HPD-RealtimeMedia/README.md`.

**Breaking:**

- `HPD-Audio.Connections` is removed. `HPD-Audio.Calls` (`AudioCall`, `AudioCallState`, `AudioCallEnd`, `AudioCallFailure`, `AudioCallHost`) is the call lifecycle model; `IAudioConnection`, `AudioConnectionState`, `AudioCloseReason`, and `AudioConnectionEvent` have no one-to-one replacement.
- `AudioEncoding.Pcm16` is renamed `L16`; `L16LittleEndian` is added.
- `WebRtcAudioSecurityContext` and `WebRtcAudioSessionSetup` are removed; `WebRtcAudioCall` and `RtpAudioSession` (`HPD-Audio.Rtp`, keyed by `IRtpKeying`: `RtpKeying.None` or `DtlsSrtpKeying`) replace them. Audio offer/answer is `SdpAudioNegotiation`.
- `IIceConnectivityChecker`, `UdpIceConnectivityChecker`, the unchecked connect mode, `IIceRelayCandidateAllocator`, `UdpTurnRelayCandidateAllocator`, and `IceDatagramPathOptions.RelayCandidateAllocator` are removed. The STUN message codec moves from `HPD-Media.WebRTC` to `HPD-Media.Stun`.
- SRTP AES-CM HMAC-SHA1 now matches libsrtp and RFC 3711: the session authentication key is 20 bytes, the MKI is not authenticated, and `AES_CM_128_HMAC_SHA1_32` keeps an 80-bit SRTCP tag. Packets protected by 0.9.7 do not verify. GCM SRTCP protection now produces valid tags.
- `OpusCodecOptions.MaxPcmBytes` defaults to 23040 bytes, so 60 ms packets decode.

**Added:**

- Calls: `AudioCall` with `From`, `To`, `Route`, `Direction`, `ReadAudioAsync`, `OutboundAudio`, paced `PlayAsync` (`WavAudioSource`, `AudioSources.Tone`, `AudioSources.Silence`), `Playback` progress and marks, `ClearOutboundAudioAsync`, DTMF (`ReadDtmfAsync`, `SendDtmfAsync`, RFC 4733 events, in-band detection), and hang-up. `AudioCall.PauseOutboundAudioAsync` and `ResumeOutboundAudio` pause and resume running playbacks, keeping their unplayed audio (`AudioPlaybackPause`, `AudioCallPlayback.IsPaused`, `AudioPlaybackEventKind.Paused` and `Resumed`); call kinds use `PauseOutboundAudioForCallKindAsync` and `ResumeOutboundAudioForCallKind`. A SIP hold (`SipAudioCall.HoldAsync`) pauses playbacks until `ResumeAsync`, and a LiveKit call whose room media is down pauses them until the rejoin.
- WebRTC (`HPD-Audio.WebRTC`, `HPD-Media.WebRTC`): `WebRtcAudioCall` and `WebRtcAudioCallEndpoint` (offer, trickle, renegotiation, ICE restart, `DELETE` hang-up; `HandleOfferAsync` and `AudioCallHost.AdmitAsync` run one call with its own handler), a full ICE agent with signed checks, consent freshness, TURN relays (refresh, stale-nonce retry, signed responses, SASLprep, relay-only through the ICE socket, unpadded ChannelData), multi-m-line offers, a negotiation state machine (`WebRtcSessionState`), RTCP sender and receiver reports, and media that keeps flowing through ICE restart. `HPD-Media.Dtls.BouncyCastle` is the DTLS-SRTP handshake. `HPD-Media.Sctp` carries data channels.
- Phone carriers: `HPD-Audio.Carriers` (`CarrierAudioCall`, `CarrierCallEndpoint`) and `HPD-Audio.Carriers.Twilio` (Media Streams, request signatures, TwiML, REST dialing and hang-up, status callback) without the Twilio SDK.
- SIP: `HPD-Media.Sip` is a SIP user agent stack (UDP, TCP, TLS, DNS, digest authentication, transactions, dialogs, 100rel, session timers, UPDATE, REFER, registration). `HPD-Audio.Sip` adds `SipAudioCall`, `SipEndpoint`, and trunks (inbound trust, outbound credentials, caller IDs, registration, Twilio and Telnyx presets), hold, early media, transfer, and SIP INFO digits. `HPD-Media.Sdes` reads and writes RFC 4568 crypto attributes; SRTP adds AES-192/256-CM, AEAD-AES-256-GCM, MKIs, and key lifetimes.
- LiveKit: `HPD-Media.LiveKit` (room signaling and media) and `HPD-Audio.LiveKit` (room participants as calls, data events, reconnection).
- `HPD-Audio.Bridging` (`AudioBridge`) joins two calls. `HPD-Audio.Resampling` converts between 8 and 48 kHz. An adaptive `RtpJitterBuffer`, packet-loss concealment for G.711 and L16, and Opus FEC.
- `HPD-Audio.Codecs.Opus.Native` bundles libopus 1.5.2 for osx-arm64, osx-x64, linux-x64, linux-arm64, and win-x64; the Opus provider loads it before a system library.
- Detectors: `HPD-Audio.VoiceActivity` (energy VAD, endpointer), `HPD-Audio.VoiceActivity.Silero` (Silero v6.2 model, MIT), `HPD-Audio.TurnDetection` (`IEndOfTurnDetector`), and `HPD-Audio.TurnDetection.SmartTurn` (Smart Turn v3.2 model, BSD-2).
- `HPD-RealtimeMedia` (defaults), `HPD-RealtimeMedia.Hosting` (`AddAudioCalls`, `AddSip`, composed dialer, health checks, validated settings), and `HPD-RealtimeMedia.AspNetCore` (`AddWebRtc`, `AddTwilio`, `AddCarriers`, `MapAudioCalls`, problem+json refusals, the `hpd-realtime-media-v2` OpenAPI contract). Logging, metrics, and activity sources per area.
- `@hpd/realtime-media-client`: `RealtimeAudioCall.connect` with trickle, ICE restart, playback, stats, `sendDtmf`, typed `RealtimeMediaError`s, and a keepalive hang-up on `close()`.

### Agent Studio and the TypeScript Studio UI

Agent Studio and the TypeScript Studio UI follow a separate release path. In this range Studio was restyled around the HPD AI brand; the agent page became the chat, with a details panel, model settings, per-turn usage and cost, and stop states; Studio reads agents, harnesses, providers, and executions through the public client; a Providers page sets up saved keys, OAuth sign-in, saved connections, and models.dev models; modules declare host APIs; and the configuration page and several server-side reads were removed.

### CI and release process

- `publish-agent-nuget.yml` packs `HPD-Agent.Voice`, `HPD-Agent.Voice.AspNetCore`, `HPD-Agent.Workflows`, `.AspNetCore`, `.HpdBase`, and `HPD-Agent.Providers.Audio.SmartTurn`, and no longer packs or validates the `HPD-Agent.Audio` and `HPD-Agent.MultiAgent` packages.
- `publish-realtime-media-nuget.yml` builds libopus per RID on each platform before packing, and packs the new HPD-RealtimeMedia packages; it runs in the `release-hpd-agent.yml` train before the Agent packages.
- The audio live-smoke workflow and the authority recovery stress job are removed; the build-and-test package smoke installs `HPD-Agent.Voice`; `HPD-Agent.Authority.Tests` is renamed `HPD-Agent.Permissions.Tests`.
- A static website is deployed with GitHub Pages (`deploy-website.yml`, replacing `deploy-docs.yml`), and an HPD AI inventory workflow checks the framework component manifest.

### Packages

#### New packages

First published in 0.9.8. Each is packed by a workflow in the `release-hpd-agent.yml` train.

| Package | Workflow |
| --- | --- |
| `HPD-Agent.Voice`, `HPD-Agent.Voice.AspNetCore` | `publish-agent-nuget.yml` |
| `HPD-Agent.Workflows`, `HPD-Agent.Workflows.AspNetCore`, `HPD-Agent.Workflows.HpdBase` | `publish-agent-nuget.yml` |
| `HPD-Agent.Providers.Audio.SmartTurn` | `publish-agent-nuget.yml` |
| `HPD-RealtimeMedia`, `HPD-RealtimeMedia.AspNetCore`, `HPD-RealtimeMedia.Hosting` | `publish-realtime-media-nuget.yml` |
| `HPD-Audio.Sip`, `HPD-Audio.Rtp`, `HPD-Audio.Calls`, `HPD-Audio.Bridging`, `HPD-Audio.Carriers`, `HPD-Audio.Carriers.Twilio`, `HPD-Audio.LiveKit`, `HPD-Audio.Resampling`, `HPD-Audio.TurnDetection`, `HPD-Audio.TurnDetection.SmartTurn`, `HPD-Audio.VoiceActivity`, `HPD-Audio.VoiceActivity.Silero`, `HPD-Audio.Codecs.Opus.Native` | `publish-realtime-media-nuget.yml` |
| `HPD-Media.Sip`, `HPD-Media.Stun`, `HPD-Media.Sctp`, `HPD-Media.Sdes`, `HPD-Media.Dtls.BouncyCastle`, `HPD-Media.LiveKit` | `publish-realtime-media-nuget.yml` |

The npm package `@hpd/realtime-media-client`, an optional peer dependency of `@hpd-research/hpd-agent-client/voice`, has no publish workflow.

#### Removed packages

No 0.9.8 version is published. After the replacements are published, deprecate the retired versions on NuGet.org as **Legacy**, naming the replacement:

| Retired NuGet package | Replacement |
| --- | --- |
| `HPD-Agent.Audio` | `HPD-Agent.Voice` |
| `HPD-Agent.Audio.LiveKit` | `HPD-Agent.Voice` (`AddLiveKitCalls`) |
| `HPD-Agent.Audio.LiveKit.NativeAssets` | `HPD-Agent.Voice`; LiveKit media is managed code and needs only libopus (`HPD-Audio.Codecs.Opus.Native`) |
| `HPD-Agent.MultiAgent` | `HPD-Agent.Workflows` |
| `HPD-Agent.MultiAgent.AspNetCore` | `HPD-Agent.Workflows.AspNetCore` |
| `HPD-Agent.MultiAgent.HpdBase` | `HPD-Agent.Workflows.HpdBase` |
| `HPD-Audio.Connections` | `HPD-Audio.Calls` |

The 0.9.7 Agent sandbox deprecations are still pending: `HPD-Agent.Sandbox`, `HPD-Agent.Sandbox.Core`, `HPD-Agent.Sandbox.HostProcess`, `HPD-Agent.Sandbox.Local`, `HPD-Agent.Sandbox.HostContainers`, and `HPD-Agent.Sandbox.VirtualMachine` are to be deprecated as **Legacy** with `HPD-Agent.Framework` and the Environment provider as the alternate (see 0.9.7).

## HPD-Agent 0.9.7 - 2026-11-21

### Highlights

- Debugging is built into the coding harness, which now uses Environment sandbox bindings.
- Preserve image tool results, restore thread history, and preserve external function input contracts.
- Expose agent resources and add optional host-defined configuration validation limits.
- Expand Agent Studio creation, inspection, lifecycle, and observability capabilities; Studio follows a separate release path.

### Agent sandbox package consolidation

`HPD-Agent.Framework` now includes `WithSandbox(...)`. Remove the retired
Agent sandbox package references, install the Environment provider for your
backend, and pass that provider to `WithSandbox(...)`.

| Retired NuGet package | Replacement packages |
| --- | --- |
| `HPD-Agent.Sandbox`, `HPD-Agent.Sandbox.Core` | `HPD-Agent.Framework` and the selected Environment provider |
| `HPD-Agent.Sandbox.HostProcess`, `HPD-Agent.Sandbox.Local` | `HPD-Agent.Framework` and `HPD-Environment.HostProcess` |
| `HPD-Agent.Sandbox.HostContainers` | `HPD-Agent.Framework` and `HPD-Environment.HostContainers` |
| `HPD-Agent.Sandbox.VirtualMachine` | `HPD-Agent.Framework` and `HPD-Environment.Virtualization.Apple` |

Provider configuration and default workspace authorization live in host setup.
A run document can select an approved workspace by ID:

```yaml
workspace:
  id: repo-a
```

For release, publish the replacement packages first. Then deprecate the retired
package versions on NuGet.org as **Legacy**, with `HPD-Agent.Framework` as the
recommended alternate and the relevant provider named in the migration message.

## HPD-Agent 0.9.6 - 2026-11-15

### Pre-1.0 release

- HPD-Agent and its coordinated release-train packages now target `0.9.6`.
  Public APIs, serialized events, persistence formats, hosted integration
  surfaces, and generated SDK contracts remain pre-1.0.

### Added

- The session-first TypeScript client now covers stored agents, sessions,
  threads, content, executions, subagents, evaluations, observations, history
  projection, client tools, and generated client families.
- Portable OpenAPI authoring schemas now expose reference-aware generated model
  types for tool definitions, harnesses, middleware, clients, and provider
  authentication.
- The TypeScript SDK exposes a generated-model-backed `model(...)` helper and
  typed client-tool harness definitions.
- Headless thread controllers now support extensible projections, tool work
  parts, timeline and revision APIs, branch navigation, and fork controls.
- Portable agent definitions support partial updates, explicit section and
  metadata clearing, and rejection of unknown configuration fields.
- Tool-harness builder configuration and named executable policies now
  materialize into durable agent policy and runtime configuration.

### Changed

- HPD-Agent runtime packages now target .NET 10 LTS and .NET 11 STS. .NET 8
  and .NET 9 reached end of support on 2026-11-10 and are no longer part of
  the package support matrix.
- Agent configuration validation now distinguishes structural validity from
  operating-policy ceilings. User-authored agent definitions own turns, retries,
  and resilience thresholds; hosts can opt into explicit limits through
  `HPDAgentHostOptions.ValidationLimits`.
- The event precompiler now targets .NET 10 and uses major-version runtime
  roll-forward, so it runs on .NET 10 or a newer installed runtime.
- Source generators and the event precompiler now use Roslyn 5.12.
- ASP.NET Core OpenAPI packages select the matching .NET 10 or .NET 11
  dependency and OpenAPI model surface per target framework.
- `AgentRunConfig` is the single invocation surface for stored and direct agent
  runs. Serialized agent definitions own durable configuration while execution
  configuration applies to one run.
- Public Agent and client-tool authoring types now derive from the generated SDK
  contract and no longer maintain parallel portable model definitions.

### Fixed

- Provider history and distributed-chat caching now stay aligned when cached
  responses are reused across turns.
- Windows host-process isolation and multi-target framework build compatibility
  received pre-release hardening.
- The event precompiler is now visible in the solution restore graph, avoiding a
  clean-build failure when its generated project assets have not been created.

## HPD-Agent 0.9.5 - 2026-11-09

### Pre-1.0 release

- HPD-Agent and its coordinated release-train packages now target `0.9.5`.
  APIs, serialized events, persistence contracts, and hosted integration
  surfaces remain pre-1.0 while compatibility testing continues.
- Hosted DTOs, route names, service contracts, persistence projections, and TUI
  runtime interfaces are tracked 1.0 compatibility candidates.
- Error formatting continues to include detailed exception messages by default.
  Applications that expose model-facing errors should set
  `IncludeDetailedErrorsInChat` to `false` when tool exception text is sensitive.

### Added

- Added an OpenAPI 3.1-driven SDK generation pipeline with a versioned,
  deterministic SDK IR, conformance fixtures, and C#, TypeScript, Python, and Go
  generators. Generated C# clients use the new `HPD-Agent.Client` runtime for
  bounded retries, resumable SSE cursors, replay-safe request policy, typed
  client tools, and AOT-safe serialization.
- Added runtime-owned event and input extension schemas. Applications can
  validate, persist, discover, authorize, publish, and dispatch tenant-defined
  live or durable events and trusted inputs without recompiling core event
  classes. Generated SDK clients can materialize typed runtime-extension
  payloads from the runtime catalog.
- Added backend-neutral `HPD-Agent.Sandbox` composition with capability
  admission, shared process/workspace bindings, and adapters for HPD Environment
  Host Process, Host Containers, and Apple Virtual Machine backends.
- Added `HPD-Environment.Search.Ripgrep` with verified ripgrep bundles for
  macOS arm64/x64 and Linux x64/arm64. Workspace search now provisions and
  invokes the bundled executable through the selected Environment process
  boundary, with managed search retained as the compatibility fallback.
- Added explicit native tool-output offloading through `[Offload]`, run-level
  `ToolOutputConfig`, immutable content bundles, sensitivity classification,
  and bounded `Content` list/stat/read retrieval scoped to a session and owned
  by a thread. Restricted content metadata remains inspectable while restricted
  bodies are not model-retrievable.

### Changed

- Agent applications construct runtimes through `AgentBuilder`; the prepared
  `Agent` constructor is internal so ownership and provider lifecycle remain
  builder-managed.
- Runtime-defined durable extension events are explicitly recorded in the
  first-party durable-event compatibility inventory.
- Event durability now distinguishes canonical recovery and replay facts from
  live diagnostics; execution snapshots, retries, content-storage mechanics,
  and skill/read/script activity remain observable without entering thread
  journals.
- `AgentBuilder` can override overridable event durability before the session
  store is created. Recovery-critical events marked required-durable reject
  live-only overrides.
- Event contracts carry generated JSON-shape digests. Public subagent
  discriminators use the canonical `SUBAGENT_*` prefix.
- Streaming text and reasoning deltas are coalesced above the session-store
  abstraction, including for custom stores that do not implement
  `IThreadDeltaStore`.
- Event and input envelopes require wire version `1.0`; missing, null, or
  unsupported versions fail closed.
- Application capability composition is source-generated and shared across
  ASP.NET and Native AOT hosts.
- ToolHarness construction, retry lifecycle, permission authorization, sandbox
  escalation, and native tool-output retrieval use the planned 1.0 contracts.
- Middleware `OnErrorAsync` now observes terminal model, function, iteration,
  message-turn, input, runtime, and thread-fork failures exactly once.
- Configured middleware is required: missing registry entries, unresolved
  dependencies, and constructor failures now stop agent construction.
- Function middleware scopes apply consistently to `BeforeFunctionAsync`,
  `WrapFunctionCallAsync`, and `AfterFunctionAsync`; skill scopes use typed
  capability relationships.
- Provider composition now merges compatible backend contributions from
  packages that add different client families to the same provider.
- Communication tools are now opt-in capabilities: `Parent` is enabled only for
  controlled subagents or explicit builder configuration, and `AskUser` is
  disabled by default. Function retry behavior resolves replay safety from the
  exact HPD function or action contract.
- Realtime user-transcript failures expose structured provider code, category,
  retryability, status, request ID, and retry-delay details.
- `HPD-Agent.Audio.LiveKit` is packaged with its managed transport and verified
  native assets.
- The 0.9.5 packages retain the required prerelease Azure OpenAI SDK and NLP
  evaluation package; the prerelease scope is limited to those upstream
  dependencies and is documented in the release notes.
- The `HPD-Agent.Audio` public surface is now explicitly baselined. Runtime
  clocks, ID factories, deterministic runners, fake providers, in-memory
  projection helpers, and low-level output implementation services are internal.
- Version suffixes were removed from audio and audio-provider type names and
  implementation file names. Protocol-version information remains in schema
  identifiers, payload tags, and genuine legacy compatibility contracts.
- The evaluation consumer surface is limited to builder extensions, evaluators,
  datasets, reports, persistence contracts, events, and documented value types.
  Live evaluation middleware, judge-trace middleware, generated state
  registries, and source-generator diagnostics are internal.
- Deterministic and NLP evaluator implementations are factory-backed behind
  `Eval`, while built-in red-team plugins and strategies are created through
  stable factories. Their concrete implementations remain internal.
- A core evaluator registry now supplies stable IDs, default policies, judge
  requirements, metric names, and required contexts to the hosted catalog.
- Evaluation metrics now honor explicit `EvaluationMetricInterpretation.Failed`
  values before applying HPD's numeric pass-rate fallback.
- Structured batch inputs require an explicit `RunEvalsOptions<T>.InputFormatter`;
  HPD no longer silently sends `ToString()` output to the agent.
- Live evaluation defaults deterministic evaluators to `MustAlwaysPass` and
  model-judged or custom evaluators to `TrackTrend`. Global judge fallback is
  configured through `UseEvaluationJudgeConfig`.
- Evaluation packages now have a dedicated public API baseline and runnable
  package documentation.
- Optional HPD Base adapters now provide restart-durable agent definitions,
  session metadata, atomic thread journals, streaming-delta recovery,
  evaluation scores/runs, immutable dataset versions, case history, and diffs.
  The adapters target `net10.0` to match HPD Base.
- Durable dataset storage requires source-generated input metadata through
  `DatasetCodec<TInput>`, avoiding reflection-based generic persistence.
- Live evaluation publishes `EVAL_PERSISTENCE_FAILED` when score persistence
  fails instead of silently losing the result.
- Evaluation HTTP endpoints distinguish validation errors (`400`), missing
  stores (`503`), cancellation, and unexpected storage failures (`500`).
- Generated event-module providers now use stable module-derived names rather
  than hash-suffixed public type names.
- The skills consumer surface is limited to authoring and extension contracts.
  Capability projection, generated function references, content-store sources,
  and script argument construction are internal. Validated skill and script
  instances can only be produced through their factories.

### Breaking

- Removed the durable `ITERATION_CONTEXT_SNAPSHOT` event and its snapshot
  models. It duplicated model-bound context and schemas without participating
  in execution recovery or thread projection. Journals containing this
  discriminator are intentionally not replay-compatible with the planned 1.0
  contract.
- Removed unsupported model-iteration and session skill activation lifetimes,
  along with the redundant `SkillRuntimeOptions.ActivationLifetime` setting.
  Skills activate for the remainder of the current message turn.
- Sandbox package identities were reorganized around the Environment provider
  boundary. `HPD-Agent.Sandbox.Core` and `HPD-Agent.Sandbox.Local` were removed;
  use `HPD-Agent.Sandbox` plus the relevant `HPD-Agent.Sandbox.HostProcess`,
  `HPD-Agent.Sandbox.HostContainers`, or `HPD-Agent.Sandbox.VirtualMachine`
  adapter. The former
  `HPD-Agent.Sandbox.AppleVirtualization` package is now
  `HPD-Agent.Sandbox.VirtualMachine`.
- Environment package identities were reorganized.
  `HPD-Environment.Abstractions` became `HPD-Environment.Contracts`;
  `HPD-Environment.AppleVirtualization` became
  `HPD-Environment.Virtualization.Apple`; and `HPD-Environment.Local` was
  replaced by the separate `HPD-Environment.HostProcess` and
  `HPD-Environment.HostContainers` providers.
- HPD Base NuGet IDs changed from `HPD.Base.*` to `HPD-Base.*`. Assembly names
  and `HPD.Base` namespaces remain unchanged.

### Fixed

- Generated ASP.NET bot webhook routes now execute adapter responses, preserving
  status codes, headers, and bodies for platform verification and error signaling.
- `MapHPDBots()` now lets each adapter apply its own default mapping, including
  the Microsoft 365 Agents SDK endpoint used by Teams.
- MCP and OpenAPI implementation types no longer leak into the 1.0-targeted consumer
  surface. Generated-code bridges are hidden from IntelliSense, and package docs
  now provide complete setup, permission, authentication, and response-shaping
  examples. A central MCP/OpenAPI guide documents package selection, public API
  boundaries, Native AOT, and troubleshooting.
- OpenAPI source loading now emits structured warnings for skipped operations and
  fails with `OpenApiSourceProducedNoOperations` instead of silently producing an
  empty tool catalog. `AllowEmptyCatalog` provides an explicit opt-in.
- Retry middleware now resolves the selected provider error handler at build time
  and routes OpenAPI functions through `OpenApiErrorHandler` for status and
  `Retry-After` classification.
- Bot streaming failures are reported through `ILogger` without logging user
  message content to the console.
- Bot NuGet packages now include package-specific setup documentation.
- Skill declarations reject provider-unsafe model names at runtime and with
  `HPDSKILL019` during source generation.
- Malformed directory-skill metadata now identifies the exact skill file,
  script path, and missing or invalid field.
- Windows coding file mutations now reject reserved device names and trailing
  whitespace/dot variants before path resolution can redirect the operation to
  a device. Command-output and language-server readers now share files with
  concurrent Windows readers instead of failing on mandatory sharing locks.
- Evaluation report percentages now use invariant numeric formatting.
- Shipping projects now build warning-clean under warnings-as-errors.
  Reflection-based serialization and enum paths were replaced with generated
  metadata, nullable and AOT contracts were corrected, and analyzer release
  tracking was added.

### Deprecated

- `HPD-Agent.ToolHarness.FileSystem` is deprecated. It remains available for
  migration but is not a supported workspace-isolation or command-execution
  security boundary. New applications should use
  `HPD-Agent.ToolHarness.Coding` for trusted coding workspaces or an HPD sandbox
  runtime for untrusted workloads.

### Release and validation

- NuGet publication now requires the reusable cross-platform build-and-test gate.
- The release train validates checked-in DX, audio, evaluation, MultiAgent, MCP,
  and OpenAPI public API baselines before publication.
- The Agent package train includes the client, provider-neutral MultiAgent
  ASP.NET Core routes, and ASP.NET Core OpenAPI and evaluation integrations.
- The release train now publishes HPD Base and `HPD-Graph.Base` between the
  shared foundations and Agent packages, waits for each version to become
  available on NuGet, and then publishes all three `net10.0` HPD Base Agent
  adapters against those exact dependency versions.
- The composed release publishes Auth Core and ControlPlane before Base, then
  publishes the remaining Auth packages after Base. This preserves the real
  dependency direction without requiring an externally supplied Auth version.
- `HPD-Agent.MultiAgent.AspNetCore` remains provider-neutral. Its optional
  `HPD-Agent.MultiAgent.HpdBase` adapter is included after the coordinated
  HPD Base and HPD Graph releases. `HPD-Agent.Studio` retains its separate
  release path.

## 0.9.2 - 2026-11-02

### Added

- Declarative MCP server and OAuth configuration through `AgentConfig`.
- Source-generated permission descriptors and MCP capability-to-permission resolution.
- Inheritable tool-harness capabilities with centralized activation and sub-agent configuration overrides.
- Function-level capability collapsing through generated metadata and selectors.
- Unified declarative workflow runtime with typed output contracts, graph-host bindings, recovery validation, and node result metadata.
- Structured-output resolution and canonical tool-argument handling across nested agent projections.
- Scoped command, debugging, exploration, and tool-call activity state, including turn-scoped sandbox capability approval.
- A single-input `Release HPD Agent and Dependencies` workflow that publishes the complete Agent dependency train in dependency order.

### Changed

- HPD-Environment now owns process-isolation planning contracts, sandbox plans, domain-pattern parsing, and the sandbox isolation compiler/planner implementation.
- HPD-Agent now consumes those contracts from HPD-Environment; Environment no longer depends on Agent packages or Agent build targets.
- Environment Apple Virtualization packages now have a clean dependency direction: Environment must be published before Agent.
- Agent configuration serialization now shares the framework YAML/JSON configuration bridge.

### Fixed

- Workflow execution now drains pending event inboxes before reporting completion.
- Execute-command completion and output handling now preserve terminal results during streaming and completion transitions.
- YAML and JSON configuration serialization now use a consistent document and bridge representation.

### Breaking

- Sandbox planning contracts including `SandboxExecutionContext`, `SandboxEnforcementLocation`, `SandboxPlanEnvelope`, `ISandboxPlanner`, and `SandboxIsolationPlan` moved from `HPD.Agent.Sandbox.ProcessIsolation` to `HPD.Environment.Contracts`.
- `DomainPattern` and `DomainPatternKind` moved from `HPD.Agent.Sandbox.Policy` to `HPD.Environment.Contracts`.
- `SandboxIsolationPlanner` and `SandboxIsolationCompiler` moved from `HPD.Agent.Sandbox.ProcessIsolation` to `HPD.Environment.Runtime`.
- Consumers of those types must update namespace imports and publish HPD-Environment before HPD-Agent.
- The serialized sandbox-plan schema identifier remains `hpd.agent.sandbox.plan` for wire compatibility.
