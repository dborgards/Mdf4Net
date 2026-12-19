using System;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using Mdf4Net.Tests.Infrastructure;
using Xunit;

namespace Mdf4Net.Tests;

public sealed class ChannelArrayTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Fragmented_Arrays_Have_Independent_Timelines(bool unsorted)
    {
        var raw = new RawMdf();
        var first = raw.DataBlock(unsorted ? new byte[] { 10, 1, 41, 11, 3, 42, 10, 5, 43 } : new byte[] { 1, 41, 5, 43 });
        var fields = new byte[40];
        fields[1] = unsorted ? (byte)1 : (byte)2;
        fields[2] = 1;
        fields[16] = 2;
        fields[24] = 2;
        fields[32] = 1;
        var array = raw.Block("##CA", unsorted ? new object?[1] : new object?[] { null, first, raw.DataBlock(new byte[] { 3, 42 }) }, fields);
        var sensor = raw.Channel("a", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 1, 8, composition: array);
        var master = raw.Channel("t", Mdf4ChannelType.Master, Mdf4DataType.UnsignedIntegerLe, 0, 8, sensor, Mdf4SyncType.Time);
        var group = raw.ChannelGroup(10, 2, 2, 0, master);
        using var file = MdfTestFile.Open(raw.Build(raw.DataGroup(unsorted ? (byte)1 : (byte)0, group, first)));
        var channel = file.FindChannel("a")!;
        channel.ReadArrayElement(0).Select(s => s.Value).Should().Equal(41d, 43d);
        channel.ReadArrayElement(1).Single().Should().Be(new Mdf4ArraySample(3, 42d));
    }

    [Fact]
    public void Matrix_Has_Independent_Coordinates_And_Leaves_Following_Channel_Intact()
    {
        var bytes = MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("arrays");
            var channel = definition.Add(new Mdf4ChannelDefinition("matrix", Mdf4DataType.SignedIntegerBe, 16)
            {
                ChannelArray = new Mdf4ArrayDefinition(new[] { 2, 3 }, new[] { 1d, 2 }, new[] { 3d, 4, 5 }),
                CanBeInvalid = true,
            });
            var after = definition.Add(Mdf4ChannelDefinition.UInt8("after"));
            var group = writer.AddChannelGroup(definition);
            group.BeginRecord().SetArray(channel, new[] { 1d, -2, 3, 4, 5, 6 }).Set(after, 42).Commit();
            group.BeginRecord().Commit();
        });
        using var file = MdfTestFile.Open(bytes);
        var matrix = file.FindChannel("matrix")!;
        matrix.ChannelArray!.Dimensions.Should().Equal(2, 3);
        matrix.ChannelArray.FixedAxes[1].Should().Equal(3d, 4, 5);
        matrix.ReadArrayElement(0, 1).Select(a => a.Value).Should().Equal(-2d, null);
        var values = matrix.ReadValues();
        ((object?[,])values[0]!)[0, 1].Should().Be(-2d);
        ((object?[,])values[0]!)[1, 2].Should().Be(6d);
        ((object?[,])values[1]!)[1, 2].Should().BeNull();
        file.FindChannel("after")!.ReadDoubles().Should().Equal(42d, 0d);
    }

    [Fact]
    public void Inverse_Layout_Uses_Individual_Invalidation_Bits_And_Axis_References()
    {
        var raw = new RawMdf();
        var fields = new byte[32];
        fields[2] = 2;
        fields[4] = 0x50;
        fields[8] = 1;
        fields[12] = 2;
        fields[16] = 2;
        fields[24] = 3;
        var array = raw.Block("##CA", new object?[9], fields);
        array.Links[1] = raw.Linear(2, 1);
        var axis = raw.Channel("axis", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 6, 8);
        var sensor = raw.Channel("matrix", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8,
            axis, flags: Mdf4ChannelFlags.InvalidationBitValid, invalidationBit: 1, composition: array);
        var group = raw.ChannelGroup(0, 1, 7, 2, sensor);
        var dg = raw.DataGroup(0, group, raw.DataBlock(new byte[] { 0, 3, 1, 4, 2, 5, 7, 0, 2 }));
        array.Links[3] = dg;
        array.Links[4] = group;
        array.Links[5] = axis;
        using var file = MdfTestFile.Open(raw.Build(dg));
        var channel = file.FindChannel("matrix")!;
        channel.ChannelArray!.AxisChannels[0].Should().BeSameAs(file.FindChannel("axis"));
        channel.ChannelArray.AxisConversions[0]!.ConvertToDouble(2).Should().Be(5);
        var value = (object?[,])channel.ReadValues().Single()!;
        value[0, 2].Should().BeNull();
        value[1, 1].Should().Be(4d);
        channel.ReadArrayElement(1, 0).Single().Value.Should().Be(3d);
        channel.ReadArrayElement(0, 2).Single().Value.Should().BeNull();
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(0.25)]
    public void Integer_Arrays_Reject_Nonintegral_Values(double value)
    {
        using var stream = new MemoryStream();
        using var writer = Mdf4Writer.Create(stream, leaveOpen: true);
        var definition = new Mdf4ChannelGroupDefinition("grid");
        var channel = definition.Add(new Mdf4ChannelDefinition("a", Mdf4DataType.UnsignedIntegerLe, 8)
        {
            ChannelArray = new Mdf4ArrayDefinition(new[] { 1 }),
        });
        var group = writer.AddChannelGroup(definition);
        Action set = () => group.BeginRecord().SetArray(channel, new[] { value });
        set.Should().Throw<ArgumentOutOfRangeException>();
        group.RecordCount.Should().Be(0);
    }
}
