using System;
using System.Collections.Generic;
using AwesomeAssertions;
using Mdf4Net.Tests.Infrastructure;
using Xunit;

namespace Mdf4Net.Tests;

public sealed class InvalidationWriterTests
{
    [Fact]
    public void Invalidation_Bytes_Must_Fit_The_Record_Size()
    {
        var definition = new Mdf4ChannelGroupDefinition("Oversized");
        definition.Add(new Mdf4ChannelDefinition("last", Mdf4DataType.UnsignedIntegerLe, 8)
        {
            ByteOffset = int.MaxValue - 1,
            CanBeInvalid = true,
        });

        MdfTestFile.Write(writer =>
            ((Action)(() => writer.AddChannelGroup(definition))).Should().Throw<ArgumentException>()
                .WithMessage("*invalidation bytes do not fit*"));
    }

    [Fact]
    public void Setting_A_Float_From_An_Unsigned_Integer_Clears_Its_Invalidation_Bit()
    {
        var definition = new Mdf4ChannelGroupDefinition("Floats");
        var channel = definition.Add(new Mdf4ChannelDefinition("value", Mdf4DataType.FloatLe, 32) { CanBeInvalid = true });
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            Mdf4RecordBuilder record = writer.AddChannelGroup(definition).BeginRecord();
            record.SetInvalid(channel);
            record.Set(channel, 37UL).Commit();
        });

        using Mdf4File file = MdfTestFile.Open(bytes);
        file.FindChannel(channel.Name)!.ReadDoubles().Should().Equal(37.0);
    }

    [Theory]
    [InlineData(Mdf4Compression.None)]
    [InlineData(Mdf4Compression.TransposedDeflate)]
    public void Invalidation_Round_Trips_For_Every_Writable_Data_Type(Mdf4Compression compression)
    {
        var definition = new Mdf4ChannelGroupDefinition("Signals");
        definition.AddTime();
        Mdf4ChannelDefinition ordinary = definition.Add(Mdf4ChannelDefinition.UInt8("ordinary"));
        var channels = new List<(Mdf4ChannelDefinition Channel, Action<Mdf4RecordBuilder> Set, object Value)>();
        for (int type = 0; type <= (int)Mdf4DataType.MimeStream; type++)
        {
            Add((Mdf4DataType)type, Mdf4ChannelType.FixedLength);
            if (type >= (int)Mdf4DataType.StringLatin1)
            {
                Add((Mdf4DataType)type, Mdf4ChannelType.VariableLength);
            }
        }

        byte[] bytes = MdfTestFile.Write(writer =>
        {
            Mdf4ChannelGroupWriter group = writer.AddChannelGroup(definition);
            Mdf4RecordBuilder valid = group.BeginRecord(0);
            foreach (var channel in channels)
            {
                valid.SetInvalid(channel.Channel);
                channel.Set(valid);
            }

            valid.Commit();
            Mdf4RecordBuilder invalid = group.BeginRecord(1);
            foreach (var channel in channels)
            {
                channel.Set(invalid);
                invalid.SetInvalid(channel.Channel);
            }

            invalid.Commit();
            Mdf4RecordBuilder omitted = group.BeginRecord(2);
            ((Action)(() => omitted.SetInvalid(ordinary))).Should().Throw<ArgumentException>();
            omitted.Commit();
        }, new Mdf4WriterOptions { Compression = compression });

        using Mdf4File file = MdfTestFile.Open(bytes);
        for (int index = 0; index < channels.Count; index++)
        {
            var expected = channels[index];
            Mdf4Channel channel = file.FindChannel(expected.Channel.Name)!;
            channel.Flags.Should().HaveFlag(Mdf4ChannelFlags.InvalidationBitValid);
            channel.InvalidationBitPosition.Should().Be((uint)index);
            object?[] values = channel.ReadValues();
            values[0].Should().BeEquivalentTo(expected.Value);
            values[1].Should().BeNull();
            values[2].Should().BeNull();
        }

        file.FindChannel(ordinary.Name)!.ReadDoubles().Should().Equal(0, 0, 0);

        void Add(Mdf4DataType dataType, Mdf4ChannelType channelType)
        {
            bool numeric = dataType <= Mdf4DataType.FloatBe;
            bool text = dataType is >= Mdf4DataType.StringLatin1 and <= Mdf4DataType.StringUtf16Be;
            int bits = channelType == Mdf4ChannelType.VariableLength ? 64
                : dataType is Mdf4DataType.FloatLe or Mdf4DataType.FloatBe ? 32 : 16;
            var channel = definition.Add(new Mdf4ChannelDefinition($"{dataType}_{channelType}", dataType, bits)
            {
                ChannelType = channelType,
                CanBeInvalid = true,
            });
            var raw = new byte[] { 1, 2 };
            Action<Mdf4RecordBuilder> set = numeric ? record => record.Set(channel, 7L)
                : text ? record => record.Set(channel, "A")
                : record => record.Set(channel, raw);
            channels.Add((channel, set, numeric ? 7.0 : text ? "A" : raw));
        }
    }
}
