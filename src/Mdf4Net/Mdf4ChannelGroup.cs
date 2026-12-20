using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mdf4Net.Internal;

namespace Mdf4Net;

/// <summary>
/// A channel group (CG): a set of channels sampled together, stored as fixed-length records.
/// </summary>
public sealed class Mdf4ChannelGroup
{
    private readonly List<Mdf4Channel> _channels = new();
    private readonly List<Mdf4Channel> _allChannels = new();
    private readonly Dictionary<long, Mdf4Channel> _byOffset = new();
    private readonly long _masterGroupLink;
    private readonly ulong _declaredCycleCount;
    private ulong? _actualCycleCount;

    private Mdf4ChannelGroup(Mdf4DataGroup dataGroup, RawBlock block, int index)
    {
        DataGroup = dataGroup;
        Index = index;
        Offset = block.Offset;

        RecordId = block.U64(0);
        _declaredCycleCount = block.U64(8);
        Flags = (Mdf4ChannelGroupFlags)block.U16(16);
        ushort separator = block.U16(18);
        PathSeparator = separator == 0 ? null : (char)separator;
        DataBytes = block.U32(24);
        InvalidationBytes = block.U32(28);
        _masterGroupLink = block.Link(6);
        if (IsVariableLengthSignalData)
        {
            VariableLengthDataSize = ((ulong)InvalidationBytes << 32) | DataBytes;
        }
    }

    internal static async ValueTask<Mdf4ChannelGroup> ReadAsync(ReadMode mode, Mdf4DataGroup dataGroup, RawBlock block, int index, HashSet<long> visited)
    {
        var result = new Mdf4ChannelGroup(dataGroup, block, index);
        await result.LoadAsync(mode, block, visited).ConfigureAwait(false);
        return result;
    }

    private async ValueTask LoadAsync(ReadMode mode, RawBlock block, HashSet<long> visited)
    {
        BlockReader reader = DataGroup.File.Reader;
        SampleReductions = await Mdf4SampleReduction.ReadChainAsync(mode, this, block.Link(4), visited).ConfigureAwait(false);
        Name = await TextBlocks.ReadTextAsync(mode, reader, block.Link(2)).ConfigureAwait(false);
        Source = await Mdf4SourceInformation.ReadAsync(mode, reader, block.Link(3)).ConfigureAwait(false);
        var comment = await TextBlocks.ReadAsync(mode, reader, block.Link(5)).ConfigureAwait(false);
        Comment = comment.Text;
        Metadata = comment.Metadata as Mdf4GroupComment;

        if (IsVariableLengthSignalData)
        {
            return;
        }

        if ((long)DataBytes + InvalidationBytes > reader.Options.MaxRecordSize)
        {
            throw Mdf4FormatException.At(block.Offset, $"CG record size {DataBytes}+{InvalidationBytes} exceeds MaxRecordSize");
        }

        for (long cn = block.Link(1); cn != 0;)
        {
            BlockReader.Visit(visited, cn, "CN");
            RawBlock cnBlock = await reader.ReadBlockAsync(mode, cn, "##CN").ConfigureAwait(false);
            var channel = await Mdf4Channel.ReadAsync(mode, this, null, cnBlock, visited, depth: 0).ConfigureAwait(false);
            _channels.Add(channel);
            cn = cnBlock.Link(0);
        }

        foreach (Mdf4Channel channel in _channels)
        {
            Collect(channel);
        }

        List<Mdf4Channel> masters = _allChannels.Where(c => c.ChannelType is Mdf4ChannelType.Master or Mdf4ChannelType.VirtualMaster).ToList();
        if (masters.Count > 1)
        {
            throw Mdf4FormatException.At(block.Offset, $"Channel group has {masters.Count} master channels; which one applies would depend on their order");
        }

        MasterChannel = masters.FirstOrDefault();
    }

    /// <summary>The data group this channel group belongs to.</summary>
    public Mdf4DataGroup DataGroup { get; }

    /// <summary>Precomputed overview levels, in SR chain order.</summary>
    public IReadOnlyList<Mdf4SampleReduction> SampleReductions { get; private set; } = Array.Empty<Mdf4SampleReduction>();

    /// <summary>Zero-based position within the data group.</summary>
    public int Index { get; }

    /// <summary>File offset of the CG block.</summary>
    public long Offset { get; }

    /// <summary>The acquisition name of the group, if any.</summary>
    public string? Name { get; private set; }

    /// <summary>The group comment.</summary>
    public string? Comment { get; private set; }
    /// <summary>Structured comment, if the file carries a recognized MD block.</summary>
    public Mdf4GroupComment? Metadata { get; internal set; }

