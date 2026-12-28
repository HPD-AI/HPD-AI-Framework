# Browser-sandbox seccomp profile

`browser-sandbox.json` is Moby's default seccomp profile
(<https://github.com/moby/profiles/blob/main/seccomp/default.json>, Apache-2.0) with one change: `clone`,
`clone3`, `unshare` and `setns` are allowed without `CAP_SYS_ADMIN`, so a browser can create the user, PID and
network namespaces its own sandbox confines itself with. The two rules that gated those calls on the capability
(the masked `clone` rule and the `clone3` ENOSYS rule, non-s390) are removed; every other rule is unchanged.

It is applied only for `SandboxSecurityProfile.BrowserSandbox`, never with `--privileged` or `--cap-add`.

Regenerate with `python3 derive.py default.json browser-sandbox.json`.
