using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading.Tasks;
using Mdf4Net.Internal;

namespace Mdf4Net;

/// <summary>
/// A data group (DG): one block of record data shared by one channel group (sorted) or several
/// channel groups whose records are told apart by a record id (unsorted).
/// </summary>
public sealed class Mdf4DataGroup
{
    private readonly List<Mdf4ChannelGroup> _channelGroups = new();
    private readonly Dictionary<ulong, Mdf4ChannelGroup> _byRecordId = new();
    private readonly List<Mdf4ChannelGroup> _arrayGroups = new();

    internal void RegisterArray(Mdf4Channel channel)
    {
        var group = channel.ChannelGroup;
        var array = channel.ChannelArray!;
        if (group.Fragmented != null || channel.Parent != null || group.RecordSize == 0 ||
            IsUnsorted != (array.Storage == Mdf4ArrayStorage.ChannelGroup) ||
            (File.IsFinalized && array.CycleCounts[0] != group.CycleCount) ||
            (!IsUnsorted && array.DataLinks[0] != DataLink))
            throw Mdf4FormatException.At(channel.Offset, "Invalid fragmented CA template");
        if (IsUnsorted)
        {
            ulong max = BitField.Mask(8 * RecordIdSize);
            ulong count = (ulong)array.Count;
            if (group.RecordId > max || count - 1 > max - group.RecordId)
                throw Mdf4FormatException.At(channel.Offset, "Array record identifiers overflow");
            foreach (var other in _channelGroups)
                if (other != group && other.RecordId >= group.RecordId && other.RecordId - group.RecordId < count)
                    throw Mdf4FormatException.At(channel.Offset, "Array record identifiers overlap");
            _arrayGroups.Add(group);
        }
        group.Fragmented = array;
    }

    private Mdf4ChannelGroup? ArrayGroup(ulong id)
    {
        foreach (var group in _arrayGroups)
            if (id >= group.RecordId && id - group.RecordId < (ulong)group.Fragmented!.Count) return group;
        return null;
    }

    private volatile DataIndex? _recordIndex;
    private volatile ColumnData? _columnData;
    private volatile string? _dataBlockId;

    private Mdf4DataGroup(Mdf4File file, RawBlock block, int index)
    {
        File = file;
        Index = index;
        Offset = block.Offset;
        DataLink = block.Link(2);
        RecordIdSize = block.U8(0);
        if (RecordIdSize is not (0 or 1 or 2 or 4 or 8))
        {
            throw Mdf4FormatException.At(block.Offset, $"DG record id size {RecordIdSize} is not 0, 1, 2, 4 or 8");
        }
    }

    internal static async ValueTask<Mdf4DataGroup> ReadAsync(ReadMode mode, Mdf4File file, RawBlock block, int index, HashSet<long> visited)
    {
        var result = new Mdf4DataGroup(file, block, index);
        await result.LoadAsync(mode, block, visited).ConfigureAwait(false);
        return result;
    }

    private async ValueTask LoadAsync(ReadMode mode, RawBlock block, HashSet<long> visited)
    {
        Comment = await TextBlocks.ReadTextAsync(mode, File.Reader, block.Link(3)).ConfigureAwait(false);

        int cgIndex = 0;
        for (long cg = block.Link(1); cg != 0;)
        {
            BlockReader.Visit(visited, cg, "CG");
            RawBlock cgBlock = await File.Reader.ReadBlockAsync(mode, cg, "##CG").ConfigureAwait(false);
            var group = await Mdf4ChannelGroup.ReadAsync(mode, this, cgBlock, cgIndex++, visited).ConfigureAwait(false);
            _channelGroups.Add(group);
            if (RecordIdSize > 0)
            {
                if (_byRecordId.ContainsKey(group.RecordId))
                {
                    throw Mdf4FormatException.At(cg, $"Record id {group.RecordId} is used twice in one data group");
                }

                _byRecordId[group.RecordId] = group;
            }

            cg = cgBlock.Link(0);
        }

        if (RecordIdSize == 0 && _channelGroups.Count > 1)
        {
            throw Mdf4FormatException.At(block.Offset, "A sorted data group (record id size 0) holds more than one channel group");
        }

        foreach (Mdf4ChannelGroup group in _channelGroups)
        {
            await group.ResolveLinksAsync(mode).ConfigureAwait(false);
        }
    }

