using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using Mdf4Net.BusLogging;
using Mdf4Net.Tests.Infrastructure;
using Xunit;

namespace Mdf4Net.Tests;

public sealed class BusEventTests
{
    [Theory]
    [InlineData(Mdf4BusEventType.CanRemoteFrame)]
    [InlineData(Mdf4BusEventType.CanErrorFrame)]
    [InlineData(Mdf4BusEventType.CanOverloadFrame)]
    [InlineData(Mdf4BusEventType.LinFrame)]
    [InlineData(Mdf4BusEventType.LinChecksumError)]
    [InlineData(Mdf4BusEventType.LinReceiveError)]
    [InlineData(Mdf4BusEventType.LinTransmissionError)]
    [InlineData(Mdf4BusEventType.LinSyncError)]
    [InlineData(Mdf4BusEventType.LinWakeUp)]
    [InlineData(Mdf4BusEventType.LinSpike)]
    [InlineData(Mdf4BusEventType.LinLongDom)]
    [InlineData(Mdf4BusEventType.EthernetFrame)]
    [InlineData(Mdf4BusEventType.EthernetChecksumError)]
    [InlineData(Mdf4BusEventType.EthernetLengthError)]
    [InlineData(Mdf4BusEventType.EthernetReceiveError)]
    public void Bus_Types_Are_Written_As_Named_Compositions(Mdf4BusEventType type)
    {
        bool payload = type is Mdf4BusEventType.CanErrorFrame or Mdf4BusEventType.LinFrame or Mdf4BusEventType.LinChecksumError
            or Mdf4BusEventType.LinReceiveError or >= Mdf4BusEventType.EthernetFrame;
        byte[] data = payload ? new byte[] { 1, 0, 3 } : Array.Empty<byte>();
        var bytes = MdfTestFile.Write(writer =>
        {
            var bus = writer.AddBusEventGroup(type);
            bus.Write(1.25, data: data, busChannel: 3);
            bus.Write(1.5);
        });
        using var file = MdfTestFile.Open(bytes);
        var events = file.ReadBusEvents().ToArray();
        events[0].Type.Should().Be(type);
        events[0].Fields["BusChannel"].Should().Be(3UL);
        events[0].Timestamp.Should().Be(1.25);
        events[0].Data.ToArray().Should().Equal(data);
        events[1].Data.Length.Should().Be(0);
    }

    [Theory]
    [InlineData("FLX_Frame", Mdf4BusEventType.FlexRayFrame)]
    [InlineData("MOST_Message", Mdf4BusEventType.MostMessage)]
    public void Captured_Structures_Retain_Extra_Members(string name, Mdf4BusEventType type)
    {
        var raw = new RawMdf();
        var data = raw.Channel(name + ".DataBytes", Mdf4ChannelType.FixedLength, Mdf4DataType.ByteArray, 2, 16);
        var info = raw.Channel(name + ".Extra", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 1, 8, data);
        var frame = raw.Channel(name, Mdf4ChannelType.FixedLength, Mdf4DataType.ByteArray, 1, 24, composition: info);
        var time = raw.Channel("t", Mdf4ChannelType.Master, Mdf4DataType.UnsignedIntegerLe, 0, 8, frame, Mdf4SyncType.Time);
        var group = raw.ChannelGroup(0, 1, 4, 0, time, flags: 2);
        using var file = MdfTestFile.Open(raw.Build(raw.DataGroup(0, group, raw.DataBlock(new byte[] { 1, 2, 3, 4 }))));
        var item = file.ReadBusEvents().Single();
        item.Type.Should().Be(type);
        item.Fields["Extra"].Should().Be(2UL);
        item.Data.ToArray().Should().Equal(3, 4);
    }

