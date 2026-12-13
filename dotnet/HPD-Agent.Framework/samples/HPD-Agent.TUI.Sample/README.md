# HPD-Agent.TUI sample

A terminal chat app for HPD Agent, built from three pieces:

- **HPD-TUI** for the screen: transcript, prompt, dialogs, commands.
- **HPD-Agent.TUI**, the glue: `AgentThread` turns the agent's events into transcript entries and its requests (permissions, questions) into dialogs.
- **HPD-Agent** and **HPD-Agent.Hosting** for the agent runtime, in the same process (`demo`, `direct`) or on a server (`connect`, through **HPD-Agent.Hosting.Remote**).

The sample is meant to be copied and owned. Nothing in it is a framework API. Change the layout, drop commands you don't need and add your own. It uses only the public APIs of the packages above.

## Run it

From `dotnet/HPD-Agent.Framework`:

```bash
# A scripted model: no API key, nothing stored on disk.
dotnet run --project samples/HPD-Agent.TUI.Sample -f net10.0 -- demo

# A real model through OpenRouter.
export OPENROUTER_API_KEY=...
dotnet run --project samples/HPD-Agent.TUI.Sample -f net10.0 -- direct
```

```bash
# Host the demo agent (and an OpenRouter agent "assistant") over HTTP.
dotnet run --project samples/HPD-Agent.TUI.Sample -f net10.0 -- serve [--urls http://localhost:5100]

# In another terminal: the same chat app over that server's services.
dotnet run --project samples/HPD-Agent.TUI.Sample -f net10.0 -- connect http://localhost:5100 [--header "Authorization=Bearer ..."]
```

`direct` takes these options:

| Option | Default | Meaning |
| --- | --- | --- |
| `--agent ID` | `assistant` | The agent's id |
| `--model ID` | `qwen/qwen3.7-plus` | The OpenRouter model to start with (`/model` changes it) |
| `--session ID` | none | Open this session. Without it, your first message starts a new session. |
| `--thread ID` | `main` | The thread to open in `--session` |

`direct` stores sessions and agents under `.hpd-tui-sample/` in the current directory. Secrets are read from environment variables, user-secrets (`dotnet user-secrets set "openrouter:ApiKey" ...`) and `appsettings.json`. `/provider <key> setup` shows the names a provider reads.

In `demo` mode, type any message. The scripted model streams a reply and calls a tool that asks for your permission. Next it asks you a question, and then it finishes.

`connect <url>` takes `--agent ID` (default: the server's default agent), `--session ID`, `--thread ID`, and `--header Name=Value`, which can repeat. It fails at once if the server cannot be reached or its event and input compositions differ from this app's. `/model` lists the server's providers (`/composition/providers`), not this machine's secrets, so `/providers` and `/provider` are not available.

Every mode builds one `HPDAgentHostingServices` bundle (`Shell/ChatBackend.cs`) and the chat app uses only that. For the coding harness, see HPD-Agent.Harness.Coding.

## Using it

The screen has five rows, top to bottom:

1. A header with the agent, the model, the session and the thread.
2. The transcript.
3. Request dialogs, shown just above the prompt.
4. The prompt.
5. A status line. It shows whether a turn is running, the keys that apply now, any questions you put aside, and the last fault.

On narrow terminals, the model, agent, session and key hints are hidden.

| Key | Does |
| --- | --- |
| Enter | Send the message, or run the `/command` |
| Tab, Up, Down | Complete a command or an argument |
| Esc | Close the dialog. Escape on a question puts it aside; `/questions` brings it back. Otherwise cancels the running turn. |
| PageUp / PageDown | Scroll the transcript |
| Shift+Tab | Move focus between the prompt and the transcript |
| Ctrl+C | Quit |

| Command | Does |
| --- | --- |
| `/help` | Lists the commands |
| `/new [session]` | Starts a new thread in this session, or a new session |
| `/fork` | Copies this thread and switches to the copy |
| `/compact` | Summarises the thread to save context |
| `/clear` | Clears the screen. The thread keeps its history. |
| `/questions` | Reopens a question or permission request you put aside |
| `/sessions [switch\|new\|rename\|delete ...]` | With no arguments, opens a session browser: pick a session, then Open, Rename or Delete it |
| `/thread [switch\|new\|rename\|delete\|tree ...]` | The same for the threads in this session. `tree` shows the forks. |
| `/agents [switch\|delete ...]` | Picks the agent that answers, or deletes a stored agent |
| `/subagents` | Opens the thread one of this thread's subagents runs in |
| `/model [<provider> <model>]` | Picks a provider, then a model, from the models.dev catalog |
| `/providers`, `/provider <key> [status\|setup\|use <model>]` | Provider setup and status |

An untitled session takes its title from the first message you send to it.

## Files

| File | What it holds |
| --- | --- |
| `Program.cs` | Picks the mode from the first argument |
| `Modes/DemoMode.cs` | The demo runtime: one agent with a tool that needs permission, `AllowUserQuestions`, and the scripted model |
| `Modes/DirectMode.cs` | The OpenRouter runtime with file-backed sessions, and the `--session`/`--thread` target |
| `Modes/ServeMode.cs` | Hosts the demo and OpenRouter agents over HTTP with `MapHPDAgent` |
| `Modes/ConnectMode.cs` | `connect <url>`: the chat app over the remote services |
| `Shell/ChatBackend.cs` | The one place that creates the services bundle: in-process or `ConnectAsync` |
| `Providers/CompositionModelSource.cs` | `/model`'s providers and models from the server's composition service |
| `Modes/Options.cs` | `--name value` option parsing |
| `Demo/DemoChatClient.cs` | The scripted `IChatClient` used by `demo` |
| `Shell/ChatApp.cs` | The app: layout, the `AgentThread` wiring, prompt submit, Esc and Ctrl+C, faults, session titles |
| `Shell/ShellBars.cs` | Header and status line, the colors, and a two-column list helper for notices |
| `Commands/CommandText.cs` | Argument splitting and argument completion |
| `Commands/ChatCommands.cs` | `/help`, `/new`, `/fork`, `/compact`, `/clear`, `/questions` |
| `Commands/SessionCommands.cs` | `/sessions`, `/thread` |
| `Commands/AgentCommands.cs` | `/agents`, `/subagents` |
| `Commands/ModelPicker.cs` | `/model` |
| `Commands/ProviderCommands.cs` | `/providers`, `/provider` |
| `Providers/ProviderSetup.cs` | The providers compiled in, where secrets come from, and the runtime builder |
| `Providers/ModelCatalog.cs` | Providers and models from models.dev for `/model` |

To add a command, register a `CommandDescriptor` on `app.Commands` (see `ChatCommands.Register`). Give it an `Order`, a `Description` and, if it takes arguments, `CompleteArgumentsAsync`. Commands typed before the app has drawn its first frame wait in the `CommandRouter` until then.

## Driving the app in a pseudo-terminal

`scripts/pty_drive.py` runs the app in a pty, sends keys one at a time (a fast burst of characters is read as a paste, so every key gets a short pause) and reads the screen with `pyte` (`pip install pyte`). It is a manual check, not a CI test; the same flows run in CI in `test/HPD-Agent.TUI.Sample.Tests` without a terminal. Start `serve` on a free port, then:

```python
from pty_drive import Session
with Session(["dotnet", "bin/Debug/net10.0/HPD-Agent.TUI.Sample.dll", "connect", "http://127.0.0.1:5187"]) as s:
    s.wait_for("Type a message")
    s.type("hello"); s.key("enter")
    s.wait_for("Allow once")
    print(s.text())
```
