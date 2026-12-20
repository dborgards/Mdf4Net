using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;

namespace Mdf4Net.Internal;

/// <summary>
/// Turns a data link (DT, SD, DZ, DL or HL) into the logical byte stream it describes, one
/// chunk at a time, so that a recording larger than memory can be read.
/// </summary>
internal static class DataChain
{
    private const int SliceSize = 1024 * 1024;

    public static IEnumerable<ArraySegment<byte>> Enumerate(BlockReader reader, long link, string leafId, bool mayHaveIncompleteTail = false)
        => EnumerateAsync(default, reader, link, leafId, mayHaveIncompleteTail).Synchronous();

    internal static async IAsyncEnumerable<ArraySegment<byte>> EnumerateAsync(ReadMode mode, BlockReader reader, long link, string leafId, bool mayHaveIncompleteTail)
    {
        await foreach (BlockHeader header in BlocksAsync(mode, reader, link, leafId, mayHaveIncompleteTail).ConfigureAwait(false))
        {
            await foreach (ArraySegment<byte> chunk in ReadLeafAsync(mode, reader, header, leafId, 0, long.MaxValue).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }
    }

    internal static async IAsyncEnumerable<BlockHeader> BlocksAsync(ReadMode mode, BlockReader reader, long link, string leafId, bool mayHaveIncompleteTail = false)
    {
        if (link == 0)
        {
            yield break;
        }

        var visited = new HashSet<long>();
        BlockHeader first = await reader.ReadHeaderAsync(mode, link).ConfigureAwait(false);
        if (first.Id == "##HL")
        {
            BlockReader.Visit(visited, link, "HL");
            RawBlock hl = await reader.ReadBlockAsync(mode, link, "##HL").ConfigureAwait(false);
            link = hl.Link(0);
            if (link == 0)
            {
                yield break;
            }

            first = await reader.ReadHeaderAsync(mode, link).ConfigureAwait(false);
        }

        if (first.Id != "##DL")
        {
            BlockReader.Visit(visited, first.Offset, first.Id);
            yield return first;
            yield break;
        }

        long dl = link;
        while (dl != 0)
        {
            BlockReader.Visit(visited, dl, "DL");
            RawBlock list = await reader.ReadBlockAsync(mode, dl, validateLinks: !mayHaveIncompleteTail).ConfigureAwait(false);
            if (list.Id != "##DL")
            {
                throw Mdf4FormatException.At(dl, $"Expected a ##DL block, found {list.Id}");
            }

            uint count = list.U32(4);
            if (count > list.Links.Length - 1)
            {
                throw Mdf4FormatException.At(dl, $"DL block lists {count} data blocks but has {list.Links.Length - 1} links");
            }

            for (int i = 1; i <= count; i++)
            {
                mode.Token.ThrowIfCancellationRequested();
                long entry = list.Links[i];
                if (entry == 0)
                {
                    continue;
                }

                // This writer publishes a single-entry list immediately before appending its
                // payload. An interrupted append may leave only that list or part of the leaf.
                bool pending = mayHaveIncompleteTail && count == 1 && list.Link(0) == 0
                    && entry == MetadataBuilder.Align(dl + list.Header.Length);
                if (pending && entry > reader.FileLength - BlockReader.HeaderSize)
                {
                    yield break;
                }

                BlockHeader header = await reader.ReadHeaderAsync(mode, entry, allowTruncated: pending).ConfigureAwait(false);
                if (pending && (header.Id == leafId || header.Id == "##DZ") && header.LinkCount == 0
                    && header.Length > reader.FileLength - entry)
                {
                    yield break;
                }

                BlockReader.Visit(visited, header.Offset, header.Id);
                yield return header;
            }

            dl = list.Link(0);
        }
    }

    internal static async IAsyncEnumerable<ArraySegment<byte>> ReadLeafAsync(ReadMode mode, BlockReader reader, BlockHeader header, string leafId, long skip, long count, byte[]? inflated = null)
    {
        if (header.Id == leafId)
        {
            long position = header.DataOffset + skip;
            long remaining = Math.Min(header.DataLength - skip, count);
            while (remaining > 0)
            {
                int size = (int)Math.Min(SliceSize, remaining);
                yield return new ArraySegment<byte>(await reader.ReadBytesAsync(mode, position, size).ConfigureAwait(false));
                position += size;
                remaining -= size;
            }

            yield break;
        }

        if (header.Id == "##DZ")
        {
            byte[] data = inflated ?? await InflateAsync(mode, reader, header, leafId).ConfigureAwait(false);
            yield return new ArraySegment<byte>(data, (int)skip, (int)Math.Min(data.Length - skip, count));
            yield break;
        }

        throw Mdf4FormatException.At(header.Offset, $"Expected {leafId}, DZ or DL data, found {header.Id} (not supported)");
    }

    internal static async ValueTask<long> LogicalLengthAsync(ReadMode mode, BlockReader reader, BlockHeader header, string leafId)
    {
        if (header.Id == leafId)
        {
            return header.DataLength;
        }

        if (header.Id != "##DZ")
        {
            throw Mdf4FormatException.At(header.Offset, $"Expected {leafId} or DZ data, found {header.Id}");
        }

        return (long)(await CompressionFieldsAsync(mode, reader, header, leafId).ConfigureAwait(false)).OriginalLength;
    }

    internal static async ValueTask<byte[]> InflateAsync(ReadMode mode, BlockReader reader, BlockHeader header, string leafId)
    {
        var (zipType, zipParameter, originalLength, dataLength) = await CompressionFieldsAsync(mode, reader, header, leafId).ConfigureAwait(false);
        byte[] compressed = await reader.ReadBytesAsync(mode, header.DataOffset + 24, (int)dataLength).ConfigureAwait(false);
        byte[] inflated = Zlib.Decompress(compressed, (int)originalLength, header.Offset, mode.Token);
        return zipType == 0 ? inflated : Transposition.Untranspose(inflated, zipParameter > int.MaxValue ? 0 : (int)zipParameter, mode.Token);
    }

    private static async ValueTask<(byte ZipType, uint ZipParameter, ulong OriginalLength, ulong DataLength)> CompressionFieldsAsync(ReadMode mode, BlockReader reader, BlockHeader header, string leafId)
    {
        const int FieldsSize = 24;
        if (header.LinkCount != 0 || header.DataLength < FieldsSize)
        {
            throw Mdf4FormatException.At(header.Offset, "DZ block is malformed");
        }

        byte[] fields = await reader.ReadBytesAsync(mode, header.DataOffset, FieldsSize).ConfigureAwait(false);
        string original = "##" + Encoding.ASCII.GetString(fields, 0, 2);
        byte zipType = fields[2];
        uint zipParameter = BinaryPrimitives.ReadUInt32LittleEndian(fields.AsSpan(4, 4));
        ulong originalLength = BinaryPrimitives.ReadUInt64LittleEndian(fields.AsSpan(8, 8));
        ulong dataLength = BinaryPrimitives.ReadUInt64LittleEndian(fields.AsSpan(16, 8));

        if (original != leafId)
        {
            throw Mdf4FormatException.At(header.Offset, $"DZ block compresses a {original} block where {leafId} was expected");
        }

        if (originalLength > (ulong)reader.Options.MaxDecompressedBlockSize)
        {
            throw Mdf4FormatException.At(header.Offset, $"DZ block declares {originalLength} bytes, more than MaxDecompressedBlockSize");
        }

        ulong maxCompressed = (ulong)reader.Options.MaxDecompressedBlockSize + ((ulong)reader.Options.MaxDecompressedBlockSize / 8) + 1024;
        if (dataLength > (ulong)(header.DataLength - FieldsSize) || dataLength > maxCompressed || dataLength > int.MaxValue)
        {
            throw Mdf4FormatException.At(header.Offset, "DZ block data length exceeds the block");
        }

        if (zipType is not (0 or 1))
        {
            throw Mdf4FormatException.At(header.Offset, $"DZ zip type {zipType} is not supported");
        }

        return (zipType, zipParameter, originalLength, dataLength);
    }
}

/// <summary>Logical byte positions of a data chain, built without reading or inflating its payloads.</summary>
internal sealed class DataIndex
{
    private readonly DataLeafReader _leaves;
    private readonly string _leafId;
    private readonly List<(long Start, BlockHeader Block)> _blocks = new();

