using System;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using Mdf4Net.Tests.Infrastructure;
using Xunit;

namespace Mdf4Net.Tests;

public sealed class ExtendedStorageTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Reduction_Columns_Share_One_Invalidation_Section_Per_Triplet(bool compressed)
    {
        var raw = new RawMdf();
        var values = raw.Leaf("##RV", new byte[] { 5, 1, 9, 8, 6, 10 }, compressed);
        var flags = raw.Leaf("##RI", new byte[] { 0, 1 }, compressed);
        var ld = new byte[16];
        ld[3] = 128;
        ld[4] = 1;
        var list = raw.Block("##LD", new object?[] { null, values, flags }, ld);
        var fields = new byte[24];
        fields[0] = 2;
        BitConverter.GetBytes(0.1).CopyTo(fields, 8);
        fields[16] = 1;
        fields[17] = 3;
        var level = raw.Block("##SR", new object?[] { null, list }, fields);
        var c = raw.Channel("value", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8,
            flags: Mdf4ChannelFlags.InvalidationBitValid);
        var group = raw.ChannelGroup(0, 2, 1, 1, c);
        group.Links[4] = level;
        using var file = MdfTestFile.Open(raw.Build(raw.DataGroup(0, group, raw.DataBlock(new byte[4])), version: 420));
        var reduction = file.ChannelGroups.Single().SampleReductions.Single();
        reduction.Dominant.Should().BeTrue();
        var samples = reduction.Read(file.FindChannel("value")!).ToArray();
        samples[0].Should().Be(new Mdf4ReducedSample(5, 1, 9, false));
        samples[1].IsInvalid.Should().BeTrue();
    }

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


    [Fact]
    public void Decimal_Raster_Boundaries_Start_New_Intervals_And_Close_The_Group()
    {
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("raster");
            definition.AddTime();
            var value = definition.Add(Mdf4ChannelDefinition.UInt8("v"));
            var group = writer.AddChannelGroup(definition);
            group.BeginRecord(0.2).Set(value, 2).Commit();
            group.BeginRecord(0.29999).Set(value, 4).Commit();
            group.BeginRecord(0.3).Set(value, 7).Commit();
            group.BeginRecord(0.4).Set(value, 8).Commit();
            writer.AddSampleReduction(group, 0.1);
            Action append = () => group.BeginRecord(0.5).Commit();
            append.Should().Throw<InvalidOperationException>();
        });
        using var file = MdfTestFile.Open(bytes);
        var channel = file.FindChannel("v")!;
        var level = channel.ChannelGroup.SampleReductions.Single();
        level.Read(channel).Select(r => r.Mean).Should().Equal(3d, 7d, 8d);
    }
}