    /// <summary>The acquisition source, if any.</summary>
    public Mdf4SourceInformation? Source { get; private set; }

    /// <summary>The record id that marks this group's records in an unsorted data group.</summary>
    public ulong RecordId { get; }

    /// <summary>
    /// The declared number of records in a finalized file. For an unfinalized file, counts the
    /// records present on first access, using block lengths for sorted fixed-length groups.
    /// </summary>
    public ulong CycleCount => DataGroup.File.IsFinalized ? _declaredCycleCount : _actualCycleCount ??= (ulong)DataGroup.CountStoredRecords(this);

    /// <summary>The group flags.</summary>
    public Mdf4ChannelGroupFlags Flags { get; }

    /// <summary>The separator used in channel names of structures, e.g. <c>.</c>, if declared.</summary>
    public char? PathSeparator { get; }

    /// <summary>Bytes of a record holding channel values.</summary>
    public uint DataBytes { get; }

    /// <summary>Bytes of invalidation bits at the end of each record.</summary>
    public uint InvalidationBytes { get; }

    /// <summary>True if this group only holds the variable-length data of a VLSD channel.</summary>
    public bool IsVariableLengthSignalData => (Flags & Mdf4ChannelGroupFlags.VariableLengthSignalData) != 0;

    /// <summary>True if the group holds ASAM bus logging events.</summary>
    public bool IsBusEvent => (Flags & Mdf4ChannelGroupFlags.BusEvent) != 0;

    /// <summary>The top-level channels, in file order.</summary>
    public IReadOnlyList<Mdf4Channel> Channels => _channels;

    /// <summary>All channels including composition members, depth first.</summary>
    public IReadOnlyList<Mdf4Channel> AllChannels => _allChannels;

    /// <summary>The group's own master channel (time, angle, distance or index), if it has one.</summary>
    public Mdf4Channel? MasterChannel { get; private set; }

    /// <summary>
    /// The channel group whose master channel this group uses, if the group takes its master
    /// from another group (<see cref="Mdf4ChannelGroupFlags.RemoteMaster"/>, MDF 4.20). A chain
    /// of such references is followed to the group that holds the master channel, which may be
    /// in another data group. Null if the group has its own master channel or none.
    /// </summary>
    public Mdf4ChannelGroup? RemoteMasterGroup { get; private set; }

    /// <summary>
    /// The master channel that applies to this group's records: its own, or that of
    /// <see cref="RemoteMasterGroup"/>. Null if the group has neither.
    /// </summary>
    public Mdf4Channel? ResolvedMasterChannel => MasterChannel ?? RemoteMasterGroup?.MasterChannel;

    /// <summary>Total bytes of VLSD payload, excluding length prefixes and record IDs.</summary>
    public ulong VariableLengthDataSize { get; }

    internal Mdf4ChannelArray? Fragmented { get; set; }

    internal int RecordSize => IsVariableLengthSignalData ? 0 : (int)(DataBytes + InvalidationBytes);

    /// <summary>The first channel (including composition members) with this name.</summary>
    public Mdf4Channel? FindChannel(string name) => _allChannels.FirstOrDefault(c => c.Name == name);

    /// <summary>
    /// The master channel's values, converted to physical units (normally seconds), one per
    /// record of this group. For a group with a <see cref="RemoteMasterGroup"/> these are that
    /// group's values, which must be as many as this group has records. For a group without any
    /// master channel, the zero-based record index.
    /// </summary>
    public double[] ReadTimestamps() => ReadTimestamps(invalid: null);

    /// <summary>Reads up to <paramref name="count"/> timestamps starting at a zero-based record.</summary>
    public double[] ReadTimestamps(long start, int count)
        => ReadTimestampsCoreAsync(default, start, count).Completed();

    /// <summary>Asynchronously reads up to <paramref name="count"/> timestamps starting at a zero-based record.</summary>
    public Task<double[]> ReadTimestampsAsync(long start, int count, CancellationToken cancellationToken = default)
        => ReadTimestampsCoreAsync(new ReadMode(cancellationToken), start, count).AsTask();

