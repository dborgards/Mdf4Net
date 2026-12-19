using System;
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
}
