using System;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using Mdf4Net.Tests.Infrastructure;
using Xunit;

namespace Mdf4Net.Tests;

public sealed class SampleReductionTests
{
    [Theory]
    [InlineData(0d, 1)]
    [InlineData(double.NaN, 1)]
    [InlineData(double.PositiveInfinity, 1)]
    [InlineData(1d, 0)]
    [InlineData(1d, int.MaxValue)]
    [InlineData(1d, 1, 1)]
    [InlineData(1d, 1, 0, 1)]
    public void Invalid_Reduction_Headers_Are_Rejected_Before_Allocating_Records(double interval, int width, int flags = 0, int links = 2)
    {
        var raw = new RawMdf();
        var group = raw.ChannelGroup(0, 0, (uint)width, 0, null, flags: (ushort)flags);
        var fields = new byte[24];
        BitConverter.GetBytes(interval).CopyTo(fields, 8);
        group.Links[4] = raw.Block("##SR", new object?[links], fields);
        var bytes = raw.Build(raw.DataGroup(0, group, null));
        Assert.Throws<Mdf4FormatException>(() => MdfTestFile.Open(bytes)).Message.Should().Contain("sample reduction");
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(3, 2)]
    [InlineData(6, 1)]
    public void Finalized_Levels_Require_Exactly_The_Declared_Triplets(int length, int cycles)
    {
        var raw = new RawMdf();
        var cn = raw.Channel("a", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8);
        var group = raw.ChannelGroup(0, 0, 1, 0, cn);
        var fields = new byte[24];
        fields[0] = (byte)cycles;
        BitConverter.GetBytes(1d).CopyTo(fields, 8);
        group.Links[4] = raw.Block("##SR", new object?[] { null, raw.Leaf("##RD", new byte[length], false) }, fields);
        using var file = MdfTestFile.Open(raw.Build(raw.DataGroup(0, group, null)));
        var level = file.ChannelGroups.Single().SampleReductions.Single();
        Assert.Throws<Mdf4FormatException>(() => level.Read(file.FindChannel("a")!).ToArray());
    }

    [Fact]
    public void Column_Statistics_Without_RI_Keep_The_Flags_Of_The_Source_Channel()
    {
        var raw = new RawMdf();
        var values = raw.Leaf("##RV", new byte[] { 4, 1, 7 }, false);
        var listFields = new byte[16];
        listFields[4] = 1;
        var list = raw.Block("##LD", new object?[] { null, values }, listFields);
        var fields = new byte[24];
        fields[0] = fields[16] = 1;
        BitConverter.GetBytes(0.25).CopyTo(fields, 8);
        var virtualData = raw.Channel("index", Mdf4ChannelType.VirtualData, Mdf4DataType.UnsignedIntegerLe, 0, 8);
        var text = raw.Channel("text", Mdf4ChannelType.FixedLength, Mdf4DataType.StringUtf8, 0, 8, virtualData);
        var invalid = raw.Channel("invalid", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8, text,
            flags: Mdf4ChannelFlags.AllValuesInvalid);
        var value = raw.Channel("value", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8, invalid,
            flags: Mdf4ChannelFlags.InvalidationBitValid);
        var group = raw.ChannelGroup(0, 0, 1, 1, value);
        group.Links[4] = raw.Block("##SR", new object?[] { null, list }, fields);
        var foreign = raw.Channel("other", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8);
        var other = raw.DataGroup(0, raw.ChannelGroup(0, 0, 1, 0, foreign), null);
        using var file = MdfTestFile.Open(raw.Build(raw.DataGroup(0, group, null, other), version: 420));
        var level = file.ChannelGroups.First().SampleReductions.Single();
        level.SyncType.Should().Be(Mdf4SyncType.Time);
        level.Interval.Should().Be(0.25);
        level.HasInvalidation.Should().BeFalse();
        level.Read(file.FindChannel("value")!).Single().Should().Be(new Mdf4ReducedSample(4, 1, 7, false));
        level.Read(file.FindChannel("invalid")!).Single().IsInvalid.Should().BeTrue();
        foreach (var channel in new[] { null, file.FindChannel("text"), file.FindChannel("index"), file.FindChannel("other") })
            Assert.Throws<ArgumentException>(() => level.Read(channel!).ToArray());
    }

