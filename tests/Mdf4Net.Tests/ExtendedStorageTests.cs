using System;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using Mdf4Net.Tests.Infrastructure;
using Xunit;

namespace Mdf4Net.Tests;

public sealed class ExtendedStorageTests
{
    [Fact]
    public void Record_Ids_Maximum_Length_And_Canopen_Dates_Round_Trip()
    {
        DateTime stamp = new(2026, 12, 19, 10, 11, 12, 345);
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            var a = new Mdf4ChannelGroupDefinition("A") { UseRecordIds = true };
            var length = a.Add(Mdf4ChannelDefinition.UInt8("count"));
            var data = a.Add(new Mdf4ChannelDefinition("data", Mdf4DataType.ByteArray, 64)
            {
                ChannelType = Mdf4ChannelType.MaximumLength,
                LengthChannel = length,
            });
            var first = writer.AddChannelGroup(a);
            var b = new Mdf4ChannelGroupDefinition("B") { ShareDataGroupWith = first };
            var date = b.Add(Mdf4ChannelDefinition.CanOpenDate("date"));
            var time = b.Add(Mdf4ChannelDefinition.CanOpenTime("time"));
            var second = writer.AddChannelGroup(b);
            first.BeginRecord().Set(data, new byte[] { 1, 2 }).Commit();
            second.BeginRecord().Set(date, stamp).Set(time, stamp).Commit();
            first.BeginRecord().Set(data, new byte[] { 3 }).Commit();
        });
        using var file = MdfTestFile.Open(bytes);
        file.DataGroups.Single().ChannelGroups.Should().HaveCount(2);
        file.FindChannel("count")!.ReadDoubles().Should().Equal(2, 1);
        ((byte[])file.FindChannel("data")!.ReadValues()[1]!).Should().Equal(3);
        file.FindChannel("date")!.ReadValues().Single().Should().Be(stamp);
        file.FindChannel("time")!.ReadValues().Single().Should().Be(stamp);
    }
}
