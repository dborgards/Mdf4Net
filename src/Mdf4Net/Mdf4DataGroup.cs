using System;
using System.Buffers.Binary;
using System.Collections.Generic;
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

    private DataIndex? _recordIndex;
    private ColumnData? _columnData;
    private bool? _hasColumnData;

    internal Mdf4DataGroup(Mdf4File file, RawBlock block, int index, HashSet<long> visited)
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

        Comment = TextBlocks.ReadText(file.Reader, block.Link(3));

        int cgIndex = 0;
        for (long cg = block.Link(1); cg != 0;)
        {
            BlockReader.Visit(visited, cg, "CG");
            RawBlock cgBlock = file.Reader.ReadBlock(cg, "##CG");
            var group = new Mdf4ChannelGroup(this, cgBlock, cgIndex++, visited);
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
            group.ResolveLinks();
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
    public string? Comment { get; }

    /// <summary>The channel groups of this data group.</summary>
    public IReadOnlyList<Mdf4ChannelGroup> ChannelGroups => _channelGroups;

    internal long DataLink { get; }

    private DataIndex RecordIndex => _recordIndex ??= new DataIndex(File.Reader, DataLink, "##DT", File.MayHaveIncompleteDataTail);

    internal bool HasColumnData => _hasColumnData ??= IsColumnLink(DataLink);

    private bool IsColumnLink(long link) => link != 0 && File.Reader.ReadHeader(link).Id == "##LD";

    private ColumnData Columns(Mdf4ChannelGroup group) => _columnData ??= new ColumnData(group);

    private long ColumnRecordCount(Mdf4ChannelGroup group) => CheckColumnCount(group, group.CycleCount, Columns(group).Count);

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
            return Columns(group).Count;
        }

        return !IsUnsorted && group.RecordSize > 0 ? RecordIndex.Length / group.RecordSize : group.CountRecords();
    }

    internal long RangeRecordCount(Mdf4ChannelGroup group)
    {
        File.ThrowIfDisposed();
        if (HasColumnData)
        {
            return ColumnRecordCount(group);
        }

        if (IsUnsorted || group.RecordSize == 0)
        {
            return group.CountRecords();
        }

        long stored = RecordIndex.Length / group.RecordSize;
        if (File.IsFinalized && (group.CycleCount != (ulong)stored || RecordIndex.Length % group.RecordSize != 0))
        {
            throw Mdf4FormatException.At(group.Offset, $"Channel group declares {group.CycleCount} records, the data holds {stored} complete records");
        }

        return stored;
    }

    internal IEnumerable<ArraySegment<byte>> EnumerateRange(Mdf4ChannelGroup group, long start, long count)
    {
        File.ThrowIfDisposed();
        if (count == 0)
        {
            yield break;
        }

        if (HasColumnData)
        {
            ColumnRecordCount(group);
            foreach (ArraySegment<byte> record in Columns(group).Read(start, count))
            {
                yield return record;
            }

            yield break;
        }

        if (IsUnsorted || group.RecordSize == 0)
        {
            long index = 0;
            foreach (ArraySegment<byte> record in EnumerateRecords(group))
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
        long limit = RangeRecordCount(group);
        if (start >= limit)
        {
            yield break;
        }

        long take = Math.Min(limit - start, count);
        using var data = new ChunkStream(RecordIndex.Read(start * size, take * size));
        var buffer = new byte[size];
        for (long i = 0; i < take; i++)
        {
            data.ReadExactly(buffer, 0, size, group.Offset);
            yield return new ArraySegment<byte>(buffer);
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
    private static bool ReadGrowing(ChunkStream data, ref byte[] buffer, byte[] lengthBytes, int length)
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
            if (!data.TryRead(buffer, done, take))
            {
                return false;
            }

            done += take;
        }

        return true;
    }

    /// <summary>
    /// Yields the records of one channel group. The yielded segment is a reused buffer that is
    /// only valid until the next iteration. For a VLSD group a record is the 4-byte length plus
    /// the data bytes, exactly as in an SD block.
    /// </summary>
    internal IEnumerable<ArraySegment<byte>> EnumerateRecords(Mdf4ChannelGroup target, Action<long>? recordPosition = null, int element = 0)
    {
        File.ThrowIfDisposed();
        // DG templates may mix row and column streams. Only the first component uses the group's cached index.
        bool separateStream = element != 0 && !IsUnsorted;
        long dataLink = separateStream ? target.Fragmented!.DataLinks[element] : DataLink;
        // Unfinalized groups calculate their count by enumerating the records.
        ulong expected = !File.IsFinalized ? ulong.MaxValue
            : element == 0 ? target.CycleCount : target.Fragmented!.CycleCounts[element];
        if (separateStream ? IsColumnLink(dataLink) : HasColumnData)
        {
            var columns = separateStream ? new ColumnData(target, componentLink: dataLink) : Columns(target);
            CheckColumnCount(target, expected, columns.Count);
            foreach (ArraySegment<byte> record in columns.Read(0, long.MaxValue))
            {
                yield return record;
            }

            yield break;
        }

        using var data = new ChunkStream(DataChain.Enumerate(File.Reader, dataLink, "##DT", File.MayHaveIncompleteDataTail));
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
                yield return new ArraySegment<byte>(buffer, 0, 0);
            }

            yield break;
        }

        while (yielded < limit)
        {
            Mdf4ChannelGroup group = target;
            if (RecordIdSize > 0)
            {
                if (!data.TryRead(id, 0, RecordIdSize))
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
                    if (!data.TrySkip(group.RecordSize))
                    {
                        EndOfData(atRecordStart: false);
                        yield break;
                    }
                    continue;
                }
            }

            if (group.IsVariableLengthSignalData)
            {
                if (!data.TryRead(id, 0, 4))
                {
                    EndOfData(atRecordStart: RecordIdSize == 0);
                    yield break;
                }

                uint length = BinaryPrimitives.ReadUInt32LittleEndian(id);
                if (!ReferenceEquals(group, target))
                {
                    if (!data.TrySkip(length))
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

                if (!ReadGrowing(data, ref buffer, id, (int)length))
                {
                    EndOfData(atRecordStart: false);
                    yield break;
                }

                yielded++;
                recordPosition?.Invoke(data.BytesRead - length - 4);
                yield return new ArraySegment<byte>(buffer, 0, (int)length + 4);
                continue;
            }

            int size = group.RecordSize;
            if (size == 0)
            {
                // Unsorted: each record is its record id alone (sorted groups are handled above).
                if (ReferenceEquals(group, target))
                {
                    yielded++;
                    yield return new ArraySegment<byte>(buffer, 0, 0);
                }

                continue;
            }

            if (!ReferenceEquals(group, target))
            {
                if (!data.TrySkip(size))
                {
                    EndOfData(atRecordStart: RecordIdSize == 0);
                    yield break;
                }

                continue;
            }

            if (!data.TryRead(buffer, 0, size))
            {
                EndOfData(atRecordStart: RecordIdSize == 0);
                yield break;
            }

            yielded++;
            recordPosition?.Invoke(data.BytesRead - size);
            yield return new ArraySegment<byte>(buffer, 0, size);
        }

        // A finalized sorted group has no other record in its data: bytes after the declared
        // last one contradict the count and would otherwise be dropped unseen.
        if (File.IsFinalized && RecordIdSize == 0 && !target.IsVariableLengthSignalData && data.TryRead(id, 0, 1))
        {
            throw Mdf4FormatException.At(target.Offset, $"Channel group declares {limit} records, the data holds more");
        }
    }
}
