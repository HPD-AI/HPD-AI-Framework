# The seccomp profile

`container-sandbox.json` is Moby's default seccomp profile (<https://github.com/moby/profiles/blob/main/seccomp/default.json>, Apache-2.0)
with few changes, for the container that holds an environment's sandboxes and desktops:

- It allows `clone`, `clone3`, `unshare` and `setns` without `CAP_SYS_ADMIN`, with which a sandbox gets its user, PID and network
  namespaces. The two rules that gated those calls on the capability (the masked `clone` rule and the `clone3` ENOSYS rule, non-s390) are
  removed.
- It allows `mount`, `mount_setattr`, `umount2` and `pivot_root`, with which a sandbox gets its view of the files. The kernel allows these
  calls only in a namespace of the process's own.
- It allows `pidfd_getfd` without `CAP_SYS_PTRACE`, with which a sandbox's first process connects the sockets of its command. The kernel
  asks for the same rights as for `ptrace`, which the default profile allows.

It is never used with `--privileged` or `--cap-add`.

Regenerate with `python3 derive.py default.json`.
