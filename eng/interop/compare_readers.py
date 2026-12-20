#!/usr/bin/env python3
"""Compare .NET readers on independent fixtures and a common MDF 4.10 workload."""

import argparse
import csv
import json
import math
import os
from pathlib import Path
import platform
from statistics import median
import subprocess

ROOT = Path(__file__).resolve().parents[2]
PROJECT = ROOT / "tools/Mdf4Net.Comparison"
OUTPUT = ROOT / "artifacts/reader-comparison"
SNAPSHOT = ROOT / "docs/assets/reader-comparison"
READERS = ("Mdf4Net", "MdfLibrary.Managed", "AsamMdf")
STORAGE = ("None", "Deflate", "TransposedDeflate")
OPERATIONS = ("full", "window")


def generate_inputs():
    import asammdf
    import numpy as np

    index = np.arange(262_144, dtype=np.int64)
    timestamps = index / 1024.0
    pressure = 50.0 + (index * 73 % 4093) / 128.0
    sizes = {}
    for mode, storage in enumerate(STORAGE):
        path = OUTPUT / f"pressure-{storage}.mf4"
        with asammdf.MDF(version="4.10") as writer:
            writer.configure(write_fragment_size=256 * 1024)
            writer.append([asammdf.Signal(samples=pressure, timestamps=timestamps, name="Pressure", unit="bar")])
            writer.save(path, overwrite=True, compression=mode)
        with asammdf.MDF(path) as reader:
            signal = reader.get("Pressure")
            np.testing.assert_array_equal(signal.samples, pressure)
            np.testing.assert_array_equal(signal.timestamps, timestamps)
        sizes[storage] = path.stat().st_size
    return dict(python=platform.python_version(), asammdf=asammdf.__version__, numpy=np.__version__, fileBytes=sizes)


def render(directory):
    report = json.loads((directory / "checks.json").read_text(encoding="utf-8"))
    with (directory / "runs.csv").open(encoding="utf-8", newline="") as stream:
        rows = list(csv.DictReader(stream))

    def result(storage, operation, reader):
        runs = [r for r in rows if (r["storage"], r["operation"], r["reader"]) == (storage, operation, reader)]
        if sorted(int(r["iteration"]) for r in runs) != list(range(1, 16)):
            raise ValueError(f"Incomplete or duplicate results for {reader}/{storage}/{operation}")
        times = [float(r["ms"]) for r in runs]
        allocations = [int(r["allocatedBytes"]) for r in runs]
        if not all(math.isfinite(t) and t >= 0 for t in times) or min(allocations) < 0:
            raise ValueError(f"Invalid measurement for {reader}/{storage}/{operation}")
        return f"{median(times):.2f} / {median(allocations) / 2**20:.2f}"

    if len(rows) != len(READERS) * len(STORAGE) * len(OPERATIONS) * 15:
        raise ValueError("Unexpected number of measurements")
    versions = report["versions"]
    lines = [
        f"Mdf4Net `{report['mdf4Net'].split('+')[-1][:8]}` · MdfLibrary.Managed {versions['MdfLibrary.Managed']} · AsamMdf {versions['AsamMdf']}",
        "",
        f"On {report['os']} ({report['architecture']}, {report['runtime']}), each reader opened the same",
        "MDF 4.10 files and returned a Float64 channel as a `double[]`. Each cell shows the median",
        "**milliseconds / managed MiB allocated** across 15 warm-cache runs. The window starts near the end",
        "of the file. AsamMdf uses sequential `Skip` and `Take` for this request.",
        "",
        "| Storage and selection | Mdf4Net | MdfLibrary.Managed | AsamMdf |",
        "| --- | ---: | ---: | ---: |",
    ]
    for operation in OPERATIONS:
        label = "262,144 values" if operation == "full" else "4,096 values"
        for storage in STORAGE:
            title = {"None": "Uncompressed", "TransposedDeflate": "Transposed deflate"}.get(storage, storage)
            cells = " | ".join(result(storage, operation, reader) for reader in READERS)
            lines.append(f"| {title}, {label} | {cells} |")

    matches = [report["series"] - sum(d["reader"] == reader for d in report["fixtureDifferences"])
               for reader in READERS]
    lines.extend([
        "",
        f"Across {report['series']} reference series ({report['samples']:,} values), Mdf4Net matched {matches[0]},",
        f"MdfLibrary.Managed matched {matches[1]} and AsamMdf matched {matches[2]}.",
        f"These counts include {report['mixedSeries']} series mixing numbers and text. The chosen text projections",
        "affect those results. All three readers returned every benchmark sample correctly.",
    ])
    return "\n".join(lines)


def run():
    OUTPUT.mkdir(parents=True, exist_ok=True)
    subprocess.run(["dotnet", "restore", PROJECT, "--locked-mode"], cwd=ROOT, check=True)
    command = ["dotnet", "run", "--project", PROJECT, "-c", "Release"]
    subprocess.run([*command, "--no-restore", "--", "check"], cwd=ROOT, check=True)
    inputs = generate_inputs()
    subprocess.run([*command, "--no-build", "--", "bench"], cwd=ROOT, check=True,
                   env={**os.environ, "DOTNET_TieredCompilation": "0"})
    path = OUTPUT / "checks.json"
    report = json.loads(path.read_text(encoding="utf-8"))
    packages = json.loads((PROJECT / "packages.lock.json").read_text(encoding="utf-8"))["dependencies"]["net10.0"]
    report["versions"] = {name: packages[name]["resolved"] for name in (*READERS[1:], "NCalcSync")}
    report["inputs"] = inputs
    path.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    summary = render(OUTPUT)
    (OUTPUT / "summary.md").write_text(summary + "\n", encoding="utf-8")
    print(summary)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check-docs", action="store_true", help="Check README against the published sample only")
    if parser.parse_args().check_docs:
        readme = (ROOT / "README.md").read_text(encoding="utf-8")
        snippet = readme.partition("<!-- --8<-- [start:reader-comparison] -->")[2]
        snippet, end, _ = snippet.partition("<!-- --8<-- [end:reader-comparison] -->")
        if not end or snippet.strip() != render(SNAPSHOT):
            raise SystemExit("README reader comparison differs from docs/assets/reader-comparison")
    else:
        run()
