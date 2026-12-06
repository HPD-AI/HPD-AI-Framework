# Local Studio inspection preview

Run from the repository root:

```sh
dotnet run --project dotnet/HPD-AI/distribution/studio-preview/StudioPreview.csproj -p:PublishAot=false
```

Open https://localhost:5189/studio/. The ASP.NET development certificate may be untrusted by your browser.

This is a loopback-only inspection preview with a deliberately simulated operator identity and permissive test policy, adapted from `ComposedStudioBootstrapTests`. It is not a production host and must not be exposed on a network. It registers the Agent, Base and Graph Studio modules; Base uses a sample in-memory application. Agent hosts an in-memory runtime with three code agents (assistant, poet, coder) on OpenRouter, its API mapped at `/api/hpd`; chatting needs an OpenRouter key (`openrouter:ApiKey`). It does not configure a Graph backend or Gateway, Auth, RAG or ML Studio, so Graph pages may be unavailable or empty. Nothing here establishes application security, persistence, or production readiness.
