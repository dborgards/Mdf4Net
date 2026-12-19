using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Mdf4Net.Internal;

namespace Mdf4Net;

/// <summary>
/// Writes an MDF 4.x file. By default each group has its own sorted data group, records are
/// buffered per group and written in blocks as they fill, so recordings of any length can be
/// written with bounded memory.
/// </summary>
/// <remarks>
/// <para>
/// A successful <see cref="Flush"/> leaves a readable unfinalized file containing the committed
/// records. <see cref="Complete"/> or <see cref="Dispose"/> updates its cycle counts and changes
/// the identification from <c>UnFinMF</c> to <c>MDF</c>.
/// </para>
/// <para>Not thread-safe: use a writer and its groups from one thread at a time.</para>
/// </remarks>
public sealed partial class Mdf4Writer : IDisposable
{
    private const int HeaderBlockLength = BlockReader.HeaderSize + (6 * 8) + 32;
    private const string MdfNamespace = "http://www.asam.net/mdf/v4";
    internal const ushort StaleCycleCounters = 0x0001;
    internal const ushort StaleDataBlockLength = 0x0004;
    internal const ushort StaleDataList = 0x0010;
    internal const ushort StaleSignalLengths = 0x0020;
    private ushort _counterFlags = StaleCycleCounters;
    internal const byte PendingLinkMarker = 1;

    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly Mdf4WriterOptions _options;
    private readonly List<Mdf4ChannelGroupWriter> _groups = new();
    private readonly Dictionary<Mdf4ChannelDefinition, (ChannelLayout Layout, Mdf4ChannelGroupWriter Group)> _eventChannels = new();
    private readonly HashSet<Mdf4ChannelDefinition> _ambiguousEventChannels = new();
    private readonly Dictionary<Mdf4AttachmentDefinition, long> _attachmentOffsets = new();
    private readonly Dictionary<Mdf4Event, long> _eventNanoseconds = new();
    private readonly DateTimeOffset _startTime;
    private readonly DateTimeOffset _createdAt;
    private long _end;
    private long _nextDataGroupLink = BlockReader.IdentificationSize + BlockReader.HeaderSize;
    private long _nextEventLink = LinkPosition(BlockReader.IdentificationSize, 4);
    private long _nextAttachmentLink = LinkPosition(BlockReader.IdentificationSize, 3);
    private long _pendingLinkReset;
    private bool _checkpointed = true;
    private FileStream? _durableCheckpointStream;
    private bool _appendFailed;
    private bool _finalizing;
    private bool _completed;
    private bool _disposed;

    private Mdf4Writer(Stream stream, Mdf4WriterOptions options, bool leaveOpen)
    {
        _stream = stream;
        _options = options;
        _leaveOpen = leaveOpen;
        _createdAt = DateTimeOffset.UtcNow;
        _startTime = options.StartTime ?? _createdAt;

        _stream.Position = 0;
        _stream.SetLength(0);
        byte[] id = Identification();
        _stream.Write(id, 0, id.Length);

        _end = MetadataBuilder.Align(BlockReader.IdentificationSize + HeaderBlockLength);
        WriteHeader();
    }

    /// <summary>The channel groups added so far.</summary>
    public IReadOnlyList<Mdf4ChannelGroupWriter> ChannelGroups => _groups;

    /// <summary>
    /// True once the file was finalized successfully. A <see cref="Complete"/> that failed (for
    /// example on an I/O error) leaves this false; calling <see cref="Complete"/> again retries.
    /// </summary>
    public bool IsCompleted => _completed;