    /// <summary>The file this group belongs to.</summary>
    public Mdf4File File { get; }

    /// <summary>Zero-based position of the group in the file.</summary>
    public int Index { get; }

    /// <summary>File offset of the DG block.</summary>
    public long Offset { get; }

    /// <summary>
    /// Size of the record id in front of each record, in bytes. Zero for a sorted group, which
    /// holds exactly one channel group.
    /// </summary>
    public int RecordIdSize { get; }

    /// <summary>True if the records of several channel groups are interleaved (record id size &gt; 0).</summary>
    public bool IsUnsorted => RecordIdSize > 0;

    /// <summary>The data group comment.</summary>
    public string? Comment { get; private set; }

    /// <summary>The channel groups of this data group.</summary>
    public IReadOnlyList<Mdf4ChannelGroup> ChannelGroups => _channelGroups;

    internal long DataLink { get; }

    // Publish only fully built indexes. A cancelled operation leaves the next read free to retry.
    private async ValueTask<DataIndex> RecordIndexAsync(ReadMode mode)
        => _recordIndex ??= await DataIndex.CreateAsync(mode, File.Reader, DataLink, "##DT", File.MayHaveIncompleteDataTail).ConfigureAwait(false);

    internal bool HasColumnData => HasColumnDataAsync(default).Completed();

    private async ValueTask<bool> HasColumnDataAsync(ReadMode mode)
    {
        if (DataLink == 0) return false;
        _dataBlockId ??= (await File.Reader.ReadHeaderAsync(mode, DataLink).ConfigureAwait(false)).Id;
        return _dataBlockId == "##LD";
    }

    private async ValueTask<ColumnData> ColumnsAsync(ReadMode mode, Mdf4ChannelGroup group)
        => _columnData ??= await ColumnData.CreateAsync(mode, group).ConfigureAwait(false);

    private long CheckColumnCount(Mdf4ChannelGroup group, ulong expected, long count)
    {
        if (File.IsFinalized && expected != (ulong)count)
        {
            throw Mdf4FormatException.At(group.Offset, $"Channel group declares {expected} records, the column data holds {count}");
        }

        return count;
    }

    internal long CountStoredRecords(Mdf4ChannelGroup group)
    {
        if (HasColumnData)
        {
            return ColumnsAsync(default, group).Completed().Count;
        }

        return !IsUnsorted && group.RecordSize > 0 ? RecordIndexAsync(default).Completed().Length / group.RecordSize : group.CountRecords();
    }

    internal async ValueTask<long> RangeRecordCountAsync(ReadMode mode, Mdf4ChannelGroup group)
    {
        File.ThrowIfDisposed();
        mode.Token.ThrowIfCancellationRequested();
        if (await HasColumnDataAsync(mode).ConfigureAwait(false))
        {
            var columns = await ColumnsAsync(mode, group).ConfigureAwait(false);
            return CheckColumnCount(group, File.IsFinalized ? group.CycleCount : 0, columns.Count);
        }

        if (IsUnsorted || group.RecordSize == 0)
        {
            long count = 0;
            await foreach (var batch in EnumerateRecordsAsync(mode, group).ConfigureAwait(false))
                count += batch.Count;
            return count;
        }

        var index = await RecordIndexAsync(mode).ConfigureAwait(false);
        long stored = index.Length / group.RecordSize;
        if (File.IsFinalized && (group.CycleCount != (ulong)stored || index.Length % group.RecordSize != 0))
        {
            throw Mdf4FormatException.At(group.Offset, $"Channel group declares {group.CycleCount} records, the data holds {stored} complete records");
        }

        return stored;
    }

