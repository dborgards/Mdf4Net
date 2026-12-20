---
title: Reading signals
description: Open an MDF 4 file and read channels, timestamps, ranges and variable-length data.
---

# Reading signals

```csharp
using var file = Mdf4File.Open("drive.mf4");

Mdf4Channel rpm = file.FindChannel("Rpm")!;
double[] time = rpm.ChannelGroup.ReadTimestamps();
double[] values = rpm.ReadDoubles();            // physical values; NaN where invalid
object?[] states = file.FindChannel("State")!.ReadValues();   // "Off", "Idle", "Run", …

foreach (Mdf4ChannelGroup cg in file.ChannelGroups)
{
    Console.WriteLine($"{cg.Name}: {string.Join(", ", cg.Channels.Select(c => c.Name))}");
}
```

`Open` reads the file metadata. Whole-channel methods decode the selected channel into an array.
Whole reads of variable-length channels also load and cache their signal data, within the
configured limits. Use a range or enumerate numeric samples when you only need part of a recording.

```csharp
long first = rpm.ChannelGroup.FindRecord(time: 3600.0);
double[] windowTimes = rpm.ChannelGroup.ReadTimestamps(first, count: 10_000);
double[] windowValues = rpm.ReadDoubles(first, count: 10_000);
foreach (Mdf4Sample sample in rpm.EnumerateDoubles())
{
    Console.WriteLine(sample.Value);
}
```

`FindRecord` assumes that valid master timestamps are nondecreasing. It skips invalid timestamps
and returns the first matching record index, or the number of readable records if none matches.
For finalized VLSD groups that number can differ from the declared `CycleCount`.

Sorted groups index data block sizes on the first range read, then read or inflate only blocks
that overlap the requested records. For unsorted groups, the reader scans interleaved record IDs
up to the requested range. In a finalized file `CycleCount` comes from the group metadata. For an
unfinalized file it is computed on first access.

## Cancellable range reads

Pass a cancellation token through opening, time lookup and both window reads. For example, a
viewer can cancel the previous request when the visible time window changes.

```csharp
static async Task<(double[] Times, double[] Values)> LoadWindowAsync(
    string path, double fromSeconds, CancellationToken token)
{
    using var file = await Mdf4File.OpenAsync(path, cancellationToken: token);
    var rpm = file.FindChannel("Rpm") ?? throw new InvalidDataException("Rpm is missing.");
    var group = rpm.ChannelGroup;
    long first = await group.FindRecordAsync(fromSeconds, token);
    double[] times = await group.ReadTimestampsAsync(first, 10_000, token);
    double[] values = await rpm.ReadDoublesAsync(first, 10_000, token);
    return (times, values);
}
```

For repeated windows, keep the file open to reuse its block indexes. Asynchronous range reads
and time searches may overlap on one file. Each seek and its complete read have exclusive
access to the stream position. Wait for all operations to finish before disposing the file,
using other synchronous APIs or accessing the underlying stream directly.

`OpenAsync(stream, leaveOpen: true, cancellationToken: token)` keeps a readable, seekable stream
open even when opening fails or is cancelled. By default the reader owns the stream.
The reader forwards the token to `Stream.ReadAsync` and checks it while indexing, inflating and
scanning records. Cancellation throws `OperationCanceledException`. A cancelled range read can
be retried on the same file. How quickly pending I/O stops depends on the stream implementation.
Opening the file handle, seeking and decoding values are synchronous operations.

## Choosing a result type

| Need | Method | Result for an invalid sample |
| --- | --- | --- |
| Physical numeric values for a plot | `ReadDoubles` or `ReadDoublesAsync` | `double.NaN` |
| Distinguish invalidity from a valid floating-point NaN | `EnumerateDoubles` | `Mdf4Sample.IsInvalid` is true |
| Exact integer bits before scaling | `ReadRawValues` | `null` |
| Text labels, mixed conversions, arrays or complex values | `ReadValues` | `null` for an invalid scalar |

A generic `Read<T>` would need to specify which representation it reads. For example, a CAN FD
length field can store the integer 9 and convert it to 12 bytes. A text conversion can also
return a label for one input and a number for another. Choosing `T` alone leaves both the
conversion and the invalid-value policy ambiguous.

For an unsigned counter, read the raw `ulong` directly. Going through `double` can lose
precision above 2⁵³. Keep null entries so samples stay aligned with their timestamps.

```csharp
ulong?[] counters = counter.ReadRawValues(first, 1_000)
    .Select(raw => (ulong?)raw)
    .ToArray();
```

A future typed raw reader could avoid boxing for large integer arrays. It would need a
validity mask, an explicit rule for incompatible types and benchmarks against this range read.

## Terminal viewer

The [sample viewer](https://github.com/dborgards/Mdf4Net/tree/main/tools/Mdf4Net.Viewer)
runs in a .NET 10 terminal. From the repository root, list the numeric channels and then
open a channel by the number in the first column. The optional final argument is a master
value, usually seconds.

```sh
dotnet run -c Release --project tools/Mdf4Net.Viewer -- tests/Mdf4Net.Tests/Fixtures/asammdf/asammdf_numeric_c2.mf4
dotnet run -c Release --project tools/Mdf4Net.Viewer -- tests/Mdf4Net.Tests/Fixtures/asammdf/asammdf_numeric_c2.mf4 1 0.1
```

Enter `n` or `p` to page through records, `+` or `-` to zoom, a number to jump to a
master value, or `q` to exit. The plot groups records by index. Each column spans the
minimum and maximum finite values in its bin. Gaps in sample times therefore have no
effect on horizontal spacing. Ctrl+C cancels a pending read.
