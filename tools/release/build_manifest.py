#!/usr/bin/env python3
"""Package Cleanyfin and maintain its Jellyfin catalog with the Python standard library."""

import argparse
import hashlib
import json
import re
import subprocess
from datetime import datetime, timezone
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile


TEMPLATE = Path(__file__).resolve().parents[2] / "plugin/manifest.json"
PLUGIN, = json.loads(TEMPLATE.read_text(encoding="utf-8"))
TARGETS = {row["targetAbi"].removesuffix(".0.0"): row for row in PLUGIN.pop("versions")}
DLLS = ("Jellyfin.Plugin.Cleanyfin.dll", "Cleanyfin.Marking.dll", "Cleanyfin.Delivery.dll")


def release_version(value):
    version = value.removeprefix("v")
    if not re.fullmatch(r"(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2}", version):
        raise argparse.ArgumentTypeError("expected a stable release such as v0.2.0 or 0.2.0")
    if any(int(part) > 65534 for part in version.split(".")):
        raise argparse.ArgumentTypeError(".NET assembly version components must be below 65535")
    return version


def filename(version, target):
    return f"cleanyfin-plugin-{version}-jf{target}.zip"


def package(version, target, binaries, output_dir):
    meta = dict(PLUGIN, version=f"{version}.0", targetAbi=TARGETS[target]["targetAbi"],
                timestamp=datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
                status="Active", autoUpdate=True)
    output_dir.mkdir(parents=True, exist_ok=True)
    path = output_dir / filename(version, target)
    with ZipFile(path, "w", ZIP_DEFLATED) as archive:
        for dll in DLLS:
            archive.write(binaries / dll, dll)
        archive.writestr("meta.json", json.dumps(meta, indent=2) + "\n")
    return path


def catalog_entry(version, target, repository, packages, changelog):
    path = packages / filename(version, target)
    template = TARGETS[target]
    with ZipFile(path) as archive:
        if sorted(archive.namelist()) != sorted((*DLLS, "meta.json")) or archive.testzip():
            raise ValueError(f"Invalid plugin package: {path}")
        meta = json.loads(archive.read("meta.json"))
    if (meta["guid"], meta["version"], meta["targetAbi"]) != (
        PLUGIN["guid"], f"{version}.0", template["targetAbi"]
    ):
        raise ValueError(f"Package metadata does not match {path.name}")
    # Jellyfin requires MD5 of the final zip. The release also ships SHA256SUMS.txt.
    checksum = hashlib.md5(path.read_bytes(), usedforsecurity=False).hexdigest()
    fields = dict(version=version, repository=repository, filename=path.name,
                  checksum=checksum, timestamp=meta["timestamp"], changelog=changelog)
    return {key: value.format(**fields) for key, value in template.items()}


def version_key(row):
    return tuple(tuple(map(int, row[key].split("."))) for key in ("version", "targetAbi"))


def catalog(version, repository, packages, previous, changelog):
    notes = " ".join(changelog.split()) or (
        f"See the Cleanyfin {version} release notes at https://github.com/{repository}/releases/tag/v{version}"
    )
    versions = {}
    others = []
    for plugin in previous:
        if plugin["guid"].lower() != PLUGIN["guid"]:
            others.append(plugin)
            continue
        for row in plugin["versions"]:
            if row["checksum"] == "{checksum}":  # The unrendered repository template.
                continue
            if not re.fullmatch(r"[0-9a-fA-F]{32}", row["checksum"]):
                raise ValueError("Invalid checksum in previous catalog")
            versions.setdefault(version_key(row), row)
    for target in TARGETS:
        row = catalog_entry(version, target, repository, packages, notes)
        versions[version_key(row)] = row
    ordered = [versions[key] for key in sorted(versions, reverse=True)]
    return [dict(PLUGIN, versions=ordered), *others]


def latest():
    """Use the last published catalog, even if an unrelated release came later."""
    releases = json.loads(subprocess.check_output([
        "gh", "api", "--paginate", "--slurp", "repos/{owner}/{repo}/releases?per_page=100"
    ]))
    assets = ((release["published_at"], asset["id"])
              for page in releases for release in page
              if not release["draft"] and not release["prerelease"]
              for asset in release["assets"] if asset["name"] == "manifest.json")
    newest = max(assets, default=None)
    if newest is None:
        # Before the first release, never offer a placeholder download to Jellyfin.
        return [dict(PLUGIN, versions=[])]
    data = subprocess.check_output([
        "gh", "api", "-H", "Accept: application/octet-stream",
        f"repos/{{owner}}/{{repo}}/releases/assets/{newest[1]}"
    ])
    result = json.loads(data)
    if not any(p["guid"].lower() == PLUGIN["guid"] and p["versions"] for p in result):
        raise ValueError("The released manifest has no Cleanyfin versions")
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    normalize = commands.add_parser("version", help="validate a version and remove the optional v")
    normalize.add_argument("version", type=release_version)
    pack = commands.add_parser("package", help="package one build with meta.json")
    pack.add_argument("--version", type=release_version, required=True)
    pack.add_argument("--target", choices=TARGETS, required=True)
    pack.add_argument("--binaries", type=Path, required=True)
    pack.add_argument("--output-dir", type=Path, required=True)
    build = commands.add_parser("catalog", help="merge both packages into the Jellyfin catalog")
    build.add_argument("--version", type=release_version, required=True)
    build.add_argument("--repository", required=True, help="GitHub owner/repo")
    build.add_argument("--packages", type=Path, required=True)
    build.add_argument("--previous", type=Path)
    build.add_argument("--changelog", default="")
    build.add_argument("--output", type=Path, required=True)
    fetch = commands.add_parser("latest", help="fetch the last catalog using the authenticated gh CLI")
    fetch.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    if args.command == "version":
        print(args.version)
        return
    if args.command == "package":
        print(package(args.version, args.target, args.binaries, args.output_dir))
        return
    if args.command == "latest":
        result = latest()
    else:
        previous = json.loads(args.previous.read_text(encoding="utf-8")) if args.previous else []
        result = catalog(args.version, args.repository, args.packages, previous, args.changelog)
    args.output.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