    public DataIndex(BlockReader reader, long link, string leafId, bool mayHaveIncompleteTail = false)
        : this(reader, leafId)
    {
        BuildAsync(default, reader, link, mayHaveIncompleteTail).Completed();
    }

    private DataIndex(BlockReader reader, string leafId)
    {
        _leaves = new DataLeafReader(reader);
        _leafId = leafId;
    }

    internal static async ValueTask<DataIndex> CreateAsync(ReadMode mode, BlockReader reader, long link, string leafId, bool mayHaveIncompleteTail)
    {
        var index = new DataIndex(reader, leafId);
        await index.BuildAsync(mode, reader, link, mayHaveIncompleteTail).ConfigureAwait(false);
        return index;
    }

    private async ValueTask BuildAsync(ReadMode mode, BlockReader reader, long link, bool mayHaveIncompleteTail)
    {
        await foreach (BlockHeader header in DataChain.BlocksAsync(mode, reader, link, _leafId, mayHaveIncompleteTail).ConfigureAwait(false))
        {
            long length = await DataChain.LogicalLengthAsync(mode, reader, header, _leafId).ConfigureAwait(false);
            if (length > long.MaxValue - Length)
            {
                throw Mdf4FormatException.At(header.Offset, "Logical data length exceeds Int64");
            }

            if (length != 0)
            {
                _blocks.Add((Length, header));
                Length += length;
            }
        }
    }

