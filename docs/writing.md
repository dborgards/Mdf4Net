---
title: Writing signals
description: Record signals with Mdf4Writer: invalid samples and channel groups with different sampling rates.
---

# Writing signals

The basic write example, with a time master, a linear conversion and a value-to-text conversion, is in
[Getting started](getting-started.md#write-signals). This page covers what to do when a sample is missing and
how to record signals that are not sampled together.

## Mark invalid samples

Set `CanBeInvalid` on a channel that can miss a value. `SetInvalid` sets the invalidation bit;
a later `Set` on the same record clears it.

```csharp
using Mdf4Net;

using var writer = Mdf4Writer.Create("sensor.mf4");
var sensors = new Mdf4ChannelGroupDefinition("Sensors");
sensors.AddTime();
var pressure = sensors.Add(new Mdf4ChannelDefinition("Pressure", Mdf4DataType.FloatLe, 32)
{
    CanBeInvalid = true,
});
Mdf4ChannelGroupWriter group = writer.AddChannelGroup(sensors);
group.BeginRecord(0.010).Set(pressure, 2.0).Commit();
group.BeginRecord(0.020).SetInvalid(pressure).Commit();
```

`ReadDoubles()` returns `NaN` where a sample is invalid.

## Record signals at different rates

Put signals sampled at different times in separate channel groups and give each group its own
time master. You can call `AddChannelGroup` until the first call to `Complete()` or `Dispose()`.

```csharp
using Mdf4Net;

using var writer = Mdf4Writer.Create("rates.mf4");

var fast = new Mdf4ChannelGroupDefinition("Engine");
fast.AddTime();
var rpm = fast.Add(Mdf4ChannelDefinition.UInt16("Rpm"));
var engine = writer.AddChannelGroup(fast);

var slow = new Mdf4ChannelGroupDefinition("Temperatures");
slow.AddTime();
var coolant = slow.Add(Mdf4ChannelDefinition.Float32("CoolantTemp"));
var temperatures = writer.AddChannelGroup(slow);

for (int tick = 0; tick < 100; tick++)
{
    double time = tick * 0.01;
    engine.BeginRecord(time).Set(rpm, 2400L).Commit();
    if (tick % 10 == 0)
    {
        temperatures.BeginRecord(time).Set(coolant, 87.5).Commit();
    }
}

writer.Flush();
```

The engine group has one record every 10 ms and the temperature group has one every 100 ms.
Each group buffers records and writes data blocks as its buffer fills. `Flush()` writes the
remaining buffered records and flushes the stream. At that point the file contains its metadata
and every committed record. A reader that supports unfinalized MDF can reopen it while the writer
is active or after an interruption that prevents finalization. At that stage the identification
says `UnFinMF`. Mdf4Net reads such files, and `Mdf4Finalizer.Finalize(path)` turns an interrupted
recording into a finalized file.
`Complete()` writes any remaining data, updates cycle counts and sets the identification to `MDF`.
When the example exits its scope normally, `using var` calls `Dispose()` and the file is finalized.
`Dispose()` also calls `Complete()` when you pass `leaveOpen: true`. That option keeps the supplied
stream open after completion.
