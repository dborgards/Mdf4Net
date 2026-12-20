using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mdf4Net.Internal;

namespace Mdf4Net;

/// <summary>
/// An MDF 4.x file opened for reading. Metadata (groups, channels, conversions, texts) is read
/// when the file is opened; sample data is read on demand from the channel and channel-group
/// methods, chunk by chunk, so files larger than memory can be processed.
/// </summary>
/// <remarks>
/// Asynchronous range reads and time searches may overlap. The reader serializes access to the
/// stream position. Finish all reads before disposing the file, using other synchronous APIs or
/// accessing the stream directly. Malformed input surfaces as <see cref="Mdf4FormatException"/>.
/// </remarks>
public sealed partial class Mdf4File : IDisposable
{
    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly List<Mdf4DataGroup> _dataGroups = new();
    private readonly List<Mdf4FileHistoryEntry> _fileHistory = new();
    private readonly List<Mdf4Event> _events = new();
    private readonly List<Mdf4Attachment> _attachments = new();
    private readonly Dictionary<long, Mdf4ChannelGroup> _channelGroupsByOffset = new();
    private bool _disposed;

    private Mdf4File(Stream stream, bool leaveOpen, BlockReader reader)
    {
        _stream = stream;
        _leaveOpen = leaveOpen;
        Reader = reader;
    }

    internal BlockReader Reader { get; }

    /// <summary>The version number from the identification block, e.g. <c>410</c> for MDF 4.10.</summary>
    public int Version { get; private set; }

    /// <summary>The version text from the identification block, e.g. <c>4.10</c>.</summary>
    public string VersionText { get; private set; } = string.Empty;

    /// <summary>The program identifier of the writing tool (up to eight characters).</summary>
    public string ProgramId { get; private set; } = string.Empty;

    /// <summary>
    /// False if the writer did not finish the file (identification <c>UnFinMF</c>). Cycle counts
    /// and data lengths of such a file are not trusted: records are read until the data ends.
    /// </summary>
    public bool IsFinalized { get; private set; }

    /// <summary>The standard unfinalized flags (<c>id_unfin_flags</c>); zero for a finalized file.</summary>
    public ushort UnfinalizedFlags { get; private set; }

    /// <summary>
    /// Start of the measurement. A UTC time stamp is returned in the time zone the file records
    /// (if any). A file that stores the local wall clock (<c>hd_time_flags</c> bit 0) without a
    /// time zone yields that wall-clock reading with a zero offset, since the zone is unknown.
    /// </summary>
    public DateTimeOffset StartTime { get; private set; }

    /// <summary>The header comment (the text of an <c>HDcomment</c> or a plain TX block).</summary>
    public string? Comment { get; private set; }
    /// <summary>Structured comment, if the file carries a recognized MD block.</summary>
    public Mdf4HeaderComment? Metadata { get; internal set; }

    /// <summary>The raw XML of the header comment, if it is an MD block.</summary>
    public string? CommentXml { get; private set; }

    /// <summary>The file history (FH blocks), oldest first.</summary>
    public IReadOnlyList<Mdf4FileHistoryEntry> FileHistory => _fileHistory;

    /// <summary>Classic events followed by event signal samples, materialized on first access.</summary>
    public IReadOnlyList<Mdf4Event> Events => _allEvents ??= _eventSignals.Count == 0 ? _events.AsReadOnly()
        : _events.Concat(EnumerateEventSignals()).ToList().AsReadOnly();

    private IReadOnlyList<Mdf4Event>? _allEvents;
    private readonly List<(Mdf4Channel Signal, Mdf4Event Template)> _eventSignals = new();
    /// <summary>Attachments in file order. Embedded content is loaded on demand.</summary>
    public IReadOnlyList<Mdf4Attachment> Attachments => _attachments.AsReadOnly();

    /// <summary>The data groups, in file order.</summary>
    public IReadOnlyList<Mdf4DataGroup> DataGroups => _dataGroups;

    /// <summary>Every channel group of every data group, in file order.</summary>
    public IEnumerable<Mdf4ChannelGroup> ChannelGroups => _dataGroups.SelectMany(dg => dg.ChannelGroups);