    public long Length { get; private set; }

    public IEnumerable<ArraySegment<byte>> Read(long start, long count)
        => ReadAsync(default, start, count).Synchronous();

    internal async IAsyncEnumerable<ArraySegment<byte>> ReadAsync(ReadMode mode, long start, long count)
    {
        if (start >= Length || count == 0)
        {
            yield break;
        }

        int low = 0;
        int high = _blocks.Count;
        while (low + 1 < high)
        {
            int middle = low + ((high - low) / 2);
            if (_blocks[middle].Start <= start)
            {
                low = middle;
            }
            else
            {
                high = middle;
            }
        }

        for (int i = low; i < _blocks.Count && count > 0; i++)
        {
            var (offset, header) = _blocks[i];
            long next = i + 1 < _blocks.Count ? _blocks[i + 1].Start : Length;
            long position = Math.Max(offset, start);
            long take = Math.Min(count, next - position);
            var chunks = await _leaves.ReadAsync(mode, header, _leafId, position - offset, take, next - offset).ConfigureAwait(false);
            if (chunks is null)
            {
                yield break;
            }

            await foreach (ArraySegment<byte> bytes in chunks.ConfigureAwait(false))
            {
                yield return bytes;
            }

            count -= take;
        }
    }
}

/// <summary>Reuses the last inflated block for adjacent range reads without retaining it strongly.</summary>
internal sealed class DataLeafReader
{
    private readonly BlockReader _reader;
    // Publish offset and data together. Concurrent range reads can inflate different leaves.
    private sealed record CachedLeaf(long Offset, WeakReference<byte[]> Bytes);
    private volatile CachedLeaf? _lastInflated;

    public DataLeafReader(BlockReader reader) => _reader = reader;

    public async ValueTask<IAsyncEnumerable<ArraySegment<byte>>?> ReadAsync(ReadMode mode, BlockHeader header, string id, long skip, long count, long length)
    {
        if (header.Id != "##DZ")
        {
            return DataChain.ReadLeafAsync(mode, _reader, header, id, skip, count);
        }

        var cached = _lastInflated;
        if (cached is null || cached.Offset != header.Offset || !cached.Bytes.TryGetTarget(out byte[]? data))
        {
            data = await DataChain.InflateAsync(mode, _reader, header, id).ConfigureAwait(false);
            mode.Token.ThrowIfCancellationRequested();
            if (data.LongLength == length)
                _lastInflated = new CachedLeaf(header.Offset, new WeakReference<byte[]>(data));
        }

        // The source may have changed since indexing. Its logical positions are now stale.
        return data.LongLength == length ? DataChain.ReadLeafAsync(mode, _reader, header, id, skip, count, data) : null;
    }
}

/// <summary>Complete records within a single buffer. A variable-length or virtual record forms its own batch.</summary>
internal readonly struct RecordBatch(ArraySegment<byte> bytes, int count = 1)
{
    internal int Count => count;

    internal ArraySegment<byte> this[int index]
    {
        get
        {
            int width = bytes.Count / count;
            return new ArraySegment<byte>(bytes.Array!, bytes.Offset + index * width, width);
        }
    }

    internal static IEnumerable<ArraySegment<byte>> Records(IAsyncEnumerable<RecordBatch> batches)
    {
        foreach (var batch in batches.Synchronous())
            for (int i = 0; i < batch.Count; i++)
                yield return batch[i];
    }
}

/// <summary>Sequential reads across the chunks of a <see cref="DataChain"/>.</summary>
internal sealed class ChunkStream : IDisposable, IAsyncDisposable
{
    private readonly IEnumerator<ArraySegment<byte>>? _chunks;
    private readonly IAsyncEnumerator<ArraySegment<byte>>? _asyncChunks;
    private ArraySegment<byte> _current;
    private int _position;
    private bool _ended;