    private async ValueTask<double[]> ReadTimestampsCoreAsync(ReadMode mode, long start, int count)
    {
        mode.Token.ThrowIfCancellationRequested();
        CheckRange(start, count);
        if (MasterChannel is not null)
        {
            MasterChannel.EnsureUsableAsMaster();
            return await MasterChannel.ReadDoublesCoreAsync(mode, start, count).ConfigureAwait(false);
        }

        if (RemoteMasterGroup is not null)
        {
            await ValidateRemoteRangeCountAsync(mode, RemoteMasterGroup).ConfigureAwait(false);
            return await RemoteMasterGroup.ReadTimestampsCoreAsync(mode, start, count).ConfigureAwait(false);
        }

        var result = new List<double>();
        long index = start;
        await foreach (var batch in DataGroup.EnumerateRangeAsync(mode, this, start, count).ConfigureAwait(false))
        {
            for (int i = 0; i < batch.Count; i++)
            {
                mode.Token.ThrowIfCancellationRequested();
                result.Add(index++);
            }
        }

        return result.ToArray();
    }

    /// <summary>
    /// Returns the index of the first valid timestamp at or after <paramref name="time"/>, or
    /// the number of readable records if none matches. Valid timestamps must be nondecreasing.
    /// Groups without a master use zero-based record indices as timestamps.
    /// </summary>
    public long FindRecord(double time) => FindRecordCoreAsync(default, time).Completed();

    /// <summary>Asynchronously locates the first valid timestamp at or after <paramref name="time"/>.</summary>
    /// <remarks>As with <see cref="FindRecord"/>, valid timestamps must be nondecreasing. Returns the record count if none matches.</remarks>
    public Task<long> FindRecordAsync(double time, CancellationToken cancellationToken = default)
        => FindRecordCoreAsync(new ReadMode(cancellationToken), time).AsTask();

    private async ValueTask<long> FindRecordCoreAsync(ReadMode mode, double time)
    {
        mode.Token.ThrowIfCancellationRequested();
        if (double.IsNaN(time))
        {
            throw new ArgumentOutOfRangeException(nameof(time));
        }

        DataGroup.File.ThrowIfDisposed();
        if (RemoteMasterGroup is not null)
        {
            await ValidateRemoteRangeCountAsync(mode, RemoteMasterGroup).ConfigureAwait(false);
            return await RemoteMasterGroup.FindRecordCoreAsync(mode, time).ConfigureAwait(false);
        }

        if (MasterChannel is null)
        {
            long count = await DataGroup.RangeRecordCountAsync(mode, this).ConfigureAwait(false);
            return time <= 0 ? 0 : time >= count ? count : (long)Math.Ceiling(time);
        }

        MasterChannel.EnsureUsableAsMaster();
        if (DataGroup.IsUnsorted)
        {
            return await FindRecordSequentialAsync(mode, MasterChannel, time, 0, long.MaxValue).ConfigureAwait(false);
        }

        long low = 0;
        long end = await DataGroup.RangeRecordCountAsync(mode, this).ConfigureAwait(false);
        while (low < end)
        {
            long middle = low + ((end - low) / 2);
            double timestamp = (await MasterChannel.ReadDoublesCoreAsync(mode, middle, 1).ConfigureAwait(false))[0];
            if (double.IsNaN(timestamp))
            {
                // A missing timestamp gives no direction. The remaining search interval
                // still contains every possible earlier match and can be scanned in order.
                return await FindRecordSequentialAsync(mode, MasterChannel, time, low, end - low).ConfigureAwait(false);
            }

            if (timestamp < time)
            {
                low = middle + 1;
            }
            else
            {
                end = middle;
            }
        }

        return low;
    }

    private async ValueTask<long> FindRecordSequentialAsync(ReadMode mode, Mdf4Channel master, double time, long start, long count)
    {
        master.ValidateNumericRead();
        long next = start;
        await foreach (var batch in DataGroup.EnumerateRangeAsync(mode, this, start, count).ConfigureAwait(false))
        {
            for (int i = 0; i < batch.Count; i++)
            {
                mode.Token.ThrowIfCancellationRequested();
                if (master.ReadNumber(batch[i], next).Value >= time)
                    return next;
                next++;
            }
        }

        return next;
    }

    private async ValueTask ValidateRemoteRangeCountAsync(ReadMode mode, Mdf4ChannelGroup master)
    {
        long local = await DataGroup.RangeRecordCountAsync(mode, this).ConfigureAwait(false);
        long remote = await master.DataGroup.RangeRecordCountAsync(mode, master).ConfigureAwait(false);
        if (local != remote)
        {
            throw Mdf4FormatException.At(Offset, $"Channel group has {local} records but its remote master has {remote}");
        }
    }

