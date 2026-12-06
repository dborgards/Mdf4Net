using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using AwesomeAssertions;
using Mdf4Net.Internal;
using Mdf4Net.Tests.Infrastructure;
using Xunit;

namespace Mdf4Net.Tests;

public sealed class FinalizerTests
{
    [Theory]
    [InlineData(Mdf4Compression.None)]
    [InlineData(Mdf4Compression.Deflate)]
    [InlineData(Mdf4Compression.TransposedDeflate)]
    public void Every_Cut_After_A_Checkpoint_Keeps_The_Complete_Records(Mdf4Compression compression)
    {
        byte[] full = WriteSnapshot(compression, out int checkpoint);
        using Mdf4File complete = MdfTestFile.Open(full);
        BlockReader reader = complete.Reader;
        long start = complete.DataGroups.Single().DataLink;
        if (reader.ReadHeader(start).Id == "##HL")
        {
            start = reader.ReadBlock(start, "##HL").Link(0);
        }

        RawBlock first = reader.ReadBlock(start, "##DL");
        BlockHeader last = reader.ReadHeader(reader.ReadBlock(first.Link(0), "##DL").Link(1));
        for (int length = checkpoint; length <= full.Length; length++)
        {
            using var source = new MemoryStream(full, 0, length, writable: false);
            using var destination = new MemoryStream();
            int lastRecords = compression == Mdf4Compression.None
                ? (int)Math.Min(10, Math.Max(0, length - last.DataOffset) / 10)
                : length >= last.Offset + last.Length ? 10 : 0;
            int expected = 10 + lastRecords;
            Mdf4Finalizer.Finalize(source, destination).Should().Equal(new[] { (long)expected }, $"cut at byte {length}");
            using Mdf4File recovered = MdfTestFile.Open(destination.ToArray());
            recovered.IsFinalized.Should().BeTrue();
            recovered.FindChannel("v")!.ReadDoubles().Should().Equal(Enumerable.Range(0, expected).Select(i => (double)i));
        }
    }

    [Fact]
    public void A_Direct_Data_Block_Can_Keep_Whole_Records_When_Its_Tail_Is_Truncated()
    {
        var raw = new RawMdf();
        PendingBlock value = raw.Channel("v", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 16);
        PendingBlock cg = raw.ChannelGroup(0, 0, 2, 0, value);
        PendingBlock dg = raw.DataGroup(0, cg, data: null);
        PendingBlock dt = raw.DataBlock(new byte[] { 1, 0, 2, 0, 3, 0, 4, 0 });
        dg.Links[2] = dt;
        byte[] snapshot = raw.Build(dg, fileId: "UnFinMF ");
        BinaryPrimitives.WriteUInt16LittleEndian(snapshot.AsSpan(60, 2), 5);
        using var source = new MemoryStream(snapshot, 0, (int)dt.Offset + BlockReader.HeaderSize + 5, writable: false);
        using var destination = new MemoryStream();
        Mdf4Finalizer.Finalize(source, destination).Should().Equal(2L);
        using Mdf4File recovered = MdfTestFile.Open(destination.ToArray());
        recovered.FindChannel("v")!.ReadDoubles().Should().Equal(1, 2);
    }

    [Fact]
    public void Finalization_Compacts_A_Terminal_List_With_Reserved_Entries()
    {
        var raw = new RawMdf();
        PendingBlock value = raw.Channel("v", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8);
        PendingBlock cg = raw.ChannelGroup(0, 0, 1, 0, value);
        PendingBlock dt = raw.DataBlock(new byte[] { 1, 2 });
        var fields = new byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(fields.AsSpan(4, 4), 2);
        PendingBlock dl = raw.Block("##DL", new object?[] { null, dt, null }, fields);
        byte[] snapshot = raw.Build(raw.DataGroup(0, cg, dl), fileId: "UnFinMF ");
        snapshot[60] = 0x11;
        using var source = new MemoryStream(snapshot);
        using var destination = new MemoryStream();
        Mdf4Finalizer.Finalize(source, destination).Should().Equal(2L);
        using Mdf4File finalized = MdfTestFile.Open(destination.ToArray());
        RawBlock updated = finalized.Reader.ReadBlock(finalized.DataGroups.Single().DataLink, "##DL");
        updated.U32(4).Should().Be(1);
        updated.Links.Should().Equal(0, dt.Offset);
        finalized.FindChannel("v")!.ReadDoubles().Should().Equal(1, 2);
    }

