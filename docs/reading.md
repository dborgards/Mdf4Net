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

Pass a cancellation token through opening, time lookup and window reads. For example, a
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
| Raw numeric samples in a typed array | `ReadRawValues<T>` or `ReadRawValuesAsync<T>` | `null` |
| Raw samples of any supported type | `ReadRawValues` | `null` |
| Text labels, mixed conversions, arrays or complex values | `ReadValues` | `null` for an invalid scalar |

## Typed raw values

Use `ReadRawValues<T>` to read numeric samples before scaling or text conversion.
For example, a CAN FD channel can store the code 9 for a payload of 12 bytes.
On that record, `length.ReadRawValues<byte>()` returns the code and
`length.ReadDoubles()` returns the byte count.

An unsigned 64-bit counter can exceed the exact integer range of `double` above 2⁵³.
Read it directly as `ulong` to preserve every bit. Each element of the returned
`T?[]` carries its own validity flag. A missing sample stays at its record index,
and a valid floating-point NaN still has `HasValue == true`.

```csharp
ulong?[] all = counter.ReadRawValues<ulong>();
ulong?[] window = counter.ReadRawValues<ulong>(first, 1_000);
ulong?[] next = await counter.ReadRawValuesAsync<ulong>(first + window.Length, 1_000, token);
```

Choose a type in the matching row that is at least as wide as the declared field.

| Raw scalar | Accepted types |
| --- | --- |
| Unsigned integer | `byte`, `ushort`, `uint`, `ulong` |
| Signed integer | `sbyte`, `short`, `int`, `long` |
| Floating point | `float` for 16 or 32 bits, `double` for 16, 32 or 64 bits |
| Virtual master or data | `ulong` for the zero-based record index |

A signed 12-bit field fits in `short`, `int` or `long`. Incompatible types and
non-scalar or non-numeric channels raise `InvalidOperationException` even for an
empty window. Range reads stop at the end of the channel. The
[reader benchmarks](benchmarks.md) compare allocations with the equivalent
object-array and LINQ approach.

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