    internal static void CheckRange(long start, int count)
    {
        if (start < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(start));
        }

        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }
    }

    /// <summary>
    /// <see cref="ReadTimestamps()"/>, also recording per record whether the master sample is
    /// invalid (never for record indices).
    /// </summary>
    internal double[] ReadTimestamps(List<bool>? invalid)
    {
        if (MasterChannel is not null)
        {
            MasterChannel.EnsureUsableAsMaster();
            return MasterChannel.ReadDoubles(invalid);
        }

        long count = CountRecords();
        if (RemoteMasterGroup is not null)
        {
            double[] remote = RemoteMasterGroup.ReadTimestamps(invalid);
            if (remote.Length != count)
            {
                throw RecordCountMismatch(count, remote.Length);
            }

            return remote;
        }

        invalid?.AddRange(Enumerable.Repeat(false, (int)count));
        var result = new double[count];
        for (long i = 0; i < count; i++)
        {
            result[i] = i;
        }

        return result;
    }

    /// <summary>Counts the records of this group by reading through the data.</summary>
    public long CountRecords()
    {
        long count = 0;
        using IEnumerator<ArraySegment<byte>> records = DataGroup.EnumerateRecords(this).GetEnumerator();
        while (records.MoveNext())
        {
            count++;
        }

        return count;
    }

    /// <summary>
    /// Yields a copy of every record's bytes (channel values followed by invalidation bytes),
    /// for decoding layouts this library does not interpret itself.
    /// </summary>
    public IEnumerable<byte[]> ReadRecordBytes()
    {
        foreach (ArraySegment<byte> record in DataGroup.EnumerateRecords(this))
        {
            var copy = new byte[record.Count];
            Buffer.BlockCopy(record.Array!, record.Offset, copy, 0, record.Count);
            yield return copy;
        }
    }

    /// <summary>
    /// The i-th record takes the i-th value of the remote master; a group with more or fewer
    /// records than its master group has values is inconsistent, and neither cutting the records
    /// short nor padding the time stamps makes it consistent.
    /// </summary>
    internal Mdf4FormatException RecordCountMismatch(long records, int masterValues)
        => Mdf4FormatException.At(Offset, $"Channel group has {records} records, its remote master group has {masterValues} master values");

    internal Mdf4Channel? ChannelAt(long offset) => _byOffset.TryGetValue(offset, out Mdf4Channel? channel) ? channel : null;

    internal async ValueTask ResolveLinksAsync(ReadMode mode)
    {
        foreach (Mdf4Channel channel in _allChannels)
        {
            await channel.ResolveDataLinkAsync(mode).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Follows <c>cg_cg_master</c> to the group that holds the master channel. Runs once every
    /// data group is loaded, since the master group may come later in the file.
    /// </summary>
    internal void ResolveRemoteMaster()
    {
        if ((Flags & Mdf4ChannelGroupFlags.RemoteMaster) == 0)
        {
            return;
        }

        if (MasterChannel is not null)
        {
            throw Mdf4FormatException.At(Offset, "Channel group has a master channel of its own and refers to a remote master group; which one applies is ambiguous");
        }

        // Every group on the chain is visited at most once, so a cycle is found and the walk ends.
        var visited = new HashSet<long> { Offset };
        Mdf4ChannelGroup group = this;
        while (true)
        {
            if (group._masterGroupLink == 0)
            {
                throw Mdf4FormatException.At(group.Offset, "Channel group is flagged as using a remote master but has no cg_cg_master link");
            }

            if (!visited.Add(group._masterGroupLink))
            {
                throw Mdf4FormatException.At(Offset, "The remote master chain of the channel group loops back on itself");
            }

            Mdf4ChannelGroup target = DataGroup.File.FindChannelGroup(group._masterGroupLink)
                ?? throw Mdf4FormatException.At(group.Offset, $"cg_cg_master link 0x{group._masterGroupLink:X} does not refer to a channel group of the file");
            if (target.IsVariableLengthSignalData)
            {
                throw Mdf4FormatException.At(group.Offset, "Channel group refers to a VLSD channel group as its remote master group");
            }

            if ((target.Flags & Mdf4ChannelGroupFlags.RemoteMaster) != 0)
            {
                group = target;
                continue;
            }

            if (target.MasterChannel is null)
            {
                throw Mdf4FormatException.At(group.Offset, "Channel group refers to a remote master group that has no master channel");
            }

            RemoteMasterGroup = target;
            return;
        }
    }

    private void Collect(Mdf4Channel channel)
    {
        _allChannels.Add(channel);
        _byOffset[channel.Offset] = channel;
        foreach (Mdf4Channel child in channel.Children)
        {
            Collect(child);
        }
    }
}
