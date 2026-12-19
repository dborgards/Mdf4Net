using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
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
        speed.ReadRawValues(5, 1).Should().BeEmpty();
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
            checkpoint.FindChannel("speed")!.ChannelGroup.CycleCount.Should().Be(500);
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

    [Theory]
    [InlineData(false, false, false, true)]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, true, true)]
    [InlineData(true, false, false, false)]
    public void Remote_Master_Must_Belong_To_The_Writer_And_Supply_The_Only_Master(
        bool columnStorage, bool localMaster, bool foreignMaster, bool sourceHasMaster)
    {
        var options = new Mdf4WriterOptions { Version = Mdf4Version.V420 };
        using var recording = new MemoryStream();
        using var otherRecording = new MemoryStream();
        using Mdf4Writer writer = Mdf4Writer.Create(recording, options);
        using Mdf4Writer other = Mdf4Writer.Create(otherRecording, options);
        var clock = new Mdf4ChannelGroupDefinition("clock");
        clock.Add(Mdf4ChannelDefinition.UInt8("counter"));
        if (sourceHasMaster)
        {
            clock.AddTime();
        }

        var definition = new Mdf4ChannelGroupDefinition("remote")
        {
            UseColumnStorage = columnStorage,
            RemoteMaster = (foreignMaster ? other : writer).AddChannelGroup(clock),
        };
        definition.Add(Mdf4ChannelDefinition.UInt8("value"));
        if (localMaster)
        {
            definition.AddTime();
        }

        Action add = () => writer.AddChannelGroup(definition);
        add.Should().Throw<ArgumentException>().WithMessage("*remote master*");
    }

    [Theory]
    [InlineData("clock", "clock")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Marker_Can_Be_Scoped_To_A_Column_Group_With_A_Remote_Time_Master(string? masterName, string? storedName)
    {
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            var clock = new Mdf4ChannelGroupDefinition(masterName);
            clock.AddTime();
            var remote = new Mdf4ChannelGroupDefinition("remote") { UseColumnStorage = true, RemoteMaster = writer.AddChannelGroup(clock) };
            Mdf4ChannelDefinition value = remote.Add(Mdf4ChannelDefinition.UInt8("value"));
            Mdf4ChannelGroupWriter group = writer.AddChannelGroup(remote);
            Mdf4Event marker = writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 1)
            {
                ChannelGroups = new[] { group },
                Channels = new[] { value },
            });
            marker.Scope.Select(s => s.ChannelGroupName).Should().Equal(storedName, storedName);
        }, new Mdf4WriterOptions { Version = Mdf4Version.V420 });
        using Mdf4File file = MdfTestFile.Open(bytes);
        Mdf4EventScope[] scopes = file.Events.Single().Scope.ToArray();
        scopes.Select(s => s.ChannelGroupName).Should().Equal(storedName, storedName);
        Mdf4Channel actual = file.FindChannel("value")!;
        scopes[0].ChannelGroup.Should().BeSameAs(actual.ChannelGroup);
        scopes[1].Channel.Should().BeSameAs(actual);
    }

    [Fact]
    public void Compressed_Column_Length_Must_Still_Match_The_Index_When_Read()
    {
        byte[] bytes = CreateFile(compressed: true);
        using Mdf4File file = MdfTestFile.Open(bytes);
        Mdf4Channel speed = file.FindChannel("speed")!;
        speed.ReadDoubles(0, 1).Should().Equal(10);

        RawBlock head = file.Reader.ReadBlock(speed.ChannelGroup.DataGroup.DataLink, "##LD");
        RawBlock tail = file.Reader.ReadBlock(head.Link(0), "##LD");
        BlockHeader second = file.Reader.ReadHeader(head.Link(2));
        byte[] shorter = file.Reader.ReadBlock(tail.Link(1), "##DZ").Data;
        shorter.CopyTo(bytes, (int)second.DataOffset);

        Action read = () => speed.ReadDoubles(2, 1);
        read.Should().Throw<Mdf4FormatException>().WithMessage("*length changed since*indexed*");
    }

    [Theory]
    [InlineData(410, 0, 0, 1)]
    [InlineData(420, 1, 0, 1)]
    [InlineData(420, 0, (int)Mdf4ChannelGroupFlags.VariableLengthSignalData, 0)]
    [InlineData(420, 0, 0, 0)]
    public void Column_Lists_Require_A_Sorted_Fixed_Width_Group_In_V420(int version, int recordIdSize, int flags, int width)
    {
        var raw = new RawMdf();
        PendingBlock cg = raw.ChannelGroup(0, 0, (uint)width, 0, null, flags: (ushort)flags);
        PendingBlock ld = List(raw, null, Array.Empty<PendingBlock>(), equalCount: 1);
        using Mdf4File file = MdfTestFile.Open(raw.Build(raw.DataGroup((byte)recordIdSize, cg, ld), version: (ushort)version));
        Action read = () => file.ChannelGroups.Single().ReadRecordBytes().ToArray();
        read.Should().Throw<Mdf4FormatException>().WithMessage("*LD data list*");
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(14)]
    public void Column_List_Stores_One_Synchronization_Value_Per_Flag_And_Block(int flags)
    {
        int syncValues = flags == 14 ? 6 : 2;
        foreach (bool complete in new[] { true, false })
        {
            var raw = new RawMdf();
            PendingBlock first = raw.Leaf("##DV", new byte[] { 42 }, false);
            PendingBlock second = raw.Leaf("##DV", new byte[] { 43 }, false);
            var fields = new byte[16 + 8 * (syncValues - (complete ? 0 : 1))];
            fields[0] = (byte)(flags | 1);
            fields[4] = 2;
            fields[8] = 1;
            PendingBlock ld = raw.Block("##LD", new object?[] { null, first, second }, fields);
            PendingBlock cg = raw.ChannelGroup(0, 2, 1, 0, null);
            using Mdf4File file = MdfTestFile.Open(raw.Build(raw.DataGroup(0, cg, ld), version: 420));
            Mdf4ChannelGroup group = file.ChannelGroups.Single();
            if (complete)
            {
                group.ReadRecordBytes().Select(record => record.Single()).Should().Equal(42, 43);
            }
            else
            {
                Action read = () => group.ReadRecordBytes().ToArray();
                read.Should().Throw<Mdf4FormatException>().WithMessage("*synchronization values*");
            }
        }
    }

    [Theory]
    [InlineData(2, 1, 0, 0, "complete records")]
    [InlineData(2, 2, 0, 1, "DI data")]
    [InlineData(2, 2, 2, 1, "DI data")]
    [InlineData(2, 4, 0, 0, "declares 1 records")]
    public void Column_Payload_Sizes_Must_Agree_With_The_Record_Layout_And_Count(
        int width, int valueBytes, int flagWidth, int flagBytes, string expected)
    {
        var raw = new RawMdf();
        PendingBlock dv = raw.Leaf("##DV", new byte[valueBytes], false);
        PendingBlock?[]? invalid = flagBytes == 0 ? null : new[] { raw.Leaf("##DI", new byte[flagBytes], false) };
        PendingBlock ld = List(raw, null, new[] { dv }, sampleOffset: 0, invalidation: invalid);
        PendingBlock cg = raw.ChannelGroup(0, 1, (uint)width, (uint)flagWidth, null);
        using Mdf4File file = MdfTestFile.Open(raw.Build(raw.DataGroup(0, cg, ld), version: 420));
        Action read = () => file.ChannelGroups.Single().ReadRecordBytes().ToArray();
        read.Should().Throw<Mdf4FormatException>().WithMessage($"*{expected}*");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Every_Value_Link_Must_Point_To_A_Leaf_Without_Links(bool missing)
    {
        var raw = new RawMdf();
        PendingBlock dv = raw.Block("##DV", new object?[1], new byte[] { 42 });
        PendingBlock ld = List(raw, null, new[] { dv }, equalCount: 1);
        if (missing)
        {
            ld.Links[1] = null;
        }

        PendingBlock cg = raw.ChannelGroup(0, 1, 1, 0, null);
        using Mdf4File file = MdfTestFile.Open(raw.Build(raw.DataGroup(0, cg, ld), version: 420));
        Action read = () => file.ChannelGroups.Single().ReadRecordBytes().ToArray();
        read.Should().Throw<Mdf4FormatException>().WithMessage(missing ? "*missing its value block*" : "*must not have links*");
    }

    [Fact]
    public void An_Empty_Value_Block_Contributes_No_Records()
    {
        var raw = new RawMdf();
        PendingBlock dv = raw.Leaf("##DV", Array.Empty<byte>(), false);
        PendingBlock ld = List(raw, null, new[] { dv }, equalCount: 1);
        PendingBlock cg = raw.ChannelGroup(0, 0, 1, 0, null);
        using Mdf4File file = MdfTestFile.Open(raw.Build(raw.DataGroup(0, cg, ld), version: 420));
        file.ChannelGroups.Single().ReadRecordBytes().Should().BeEmpty();
    }

    internal static byte[] CreateFile(bool compressed, bool wrongInvalidationSize = false, ulong tailOffset = 4, ulong equalCount = 2, ulong? tailEqualCount = null)
    {
        var raw = new RawMdf();
        PendingBlock time = raw.Channel("time", Mdf4ChannelType.Master, Mdf4DataType.UnsignedIntegerLe, 0, 8, sync: Mdf4SyncType.Time);
        PendingBlock master = raw.ChannelGroup(0, 5, 1, 0, time);
        PendingBlock times = raw.Leaf("##DV", new byte[] { 0, 1, 2, 3, 4 }, compressed);
        PendingBlock timeList = List(raw, null, new[] { times }, equalCount: 5);

        PendingBlock speed = raw.Channel("speed", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 16, flags: Mdf4ChannelFlags.InvalidationBitValid);
        PendingBlock group = raw.ChannelGroup(0, 5, 2, 1, speed, flags: (ushort)Mdf4ChannelGroupFlags.RemoteMaster, masterGroup: master);
        PendingBlock first = raw.Leaf("##DV", new byte[] { 10, 0, 20, 0 }, compressed);
        PendingBlock second = raw.Leaf("##DV", new byte[] { 30, 0, 40, 0 }, compressed);
        PendingBlock third = raw.Leaf("##DV", new byte[] { 50, 0 }, compressed);
        PendingBlock invalid = raw.Leaf("##DI", wrongInvalidationSize ? new byte[] { 0 } : new byte[] { 0, 1 }, compressed);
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

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true, true)]
    public void Fragmented_Arrays_Select_Storage_And_Count_Per_Component(bool firstColumn, bool secondColumn, bool wrongCount = false)
    {
        var raw = new RawMdf();
        PendingBlock Stream(bool column, params byte[] data) =>
            column ? List(raw, null, new[] { raw.Leaf("##DV", data, true) }) : raw.DataBlock(data);

        var first = Stream(firstColumn, 1, 41, 5, 43);
        var second = Stream(secondColumn, 3, 42);
        var fields = new byte[40];
        fields[1] = (byte)Mdf4ArrayStorage.DataGroup;
        fields[2] = 1;
        fields[16] = 2;
        fields[24] = 2;
        fields[32] = wrongCount ? (byte)2 : (byte)1;
        var array = raw.Block("##CA", new object?[] { null, first, second }, fields);
        var sensor = raw.Channel("a", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 1, 8, composition: array);
        var time = raw.Channel("t", Mdf4ChannelType.Master, Mdf4DataType.UnsignedIntegerLe, 0, 8, sensor, Mdf4SyncType.Time,
            conversion: raw.Linear(0.5, 1));
        var group = raw.ChannelGroup(0, 2, 2, 0, time);
        using var file = MdfTestFile.Open(raw.Build(raw.DataGroup(0, group, first), version: 420));
        var channel = file.FindChannel("a")!;
        channel.ReadArrayElement(0).Should().Equal(new Mdf4ArraySample(1.5, 41d), new Mdf4ArraySample(3.5, 43d));
        if (wrongCount)
            Assert.Throws<Mdf4FormatException>(() => channel.ReadArrayElement(1).ToArray());
        else
            channel.ReadArrayElement(1).Single().Should().Be(new Mdf4ArraySample(2.5, 42d));
        channel.ReadArrayElement(0).Count().Should().Be(2);
    }
}
