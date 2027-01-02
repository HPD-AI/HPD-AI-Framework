"""Installs the tools named in HPD_REAL_TOOLS (names with commas) on this system, as the lists beside this file say.

A tool that cannot be installed is named, and the others are still installed: its test then fails and says what is missing.
"""
import json
import os
import pathlib
import platform
import re
import shutil
import subprocess
import sys
import urllib.request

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

machine = "arm64" if platform.machine().lower() in ("arm64", "aarch64") else "x64"

# What the lists say in words ("Download ..."): the repository, its file for this system, and the folder in it that belongs on the PATH.
releases = {
    "codelldb": ("vadimcn/codelldb", {"windows": rf"win32-{machine}\.vsix$", "macos": rf"darwin-{machine}\.vsix$", "linux": rf"linux-{machine}\.vsix$"}[system],
                 "extension/adapter"),
    "netcoredbg": ("Samsung/netcoredbg", {"windows": r"win64.*\.zip$", "macos": r"osx.*\.(tar\.gz|zip)$", "linux": r"linux-amd64\.tar\.gz$"}[system], "netcoredbg"),
    "javascript": ("microsoft/vscode-js-debug", r"^js-debug-dap-.*\.tar\.gz$", None),
}


def add_to_path(folder):
    with open(os.environ.get("GITHUB_PATH", os.devnull), "a", encoding="utf-8") as path:
        path.write(f"{folder}\n")


def download(name):
    repository, wanted, folder = releases[name]
    request = urllib.request.Request(f"https://api.github.com/repos/{repository}/releases/latest")
    if token := os.environ.get("GITHUB_TOKEN"):
        request.add_header("Authorization", f"Bearer {token}")
    with urllib.request.urlopen(request) as answer:
        files = {file["name"]: file["browser_download_url"] for file in json.load(answer)["assets"]}
    fitting = [file for file in files if re.search(wanted, file)]
    if not fitting:
        raise RuntimeError(f"no file for {system} {machine} among {', '.join(files)}")
    # Where there is one for each processor, its name says so.
    file = next((file for file in fitting if machine in file), fitting[0])
    print(f"{name}: {files[file]}", flush=True)
    target = downloads / name
    target.mkdir(exist_ok=True)
    urllib.request.urlretrieve(files[file], target / file)
    # bsdtar, which is tar on Windows and macOS, reads zip files too, and keeps what may be run.
    subprocess.run(["unzip", "-q", file] if system == "linux" and not file.endswith(".tar.gz") else ["tar", "-xf", file], cwd=target, check=True)
    if folder is not None:
        add_to_path(target / folder)
        return
    server = target / "js-debug" / "src" / "dapDebugServer.js"
    script = downloads / ("js-debug-adapter.cmd" if system == "windows" else "js-debug-adapter")
    script.write_text(f'@node "{server}" %*\r\n' if system == "windows" else f'#!/bin/sh\nexec node "{server}" "$@"\n')
    script.chmod(0o755)


def tell_folders():
    """Names the folders of the tools that Windows' own rules do not let a sandbox read (see RealTools.cs)."""
    home = pathlib.Path.home()

    def ask(*command):
        answer = subprocess.run(" ".join(command), shell=True, capture_output=True, text=True)
        return pathlib.Path(answer.stdout.strip().splitlines()[-1]) if answer.returncode == 0 and answer.stdout.strip() else None

    node = shutil.which("node")
    folders = [downloads, pathlib.Path(sys.prefix), pathlib.Path(node).parent if node else None, ask("npm", "prefix", "-g"), ask("go", "env", "GOROOT"), home / "go" / "bin", home / ".dotnet" / "tools",
               home / ".cargo", home / ".rustup", home / "scoop", ask("ruby", "-e", '"puts RbConfig::CONFIG[%q(prefix)]"')]
    if "haskell-language-server" in names:
        folders.append(pathlib.Path("C:/ghcup"))
    if os.environ.get("JAVA_HOME"):
        folders.append(pathlib.Path(os.environ["JAVA_HOME"]))
    closed = [folder for folder in folders if folder and folder.is_dir() and ("Program Files" not in str(folder) or folder.name == "nodejs")]
    with open(os.environ.get("GITHUB_ENV", os.devnull), "a", encoding="utf-8") as variables:
        variables.write("HPD_REAL_TOOLS_FOLDERS=" + ";".join(map(str, closed)) + "\n")
    print("Folders:", *closed, flush=True)


for name in names:
    install = tools[name]["install"]
    lines = install.get(system, install.get("all"))
    if lines is None:
        print(f"::warning::{name}: the list does not say how it is installed on {system}")
        continue
    if name in releases:
        try:
            download(name)
        except Exception as error:
            print(f"::warning::{name}: this did not work: {error}")
        continue
    for line in lines:
        print(f"{name}: {line}", flush=True)
        if subprocess.run(line, shell=True, cwd=downloads).returncode != 0:
            print(f"::warning::{name}: this did not work: {line}")
            break

if system == "windows":
    # Scoop changes the PATH of the user, which is not read again before the next login.
    for place in (pathlib.Path.home() / "scoop" / "apps").glob("*/current/bin"):
        add_to_path(place)
    tell_folders()