    public ChunkStream(IEnumerable<ArraySegment<byte>> chunks)
    {
        _chunks = chunks.GetEnumerator();
    }

    public ChunkStream(IAsyncEnumerable<ArraySegment<byte>> chunks)
    {
        _asyncChunks = chunks.GetAsyncEnumerator();
    }

    /// <summary>True once a read hit the end in the middle of a record (an unfinished file).</summary>
    public bool Truncated { get; private set; }

    public long BytesRead { get; private set; }

    // Consume complete rows already in memory together. The normal read handles a row split
    // over chunks, including the first row after a refill.
    internal bool TryTakeRows(int width, long remaining, out RecordBatch batch)
    {
        int rows = (int)Math.Min((_current.Count - _position) / width, remaining);
        if (rows == 0)
        {
            batch = default;
            return false;
        }

        int bytes = rows * width;
        batch = new RecordBatch(new ArraySegment<byte>(_current.Array!, _current.Offset + _position, bytes), rows);
        _position += bytes;
        BytesRead += bytes;
        return true;
    }

    /// <summary>Reads the requested part of a fixed-width record, reporting a short source at its MDF block.</summary>
    public async ValueTask ReadExactlyAsync(byte[] buffer, int offset, int count, long blockOffset)
    {
        if (!await TryReadAsync(buffer, offset, count).ConfigureAwait(false))
        {
            throw Mdf4FormatException.At(blockOffset, "The data ends in the middle of a record");
        }
    }

    /// <summary>Fills the buffer completely, or returns false at the end of the data.</summary>
    public bool TryRead(byte[] buffer, int offset, int count) => TryReadAsync(buffer, offset, count).Completed();

    public ValueTask<bool> TryReadAsync(byte[] buffer, int offset, int count)
    {
        if (count > 0 && _current.Count - _position >= count)
        {
            Buffer.BlockCopy(_current.Array!, _current.Offset + _position, buffer, offset, count);
            _position += count;
            BytesRead += count;
            return new ValueTask<bool>(true);
        }

        return ReadAcrossChunksAsync(buffer, offset, count);
    }

    private async ValueTask<bool> ReadAcrossChunksAsync(byte[] buffer, int offset, int count)
    {
        int done = 0;
        while (done < count)
        {
            if (!await EnsureDataAsync().ConfigureAwait(false))
            {
                if (done > 0)
                {
                    Truncated = true;
                }

                return false;
            }

            int take = Math.Min(count - done, _current.Count - _position);
            Buffer.BlockCopy(_current.Array!, _current.Offset + _position, buffer, offset + done, take);
            _position += take;
            done += take;
            BytesRead += take;
        }

        return true;
    }

    public bool TrySkip(long count) => TrySkipAsync(count).Completed();

    public async ValueTask<bool> TrySkipAsync(long count)
    {
        long done = 0;
        while (done < count)
        {
            if (!await EnsureDataAsync().ConfigureAwait(false))
            {
                if (done > 0)
                {
                    Truncated = true;
                }

                return false;
            }

            int take = (int)Math.Min(count - done, _current.Count - _position);
            _position += take;
            done += take;
            BytesRead += take;
        }

        return true;
    }

    private async ValueTask<bool> EnsureDataAsync()
    {
        while (_current.Array is null || _position >= _current.Count)
        {
            if (_ended || !(_chunks?.MoveNext() ?? await _asyncChunks!.MoveNextAsync().ConfigureAwait(false)))
            {
                _ended = true;
                return false;
            }

            _current = _chunks?.Current ?? _asyncChunks!.Current;
            _position = 0;
        }

        return true;
    }

    public void Dispose() => DisposeAsync().Completed();

    public ValueTask DisposeAsync()
    {
        _chunks?.Dispose();
        return _asyncChunks?.DisposeAsync() ?? default;
    }
}
