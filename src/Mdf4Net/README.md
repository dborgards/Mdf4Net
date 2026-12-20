# Mdf4Net

Read **record-oriented MDF 4.00, 4.10 and 4.20** and **column-oriented MDF 4.20** measurement files.
Write record-oriented MDF 4.10 or 4.20, or opt into column-oriented storage with MDF 4.20.
Targets `netstandard2.0` and `net10.0` with no native dependencies.

- **Writer:** sorted and unsorted data groups, DT/DL blocks, DZ compression (deflate or transposed deflate),
  variable-length strings and byte arrays (VLSD), conversions, sources, MDF 4.10 or 4.20.
- **Reader:** sorted and unsorted data groups, DT/DL/DZ/HL, SD and VLSD channel groups,
  invalidation bits, bit fields in both byte orders, conversions (linear, rational, tables,
  value/range to text, text to value), compositions, unfinalized files.
- **MDF 4.20 columns:** read and write `LD`/`DV`/`DI` data with separate invalidation bytes and shared master groups.
- **CAN bus logging:** `CAN_DataFrame` groups for CAN and CAN FD as asammdf, CANape and CANoe
  expect them. Additional bus events cover CAN, LIN and Ethernet, with readers for FlexRay and MOST.
- **Structured signals:** fixed arrays with axes, channel hierarchies, default X links, typed XML comments,
  event parents and attachments, and sample reductions for numeric time series.
- **Hardened reader:** malformed files raise `Mdf4FormatException`; allocation is bounded by
  `Mdf4ReaderOptions`.

## Write

```csharp
using Mdf4Net;

using var writer = Mdf4Writer.Create("drive.mf4", new Mdf4WriterOptions
{
    Compression = Mdf4Compression.TransposedDeflate,
});

var engine = new Mdf4ChannelGroupDefinition("Engine");
engine.AddTime();
var rpm = engine.Add(new Mdf4ChannelDefinition("Rpm", Mdf4DataType.UnsignedIntegerLe, 16)
{
    Unit = "1/min",
    Conversion = Mdf4ConversionDefinition.Linear(factor: 0.25),
});
var temperature = engine.Add(Mdf4ChannelDefinition.Float32("CoolantTemp"));

Mdf4ChannelGroupWriter group = writer.AddChannelGroup(engine);
group.BeginRecord(0.010).SetPhysical(rpm, 2400).Set(temperature, 87.5).Commit();
```

## Read

```csharp
using var file = Mdf4File.Open("drive.mf4");
Mdf4Channel rpm = file.FindChannel("Rpm")!;
double[] time = rpm.ChannelGroup.ReadTimestamps();
double[] values = rpm.ReadDoubles();   // physical values, NaN where invalid
ushort?[] raw = rpm.ReadRawValues<ushort>();   // 9600 before scaling, null where invalid
```

For a cancellable window, use `await rpm.ReadRawValuesAsync<ushort>(start, count, token)`.
The numeric type must match the field's signedness and cover its full width.

## CAN bus logging

```csharp
using Mdf4Net.BusLogging;

CanDataFrameWriter can = writer.AddCanDataFrameGroup(new CanBusLoggingOptions { NetworkName = "CAN1" });
can.Write(0.0012, 0x181, pdoPayload);
can.Write(0.0015, 0x18FF0102, fdPayload, CanFrameFlags.Extended | CanFrameFlags.FlexibleDataRate);

IReadOnlyList<CanDataFrame> frames = Mdf4File.Open("can.mf4").ReadCanDataFrames();
```

See the [format coverage and interoperability tests](https://github.com/dborgards/Mdf4Net)
and [compare .NET readers](https://www.mdf4.net/reader-comparison/) on the same measurement files.
