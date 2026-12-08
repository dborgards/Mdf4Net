using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace Mdf4Net.Internal;

/// <summary>
/// Turns a data link (DT, SD, DZ, DL or HL) into the logical byte stream it describes, one
/// chunk at a time, so that a recording larger than memory can be read.
/// </summary>
internal static class DataChain
{
    private const int SliceSize = 1024 * 1024;

    public static IEnumerable<ArraySegment<byte>> Enumerate(BlockReader reader, long link, string leafId, bool mayHaveIncompleteTail = false)
    {
        foreach (BlockHeader header in Blocks(reader, link, leafId, mayHaveIncompleteTail))
        {
            foreach (ArraySegment<byte> chunk in ReadLeaf(reader, header, leafId, 0, long.MaxValue))
            {
                yield return chunk;
            }
        }
    }

    internal static IEnumerable<BlockHeader> Blocks(BlockReader reader, long link, string leafId, bool mayHaveIncompleteTail = false)
    {
        if (link == 0)
        {
            yield break;
        }

        var visited = new HashSet<long>();
        BlockHeader first = reader.ReadHeader(link);
        if (first.Id == "##HL")
        {
            BlockReader.Visit(visited, link, "HL");
            RawBlock hl = reader.ReadBlock(link, "##HL");
            link = hl.Link(0);
            if (link == 0)
            {
                yield break;
            }

            first = reader.ReadHeader(link);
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
            RawBlock list = reader.ReadBlock(dl, validateLinks: !mayHaveIncompleteTail);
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

                BlockHeader header = reader.ReadHeader(entry, allowTruncated: pending);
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

    internal static IEnumerable<ArraySegment<byte>> ReadLeaf(BlockReader reader, BlockHeader header, string leafId, long skip, long count)
    {
        if (header.Id == leafId)
        {
            long position = header.DataOffset + skip;
            long remaining = Math.Min(header.DataLength - skip, count);
            while (remaining > 0)
            {
                int size = (int)Math.Min(SliceSize, remaining);
                yield return new ArraySegment<byte>(reader.ReadBytes(position, size));
                position += size;
                remaining -= size;
            }

            yield break;
        }

        if (header.Id == "##DZ")
        {
            byte[] data = Inflate(reader, header, leafId);
            yield return new ArraySegment<byte>(data, (int)skip, (int)Math.Min(data.Length - skip, count));
            yield break;
        }

        throw Mdf4FormatException.At(header.Offset, $"Expected {leafId}, DZ or DL data, found {header.Id} (not supported)");
    }

    internal static long LogicalLength(BlockReader reader, BlockHeader header, string leafId)
    {
        if (header.Id == leafId)
        {
            return header.DataLength;
        }

        if (header.Id != "##DZ")
        {
            throw Mdf4FormatException.At(header.Offset, $"Expected {leafId} or DZ data, found {header.Id}");
        }

        return (long)CompressionFields(reader, header, leafId).OriginalLength;
    }

    internal static byte[] Inflate(BlockReader reader, BlockHeader header, string leafId)
    {
        var (zipType, zipParameter, originalLength, dataLength) = CompressionFields(reader, header, leafId);
        byte[] compressed = reader.ReadBytes(header.DataOffset + 24, (int)dataLength);
        byte[] inflated = Zlib.Decompress(compressed, (int)originalLength, header.Offset);
        return zipType == 0 ? inflated : Transposition.Untranspose(inflated, zipParameter > int.MaxValue ? 0 : (int)zipParameter);
    }

    private static (byte ZipType, uint ZipParameter, ulong OriginalLength, ulong DataLength) CompressionFields(BlockReader reader, BlockHeader header, string leafId)
    {
        const int FieldsSize = 24;
        if (header.LinkCount != 0 || header.DataLength < FieldsSize)
        {
            throw Mdf4FormatException.At(header.Offset, "DZ block is malformed");
        }

        byte[] fields = reader.ReadBytes(header.DataOffset, FieldsSize);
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
    {
        _leaves = new DataLeafReader(reader);
        _leafId = leafId;
        foreach (BlockHeader header in DataChain.Blocks(reader, link, leafId, mayHaveIncompleteTail))
        {
            long length = DataChain.LogicalLength(reader, header, leafId);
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

    public long Length { get; }

    public IEnumerable<ArraySegment<byte>> Read(long start, long count)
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
            IEnumerable<ArraySegment<byte>>? chunks = _leaves.Read(header, _leafId, position - offset, take, next - offset);
            if (chunks is null)
            {
                yield break;
            }

            foreach (ArraySegment<byte> bytes in chunks)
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
    private WeakReference<byte[]>? _lastInflated;
    private long _lastInflatedOffset;

    public DataLeafReader(BlockReader reader) => _reader = reader;

    public IEnumerable<ArraySegment<byte>>? Read(BlockHeader header, string id, long skip, long count, long length)
    {
        if (header.Id != "##DZ")
        {
            return DataChain.ReadLeaf(_reader, header, id, skip, count);
        }

        if (_lastInflated is null || _lastInflatedOffset != header.Offset || !_lastInflated.TryGetTarget(out byte[]? data))
        {
            data = DataChain.Inflate(_reader, header, id);
            _lastInflated = new WeakReference<byte[]>(data);
            _lastInflatedOffset = header.Offset;
        }

        // The source may have changed since indexing. Its logical positions are now stale.
        return data.LongLength == length ? new[] { new ArraySegment<byte>(data, (int)skip, (int)count) } : null;
    }
}

/// <summary>Sequential reads across the chunks of a <see cref="DataChain"/>.</summary>
internal sealed class ChunkStream : IDisposable
{
    private readonly IEnumerator<ArraySegment<byte>> _chunks;
    private ArraySegment<byte> _current;
    private int _position;
    private bool _ended;

    public ChunkStream(IEnumerable<ArraySegment<byte>> chunks)
    {
        _chunks = chunks.GetEnumerator();
    }

    /// <summary>True once a read hit the end in the middle of a record (an unfinished file).</summary>
    public bool Truncated { get; private set; }

    public long BytesRead { get; private set; }

    /// <summary>Reads the requested part of a fixed-width record, reporting a short source at its MDF block.</summary>
    public void ReadExactly(byte[] buffer, int offset, int count, long blockOffset)
    {
        if (!TryRead(buffer, offset, count))
        {
            throw Mdf4FormatException.At(blockOffset, "The data ends in the middle of a record");
        }
    }

    /// <summary>Fills the buffer completely, or returns false at the end of the data.</summary>
    public bool TryRead(byte[] buffer, int offset, int count)
    {
        int done = 0;
        while (done < count)
        {
            if (!EnsureData())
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

    public bool TrySkip(long count)
    {
        long done = 0;
        while (done < count)
        {
            if (!EnsureData())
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

    private bool EnsureData()
    {
        while (_current.Array is null || _position >= _current.Count)
        {
            if (_ended || !_chunks.MoveNext())
            {
                _ended = true;
                return false;
            }

            _current = _chunks.Current;
            _position = 0;
        }

        return true;
    }

    public void Dispose() => _chunks.Dispose();
}
