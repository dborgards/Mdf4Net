using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using Mdf4Net.Internal;
using Mdf4Net.Tests.Infrastructure;
using Xunit;

namespace Mdf4Net.Tests;

public sealed class FinalizerValidationTests
{
    [Fact]
    public void A_Finalized_Stream_Is_Copied_Without_Modifying_Its_Contents()
    {
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("Values");
            definition.Add(Mdf4ChannelDefinition.UInt8("v"));
            writer.AddChannelGroup(definition).WriteRecord(new byte[] { 42 });
        });
        using var source = new MemoryStream(bytes, writable: false);
        using var destination = new MemoryStream();
        Mdf4Finalizer.Finalize(source, destination).Should().Equal(1L);
        destination.ToArray().Should().Equal(bytes);
    }

    [Fact]
    public void In_Place_Finalization_Honors_Explicit_Reader_Options()
    {
        string path = Path.GetTempFileName();
        try
        {
            byte[] snapshot = FinalizerTests.WriteSnapshot(Mdf4Compression.None, out _);
            File.WriteAllBytes(path, snapshot);
            ((Action)(() => Mdf4Finalizer.Finalize(path, new Mdf4ReaderOptions { MaxRecordSize = 9 })))
                .Should().Throw<Mdf4FormatException>().WithMessage("*MaxRecordSize*");
            File.ReadAllBytes(path).Should().Equal(snapshot);
            Mdf4Finalizer.Finalize(path, new Mdf4ReaderOptions { MaxRecordSize = 10 }).Should().Equal(20L);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Finalization_Requires_A_Readable_Source_And_Separate_Writable_Destination()
    {
        using var buffer = new MemoryStream();
        using var readOnly = new MemoryStream(new byte[64], writable: false);
        using var readUnseekable = new CapabilityStream(read: true);
        using var writeUnseekable = new CapabilityStream(read: false);
        ((Action)(() => Mdf4Finalizer.Finalize(buffer, null!))).Should().Throw<ArgumentNullException>().WithParameterName("destination");
        ((Action)(() => Mdf4Finalizer.Finalize(buffer, buffer))).Should().Throw<ArgumentException>().WithParameterName("destination");
        ((Action)(() => Mdf4Finalizer.Finalize(buffer, readOnly))).Should().Throw<ArgumentException>().WithParameterName("destination");
        ((Action)(() => Mdf4Finalizer.Finalize(buffer, writeUnseekable))).Should().Throw<ArgumentException>().WithParameterName("destination");
        ((Action)(() => Mdf4Finalizer.Finalize(null!, buffer))).Should().Throw<ArgumentNullException>().WithParameterName("source");
        ((Action)(() => Mdf4Finalizer.Finalize(writeUnseekable, buffer))).Should().Throw<ArgumentException>().WithParameterName("source");
        ((Action)(() => Mdf4Finalizer.Finalize(readUnseekable, buffer))).Should().Throw<ArgumentException>().WithParameterName("source");
        ((Action)(() => Mdf4Finalizer.Finalize(readOnly, buffer))).Should().Throw<Mdf4FormatException>().WithMessage("*identification block*");
    }

    [Theory]
    [InlineData(0, 0, (ushort)Mdf4ChannelGroupFlags.VariableLengthSignalData)]
    [InlineData(0, 0, 0)]
    public void Finalization_Rejects_Sorted_Groups_Without_Stored_Records(byte idSize, uint size, ushort flags)
    {
        var raw = new RawMdf();
        PendingBlock group = raw.ChannelGroup(1, 0, size, 0, null, flags: flags);
        byte[] snapshot = Snapshot(raw, raw.DataGroup(idSize, group, null), flags: 1);
        using var source = new MemoryStream(snapshot);
        using var destination = new MemoryStream();

        ((Action)(() => Mdf4Finalizer.Finalize(source, destination))).Should().Throw<NotSupportedException>()
            .WithMessage("*requires groups with stored records*");
    }

    [Theory]
    [InlineData(32)]
    [InlineData(64)]
    public void Finalization_Preserves_Variable_Length_Values_With_Forward_Offsets(int bits)
    {
        byte[] signal = { 1, 0, 0, 0, 42, 0, 0, 0, 0 };
        byte[] snapshot = VariableLengthSnapshot(bits, new[] { 0UL, 999UL, 5UL }, signal, invalidIndex: 1);
        using var source = new MemoryStream(snapshot);
        using var destination = new MemoryStream();

        Mdf4Finalizer.Finalize(source, destination).Should().Equal(3L);
        using Mdf4File file = MdfTestFile.Open(destination.ToArray());
        object?[] values = file.FindChannel("signal")!.ReadValues();
        ((byte[])values[0]!).Should().Equal(42);
        values[1].Should().BeNull();
        ((byte[])values[2]!).Should().BeEmpty();
    }

    [Theory]
    [InlineData(ulong.MaxValue, 0)]
    [InlineData(9UL, 0)]
    [InlineData(0UL, 1)]
    [InlineData(0UL, 2)]
    public void Invalid_Variable_Length_Offsets_And_Truncated_Signal_Are_Rejected(ulong offset, int dataKind)
    {
        byte[] signal = dataKind switch
        {
            0 => new byte[] { 1, 0, 0, 0, 42 },
            1 => new byte[] { 1, 0, 0 },
            _ => new byte[] { 2, 0, 0, 0, 42 },
        };
        byte[] snapshot = VariableLengthSnapshot(64, new[] { offset }, signal);
        using var source = new MemoryStream(snapshot);
        using var destination = new MemoryStream();
        string message = offset == ulong.MaxValue ? "*exceeds Int64*" : "*truncated VLSD data*";

        ((Action)(() => Mdf4Finalizer.Finalize(source, destination))).Should().Throw<Mdf4FormatException>().WithMessage(message);
        destination.Length.Should().Be(0);
    }

    [Fact]
    public void Variable_Length_Offsets_Must_Advance_To_The_Next_Value()
    {
        byte[] snapshot = VariableLengthSnapshot(64, new[] { 0UL, 0UL }, new byte[] { 1, 0, 0, 0, 42 });
        using var source = new MemoryStream(snapshot);
        using var destination = new MemoryStream();

        ((Action)(() => Mdf4Finalizer.Finalize(source, destination))).Should().Throw<NotSupportedException>()
            .WithMessage("*ascending order*");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void An_Empty_Terminal_List_Is_Detached(bool header, bool preceding)
    {
        var raw = new RawMdf();
        PendingBlock channel = raw.Channel("v", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8);
        PendingBlock group = raw.ChannelGroup(0, 0, 1, 0, channel);
        PendingBlock empty = List(raw, 1, null, new PendingBlock?[] { null });
        PendingBlock list = preceding ? List(raw, 1, empty, raw.DataBlock(new byte[] { 42 })) : empty;
        PendingBlock data = header ? raw.Block("##HL", new object?[] { list }, new byte[8]) : list;
        using var source = new MemoryStream(Snapshot(raw, raw.DataGroup(0, group, data)));
        using var destination = new MemoryStream();

        Mdf4Finalizer.Finalize(source, destination).Should().Equal(preceding ? 1L : 0L);
        using Mdf4File recovered = MdfTestFile.Open(destination.ToArray());
        recovered.FindChannel("v")!.ReadDoubles().Should().Equal(preceding ? new[] { 42.0 } : Array.Empty<double>());
        recovered.Reader.ReadHeader(empty.Offset).Id.Should().Be("##SD");
        if (header)
        {
            recovered.Reader.ReadHeader(data.Offset).Id.Should().Be("##SD");
        }
    }

    [Theory]
    [InlineData(1, 21, false, false, null)]
    [InlineData(2, 21, false, false, "*extended DL entries*")]
    [InlineData(0, 5, false, false, "*null entry*")]
    [InlineData(0, 21, true, false, "*null entry*")]
    [InlineData(0, 21, false, true, "*null entry*")]
    public void A_Data_List_Can_Only_Drop_Supported_Unused_Terminal_Entries(byte listFlags, ushort flags, bool next, bool gap, string? error)
    {
        var raw = new RawMdf();
        PendingBlock cg = raw.ChannelGroup(0, 0, 1, 0, null);
        PendingBlock payload = raw.DataBlock(new byte[] { 42 });
        PendingBlock dl = List(raw, listFlags, next ? List(raw, 0, null, payload) : null, gap ? null : payload, gap ? payload : null);
        using var source = new MemoryStream(Snapshot(raw, raw.DataGroup(0, cg, dl), flags));
        using var destination = new MemoryStream();

        if (error is null)
        {
            Mdf4Finalizer.Finalize(source, destination).Should().Equal(1L);
            using Mdf4File recovered = MdfTestFile.Open(destination.ToArray());
            recovered.Reader.ReadBlock(recovered.DataGroups.Single().DataLink).U32(4).Should().Be(1);
        }
        else
        {
            ((Action)(() => Mdf4Finalizer.Finalize(source, destination))).Should().Throw<Exception>().WithMessage(error);
            destination.Length.Should().Be(0);
        }
    }

    [Theory]
    [InlineData(0, true, 1)]
    [InlineData(0, false, 0)]
    public void Sorted_Tail_Repair_Requires_One_Stored_Group_Per_Data_Group(byte idSize, bool secondGroup, uint recordSize)
    {
        var raw = new RawMdf();
        PendingBlock? next = secondGroup ? raw.ChannelGroup(1, 0, 1, 0, null) : null;
        PendingBlock cg = raw.ChannelGroup(0, 0, recordSize, 0, null, next: next);
        byte[] snapshot = Snapshot(raw, raw.DataGroup(idSize, cg, null));

        ((Action)(() => Repair(snapshot))).Should().Throw<NotSupportedException>().WithMessage("*one stored channel group*");
    }

    [Fact]
    public void An_Unpublished_Header_Link_Is_Cleared_Without_Counting_An_Orphan_Group()
    {
        var raw = new RawMdf();
        PendingBlock cg = raw.ChannelGroup(0, 0, 1, 0, null);
        PendingBlock dg = raw.DataGroup(0, cg, null);
        byte[] snapshot = Snapshot(raw, dg);
        snapshot[64 + BlockReader.HeaderSize] = Mdf4Writer.PendingLinkMarker;

        using Mdf4File file = MdfTestFile.Open(Repair(snapshot));
        file.IsFinalized.Should().BeTrue();
        file.DataGroups.Should().BeEmpty();
    }

    [Fact]
    public void A_Group_With_No_Data_Link_Finalizes_With_Zero_Records()
    {
        var raw = new RawMdf();
        PendingBlock cg = raw.ChannelGroup(0, 12, 1, 0, null);
        using Mdf4File file = MdfTestFile.Open(Repair(Snapshot(raw, raw.DataGroup(0, cg, null))));
        file.ChannelGroups.Single().CycleCount.Should().Be(0);
    }

    [Fact]
    public void Bytes_Of_Unknown_Origin_After_A_Stale_DT_Are_Rejected()
    {
        var raw = new RawMdf();
        PendingBlock cg = raw.ChannelGroup(0, 0, 1, 0, null);
        PendingBlock dg = raw.DataGroup(0, cg, null);
        dg.Links[2] = raw.DataBlock(new byte[8]);
        byte[] valid = Snapshot(raw, dg);
        byte[] corrupt = valid.Concat(new byte[] { 1, 2 }).ToArray();

        ((Action)(() => Repair(corrupt))).Should().Throw<Mdf4FormatException>().WithMessage("*Cannot determine the boundary*");
    }

    [Theory]
    [InlineData("##DL", "*Unexpected truncated list header*")]
    [InlineData("##DT", "*Unexpected truncated data block*")]
    public void A_Truncated_Header_Inside_Another_Block_Is_Not_The_Repairable_Tail(string id, string message)
    {
        var raw = new RawMdf();
        PendingBlock cg = raw.ChannelGroup(0, 0, 1, 0, null);
        PendingBlock dg = raw.DataGroup(0, cg, null);
        var data = new byte[24];
        MetadataBuilder.WriteHeader(data, id, 100, 0);
        PendingBlock container = raw.DataBlock(data);
        byte[] snapshot = Snapshot(raw, dg);
        BinaryPrimitives.WriteInt64LittleEndian(snapshot.AsSpan((int)Mdf4Writer.LinkPosition(dg.Offset, 2)),
            container.Offset + BlockReader.HeaderSize);

        ((Action)(() => Repair(snapshot))).Should().Throw<Mdf4FormatException>().WithMessage(message);
    }

    [Theory]
    [InlineData(21, null)]
    [InlineData(5, "*Unexpected incomplete data list*")]
    [InlineData(17, "*Unexpected truncated data block*")]
    public void Direct_Truncated_Data_Can_Only_Be_Detached_With_Both_Repair_Flags(ushort flags, string? message)
    {
        var raw = new RawMdf();
        PendingBlock cg = raw.ChannelGroup(0, 0, 4, 0, null);
        PendingBlock dg = raw.DataGroup(0, cg, null);
        PendingBlock dt = raw.DataBlock(new byte[4]);
        dg.Links[2] = dt;
        byte[] snapshot = Snapshot(raw, dg, flags);
        Array.Resize(ref snapshot, (int)dt.Offset + BlockReader.HeaderSize + 1);

        if (message is null)
        {
            using Mdf4File file = MdfTestFile.Open(Repair(snapshot));
            file.ChannelGroups.Single().CycleCount.Should().Be(0);
            file.DataGroups.Single().DataLink.Should().Be(0);
        }
        else
        {
            ((Action)(() => Repair(snapshot))).Should().Throw<Mdf4FormatException>().WithMessage(message);
        }
    }

    [Theory]
    [InlineData("bad link", "*Invalid data link*")]
    [InlineData("non-adjacent leaf", "*Cannot safely remove a truncated DL entry*")]
    [InlineData("multiple truncated entries", "*Cannot safely remove a truncated DL entry*")]
    [InlineData("linked leaf", "*Expected ##DT or DZ data*")]
    [InlineData("unknown leaf", "*Expected ##DT or DZ data*")]
    [InlineData("short DZ", "*missing compression fields*")]
    [InlineData("large DZ", "*exceeds MaxDecompressedBlockSize*")]
    public void Malformed_Data_Entries_Are_Rejected(string corruption, string message)
    {
        var raw = new RawMdf();
        PendingBlock cg = raw.ChannelGroup(0, 0, 1, 0, null);
        PendingBlock dg = raw.DataGroup(0, cg, null);
        int count = corruption == "multiple truncated entries" ? 2 : 1;
        var entries = new object?[count + 1];
        var fields = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(fields.AsSpan(4), (uint)count);
        PendingBlock dl = raw.Block("##DL", entries, fields);
        dg.Links[2] = dl;
        PendingBlock leaf;
        switch (corruption)
        {
            case "non-adjacent leaf":
                raw.Text("separates the list and the leaf");
                leaf = raw.Block("##DZ", Array.Empty<object?>(), new byte[32]);
                break;
            case "multiple truncated entries":
                leaf = raw.Block("##DZ", Array.Empty<object?>(), new byte[32]);
                entries[2] = leaf;
                break;
            case "linked leaf":
                leaf = raw.Block("##DT", new object?[1], new byte[1]);
                break;
            case "short DZ":
                leaf = raw.Block("##DZ", Array.Empty<object?>(), new byte[23]);
                break;
            case "large DZ":
                var compressedFields = new byte[24];
                BinaryPrimitives.WriteUInt64LittleEndian(compressedFields.AsSpan(8), ulong.MaxValue);
                leaf = raw.Block("##DZ", Array.Empty<object?>(), compressedFields);
                break;
            case "unknown leaf":
                leaf = raw.Text("not data");
                break;
            default:
                leaf = raw.DataBlock(new byte[1]);
                break;
        }

        entries[1] = leaf;
        byte[] snapshot = Snapshot(raw, dg);
        if (corruption == "bad link")
        {
            BinaryPrimitives.WriteInt64LittleEndian(snapshot.AsSpan((int)Mdf4Writer.LinkPosition(dl.Offset, 1)), snapshot.Length + 1L);
        }
        else if (corruption is "non-adjacent leaf" or "multiple truncated entries")
        {
            Array.Resize(ref snapshot, (int)leaf.Offset + BlockReader.HeaderSize + 1);
        }

        ((Action)(() => Repair(snapshot))).Should().Throw<Mdf4FormatException>().WithMessage(message);
    }

    [Theory]
    [InlineData("##TX", "*Expected ##DG, found ##TX*")]
    [InlineData("##DG", "*Missing link 2*")]
    public void Tail_Repair_Validates_Required_Metadata_Links(string id, string message)
    {
        var raw = new RawMdf();
        PendingBlock cg = raw.ChannelGroup(0, 0, 1, 0, null);
        PendingBlock dg = raw.Block(id, new object?[] { null, cg }, new byte[8]);

        ((Action)(() => Repair(Snapshot(raw, dg)))).Should().Throw<Mdf4FormatException>().WithMessage(message);
    }

    private static byte[] Repair(byte[] snapshot)
    {
        using var source = new MemoryStream(snapshot);
        using var destination = new MemoryStream();
        Mdf4Finalizer.Finalize(source, destination);
        return destination.ToArray();
    }

    private static byte[] VariableLengthSnapshot(int bits, ulong[] offsets, byte[] payload, int invalidIndex = -1)
    {
        var raw = new RawMdf();
        PendingBlock sd = raw.Block("##SD", Array.Empty<object?>(), payload);
        PendingBlock dl = List(raw, 0, null, sd);
        PendingBlock signal = raw.Channel("signal", Mdf4ChannelType.VariableLength, Mdf4DataType.ByteArray, 0, (uint)bits,
            flags: Mdf4ChannelFlags.InvalidationBitValid, data: dl);
        PendingBlock composite = raw.Channel("structure", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8,
            composition: signal);
        var arrayFields = new byte[24];
        arrayFields[2] = arrayFields[8] = arrayFields[16] = 1;
        var ca = raw.Block("##CA", new object?[] { null }, arrayFields);
        composite.Links[0] = raw.Channel("other", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8,
            composition: ca);
        int width = bits / 8;
        var records = new byte[offsets.Length * (width + 1)];
        for (int i = 0; i < offsets.Length; i++)
        {
            var record = records.AsSpan(i * (width + 1));
            if (bits == 64)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(record, offsets[i]);
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(record, (uint)offsets[i]);
            }

            record[width] = i == invalidIndex ? (byte)1 : (byte)0;
        }

        PendingBlock group = raw.ChannelGroup(0, 0, (uint)width, 1, composite);
        return Snapshot(raw, raw.DataGroup(0, group, raw.DataBlock(records)));
    }

    private static PendingBlock List(RawMdf raw, byte flags, PendingBlock? next, params PendingBlock?[] entries)
    {
        var links = new object?[1 + entries.Length];
        links[0] = next;
        entries.CopyTo(links, 1);
        var fields = new byte[flags == 1 ? 16 : 8 + (8 * entries.Length)];
        fields[0] = flags;
        BinaryPrimitives.WriteUInt32LittleEndian(fields.AsSpan(4), (uint)entries.Length);
        return raw.Block("##DL", links, fields);
    }

    private static byte[] Snapshot(RawMdf raw, PendingBlock dg, ushort flags = 21)
    {
        byte[] result = raw.Build(dg, fileId: "UnFinMF ");
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(60), flags);
        return result;
    }

    private sealed class CapabilityStream(bool read) : MemoryStream
    {
        public override bool CanRead => read;
        public override bool CanWrite => !read;
        public override bool CanSeek => false;
    }

    [Theory]
    [InlineData(2, 1, "Truncated VLSD")]
    [InlineData(5, 2, "Truncated VLSD")]
    [InlineData(260, 252, "does not fit")]
    public void Offset_Repair_Rejects_Missing_Prefixes_Payloads_And_Overflow_Atomically(int bytes, int firstLength, string error)
    {
        var raw = new RawMdf();
        var payload = new byte[bytes];
        payload[0] = (byte)firstLength;
        var sd = raw.Leaf("##SD", payload, true);
        var signal = raw.Channel("v", Mdf4ChannelType.VariableLength, Mdf4DataType.ByteArray, 0, 8, data: sd);
        var group = raw.ChannelGroup(0, 2, 1, 0, signal);
        var dg = raw.DataGroup(0, group, raw.DataBlock(new byte[] { 0, 0 }));
        var snapshot = Snapshot(raw, dg, 0x40);
        using var source = new MemoryStream(snapshot, writable: false);
        using var destination = new MemoryStream();
        destination.WriteByte(42);
        Assert.Throws<Mdf4FormatException>(() => Mdf4Finalizer.Finalize(source, destination)).Message.Should().Contain(error);
        destination.ToArray().Should().Equal(42);
    }

    [Fact]
    public void A_Stale_Offset_Flag_Alone_Does_Not_Allow_A_Partial_Record()
    {
        var raw = new RawMdf();
        var sd = raw.Leaf("##SD", new byte[4], false);
        var signal = raw.Channel("v", Mdf4ChannelType.VariableLength, Mdf4DataType.ByteArray, 0, 32, data: sd);
        var group = raw.ChannelGroup(0, 1, 4, 0, signal);
        var dg = raw.DataGroup(0, group, raw.DataBlock(new byte[5]));
        Assert.Throws<Mdf4FormatException>(() => Repair(Snapshot(raw, dg, 0x40))).Message.Should().Contain("Truncated record");
    }

    [Theory]
    [InlineData("virtual")]
    [InlineData("fragmented")]
    public void Offset_Repair_Rejects_Unsorted_Groups_Without_Fixed_Records(string kind)
    {
        var raw = new RawMdf();
        var fields = new byte[32];
        fields[1] = fields[2] = fields[16] = 1;
        var ca = raw.Block("##CA", new object?[1], fields);
        var cn = kind == "fragmented"
            ? raw.Channel("a", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8, composition: ca)
            : raw.Channel("v", Mdf4ChannelType.VirtualData, Mdf4DataType.UnsignedIntegerLe, 0, 8);
        var group = raw.ChannelGroup(1, 0, kind == "virtual" ? 0u : 1u, 0, cn);
        var dg = raw.DataGroup(1, group, raw.DataBlock(new byte[] { 1 }));
        Assert.Throws<NotSupportedException>(() => Repair(Snapshot(raw, dg, 0x40))).Message.Should().Contain(kind);
    }

    [Fact]
    public void Offset_Recovery_Requires_A_Row_Stream()
    {
        var raw = new RawMdf();
        var sd = raw.Leaf("##SD", new byte[4], false);
        var signal = raw.Channel("v", Mdf4ChannelType.VariableLength, Mdf4DataType.ByteArray, 0, 32, data: sd);
        var group = raw.ChannelGroup(0, 1, 4, 0, signal);
        var fields = new byte[16];
        fields[4] = 1;
        var ld = raw.Block("##LD", new object?[] { null, raw.Leaf("##DV", new byte[4], false) }, fields);
        var snapshot = raw.Build(raw.DataGroup(0, group, ld), "UnFinMF ", version: 420);
        snapshot[60] = 0x40;
        Assert.Throws<NotSupportedException>(() => Repair(snapshot)).Message.Should().Contain("DT records");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Empty_Vlsd_Groups_Can_Have_Unpublished_Data_Links(bool missing)
    {
        var raw = new RawMdf();
        var signal = raw.Channel("v", Mdf4ChannelType.VariableLength, Mdf4DataType.ByteArray, 0, 64);
        var group = raw.ChannelGroup(0, 0, 8, 0, signal);
        var dg = raw.DataGroup(0, group, null);
        var data = raw.Leaf("##SD", new byte[4], false);
        if (missing) signal.Links[5] = data;
        var snapshot = Snapshot(raw, dg, 0x55);
        if (missing) Array.Resize(ref snapshot, (int)data.Offset);
        using var file = MdfTestFile.Open(Repair(snapshot));
        file.FindChannel("v")!.ReadValues().Should().BeEmpty();
    }
}
