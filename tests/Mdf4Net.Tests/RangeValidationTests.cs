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

public sealed class RangeValidationTests
{
    [Fact]
    public void A_Group_Without_A_Master_Uses_Absolute_Record_Indices()
    {
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("Values");
            definition.Add(Mdf4ChannelDefinition.UInt8("v"));
            Mdf4ChannelGroupWriter group = writer.AddChannelGroup(definition);
            group.WriteRecord(new byte[] { 10 });
            group.WriteRecord(new byte[] { 20 });
            group.WriteRecord(new byte[] { 30 });
        });
        using Mdf4File file = MdfTestFile.Open(bytes);
        Mdf4ChannelGroup group = file.ChannelGroups.Single();

        group.ReadTimestamps(1, 10).Should().Equal(1, 2);
        group.ReadTimestamps(1, 0).Should().BeEmpty();
        group.FindRecord(-1).Should().Be(0);
        group.FindRecord(1.25).Should().Be(2);
        group.FindRecord(double.PositiveInfinity).Should().Be(3);
        ((Action)(() => group.FindRecord(double.NaN))).Should().Throw<ArgumentOutOfRangeException>().WithParameterName("time");
        ((Action)(() => group.ReadTimestamps(-1, 1))).Should().Throw<ArgumentOutOfRangeException>().WithParameterName("start");
        ((Action)(() => group.ReadTimestamps(1, -1))).Should().Throw<ArgumentOutOfRangeException>().WithParameterName("count");
    }

    [Fact]
    public void A_Remote_Master_Provides_Timestamps_And_Time_Lookup()
    {
        using Mdf4File file = MdfTestFile.Open(RemoteMasterReaderTests.BuildRemoteMaster());
        Mdf4ChannelGroup remote = file.ChannelGroups.First();
        remote.ReadTimestamps(1, 2).Should().Equal(0.75, 1);
        remote.FindRecord(0.6).Should().Be(1);
    }

    [Fact]
    public void Remote_Master_Ranges_Require_Matching_Record_Counts()
    {
        var raw = new RawMdf();
        PendingBlock t = raw.Channel("t", Mdf4ChannelType.Master, Mdf4DataType.UnsignedIntegerLe, 0, 8, sync: Mdf4SyncType.Time);
        PendingBlock master = raw.ChannelGroup(0, 2, 1, 0, t);
        PendingBlock masterDg = raw.DataGroup(0, master, raw.DataBlock(new byte[] { 10, 20 }));
        PendingBlock remote = raw.ChannelGroup(0, 1, 1, 0, null,
            flags: (ushort)Mdf4ChannelGroupFlags.RemoteMaster, masterGroup: master);
        using Mdf4File file = MdfTestFile.Open(raw.Build(raw.DataGroup(0, remote, raw.DataBlock(new byte[] { 42 }), masterDg), version: 420));
        Mdf4ChannelGroup group = file.ChannelGroups.First();

        ((Action)(() => group.ReadTimestamps(0, 1))).Should().Throw<Mdf4FormatException>().WithMessage("*remote master has 2*");
        ((Action)(() => group.FindRecord(1))).Should().Throw<Mdf4FormatException>().WithMessage("*remote master has 2*");
    }

    [Fact]
    public void Unsorted_Ranges_Use_The_Target_Groups_Records_And_Stop_At_Its_End()
    {
        byte[] bytes = UnsortedReaderTests.BuildUnsorted(1, out var expected, out int counters);
        using Mdf4File file = MdfTestFile.Open(bytes);
        Mdf4ChannelGroup counter = file.ChannelGroups.Single(group => group.Name == "Counter");
        counter.FindRecord(1.25).Should().Be(3);
        counter.FindRecord(double.PositiveInfinity).Should().Be(counters);
        counter.ReadTimestamps(counters - 2, 10).Should().Equal((counters - 2) * 0.5, (counters - 1) * 0.5);
        counter.ReadTimestamps(counters + 1, 1).Should().BeEmpty();

        Mdf4Channel text = file.FindChannel("text")!;
        text.ReadValues().Should().Equal(expected.Select(value => value.Text));
        text.ReadValues(1, 2).Should().Equal(expected.Skip(1).Take(2).Select(value => value.Text));
        Mdf4ChannelGroup signals = file.ChannelGroups.Single(group => group.IsVariableLengthSignalData);
        signals.ReadTimestamps(0, 2).Should().Equal(0, 1);
        signals.FindRecord(0.5).Should().Be(1);
        signals.CycleCount.Should().Be(0);
        signals.FindRecord(0).Should().Be(0);
        signals.FindRecord(double.PositiveInfinity).Should().Be(expected.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Time_Lookup_Skips_Invalid_Master_Samples(bool unsorted)
    {
        var raw = new RawMdf();
        PendingBlock master = raw.Channel("t", Mdf4ChannelType.Master, Mdf4DataType.UnsignedIntegerLe, 0, 8,
            sync: Mdf4SyncType.Time, flags: Mdf4ChannelFlags.InvalidationBitValid);
        byte[] values = { 5, 10, 255, 255, 20, 30 };
        PendingBlock cg = raw.ChannelGroup(1, (ulong)values.Length, 1, 1, master);
        using var records = new MemoryStream();
        for (int i = 0; i < values.Length; i++)
        {
            if (unsorted)
            {
                records.WriteByte(1);
            }

            records.WriteByte(values[i]);
            records.WriteByte(i is 2 or 3 ? (byte)1 : (byte)0);
        }

        PendingBlock dg = raw.DataGroup(unsorted ? (byte)1 : (byte)0, cg, raw.DataBlock(records.ToArray()));
        using Mdf4File file = MdfTestFile.Open(raw.Build(dg));
        Mdf4ChannelGroup group = file.ChannelGroups.Single();

        group.FindRecord(8).Should().Be(1);
        group.FindRecord(15).Should().Be(4);
        group.FindRecord(40).Should().Be(6);
    }

    [Fact]
    public void A_Virtual_Only_Group_Reads_Ranges_Without_Stored_Records()
    {
        var raw = new RawMdf();
        PendingBlock t = raw.Channel("t", Mdf4ChannelType.VirtualMaster, Mdf4DataType.UnsignedIntegerLe, 0, 0,
            sync: Mdf4SyncType.Time, conversion: raw.Linear(0.5, 0));
        PendingBlock cg = raw.ChannelGroup(0, 4, 0, 0, t);
        byte[] bytes = raw.Build(raw.DataGroup(0, cg, null));
        using Mdf4File file = MdfTestFile.Open(bytes);
        Mdf4ChannelGroup group = file.ChannelGroups.Single();

        group.ReadTimestamps(2, 5).Should().Equal(1, 1.5);
        group.FindRecord(0.6).Should().Be(2);

        Encoding.ASCII.GetBytes("UnFinMF ").CopyTo(bytes, 0);
        bytes[60] = 1;
        using Mdf4File unfinalized = MdfTestFile.Open(bytes);
        unfinalized.ChannelGroups.Single().CycleCount.Should().Be(0);
    }

    [Fact]
    public void The_Actual_Cycle_Count_Is_Reused_For_An_Unfinalized_File()
    {
        byte[] bytes = UnsortedReaderTests.BuildUnsorted(1, out var expected, out _);
        Encoding.ASCII.GetBytes("UnFinMF ").CopyTo(bytes, 0);
        bytes[60] = 1;
        using Mdf4File file = MdfTestFile.Open(bytes);
        Mdf4ChannelGroup group = file.ChannelGroups.Single(group => group.Name == "Samples");

        group.CycleCount.Should().Be((ulong)expected.Count);
        group.CycleCount.Should().Be((ulong)expected.Count);
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(1, 3)]
    public void A_Finalized_Group_Rejects_A_Bad_Record_Count_Or_Partial_Record(ulong cycles, int size)
    {
        var raw = new RawMdf();
        PendingBlock cg = raw.ChannelGroup(0, cycles, 2, 0, null);
        using Mdf4File file = MdfTestFile.Open(raw.Build(raw.DataGroup(0, cg, raw.DataBlock(new byte[size]))));

        ((Action)(() => file.ChannelGroups.Single().ReadTimestamps(0, 1))).Should().Throw<Mdf4FormatException>()
            .WithMessage("*data holds 1 complete records*");
    }

    [Theory]
    [InlineData(3, 0UL, 0U, 1024, "*outside its signal data*")]
    [InlineData(4, 1UL, 0U, 1024, "*outside its signal data*")]
    [InlineData(5, 0UL, 2U, 1024, "*VLSD length exceeds*")]
    [InlineData(8, 0UL, 4U, 3, "*MaxSignalDataSize*")]
    public void Indexed_Vlsd_Rejects_An_Out_Of_Bounds_Offset_Or_Length(int size, ulong offset, uint length, int limit, string message)
    {
        var payload = new byte[size];
        if (size >= 4)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(payload, length);
        }

        var raw = new RawMdf();
        PendingBlock sd = raw.Block("##SD", Array.Empty<object?>(), payload);
        using Mdf4File file = MdfTestFile.Open(raw.Build(SignalGroup(raw, sd, offset)), new Mdf4ReaderOptions { MaxSignalDataSize = limit });

        ((Action)(() => file.FindChannel("signal")!.ReadValues(0, 1))).Should().Throw<Mdf4FormatException>().WithMessage(message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(160_000)]
    public void Indexed_Vlsd_Reads_Empty_And_Large_Values(int size)
    {
        var payload = new byte[4 + size];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, (uint)size);
        payload.AsSpan(4).Fill(42);
        var raw = new RawMdf();
        PendingBlock sd = raw.Block("##SD", Array.Empty<object?>(), payload);
        using Mdf4File file = MdfTestFile.Open(raw.Build(SignalGroup(raw, sd, 0)));

        var result = (byte[])file.FindChannel("signal")!.ReadValues(0, 1).Single()!;
        result.Should().HaveCount(size).And.OnlyContain(value => value == 42);
    }

    [Fact]
    public void Grouped_Vlsd_Can_Resolve_Offsets_In_Reverse_Order()
    {
        using Mdf4File file = MdfTestFile.Open(GroupedSignals(5, 0));
        object?[] values = file.FindChannel("signal")!.ReadValues(0, 2);
        ((byte[])values[0]!).Should().Equal(2);
        ((byte[])values[1]!).Should().Equal(1);
    }

    [Theory]
    [InlineData(1UL)]
    [InlineData(11UL)]
    public void Grouped_Vlsd_Offsets_Must_Refer_To_The_Start_Of_A_Record(ulong offset)
    {
        using Mdf4File file = MdfTestFile.Open(GroupedSignals(offset));
        ((Action)(() => file.FindChannel("signal")!.ReadValues(0, 1))).Should().Throw<Mdf4FormatException>()
            .WithMessage("*does not identify a signal data record*");
    }

    [Theory]
    [InlineData("##TX")]
    [InlineData("##DZ")]
    public void Indexing_Rejects_Unsupported_Leaf_Types_And_Zip_Types(string id)
    {
        var raw = new RawMdf();
        var fields = new byte[24];
        fields[0] = (byte)'D';
        fields[1] = (byte)'T';
        fields[2] = 2;
        PendingBlock data = raw.Block(id, Array.Empty<object?>(), fields);
        PendingBlock cg = raw.ChannelGroup(0, 1, 1, 0, null);
        using Mdf4File file = MdfTestFile.Open(raw.Build(raw.DataGroup(0, cg, data)));
        string message = id == "##DZ" ? "*zip type 2*" : "*Expected ##DT or DZ data*";

        ((Action)(() => file.ChannelGroups.Single().ReadTimestamps(0, 1))).Should().Throw<Mdf4FormatException>().WithMessage(message);
    }

    [Fact]
    public void A_Data_Index_Clips_A_Read_At_Its_End_Or_Returns_An_Empty_Range()
    {
        var raw = new RawMdf();
        PendingBlock data = raw.DataBlock(new byte[] { 10, 20 });
        using var stream = new MemoryStream(raw.Build(null));
        var index = new DataIndex(new BlockReader(stream, Mdf4ReaderOptions.Default), data.Offset, "##DT");

        index.Read(2, 1).Should().BeEmpty();
        index.Read(1, 0).Should().BeEmpty();
        index.Read(1, 10).SelectMany(chunk => chunk).Should().Equal(20);
    }

    [Fact]
    public void The_Total_Logical_Data_Length_Must_Fit_In_Int64()
    {
        var raw = new RawMdf();
        PendingBlock first = raw.DataBlock(new byte[8]);
        PendingBlock second = raw.DataBlock(new byte[8]);
        PendingBlock list = List(raw, first, second);
        byte[] bytes = raw.Build(null);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan((int)first.Offset + 8), long.MaxValue / 2 + 64);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan((int)second.Offset + 8), long.MaxValue / 2 + 64);
        using var stream = new SparseStream(bytes);
        var reader = new BlockReader(stream, Mdf4ReaderOptions.Default);

        ((Action)(() => new DataIndex(reader, list.Offset, "##DT"))).Should()
            .Throw<Mdf4FormatException>().WithMessage("*Logical data length exceeds Int64*");
    }

    [Theory]
    [InlineData("record", "*middle of a record*")]
    [InlineData("signal prefix", "*VLSD length is truncated*")]
    [InlineData("signal value", "*VLSD value is truncated*")]
    public void A_Data_Block_That_Shrinks_After_Indexing_Cannot_Return_A_Partial_Value(string part, string message)
    {
        var raw = new RawMdf();
        bool records = part == "record";
        bool separatePrefix = part == "signal value";
        int indexedLength = part == "signal prefix" ? 4 : 1;
        byte[] compressed = Zlib.Compress(Array.Empty<byte>(), 0, 0);
        var fields = new byte[24 + compressed.Length];
        fields[0] = (byte)'S';
        fields[1] = (byte)'D';
        if (records)
        {
            fields[0] = (byte)'D';
            fields[1] = (byte)'T';
        }

        BinaryPrimitives.WriteInt64LittleEndian(fields.AsSpan(8), indexedLength);
        BinaryPrimitives.WriteInt64LittleEndian(fields.AsSpan(16), compressed.Length);
        compressed.CopyTo(fields, 24);
        PendingBlock dz = raw.Block("##DZ", Array.Empty<object?>(), fields);
        PendingBlock data = separatePrefix
            ? List(raw, raw.Block("##SD", Array.Empty<object?>(), new byte[] { 1, 0, 0, 0 }), dz)
            : dz;
        PendingBlock dg = records
            ? raw.DataGroup(0, raw.ChannelGroup(0, 1, 1, 0, null), data)
            : SignalGroup(raw, data, 0);
        byte[] bytes = raw.Build(dg);
        using var stream = new ChangingLengthStream(bytes, dz.Offset + BlockReader.HeaderSize);
        using Mdf4File file = Mdf4File.Open(stream);
        Action read = records
            ? () => file.ChannelGroups.Single().ReadTimestamps(0, 1)
            : () => file.FindChannel("signal")!.ReadValues(0, 1);
        read.Should().Throw<Mdf4FormatException>().WithMessage(message);
    }

    private static PendingBlock List(RawMdf raw, PendingBlock first, PendingBlock second)
    {
        var fields = new byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(fields.AsSpan(4), 2);
        return raw.Block("##DL", new object?[] { null, first, second }, fields);
    }

    // Only the metadata is present in memory. The index must not read the declared payloads.
    private sealed class SparseStream(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        public override long Length => long.MaxValue;
    }

    private sealed class ChangingLengthStream(byte[] bytes, long compressionFields) : MemoryStream(bytes, writable: false)
    {
        private bool _indexed;

        public override int Read(byte[] buffer, int offset, int count)
        {
            bool readingFields = Position == compressionFields && count == 24;
            int read = base.Read(buffer, offset, count);
            if (readingFields)
            {
                if (_indexed)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(offset + 8), 0);
                }

                _indexed = true;
            }

            return read;
        }
    }

    private static PendingBlock SignalGroup(RawMdf raw, PendingBlock data, ulong offset)
    {
        PendingBlock signal = raw.Channel("signal", Mdf4ChannelType.VariableLength, Mdf4DataType.ByteArray, 0, 64, data: data);
        PendingBlock cg = raw.ChannelGroup(0, 1, 8, 0, signal);
        var record = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(record, offset);
        return raw.DataGroup(0, cg, raw.DataBlock(record));
    }

    private static byte[] GroupedSignals(params ulong[] offsets)
    {
        var raw = new RawMdf();
        PendingBlock signalData = raw.ChannelGroup(2, 0, 10, 0, null, flags: (ushort)Mdf4ChannelGroupFlags.VariableLengthSignalData);
        PendingBlock signal = raw.Channel("signal", Mdf4ChannelType.VariableLength, Mdf4DataType.ByteArray, 0, 64, data: signalData);
        PendingBlock cg = raw.ChannelGroup(1, (ulong)offsets.Length, 8, 0, signal, next: signalData);
        var bytes = new byte[(9 * offsets.Length) + 12];
        for (int i = 0; i < offsets.Length; i++)
        {
            bytes[i * 9] = 1;
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan((i * 9) + 1), offsets[i]);
        }

        new byte[] { 2, 1, 0, 0, 0, 1, 2, 1, 0, 0, 0, 2 }.CopyTo(bytes, 9 * offsets.Length);
        return raw.Build(raw.DataGroup(1, cg, raw.DataBlock(bytes)));
    }
}
