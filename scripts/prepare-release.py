"""Prepares a release: sets the version, builds the package, updates manifest.json.

Usage: python3 scripts/prepare-release.py 4.5.0.0

Changes Directory.Build.props and manifest.json, and writes the package and the release
notes to dist/. Commits and publishes nothing. The checksum in the manifest is that of
the very file in dist/, so upload that one.
"""

import argparse
import hashlib
import json
import re
import shutil
import subprocess
import sys
import tempfile
import zipfile
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

ROOT = Path(__file__).resolve().parent.parent
PLUGIN = "Jellyfin.Plugin.AssSubsetter"
REPOSITORY = "https://github.com/Gladtbam/jellyfin-plugin-ass-subsetter"
META_KEYS = (
    "category",
    "changelog",
    "description",
    "guid",
    "name",
    "overview",
    "owner",
    "targetAbi",
    "imageUrl",
    "timestamp",
    "version",
)

type Json = dict[str, Any]


def parse_version(version: str) -> tuple[int, ...]:
    if not re.fullmatch(r"(0|[1-9]\d*)(\.(0|[1-9]\d*)){3}", version):
        sys.exit(f"The version must be four numbers such as 4.5.0.0, not {version!r}.")
    return tuple(int(part) for part in version.split("."))


def set_version(version: str) -> None:
    path = ROOT / "Directory.Build.props"
    text, count = re.subn(
        r"<(Version|AssemblyVersion|FileVersion)>[^<]*</\1>",
        lambda match: f"<{match[1]}>{version}</{match[1]}>",
        path.read_text("utf-8"),
    )
    if count != 3:
        sys.exit(f"Directory.Build.props has {count} versions instead of 3.")
    path.write_text(text, "utf-8")


def target_abi() -> str:
    """The Jellyfin version the plugin is compiled against, as four numbers."""
    packages = (ROOT / "Directory.Packages.props").read_text("utf-8")
    match = re.search(r'"Jellyfin\.Controller" Version="(\d+\.\d+\.\d+)"', packages)
    if match is None:
        sys.exit("Directory.Packages.props has no version of Jellyfin.Controller.")
    return f"{match[1]}.0"


def changelog(start: str, end: str) -> str:
    """The titles of the commits whose effect users can notice, as they are."""
    log = subprocess.run(
        ["git", "log", "--reverse", "--format=%s", f"{start}..{end}"],
        cwd=ROOT,
        check=True,
        stdout=subprocess.PIPE,
        encoding="utf-8",
    )
    noticeable = re.compile(r"(feat|fix|perf)(\([^)]*\))?!?[:：]")
    return "\n\n".join(filter(noticeable.match, log.stdout.splitlines()))


def to_json(value: Any) -> str:
    return json.dumps(value, indent=4, ensure_ascii=False) + "\n"


def meta_json(plugin: Json, entry: Json) -> str:
    """The description of this version that Jellyfin reads from the package."""
    values = plugin | entry
    return to_json({key: values[key] for key in META_KEYS})


def build_package(package: Path, meta: str) -> None:
    project = f"{PLUGIN}/{PLUGIN}.csproj"
    with tempfile.TemporaryDirectory() as output:
        subprocess.run(
            ["dotnet", "publish", project, "-c", "Release", "--nologo", "-o", output],
            cwd=ROOT,
            check=True,
        )
        with zipfile.ZipFile(package, "w", zipfile.ZIP_DEFLATED) as archive:
            archive.write(Path(output, f"{PLUGIN}.dll"), f"{PLUGIN}.dll")
            archive.writestr("meta.json", meta)


def main() -> None:
    parser = argparse.ArgumentParser(description="Prepares a release in dist/.")
    parser.add_argument("version", help="such as 4.5.0.0")
    version: str = parser.parse_args().version

    manifest_path = ROOT / "manifest.json"
    manifest: list[Json] = json.loads(manifest_path.read_text("utf-8"))
    plugin = manifest[0]
    previous: str = plugin["versions"][0]["version"]
    if parse_version(version) <= parse_version(previous):
        sys.exit(f"{version} is not newer than {previous}, the last in manifest.json.")

    set_version(version)
    package = ROOT / "dist" / f"{PLUGIN}_{version}.zip"
    compare = f"{REPOSITORY}/compare/v{previous}...v{version}"
    entry: Json = {
        "version": version,
        "changelog": changelog(f"v{previous}", "HEAD") or compare,
        "targetAbi": target_abi(),
        "sourceUrl": f"{REPOSITORY}/releases/download/v{version}/{package.name}",
        "checksum": "",
        "timestamp": datetime.now(UTC).strftime("%Y-%m-%dT%H:%M:%SZ"),
    }

    shutil.rmtree(package.parent, ignore_errors=True)
    package.parent.mkdir()
    build_package(package, meta_json(plugin, entry))
    entry["checksum"] = hashlib.md5(package.read_bytes()).hexdigest()

    plugin["versions"].insert(0, entry)
    manifest_path.write_text(to_json(manifest), "utf-8")
    notes = package.with_name("release-notes.md")
    notes.write_text(f"**Full Changelog**: {compare}\n", "utf-8")
    print(f"{package.relative_to(ROOT)} {entry['checksum']}")


if __name__ == "__main__":
    main()
