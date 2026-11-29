# HPD Agent Studio

HPD Agent Studio is the agent module of HPD AI Platform. `HPD-Agent.Studio` embeds its build (`dist/agent.js`).

Agents, their definitions, chat, runs, the runtime's composition (harnesses, functions, providers), and capabilities
are read and changed with the public agent client, `@hpd-research/hpd-agent-client`, against the host's agent API.
Sessions, threads, executions, and observability use the module's Studio operations.

| Source | Page |
| --- | --- |
| `AgentCatalog.svelte` | Agents |
| `AgentPage.svelte` | One agent: chat (`AgentWorkbench.svelte`), definition (`AgentDefinitionPanel.svelte`), edit (`AgentEditor.svelte`), duplicate (`AgentDuplicate.svelte`) |
| `AgentCreatePage.svelte` | Create a stored agent |
| `HarnessCatalog.svelte`, `HarnessDetail.svelte`, `FunctionDetail.svelte` | Harnesses, one harness, one function |
| `ProviderCatalog.svelte` | Providers |
| `AgentStudioPage.svelte` | Routes the pages above, and the session, thread, execution, and observability pages |

## Build

```bash
npm ci
npm run typecheck
npm run build
```

Then build the shell (`../../shell`, `npm run build`), which compiles the CSS for the classes the module uses, and
rebuild the host so it embeds both.
