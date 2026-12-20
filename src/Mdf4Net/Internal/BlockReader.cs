using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Mdf4Net.Internal;

internal readonly struct BlockHeader
{
    public BlockHeader(long offset, string id, long length, long linkCount)
    {
        Offset = offset;
        Id = id;
        Length = length;
        LinkCount = linkCount;
    }

    public long Offset { get; }

    public string Id { get; }

    public long Length { get; }

    public long LinkCount { get; }

    public long DataOffset => Offset + 24 + (LinkCount * 8);

    public long DataLength => Length - 24 - (LinkCount * 8);
}

/// <summary>A metadata block read completely into memory.</summary>
internal sealed class RawBlock
{
    public RawBlock(BlockHeader header, long[] links, byte[] data)
    {
        Header = header;
        Links = links;
        Data = data;
    }

    public BlockHeader Header { get; }

    public long Offset => Header.Offset;

    public string Id => Header.Id;

    public long[] Links { get; }

    public byte[] Data { get; }

    public long Link(int index) => index < Links.Length ? Links[index] : 0;

    public ReadOnlySpan<byte> DataAt(int offset, int length)
    {
        if (offset < 0 || length < 0 || offset + length > Data.Length)
        {
            throw Mdf4FormatException.At(Offset, $"{Id} block is too short: needs {offset + length} data bytes, has {Data.Length}");
        }

        return Data.AsSpan(offset, length);
    }

    public byte U8(int offset) => DataAt(offset, 1)[0];

    public ushort U16(int offset) => BinaryPrimitives.ReadUInt16LittleEndian(DataAt(offset, 2));

    public short I16(int offset) => BinaryPrimitives.ReadInt16LittleEndian(DataAt(offset, 2));

    public uint U32(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(DataAt(offset, 4));

    public ulong U64(int offset) => BinaryPrimitives.ReadUInt64LittleEndian(DataAt(offset, 8));

    public double F64(int offset) => BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(DataAt(offset, 8)));

    public bool HasData(int offset, int length) => offset + length <= Data.Length;
}

/// <summary>
/// Reads blocks from the underlying stream, validating every header against the file before
/// trusting a length or a count from it.
/// </summary>
internal sealed class BlockReader
{
    public const int HeaderSize = 24;
    public const int IdentificationSize = 64;

    private readonly Stream _stream;
    private readonly SemaphoreSlim _position = new(1, 1);

    public BlockReader(Stream stream, Mdf4ReaderOptions options)
    {
        _stream = stream;
        Options = options;
        FileLength = stream.Length;
    }

    public Mdf4ReaderOptions Options { get; }

    public long FileLength { get; }

    public bool IsUnfinalized { get; set; }

    public bool MayHaveIncompleteDataTail { get; set; }

    // Blocks that may be referenced many times (texts, sources, conversions) are parsed once per
    // file. Without this, a file whose blocks link to shared successors makes the parse
    // exponential in its depth while the file itself stays small.
    public Dictionary<long, TextContent> Texts { get; } = new();

    public Dictionary<long, Mdf4SourceInformation> Sources { get; } = new();

    public Dictionary<long, Mdf4Conversion> Conversions { get; } = new();

    /// <summary>Conversions being parsed right now, to detect a reference cycle.</summary>
    public HashSet<long> ActiveConversions { get; } = new();

    /// <summary>
    /// Loaded variable-length signal data, by data link (SD/DZ/DL/HL) or by VLSD channel group
    /// offset: channels that share signal data share one array.
    /// </summary>
    public Dictionary<long, byte[]> SignalData { get; } = new();

    // Completing a recording can stop partway through replacing the eight-byte signature.
    // A surviving prefix of MDF followed by the old suffix still denotes an unfinished file.
    public static bool IsUnfinalizedIdentification(string signature)
        => signature is "UnFinMF " or "MnFinMF " or "MDFinMF " or "MDF nMF " or "MDF  MF " or "MDF   F ";

    /// <summary>Bytes held in <see cref="SignalData"/>, bounded by MaxSignalDataSize for the whole file.</summary>
    public long SignalDataBytes { get; set; }

    public BlockHeader ReadHeader(long offset, bool allowTruncated = false)
        => ReadHeaderAsync(default, offset, allowTruncated).Completed();

