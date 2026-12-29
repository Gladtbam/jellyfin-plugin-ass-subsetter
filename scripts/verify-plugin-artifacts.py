"""Checks that a package holds the plugin and nothing that Jellyfin already provides.

Usage: python3 scripts/verify-plugin-artifacts.py PACKAGE [--jellyfin-deps FILE]

PACKAGE is a release zip or a publish folder. With FILE, the jellyfin.deps.json of a
Jellyfin server, it also checks the versions of the libraries the plugin takes from it.
"""

import argparse
import json
import re
import sys
import zipfile
from pathlib import Path

PLUGIN = "Jellyfin.Plugin.AssSubsetter.dll"
PROVIDED = re.compile(
    r"Microsoft\.EntityFrameworkCore.*|Microsoft\.Data\.Sqlite.*|SQLitePCLRaw.*"
    r"|e_sqlite3\.dll|libe_sqlite3\.so|libe_sqlite3\.dylib|UtfUnknown\.dll",
    re.IGNORECASE,
)
REQUIRED_LIBRARIES = (
    "Microsoft.EntityFrameworkCore/10.0.12",
    "Microsoft.EntityFrameworkCore.Abstractions/10.0.12",
    "Microsoft.EntityFrameworkCore.Relational/10.0.12",
    "Microsoft.EntityFrameworkCore.Sqlite/10.0.12",
    "Microsoft.EntityFrameworkCore.Sqlite.Core/10.0.12",
    "Microsoft.Data.Sqlite.Core/10.0.12",
    "SQLitePCLRaw.bundle_e_sqlite3/2.1.12",
    "SQLitePCLRaw.core/2.1.12",
    "SQLitePCLRaw.lib.e_sqlite3/2.1.12",
    "SQLitePCLRaw.provider.e_sqlite3/2.1.12",
    # Subtitle charset detection uses the copy Jellyfin's media encoding ships.
    "UTF.Unknown/2.7.0",
)


def package_files(package: Path) -> list[str]:
    """The paths in the package, with forward slashes."""
    if package.is_dir():
        files = (path for path in package.rglob("*") if path.is_file())
        return [path.relative_to(package).as_posix() for path in files]
    if not package.is_file():
        sys.exit(f"Package path does not exist: {package}")
    with zipfile.ZipFile(package) as archive:
        return [name.replace("\\", "/") for name in archive.namelist()]


def check_package(package: Path) -> None:
    files = {path: path.rpartition("/")[2] for path in package_files(package)}
    if PLUGIN.lower() not in (name.lower() for name in files.values()):
        sys.exit(f"Package does not contain {PLUGIN}.")
    provided = [path for path, name in files.items() if PROVIDED.fullmatch(name)]
    if provided:
        sys.exit(f"Package bundles files Jellyfin provides: {', '.join(provided)}")


def check_jellyfin(deps: Path) -> None:
    if not deps.is_file():
        sys.exit(f"Jellyfin deps file does not exist: {deps}")
    try:
        document = json.loads(deps.read_text("utf-8-sig"))
    except ValueError:
        sys.exit(f"Jellyfin deps file is not valid JSON: {deps}")
    libraries = document.get("libraries") if isinstance(document, dict) else None
    if not isinstance(libraries, dict):
        sys.exit("Jellyfin deps file has no libraries object.")
    missing = [library for library in REQUIRED_LIBRARIES if library not in libraries]
    if missing:
        sys.exit(f"Jellyfin does not provide the expected {', '.join(missing)}")


def main() -> None:
    parser = argparse.ArgumentParser(description="Checks a package of the plugin.")
    parser.add_argument("package", type=Path, help="a release zip or publish folder")
    parser.add_argument("--jellyfin-deps", type=Path, help="Jellyfin's deps.json")
    args = parser.parse_args()

    check_package(args.package)
    if args.jellyfin_deps:
        check_jellyfin(args.jellyfin_deps)
    print(f"Artifact verification passed: {args.package}")


if __name__ == "__main__":
    main()