    /// <summary>Every channel, including composition members, in file order.</summary>
    public IEnumerable<Mdf4Channel> Channels => ChannelGroups.SelectMany(cg => cg.AllChannels);

    /// <summary>Opens a file from disk.</summary>
    /// <remarks>Unfinalized files can be opened while the writer is active.</remarks>
    public static Mdf4File Open(string path, Mdf4ReaderOptions? options = null)
    {
        return OpenPathAsync(default, path, options).Completed();
    }

    /// <summary>Asynchronously reads metadata from a file, including an active recording.</summary>
    public static Task<Mdf4File> OpenAsync(string path, Mdf4ReaderOptions? options = null, CancellationToken cancellationToken = default)
        => OpenPathAsync(new ReadMode(cancellationToken), path, options).AsTask();

    private static async ValueTask<Mdf4File> OpenPathAsync(ReadMode mode, string path, Mdf4ReaderOptions? options)
    {
        mode.Token.ThrowIfCancellationRequested();
        options ??= Mdf4ReaderOptions.Default;
        options.Validate();
        return await TryOpenPathAsync(mode, path, options, unfinalizedOnly: true).ConfigureAwait(false)
            ?? (await TryOpenPathAsync(mode, path, options, unfinalizedOnly: false).ConfigureAwait(false))!;
    }

    private static async ValueTask<Mdf4File?> TryOpenPathAsync(ReadMode mode, string path, Mdf4ReaderOptions options, bool unfinalizedOnly)
    {
        mode.Token.ThrowIfCancellationRequested();
        FileShare sharing = unfinalizedOnly ? FileShare.ReadWrite : FileShare.Read;
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, sharing, 64 * 1024,
            FileOptions.RandomAccess | (mode.Asynchronous ? FileOptions.Asynchronous : FileOptions.None));
        try
        {
            var reader = new BlockReader(stream, options);
            byte[] identification = await ReadIdentificationAsync(mode, reader).ConfigureAwait(false);
            if (!unfinalizedOnly || BlockReader.IsUnfinalizedIdentification(Encoding.ASCII.GetString(identification, 0, 8)))
            {
                // Use the same identification that determined the sharing mode. The writer may
                // complete while an unfinalized snapshot is being opened.
                return await LoadAsync(mode, stream, leaveOpen: false, reader, identification).ConfigureAwait(false);
            }
        }
        catch
        {
            stream.Dispose();
            throw;
        }