    internal IEnumerable<ArraySegment<byte>> EnumerateRange(Mdf4ChannelGroup group, long start, long count)
        => RecordBatch.Records(EnumerateRangeAsync(default, group, start, count));

    internal async IAsyncEnumerable<RecordBatch> EnumerateRangeAsync(ReadMode mode, Mdf4ChannelGroup group, long start, long count)
    {
        mode.Token.ThrowIfCancellationRequested();
        File.ThrowIfDisposed();
        if (count == 0)
        {
            yield break;
        }

        if (await HasColumnDataAsync(mode).ConfigureAwait(false))
        {
            var columns = await ColumnsAsync(mode, group).ConfigureAwait(false);
            CheckColumnCount(group, File.IsFinalized ? group.CycleCount : 0, columns.Count);
            await foreach (var record in columns.ReadAsync(mode, start, count).ConfigureAwait(false))
            {
                yield return new RecordBatch(record);
            }

            yield break;
        }

        if (IsUnsorted || group.RecordSize == 0)
        {
            long index = 0;
            await foreach (var record in EnumerateRecordsAsync(mode, group).ConfigureAwait(false))
            {
                if (index++ >= start)
                {
                    yield return record;
                    if (--count == 0)
                    {
                        yield break;
                    }
                }
            }

            yield break;
        }

        int size = group.RecordSize;
        long limit = await RangeRecordCountAsync(mode, group).ConfigureAwait(false);
        if (start >= limit)
        {
            yield break;
        }

        long take = Math.Min(limit - start, count);
        var recordIndex = await RecordIndexAsync(mode).ConfigureAwait(false);
        await using var data = new ChunkStream(recordIndex.ReadAsync(mode, start * size, take * size));
        var buffer = new byte[size];
        while (take > 0)
        {
            mode.Token.ThrowIfCancellationRequested();
            if (!data.TryTakeRows(size, take, out var batch))
            {
                await data.ReadExactlyAsync(buffer, 0, size, group.Offset).ConfigureAwait(false);
                batch = new RecordBatch(new ArraySegment<byte>(buffer));
            }

            take -= batch.Count;
            yield return batch;
        }
    }

    internal Mdf4ChannelGroup? FindByOffset(long offset)
    {
        foreach (Mdf4ChannelGroup group in _channelGroups)
        {
            if (group.Offset == offset)
            {
                return group;
            }
        }

        return null;
    }

    /// <summary>
    /// Reads a VLSD record (4-byte length plus data) into the buffer, growing it in steps of at
    /// most 1 MiB as data actually arrives, so a forged length cannot force a large allocation.
    /// </summary>
    private static async ValueTask<byte[]?> ReadGrowingAsync(ChunkStream data, byte[] buffer, byte[] lengthBytes, int length)
    {
        const int Step = 1024 * 1024;
        int total = length + 4;
        if (buffer.Length < 4)
        {
            buffer = new byte[Math.Min(total, Step)];
        }

        Buffer.BlockCopy(lengthBytes, 0, buffer, 0, 4);
        int done = 4;
        while (done < total)
        {
            if (buffer.Length == done)
            {
                Array.Resize(ref buffer, (int)Math.Min(total, (long)buffer.Length + Step));
            }

            int take = Math.Min(total, buffer.Length) - done;
            if (!await data.TryReadAsync(buffer, done, take).ConfigureAwait(false))
            {
                return null;
            }

            done += take;
        }

        return buffer;
    }

    /// <summary>
    /// Yields the records of one channel group. The yielded segment is a reused buffer that is
    /// only valid until the next iteration. For a VLSD group a record is the 4-byte length plus
    /// the data bytes, exactly as in an SD block.
    /// </summary>
    internal IEnumerable<ArraySegment<byte>> EnumerateRecords(Mdf4ChannelGroup target, Action<long>? recordPosition = null, int element = 0)
        => RecordBatch.Records(EnumerateRecordsAsync(default, target, recordPosition, element));