    /// <summary>Creates (or overwrites) a file on disk.</summary>
    public static Mdf4Writer Create(string path, Mdf4WriterOptions? options = null)
    {
        options ??= new Mdf4WriterOptions();
        options.Validate();
        var stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 64 * 1024);
        try
        {
            return new Mdf4Writer(stream, options, leaveOpen: false);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>Writes to a stream that supports writing and seeking. Existing content is replaced.</summary>
    public static Mdf4Writer Create(Stream stream, Mdf4WriterOptions? options = null, bool leaveOpen = false)
    {
        if (stream is null)
        {
            throw new ArgumentNullException(nameof(stream));
        }

        if (!stream.CanWrite || !stream.CanSeek)
        {
            throw new ArgumentException("The stream must be writable and seekable.", nameof(stream));
        }

        options ??= new Mdf4WriterOptions();
        options.Validate();
        return new Mdf4Writer(stream, options, leaveOpen);
    }

    /// <summary>
    /// Adds a channel group and returns the writer for its records. The definition is frozen.
    /// Groups can be added at any time before the file is completed.
    /// </summary>
    public Mdf4ChannelGroupWriter AddChannelGroup(Mdf4ChannelGroupDefinition definition)
    {
        ThrowIfCompleted();
        if (definition is null)
        {
            throw new ArgumentNullException(nameof(definition));
        }

        if (definition.IsFrozen)
        {
            throw new ArgumentException("This channel group definition was already added to a writer.", nameof(definition));
        }

        if (definition.Channels.Count == 0)
        {
            throw new ArgumentException("A channel group needs at least one channel.", nameof(definition));
        }

        if ((definition.Flags & ~(Mdf4ChannelGroupFlags.BusEvent | Mdf4ChannelGroupFlags.PlainBusEvent)) != 0)
        {
            throw new ArgumentException("Only the BusEvent and PlainBusEvent group flags can be written.", nameof(definition));
        }

        if (definition.ShareDataGroupWith is { } shared && (!_groups.Contains(shared) || shared.Owner == null))
            throw new ArgumentException("Shared data needs an existing record-ID group from this writer.", nameof(definition));
        int masters = 0;
        foreach (Mdf4ChannelDefinition channel in definition.Channels)
        {
            masters += channel.ChannelType == Mdf4ChannelType.Master ? 1 : 0;
        }

        if (masters > 1)
        {
            throw new ArgumentException("A channel group has at most one master channel.", nameof(definition));
        }

        if (definition.UseColumnStorage && _options.Version != Mdf4Version.V420)
        {
            throw new ArgumentException("Column storage requires MDF 4.20.", nameof(definition));
        }

        if (definition.RemoteMaster is Mdf4ChannelGroupWriter remote
            && (!definition.UseColumnStorage || masters != 0 || !_groups.Contains(remote) || remote.Master is null))
        {
            throw new ArgumentException("A remote master requires a column group without a local master and an existing master group in this writer.", nameof(definition));
        }

        // Frozen only once the layout was built: a definition that cannot be written stays
        // changeable, so the caller can correct it.
        var group = new Mdf4ChannelGroupWriter(this, definition, _options);
        ResetPendingLink();
        var metadata = new MetadataBuilder();
        PendingBlock channelGroup = ChannelGroupBlock(metadata, new Dictionary<Mdf4SourceDefinition, PendingBlock>(), group);
        var dgFields = new byte[8];
        var owner = group.Owner;
        uint lastId = owner?.LastId ?? 0;
        var lastGroup = channelGroup;
        if (owner != null)
        {
            dgFields[0] = 4;
            BinaryPrimitives.WriteUInt32LittleEndian(group.RecordId!, ++lastId);
            BinaryPrimitives.WriteUInt64LittleEndian(channelGroup.Data, lastId);
            foreach (var layout in group.VariableLengthLayouts)
            {
                if (!layout.Definition.UseVlsdGroup) continue;
                var fields = new byte[32];
                layout.VlsdId = ++lastId;
                BinaryPrimitives.WriteUInt64LittleEndian(fields, lastId);
                fields[16] = (byte)Mdf4ChannelGroupFlags.VariableLengthSignalData;
                var block = metadata.Add("##CG", new object?[6], fields);
                lastGroup.Links[0] = block;
                layout.ChannelBlock!.Links[5] = block;
                layout.VlsdBlock = block;
                lastGroup = block;
            }
        }
        PendingBlock? dataGroup = definition.ShareDataGroupWith == null
            ? metadata.Add("##DG", new object?[] { null, channelGroup, null, null }, dgFields) : null;
        LinkChannels(group, (object?)dataGroup ?? owner!.DataGroupOffset, channelGroup);
        if (lastGroup != channelGroup) _counterFlags |= StaleSignalLengths;
        _appendFailed = true;
        long end = metadata.WriteAll(_stream, _end);
        if (dataGroup != null)
        {
            PublishLink(_nextDataGroupLink, dataGroup.Offset);
            _nextDataGroupLink = LinkPosition(dataGroup.Offset, 0);
            group.Records.NextLinkPosition = LinkPosition(dataGroup.Offset, 2);
        }
        else PublishLink(owner!.NextGroupLink, channelGroup.Offset);
        if (owner != null)
        {
            owner.LastId = lastId;
            owner.NextGroupLink = LinkPosition(lastGroup.Offset, 0);
        }
        _end = end;
        _appendFailed = false;
        group.RecordCountPosition = LinkPosition(channelGroup.Offset, channelGroup.Links.Length) + 8;
        group.DataGroupOffset = dataGroup?.Offset ?? owner!.DataGroupOffset;
        group.GroupBlockOffset = channelGroup.Offset;
        long[] cgLinks = MetadataBuilder.ResolveLinks(channelGroup.Links);
        group.AcquisitionLinks = (cgLinks[2], cgLinks[3], cgLinks[5]);
        foreach (ChannelLayout layout in ChannelLayout.Flatten(group.TopLevel))
        {
            layout.BlockOffset = layout.ChannelBlock!.Offset;
            layout.ChannelBlock = null;
            if (layout.VlsdBlock != null)
            {
                layout.VlsdCountPosition = LinkPosition(layout.VlsdBlock.Offset, 6) + 8;
                layout.VlsdBlock = null;
            }
            if (layout.SignalData is DataSink signalData)
            {
                signalData.NextLinkPosition = LinkPosition(layout.BlockOffset, 5);
            }

            // A definition can be reused in different groups. Channel-only scopes must identify
            // one concrete channel, so an ambiguous definition is rejected when it is used.
            if (_eventChannels.ContainsKey(layout.Definition))
            {
                _eventChannels.Remove(layout.Definition);
                _ambiguousEventChannels.Add(layout.Definition);
            }
            else if (!_ambiguousEventChannels.Contains(layout.Definition))
            {
                _eventChannels.Add(layout.Definition, (layout, group));
            }
        }

        definition.Freeze();
        _groups.Add(group);
        return group;
    }

    /// <summary>Adds an event before completion and returns a handle for linking a range end.</summary>
    public Mdf4Event AddEvent(Mdf4EventDefinition definition)
    {
        ThrowIfCompleted();
        if (definition is null)
        {
            throw new ArgumentNullException(nameof(definition));
        }

        const double Scale = 1_000_000_000;
        const double SyncFactor = 1 / Scale;
        double roundedNanoseconds = Math.Round(definition.Time * Scale);
        if (double.IsNaN(roundedNanoseconds) || roundedNanoseconds < long.MinValue || roundedNanoseconds >= 9223372036854775808.0)
        {
            throw new ArgumentOutOfRangeException(nameof(definition), "Event time must fit in signed nanoseconds.");
        }

        long nanoseconds = (long)roundedNanoseconds;
        Mdf4Event? begin = definition.RangeBegin;
        IReadOnlyList<Mdf4ChannelGroupWriter> groups = definition.ChannelGroups ?? throw new ArgumentException("Event channel groups cannot be null.", nameof(definition));
        IReadOnlyList<Mdf4ChannelDefinition> channels = definition.Channels ?? throw new ArgumentException("Event channels cannot be null.", nameof(definition));
        if ((definition.Type is Mdf4EventType.Trigger or Mdf4EventType.StartRecordingTrigger or Mdf4EventType.StopRecordingTrigger
            && definition.Range != Mdf4EventRange.Point) || (definition.Type == Mdf4EventType.Recording && definition.Range == Mdf4EventRange.Point))
        {
            throw new ArgumentException("The selected event type and range are incompatible.", nameof(definition));
        }

        if (definition.Range == Mdf4EventRange.End)
        {
            if (begin is null || !_eventNanoseconds.TryGetValue(begin, out long beginNanoseconds) || begin.Range != Mdf4EventRange.Begin || begin.RangeEnd is not null
                || begin.Type != definition.Type || beginNanoseconds > nanoseconds)
            {
                throw new ArgumentException("A range end needs an unpaired start of the same type from this writer at or before its time.", nameof(definition));
            }

            if (groups.Count != 0 || channels.Count != 0)
            {
                throw new ArgumentException("Set the scope on the range start.", nameof(definition));
            }
        }
        else if (begin is not null || definition.Range is not (Mdf4EventRange.Point or Mdf4EventRange.Begin))
        {
            throw new ArgumentException("Only a range end can reference a range start.", nameof(definition));
        }

        var metadata = new MetadataBuilder();
        if (definition.Parent is not null && !_eventNanoseconds.ContainsKey(definition.Parent))
        {
            throw new ArgumentException("Event parent belongs to another writer.", nameof(definition));
        }
        var links = new List<object?> { null, definition.Parent?.Offset, begin?.Offset, metadata.Text(definition.Name), metadata.Comment(definition.Comment, definition.Metadata) };
        var scope = new List<Mdf4EventScope>();
        foreach (Mdf4ChannelGroupWriter group in groups)
        {
            if (!_groups.Contains(group))
            {
                throw new ArgumentException("Event scope contains a group from another writer.", nameof(definition));
            }

            RequireTimeMaster(group, definition);
            links.Add(group.GroupBlockOffset);
            scope.Add(new Mdf4EventScope(group.StoredAcquisitionName, null));
        }

        foreach (Mdf4ChannelDefinition channel in channels)
        {
            if (channel is null || !_eventChannels.TryGetValue(channel, out var item))
            {
                throw new ArgumentException("Event scope must identify a channel present in exactly one group of this writer.", nameof(definition));
            }

            RequireTimeMaster(item.Group, definition);
            links.Add(item.Layout.BlockOffset);
            scope.Add(new Mdf4EventScope(item.Group.StoredAcquisitionName, channel.Name));
        }

        if (definition.Attachments is null || definition.Attachments.Count > ushort.MaxValue)
        {
            throw new ArgumentException("Invalid attachment list.", nameof(definition));
        }
        foreach (var attachment in definition.Attachments)
        {
            if (attachment is null || !_attachmentOffsets.TryGetValue(attachment, out long at) || at == 0)
            {
                throw new ArgumentException("Attachment must be registered exactly once with this writer.", nameof(definition));
            }
            links.Add(at);
        }
        var data = new byte[32];
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), (ushort)definition.Attachments.Count);
        data[0] = (byte)definition.Type;
        data[1] = (byte)Mdf4SyncType.Time;
        data[2] = (byte)definition.Range;
        data[3] = (byte)definition.Cause;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8, 4), (uint)scope.Count);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(16, 8), nanoseconds);
        WriteDouble(data, 24, SyncFactor);
        PendingBlock block = metadata.Add("##EV", links.ToArray(), data);
        ResetPendingLink();
        _appendFailed = true;
        long end = metadata.WriteAll(_stream, _end);
        PublishLink(_nextEventLink, block.Offset);
        _end = end;
        _appendFailed = false;
        _nextEventLink = LinkPosition(block.Offset, 0);

        var result = new Mdf4Event(definition.Type, Mdf4SyncType.Time, nanoseconds * SyncFactor, definition.Cause, definition.Range, definition.Name, definition.Comment, scope)
        {
            Offset = block.Offset,
            RangeBegin = begin,
            Parent = definition.Parent,
            Metadata = definition.Metadata,
        };
        if (scope.Count == 0 && result.Parent != null)
        {
            result.Scope = result.Parent.Scope;
        }
        if (begin is not null)
        {
            begin.RangeEnd = result;
            result.Scope = begin.Scope;
        }

        _eventNanoseconds.Add(result, nanoseconds);
        return result;
    }

    private static void RequireTimeMaster(Mdf4ChannelGroupWriter group, Mdf4EventDefinition definition)
    {
        if ((group.Master ?? group.Definition.RemoteMaster?.Master)?.SyncType != Mdf4SyncType.Time)
        {
            throw new ArgumentException($"Event scope group '{group.Definition.Name}' needs a time master.", nameof(definition));
        }
    }

    /// <summary>
    /// Makes every record committed before this call readable in the unfinalized file, even if
    /// the process ends before <see cref="Complete"/>. For a file stream, also flushes to disk.
    /// Calling this often produces small data blocks.
    /// </summary>
    public void Flush()
    {
        ThrowIfCompleted();
        ValidateRemoteMasterCounts();
        FlushBlocks();
        if (!_checkpointed)
        {
            // A crash during this Flush must still allow the old checkpoint to be read. Keep
            // the tail flags set until all payloads they describe have reached disk.
            PersistBeforeLinkChange();
        }

        // A failed flag write or stream flush can already have made the flags visible. Mark
        // the next publication dirty even when either operation throws.
        _checkpointed = true;
        WriteNumber(60, _counterFlags, 2);
        _stream.Position = _end;
        if (_stream is FileStream file)
        {
            file.Flush(flushToDisk: true);
            _durableCheckpointStream = file;
        }
        else
        {
            _stream.Flush();
        }

    }

    /// <summary>Adds an embedded attachment or an external path reference before completion.</summary>
    public void AddAttachment(Mdf4AttachmentDefinition definition)
    {
        ThrowIfCompleted();
        if (definition is null)
        {
            throw new ArgumentNullException(nameof(definition));
        }

        if (definition.Compress && definition.Content is null)
        {
            throw new ArgumentException("Compression requires embedded content.", nameof(definition));
        }

        var fields = new byte[Mdf4Attachment.FieldsSize];
        byte[] stored = Array.Empty<byte>();
        if (definition.Content is ReadOnlyMemory<byte> content)
        {
            byte[] original = content.ToArray();
            ushort flags = Mdf4Attachment.EmbeddedFlag | Mdf4Attachment.ChecksumFlag;
            stored = original;
            if (definition.Compress)
            {
                flags |= Mdf4Attachment.CompressedFlag;
                stored = Zlib.Compress(original, 0, original.Length);
            }

            using MD5 md5 = MD5.Create();
            md5.ComputeHash(original).CopyTo(fields, 8);
            BinaryPrimitives.WriteUInt16LittleEndian(fields, flags);
            BinaryPrimitives.WriteUInt64LittleEndian(fields.AsSpan(24, 8), (ulong)original.Length);
            BinaryPrimitives.WriteUInt64LittleEndian(fields.AsSpan(32, 8), (ulong)stored.Length);
        }

        ResetPendingLink();
        var meta = new MetadataBuilder();
        PendingBlock? name = meta.Text(definition.FileName);
        PendingBlock? mime = meta.Text(definition.MimeType);
        PendingBlock? comment = meta.Comment(definition.Comment, definition.Metadata);
        long start = _end;
        _appendFailed = true;
        try
        {
            _end = meta.WriteAll(_stream, start);
            long at = AppendBlock("##AT", MetadataBuilder.ResolveLinks(new object?[] { null, name, mime, comment }), fields, stored, stored.Length);
            PublishLink(_nextAttachmentLink, at);
            _nextAttachmentLink = LinkPosition(at, 0);
            _attachmentOffsets[definition] = _attachmentOffsets.ContainsKey(definition) ? 0 : at;
            _appendFailed = false;
        }
        catch
        {
            _end = start;
            throw;
        }
    }

    /// <summary>
    /// Finalizes the file: writes remaining data, updates cycle counts and sets the final identification.
    /// The writer cannot be used afterwards. Called by <see cref="Dispose"/> if not called before.
    /// </summary>
    public void Complete()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(Mdf4Writer));
        }

        if (_completed)
        {
            return;
        }

        ValidateRemoteMasterCounts();
        // From the first attempt on, no more records are accepted. The file only counts as
        // completed once the identification says MDF; if an attempt fails (an I/O error), it
        // can be repeated, and Dispose repeats it. Every step below can run again: data sinks
        // keep their state until a block is in the file, and metadata is rewritten in place.
        _finalizing = true;
        FlushBlocks();
        foreach (Mdf4ChannelGroupWriter group in _groups)
        {
            WriteNumber(group.RecordCountPosition, group.RecordCount, 8);
            foreach (var layout in group.VariableLengthLayouts)
            {
                if (layout.VlsdId == 0) continue;
                WriteNumber(layout.VlsdCountPosition, group.RecordCount, 8);
                WriteNumber(layout.VlsdCountPosition + 16, layout.VlsdBytes - 4 * group.RecordCount, 8);
            }
        }

        FileStream? file = _stream as FileStream;
        file?.Flush(flushToDisk: true);
        // Clear recovery flags only after the data and cycle counts are durable. Write the
        // signature last, so a partially written signature can still be read as unfinalized.
        WriteNumber(60, 0, 2);
        file?.Flush(flushToDisk: true);

        byte[] id = Encoding.ASCII.GetBytes("MDF     ");
        _stream.Position = 0;
        _stream.Write(id, 0, id.Length);
        _stream.Position = _end;
        if (file is null)
        {
            _stream.Flush();
        }
        else
        {
            file.Flush(flushToDisk: true);
        }

        _completed = true;
    }

    /// <summary>Completes the file (if not done yet) and closes the stream unless <c>leaveOpen</c>.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            Complete();
        }
        finally
        {
            _disposed = true;
            if (!_leaveOpen)
            {
                _stream.Dispose();
            }
        }
    }

    private void WriteHeader()
    {
        var meta = new MetadataBuilder();
        PendingBlock fileHistory = meta.Add("##FH", new object?[] { null, meta.Xml(_options.HistoryMetadata?.ToXml() ?? FileHistoryXml()) }, TimeFields(_createdAt, 16));
        PendingBlock? headerComment = _options.Metadata != null ? meta.Xml(_options.Metadata.ToXml()) : string.IsNullOrEmpty(_options.Comment)
            ? null
            : meta.Xml(new XElement(XName.Get("HDcomment", MdfNamespace), new XElement(XName.Get("TX", MdfNamespace), _options.Comment)).ToString(SaveOptions.DisableFormatting));
        _end = meta.WriteAll(_stream, _end);
        long[] links = MetadataBuilder.ResolveLinks(new object?[] { null, fileHistory, null, null, null, headerComment });
        byte[] header = MetadataBuilder.Serialize("##HD", links, TimeFields(_startTime, 32));
        _stream.Position = BlockReader.IdentificationSize;
        _stream.Write(header, 0, header.Length);
    }

    private void FlushBlocks()
    {
        ResetPendingLink();
        foreach (Mdf4ChannelGroupWriter group in _groups)
        {
            group.FlushSignalData();
            group.Records.FlushBlock();
        }
    }

    private void ValidateRemoteMasterCounts()
    {
        foreach (Mdf4ChannelGroupWriter group in _groups)
        {
            if (group.Definition.RemoteMaster is Mdf4ChannelGroupWriter master && group.RecordCount != master.RecordCount)
            {
                throw new InvalidOperationException($"Channel group '{group.Definition.Name}' has {group.RecordCount} records, its remote master has {master.RecordCount}.");
            }
        }
    }

    internal long AppendDataBlock(long previousLink, bool first, long logicalOffset, string id, byte[] prefix, byte[] data, int count)
    {
        ResetPendingLink();
        long start = _end;
        _appendFailed = true;
        try
        {
            if (first && id == "##DZ")
            {
                var header = new byte[8];
                header[2] = prefix[2];
                AppendBlock("##HL", new[] { _end + 40 }, Array.Empty<byte>(), header, header.Length);
            }

            // Write the list first so an interrupted payload still has a known owner. A DL
            // with one entry is small and can be linked without rewriting earlier lists.
            byte[] list = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(list.AsSpan(4, 4), 1);
            BinaryPrimitives.WriteInt64LittleEndian(list.AsSpan(8, 8), logicalOffset);
            const int ListLength = BlockReader.HeaderSize + (2 * 8) + 16;
            long dl = AppendBlock("##DL", new[] { 0L, _end + ListLength }, Array.Empty<byte>(), list, list.Length);
            PublishLink(previousLink, start, keepUntilPayloadWritten: true);
            AppendBlock(id, Array.Empty<long>(), prefix, data, count);
            _pendingLinkReset = 0;
            _appendFailed = false;
            return LinkPosition(dl, 0);
        }
        catch
        {
            _end = start;
            throw;
        }
    }

    internal long AppendColumnDataBlock(long previousLink, long sampleOffset, DataPayload values, DataPayload? invalidation)
    {
        ResetPendingLink();
        long start = _end;
        _appendFailed = true;
        try
        {
            // Both payloads and the list reach the stream before the previous link is published.
            // After a write failure the sink still owns the original records and can retry.
            long valueLink = AppendBlock(values.Id, Array.Empty<long>(), values.Prefix, values.Data, values.Count);
            var fields = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(fields.AsSpan(4, 4), 1);
            BinaryPrimitives.WriteInt64LittleEndian(fields.AsSpan(8, 8), sampleOffset);
            long[] links = { 0, valueLink };
            if (invalidation is DataPayload flags)
            {
                long invalidLink = AppendBlock(flags.Id, Array.Empty<long>(), flags.Prefix, flags.Data, flags.Count);
                fields[3] = ColumnData.HasInvalidationLinks;
                links = new[] { 0L, valueLink, invalidLink };
            }

            long list = AppendBlock("##LD", links, Array.Empty<byte>(), fields, fields.Length);
            PublishLink(previousLink, list);
            _appendFailed = false;
            return LinkPosition(list, 0);
        }
        catch
        {
            _end = start;
            throw;
        }
    }

    private void PublishLink(long position, long value, bool keepUntilPayloadWritten = false)
    {
        if (_checkpointed)
        {
            WriteNumber(60, _counterFlags | StaleDataBlockLength | StaleDataList, 2);
            _checkpointed = false;
        }

        PersistBeforeLinkChange();
        _pendingLinkReset = position;
        WriteLink(position, value);
        if (!keepUntilPayloadWritten)
        {
            _pendingLinkReset = 0;
        }
    }

    private void ResetPendingLink()
    {
        if (_pendingLinkReset != 0)
        {
            WriteLink(_pendingLinkReset, 0);
            PersistBeforeLinkChange();
            _pendingLinkReset = 0;
        }

        // An unsuccessful append may leave bytes beyond the last committed block.
        if (_appendFailed)
        {
            _stream.SetLength(_end);
            _appendFailed = false;
        }
    }

    private void PersistBeforeLinkChange()
    {
        // After a durable checkpoint, a power loss must not leave a link into an extension
        // that is still in the OS cache. Persist the target before touching the old chain.
        // Links to DL blocks may expose a partial leaf, which the unfinalized reader skips.
        _durableCheckpointStream?.Flush(flushToDisk: true);
    }

    internal static long LinkPosition(long block, int link) => block + BlockReader.HeaderSize + (link * 8L);

    private void WriteNumber(long position, long value, int size)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        _stream.Position = position;
        _stream.Write(bytes, 0, size);
    }

    private void WriteLink(long position, long offset)
    {
        // A valid MDF block starts on an eight-byte boundary. Reserve an unaligned low byte
        // while replacing the remaining bytes, then publish the complete link in one byte.
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, offset);
        _stream.Position = position;
        _stream.WriteByte(PendingLinkMarker);
        PersistBeforeLinkChange();
        _stream.Write(bytes, 1, 7);
        PersistBeforeLinkChange();
        _stream.Position = position;
        _stream.WriteByte(bytes[0]);
    }

    private long AppendBlock(string id, long[] links, byte[] prefix, byte[] data, int count)
    {
        long position = _end;
        long length = BlockReader.HeaderSize + (links.Length * 8L) + prefix.Length + count;
        var head = new byte[BlockReader.HeaderSize + (links.Length * 8)];
        MetadataBuilder.WriteHeader(head, id, length, links.Length);
        for (int i = 0; i < links.Length; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(head.AsSpan(BlockReader.HeaderSize + (i * 8), 8), links[i]);
        }

        _stream.Position = position;
        _stream.Write(head, 0, head.Length);
        _stream.Write(prefix, 0, prefix.Length);
        _stream.Write(data, 0, count);
        MetadataBuilder.WritePadding(_stream, position + length);
        _end = MetadataBuilder.Align(position + length);
        return position;
    }

    internal void ThrowIfCompleted()
    {
        if (_finalizing || _completed || _disposed)
        {
            throw new InvalidOperationException("The writer was completed; nothing more can be written.");
        }
    }

    private byte[] Identification()
    {
        var id = new byte[BlockReader.IdentificationSize];
        Encoding.ASCII.GetBytes("UnFinMF ", 0, 8, id, 0);
        string version = _options.Version == Mdf4Version.V420 ? "4.20    " : "4.10    ";
        Encoding.ASCII.GetBytes(version, 0, 8, id, 8);
        Encoding.ASCII.GetBytes(_options.ProgramId.PadRight(8), 0, 8, id, 16);
        BinaryPrimitives.WriteUInt16LittleEndian(id.AsSpan(28, 2), (ushort)_options.Version);
        BinaryPrimitives.WriteUInt16LittleEndian(id.AsSpan(60, 2), StaleCycleCounters);
        return id;
    }

    private static byte[] TimeFields(DateTimeOffset time, int size)
    {
        var data = new byte[size];
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(0, 8), Internal.Time.ToNanoseconds(time));
        if (time.Offset != TimeSpan.Zero)
        {
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(8, 2), (short)time.Offset.TotalMinutes);
            data[12] = 0x02; // the offsets are valid
        }

        return data;
    }

    private string FileHistoryXml()
    {
        XName Name(string local) => XName.Get(local, MdfNamespace);
        string version = _options.ToolVersion ?? LibraryVersion();
        var root = new XElement(
            Name("FHcomment"),
            new XElement(Name("TX"), _options.FileHistoryComment),
            new XElement(Name("tool_id"), _options.ToolId),
            new XElement(Name("tool_vendor"), _options.ToolVendor),
            new XElement(Name("tool_version"), version));
        if (!string.IsNullOrEmpty(_options.UserName))
        {
            root.Add(new XElement(Name("user_name"), _options.UserName));
        }

        return root.ToString(SaveOptions.DisableFormatting);
    }

    internal static string LibraryVersion()
    {
        string? informational = typeof(Mdf4Writer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrEmpty(informational))
        {
            return "0.0.0";
        }

        int plus = informational!.IndexOf('+');
        return plus < 0 ? informational : informational.Substring(0, plus);
    }

    private static PendingBlock ChannelGroupBlock(MetadataBuilder meta, Dictionary<Mdf4SourceDefinition, PendingBlock> sources, Mdf4ChannelGroupWriter group)
    {
        Mdf4ChannelGroupDefinition definition = group.Definition;
        PendingBlock? firstChannel = ChannelChain(meta, sources, group.TopLevel);

        var data = new byte[32];
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(8, 8), (ulong)group.RecordCount);
        Mdf4ChannelGroupFlags flags = definition.Flags;
        if (definition.RemoteMaster is not null)
        {
            flags |= Mdf4ChannelGroupFlags.RemoteMaster;
        }

        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(16, 2), (ushort)flags);
        var master = definition.RemoteMaster;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(18, 2), group.AcquisitionDefinition.PathSeparator ?? '\0');
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(24, 4), (uint)group.DataBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(28, 4), (uint)group.InvalidationBytes);

        var links = new List<object?>
        {
            null,
            firstChannel,
            master is null ? meta.Text(definition.Name) : master.AcquisitionLinks.Name,
            master is null ? Source(meta, sources, definition.Source) : master.AcquisitionLinks.Source,
            null,
            master is null ? meta.Comment(definition.Comment, definition.Metadata) : master.AcquisitionLinks.Comment,
        };
        if (master is not null)
        {
            links.Add(master.GroupBlockOffset);
        }

        return meta.Add("##CG", links.ToArray(), data);
    }

    private static PendingBlock? ChannelChain(MetadataBuilder meta, Dictionary<Mdf4SourceDefinition, PendingBlock> sources, IReadOnlyList<ChannelLayout> layouts)
    {
        PendingBlock? next = null;
        for (int i = layouts.Count - 1; i >= 0; i--)
        {
            next = ChannelBlock(meta, sources, layouts[i], next);
        }

        return next;
    }

    private static PendingBlock ChannelBlock(MetadataBuilder meta, Dictionary<Mdf4SourceDefinition, PendingBlock> sources, ChannelLayout layout, PendingBlock? next)
    {
        Mdf4ChannelDefinition channel = layout.Definition;
        PendingBlock? composition = channel.ChannelArray?.Build(meta, (layout.BitCount + 7) / 8) ?? ChannelChain(meta, sources, layout.Members);

        Mdf4ChannelFlags flags = channel.Flags & ~(Mdf4ChannelFlags.InvalidationBitValid | Mdf4ChannelFlags.DefaultX);
        if (channel.DefaultX != null) flags |= Mdf4ChannelFlags.DefaultX;
        if (layout.InvalidationBit >= 0)
        {
            flags |= Mdf4ChannelFlags.InvalidationBitValid;
        }
        if (channel.Precision is not null)
        {
            flags |= Mdf4ChannelFlags.PrecisionValid;
        }

        if (channel.MinimumValue is not null && channel.MaximumValue is not null)
        {
            flags |= Mdf4ChannelFlags.ValueRangeValid;
        }

        var data = new byte[72];
        data[0] = (byte)channel.ChannelType;
        data[1] = (byte)channel.SyncType;
        data[2] = (byte)channel.DataType;
        data[3] = (byte)layout.BitOffset;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), (uint)layout.ByteOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8, 4), (uint)layout.BitCount);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12, 4), (uint)flags);
        if (layout.InvalidationBit >= 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16, 4), (uint)layout.InvalidationBit);
        }

        data[20] = channel.Precision ?? 0;
        if ((flags & Mdf4ChannelFlags.ValueRangeValid) != 0)
        {
            WriteDouble(data, 24, channel.MinimumValue!.Value);
            WriteDouble(data, 32, channel.MaximumValue!.Value);
        }

        var links = new object?[channel.DefaultX == null ? 8 : 11];
        links[0] = next;
        links[1] = composition;
        links[2] = meta.Text(channel.Name);
        links[3] = Source(meta, sources, channel.Source);
        links[4] = Conversion(meta, channel.Conversion);
        links[6] = meta.Text(channel.Unit);
        links[7] = meta.Comment(channel.Comment, channel.Metadata);
        PendingBlock block = meta.Add("##CN", links, data);
        layout.ChannelBlock = block;
        return block;
    }

    private static PendingBlock? Conversion(MetadataBuilder meta, Mdf4ConversionDefinition? conversion)
    {
        if (conversion is null)
        {
            return null;
        }

        bool bitfield = conversion.Type == Mdf4ConversionType.BitfieldText;
        int valueCount = bitfield ? conversion.Bitfields.Length : conversion.Values.Length;
        int referenceCount = bitfield ? conversion.Bitfields.Length : conversion.Texts.Length;
        var links = new object?[4 + referenceCount];
        links[0] = meta.Text(conversion.Name);
        links[1] = meta.Text(conversion.Unit);
        links[2] = meta.Comment(conversion.Comment, conversion.Metadata);
        for (int i = 0; i < referenceCount; i++)
        {
            links[4 + i] = bitfield ? Conversion(meta, conversion.Bitfields[i].Table) : meta.ConversionText(conversion.Texts[i]);
        }

        var data = new byte[24 + (valueCount * 8)];
        data[0] = (byte)conversion.Type;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4, 2), checked((ushort)referenceCount));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6, 2), checked((ushort)valueCount));
        for (int i = 0; i < valueCount; i++)
        {
            int offset = 24 + (i * 8);
            if (bitfield)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(offset), conversion.Bitfields[i].Mask);
            }
            else
            {
                WriteDouble(data, offset, conversion.Values[i]);
            }
        }

        return meta.Add("##CC", links, data);
    }

    private static PendingBlock? Source(MetadataBuilder meta, Dictionary<Mdf4SourceDefinition, PendingBlock> sources, Mdf4SourceDefinition? source)
    {
        if (source is null)
        {
            return null;
        }

        if (sources.TryGetValue(source, out PendingBlock? existing))
        {
            return existing;
        }

        var data = new byte[8];
        data[0] = (byte)source.SourceType;
        data[1] = (byte)source.BusType;
        data[2] = (byte)(source.IsSimulated ? 1 : 0);
        PendingBlock block = meta.Add("##SI", new object?[] { meta.Text(source.Name), meta.Text(source.Path), meta.Comment(source.Comment, source.Metadata) }, data);
        sources[source] = block;
        return block;
    }

    private static void WriteDouble(byte[] data, int offset, double value)
        => BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(offset, 8), BitConverter.DoubleToInt64Bits(value));
}
