---
title: Bus logging (CAN / CAN FD)
description: Log CAN and CAN FD data frames in the ASAM bus logging layout and read them back.
---

# Bus logging

## CAN and CAN FD data frames

```csharp
using Mdf4Net.BusLogging;

CanDataFrameWriter can = writer.AddCanDataFrameGroup(new CanBusLoggingOptions { NetworkName = "CAN1" });
can.Write(0.0012, 0x181, pdoBytes);                                   // classic CAN
can.Write(0.0015, 0x18FF0102, fdBytes, CanFrameFlags.Extended | CanFrameFlags.FlexibleDataRate);

IReadOnlyList<CanDataFrame> frames = Mdf4File.Open("can.mf4").ReadCanDataFrames();
```

The group follows the ASAM bus logging layout (`CAN_DataFrame` with `ID`, `IDE`, `DLC`,
`DataLength`, `DataBytes`, `BusChannel`, `Dir`, `EDL`, `BRS`, `ESI`). The interop job checks that
asammdf's `extract_bus_logging` decodes such a file against a DBC; tools that follow the same ASAM
convention read it the same way.

## Additional bus events

| Bus | Event structures | Access |
| --- | --- | --- |
| CAN | Remote, error, overload | Read and write |
| LIN | Frame, checksum, receive, transmission and sync errors, wake-up, spike, long dominant | Read and write |
| Ethernet | Frame, checksum, length and receive errors | Read and write |
| FlexRay | Frame, PDU, header, null frame, error frame, symbol | Read |
| MOST | Message, packet, Ethernet packet, signal state, max position, boundary, allocation table, system lock, shutdown | Read |

```csharp
var lin = writer.AddBusEventGroup(Mdf4BusEventType.LinFrame);
lin.Write(2.0, new Dictionary<string, ulong> { ["ID"] = 33, ["Checksum"] = 73 },
    new byte[] { 11, 12, 13 });
```

`file.ReadBusEvents()` enumerates these events in group order. Each event exposes
`Type`, `Timestamp`, raw `Fields` by short member name, and `Data` cropped to its
recorded length. The reader matches the bus-event flag and known structure names.
Use `ReadCanDataFrames()` separately for CAN and CAN FD data frames.
