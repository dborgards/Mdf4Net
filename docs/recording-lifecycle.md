---
title: Recording lifecycle
description: Read a file while it is still being written, and finalize a recording that was interrupted.
---

# Recording lifecycle

A file is finalized when the writer completes. Until then, or after an interruption, its identification says
`UnFinMF`. These two sections show how to read such a file and how to repair it. The flush and completion
rules are described under [Record signals at different rates](writing.md#record-signals-at-different-rates).

## Read a flushed recording

After `Flush()`, Mdf4Net can open the same path while the writer is still active, or after an
interruption that left the identification as `UnFinMF`. `CycleCount` then reflects the records
that are actually stored.

```csharp
writer.Flush();

using var snapshot = Mdf4File.Open("rates.mf4");
bool finished = snapshot.IsFinalized;    // false
ulong records = snapshot.FindChannel("Rpm")!.ChannelGroup.CycleCount;
double[] values = snapshot.FindChannel("Rpm")!.ReadDoubles();
```

## Finalize an interrupted recording

When the writer never completed, `Mdf4Finalizer.Finalize` repairs the file in place and returns
the retained record counts, in file order. The original is replaced only after the repaired copy
has been validated.

```csharp
IReadOnlyList<long> counts = Mdf4Finalizer.Finalize("recording.mf4");

using var file = Mdf4File.Open("recording.mf4");
bool finished = file.IsFinalized;    // true
```

## Recover signal offsets and reductions

The finalizer counts VLSD payload bytes (`0x20`) and rebuilds offsets (`0x40`)
from the length-prefixed SD stream or VLSD group. Offset reconstruction requires
one payload per retained record in record order. It may append an uncompressed
DT block to the staged file. Fragmented arrays and column layouts are unsupported
for this operation. A missing payload for a retained record aborts the repair.

SR cycle counts (`0x02`) and the last RD block length (`0x08`) can also be
repaired. A partial trailing RD triplet is discarded. Complete intervals and
the original measurement records remain available.
