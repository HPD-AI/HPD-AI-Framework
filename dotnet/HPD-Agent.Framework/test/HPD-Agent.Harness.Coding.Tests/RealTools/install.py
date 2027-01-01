"""Installs the tools named in HPD_REAL_TOOLS (names with commas) on this system, as the lists beside this file say.

A tool that cannot be installed is named, and the others are still installed: its test then fails and says what is missing.
"""
import json
import os
import pathlib
import subprocess
import sys

system = {"win32": "windows", "darwin": "macos"}.get(sys.platform, "linux")
here = pathlib.Path(__file__).parent
tools = {}
for file in ("language-servers.json", "debuggers.json"):
    tools.update(json.loads((here / file).read_text(encoding="utf-8")))

names = [name.strip() for name in os.environ["HPD_REAL_TOOLS"].split(",")]
unknown = [name for name in names if name not in tools]
if unknown:
    sys.exit(f"Not in the lists: {', '.join(unknown)}")

# What is downloaded lands here, and what the package managers install for a user lands there.
downloads = pathlib.Path(os.environ.get("RUNNER_TEMP", here), "coding-tools")
downloads.mkdir(exist_ok=True)
places = [downloads, pathlib.Path.home() / ".dotnet" / "tools", pathlib.Path.home() / "go" / "bin", pathlib.Path.home() / ".cargo" / "bin"]
os.environ["PATH"] = os.pathsep.join([*map(str, places), os.environ["PATH"]])
if "GITHUB_PATH" in os.environ:
    with open(os.environ["GITHUB_PATH"], "a", encoding="utf-8") as path:
        path.writelines(f"{place}\n" for place in places)

for name in names:
    install = tools[name]["install"]
    lines = install.get(system, install.get("all"))
    if lines is None:
        print(f"::warning::{name}: the list does not say how it is installed on {system}")
        continue
    for line in lines:
        print(f"{name}: {line}", flush=True)
        if subprocess.run(line, shell=True, cwd=downloads).returncode != 0:
            print(f"::warning::{name}: this did not work: {line}")
            break
