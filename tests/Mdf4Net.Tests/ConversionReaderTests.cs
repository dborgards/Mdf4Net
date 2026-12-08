using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using Mdf4Net.Internal;
using Mdf4Net.Tests.Infrastructure;
using Xunit;

namespace Mdf4Net.Tests;

/// <summary>Raw and physical values with text, nested and bitfield conversions.</summary>
public class ConversionReaderTests
{
    [Theory]
    [InlineData("PI * (X * X) / 2", 6.283185307179586)]
    [InlineData("2 * sin(X)", 1.8185948536513634)]
    [InlineData("-X1 + 3e-1 * (X + 8)", 1.0)]
    [InlineData("+X / 2 - .5", 0.5)]
    [InlineData("1E2 + 1e+1", 110)]
    public void Algebraic_Text_Produces_Physical_Values(string formula, double expected)
    {
        using Mdf4File file = MdfTestFile.Open(RawMdf.AlgebraicFile(raw => raw.Text(formula)));
        Mdf4Channel channel = file.FindChannel("value")!;
        channel.ReadRawValues().Should().Equal(2UL);
        channel.ReadDoubles().Single().Should().BeApproximately(expected, 1e-12);
    }

    [Fact]
    public void Writer_Stores_The_Formula_Text_And_Raw_Samples()
    {
        const string Formula = "sqrt(abs(-X)) + cos(0) - tan(0) + exp(0)";
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("Formulas");
            var value = definition.Add(new Mdf4ChannelDefinition("v", Mdf4DataType.UnsignedIntegerLe, 8)
            {
                Conversion = Mdf4ConversionDefinition.Algebraic(Formula),
            });
            writer.AddChannelGroup(definition).BeginRecord().Set(value, 9u).Commit();
        }, new Mdf4WriterOptions { Version = Mdf4Version.V420 });
        using Mdf4File file = MdfTestFile.Open(bytes);
        Mdf4Channel channel = file.FindChannel("v")!;
        channel.Conversion!.References.Should().Equal(Formula);
        channel.ReadRawValues().Should().Equal(9UL);
        channel.ReadDoubles().Should().Equal(5d);
    }

    [Fact]
    public void Text_Input_Conversions_Write_Matches_And_Defaults()
    {
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("Text input");
            Mdf4ChannelDefinition code = definition.Add(new Mdf4ChannelDefinition("code", Mdf4DataType.StringUtf8, 64)
            {
                Conversion = Mdf4ConversionDefinition.TextToValue(new Dictionary<string, double> { ["ok"] = 1 }, -1),
            });
            Mdf4ChannelDefinition label = definition.Add(new Mdf4ChannelDefinition("label", Mdf4DataType.StringUtf8, 64)
            {
                Conversion = Mdf4ConversionDefinition.TextToText(new Dictionary<string, string> { ["ok"] = "ready" }),
            });
            Mdf4ChannelGroupWriter group = writer.AddChannelGroup(definition);
            group.BeginRecord().Set(code, "ok").Set(label, "ok").Commit();
            group.BeginRecord().Set(code, "other").Set(label, "other").Commit();
        });

        using Mdf4File file = MdfTestFile.Open(bytes);
        file.FindChannel("code")!.ReadValues().Should().Equal(1d, -1d);
        file.FindChannel("label")!.ReadValues().Should().Equal("ready", "other");
        file.FindChannel("label")!.ReadRawValues().Should().Equal("ok", "other");
    }

    [Fact]
    public void Bitfield_Text_Preserves_Both_Ends_Of_A_64_Bit_Raw_Value()
    {
        const ulong High = 1UL << 63;
        var high = Mdf4ConversionDefinition.ValueToText(new Dictionary<double, string> { [0] = "off", [High] = "on" }, "unknown");
        var low = Mdf4ConversionDefinition.ValueToText(new Dictionary<double, string> { [0] = "no", [1] = "yes" }, "unknown");
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("Status");
            Mdf4ChannelDefinition status = definition.Add(new Mdf4ChannelDefinition("status", Mdf4DataType.UnsignedIntegerLe, 64)
            {
                Conversion = Mdf4ConversionDefinition.BitfieldText(new[] { (High, high), (1UL, low) }),
            });
            Mdf4ChannelGroupWriter group = writer.AddChannelGroup(definition);
            group.BeginRecord().Set(status, High | 1).Commit();
            group.BeginRecord().Set(status, High).Commit();
        }, new Mdf4WriterOptions { Version = Mdf4Version.V420 });

        using Mdf4File file = MdfTestFile.Open(bytes);
        Mdf4Channel channel = file.FindChannel("status")!;
        channel.Conversion!.BitfieldMasks.Should().Equal(High, 1UL);
        channel.Conversion.ConvertUnsigned(High | 1).Should().Be("on|yes");
        channel.Conversion.Convert(1d).Should().Be("off|yes");
        foreach (double invalid in new[] { -1d, 0.5d, double.NaN, 18_446_744_073_709_551_616d })
        {
            channel.Conversion.Convert(invalid).Should().Be(string.Empty);
        }
        channel.ReadValues().Should().Equal("on|yes", "on|no");
        channel.ReadRawValues().Should().Equal(High | 1, High);
    }

    [Fact]
    public void Missing_Bitfield_Label_Formats_The_Exact_Masked_Value()
    {
        var table = Mdf4ConversionDefinition.ValueToText(new Dictionary<double, string> { [0] = "off" });
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            var group = new Mdf4ChannelGroupDefinition("Status");
            var v = group.Add(new Mdf4ChannelDefinition("v", Mdf4DataType.UnsignedIntegerLe, 64)
            {
                Conversion = Mdf4ConversionDefinition.BitfieldText(new[] { (ulong.MaxValue, table) }),
            });
            writer.AddChannelGroup(group).BeginRecord().Set(v, ulong.MaxValue).Commit();
        }, new Mdf4WriterOptions { Version = Mdf4Version.V420 });
        using Mdf4File file = MdfTestFile.Open(bytes);
        file.FindChannel("v")!.ReadValues().Should().Equal("18446744073709551615");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Masked_Integer_Adjacent_To_A_Large_Table_Key_Uses_Default(bool range)
    {
        const ulong Key = 1UL << 63;
        var table = range ? Mdf4ConversionDefinition.RangeToText(new[] { ((double)Key, (double)Key, "match") }, "other")
            : Mdf4ConversionDefinition.ValueToText(new Dictionary<double, string> { [Key] = "match" }, "other");
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            var group = new Mdf4ChannelGroupDefinition("Status");
            var v = group.Add(new Mdf4ChannelDefinition("v", Mdf4DataType.UnsignedIntegerLe, 64)
            {
                Conversion = Mdf4ConversionDefinition.BitfieldText(new[] { (ulong.MaxValue, table) }),
            });
            var records = writer.AddChannelGroup(group);
            foreach (ulong value in new[] { Key - 1, Key, Key + 1, ulong.MaxValue })
            {
                records.BeginRecord().Set(v, value).Commit();
            }
        }, new Mdf4WriterOptions { Version = Mdf4Version.V420 });
        using Mdf4File file = MdfTestFile.Open(bytes);
        file.FindChannel("v")!.ReadValues().Should().Equal("other", "match", "other", "other");
    }

    [Fact]
    public void A_Nested_Range_Table_Keeps_The_Integer_Context()
    {
        // UInt8 raw values through a value-to-text table whose default is a nested
        // range-to-value table [0, 1] -> 10, default 99. For integers the upper bound is
        // inclusive, also when the table is reached through a reference.
        var raw = new RawMdf();
        var rangeData = new byte[24 + 32];
        rangeData[0] = (byte)Mdf4ConversionType.ValueRangeToValue;
        BinaryPrimitives.WriteUInt16LittleEndian(rangeData.AsSpan(6), 4);
        WriteDoubles(rangeData, 24, 0, 1, 10, 99);
        PendingBlock range = raw.Block("##CC", new object?[4], rangeData);

        var textData = new byte[24 + 8];
        textData[0] = (byte)Mdf4ConversionType.ValueToText;
        BinaryPrimitives.WriteUInt16LittleEndian(textData.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(textData.AsSpan(6), 1);
        WriteDoubles(textData, 24, 5);
        PendingBlock text = raw.Block("##CC", new object?[] { null, null, null, null, raw.Text("five"), range }, textData);

        PendingBlock channel = raw.Channel("v", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8, conversion: text);
        PendingBlock cg = raw.ChannelGroup(0, 4, 1, 0, channel);
        byte[] bytes = raw.Build(raw.DataGroup(0, cg, raw.DataBlock(new byte[] { 0, 1, 2, 5 })));

        using Mdf4File file = MdfTestFile.Open(bytes);
        file.FindChannel("v")!.ReadValues().Should().Equal(10.0, 10.0, 99.0, "five");
        Mdf4Conversion conversion = file.FindChannel("v")!.Conversion!;
        conversion.Convert(1d).Should().Be(99d);
        conversion.Convert(1d, rawIsInteger: true).Should().Be(10d);
        conversion.Convert(5d).Should().Be("five");
    }

    [Fact]
    public void Text_Tables_Preserve_Unmapped_Numbers_And_Distinguish_The_UInt64_Upper_Limit()
    {
        const double Limit = 18_446_744_073_709_551_616d;
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            var group = new Mdf4ChannelGroupDefinition("tables");
            group.Add(new Mdf4ChannelDefinition("range", Mdf4DataType.UnsignedIntegerLe, 64)
            {
                Conversion = Mdf4ConversionDefinition.RangeToText(new[] { (1d, 2d, "inside") }),
            });
            group.Add(new Mdf4ChannelDefinition("key", Mdf4DataType.UnsignedIntegerLe, 64)
            {
                Conversion = Mdf4ConversionDefinition.ValueToText(new Dictionary<double, string> { [Limit] = "limit" }),
            });
            writer.AddChannelGroup(group);
        });
        using Mdf4File file = MdfTestFile.Open(bytes);
        Mdf4Conversion range = file.FindChannel("range")!.Conversion!;
        range.Convert(1.5).Should().Be("inside");
        range.Convert(2.0).Should().Be(2.0);
        Mdf4Conversion key = file.FindChannel("key")!.Conversion!;
        key.Convert(Limit).Should().Be("limit");
        key.ConvertUnsigned(ulong.MaxValue).Should().Be((double)ulong.MaxValue);
    }

    [Fact]
    public void Bitfield_Labels_Include_Table_Names_And_Skip_Empty_References()
    {
        var raw = new RawMdf();
        PendingBlock named = ConversionBlock(raw, Mdf4ConversionType.ValueToText, raw.Text("state"),
            new object?[] { raw.Text("on"), null }, 0); // the single key is the double zero
        PendingBlock fields = ConversionBlock(raw, Mdf4ConversionType.BitfieldText, null,
            new object?[] { null, named, raw.Text("literal") }, 1, 2, 4);
        using Mdf4File file = OpenConversion(raw, fields);
        file.FindChannel("v")!.Conversion!.ConvertUnsigned(1).Should().Be("state=on|literal");
    }

    [Fact]
    public void Bitfield_Rejects_A_Numeric_Table_As_A_Mask_Label()
    {
        var raw = new RawMdf();
        PendingBlock fields = ConversionBlock(raw, Mdf4ConversionType.BitfieldText, null,
            new object?[] { raw.Linear(2, 1) }, 1);
        Action read = () => { using Mdf4File file = OpenConversion(raw, fields); _ = file.FindChannel("v")!.Conversion; };
        read.Should().Throw<Mdf4FormatException>().WithMessage("*Linear*mask*");
    }

    [Fact]
    public void Bitfield_Is_Unsupported_As_A_Nested_Scale_Conversion()
    {
        var raw = new RawMdf();
        PendingBlock fields = ConversionBlock(raw, Mdf4ConversionType.BitfieldText, null, new object?[] { raw.Text("on") }, 1);
        PendingBlock outer = ConversionBlock(raw, Mdf4ConversionType.ValueToText, null, new object?[] { fields });
        using Mdf4File file = OpenConversion(raw, outer);
        Action convert = () => file.FindChannel("v")!.Conversion!.Convert(1);
        convert.Should().Throw<NotSupportedException>().WithMessage("*nested scale*");
    }

    private static PendingBlock ConversionBlock(RawMdf raw, Mdf4ConversionType type, PendingBlock? name, object?[] references, params ulong[] parameterBits)
    {
        var fields = new byte[24 + 8 * parameterBits.Length];
        fields[0] = (byte)type;
        BinaryPrimitives.WriteUInt16LittleEndian(fields.AsSpan(4), (ushort)references.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(fields.AsSpan(6), (ushort)parameterBits.Length);
        for (int i = 0; i < parameterBits.Length; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(fields.AsSpan(24 + 8 * i), parameterBits[i]);
        }

        return raw.Block("##CC", new object?[] { name, null, null, null }.Concat(references).ToArray(), fields);
    }

    private static Mdf4File OpenConversion(RawMdf raw, PendingBlock conversion)
    {
        PendingBlock channel = raw.Channel("v", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8, conversion: conversion);
        return MdfTestFile.Open(raw.Build(raw.DataGroup(0, raw.ChannelGroup(0, 1, 1, 0, channel), raw.DataBlock(new byte[] { 1 })), version: 420));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NaN_Stays_NaN_Through_Value_Tables(bool interpolate)
    {
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("G");
            Mdf4ChannelDefinition value = definition.Add(new Mdf4ChannelDefinition("v", Mdf4DataType.FloatLe, 64)
            {
                Conversion = Mdf4ConversionDefinition.ValueToValue(new Dictionary<double, double> { [0] = 0, [1] = 10 }, interpolate),
            });
            Mdf4ChannelGroupWriter group = writer.AddChannelGroup(definition);
            foreach (double sample in new[] { 0.0, double.NaN, 1.0 })
            {
                group.BeginRecord().Set(value, sample).Commit();
            }
        });

        using Mdf4File file = MdfTestFile.Open(bytes);
        double[] values = file.FindChannel("v")!.ReadDoubles();
        values[0].Should().Be(0);
        double.IsNaN(values[1]).Should().BeTrue("a missing measurement must not become a table value");
        values[2].Should().Be(10);
    }

    private static void WriteDoubles(byte[] target, int offset, params double[] values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(target.AsSpan(offset + (i * 8)), BitConverter.DoubleToInt64Bits(values[i]));
        }
    }
}
