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
        channel.ReadValues().Should().Equal(41d, 43d);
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
        Assert.Throws<InvalidOperationException>(() => file.FindChannel("after")!.ReadArrayElement(0).Single());
        Assert.Throws<ArgumentException>(() => matrix.ReadArrayElement(null!).Single());
        Assert.Throws<ArgumentException>(() => matrix.ReadArrayElement(1).Single());
        Assert.Throws<ArgumentOutOfRangeException>(() => matrix.ReadArrayElement(0, -1).Single());
        Assert.Throws<InvalidOperationException>(() => matrix.ReadDoubles());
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
        Assert.Throws<InvalidOperationException>(() => channel.ReadRawValues<byte>());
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
    [InlineData(-1)]
    [InlineData(256)]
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

    [Fact]
    public void Shapes_Require_Positive_Bounded_Dimensions_And_Matching_Axes()
    {
        foreach (var shape in new[] { null, Array.Empty<int>(), new int[33], new[] { 1, 0 }, new[] { int.MaxValue, 2 } })
            Assert.ThrowsAny<ArgumentException>(() => new Mdf4ArrayDefinition(shape!));

        int[] dimensions = { 2, 1 };
        double[] x = { 0, 1 };
        foreach (var axes in new[] { null, new[] { x }, new[] { x, x }, new[] { x, null! } })
            Assert.Throws<ArgumentException>(() => new Mdf4ArrayDefinition(dimensions, axes!));

        var definition = new Mdf4ArrayDefinition(dimensions, x, new[] { 2d });
        dimensions[0] = 5;
        x[0] = 4;
        definition.Dimensions.Should().Equal(2, 1);
        definition.Axes[0].Should().Equal(0, 1);
    }

    [Theory]
    [InlineData(0, 1, 0, 0, 1)]
    [InlineData(1, 0, 0, 0, 1)]
    [InlineData(1, 1, 3, 0, 1)]
    [InlineData(1, 1, 0, 0, 0)]
    [InlineData(1, 1, 0, 0, int.MaxValue)]
    [InlineData(1, 1, 0, 1, 2)]
    [InlineData(1, 2, 0, 0x30, 2)]
    [InlineData(33, 1, 0, 0, 1)]
    [InlineData(1, 1, 0, 0, 1, true)]
    public void Rejects_Malformed_Or_Unsupported_Array_Blocks(int rank, int links, int storage, int flags, int size, bool nested = false)
    {
        var raw = new RawMdf();
        var fields = new byte[24];
        fields[1] = (byte)storage;
        fields[2] = (byte)rank;
        fields[4] = (byte)flags;
        BitConverter.GetBytes(size).CopyTo(fields, 16);
        var array = raw.Block("##CA", new object?[links], fields);
        if (nested) array.Links[0] = array;
        var cn = raw.Channel("a", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8, composition: array);
        var bytes = raw.Build(raw.DataGroup(0, raw.ChannelGroup(0, 0, 1, 0, cn), null));
        Action open = () => MdfTestFile.Open(bytes).Dispose();
        if (rank > 32 || nested) Assert.Throws<NotSupportedException>(open);
        else Assert.Throws<Mdf4FormatException>(open);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(2, 1)]
    [InlineData(1, 8)]
    public void Rejects_Overlapping_Components_And_Offsets_Outside_The_Record(int stride, int invalidationStride)
    {
        var raw = new RawMdf();
        var fields = new byte[24];
        fields[2] = 1;
        fields[8] = (byte)stride;
        fields[12] = (byte)invalidationStride;
        fields[16] = 2;
        var array = raw.Block("##CA", new object?[1], fields);
        var cn = raw.Channel("a", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8,
            flags: Mdf4ChannelFlags.InvalidationBitValid, composition: array);
        var group = raw.ChannelGroup(0, 1, 2, 1, cn);
        using var file = MdfTestFile.Open(raw.Build(raw.DataGroup(0, group, raw.DataBlock(new byte[3]))));
        Assert.Throws<Mdf4FormatException>(() => file.FindChannel("a")!.ReadArrayElement(1).Single());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Reverse_Layout_Resolves_All_Quantity_Links_And_Uses_The_Remote_Clock(int samples)
    {
        var raw = new RawMdf();
        var fields = new byte[24];
        fields[2] = 1;
        fields[4] = 0x1f;
        BitConverter.GetBytes(-1).CopyTo(fields, 8);
        fields[16] = 2;
        var array = raw.Block("##CA", new object?[17], fields);
        var cn = raw.Channel("a", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8, composition: array);
        var master = raw.Channel("t", Mdf4ChannelType.Master, Mdf4DataType.UnsignedIntegerLe, 0, 8, sync: Mdf4SyncType.Time);
        var clock = raw.ChannelGroup(0, 2, 1, 0, master);
        var group = raw.ChannelGroup(0, (ulong)samples, 2, 0, cn, flags: (ushort)Mdf4ChannelGroupFlags.RemoteMaster, masterGroup: clock);
        var values = raw.DataGroup(0, group, raw.DataBlock(new byte[] { 1, 2, 3, 4, 5, 6 }.Take(samples * 2).ToArray()));
        var times = raw.DataGroup(0, clock, raw.DataBlock(new byte[] { 10, 20 }), values);
        foreach (int i in new[] { 1, 4, 7, 10, 14 })
        {
            array.Links[i] = times;
            array.Links[i + 1] = clock;
            array.Links[i + 2] = master;
        }
        using var file = MdfTestFile.Open(raw.Build(times, version: 420));
        var channel = file.FindChannel("a")!;
        var ca = channel.ChannelArray!;
        ca.ByteOffsetBase.Should().Be(-1);
        var quantities = new[] { ca.Output, ca.Comparison, ca.Inputs.Single(), ca.DynamicSizes.Single(), ca.AxisChannels.Single() };
        quantities.Should().OnlyContain(c => c == file.FindChannel("t"));
        if (samples == 2)
        {
            channel.ReadArrayElement(0).Should().Equal(new Mdf4ArraySample(10, 2d), new Mdf4ArraySample(20, 4d));
            ((object?[])channel.ReadRawValues()[0]!).Should().Equal(2UL, 1UL);
        }
        else Assert.Throws<Mdf4FormatException>(() => channel.ReadArrayElement(0).ToArray());
    }

    [Theory]
    [InlineData(255, 0, 1, 1)]
    [InlineData(256, 0, 1, 1)]
    [InlineData(10, 11, 1, 1)]
    [InlineData(10, 0, 2, 1)]
    [InlineData(10, 0, 1, 0)]
    [InlineData(10, 0, 1, 1, true)]
    public void Fragmented_Templates_Reject_Overflow_Overlap_And_Inconsistent_Layouts(int id, int sibling, int cycles, int size, bool sorted = false)
    {
        var raw = new RawMdf();
        var fields = new byte[40];
        fields[1] = (byte)Mdf4ArrayStorage.ChannelGroup;
        fields[2] = 1;
        fields[16] = 2;
        fields[24] = 1;
        var array = raw.Block("##CA", new object?[1], fields);
        var cn = raw.Channel("a", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8, composition: array);
        var other = sibling == 0 ? null : raw.ChannelGroup((ulong)sibling, 0, 1, 0, null);
        var group = raw.ChannelGroup((ulong)id, (ulong)cycles, (uint)size, 0, cn, next: other);
        var bytes = raw.Build(raw.DataGroup(sorted ? (byte)0 : (byte)1, group, null));
        Assert.Throws<Mdf4FormatException>(() => MdfTestFile.Open(bytes));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Only_Unfinished_Recordings_Tolerate_A_Truncated_Skipped_Component(bool finalized)
    {
        var raw = new RawMdf();
        var fields = new byte[40];
        fields[1] = (byte)Mdf4ArrayStorage.ChannelGroup;
        fields[2] = 1;
        fields[16] = 2;
        fields[24] = fields[32] = 1;
        var array = raw.Block("##CA", new object?[1], fields);
        var cn = raw.Channel("a", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8, composition: array);
        var group = raw.ChannelGroup(1, 1, 1, 0, cn);
        var dg = raw.DataGroup(1, group, raw.DataBlock(new byte[] { 2 }));
        using var file = MdfTestFile.Open(raw.Build(dg, finalized ? "MDF     " : "UnFinMF "));
        var channel = file.FindChannel("a")!;
        if (finalized) Assert.Throws<Mdf4FormatException>(() => channel.ReadArrayElement(0).Single());
        else channel.ReadArrayElement(0).Should().BeEmpty();
    }

    [Theory]
    [InlineData(10, 11)]
    [InlineData(11, 10)]
    [InlineData(10, 12)]
    [InlineData(12, 10)]
    public void Array_Ranges_Must_Be_Disjoint_Regardless_Of_Group_Order(int firstId, int secondId)
    {
        var raw = new RawMdf();
        var fields = new byte[40];
        fields[1] = (byte)Mdf4ArrayStorage.ChannelGroup;
        fields[2] = 1;
        fields[16] = 2;
        fields[24] = fields[32] = 1;
        var array = raw.Block("##CA", new object?[1], fields);
        var a = raw.Channel("a", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8, composition: array);
        var b = raw.Channel("b", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8, composition: array);
        var second = raw.ChannelGroup((ulong)secondId, 1, 1, 0, b);
        var first = raw.ChannelGroup((ulong)firstId, 1, 1, 0, a, next: second);
        var bytes = raw.Build(raw.DataGroup(1, first, raw.DataBlock(new byte[] { 10, 1, 12, 3, 11, 2, 13, 4 })));
        if (Math.Abs(secondId - firstId) < 2)
        {
            Assert.Throws<Mdf4FormatException>(() => MdfTestFile.Open(bytes)).Message.Should().Contain("overlap");
            return;
        }

        using var file = MdfTestFile.Open(bytes);
        file.FindChannel("a")!.ReadArrayElement(1).Single().Value.Should().Be((double)(firstId - 8));
        file.FindChannel("b")!.ReadArrayElement(1).Single().Value.Should().Be((double)(secondId - 8));
    }

    [Fact]
    public void Explicit_Float_Array_Reserves_Its_Entire_Width_And_Rejects_Scalar_Setters()
    {
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("vectors");
            var vector = definition.Add(new Mdf4ChannelDefinition("xy", Mdf4DataType.FloatBe, 32)
            {
                ChannelArray = new Mdf4ArrayDefinition(new[] { 2 }),
                ByteOffset = 1,
            });
            var after = definition.Add(Mdf4ChannelDefinition.UInt8("after"));
            var record = writer.AddChannelGroup(definition).BeginRecord();
            Assert.Throws<ArgumentException>(() => record.Set(vector, 1L));
            Assert.Throws<ArgumentException>(() => record.Set(vector, 1UL));
            Assert.Throws<ArgumentException>(() => record.Set(vector, 1d));
            Assert.Throws<ArgumentException>(() => record.SetArray(vector, new[] { 1d }));
            Assert.Throws<ArgumentException>(() => record.SetArray(after, new[] { 1d }));
            record.SetArray(vector, new[] { 0.125, -1.5 }).Set(after, 7).Commit();
        });
        using var file = MdfTestFile.Open(bytes);
        var channel = file.FindChannel("xy")!;
        channel.ChannelArray!.Type.Should().Be(0);
        ((object?[])channel.ReadValues().Single()!).Should().Equal(0.125, -1.5);
        file.FindChannel("after")!.ReadDoubles().Should().Equal(7);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 2)]
    [InlineData(1, 0)]
    public void Quantity_References_Require_The_Matching_Data_Group_And_Channel_Group(int data, int group)
    {
        var raw = new RawMdf();
        var fields = new byte[24];
        fields[2] = fields[4] = fields[16] = 1;
        var array = raw.Block("##CA", new object?[4], fields);
        var cn = raw.Channel("a", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8, composition: array);
        var cg = raw.ChannelGroup(0, 0, 1, 0, cn);
        var dg = raw.DataGroup(0, cg, null);
        array.Links[1] = data == 0 ? null : dg;
        array.Links[2] = group == 1 ? cg : null;
        array.Links[3] = cn;
        Assert.Throws<Mdf4FormatException>(() => MdfTestFile.Open(raw.Build(dg))).Message.Should().Contain("DG/CG/CN");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Invalid_Master_And_Components_Are_Reported_Independently(bool fragmented)
    {
        var raw = new RawMdf();
        var fields = new byte[32];
        fields[1] = fragmented ? (byte)1 : (byte)0;
        fields[2] = fields[16] = fields[24] = 1;
        var array = raw.Block("##CA", new object?[1], fields);
        var cn = raw.Channel("v", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 1, 8,
            flags: Mdf4ChannelFlags.AllValuesInvalid, composition: array);
        var master = raw.Channel("t", Mdf4ChannelType.Master, Mdf4DataType.UnsignedIntegerLe, 0, 8, cn, Mdf4SyncType.Time,
            flags: Mdf4ChannelFlags.AllValuesInvalid);
        var cg = raw.ChannelGroup(1, 1, 2, 0, master);
        var data = raw.DataBlock(fragmented ? new byte[] { 1, 2, 3 } : new byte[] { 2, 3 });
        using var file = MdfTestFile.Open(raw.Build(raw.DataGroup(fields[1], cg, data)));
        var sample = file.FindChannel("v")!.ReadArrayElement(0).Single();
        double.IsNaN(sample.Timestamp).Should().BeTrue();
        sample.Value.Should().BeNull();
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("nested")]
    [InlineData("link")]
    public void Fragmented_Arrays_Need_One_Top_Level_Template_And_The_Original_Stream(string error)
    {
        var raw = new RawMdf();
        var fields = new byte[32];
        fields[1] = (byte)Mdf4ArrayStorage.DataGroup;
        fields[2] = fields[16] = 1;
        var stream = raw.DataBlock(new byte[] { 0 });
        var array = raw.Block("##CA", new object?[] { null, error == "link" ? null : stream }, fields);
        var sensor = raw.Channel("a", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8, composition: array);
        if (error == "duplicate")
            sensor.Links[0] = raw.Channel("b", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8, composition: array);
        if (error == "nested")
            sensor = raw.Channel("structure", Mdf4ChannelType.FixedLength, Mdf4DataType.ByteArray, 0, 8, composition: sensor);
        var bytes = raw.Build(raw.DataGroup(0, raw.ChannelGroup(0, 0, 1, 0, sensor), stream));
        Assert.Throws<Mdf4FormatException>(() => MdfTestFile.Open(bytes)).Message.Should().Contain("fragmented");
    }

    [Fact]
    public void Compact_Array_Rejects_A_Non_Fixed_Channel()
    {
        var raw = new RawMdf();
        var fields = new byte[24];
        fields[2] = fields[16] = 1;
        var template = raw.Block("##CA", new object?[1], fields);
        var cn = raw.Channel("virtual", Mdf4ChannelType.VirtualData, Mdf4DataType.UnsignedIntegerLe, 0, 8, composition: template);
        var group = raw.ChannelGroup(0, 1, 1, 0, cn);
        using var file = MdfTestFile.Open(raw.Build(raw.DataGroup(0, group, raw.DataBlock(new byte[] { 0 }))));
        Assert.Throws<NotSupportedException>(() => file.FindChannel("virtual")!.ReadArrayElement(0).Single());
    }
}
