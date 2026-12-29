"""Checks the results of the benchmarks against the limits the plugin must keep.

Usage: python3 scripts/verify-benchmark-results.py RESULTS CONTRACT [--dry-run]

RESULTS is a *-report-full.json file or the folder that holds those of one run, and
CONTRACT the benchmark-contract.json written next to them. A dry run only checks that
every benchmark has a result.
"""

import argparse
import json
import math
import sys
from pathlib import Path
from typing import Any

REPORT = "*-report-full.json"
REQUIRED = (
    "ExactLookup",
    "LooseLookup",
    "ConstructIndex",
    "GenerateCandidates",
    "NativeSubset",
    "DirectResolver",
    "CatalogResolver",
    "DirectAssProcessorArtifactAsync",
    "CatalogAssProcessorArtifactAsync",
)
MAX_RATIO = 1.01

type Json = dict[str, Any]


def lookup(value: Any, *keys: str) -> Any:
    """The value under nested keys, or None when any of them is missing."""
    for key in keys:
        value = value.get(key) if isinstance(value, dict) else None
    return value


def positive(value: Any, description: str) -> float:
    if isinstance(value, int | float) and math.isfinite(value) and value > 0:
        return value
    sys.exit(f"{description} must be a finite number above zero.")


def read_json(path: Path) -> Any:
    try:
        return json.loads(path.read_text("utf-8-sig"))
    except (OSError, ValueError) as error:
        sys.exit(f"Could not read {path}: {error}")


def report_files(results: Path) -> list[Path]:
    if results.is_file():
        if not results.match(REPORT):
            sys.exit(f"Results file must be a {REPORT} export: {results}")
        return [results]
    if not results.is_dir():
        sys.exit(f"Results path does not exist: {results}")
    files = sorted(results.rglob(REPORT))
    if not files:
        sys.exit(f"Results folder contains no {REPORT} files: {results}")
    folders = {file.parent for file in files}
    if len(folders) != 1:
        sys.exit(f"Results must come from one run, but are in {len(folders)} folders.")
    return files


def report_rows(document: Any) -> list[Any]:
    if isinstance(document, list):
        return document
    for key in ("Benchmarks", "Results"):
        rows = lookup(document, key)
        if rows is not None:
            return rows if isinstance(rows, list) else [rows]
    return [document]


def read_results(results: Path) -> dict[str, Json]:
    """The result of every benchmark, by the name of its method."""
    by_method: dict[str, Json] = {}
    for file in report_files(results):
        for row in report_rows(read_json(file)):
            method = lookup(row, "Method")
            if not isinstance(method, str) or not method.strip():
                sys.exit("Benchmark result lacks Method.")
            if method in by_method:
                sys.exit(f"Duplicate benchmark result: {method}")
            by_method[method] = row
    for method in REQUIRED:
        if method not in by_method:
            sys.exit(f"Required benchmark result is missing: {method}")
    return by_method


def check_contract(contract: Any) -> None:
    """Checks that the benchmarks compared few of the pairs of 20,000 real files."""
    buckets = lookup(contract, "bucketPairCount")
    if buckets is None:
        buckets = lookup(contract, "candidatePairCount")
    bucket_pairs = positive(buckets, "contract bucket pair count")
    comparisons = positive(
        lookup(contract, "deepComparisonCount"), "contract deep comparison count"
    )
    all_pairs = positive(lookup(contract, "allPairsCount"), "contract all-pairs count")
    if (
        lookup(contract, "fileCount") != 20000
        or bucket_pairs >= all_pairs
        or comparisons >= all_pairs
        or not lookup(contract, "nativeSubsetValidated")
    ):
        sys.exit(
            "Benchmark contract does not prove a bounded 20,000-file native-subsetting workload."
        )


def main() -> None:
    parser = argparse.ArgumentParser(description="Checks the benchmark results.")
    parser.add_argument("results", type=Path, help=f"{REPORT} file or its folder")
    parser.add_argument("contract", type=Path, help="benchmark-contract.json")
    parser.add_argument("--dry-run", action="store_true", help="ignore the numbers")
    args = parser.parse_args()

    contract = read_json(args.contract)
    results = read_results(args.results)
    if args.dry_run:
        print("Every benchmark has a result; no performance claim was made.")
        return

    median: dict[str, float] = {}
    p95: dict[str, float] = {}
    for method in REQUIRED:
        row = results[method]
        if lookup(row, "Statistics") is None:
            sys.exit(f"{method} lacks statistics (Dry output is not accepted).")
        median[method] = positive(
            lookup(row, "Statistics", "Median"), f"{method} median"
        )
        p95[method] = positive(
            lookup(row, "Statistics", "Percentiles", "P95"), f"{method} p95"
        )
        positive(
            lookup(row, "Memory", "BytesAllocatedPerOperation"), f"{method} allocation"
        )

    # BenchmarkDotNet reports nanoseconds.
    for method, limit in (("ExactLookup", 1), ("LooseLookup", 10)):
        if p95[method] >= limit * 1_000_000:
            sys.exit(f"{method} p95 must be below {limit} ms.")

    native = median["NativeSubset"]
    ratio = (native + median["CatalogResolver"]) / (native + median["DirectResolver"])
    if ratio > MAX_RATIO:
        sys.exit(f"Catalog/direct median ratio {ratio} exceeds {MAX_RATIO}.")
    artifact_ratio = (
        median["CatalogAssProcessorArtifactAsync"]
        / median["DirectAssProcessorArtifactAsync"]
    )
    if artifact_ratio > MAX_RATIO:
        sys.exit(
            f"Complete AssProcessor catalog/direct median ratio {artifact_ratio} exceeds {MAX_RATIO}."
        )

    check_contract(contract)
    print(
        "Benchmark verification passed: exact p95 < 1 ms, loose p95 < 10 ms, "
        f"complete AssProcessor catalog/direct median ratio {artifact_ratio}, "
        f"resolver ratio {ratio}. Whether the host and the statistics are sound needs a separate review."
    )


if __name__ == "__main__":
    main()
