using System;
using System.Buffers.Binary;
using System.Text;

namespace Mdf4Net.Internal;

/// <summary>
/// A logical byte stream (record data or signal data) written as a sequence of DT/SD blocks, or
/// DZ blocks when compressed. Each block is linked as it is written.
/// </summary>
internal sealed class DataSink
{
    private readonly Mdf4Writer _writer;
    private readonly string _blockId;
    private readonly Mdf4Compression _compression;
    private readonly int _columns;
    private readonly byte[] _buffer;
    private readonly Action? _beforeBlock;
    private int _used;
    private long _flushed;

    /// <summary>Creates an empty stream that writes its blocks through <paramref name="writer"/>.</summary>
    /// <param name="writer">Where blocks go.</param>
    /// <param name="blockId">"##DT" or "##SD".</param>
    /// <param name="compression">Compression of the blocks.</param>
    /// <param name="blockSize">Target uncompressed bytes per block.</param>
    /// <param name="recordSize">
    /// For record data, the record size: blocks then hold whole records, and the transposition
    /// uses it as its column count. Zero for signal data.
    /// </param>
    /// <param name="beforeBlock">Publishes any signal data needed by the records.</param>
    public DataSink(Mdf4Writer writer, string blockId, Mdf4Compression compression, int blockSize, int recordSize, Action? beforeBlock = null)
    {
        _writer = writer;
        _blockId = blockId;
        _compression = compression;
        _columns = recordSize;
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

    private bool UsesTransposition => _compression == Mdf4Compression.TransposedDeflate && _columns > 1;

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
        if (_compression == Mdf4Compression.None)
        {
            return _writer.AppendDataBlock(NextLinkPosition, _flushed == 0, _flushed, _blockId, Array.Empty<byte>(), data, count);
        }

        byte[] source = data;
        int zipParameter = 0;
        byte zipType = 0;
        if (UsesTransposition)
        {
            source = Transposition.Transpose(data, 0, count, _columns);
            zipParameter = _columns;
            zipType = 1;
        }

        byte[] compressed = Zlib.Compress(source, 0, count);
        var fields = new byte[24];
        Encoding.ASCII.GetBytes(_blockId, 2, 2, fields, 0);
        fields[2] = zipType;
        BinaryPrimitives.WriteUInt32LittleEndian(fields.AsSpan(4, 4), (uint)zipParameter);
        BinaryPrimitives.WriteUInt64LittleEndian(fields.AsSpan(8, 8), (ulong)count);
        BinaryPrimitives.WriteUInt64LittleEndian(fields.AsSpan(16, 8), (ulong)compressed.Length);
        return _writer.AppendDataBlock(NextLinkPosition, _flushed == 0, _flushed, "##DZ", fields, compressed, compressed.Length);
    }
}
