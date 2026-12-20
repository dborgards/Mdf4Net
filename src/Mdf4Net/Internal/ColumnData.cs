using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Mdf4Net.Internal;

/// <summary>Indexes the value and invalidation blocks in a channel group's MDF 4.20 data list.</summary>
internal sealed class ColumnData
{
    private const byte EqualLength = 1;
    private const byte HasTimeValues = 1 << 1;
    private const byte HasAngleValues = 1 << 2;
    private const byte HasDistanceValues = 1 << 3;
    internal const byte HasInvalidationLinks = 1 << 7;

    private readonly BlockReader _reader;
    private readonly DataLeafReader _values;
    private readonly DataLeafReader _invalidation;
    private readonly int _valueSize;
    private readonly int _invalidationSize;
    private readonly List<ColumnChunk> _chunks = new();

    private readonly record struct ColumnChunk(long Start, BlockHeader Values, BlockHeader? Invalidation);

    private readonly string _valueId;
    private readonly string _invalidId;

    internal static async ValueTask<ColumnData> CreateAsync(ReadMode mode, Mdf4ChannelGroup group, Mdf4SampleReduction? reduction = null, long? componentLink = null)
    {
        var columns = new ColumnData(group, reduction);
        await columns.BuildAsync(mode, reduction?.DataLink ?? componentLink ?? group.DataGroup.DataLink).ConfigureAwait(false);
        return columns;
    }

    private ColumnData(Mdf4ChannelGroup group, Mdf4SampleReduction? reduction)
    {
        Mdf4DataGroup dataGroup = group.DataGroup;
        _reader = dataGroup.File.Reader;
        _values = new DataLeafReader(_reader);
        _invalidation = new DataLeafReader(_reader);
        _valueId = reduction == null ? "##DV" : "##RV";
        _invalidId = reduction == null ? "##DI" : "##RI";
        _valueSize = (int)group.DataBytes * (reduction == null ? 1 : 3);
        _invalidationSize = reduction is { HasInvalidation: false } ? 0 : (int)group.InvalidationBytes;
        if (dataGroup.File.Version < 420 || dataGroup.IsUnsorted || group.IsVariableLengthSignalData || _valueSize == 0)
        {
            throw Mdf4FormatException.At(group.Offset, "An LD data list requires a sorted MDF 4.20 or later channel group with stored values");
        }
    }

    private async ValueTask BuildAsync(ReadMode mode, long first)
    {
        var visited = new HashSet<long>();
        ulong? previousEqualCount = null;
        for (long link = first; link != 0;)
        {
            BlockReader.Visit(visited, link, "LD");
            RawBlock list = await _reader.ReadBlockAsync(mode, link, "##LD").ConfigureAwait(false);
            int count = CheckList(list, out bool hasInvalidation);
            ulong? equalCount = (list.U8(0) & EqualLength) != 0 ? list.U64(8) : null;
            if (equalCount.HasValue && previousEqualCount.HasValue && equalCount != previousEqualCount)
            {
                throw Mdf4FormatException.At(list.Offset, "LD equal sample count changes between consecutive lists");
            }

            for (int i = 0; i < count; i++)
            {
                if (!equalCount.HasValue && list.U64(8 + i * 8) != (ulong)Count)
                {
                    throw Mdf4FormatException.At(list.Offset, "LD sample offset disagrees with the preceding value blocks");
                }

                long valuesLink = list.Link(1 + i);
                if (valuesLink == 0)
                {
                    throw Mdf4FormatException.At(list.Offset, "An LD entry is missing its value block");
                }

                BlockReader.Visit(visited, valuesLink, _valueId.Substring(2));
                long invalidLink = hasInvalidation ? list.Link(1 + count + i) : 0;
                long firstSample = Count;
                await AddChunkAsync(mode, valuesLink, invalidLink).ConfigureAwait(false);
                if (equalCount.HasValue)
                {
                    ulong samples = (ulong)(Count - firstSample);
                    bool last = i == count - 1 && list.Link(0) == 0;
                    if (samples > equalCount.Value || (!last && samples != equalCount.Value))
                    {
                        throw Mdf4FormatException.At(list.Offset, "LD equal sample count disagrees with its value block");
                    }
                }
            }

            previousEqualCount = equalCount;
            link = list.Link(0);
        }
    }

    public long Count { get; private set; }

