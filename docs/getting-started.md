---
title: Getting started
description: Install Mdf4Net, write a first MDF 4 file and read it back.
---

# Getting started

Read **record-oriented MDF 4.00, 4.10 and 4.20** and **column-oriented MDF 4.20** measurement files
in pure C#. Write record-oriented MDF 4.10 or 4.20, or opt into column-oriented storage with
MDF 4.20. See [format coverage](format-coverage.md) for the supported features. The strong-named
package targets `netstandard2.0` and `net10.0` and has no native dependencies.

MDF is the standard file format for measurement data in automotive and industrial engineering:
signal recordings from ECUs, data loggers and test benches, and raw bus traffic (CAN, CAN FD, LIN,
…) for later decoding. Mdf4Net exchanges files in supported layouts with tools such as asammdf,
CANape, CANoe and MATLAB.

## Install

```bash
dotnet add package Mdf4Net
```

The package is strong-named, targets `netstandard2.0` and `net10.0` and has no native dependencies.

## Write signals

```csharp
using Mdf4Net;

using var writer = Mdf4Writer.Create("drive.mf4", new Mdf4WriterOptions
{
    Compression = Mdf4Compression.TransposedDeflate,   // DZ blocks
    Comment = "Test drive 42",
});

var engine = new Mdf4ChannelGroupDefinition("Engine");
engine.AddTime();                                       // master channel "t", seconds
var rpm = engine.Add(new Mdf4ChannelDefinition("Rpm", Mdf4DataType.UnsignedIntegerLe, 16)
{
    Unit = "1/min",
    Conversion = Mdf4ConversionDefinition.Linear(factor: 0.25),
});
var coolant = engine.Add(Mdf4ChannelDefinition.Float32("CoolantTemp"));
var state = engine.Add(new Mdf4ChannelDefinition("State", Mdf4DataType.UnsignedIntegerLe, 8)
{
    Conversion = Mdf4ConversionDefinition.ValueToText(
        new Dictionary<double, string> { [0] = "Off", [1] = "Idle", [2] = "Run" }),
});

Mdf4ChannelGroupWriter group = writer.AddChannelGroup(engine);
group.BeginRecord(0.010)
    .SetPhysical(rpm, 2400)       // inverts the linear conversion: raw 9600
    .Set(coolant, 87.5)
    .Set(state, 2L)
    .Commit();
```

## Read it back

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

See [Reading signals](reading.md) for ranges, time lookups and variable-length channels.

## Where to go next

- [Writing signals](writing.md): invalid samples and signals recorded at different rates
- [Recording lifecycle](recording-lifecycle.md): reading a file while it is written, and repairing an interrupted one
- [Reading signals](reading.md)
- [Events and attachments](events-attachments.md)
- [Bus logging](bus-logging.md) for CAN and CAN FD
- [Column-oriented storage](column-storage.md) (MDF 4.20)
- [Format coverage](format-coverage.md): what is supported and what is not
- [API reference](api/index.md)
