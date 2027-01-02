#!/usr/bin/env python3
"""Check every package configured in a dependency publishing workflow."""
import argparse
import concurrent.futures
import os
from pathlib import Path
import re
import sys
import urllib.error
import urllib.request
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[3]


def package_projects(group, selection):
    if group == "shared-foundations":
        if selection not in {"HPD-Events", "HPD-Serialization", "HPD-OpenApi.Core"}:
            raise ValueError(f"Unknown shared package: {selection}")
        return [ROOT / f"dotnet/shared/src/{selection}/{selection}.csproj"]
    if group == "tui":
        return [ROOT / "dotnet/HPD-TUI.Framework/src/HPD-TUI.csproj"]
    # The RealtimeMedia list is in the workflow that packs without publishing.
    verb = "pack" if group == "realtime-media" else "publish"
    workflow = (ROOT / f".github/workflows/{verb}-{group}-nuget.yml").read_text()

    def array(name):
        match = re.search(rf"^\s*{name}=\(\s*\n(.*?)^\s*\)", workflow, re.M | re.S)
        if not match:
            raise ValueError(f"Missing {name} in {group} workflow")
        return re.findall(r'"(dotnet/[^"\n]+\.csproj)"', match.group(1))

    if group == "auth":
        if selection not in {"core", "all"}:
            raise ValueError(f"Unknown Auth package set: {selection}")
        projects = array("CORE_PROJECTS")
        if selection == "all":
            projects += array("ALL_PROJECTS")
    else:
        projects = array("PROJECTS")
    if not projects:
        raise ValueError(f"No projects found for {group}")
    return [ROOT / project for project in projects]


def package_id(project):
    values = [node.text for node in ET.parse(project).getroot().iter("PackageId") if node.text]
    if len(set(values)) > 1 or any("$(" in value for value in values):
        raise ValueError(f"Ambiguous package identity in {project}")
    return values[0] if values else project.stem


def check_one(package, version, endpoint):
    lower = package.lower()
    url = f"{endpoint.rstrip('/')}/{lower}/{version.lower()}/{lower}.{version.lower()}.nupkg"
    try:
        with urllib.request.urlopen(urllib.request.Request(url, method="HEAD"), timeout=30) as response:
            if response.status == 200:
                return package, True
            raise RuntimeError(f"Unexpected HTTP {response.status} for {package}")
    except urllib.error.HTTPError as error:
        if error.code == 404:
            return package, False
        raise RuntimeError(f"Could not check {package}: HTTP {error.code}") from error


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("group", choices=["shared-foundations", "auth", "base", "environment", "graph", "realtime-media", "tui", "agent", "studio", "gateway"])
    parser.add_argument("version")
    parser.add_argument("--selection", default="")
    parser.add_argument("--endpoint", default="https://api.nuget.org/v3-flatcontainer")
    args = parser.parse_args()
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?", args.version):
        raise ValueError("Invalid release version")
    packages = [package_id(project) for project in package_projects(args.group, args.selection)]
    if len({package.lower() for package in packages}) != len(packages):
        raise ValueError("Duplicate package IDs in publishing manifest")
    with concurrent.futures.ThreadPoolExecutor(max_workers=8) as pool:
        results = list(pool.map(lambda package: check_one(package, args.version, args.endpoint), packages))
    missing = [package for package, available in results if not available]
    print(f"{args.group}: {len(packages) - len(missing)}/{len(packages)} packages available at {args.version}")
    if missing:
        print("Missing: " + ", ".join(missing))
    complete = not missing
    if os.environ.get("GITHUB_OUTPUT"):
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
            print(f"complete={str(complete).lower()}", file=output)
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except Exception as error:
        print(f"::error::Package availability check failed: {error}", file=sys.stderr)
        sys.exit(1)