    public async IAsyncEnumerable<ArraySegment<byte>> ReadAsync(ReadMode mode, long start, long count)
    {
        if (start >= Count || count == 0)
        {
            yield break;
        }

        var record = new byte[_valueSize + _invalidationSize];
        for (int i = FindChunk(start); i < _chunks.Count && count > 0; i++)
        {
            ColumnChunk chunk = _chunks[i];
            long end = i + 1 == _chunks.Count ? Count : _chunks[i + 1].Start;
            long records = end - chunk.Start;
            long skip = Math.Max(0, start - chunk.Start);
            long take = Math.Min(count, records - skip);
            await using ChunkStream values = await OpenPayloadAsync(mode, _values, chunk.Values, _valueId, skip, take, records, _valueSize).ConfigureAwait(false);
            await using ChunkStream? invalidation = chunk.Invalidation is BlockHeader flags
                ? await OpenPayloadAsync(mode, _invalidation, flags, _invalidId, skip, take, records, _invalidationSize).ConfigureAwait(false) : null;
            if (invalidation is null)
            {
                Array.Clear(record, _valueSize, _invalidationSize);
            }

            for (long j = 0; j < take; j++)
            {
                mode.Token.ThrowIfCancellationRequested();
                await values.ReadExactlyAsync(record, 0, _valueSize, chunk.Values.Offset).ConfigureAwait(false);
                if (invalidation != null)
                    await invalidation.ReadExactlyAsync(record, _valueSize, _invalidationSize, chunk.Invalidation!.Value.Offset).ConfigureAwait(false);
                yield return new ArraySegment<byte>(record);
            }

            count -= take;
        }
    }

    private static async ValueTask<ChunkStream> OpenPayloadAsync(ReadMode mode, DataLeafReader leaf, BlockHeader block, string id, long skip, long take, long records, int width)
    {
        var chunks = await leaf.ReadAsync(mode, block, id, skip * width, take * width, records * width).ConfigureAwait(false);
        return new ChunkStream(chunks ?? throw Mdf4FormatException.At(block.Offset, "Column block length changed since the data was indexed"));
    }

    private static int CheckList(RawBlock list, out bool hasInvalidation)
    {
        byte flags = list.U8(0);
        hasInvalidation = (list.U8(3) & HasInvalidationLinks) != 0;
        uint count = list.U32(4);
        if (list.Links.LongLength != 1L + (hasInvalidation ? 2L : 1L) * count)
        {
            throw Mdf4FormatException.At(list.Offset, $"LD block lists {count} data blocks but has {list.Links.Length} links");
        }

        // The byte lengths of the leaves determine record positions. Validate that the list
        // holds its index and any advertised synchronization values before following its links.
        long entries = (flags & EqualLength) != 0 ? 1 : count;
        entries += (flags & HasTimeValues) != 0 ? count : 0;
        entries += (flags & HasAngleValues) != 0 ? count : 0;
        entries += (flags & HasDistanceValues) != 0 ? count : 0;
        if (list.Data.LongLength < 8 + 8 * entries)
        {
            throw Mdf4FormatException.At(list.Offset, "LD block is missing its declared index or synchronization values");
        }

        return (int)count;
    }

    private async ValueTask AddChunkAsync(ReadMode mode, long valuesLink, long invalidLink)
    {
        BlockHeader values = await _reader.ReadHeaderAsync(mode, valuesLink).ConfigureAwait(false);
        long valueLength = await LeafLengthAsync(mode, values, _valueId).ConfigureAwait(false);
        long records = valueLength / _valueSize;
        if (valueLength % _valueSize != 0 || records > long.MaxValue - Count)
        {
            throw Mdf4FormatException.At(valuesLink, $"{_valueId} data does not hold a representable number of complete records");
        }

        BlockHeader? invalidation = null;
        if (invalidLink != 0)
        {
            BlockHeader flags = await _reader.ReadHeaderAsync(mode, invalidLink).ConfigureAwait(false);
            long length = await LeafLengthAsync(mode, flags, _invalidId).ConfigureAwait(false);
            if (_invalidationSize == 0 || length % _invalidationSize != 0 || length / _invalidationSize != records)
            {
                throw Mdf4FormatException.At(invalidLink, $"{_invalidId} data does not match the record count of its {_valueId.Substring(2)} data");
            }

            invalidation = flags;
        }

        if (records != 0)
        {
            _chunks.Add(new ColumnChunk(Count, values, invalidation));
            Count += records;
        }
    }

    private ValueTask<long> LeafLengthAsync(ReadMode mode, BlockHeader block, string id)
    {
        if (block.LinkCount != 0)
        {
            throw Mdf4FormatException.At(block.Offset, $"{block.Id} data block must not have links");
        }

        return DataChain.LogicalLengthAsync(mode, _reader, block, id);
    }

    private int FindChunk(long start)
    {
        int low = 0;
        int high = _chunks.Count;
        while (low + 1 < high)
        {
            int middle = low + (high - low) / 2;
            if (_chunks[middle].Start <= start)
            {
                low = middle;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }
}
