---
title: Comparing .NET readers
description: Reproduce MDF 4.10 full-channel and range measurements and check the same reference values with Mdf4Net, MdfLibrary.Managed and AsamMdf.
---

# Comparing .NET readers

How much work does a reader do to plot the last few seconds of a recording?
We measured two requests against identical files. One returns every pressure value.
The other returns a window at a known record index. Each request opens the file,
locates the signal, produces a new array of physical values and closes the file.

## Example run before 0.5.0

--8<-- "README.md:reader-comparison"

[Download the individual timings and allocations (CSV)](assets/reader-comparison/runs.csv) ·
[Inspect the environment and per-channel differences (JSON)](assets/reader-comparison/checks.json)

The sample uses [Mdf4Net after PR #88](https://github.com/dborgards/Mdf4Net/commit/0b10a59815ea844ef33a6d0cba35825655ccf61d).
The two readers with direct range access both returned the uncompressed window in
under a millisecond on this machine. Small differences at that scale are sensitive to noise.
The much larger gap for AsamMdf includes the cost of stepping through earlier samples.

## What the benchmark measures

The Python library [asammdf](https://github.com/danielhrisca/asammdf) writes the three
inputs independently of the .NET readers. It stores a timestamp and pressure as two
Float64 values per record, with a requested fragment size of 256 KiB. At index `i` the
time is `i / 1024` seconds and the pressure is `50 + ((i * 73) % 4093) / 128` bar.
The window starts at zero-based index 258,031 and leaves 17 records at the end.
The repeating pattern compresses particularly well under transposition.

| Reader | Whole channel | Window |
| --- | --- | --- |
| Mdf4Net | `ReadDoubles()` | `ReadDoubles(first, count)` |
| [MdfLibrary.Managed](https://github.com/sensboston/mdflib.net) | `ReadData` and `GetEngValueAsFloat` | `ReadPartialData` with an inclusive end, then the same observer |
| [AsamMdf](https://www.nuget.org/packages/AsamMdf) | `GetValues<double>().ToArray()` | `GetValues<double>().Skip(first).Take(count).ToArray()` |

The runner rotates the starting reader each round. It excludes file generation and
three warm-up rounds per case. It uses `Stopwatch` and the process-wide difference in
`GC.GetTotalAllocatedBytes(precise: true)`. Each median is calculated independently.
After timing, the runner checks the length and every value, including in the warm-ups.
An incorrect result fails the run. Timings and allocation counts have no pass threshold.

This measures synchronous API calls with a warm file cache. The allocation counter
excludes native memory and does not measure peak RAM. Multi-channel throughput,
time searches and cold storage can give different results. The separate
[Mdf4Net benchmarks](benchmarks.md) cover time searches, async reads and typed counters.

## Reference values and file exchange

The [eight fixture files](https://github.com/dborgards/Mdf4Net/tree/main/tests/Mdf4Net.Tests/Fixtures/asammdf)
include compressed and uncompressed signals, strings, multiple groups, a remote master
and a virtual group. A series matches only when its length and every expected value
agree with the checked-in JSON. Numeric tolerance is `1e-10 + abs(expected) * 1e-12`.
Labels must match exactly. A missing value cannot stand in for a NaN.

- For `a_state` and `a_nested`, the JSON mixes labels and numbers. Mdf4Net's
  `ReadValues` returns both in the same array. The comparison uses
  `GetEngValueAsString` and `GetValues<string>` for the other readers and accepts
  numeric text for a numeric expectation. Each of the two channels differed in
  four file variants with both text projections.
- MdfLibrary.Managed's `ReadData` returned false for two series in each of
  `raw_remote_master` and `raw_virtual_group`. In all four numeric fixtures AsamMdf
  returned zero where `a_table_nan` expects NaN or an interpolated value of 2.5, 5 or 7.5.

The comparison checks the rest of each series after a known difference. It records
the first such difference once per reader and series. Any unexpected mismatch fails
the run, even if an earlier sample in that series already differed.

The same features appear in multiple files. These counts describe the selected APIs
and fixtures. They do not measure ASAM conformance.

A separate exchange test writes three valid UInt32 samples with both .NET writers
and checks them with all three readers. Mdf4Net and MdfLibrary.Managed matched all
seven files. AsamMdf matched the plain and transposed Mdf4Net records. On both
MdfLibrary.Managed files and the Mdf4Net file with an invalidation bit, it returned
`[1, 575, 212968]` for `[1, 2, 3]`. Its channel read raised `NullReferenceException`
on both column-oriented MDF 4.20 files. The runner reports these specific differences
as `KNOWN` and fails on unexpected differences. The existing [CAN FD checks](validation.md)
exercise all 16 payload lengths in both directions in their own CI job.

## Reproduce the comparison

Use the SDK from `global.json`, the .NET 10 runtime and Python in a virtual environment.
Run from the repository root. The comparison project stays outside the solution so
regular builds and the published package do not depend on AsamMdf. Its
[license](https://www.nuget.org/packages/AsamMdf/0.4.0/License) limits free use to
files up to 50 MB. The comparison checks the size before reading. The project pins
NCalcSync 6.1.1 for [GHSA-3w5p-95mh-gq75](https://github.com/advisories/GHSA-3w5p-95mh-gq75).

```sh
python3 -m pip install -r eng/interop/requirements.txt
python3 eng/interop/compare_readers.py
```

The [driver](https://github.com/dborgards/Mdf4Net/blob/main/eng/interop/compare_readers.py)
restores the locked packages, runs the checks, generates and verifies the pressure
files and runs the Release benchmark with `DOTNET_TieredCompilation=0`.
Look in `artifacts/reader-comparison` for `summary.md`, `checks.json` and `runs.csv`.
The **compare .NET readers** CI job publishes these files as the **reader-comparison**
artifact. For the reference and exchange tests alone, use the following commands.

```sh
dotnet restore tools/Mdf4Net.Comparison --locked-mode
dotnet run -c Release --no-restore --project tools/Mdf4Net.Comparison -- check
```

The website includes the results section from the README. To update the example,
copy a single run's CSV and JSON into `docs/assets/reader-comparison`, replace the
marked README section with that run's `summary.md`, then run
`python3 eng/interop/compare_readers.py --check-docs`. This check recomputes
the published table from the archived data, independently of CI runner performance.
