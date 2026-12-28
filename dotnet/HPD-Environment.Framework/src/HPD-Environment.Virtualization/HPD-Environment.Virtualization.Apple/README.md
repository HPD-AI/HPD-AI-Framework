# HPD Environment Apple Virtualization

This package owns the Apple Virtualization.framework provider, its signed
`hpd-vz` helper integration, guest-agent protocol, process execution, content
projection, networking, endpoint, authority, storage, and guest workspace file
operations.

Sandbox workspace access uses the selected execution unit's guest process lane
to run bounded file-service operations. Model-facing tools receive logical
workspace paths; host filesystem access is not used as a fallback.

The implementation requires verified guest readiness and a verified
content projection before the workspace process lane is used. File operations
deny traversal and process-visible symlinks, bound text and binary reads, use
content digests for stale-write checks, and preserve logical paths in results.

To run the agents of a runtime in Linux guests that share a host directory:

```csharp
using HPD.Environment.Contracts;
using HPD.Environment.Virtualization.Apple;

builder.WithEnvironment(new AppleVirtualizationEnvironment(CreateGuestOptions, workspacePath)
{
    Internet = SandboxInternet.All,
});
```

`CreateGuestOptions` is called for every guest, because each running guest
needs writable disks of its own. A guest cannot be kept off the internet yet,
so the environment is refused until `Internet = SandboxInternet.All` says that
this is accepted. The folder is at `/workspace` in the guest.

Real Apple Virtualization acceptance remains opt-in and requires the signed
helper, Virtualization.framework entitlement, a guest image, and the matching
guest payload.
