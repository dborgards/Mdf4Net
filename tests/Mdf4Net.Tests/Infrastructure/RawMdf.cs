using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Text;
using Mdf4Net.Internal;

namespace Mdf4Net.Tests.Infrastructure;

/// <summary>
/// Builds independent fixtures block by block, including virtual channels,
/// combinations outside the writer API and deliberately broken files.
/// </summary>
internal sealed class RawMdf
{
    private readonly MetadataBuilder _meta = new();

    public RawMdf()
    {
        // The HD block has to be the first block, at offset 64.
        Header = _meta.Add("##HD", new object?[6], new byte[32]);
    }

    public PendingBlock Header { get; }

    public static byte[] AlgebraicFile(Func<RawMdf, PendingBlock?> formula)
    {
        var raw = new RawMdf();
        var fields = new byte[24];
        fields[0] = (byte)Mdf4ConversionType.Algebraic;
        BinaryPrimitives.WriteUInt16LittleEndian(fields.AsSpan(4), 1);
        PendingBlock cc = raw.Block("##CC", new object?[] { null, null, null, null, formula(raw) }, fields);
        PendingBlock cn = raw.Channel("value", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8, conversion: cc);
        return raw.Build(raw.DataGroup(0, raw.ChannelGroup(0, 1, 1, 0, cn), raw.DataBlock(new byte[] { 2 })), version: 420);
    }

    public PendingBlock Text(string text) => _meta.Text(text)!;

    public PendingBlock Block(string id, object?[] links, byte[] data) => _meta.Add(id, links, data);

    public PendingBlock DataGroup(byte recordIdSize, PendingBlock firstChannelGroup, PendingBlock? data, PendingBlock? next = null)
    {
        var bytes = new byte[8];
        bytes[0] = recordIdSize;
        return _meta.Add("##DG", new object?[] { next, firstChannelGroup, data, null }, bytes);
    }

    /// <summary>
    /// A CG block. With the <see cref="Mdf4ChannelGroupFlags.RemoteMaster"/> flag the block has
    /// the seventh link (<c>cg_cg_master</c>, MDF 4.20) pointing at <paramref name="masterGroup"/>;
    /// the link stays settable afterwards through <see cref="PendingBlock.Links"/> for cycles.
    /// </summary>
    public PendingBlock ChannelGroup(ulong recordId, ulong cycles, uint dataBytes, uint invalidationBytes, PendingBlock? firstChannel, string? name = null, ushort flags = 0, PendingBlock? next = null, PendingBlock? masterGroup = null)
    {
        var data = new byte[32];
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(0), recordId);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(8), cycles);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(16), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(24), dataBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(28), invalidationBytes);
        bool remoteMaster = (flags & (ushort)Mdf4ChannelGroupFlags.RemoteMaster) != 0;
        object?[] links = remoteMaster
            ? new object?[] { next, firstChannel, name is null ? null : Text(name), null, null, null, masterGroup }
            : new object?[] { next, firstChannel, name is null ? null : Text(name), null, null, null };
        return _meta.Add("##CG", links, data);
    }

    public PendingBlock Channel(
        string name,
        Mdf4ChannelType type,
        Mdf4DataType dataType,
        uint byteOffset,
        uint bitCount,
        PendingBlock? next = null,
        Mdf4SyncType sync = Mdf4SyncType.None,
        byte bitOffset = 0,
        Mdf4ChannelFlags flags = Mdf4ChannelFlags.None,
        uint invalidationBit = 0,
        PendingBlock? conversion = null,
        object? data = null,
        PendingBlock? composition = null)
    {
        var bytes = new byte[72];
        bytes[0] = (byte)type;
        bytes[1] = (byte)sync;
        bytes[2] = (byte)dataType;
        bytes[3] = bitOffset;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), byteOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), bitCount);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12), (uint)flags);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16), invalidationBit);
        return _meta.Add("##CN", new object?[] { next, composition, Text(name), null, conversion, data, null, null }, bytes);
    }

    public PendingBlock Linear(double factor, double offset)
    {
        var data = new byte[24 + 16];
        data[0] = (byte)Mdf4ConversionType.Linear;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6), 2);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(24), BitConverter.DoubleToInt64Bits(offset));
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(32), BitConverter.DoubleToInt64Bits(factor));
        return _meta.Add("##CC", new object?[4], data);
    }

    public PendingBlock Leaf(string id, byte[] values, bool compressed)
    {
        if (!compressed)
        {
            return Block(id, Array.Empty<object?>(), values);
        }

        byte[] zip = Zlib.Compress(values, 0, values.Length);
        var data = new byte[24 + zip.Length];
        Encoding.ASCII.GetBytes(id, 2, 2, data, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(8), (ulong)values.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(16), (ulong)zip.Length);
        zip.CopyTo(data, 24);
        return Block("##DZ", Array.Empty<object?>(), data);
    }

    public PendingBlock DataBlock(byte[] data) => _meta.Add("##DT", Array.Empty<object?>(), data);

    public byte[] Build(PendingBlock? firstDataGroup, string fileId = "MDF     ", ushort version = 410)
    {
        Header.Links[0] = firstDataGroup;
        using var stream = new MemoryStream();
        var id = new byte[64];
        Encoding.ASCII.GetBytes(fileId, 0, 8, id, 0);
        string versionText = string.Format(CultureInfo.InvariantCulture, "{0}.{1:00}", version / 100, version % 100).PadRight(8);
        Encoding.ASCII.GetBytes(versionText, 0, 8, id, 8);
        Encoding.ASCII.GetBytes("RawMdf  ", 0, 8, id, 16);
        BinaryPrimitives.WriteUInt16LittleEndian(id.AsSpan(28), version);
        stream.Write(id, 0, id.Length);
        _meta.WriteAll(stream, 64);
        return stream.ToArray();
    }

    /// <summary>The file offset of a block once <see cref="Build"/> has placed it.</summary>
    public static long OffsetOf(PendingBlock block) => block.Offset;
}