    [Fact]
    public void In_Place_Finalization_Leaves_The_Result_Unchanged_On_A_Second_Call()
    {
        byte[] snapshot = WriteSnapshot(Mdf4Compression.TransposedDeflate, out _);
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, snapshot);
            Mdf4Finalizer.Finalize(path).Should().Equal(20L);
            byte[] repaired = File.ReadAllBytes(path);
            using Mdf4File file = MdfTestFile.Open(repaired);
            file.IsFinalized.Should().BeTrue();
            Mdf4Finalizer.Finalize(path).Should().Equal(20L);
            File.ReadAllBytes(path).Should().Equal(repaired);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Finalization_Accepts_A_Recording_With_A_Partial_Final_Signature()
    {
        byte[] snapshot = WriteSnapshot(Mdf4Compression.Deflate, out _);
        Encoding.ASCII.GetBytes("MDFinMF ").CopyTo(snapshot, 0);
        snapshot[60] = 0;
        using var source = new MemoryStream(snapshot);
        using var destination = new MemoryStream();
        Mdf4Finalizer.Finalize(source, destination).Should().Equal(20L);
        using Mdf4File file = MdfTestFile.Open(destination.ToArray());
        file.IsFinalized.Should().BeTrue();
    }

    [Fact]
    public void Finalization_Uses_The_Requested_Reader_Limits()
    {
        using var source = new MemoryStream(WriteSnapshot(Mdf4Compression.Deflate, out _));
        using var destination = new MemoryStream();
        var tooSmall = new Mdf4ReaderOptions { MaxRecordSize = 9 };
        ((Action)(() => Mdf4Finalizer.Finalize(source, destination, tooSmall))).Should().Throw<Mdf4FormatException>().WithMessage("*MaxRecordSize*");
        destination.Length.Should().Be(0);
        Mdf4Finalizer.Finalize(source, destination, new Mdf4ReaderOptions { MaxRecordSize = 10 }).Should().Equal(20L);
    }

    [Fact]
    public void Unsupported_Flags_Do_Not_Change_The_Destination()
    {
        byte[] snapshot = WriteSnapshot(Mdf4Compression.Deflate, out _);
        snapshot[60] |= 0x40;
        using var source = new MemoryStream(snapshot);
        using var destination = new MemoryStream(new byte[] { 1, 2, 3 });
        ((Action)(() => Mdf4Finalizer.Finalize(source, destination))).Should().Throw<NotSupportedException>().WithMessage("*VLSD offsets*");
        destination.ToArray().Should().Equal(1, 2, 3);
    }

    [Fact]
    public void A_Split_Record_Is_Only_Kept_If_The_Tail_Completes_It()
    {
        var raw = new RawMdf();
        PendingBlock value = raw.Channel("v", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 32);
        PendingBlock cg = raw.ChannelGroup(0, 0, 4, 0, value);
        PendingBlock dg = raw.DataGroup(0, cg, null);
        var links = new object?[2];
        PendingBlock firstList = raw.Block("##DL", links, ListFields());
        links[1] = raw.DataBlock(new byte[] { 42, 0, 0, 0, 7 });
        var continuation = new object?[2];
        links[0] = raw.Block("##DL", continuation, ListFields());
        PendingBlock tail = raw.DataBlock(new byte[] { 0, 0, 0, 8, 0, 0, 0 });
        continuation[1] = tail;
        dg.Links[2] = firstList;
        byte[] snapshot = raw.Build(dg, fileId: "UnFinMF ");
        snapshot[60] = 0x15;
        int tailStart = (int)tail.Offset + BlockReader.HeaderSize;

        using var tooShort = new MemoryStream(snapshot, 0, tailStart + 1, writable: false);
        byte[] existing = { 1, 2, 3 };
        using var destination = new MemoryStream((byte[])existing.Clone());
        ((Action)(() => Mdf4Finalizer.Finalize(tooShort, destination))).Should().Throw<Mdf4FormatException>()
            .WithMessage("*declares 1 records, the data holds more*");
        destination.ToArray().Should().Equal(existing);

        using var source = new MemoryStream(snapshot, 0, tailStart + 3, writable: false);
        using var output = new MemoryStream();
        Mdf4Finalizer.Finalize(source, output).Should().Equal(2L);
        using Mdf4File recovered = MdfTestFile.Open(output.ToArray());
        recovered.FindChannel("v")!.ReadDoubles().Should().Equal(42, 7);

        static byte[] ListFields()
        {
            var fields = new byte[16];
            fields[0] = 1;
            BinaryPrimitives.WriteUInt32LittleEndian(fields.AsSpan(4), 1);
            return fields;
        }
    }

