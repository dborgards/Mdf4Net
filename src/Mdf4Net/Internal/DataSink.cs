using System;
using System.Buffers.Binary;
using System.Text;

namespace Mdf4Net.Internal;

internal readonly record struct DataPayload(string Id, byte[] Prefix, byte[] Data, int Count);

/// <summary>
/// Record or signal data written as a sequence of DT/SD/RD blocks or DV/DI pairs, with DZ blocks
/// for compressed payloads. Each list entry is linked as it is written.
/// </summary>
internal sealed class DataSink
{
    private readonly Mdf4Writer _writer;
    private readonly string _blockId;
    private readonly Mdf4Compression _compression;
    private readonly int _recordSize;
    private readonly int _columnValueSize;
    private readonly byte[] _buffer;
    private readonly Action? _beforeBlock;
    private int _used;
    private long _flushed;

    /// <summary>Creates an empty stream that writes its blocks through <paramref name="writer"/>.</summary>
    /// <param name="writer">Where blocks go.</param>
    /// <param name="blockId">"##DT", "##SD" or "##RD".</param>
    /// <param name="compression">Compression of the blocks.</param>
    /// <param name="blockSize">Target uncompressed bytes per block.</param>
    /// <param name="recordSize">
    /// For record data, the record size: blocks then hold whole records, and the transposition
    /// uses it as its column count. Zero for signal data.
    /// </param>
    /// <param name="beforeBlock">Publishes any signal data needed by the records.</param>
    /// <param name="columnValueSize">Bytes per value record for LD storage. Zero for DT or SD storage.</param>
    public DataSink(Mdf4Writer writer, string blockId, Mdf4Compression compression, int blockSize, int recordSize, Action? beforeBlock = null, int columnValueSize = 0)
    {
        _writer = writer;
        _blockId = blockId;
        _compression = compression;
        _recordSize = recordSize;
        _columnValueSize = columnValueSize;
        _beforeBlock = beforeBlock;
        int capacity = recordSize > 0 ? Math.Max(recordSize, blockSize / recordSize * recordSize) : blockSize;
        _buffer = new byte[capacity];
    }

    /// <summary>Total bytes appended so far: the logical offset of the next append.</summary>
    public long Length => _flushed + _used;

    public long NextLinkPosition { get; set; }

    public void Append(ReadOnlySpan<byte> data)
    {
        if (_used + data.Length > _buffer.Length)
        {
            FlushBlock();
        }

        if (data.Length > _buffer.Length)
        {
            // An entry larger than a block (a big VLSD value) gets a block of its own.
            byte[] large = data.ToArray();
            WriteBlock(large, large.Length);
            return;
        }

        data.CopyTo(_buffer.AsSpan(_used));
        _used += data.Length;
    }

    public void Append(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second)
    {
        if (_used + first.Length + second.Length > _buffer.Length)
        {
            FlushBlock();
        }

        if (first.Length + second.Length > _buffer.Length)
        {
            var large = new byte[first.Length + second.Length];
            first.CopyTo(large);
            second.CopyTo(large.AsSpan(first.Length));
            WriteBlock(large, large.Length);
            return;
        }

        first.CopyTo(_buffer.AsSpan(_used));
        second.CopyTo(_buffer.AsSpan(_used + first.Length));
        _used += first.Length + second.Length;
    }

    public void FlushBlock()
    {
        if (_used == 0)
        {
            return;
        }

        WriteBlock(_buffer, _used);
        _used = 0;
    }

    private void WriteBlock(byte[] data, int count)
    {
        // The bookkeeping moves only once the block is in the file, so that a write that fails
        // (disk full, I/O error) leaves the sink as it was and a later attempt writes it again.
        _beforeBlock?.Invoke();
        NextLinkPosition = AppendBlock(data, count);
        _flushed += count;
    }

    private long AppendBlock(byte[] data, int count)
    {
        if (_columnValueSize == 0)
        {
            DataPayload payload = Encode(_blockId, data, count, _recordSize);
            return _writer.AppendDataBlock(NextLinkPosition, _flushed == 0, _flushed, payload.Id, payload.Prefix, payload.Data, payload.Count);
        }

        int records = count / _recordSize;
        int valueSize = _columnValueSize;
        int invalidationSize = _recordSize - valueSize;
        long sampleOffset = _flushed / _recordSize;
        if (invalidationSize == 0)
        {
            return _writer.AppendColumnDataBlock(NextLinkPosition, sampleOffset, Encode("##DV", data, count, valueSize), null);
        }

        var values = new byte[records * valueSize];
        var invalidation = new byte[records * invalidationSize];
        for (int i = 0; i < records; i++)
        {
            int start = i * _recordSize;
            Buffer.BlockCopy(data, start, values, i * valueSize, valueSize);
            Buffer.BlockCopy(data, start + valueSize, invalidation, i * invalidationSize, invalidationSize);
        }

        return _writer.AppendColumnDataBlock(NextLinkPosition, sampleOffset,
            Encode("##DV", values, values.Length, valueSize), Encode("##DI", invalidation, invalidation.Length, invalidationSize));
    }

    private DataPayload Encode(string id, byte[] data, int count, int columns)
    {
        if (_compression == Mdf4Compression.None)
        {
            return new DataPayload(id, Array.Empty<byte>(), data, count);
        }

        byte[] source = data;
        int zipParameter = 0;
        byte zipType = 0;
        if (_compression == Mdf4Compression.TransposedDeflate && columns > 1)
        {
            source = Transposition.Transpose(data, 0, count, columns);
            zipParameter = columns;
            zipType = 1;
        }

        byte[] compressed = Zlib.Compress(source, 0, count);
        var fields = new byte[24];
        Encoding.ASCII.GetBytes(id, 2, 2, fields, 0);
        fields[2] = zipType;
        BinaryPrimitives.WriteUInt32LittleEndian(fields.AsSpan(4, 4), (uint)zipParameter);
        BinaryPrimitives.WriteUInt64LittleEndian(fields.AsSpan(8, 8), (ulong)count);
        BinaryPrimitives.WriteUInt64LittleEndian(fields.AsSpan(16, 8), (ulong)compressed.Length);
        return new DataPayload("##DZ", fields, compressed, compressed.Length);
    }
}
