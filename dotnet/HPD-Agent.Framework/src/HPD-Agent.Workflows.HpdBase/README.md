# HPD-Agent.Workflows.HpdBase

A durable workflow store and queue on HPD Base.

```csharp
services.AddHPDBase(builder => builder.AddHpdWorkflowStore() /* and your store */);
services.AddHpdBaseWorkflowStore();
services.AddHpdBaseWorkflowQueue();
```

A hosted runtime takes both from the application's services. A durable queue also needs a durable session store.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/workflows/durability.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