        // The probe found a finalized file. Release it before reopening with stricter sharing.
        using (stream)
        {
            return null;
        }
    }

    /// <summary>Opens a file from a readable, seekable stream.</summary>
    /// <param name="stream">The stream; it must support reading and seeking.</param>
    /// <param name="leaveOpen">True to leave the stream open when the file is disposed.</param>
    /// <param name="options">Allocation limits; <see cref="Mdf4ReaderOptions.Default"/> if null.</param>
    public static Mdf4File Open(Stream stream, bool leaveOpen = false, Mdf4ReaderOptions? options = null)
        => OpenStreamAsync(default, stream, leaveOpen, options).Completed();

    /// <summary>Asynchronously reads metadata from a readable, seekable stream.</summary>
    /// <remarks>Once accepted, the stream is disposed on failure or cancellation unless <paramref name="leaveOpen"/> is true.</remarks>
    public static Task<Mdf4File> OpenAsync(Stream stream, bool leaveOpen = false, Mdf4ReaderOptions? options = null, CancellationToken cancellationToken = default)
        => OpenStreamAsync(new ReadMode(cancellationToken), stream, leaveOpen, options).AsTask();

    private static async ValueTask<Mdf4File> OpenStreamAsync(ReadMode mode, Stream stream, bool leaveOpen, Mdf4ReaderOptions? options)
    {
        if (stream is null)
        {
            throw new ArgumentNullException(nameof(stream));
        }

        if (!stream.CanRead || !stream.CanSeek)
        {
            throw new ArgumentException("The stream must be readable and seekable.", nameof(stream));
        }

        options ??= Mdf4ReaderOptions.Default;
        options.Validate();
        try
        {
            mode.Token.ThrowIfCancellationRequested();
            return await LoadAsync(mode, stream, leaveOpen, new BlockReader(stream, options)).ConfigureAwait(false);
        }
        catch
        {
            if (!leaveOpen) stream.Dispose();
            throw;
        }
    }

    private static async ValueTask<Mdf4File> LoadAsync(ReadMode mode, Stream stream, bool leaveOpen, BlockReader reader, byte[]? identification = null)
    {
        var file = new Mdf4File(stream, leaveOpen, reader);
        byte[] id = identification ?? await ReadIdentificationAsync(mode, reader).ConfigureAwait(false);
        await file.LoadAsync(mode, id).ConfigureAwait(false);
        mode.Token.ThrowIfCancellationRequested();
        return file;
    }

    /// <summary>The first channel with this name, optionally restricted to a channel group name.</summary>
    public Mdf4Channel? FindChannel(string name, string? channelGroupName = null)
        => FindChannels(name, channelGroupName).FirstOrDefault();

    /// <summary>All channels with this name, optionally restricted to a channel group name.</summary>
    public IEnumerable<Mdf4Channel> FindChannels(string name, string? channelGroupName = null)
        => Channels.Where(c => c.Name == name && (channelGroupName is null || c.ChannelGroup.Name == channelGroupName));

    /// <summary>Closes the underlying stream unless it was opened with <c>leaveOpen</c>.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (!_leaveOpen)
        {
            _stream.Dispose();
        }
    }

    internal void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(Mdf4File));
        }
    }

    private static ValueTask<byte[]> ReadIdentificationAsync(ReadMode mode, BlockReader reader)
    {
        if (reader.FileLength < BlockReader.IdentificationSize + BlockReader.HeaderSize)
        {
            throw new Mdf4FormatException("The file is too short to be an MDF file.");
        }

        return reader.ReadBytesAsync(mode, 0, BlockReader.IdentificationSize);
    }

    private async ValueTask LoadAsync(ReadMode mode, byte[] id)
    {
        string fileId = Encoding.ASCII.GetString(id, 0, 8);
        if (fileId == "MDF     ")
        {
            IsFinalized = true;
        }
        else if (BlockReader.IsUnfinalizedIdentification(fileId))
        {
            IsFinalized = false;
        }
        else
        {
            throw new Mdf4FormatException("The file does not start with an MDF identification block.");
        }

        VersionText = Encoding.ASCII.GetString(id, 8, 8).TrimEnd(' ', '\0');
        ProgramId = Encoding.ASCII.GetString(id, 16, 8).TrimEnd(' ', '\0');
        Version = BinaryPrimitives.ReadUInt16LittleEndian(id.AsSpan(28, 2));
        UnfinalizedFlags = BinaryPrimitives.ReadUInt16LittleEndian(id.AsSpan(60, 2));
        Reader.IsUnfinalized = !IsFinalized;
        Reader.MayHaveIncompleteDataTail = MayHaveIncompleteDataTail;
        if (Version < 400 || Version >= 500)
        {
            throw new Mdf4FormatException($"MDF version {Version} is not supported; this library reads MDF 4.x.");
        }

        RawBlock hd = await Reader.ReadBlockAsync(mode, BlockReader.IdentificationSize, "##HD").ConfigureAwait(false);
        StartTime = Time.FromBlock(hd, 0);
        TextContent comment = await TextBlocks.ReadAsync(mode, Reader, hd.Link(5)).ConfigureAwait(false);
        Comment = comment.Text;
        CommentXml = comment.Xml;
        Metadata = comment.Metadata as Mdf4HeaderComment;

        var visited = new HashSet<long>();
        for (long offset = hd.Link(3); offset != 0;)
        {
            BlockReader.Visit(visited, offset, "AT");
            var attachment = await Mdf4Attachment.ReadAsync(mode, this, offset).ConfigureAwait(false);
            _attachments.Add(attachment);
            offset = attachment.Next;
        }

        for (long fh = hd.Link(1); fh != 0;)
        {
            BlockReader.Visit(visited, fh, "FH");
            RawBlock block = await Reader.ReadBlockAsync(mode, fh, "##FH").ConfigureAwait(false);
            _fileHistory.Add(new Mdf4FileHistoryEntry(Time.FromBlock(block, 0), await TextBlocks.ReadAsync(mode, Reader, block.Link(1)).ConfigureAwait(false)));
            fh = block.Link(0);
        }

        int index = 0;
        for (long dg = hd.Link(0); dg != 0;)
        {
            BlockReader.Visit(visited, dg, "DG");
            RawBlock block = await Reader.ReadBlockAsync(mode, dg, "##DG").ConfigureAwait(false);
            _dataGroups.Add(await Mdf4DataGroup.ReadAsync(mode, this, block, index++, visited).ConfigureAwait(false));
            dg = block.Link(0);
        }

        foreach (Mdf4ChannelGroup group in ChannelGroups)
        {
            mode.Token.ThrowIfCancellationRequested();
            _channelGroupsByOffset[group.Offset] = group;
        }

        foreach (Mdf4ChannelGroup group in ChannelGroups)
        {
            mode.Token.ThrowIfCancellationRequested();
            group.ResolveRemoteMaster();
        }

        var channels = Channels.ToDictionary(c => c.Offset);
        var arrays = new Dictionary<long, Mdf4ChannelArray>();
        foreach (var channel in channels.Values)
        {
            mode.Token.ThrowIfCancellationRequested();
            if (channel.ArrayLink != 0)
            {
                if (!arrays.TryGetValue(channel.ArrayLink, out var array))
                {
                    var block = await Reader.ReadBlockAsync(mode, channel.ArrayLink, "##CA").ConfigureAwait(false);
                    array = await Mdf4ChannelArray.ReadAsync(mode, Reader, block, channels).ConfigureAwait(false);
                    arrays.Add(channel.ArrayLink, array);
                }
                channel.ChannelArray = array;
                if (array.Storage != Mdf4ArrayStorage.Channel)
                    channel.ChannelGroup.DataGroup.RegisterArray(channel);
            }
            if (channel.DefaultXLinks is var (dg, cg, cn))
            {
                channel.DefaultX = ResolveChannel(channels, dg, cg, cn, channel.Offset);
            }
        }
        Hierarchies = await ReadHierarchyAsync(mode, hd.Link(2), visited, channels, 0).ConfigureAwait(false);
        await ReadEventsAsync(mode, hd.Link(4), visited, channels).ConfigureAwait(false);
    }

    private async ValueTask ReadEventsAsync(ReadMode mode, long first, HashSet<long> visited, Dictionary<long, Mdf4Channel> channels)
    {
        var signals = channels.Values.Where(c => (c.Flags & Mdf4ChannelFlags.EventSignal) != 0).ToArray();
        if (first == 0 && signals.Length == 0) return;
        var templates = new HashSet<long>(signals.Select(c => c.SignalDataLink));
        var files = _attachments.ToDictionary(a => a.Offset);
        var addresses = new Dictionary<long, Mdf4Event>();
        var ranges = new List<(Mdf4Event End, long Start)>();
        var parents = new Dictionary<Mdf4Event, long>();
        long next = first;
        using IEnumerator<long> pending = templates.GetEnumerator();
        while (next != 0 || pending.MoveNext())
        {
            long offset = next != 0 ? next : pending.Current;
            if (next == 0 && addresses.ContainsKey(offset)) continue;
            bool separateTemplate = next == 0;
            BlockReader.Visit(visited, offset, "EV");
            RawBlock block = await Reader.ReadBlockAsync(mode, offset, "##EV").ConfigureAwait(false);
            uint scopes = block.U32(8);
            ushort attachments = block.U16(12);
            const int FixedLinks = 5;
            if (FixedLinks + (long)scopes + attachments > block.Links.Length)
            {
                throw Mdf4FormatException.At(offset, "EV scope or attachment count exceeds its links");
            }

            var scope = new List<Mdf4EventScope>();
            for (int i = 0; i < scopes; i++)
            {
                long target = block.Link(FixedLinks + i);
                if (_channelGroupsByOffset.TryGetValue(target, out Mdf4ChannelGroup? group))
                {
                    scope.Add(new Mdf4EventScope(group.Name, null, group));
                }
                else if (channels.TryGetValue(target, out Mdf4Channel? channel))
                {
                    scope.Add(new Mdf4EventScope(channel.ChannelGroup.Name, channel.Name, channel.ChannelGroup, channel));
                }
                else
                {
                    throw Mdf4FormatException.At(offset, "EV scope does not reference a channel group or channel");
                }
            }

            double value = unchecked((long)block.U64(16)) * block.F64(24);
            var comment = await TextBlocks.ReadAsync(mode, Reader, block.Link(4)).ConfigureAwait(false);
            var item = new Mdf4Event((Mdf4EventType)block.U8(0), (Mdf4SyncType)block.U8(1), value, (Mdf4EventCause)block.U8(3),
                (Mdf4EventRange)block.U8(2), await TextBlocks.ReadTextAsync(mode, Reader, block.Link(3)).ConfigureAwait(false), comment.Text, scope)
            {
                Offset = offset,
                Metadata = comment.Metadata as Mdf4EventComment,
            };
            var references = new List<Mdf4Attachment>();
            for (int i = 0; i < attachments; i++)
            {
                long link = block.Link(FixedLinks + (int)scopes + i);
                references.Add(files.TryGetValue(link, out var file) ? file
                    : throw Mdf4FormatException.At(offset, "Invalid EV attachment link"));
            }
            item.Attachments = references.AsReadOnly();
            addresses.Add(offset, item);
            _events.Add(item);
            if (block.Link(2) != 0)
            {
                ranges.Add((item, block.Link(2)));
            }

            if (block.Link(1) != 0)
            {
                parents.Add(item, block.Link(1));
            }

            next = separateTemplate ? 0 : block.Link(0);
        }

        foreach (var range in ranges)
        {
            if (!addresses.TryGetValue(range.Start, out Mdf4Event? begin) || begin.Range != Mdf4EventRange.Begin
                || range.End.Range != Mdf4EventRange.End || begin.RangeEnd is not null)
            {
                throw Mdf4FormatException.At(range.End.Offset, "EV range does not reference an unpaired range start");
            }

            range.End.RangeBegin = begin;
            begin.RangeEnd = range.End;
        }

        foreach (var pair in parents)
        {
            pair.Key.Parent = addresses.TryGetValue(pair.Value, out var parent) ? parent
                : throw Mdf4FormatException.At(pair.Key.Offset, "EV parent does not refer to an event");
        }
        var resolved = new HashSet<Mdf4Event>();
        var path = new List<Mdf4Event>();
        var active = new HashSet<Mdf4Event>();
        // Parent cycles are invalid even when each event has its own explicit scope.
        foreach (var item in parents.Keys)
        {
            for (var current = item; current != null && !resolved.Contains(current); current = current.Parent)
            {
                if (!active.Add(current))
                    throw Mdf4FormatException.At(current.Offset, "EV parent references loop back on themselves");
            }
            resolved.UnionWith(active);
            active.Clear();
        }
        resolved.Clear();
        for (int index = 0; index < _events.Count; index++)
        {
            Mdf4Event current = _events[index];
            while (!resolved.Contains(current))
            {
                if (!active.Add(current))
                {
                    throw Mdf4FormatException.At(current.Offset, "EV scope references loop back on themselves");
                }

                path.Add(current);
                if (current.RangeBegin is Mdf4Event begin)
                {
                    current = begin;
                }
                else if (current.Scope.Count != 0 || current.Parent is null)
                {
                    break;
                }
                else
                {
                    current = current.Parent;
                }
            }

            foreach (Mdf4Event inherited in path)
            {
                inherited.Scope = current.Scope;
                resolved.Add(inherited);
            }

            path.Clear();
            active.Clear();
        }
        foreach (var signal in signals)
        {
            if (Version < 420 || (signal.ChannelGroup.Flags & Mdf4ChannelGroupFlags.EventSignal) == 0 ||
                signal.ChannelGroup.MasterChannel == null || signal.SignalDataLink == 0)
                throw Mdf4FormatException.At(signal.Offset, "Event signal requires an MDF 4.20 event group, master and EV template");
            _eventSignals.Add((signal, addresses[signal.SignalDataLink]));
        }
        if (templates.Count != 0) _events.RemoveAll(e => templates.Contains(e.Offset));
    }

    /// <summary>Streams event signals in group order, without materializing the event list.</summary>
    public IEnumerable<Mdf4Event> EnumerateEventSignals()
    {
        ThrowIfDisposed();
        foreach (var (signal, template) in _eventSignals)
        {
            var group = signal.ChannelGroup;
            var master = group.MasterChannel!;
            master.EnsureUsableAsMaster();
            signal.ValidateLayout();
            foreach (var member in signal.Children) member.ValidateLayout();
            long index = -1;
            foreach (var record in group.DataGroup.EnumerateRecords(group))
            {
                index++;
                if (master.IsInvalid(record.AsSpan()) || signal.IsInvalid(record.AsSpan())) continue;
                double raw = master.DecodeRawNumber(record.AsSpan(), index);
                double value = master.Conversion?.ConvertToDouble(raw, master.IsInteger) ?? raw;
                var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
                string? name = template.Name, comment = template.Comment;
                for (int i = 0; i < signal.Children.Count; i++)
                {
                    var member = signal.Children[i];
                    if (member.IsInvalid(record.AsSpan())) continue;
                    string key = member.Name.Substring(member.Name.LastIndexOf('.') + 1);
                    var field = member.DecodeRaw(record.AsSpan(), index);
                    fields[key] = field;
                    if (key is "Name" or "name" && field is string n) name = n;
                    if (key is "Comment" or "comment" && field is string c) comment = c;
                }
                yield return new Mdf4Event(template.Type, master.SyncType, value, template.Cause, template.Range,
                    name, comment, new List<Mdf4EventScope>())
                {
                    Parent = template.Parent,
                    Scope = template.Scope,
                    Attachments = template.Attachments,
                    Metadata = template.Metadata,
                    Signal = signal,
                    Fields = fields,
                };
            }
        }
    }

    internal Mdf4ChannelGroup? FindChannelGroup(long offset)
        => _channelGroupsByOffset.TryGetValue(offset, out Mdf4ChannelGroup? group) ? group : null;

    internal bool MayHaveIncompleteDataTail => !IsFinalized
        && (UnfinalizedFlags & (Mdf4Writer.StaleDataBlockLength | Mdf4Writer.StaleDataList))
        == (Mdf4Writer.StaleDataBlockLength | Mdf4Writer.StaleDataList);
}

