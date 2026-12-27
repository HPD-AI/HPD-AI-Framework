# HPD-Buffers

Shared retained byte-buffer ownership contracts for HPD realtime media infrastructure.

## Install

```bash
dotnet add package HPD-Buffers
```

## Use When

Use this package when you need realtime media or audio building blocks for HPD applications.

## Leases

`ArrayPoolByteBufferPool` recycles its lease objects, so a rent and return in steady state allocate nothing.
Dispose a lease exactly once and drop the reference: a second dispose, or reading `Memory` after dispose,
throws `ObjectDisposedException`, and the pool hands the same object out again on a later rent.