    [Fact]
    public void Stable_Mean_Avoids_Overflow_And_Signed_Samples_Keep_Their_Sign()
    {
        var bytes = MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("sensors");
            definition.AddTime();
            var value = definition.Add(Mdf4ChannelDefinition.Float64("value"));
            var signed = definition.Add(Mdf4ChannelDefinition.Int8("signed"));
            var invalid = definition.Add(new Mdf4ChannelDefinition("invalid", Mdf4DataType.UnsignedIntegerLe, 8)
            {
                Flags = Mdf4ChannelFlags.AllValuesInvalid,
            });
            var group = writer.AddChannelGroup(definition);
            group.BeginRecord(1).Set(value, -double.MaxValue).Set(signed, -7).Set(invalid, 42).Commit();
            group.BeginRecord(1).Set(value, double.MaxValue).Set(signed, -1).Commit();
            writer.AddSampleReduction(group, 2);
        });
        using var file = MdfTestFile.Open(bytes);
        var level = file.ChannelGroups.Single().SampleReductions.Single();
        level.Read(file.FindChannel("value")!).Single().Should().Be(new Mdf4ReducedSample(0, -double.MaxValue, double.MaxValue, false));
        level.Read(file.FindChannel("signed")!).Single().Should().Be(new Mdf4ReducedSample(-4, -7, -1, false));
        level.Read(file.FindChannel("invalid")!).Single().IsInvalid.Should().BeTrue();
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-1d)]
    [InlineData(null)]
    public void Invalid_Or_Reversed_Timestamps_Do_Not_Publish_A_Level(double? time)
    {
        var bytes = MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("clock");
            definition.Add(new Mdf4ChannelDefinition("t", Mdf4DataType.FloatLe, 64)
            {
                ChannelType = Mdf4ChannelType.Master,
                SyncType = Mdf4SyncType.Time,
                CanBeInvalid = true,
            });
            var group = writer.AddChannelGroup(definition);
            group.BeginRecord(0).Commit();
            if (time.HasValue) group.BeginRecord(time.Value).Commit();
            else group.BeginRecord().Commit();
            Assert.Throws<InvalidOperationException>(() => writer.AddSampleReduction(group, 1));
        });
        using var file = MdfTestFile.Open(bytes);
        file.ChannelGroups.Single().SampleReductions.Should().BeEmpty();
    }

    [Theory]
    [InlineData(1d, double.Epsilon)]
    [InlineData(-double.MaxValue, 1e308)]
    public void Time_Bucket_Index_And_Start_Must_Be_Representable(double timestamp, double interval)
    {
        MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("clock");
            definition.AddTime();
            var group = writer.AddChannelGroup(definition);
            group.BeginRecord(timestamp).Commit();
            Assert.Throws<ArgumentOutOfRangeException>(() => writer.AddSampleReduction(group, interval));
        });
    }

    [Theory]
    [InlineData(-120, 120, 1)]
    [InlineData(-120, -119, 100)]
    public void Integer_Master_Must_Fit_The_Raster_And_Interval_Start(int start, int end, int interval)
    {
        MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("clock");
            definition.Add(new Mdf4ChannelDefinition("t", Mdf4DataType.SignedIntegerLe, 8)
            {
                ChannelType = Mdf4ChannelType.Master,
                SyncType = Mdf4SyncType.Time,
            });
            var group = writer.AddChannelGroup(definition);
            group.BeginRecord(start).Commit();
            group.BeginRecord(end).Commit();
            Assert.Throws<NotSupportedException>(() => writer.AddSampleReduction(group, interval)).Message.Should().Contain("width");
        });
    }

    [Fact]
    public void Integer_Samples_Beyond_Double_Precision_Are_Rejected()
    {
        MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("large");
            definition.AddTime();
            var value = definition.Add(Mdf4ChannelDefinition.UInt64("v"));
            var group = writer.AddChannelGroup(definition);
            group.BeginRecord(0).Set(value, 9007199254740993UL).Commit();
            Assert.Throws<NotSupportedException>(() => writer.AddSampleReduction(group, 1)).Message.Should().Contain("exact range");
        });
    }

    [Fact]
    public void Reduction_Requires_A_Readable_Stream_And_A_Group_From_The_Same_Writer()
    {
        using var stream = new WriteOnlyStream();
        using var owner = Mdf4Writer.Create(stream, leaveOpen: true);
        var definition = new Mdf4ChannelGroupDefinition("sensors");
        definition.AddTime();
        var group = owner.AddChannelGroup(definition);
        Assert.Throws<NotSupportedException>(() => owner.AddSampleReduction(group, 1));
        MdfTestFile.Write(other => Assert.Throws<ArgumentException>(() => other.AddSampleReduction(group, 1)));
    }

    private sealed class WriteOnlyStream : MemoryStream
    {
        public override bool CanRead => false;
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("angle")]
    [InlineData("converted")]
    [InlineData("array")]
    [InlineData("structure")]
    [InlineData("wide")]
    [InlineData("text")]
    public void Unsupported_Inputs_Are_Rejected_Without_Closing_The_Source_Group(string layout)
    {
        var bytes = MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("test");
            if (layout != "missing")
                definition.Add(new Mdf4ChannelDefinition("t", Mdf4DataType.FloatLe, 64)
                {
                    ChannelType = Mdf4ChannelType.Master,
                    SyncType = layout == "angle" ? Mdf4SyncType.Angle : Mdf4SyncType.Time,
                    Conversion = layout == "converted" ? Mdf4ConversionDefinition.Linear(2) : null,
                });
            definition.Add(layout switch
            {
                "array" => new Mdf4ChannelDefinition("v", Mdf4DataType.FloatLe, 32) { ChannelArray = new Mdf4ArrayDefinition(new[] { 2 }) },
                "structure" => new Mdf4ChannelDefinition("v", Mdf4DataType.ByteArray, 8) { Members = new[] { Mdf4ChannelDefinition.UInt8("m") } },
                "wide" => Mdf4ChannelDefinition.Bytes("v", 9),
                "text" => Mdf4ChannelDefinition.String("v", 2),
                _ => Mdf4ChannelDefinition.UInt16("v"),
            });
            var group = writer.AddChannelGroup(definition);
            Assert.Throws<NotSupportedException>(() => writer.AddSampleReduction(group, 1));
            group.BeginRecord().Commit();
        });
        using var file = MdfTestFile.Open(bytes);
        file.ChannelGroups.Single().CycleCount.Should().Be(1);
        file.ChannelGroups.Single().SampleReductions.Should().BeEmpty();
    }
}
