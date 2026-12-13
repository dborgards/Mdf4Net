---
title: Bus logging (CAN / CAN FD)
description: Log CAN and CAN FD data frames in the ASAM bus logging layout and read them back.
---

# Bus logging (CAN / CAN FD)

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
