# HPD-Agent.Workflows.AspNetCore

HTTP routes for the workflows of a hosted agent runtime.

```csharp
builder.Services.AddHPDAgentRuntime(runtime => runtime
    .AddAgent("writer", writer)
    .AddWorkflow("post", AgentWorkflow.FromFile("post.yaml")));

app.MapHPDAgent();
app.MapHPDWorkflowApi();
```

| Route | Purpose |
| --- | --- |
| `GET /workflows`, `GET /workflows/{workflowId}` | Read definitions |
| `POST /workflows`, `PATCH` and `DELETE /workflows/{workflowId}` | Change stored definitions |
| `POST /workflows/{workflowId}/runs` | Start or queue a run. Returns `202` with the run id, session id, and root thread id |
| `GET /sessions/{sessionId}/workflow-runs`, `.../{runId}` | Status and result |
| `POST /workflow-runs/{runId}/resume` | Resume a run that stopped part way |
| `POST /workflow-runs/{runId}/cancel` | Cancel |

Watch a run with `GET /sessions/{sessionId}/threads/{rootThreadId}/events?hierarchy=threadAndDescendants`, and answer
its approvals and permission requests with `POST .../responses`.

A workflow can define agents of its own. Give the routes that change definitions the same authorization as agent
definitions, or turn them off with `MapDefinitionChanges`.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/hosting/workflows-aspnet.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
