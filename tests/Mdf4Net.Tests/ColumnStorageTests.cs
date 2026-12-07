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

public class ColumnStorageTests
{
    [Fact]
    public void Next_List_Starts_At_The_Number_Of_Samples_Already_Written()
    {
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("Values") { UseColumnStorage = true };
            definition.Add(Mdf4ChannelDefinition.UInt32("v"));
            Mdf4ChannelGroupWriter group = writer.AddChannelGroup(definition);
            group.WriteRecord(new byte[4]);
            writer.Flush();
            group.WriteRecord(new byte[4]);
        }, new Mdf4WriterOptions { Version = Mdf4Version.V420 });
        using Mdf4File file = MdfTestFile.Open(bytes);
        RawBlock first = file.Reader.ReadBlock(file.DataGroups.Single().DataLink, "##LD");
        file.Reader.ReadBlock(first.Link(0), "##LD").U64(8).Should().Be(1);
    }

    [Fact]
    public void Remote_Group_And_Master_Reference_The_Same_Acquisition_Metadata()
    {
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("Clock")
            {
                UseColumnStorage = true,
                Comment = "Acquisition",
                PathSeparator = '.',
                Source = new Mdf4SourceDefinition("CAN1", Mdf4SourceType.Bus, Mdf4BusType.Can),
            };
            definition.AddTime();
            var remote = new Mdf4ChannelGroupDefinition("Values")
            {
                UseColumnStorage = true,
                RemoteMaster = writer.AddChannelGroup(definition),
            };
            remote.Add(Mdf4ChannelDefinition.UInt32("v"));
            writer.AddChannelGroup(remote);
        }, new Mdf4WriterOptions { Version = Mdf4Version.V420 });
        using Mdf4File file = MdfTestFile.Open(bytes);
        RawBlock master = file.Reader.ReadBlock(file.ChannelGroups.First().Offset, "##CG");
        RawBlock group = file.Reader.ReadBlock(file.ChannelGroups.Last().Offset, "##CG");
        group.U16(18).Should().Be('.');
        foreach (int link in new[] { 2, 3, 5 })
        {
            group.Link(link).Should().Be(master.Link(link)).And.NotBe(0);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reads_Values_And_Separate_Invalidation_Across_List_Blocks(bool compressed)
    {
        using Mdf4File file = MdfTestFile.Open(CreateFile(compressed));
        Mdf4Channel speed = file.FindChannel("speed")!;
        Mdf4ChannelGroup group = speed.ChannelGroup;

        speed.ReadDoubles().Should().Equal(10, double.NaN, 30, 40, 50);
        speed.ReadDoubles(1, 3).Should().Equal(double.NaN, 30, 40);
        speed.ReadRawValues(3, 5).Should().Equal((ulong)40, (ulong)50);
        group.ReadTimestamps().Should().Equal(0, 1, 2, 3, 4);
        group.ReadTimestamps(2, 2).Should().Equal(2, 3);
        group.FindRecord(2).Should().Be(2);
        group.CountRecords().Should().Be(5);
        group.ReadRecordBytes().Select(record => record[2]).Should().Equal(0, 1, 0, 0, 0);
    }

    [Theory]
    [InlineData(Mdf4Compression.None)]
    [InlineData(Mdf4Compression.Deflate)]
    [InlineData(Mdf4Compression.TransposedDeflate)]
    public void Writes_Column_Groups_That_Share_A_Master(Mdf4Compression compression)
    {
        using var recording = new MemoryStream();
        using Mdf4Writer writer = Mdf4Writer.Create(recording,
            new Mdf4WriterOptions { Version = Mdf4Version.V420, Compression = compression, DataBlockSize = 1024 }, leaveOpen: true);
        var clock = new Mdf4ChannelGroupDefinition("clock") { UseColumnStorage = true };
        clock.AddTime();
        Mdf4ChannelGroupWriter master = writer.AddChannelGroup(clock);
        var speed = new Mdf4ChannelGroupDefinition("speed") { UseColumnStorage = true, RemoteMaster = master };
        Mdf4ChannelDefinition channel = speed.Add(new Mdf4ChannelDefinition("speed", Mdf4DataType.UnsignedIntegerLe, 16) { CanBeInvalid = true });
        Mdf4ChannelGroupWriter group = writer.AddChannelGroup(speed);
        for (int i = 0; i < 500; i++)
        {
            master.BeginRecord(i * 0.5).Commit();
            Mdf4RecordBuilder record = group.BeginRecord();
            if (i != 341)
            {
                record.Set(channel, (ulong)i);
            }

            record.Commit();
        }

        writer.Flush();
        using (Mdf4File checkpoint = MdfTestFile.Open(recording.ToArray()))
        {
            checkpoint.IsFinalized.Should().BeFalse();
            checkpoint.FindChannel("speed")!.ReadDoubles(340, 3).Should().Equal(340, double.NaN, 342);
        }

        writer.Complete();
        using Mdf4File file = MdfTestFile.Open(recording.ToArray());
        Mdf4Channel actual = file.FindChannel("speed")!;
        actual.ChannelGroup.RemoteMasterGroup.Should().BeSameAs(file.ChannelGroups.First());
        actual.ChannelGroup.ReadTimestamps(340, 3).Should().Equal(170, 170.5, 171);
        actual.ReadDoubles(340, 3).Should().Equal(340, double.NaN, 342);
        file.Reader.ReadHeader(actual.ChannelGroup.DataGroup.DataLink).Id.Should().Be("##LD");
    }

    [Fact]
    public void Column_Storage_Requires_V420_And_Matching_Master_Counts()
    {
        var column = new Mdf4ChannelGroupDefinition("speed") { UseColumnStorage = true };
        column.Add(Mdf4ChannelDefinition.UInt8("speed"));
        using var recording = new MemoryStream();
        using (Mdf4Writer oldWriter = Mdf4Writer.Create(recording, leaveOpen: true))
        {
            ((Action)(() => oldWriter.AddChannelGroup(column))).Should().Throw<ArgumentException>().WithMessage("*4.20*");
        }

        using Mdf4Writer writer = Mdf4Writer.Create(recording, new Mdf4WriterOptions { Version = Mdf4Version.V420 }, leaveOpen: true);
        var clock = new Mdf4ChannelGroupDefinition("clock");
        clock.AddTime();
        Mdf4ChannelGroupWriter master = writer.AddChannelGroup(clock);
        var remote = new Mdf4ChannelGroupDefinition("speed") { UseColumnStorage = true, RemoteMaster = master };
        remote.Add(Mdf4ChannelDefinition.UInt8("speed"));
        Mdf4ChannelGroupWriter group = writer.AddChannelGroup(remote);
        master.BeginRecord(1).Commit();
        ((Action)writer.Flush).Should().Throw<InvalidOperationException>().WithMessage("*remote master*");
        ((Action)writer.Complete).Should().Throw<InvalidOperationException>().WithMessage("*remote master*");
        group.WriteRecord(new byte[] { 42 });
        writer.Complete();
        using Mdf4File file = MdfTestFile.Open(recording.ToArray());
        file.FindChannel("speed")!.ReadDoubles().Should().Equal(42);
    }

    [Fact]
    public void A_Failed_Column_Block_Write_Can_Be_Retried()
    {
        using var recording = new FailingStream { PartialWriteBytes = 1 };
        using Mdf4Writer writer = Mdf4Writer.Create(recording, new Mdf4WriterOptions { Version = Mdf4Version.V420 }, leaveOpen: true);
        var definition = new Mdf4ChannelGroupDefinition("speed") { UseColumnStorage = true };
        definition.Add(new Mdf4ChannelDefinition("speed", Mdf4DataType.UnsignedIntegerLe, 16) { CanBeInvalid = true });
        Mdf4ChannelGroupWriter group = writer.AddChannelGroup(definition);
        group.WriteRecord(new byte[] { 42, 0, 0 });
        writer.Flush();
        group.WriteRecord(new byte[] { 43, 0, 0 });
        group.WriteRecord(new byte[] { 44, 0, 1 });

        recording.FailForWriteLength = 2;  // the invalidation payload
        ((Action)writer.Complete).Should().Throw<IOException>();
        using (Mdf4File checkpoint = MdfTestFile.Open(recording.ToArray()))
        {
            checkpoint.FindChannel("speed")!.ReadDoubles().Should().Equal(42);
        }

        writer.Complete();
        using Mdf4File file = MdfTestFile.Open(recording.ToArray());
        file.FindChannel("speed")!.ReadDoubles().Should().Equal(42, 43, double.NaN);
    }

    [Fact]
    public void Finalizes_A_Checkpoint_With_A_Pending_Column_List_Link()
    {
        using var recording = new MemoryStream();
        using Mdf4Writer writer = Mdf4Writer.Create(recording, new Mdf4WriterOptions { Version = Mdf4Version.V420 }, leaveOpen: true);
        var definition = new Mdf4ChannelGroupDefinition("speed") { UseColumnStorage = true };
        definition.Add(Mdf4ChannelDefinition.UInt8("speed"));
        writer.AddChannelGroup(definition).WriteRecord(new byte[] { 42 });
        writer.Flush();

        byte[] snapshot = recording.ToArray();
        using Mdf4File checkpoint = MdfTestFile.Open(snapshot);
        int nextList = (int)checkpoint.DataGroups.Single().DataLink + BlockReader.HeaderSize;
        snapshot[60] = 0x15;
        BinaryPrimitives.WriteInt64LittleEndian(snapshot.AsSpan(nextList), 0x123401);
        using var source = new MemoryStream(snapshot, writable: false);
        using var destination = new MemoryStream();
        Mdf4Finalizer.Finalize(source, destination);

        using Mdf4File file = MdfTestFile.Open(destination.ToArray());
        file.IsFinalized.Should().BeTrue();
        file.FindChannel("speed")!.ReadDoubles().Should().Equal(42);
    }

    [Fact]
    public void Last_Equal_Length_Block_Can_Contain_Fewer_Samples()
    {
        using Mdf4File file = MdfTestFile.Open(CreateFile(false, tailEqualCount: 2));
        file.FindChannel("speed")!.ReadDoubles(3, 2).Should().Equal(40, 50);
    }

    internal static byte[] CreateFile(bool compressed, bool wrongInvalidationSize = false, ulong tailOffset = 4, ulong equalCount = 2, ulong? tailEqualCount = null)
    {
        var raw = new RawMdf();
        PendingBlock time = raw.Channel("time", Mdf4ChannelType.Master, Mdf4DataType.UnsignedIntegerLe, 0, 8, sync: Mdf4SyncType.Time);
        PendingBlock master = raw.ChannelGroup(0, 5, 1, 0, time);
        PendingBlock times = Leaf(raw, "##DV", new byte[] { 0, 1, 2, 3, 4 }, compressed);
        PendingBlock timeList = List(raw, null, new[] { times }, equalCount: 5);

        PendingBlock speed = raw.Channel("speed", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 16, flags: Mdf4ChannelFlags.InvalidationBitValid);
        PendingBlock group = raw.ChannelGroup(0, 5, 2, 1, speed, flags: (ushort)Mdf4ChannelGroupFlags.RemoteMaster, masterGroup: master);
        PendingBlock first = Leaf(raw, "##DV", new byte[] { 10, 0, 20, 0 }, compressed);
        PendingBlock second = Leaf(raw, "##DV", new byte[] { 30, 0, 40, 0 }, compressed);
        PendingBlock third = Leaf(raw, "##DV", new byte[] { 50, 0 }, compressed);
        PendingBlock invalid = Leaf(raw, "##DI", wrongInvalidationSize ? new byte[] { 0 } : new byte[] { 0, 1 }, compressed);
        PendingBlock tail = List(raw, null, new[] { third }, equalCount: tailEqualCount, sampleOffset: tailOffset);
        PendingBlock head = List(raw, tail, new[] { first, second }, equalCount: equalCount, invalidation: new PendingBlock?[] { invalid, null });

        PendingBlock dataGroup = raw.DataGroup(0, group, head);
        return raw.Build(raw.DataGroup(0, master, timeList, dataGroup), version: 420);
    }

    private static PendingBlock List(RawMdf raw, PendingBlock? next, PendingBlock[] values, ulong? equalCount = null, PendingBlock?[]? invalidation = null, ulong sampleOffset = 0)
    {
        var fields = new byte[16];
        fields[0] = equalCount.HasValue ? (byte)1 : (byte)0;
        fields[3] = invalidation is null ? (byte)0 : (byte)128;
        BinaryPrimitives.WriteInt32LittleEndian(fields.AsSpan(4), values.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(fields.AsSpan(8), equalCount ?? sampleOffset);
        object?[] links = new object?[1 + values.Length + (invalidation?.Length ?? 0)];
        links[0] = next;
        values.CopyTo(links, 1);
        invalidation?.CopyTo(links, 1 + values.Length);
        return raw.Block("##LD", links, fields);
    }

    private static PendingBlock Leaf(RawMdf raw, string id, byte[] values, bool compressed)
    {
        if (!compressed)
        {
            return raw.Block(id, Array.Empty<object?>(), values);
        }

        byte[] zip = Zlib.Compress(values, 0, values.Length);
        var data = new byte[24 + zip.Length];
        Encoding.ASCII.GetBytes(id, 2, 2, data, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(8), (ulong)values.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(16), (ulong)zip.Length);
        zip.CopyTo(data, 24);
        return raw.Block("##DZ", Array.Empty<object?>(), data);
    }
}
