---
title: Reader benchmarks
description: Reproduce elapsed time and managed allocation measurements for full channels and indexed windows.
---

# Reader benchmarks

For measurements against MdfLibrary.Managed and AsamMdf on the same input files,
see [Comparing .NET readers](reader-comparison.md).

Each CI run publishes the medians in the **reader benchmarks** job summary and all samples
in the **reader-benchmarks** artifact. Compare runs on the same machine and runtime.
Timing differences between shared runners do not determine whether a change passes CI.

## Reproduce the run

From the repository root, use the SDK in `global.json` and the .NET 10 runtime.

```sh
dotnet restore tools/Mdf4Net.Benchmarks --locked-mode
DOTNET_TieredCompilation=0 dotnet run -c Release --no-restore --project tools/Mdf4Net.Benchmarks
```

In PowerShell, set `$env:DOTNET_TieredCompilation = "0"` before running the same `dotnet`
commands. The runner creates a pressure recording and a counter recording for each
storage mode in `artifacts/benchmarks` and writes
`results.md` and `results.json` there. The benchmark project has no third-party measurement
dependencies.

## What is measured

Each sorted pressure record contains a 64-bit time in seconds and a 64-bit pressure value. Both use a
deterministic sequence. The repeating signal compresses particularly well under transposition.
Real file sizes will depend on the signal. Each window begins 17 records before the last
possible full window.

- The full read opens the file and materializes all physical pressure values.
- The window cases open a new file, build its index, find the first record by time, then
  read the same pressure range using either synchronous or asynchronous I/O.
- The indexed case reuses an open file and reads by record number. Its last inflated
  block may still be cached.
- The raw counter cases read identical indexed windows of unsigned 64-bit integers
  starting above 2⁵³, with every 53rd sample marked invalid. Both produce a `ulong?[]`.
  The first reads an `object?[]` and calls `.Select(value => (ulong?)value).ToArray()`.
  The second calls `ReadRawValues<ulong>` directly. Verification includes the exact
  integer and the validity of each sample.

File generation, three warm-up iterations per case and verification of every decoded sample
are outside the measurement. Each run uses `Stopwatch` for elapsed time and the difference
between two process-wide `GC.GetTotalAllocatedBytes(precise: true)` readings for allocations.
The counter includes allocations on asynchronous continuations. It does not measure peak
resident memory, retained heap size or native allocations. Warm-up makes this a local,
warm-cache workload. Network latency and concurrent users require separate measurements.

## Example run

Environment — .NET 10.0.12, macOS 27.2.1, Arm64, 10 logical processors

Median of 11 runs per case with 262,144 records and 256 KiB data blocks. Window reads return 4,096 values.

| Storage | File bytes | Operation | Median (ms) | Managed bytes per operation |
| --- | ---: | --- | ---: | ---: |
| None | 4,196,640 | Open and read full channel | 4.880 | 10,657,944 |
| None | 4,196,640 | Open, find time and read window | 0.153 | 285,792 |
| None | 4,196,640 | Open, find time and read window (async) | 1.766 | 316,088 |
| None | 4,196,640 | Indexed window | 0.040 | 99,480 |
| None | 2,360,936 | Raw UInt64 window (object + LINQ) | 0.086 | 298,792 |
| None | 2,360,936 | Raw UInt64 window (typed) | 0.036 | 103,672 |
| Deflate | 1,025,048 | Open and read full channel | 21.957 | 11,801,200 |
| Deflate | 1,025,048 | Open, find time and read window | 4.222 | 1,556,296 |
| Deflate | 1,025,048 | Open, find time and read window (async) | 4.291 | 1,577,928 |
| Deflate | 1,025,048 | Indexed window | 0.038 | 33,920 |
| Deflate | 437,672 | Raw UInt64 window (object + LINQ) | 0.072 | 261,904 |
| Deflate | 437,672 | Raw UInt64 window (typed) | 0.037 | 66,784 |
| TransposedDeflate | 54,464 | Open and read full channel | 14.962 | 14,950,544 |
| TransposedDeflate | 54,464 | Open, find time and read window | 2.751 | 2,340,568 |
| TransposedDeflate | 54,464 | Open, find time and read window (async) | 2.657 | 2,347,184 |
| TransposedDeflate | 54,464 | Indexed window | 0.038 | 33,920 |
| TransposedDeflate | 30,912 | Raw UInt64 window (object + LINQ) | 0.073 | 261,904 |
| TransposedDeflate | 30,912 | Raw UInt64 window (typed) | 0.034 | 66,784 |