/// <summary>One entry of the file history: who changed the file, when and with what.</summary>
public sealed class Mdf4FileHistoryEntry
{
    internal Mdf4FileHistoryEntry(DateTimeOffset time, TextContent content)
    {
        Time = time;
        Comment = content.Text;
        Metadata = content.Metadata as Mdf4HistoryComment;
        ToolId = Field(content, "tool_id");
        ToolVendor = Field(content, "tool_vendor");
        ToolVersion = Field(content, "tool_version");
        UserName = Field(content, "user_name");
    }

    /// <summary>When the change was made; time zone handling as for <see cref="Mdf4File.StartTime"/>.</summary>
    public DateTimeOffset Time { get; }

    /// <summary>The description of the change.</summary>
    public string? Comment { get; }
    /// <summary>Structured comment, if the file carries a recognized MD block.</summary>
    public Mdf4HistoryComment? Metadata { get; internal set; }

    /// <summary>The tool that made the change.</summary>
    public string? ToolId { get; }

    /// <summary>The vendor of that tool.</summary>
    public string? ToolVendor { get; }

    /// <summary>The version of that tool.</summary>
    public string? ToolVersion { get; }

    /// <summary>The user who made the change, if recorded.</summary>
    public string? UserName { get; }

    private static string? Field(TextContent content, string name)
        => content.Fields.TryGetValue(name, out string? value) ? value : null;
}