    [Fact]
    public void Ethernet_Addresses_And_Length_Are_Owned_By_The_Writer()
    {
        byte[] source = { 0, 1, 2, 3, 4, 5 };
        byte[] target = { 6, 7, 8, 9, 10, 11 };
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            var group = writer.AddBusEventGroup(Mdf4BusEventType.EthernetFrame, 2);
            foreach (string key in new[] { "BusChannel", "DataLength", "DataBytes", "unknown" })
            {
                Action bad = () => group.Write(0, new Dictionary<string, ulong> { [key] = 1 });
                bad.Should().Throw<ArgumentException>();
            }
            ((Action)(() => group.Write(0, source: new byte[5]))).Should().Throw<ArgumentException>();
            ((Action)(() => group.Write(0, data: new byte[3]))).Should().Throw<ArgumentException>();
            group.Write(1, new Dictionary<string, ulong> { ["EtherType"] = 0x800 },
                new byte[] { 1, 2 }, source: source, destination: target);
        });
        using var file = MdfTestFile.Open(bytes);
        var item = file.ReadBusEvents().Single();
        item.Fields["EtherType"].Should().Be(0x800UL);
        ((byte[])item.Fields["Source"]!).Should().Equal(source);
        ((byte[])item.Fields["Destination"]!).Should().Equal(target);
        item.Data.ToArray().Should().Equal(1, 2);
    }

    [Fact]
    public void Unsupported_Writes_Are_Rejected_Without_Introducing_Phantom_Groups()
    {
        using var output = new MemoryStream();
        using var writer = Mdf4Writer.Create(output);
        const Mdf4BusEventType Lin = Mdf4BusEventType.LinFrame;
        ((Action)(() => BusEvents.AddBusEventGroup(null!, Lin))).Should().Throw<ArgumentNullException>();
        ((Action)(() => writer.AddBusEventGroup(Lin, 0))).Should().Throw<ArgumentOutOfRangeException>();
        ((Action)(() => writer.AddBusEventGroup(Lin, 65536))).Should().Throw<ArgumentOutOfRangeException>();
        ((Action)(() => writer.AddBusEventGroup((Mdf4BusEventType)999))).Should().Throw<ArgumentOutOfRangeException>();
        ((Action)(() => writer.AddBusEventGroup(Mdf4BusEventType.FlexRayFrame))).Should().Throw<NotSupportedException>();
        ((Action)(() => writer.AddBusEventGroup(Mdf4BusEventType.MostMessage))).Should().Throw<NotSupportedException>();
        writer.ChannelGroups.Should().BeEmpty();
        var remote = writer.AddBusEventGroup(Mdf4BusEventType.CanRemoteFrame);
        ((Action)(() => remote.Write(0, data: new byte[1]))).Should().Throw<ArgumentException>();
        writer.ChannelGroups.Single().RecordCount.Should().Be(0);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Remote_Clock_Length_Must_Agree_With_The_Frame_Count(int samples)
    {
        var raw = new RawMdf();
        var time = raw.Channel("t", Mdf4ChannelType.Master, Mdf4DataType.UnsignedIntegerLe, 0, 8, sync: Mdf4SyncType.Time);
        var master = raw.ChannelGroup(0, 2, 1, 0, time);
        var id = raw.Channel("ID", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8);
        var frame = raw.Channel("LIN_Frame", Mdf4ChannelType.FixedLength, Mdf4DataType.ByteArray, 0, 8, composition: id);
        var bus = raw.ChannelGroup(0, (ulong)samples, 1, 0, frame,
            flags: (ushort)(Mdf4ChannelGroupFlags.BusEvent | Mdf4ChannelGroupFlags.RemoteMaster), masterGroup: master);
        var dg = raw.DataGroup(0, bus, raw.DataBlock(new byte[samples]));
        using var file = MdfTestFile.Open(raw.Build(raw.DataGroup(0, master, raw.DataBlock(new byte[] { 1, 3 }), dg), version: 420));
        if (samples == 2) file.ReadBusEvents().Select(e => e.Timestamp).Should().Equal(1, 3);
        else ((Action)(() => file.ReadBusEvents().ToArray())).Should().Throw<Mdf4FormatException>();
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("missing clock")]
    [InlineData("wrong bus")]
    [InlineData("numeric payload")]
    [InlineData("signed length")]
    [InlineData("length overflow")]
    public void Invalid_Capture_Layouts_Are_Rejected(string fault)
    {
        var raw = new RawMdf();
        var data = raw.Channel("DataBytes", Mdf4ChannelType.FixedLength,
            fault == "numeric payload" ? Mdf4DataType.UnsignedIntegerLe : Mdf4DataType.ByteArray, 2, 8);
        var size = raw.Channel(fault == "duplicate" ? "x.DataBytes" : "DataLength", Mdf4ChannelType.FixedLength,
            fault == "signed length" ? Mdf4DataType.SignedIntegerLe : Mdf4DataType.UnsignedIntegerLe, 1, 8, data);
        var frame = raw.Channel("LIN_Frame", Mdf4ChannelType.FixedLength, Mdf4DataType.ByteArray, 1, 16, composition: size);
        var first = fault == "missing clock" ? frame : raw.Channel("t", Mdf4ChannelType.Master,
            Mdf4DataType.UnsignedIntegerLe, 0, 8, frame, Mdf4SyncType.Time);
        var group = raw.ChannelGroup(0, 1, 3, 0, first, flags: 2);
        var si = new byte[8];
        si[1] = fault == "wrong bus" ? (byte)Mdf4BusType.Can : (byte)Mdf4BusType.None;
        group.Links[3] = raw.Block("##SI", new object?[3], si);
        var bytes = new byte[] { 0, fault == "length overflow" ? (byte)2 : (byte)1, 42 };
        using var file = MdfTestFile.Open(raw.Build(raw.DataGroup(0, group, raw.DataBlock(bytes))));
        ((Action)(() => file.ReadBusEvents().Single())).Should().Throw<Mdf4FormatException>();
    }

    [Fact]
    public void Invalid_Frames_Are_Skipped_And_Invalid_Members_Remain_Null()
    {
        var raw = new RawMdf();
        const Mdf4ChannelFlags Validity = Mdf4ChannelFlags.InvalidationBitValid;
        var id = raw.Channel("ID", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 1, 8,
            flags: Validity, invalidationBit: 1);
        var frame = raw.Channel("LIN_Frame", Mdf4ChannelType.FixedLength, Mdf4DataType.ByteArray, 1, 8,
            composition: id, flags: Validity);
        var time = raw.Channel("t", Mdf4ChannelType.Master, Mdf4DataType.UnsignedIntegerLe, 0, 8,
            frame, Mdf4SyncType.Time, flags: Validity, invalidationBit: 2, conversion: raw.Linear(0.5, 1));
        var bus = raw.ChannelGroup(0, 3, 2, 1, time, flags: 2);
        var records = raw.DataBlock(new byte[] { 1, 10, 1, 2, 20, 2, 3, 30, 4 });
        using var file = MdfTestFile.Open(raw.Build(raw.DataGroup(0, bus, records)));
        var item = file.ReadBusEvents().Single();
        item.Timestamp.Should().Be(2);
        item.Fields["ID"].Should().BeNull();
    }
}
