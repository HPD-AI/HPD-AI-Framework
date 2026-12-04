# Local Studio inspection preview

Run from the repository root:

```sh
dotnet run --project dotnet/HPD-AI/distribution/studio-preview/StudioPreview.csproj -p:PublishAot=false
```

Open https://localhost:5189/studio/. The ASP.NET development certificate may be untrusted by your browser.

This is a loopback-only inspection preview with a deliberately simulated operator identity and permissive test policy, adapted from `ComposedStudioBootstrapTests`. It is not a production host and must not be exposed on a network. It registers the Agent, Base and Graph Studio modules; Base uses a sample in-memory application. It does not configure real Agent or Graph backends or Gateway, Auth, RAG or ML Studio. Agent and Graph pages may be unavailable or empty. Nothing here establishes application security, persistence, or production readiness.
