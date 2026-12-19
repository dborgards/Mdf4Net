using System;
using System.Collections.Generic;

namespace Mdf4Net;

/// <summary>What happened at an event.</summary>
public enum Mdf4EventType : byte
{
    /// <summary>A recording period.</summary>
    Recording = 0,
    /// <summary>The recording was interrupted.</summary>
    RecordingInterrupt = 1,
    /// <summary>Acquisition was interrupted.</summary>
    AcquisitionInterrupt = 2,
    /// <summary>A trigger started the recording.</summary>
    StartRecordingTrigger = 3,
    /// <summary>A trigger stopped the recording.</summary>
    StopRecordingTrigger = 4,
    /// <summary>A trigger fired during the recording.</summary>
    Trigger = 5,
    /// <summary>A bookmark or annotation.</summary>
    Marker = 6,
}

/// <summary>What caused an event.</summary>
public enum Mdf4EventCause : byte
{
    /// <summary>Another or an unspecified cause.</summary>
    Other = 0,
    /// <summary>An error.</summary>
    Error = 1,
    /// <summary>A tool.</summary>
    Tool = 2,
    /// <summary>A script.</summary>
    Script = 3,
    /// <summary>A user action.</summary>
    User = 4,
}

/// <summary>How the event relates to a time range.</summary>
public enum Mdf4EventRange : byte
{
    /// <summary>An instant.</summary>
    Point = 0,
    /// <summary>The beginning of a range.</summary>
    Begin = 1,
    /// <summary>The end of a range.</summary>
    End = 2,
}

/// <summary>Defines an event synchronized to the recording time.</summary>
public sealed class Mdf4EventDefinition
{
    /// <summary>Creates an event at <paramref name="time"/> seconds relative to the recording start.</summary>
    public Mdf4EventDefinition(Mdf4EventType type, double time)
    {
        Type = type;
        Time = time;
    }

    /// <summary>What happened.</summary>
    public Mdf4EventType Type { get; }
    /// <summary>Seconds relative to the recording start.</summary>
    public double Time { get; }
    /// <summary>The event name, if any.</summary>
    public string? Name { get; init; }
    /// <summary>The event comment, if any.</summary>
    public string? Comment { get; init; }
    /// <summary>Structured MD comment. Takes precedence over plain text.</summary>
    public Mdf4EventComment? Metadata { get; init; }
    /// <summary>What caused the event.</summary>
    public Mdf4EventCause Cause { get; init; }
    /// <summary>Whether this is a point or a range endpoint.</summary>
    public Mdf4EventRange Range { get; init; }
    /// <summary>The beginning returned by the same writer, required for an end event. The end uses the beginning's scope.</summary>
    public Mdf4Event? RangeBegin { get; init; }
    /// <summary>An earlier event of this writer whose scope is inherited if none is given.</summary>
    public Mdf4Event? Parent { get; init; }
    /// <summary>Attachments already registered with this writer.</summary>
    public IReadOnlyList<Mdf4AttachmentDefinition> Attachments { get; init; } = Array.Empty<Mdf4AttachmentDefinition>();
    /// <summary>Groups the event applies to. Leave both scope lists empty for a file-wide event.</summary>
    public IReadOnlyList<Mdf4ChannelGroupWriter> ChannelGroups { get; init; } = Array.Empty<Mdf4ChannelGroupWriter>();
    /// <summary>Channels the event applies to, using definitions already added to the writer.</summary>
    public IReadOnlyList<Mdf4ChannelDefinition> Channels { get; init; } = Array.Empty<Mdf4ChannelDefinition>();
}

/// <summary>A channel group or channel referenced by an event.</summary>
public sealed class Mdf4EventScope
{
    internal Mdf4EventScope(string? groupName, string? channelName, Mdf4ChannelGroup? group = null, Mdf4Channel? channel = null)
    {
        ChannelGroupName = groupName;
        ChannelName = channelName;
        ChannelGroup = group;
        Channel = channel;
    }

    /// <summary>Acquisition name of the referenced channel group, if named.</summary>
    public string? ChannelGroupName { get; }
    /// <summary>Name of the referenced channel, if the scope refers to a channel.</summary>
    public string? ChannelName { get; }
    /// <summary>The referenced group when the event was read from a file.</summary>
    public Mdf4ChannelGroup? ChannelGroup { get; }
    /// <summary>The referenced channel when the event was read from a file.</summary>
    public Mdf4Channel? Channel { get; }
}

/// <summary>An event in an MDF recording.</summary>
public sealed class Mdf4Event
{
    internal Mdf4Event(Mdf4EventType type, Mdf4SyncType syncType, double value, Mdf4EventCause cause, Mdf4EventRange range, string? name, string? comment, List<Mdf4EventScope> scope)
    {
        Type = type;
        SyncType = syncType;
        SyncValue = value;
        Cause = cause;
        Range = range;
        Name = name;
        Comment = comment;
        Scope = scope.AsReadOnly();
    }

    /// <summary>Event type. A file can contain values outside the named enumeration.</summary>
    public Mdf4EventType Type { get; }
    /// <summary>Synchronization type. A file can contain values outside the named enumeration.</summary>
    public Mdf4SyncType SyncType { get; }
    /// <summary>The synchronization value in units determined by <see cref="SyncType"/>.</summary>
    public double SyncValue { get; }
    /// <summary>Seconds relative to the recording start, when synchronized to time.</summary>
    public double? Time => SyncType == Mdf4SyncType.Time ? SyncValue : null;
    /// <summary>What caused the event.</summary>
    public Mdf4EventCause Cause { get; }
    /// <summary>Whether this is a point or a range endpoint.</summary>
    public Mdf4EventRange Range { get; }
    /// <summary>The associated start for an end event.</summary>
    public Mdf4Event? RangeBegin { get; internal set; }
    /// <summary>The associated end for a start event, once available.</summary>
    public Mdf4Event? RangeEnd { get; internal set; }
    /// <summary>The parent event, independent of any range link.</summary>
    public Mdf4Event? Parent { get; internal set; }
    /// <summary>Referenced file attachments, resolved when reading the file.</summary>
    public IReadOnlyList<Mdf4Attachment> Attachments { get; internal set; } = Array.Empty<Mdf4Attachment>();
    /// <summary>The event name, if any.</summary>
    public string? Name { get; }
    /// <summary>The event comment, if any.</summary>
    public string? Comment { get; }
    /// <summary>Structured comment, if the file carries a recognized MD block.</summary>
    public Mdf4EventComment? Metadata { get; internal set; }
    /// <summary>Groups and channels referenced by this event. Empty means the whole file.</summary>
    public IReadOnlyList<Mdf4EventScope> Scope { get; internal set; }

    /// <summary>Source event structure for a signal event.</summary>
    public Mdf4Channel? Signal { get; internal set; }
    /// <summary>Raw event structure fields, by member name.</summary>
    public IReadOnlyDictionary<string, object?> Fields { get; internal set; } = new Dictionary<string, object?>();

    internal long Offset { get; set; }
}
