"""Derives the seccomp profiles from Moby's default one.

Usage: derive.py default.json, which writes browser-sandbox.json and container-sandbox.json next to this script.
"""
import copy
import json
import pathlib
import sys

NAMESPACES = ["clone", "clone3", "setns", "unshare"]
MOUNTS = ["mount", "mount_setattr", "pivot_root", "umount2"]


def is_namespace_gate(rule):
    """The masked clone rule and the clone3 ENOSYS rule (non-s390): without CAP_SYS_ADMIN they refuse what is allowed below."""
    return (
        rule["names"] in (["clone"], ["clone3"])
        and (rule.get("excludes") or {}).get("caps") == ["CAP_SYS_ADMIN"]
        and not (rule.get("includes") or {}).get("arches")
    )


def write(name, *allowed):
    profile = copy.deepcopy(default)
    profile["syscalls"] = [rule for rule in default["syscalls"] if not is_namespace_gate(rule)] + [
        {"names": names, "action": "SCMP_ACT_ALLOW", "comment": comment} for names, comment in allowed
    ]
    (pathlib.Path(__file__).parent / name).write_text(json.dumps(profile, indent=1))


default = json.loads(pathlib.Path(sys.argv[1]).read_text())
namespaces = (NAMESPACES, "hpd browser-sandbox: namespace creation a browser's own sandbox uses, without CAP_SYS_ADMIN")
write("browser-sandbox.json", namespaces)
write(
    "container-sandbox.json",
    (NAMESPACES, "hpd container-sandbox: the namespaces of a sandbox inside the container, without CAP_SYS_ADMIN"),
    (MOUNTS, "hpd container-sandbox: its view of the files; the kernel allows these only in a namespace of one's own"),
)
