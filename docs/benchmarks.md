---
title: Reader benchmarks
description: Reproduce elapsed time and managed allocation measurements for full channels and indexed windows.
---

# Reader benchmarks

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
commands. The runner creates three recordings in `artifacts/benchmarks` and writes
`results.md` and `results.json` there. The benchmark project has no third-party measurement
dependencies.

## What is measured

Each sorted record contains a 64-bit time in seconds and a 64-bit pressure value. Both use a
deterministic sequence. The repeating signal compresses particularly well under transposition.
Real file sizes will depend on the signal. Each window begins 17 records before the last
possible full window.

- The full read opens the file and materializes all physical pressure values.
- The window cases open a new file, build its index, find the first record by time, then
  read the same pressure range using either synchronous or asynchronous I/O.
- The indexed case reuses an open file and reads by record number. Its last inflated
  block may still be cached.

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
| None | 4,196,640 | Open and read full channel | 4.553 | 10,658,440 |
| None | 4,196,640 | Open, find time and read window | 0.168 | 286,288 |
| None | 4,196,640 | Open, find time and read window (async) | 0.246 | 312,064 |
| None | 4,196,640 | Indexed window | 0.037 | 99,480 |
| Deflate | 1,025,048 | Open and read full channel | 25.310 | 11,801,712 |
| Deflate | 1,025,048 | Open, find time and read window | 4.418 | 1,556,808 |
| Deflate | 1,025,048 | Open, find time and read window (async) | 4.550 | 1,575,912 |
| Deflate | 1,025,048 | Indexed window | 0.050 | 33,920 |
| TransposedDeflate | 54,464 | Open and read full channel | 15.474 | 14,951,632 |
| TransposedDeflate | 54,464 | Open, find time and read window | 2.803 | 2,341,128 |
| TransposedDeflate | 54,464 | Open, find time and read window (async) | 2.811 | 2,347,392 |
| TransposedDeflate | 54,464 | Indexed window | 0.034 | 33,920 |
