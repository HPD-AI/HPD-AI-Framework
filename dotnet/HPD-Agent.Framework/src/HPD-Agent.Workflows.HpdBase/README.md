# HPD-Agent.Workflows.HpdBase

A durable workflow store and queue on HPD Base.

```csharp
services.AddHPDBase(builder => builder.AddHpdWorkflowStore() /* and your store */);
services.AddHpdBaseWorkflowStore();
services.AddHpdBaseWorkflowQueue();
```

A hosted runtime takes both from the application's services. A durable queue also needs a durable session store.
