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

To run the agents of a runtime in a Linux guest that shares a host directory:

```csharp
using HPD.Environment.Contracts;
using HPD.Environment.Virtualization.Apple;

builder.WithEnvironment(new AppleVirtualizationEnvironment(CreateGuestOptions, workspacePath)
{
    Internet = SandboxInternet.Only("api.example.com"),
});
```

`CreateGuestOptions` is called for every guest that starts, because each
running guest needs writable disks of its own. The folder is at `/workspace`
in the guest.

The environment has one guest, and each set of rights has a sandbox of the
operating system in it: its files, its internet access and its processes are
separate from those of the others. The internet is blocked unless `Internet`
allows it. The programs that make the sandboxes come with this package and are
shared with the guest, which needs nothing installed for them. A provider that
is used without the environment has no sandboxes and refuses isolated
processes.

The tests can run the real guest agent and sandbox programs without a Mac, in
a container that stands in for the guest. Set `HPD_GUEST_IMAGE` to a Linux
image with Python 3.

Real Apple Virtualization acceptance remains opt-in and requires the signed
helper, Virtualization.framework entitlement, a guest image, and the matching
guest payload.
