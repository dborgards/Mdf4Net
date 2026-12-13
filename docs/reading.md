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