    [Fact]
    public void Channels_Can_Share_One_Signal_Data_List()
    {
        using var recording = new MemoryStream();
        using Mdf4Writer writer = Mdf4Writer.Create(recording, new Mdf4WriterOptions { DataBlockSize = 1024 }, leaveOpen: true);
        var definition = new Mdf4ChannelGroupDefinition("Shared");
        Mdf4ChannelDefinition first = definition.Add(Mdf4ChannelDefinition.VariableLengthString("first"));
        Mdf4ChannelDefinition second = definition.Add(Mdf4ChannelDefinition.VariableLengthString("second"));
        Mdf4ChannelGroupWriter group = writer.AddChannelGroup(definition);
        for (int i = 0; i < 400; i++)
        {
            group.BeginRecord().Set(first, "value " + i).Set(second, "value " + i).Commit();
        }

        writer.Flush();
        byte[] snapshot = recording.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(snapshot.AsSpan(60, 2), 0x15);
        using (Mdf4File probe = MdfTestFile.Open(snapshot))
        {
            const int DataLink = 24 + (5 * 8);
            int from = (int)probe.FindChannel("first")!.Offset + DataLink;
            int to = (int)probe.FindChannel("second")!.Offset + DataLink;
            BinaryPrimitives.ReadInt64LittleEndian(snapshot.AsSpan(from, 8)).Should().NotBe(BinaryPrimitives.ReadInt64LittleEndian(snapshot.AsSpan(to, 8)));
            snapshot.AsSpan(from, 8).CopyTo(snapshot.AsSpan(to, 8));
        }

        using var source = new MemoryStream(snapshot, writable: false);
        using var destination = new MemoryStream();
        Mdf4Finalizer.Finalize(source, destination).Should().Equal(400L);
        using Mdf4File recovered = MdfTestFile.Open(destination.ToArray());
        string?[] expected = Enumerable.Range(0, 400).Select(i => "value " + i).ToArray();
        recovered.FindChannel("first")!.ReadValues().Should().Equal(expected);
        recovered.FindChannel("second")!.ReadValues().Should().Equal(expected);
    }

    internal static byte[] WriteSnapshot(Mdf4Compression compression, out int checkpoint)
    {
        using var recording = new MemoryStream();
        using Mdf4Writer writer = Mdf4Writer.Create(recording, new Mdf4WriterOptions { Compression = compression }, leaveOpen: true);
        var definition = new Mdf4ChannelGroupDefinition("Device");
        definition.AddTime();
        Mdf4ChannelDefinition value = definition.Add(Mdf4ChannelDefinition.UInt16("v"));
        Mdf4ChannelGroupWriter group = writer.AddChannelGroup(definition);
        for (int i = 0; i < 10; i++)
        {
            group.BeginRecord(i).Set(value, (long)i).Commit();
        }

        writer.Flush();
        checkpoint = (int)recording.Length;
        for (int i = 10; i < 20; i++)
        {
            group.BeginRecord(i).Set(value, (long)i).Commit();
        }

        writer.Flush();
        byte[] full = recording.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(full.AsSpan(60, 2), 0x15);
        return full;
    }
}
