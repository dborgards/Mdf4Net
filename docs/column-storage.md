---
title: Column-oriented storage
description: Write column-oriented MDF 4.20 files with separate value and invalidation blocks.
---

# Column-oriented storage

Set `UseColumnStorage` on each group you want to store in `LD` lists with separate value and
invalidation blocks. Put each independently read signal in its own group and reference the group
that owns the master channel. Write one sample per group for each master sample.

```csharp
using var writer = Mdf4Writer.Create("columns.mf4", new Mdf4WriterOptions { Version = Mdf4Version.V420 });
var clock = new Mdf4ChannelGroupDefinition("Clock") { UseColumnStorage = true };
clock.AddTime();
Mdf4ChannelGroupWriter time = writer.AddChannelGroup(clock);

var engine = new Mdf4ChannelGroupDefinition("Engine speed") { UseColumnStorage = true, RemoteMaster = time };
Mdf4ChannelDefinition rpm = engine.Add(Mdf4ChannelDefinition.UInt16("rpm"));
Mdf4ChannelGroupWriter speed = writer.AddChannelGroup(engine);

time.BeginRecord(0.5).Commit();
speed.BeginRecord().Set(rpm, 1800L).Commit();
```
