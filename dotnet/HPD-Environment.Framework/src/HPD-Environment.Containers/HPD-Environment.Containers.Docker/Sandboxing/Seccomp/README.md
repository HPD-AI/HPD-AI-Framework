# Seccomp profiles

Both are Moby's default seccomp profile (<https://github.com/moby/profiles/blob/main/seccomp/default.json>, Apache-2.0) with few changes:

- `browser-sandbox.json` allows `clone`, `clone3`, `unshare` and `setns` without `CAP_SYS_ADMIN`, so a browser can create the user, PID and
  network namespaces its own sandbox confines itself with. The two rules that gated those calls on the capability (the masked `clone` rule
  and the `clone3` ENOSYS rule, non-s390) are removed. It is applied only for `SandboxSecurityProfile.BrowserSandbox`.
- `container-sandbox.json` allows also `mount`, `mount_setattr`, `umount2` and `pivot_root`, with which the sandboxes in an environment's
  container get their view of the files. The kernel allows these calls only in a namespace of the process's own. It is applied to that
  container.

Neither is used with `--privileged` or `--cap-add`.

Regenerate with `python3 derive.py default.json`.
