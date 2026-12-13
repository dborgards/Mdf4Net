---
title: Events and attachments
description: Record time-synchronized events and attach files to an MDF 4 recording.
---

# Events and attachments

## Record events

Events are time-synchronized markers, triggers or interruptions. A range end must refer to a
start of the same type from the same writer. Leave the scope empty for a file-wide event.

```csharp
writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 1.25)
{
    Name = "Valve",
    Comment = "manual",
    Cause = Mdf4EventCause.User,
});
Mdf4Event begin = writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.RecordingInterrupt, 2)
{
    Range = Mdf4EventRange.Begin,
});
writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.RecordingInterrupt, 3)
{
    Range = Mdf4EventRange.End,
    RangeBegin = begin,
});
```

```csharp
foreach (Mdf4Event ev in file.Events)
{
    Console.WriteLine($"{ev.Type} at {ev.Time}: {ev.Name}");
}
```

## Attach files

An attachment can be embedded, optionally compressed, or stored as a path reference. Adding an
external reference does not open that path.

```csharp
byte[] notes = System.Text.Encoding.UTF8.GetBytes("Test bench settings");
byte[] payload = new byte[1024];
writer.AddAttachment(new Mdf4AttachmentDefinition("notes.txt", "text/plain", notes)
{
    Comment = "Parameters",
});
writer.AddAttachment(new Mdf4AttachmentDefinition("capture.bin", "application/octet-stream", payload)
{
    Compress = true,
});
writer.AddAttachment(new Mdf4AttachmentDefinition("device/configuration.ini", "text/plain"));
```

```csharp
foreach (Mdf4Attachment attachment in file.Attachments)
{
    if (attachment.IsEmbedded)
    {
        using Stream content = attachment.Open();
    }
}
```