    private async IAsyncEnumerable<RecordBatch> EnumerateRecordsAsync(ReadMode mode, Mdf4ChannelGroup target, Action<long>? recordPosition = null, int element = 0)
    {
        mode.Token.ThrowIfCancellationRequested();
        File.ThrowIfDisposed();
        // DG templates may mix row and column streams. Only the first component uses the group's cached index.
        bool separateStream = element != 0 && !IsUnsorted;
        long dataLink = separateStream ? target.Fragmented!.DataLinks[element] : DataLink;
        // Unfinalized groups calculate their count by enumerating the records.
        ulong expected = !File.IsFinalized ? ulong.MaxValue
            : element == 0 ? target.CycleCount : target.Fragmented!.CycleCounts[element];
        bool columnData = separateStream
            ? dataLink != 0 && (await File.Reader.ReadHeaderAsync(mode, dataLink).ConfigureAwait(false)).Id == "##LD"
            : await HasColumnDataAsync(mode).ConfigureAwait(false);
        if (columnData)
        {
            var columns = separateStream
                ? await ColumnData.CreateAsync(mode, target, componentLink: dataLink).ConfigureAwait(false)
                : await ColumnsAsync(mode, target).ConfigureAwait(false);
            CheckColumnCount(target, expected, columns.Count);
            await foreach (var record in columns.ReadAsync(mode, 0, long.MaxValue).ConfigureAwait(false))
            {
                yield return new RecordBatch(record);
            }

            yield break;
        }

        await using var data = new ChunkStream(DataChain.EnumerateAsync(mode, File.Reader, dataLink, "##DT", File.MayHaveIncompleteDataTail));
        long limit = File.IsFinalized && !target.IsVariableLengthSignalData
            ? (long)Math.Min(expected, long.MaxValue) : long.MaxValue;
        long yielded = 0;

        // The data ended. For an unfinalized file that is how a recording stops; for a finalized
        // one, a record cut off or fewer records than the group declares mean the file is broken,
        // and returning what was read would pass off an incomplete measurement as complete.
        void EndOfData(bool atRecordStart)
        {
            if (!File.IsFinalized)
            {
                return;
            }

            if (data.Truncated || !atRecordStart)
            {
                throw Mdf4FormatException.At(Offset, "The data of a finalized file ends in the middle of a record");
            }

            if (limit != long.MaxValue && yielded < limit)
            {
                throw Mdf4FormatException.At(target.Offset, $"Channel group declares {limit} records, the data holds {yielded}");
            }
        }

        var id = new byte[8];
        byte[] buffer = new byte[Math.Max(target.RecordSize, 4)];

        if (RecordIdSize == 0 && target.RecordSize == 0 && !target.IsVariableLengthSignalData)
        {
            // Only virtual channels: no record bytes are stored, and the cycle count of a
            // finalized group says how many records there are. A stored channel without bytes is
            // a broken layout, not a source of samples. An unfinalized file has no reliable
            // count, and no data to count either.
            if (target.AllChannels.Count == 0)
            {
                yield break;
            }

            foreach (Mdf4Channel channel in target.AllChannels)
            {
                if (channel.ChannelType is not (Mdf4ChannelType.VirtualMaster or Mdf4ChannelType.VirtualData))
                {
                    throw Mdf4FormatException.At(channel.Offset, $"Channel '{channel.Name}' is stored in a channel group whose records hold no bytes");
                }
            }

            if (!File.IsFinalized)
            {
                yield break;
            }

            if (target.CycleCount > (ulong)File.Reader.Options.MaxVirtualRecordCount)
            {
                throw Mdf4FormatException.At(target.Offset, $"Channel group declares {target.CycleCount} records without data, more than MaxVirtualRecordCount");
            }

            for (ulong i = 0; i < target.CycleCount; i++)
            {
                mode.Token.ThrowIfCancellationRequested();
                yield return new RecordBatch(new ArraySegment<byte>(buffer, 0, 0));
            }

            yield break;
        }

        while (yielded < limit)
        {
            mode.Token.ThrowIfCancellationRequested();
            Mdf4ChannelGroup group = target;
            if (RecordIdSize > 0)
            {
                if (!await data.TryReadAsync(id, 0, RecordIdSize).ConfigureAwait(false))
                {
                    EndOfData(atRecordStart: true);
                    yield break;
                }

                ulong recordId = RecordIdSize switch
                {
                    1 => id[0],
                    2 => BinaryPrimitives.ReadUInt16LittleEndian(id),
                    4 => BinaryPrimitives.ReadUInt32LittleEndian(id),
                    _ => BinaryPrimitives.ReadUInt64LittleEndian(id),
                };
                if (!_byRecordId.TryGetValue(recordId, out Mdf4ChannelGroup? found))
                {
                    found = ArrayGroup(recordId) ?? throw Mdf4FormatException.At(Offset, $"Data group holds a record with unknown record id {recordId}");
                }

                group = found;
                if (group == target && group.Fragmented != null && recordId - group.RecordId != (ulong)element)
                {
                    if (!await data.TrySkipAsync(group.RecordSize).ConfigureAwait(false))
                    {
                        EndOfData(atRecordStart: false);
                        yield break;
                    }
                    continue;
                }
            }

            if (group.IsVariableLengthSignalData)
            {
                if (!await data.TryReadAsync(id, 0, 4).ConfigureAwait(false))
                {
                    EndOfData(atRecordStart: RecordIdSize == 0);
                    yield break;
                }

                uint length = BinaryPrimitives.ReadUInt32LittleEndian(id);
                if (!ReferenceEquals(group, target))
                {
                    if (!await data.TrySkipAsync(length).ConfigureAwait(false))
                    {
                        EndOfData(atRecordStart: false);
                        yield break;
                    }

                    continue;
                }

                if (length > File.Reader.Options.MaxSignalDataSize || length > int.MaxValue - 4)
                {
                    throw Mdf4FormatException.At(group.Offset, $"VLSD record of {length} bytes exceeds MaxSignalDataSize");
                }

                byte[]? grown = await ReadGrowingAsync(data, buffer, id, (int)length).ConfigureAwait(false);
                if (grown == null)
                {
                    EndOfData(atRecordStart: false);
                    yield break;
                }

                yielded++;
                buffer = grown;
                recordPosition?.Invoke(data.BytesRead - length - 4);
                yield return new RecordBatch(new ArraySegment<byte>(buffer, 0, (int)length + 4));
                continue;
            }

            int size = group.RecordSize;
            if (size == 0)
            {
                // Unsorted: each record is its record id alone (sorted groups are handled above).
                if (ReferenceEquals(group, target))
                {
                    yielded++;
                    yield return new RecordBatch(new ArraySegment<byte>(buffer, 0, 0));
                }

                continue;
            }

            if (!ReferenceEquals(group, target))
            {
                if (!await data.TrySkipAsync(size).ConfigureAwait(false))
                {
                    EndOfData(atRecordStart: RecordIdSize == 0);
                    yield break;
                }

                continue;
            }

            if (RecordIdSize == 0 && recordPosition == null && data.TryTakeRows(size, limit - yielded, out var batch))
            {
                yielded += batch.Count;
                yield return batch;
                continue;
            }

            if (!await data.TryReadAsync(buffer, 0, size).ConfigureAwait(false))
            {
                EndOfData(atRecordStart: RecordIdSize == 0);
                yield break;
            }

            yielded++;
            recordPosition?.Invoke(data.BytesRead - size);
            yield return new RecordBatch(new ArraySegment<byte>(buffer, 0, size));
        }

        // A finalized sorted group has no other record in its data: bytes after the declared
        // last one contradict the count and would otherwise be dropped unseen.
        if (File.IsFinalized && RecordIdSize == 0 && !target.IsVariableLengthSignalData && await data.TryReadAsync(id, 0, 1).ConfigureAwait(false))
        {
            throw Mdf4FormatException.At(target.Offset, $"Channel group declares {limit} records, the data holds more");
        }
    }
}
