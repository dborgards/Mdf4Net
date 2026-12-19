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
    [InlineData(true, Mdf4Compression.None)]
    [InlineData(true, Mdf4Compression.Deflate)]
    [InlineData(false, Mdf4Compression.None)]
    [InlineData(false, Mdf4Compression.TransposedDeflate)]
    public void Signal_Offsets_Are_Rebuilt_From_Length_Prefixes(bool grouped, Mdf4Compression compression)
    {
        using var recording = new MemoryStream();
        using var writer = Mdf4Writer.Create(recording, new Mdf4WriterOptions { Compression = compression }, true);
        var definition = new Mdf4ChannelGroupDefinition("frames");
        var channel = definition.Add(new Mdf4ChannelDefinition("payload", Mdf4DataType.ByteArray, 64)
        {
            ChannelType = Mdf4ChannelType.VariableLength,
            UseVlsdGroup = grouped,
        });
        var group = writer.AddChannelGroup(definition);
        group.BeginRecord().Set(channel, new byte[] { 1, 2, 3 }).Commit();
        writer.Flush();
        group.BeginRecord().Set(channel, new byte[] { 4, 5 }).Commit();
        writer.Flush();
        byte[] snapshot = recording.ToArray();
        if (compression == Mdf4Compression.None)
        {
            int last = System.Text.Encoding.ASCII.GetString(snapshot).LastIndexOf("##DT", StringComparison.Ordinal);
            snapshot[last + 24 + (grouped ? 14 : 0)] = 123;
        }
        snapshot[60] = 0x61;
        using var source = new MemoryStream(snapshot);
        using var destination = new MemoryStream();
        Mdf4Finalizer.Finalize(source, destination);
        using var file = MdfTestFile.Open(destination.ToArray());
        var values = file.FindChannel("payload")!.ReadValues();
        ((byte[])values[0]!).Should().Equal(1, 2, 3);
        ((byte[])values[1]!).Should().Equal(4, 5);
        if (grouped)
        {
            file.ChannelGroups.Last().VariableLengthDataSize.Should().Be(5);
            file.ChannelGroups.Last().CycleCount.Should().Be(2);
        }
        writer.Complete();
        using var completed = MdfTestFile.Open(recording.ToArray());
        ((byte[])completed.FindChannel("payload")!.ReadValues()[1]!).Should().Equal(4, 5);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(true, 7)]
    [InlineData(true, 13)]
    [InlineData(true, 19)]
    [InlineData(false, 1)]
    [InlineData(false, 7)]
    public void Incomplete_Records_After_A_Checkpoint_Are_Dropped(bool grouped, int available)
    {
        using var recording = new MemoryStream();
        using var writer = Mdf4Writer.Create(recording, leaveOpen: true);
        var definition = new Mdf4ChannelGroupDefinition("frames");
        var channel = definition.Add(new Mdf4ChannelDefinition("data", Mdf4DataType.ByteArray, 64)
        {
            ChannelType = Mdf4ChannelType.VariableLength,
            UseVlsdGroup = grouped,
        });
        var group = writer.AddChannelGroup(definition);
        group.BeginRecord().Set(channel, new byte[] { 1, 2, 3 }).Commit();
        writer.Flush();
        group.BeginRecord().Set(channel, new byte[] { 4, 5 }).Commit();
        writer.Flush();
        byte[] bytes = recording.ToArray();
        bytes[60] = 0x75;
        int last = System.Text.Encoding.ASCII.GetString(bytes).LastIndexOf("##DT", StringComparison.Ordinal);
        using var input = new MemoryStream(bytes, 0, last + 24 + available, writable: false);
        using var output = new MemoryStream();
        Mdf4Finalizer.Finalize(input, output);
        using var file = MdfTestFile.Open(output.ToArray());
        file.ChannelGroups.First().CycleCount.Should().Be(1);
        ((byte[])file.FindChannel("data")!.ReadValues().Single()!).Should().Equal(1, 2, 3);
    }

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

    [Theory]
    [InlineData(Mdf4Compression.None)]
    [InlineData(Mdf4Compression.TransposedDeflate)]
    public void Overview_Levels_And_Invalidation_Survive_Recovery(Mdf4Compression compression)
    {
        using var stream = new MemoryStream();
        using var writer = Mdf4Writer.Create(stream, new Mdf4WriterOptions { Compression = compression }, true);
        var g = new Mdf4ChannelGroupDefinition("group");
        g.AddTime();
        var c = g.Add(new Mdf4ChannelDefinition("value", Mdf4DataType.FloatLe, 64) { CanBeInvalid = true });
        var group = writer.AddChannelGroup(g);
        group.BeginRecord(0).Set(c, 4).Commit();
        group.BeginRecord(0.25).Commit();
        group.BeginRecord(0.5).Set(c, 8).Commit();
        group.BeginRecord(1).Commit();
        writer.AddSampleReduction(group, 1);
        writer.AddSampleReduction(group, 2, true);
        writer.Flush();
        var bytes = stream.ToArray();
        bytes[60] = 0x0B;
        int offset = System.Text.Encoding.ASCII.GetString(bytes).IndexOf("##SR", StringComparison.Ordinal);
        bytes[offset + 40] = 99;
        using var source = new MemoryStream(bytes);
        using var destination = new MemoryStream();
        Mdf4Finalizer.Finalize(source, destination);
        using var file = MdfTestFile.Open(destination.ToArray());
        var levels = file.ChannelGroups.Single().SampleReductions;
        levels.Should().HaveCount(2);
        levels[0].CycleCount.Should().Be(2);
        var samples = levels[0].Read(file.FindChannel("value")!).ToArray();
        samples[0].Should().Be(new Mdf4ReducedSample(6, 4, 8, false));
        samples[1].IsInvalid.Should().BeTrue();
        levels[1].Read(file.FindChannel("value")!).Single().IsInvalid.Should().BeTrue();
        levels[0].Read(file.FindChannel("t")!).First().Minimum.Should().Be(0.25);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void Recovery_Keeps_Only_Complete_Reduction_Triplets(int available)
    {
        var raw = new RawMdf();
        var c = raw.Channel("a", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8);
        var group = raw.ChannelGroup(0, 2, 1, 0, c);
        var data = raw.DataGroup(0, group, raw.DataBlock(new byte[] { 5, 6 }));
        var fields = new byte[24];
        fields[0] = 2;
        BitConverter.GetBytes(1d).CopyTo(fields, 8);
        fields[16] = 1;
        var level = raw.Block("##SR", new object?[2], fields);
        group.Links[4] = level;
        var last = raw.Block("##RD", Array.Empty<object?>(), new byte[] { 5, 4, 6, 6, 3, 9 });
        level.Links[1] = last;
        var bytes = raw.Build(data, "UnFinMF ");
        bytes[60] = 0x0A;
        using var source = new MemoryStream(bytes, 0, (int)RawMdf.OffsetOf(last) + 24 + available, writable: false);
        using var destination = new MemoryStream();
        Mdf4Finalizer.Finalize(source, destination);
        using var file = MdfTestFile.Open(destination.ToArray());
        var reduction = file.ChannelGroups.Single().SampleReductions.Single();
        reduction.CycleCount.Should().Be(1);
        reduction.Read(file.FindChannel("a")!).Single().Should().Be(new Mdf4ReducedSample(5, 4, 6, false));
        file.FindChannel("a")!.ReadDoubles().Should().Equal(5d, 6d);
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

    [Theory]
    [InlineData(0x01)]
    [InlineData(0x15)]
    public void Unsorted_Recovery_Counts_Records_Per_Id(byte flags)
    {
        var raw = new RawMdf();
        var second = raw.ChannelGroup(2, 0, 1, 0, null);
        var first = raw.ChannelGroup(1, 99, 2, 0, null, next: second);
        var data = raw.DataBlock(new byte[] { 1, 2, 3, 2, 8, 1, 5, 6 });
        var snapshot = raw.Build(raw.DataGroup(1, first, data), "UnFinMF ");
        snapshot[60] = flags;
        using var source = new MemoryStream(snapshot);
        using var destination = new MemoryStream();
        Mdf4Finalizer.Finalize(source, destination).Should().Equal(2L, 1L);
        using var file = MdfTestFile.Open(destination.ToArray());
        file.ChannelGroups.Select(g => g.CycleCount).Should().Equal(2UL, 1UL);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-0.0)]
    public void Invalid_Reduction_Interval_Is_Rejected_Before_Closing_The_Group(double interval)
    {
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("raster");
            definition.AddTime();
            var group = writer.AddChannelGroup(definition);
            Action add = () => writer.AddSampleReduction(group, interval);
            add.Should().Throw<ArgumentOutOfRangeException>();
            group.BeginRecord(1).Commit();
        });
        using var file = MdfTestFile.Open(bytes);
        file.ChannelGroups.Single().SampleReductions.Should().BeEmpty();
        file.ChannelGroups.Single().CycleCount.Should().Be(1);
    }

    [Fact]
    public void CanOpen_Date_And_Time_Enforce_Epoch_And_Field_Limits()
    {
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("calendar");
            var date = definition.Add(Mdf4ChannelDefinition.CanOpenDate("date"));
            var time = definition.Add(Mdf4ChannelDefinition.CanOpenTime("time"));
            var other = definition.Add(Mdf4ChannelDefinition.UInt8("other"));
            var record = writer.AddChannelGroup(definition).BeginRecord();
            var epoch = new DateTime(1984, 1, 1);
            Assert.Throws<ArgumentOutOfRangeException>(() => record.Set(date, new DateTime(1999, 12, 31)));
            Assert.Throws<ArgumentOutOfRangeException>(() => record.Set(date, new DateTime(2128, 1, 1)));
            Assert.Throws<ArgumentOutOfRangeException>(() => record.Set(time, epoch.AddDays(-1)));
            Assert.Throws<ArgumentOutOfRangeException>(() => record.Set(time, epoch.AddDays(65536)));
            Assert.Throws<ArgumentException>(() => record.Set(other, epoch));
            record.Set(date, new DateTime(2127, 12, 31)).Set(time, epoch).Commit();
        });
        using var file = MdfTestFile.Open(bytes);
        file.FindChannel("date")!.ReadValues().Single().Should().Be(new DateTime(2127, 12, 31));
        file.FindChannel("time")!.ReadValues().Single().Should().Be(new DateTime(1984, 1, 1));
    }

    [Fact]
    public void Interleaving_Requires_A_Local_Record_Id_Group_And_Row_Storage()
    {
        using var stream = new MemoryStream();
        using var other = Mdf4Writer.Create(stream, leaveOpen: true);
        var external = new Mdf4ChannelGroupDefinition("external") { UseRecordIds = true };
        external.AddTime();
        var foreign = other.AddChannelGroup(external);
        var bytes = MdfTestFile.Write(writer =>
        {
            var sorted = new Mdf4ChannelGroupDefinition("sorted");
            sorted.AddTime();
            var local = writer.AddChannelGroup(sorted);
            foreach (var group in new[] { local, foreign })
            {
                var shared = new Mdf4ChannelGroupDefinition("shared") { ShareDataGroupWith = group };
                shared.AddTime();
                Assert.Throws<ArgumentException>(() => writer.AddChannelGroup(shared));
            }
            var column = new Mdf4ChannelGroupDefinition("column") { UseColumnStorage = true, UseRecordIds = true };
            column.AddTime();
            Assert.Throws<ArgumentException>(() => writer.AddChannelGroup(column));
        }, new Mdf4WriterOptions { Version = Mdf4Version.V420 });
        using var file = MdfTestFile.Open(bytes);
        file.ChannelGroups.Single().Name.Should().Be("sorted");
    }

    [Fact]
    public void Writer_Rejects_Incompatible_Storage_Templates()
    {
        var shape = new Mdf4ArrayDefinition(new[] { 2 });
        const Mdf4DataType Number = Mdf4DataType.UnsignedIntegerLe;
        var length = Mdf4ChannelDefinition.UInt8("length");
        var array = new Mdf4ChannelDefinition("a", Number, 8) { ChannelArray = shape };
        var master = new Mdf4ChannelDefinition("t", Number, 8) { ChannelType = Mdf4ChannelType.Master, SyncType = Mdf4SyncType.Time };
        static Mdf4ChannelDefinition Maximum(Mdf4ChannelDefinition? size, Mdf4DataType type = Mdf4DataType.ByteArray)
            => new("v", type, 16) { ChannelType = Mdf4ChannelType.MaximumLength, LengthChannel = size };

        var malformed = new[]
        {
            new Mdf4ChannelDefinition("v", Number, 8) { UseVlsdGroup = true },
            new Mdf4ChannelDefinition("v", Number, 8) { LengthChannel = length },
            new Mdf4ChannelDefinition("v", Number, 8) { ChannelType = Mdf4ChannelType.Master, ChannelArray = shape, SyncType = Mdf4SyncType.Time },
            new Mdf4ChannelDefinition("v", Mdf4DataType.ByteArray, 8) { ChannelArray = shape },
            new Mdf4ChannelDefinition("v", Number, 8) { ChannelArray = shape, Members = new[] { length } },
            new Mdf4ChannelDefinition("v", Number, 8) { ChannelArray = shape, BitOffset = 1, ByteOffset = 0 },
            new Mdf4ChannelDefinition("v", Mdf4DataType.ByteArray, 16)
                { ChannelType = Mdf4ChannelType.MaximumLength, LengthChannel = length, Members = new[] { length } },
            Maximum(null), Maximum(Mdf4ChannelDefinition.Float32("n")), Maximum(master), Maximum(array),
            Maximum(length, Number), Maximum(length, Mdf4DataType.CanOpenTime),
        };
        foreach (var definition in malformed)
            Assert.Throws<ArgumentException>(definition.Validate);
        var signal = new Mdf4ChannelDefinition("event", Number, 8) { Flags = Mdf4ChannelFlags.EventSignal };
        Assert.Throws<NotSupportedException>(signal.Validate);
    }
}