    public async ValueTask<BlockHeader> ReadHeaderAsync(ReadMode mode, long offset, bool allowTruncated = false)
    {
        if (offset < IdentificationSize || offset > FileLength - HeaderSize)
        {
            throw Mdf4FormatException.At(offset, "Link points outside the file");
        }

        byte[] bytes = await ReadBytesAsync(mode, offset, HeaderSize).ConfigureAwait(false);
        if (bytes[0] != (byte)'#' || bytes[1] != (byte)'#')
        {
            throw Mdf4FormatException.At(offset, "Link does not point at a block");
        }

        string id = Encoding.ASCII.GetString(bytes, 0, 4);
        ulong length = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(8, 8));
        ulong linkCount = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(16, 8));

        if (length < HeaderSize || length > (ulong)(long.MaxValue - offset)
            || (!allowTruncated && length > (ulong)(FileLength - offset)))
        {
            throw Mdf4FormatException.At(offset, $"{id} block length {length} does not fit the file");
        }

        if (linkCount > (length - HeaderSize) / 8)
        {
            throw Mdf4FormatException.At(offset, $"{id} block declares {linkCount} links, more than its length holds");
        }

        return new BlockHeader(offset, id, (long)length, (long)linkCount);
    }

    public RawBlock ReadBlock(long offset, string expectedId) => ReadBlockAsync(default, offset, expectedId).Completed();

    public async ValueTask<RawBlock> ReadBlockAsync(ReadMode mode, long offset, string expectedId)
    {
        RawBlock block = await ReadBlockAsync(mode, offset).ConfigureAwait(false);
        if (block.Id != expectedId)
        {
            throw Mdf4FormatException.At(offset, $"Expected a {expectedId} block, found {block.Id}");
        }

        return block;
    }

    public RawBlock ReadBlock(long offset, bool validateLinks = true)
        => ReadBlockAsync(default, offset, validateLinks).Completed();

    public async ValueTask<RawBlock> ReadBlockAsync(ReadMode mode, long offset, bool validateLinks = true)
    {
        BlockHeader header = await ReadHeaderAsync(mode, offset).ConfigureAwait(false);
        if (header.Length > Options.MaxMetadataBlockSize)
        {
            throw Mdf4FormatException.At(offset, $"{header.Id} block of {header.Length} bytes exceeds MaxMetadataBlockSize");
        }

        int linkBytes = checked((int)(header.LinkCount * 8));
        int dataBytes = checked((int)header.DataLength);
        var (buffer, hasGrown) = await ReadBytesCoreAsync(mode, offset + HeaderSize, linkBytes + dataBytes,
            checkGrowth: IsUnfinalized && linkBytes != 0).ConfigureAwait(false);

        var links = new long[header.LinkCount];
        for (int i = 0; i < links.Length; i++)
        {
            mode.Token.ThrowIfCancellationRequested();
            long link = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(i * 8, 8));
            if (hasGrown && (header.Id is "##DL" or "##LD") && i == 0 && link >= FileLength)
            {
                // A reader opened on an unfinalized file keeps its original length. Links to
                // appended lists belong to a newer checkpoint even if the stream has grown.
                link = 0;
            }
            else if ((MayHaveIncompleteDataTail || hasGrown) && IsPendingLink(header.Id, i, link))
            {
                link = 0;
            }

            if (validateLinks && link != 0 && (link < IdentificationSize || link > FileLength - HeaderSize))
            {
                throw Mdf4FormatException.At(offset, $"{header.Id} block link {i} points outside the file");
            }

            links[i] = link;
        }

        var data = new byte[dataBytes];
        Buffer.BlockCopy(buffer, linkBytes, data, 0, dataBytes);
        return new RawBlock(header, links, data);
    }

    internal static bool IsPendingLink(string id, int index, long link)
        => (byte)link == Mdf4Writer.PendingLinkMarker && id switch
        {
            "##HD" => index is 0 or 2 or 3 or 4,
            "##CG" => index is 0 or 4,
            "##SR" => index is 0 or 1,
            "##CH" => index == 0,
            "##DG" => index is 0 or 2,
            "##CN" => index == 5,
            "##DL" or "##LD" or "##AT" or "##EV" => index == 0,
            _ => false,
        };

    public byte[] ReadBytes(long offset, int count) => ReadBytesAsync(default, offset, count).Completed();

    public async ValueTask<byte[]> ReadBytesAsync(ReadMode mode, long offset, int count)
        => (await ReadBytesCoreAsync(mode, offset, count, checkGrowth: false).ConfigureAwait(false)).Buffer;

    private async ValueTask<(byte[] Buffer, bool HasGrown)> ReadBytesCoreAsync(ReadMode mode, long offset, int count, bool checkGrowth)
    {
        mode.Token.ThrowIfCancellationRequested();
        if (offset < 0 || count < 0 || offset > FileLength - count)
        {
            throw Mdf4FormatException.At(offset, "Read past the end of the file");
        }

        // Seeking and all short reads that follow must see one uninterrupted stream position.
        if (mode.Asynchronous)
            await _position.WaitAsync(mode.Token).ConfigureAwait(false);
        else
            _position.Wait();

        try
        {
            var buffer = new byte[count];
            _stream.Position = offset;
            int total = 0;
            while (total < count)
            {
                int read = mode.Asynchronous
                    ? await _stream.ReadAsync(buffer, total, count - total, mode.Token).ConfigureAwait(false)
                    : _stream.Read(buffer, total, count - total);
                mode.Token.ThrowIfCancellationRequested();
                if (read == 0)
                {
                    throw Mdf4FormatException.At(offset, "Unexpected end of file");
                }

                total += read;
            }

            // Length can touch the stream position too. Take one snapshot for all links
            // in the block after reading them and before allowing the next seek.
            return (buffer, checkGrowth && _stream.Length > FileLength);
        }
        finally
        {
            _position.Release();
        }
    }

    /// <summary>Guards linked lists against cycles: every block may be visited once.</summary>
    public static void Visit(HashSet<long> visited, long offset, string what)
    {
        if (!visited.Add(offset))
        {
            throw Mdf4FormatException.At(offset, $"The {what} chain loops back on itself");
        }
    }
}
