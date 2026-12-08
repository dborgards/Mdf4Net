using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Mdf4Net.Tests.Infrastructure;
using Xunit;

namespace Mdf4Net.Tests;

public class ConversionDefinitionTests
{
    [Fact]
    public void Text_Tables_Require_A_Collection_And_Nonnull_Text_Entries()
    {
        Assert.Throws<ArgumentNullException>("table", () => Mdf4ConversionDefinition.TextToValue(null!, 0));
        Assert.Throws<ArgumentNullException>("table", () => Mdf4ConversionDefinition.TextToText(null!));
        Assert.Throws<ArgumentException>("table", () => Mdf4ConversionDefinition.TextToValue(new[] { new KeyValuePair<string, double>(null!, 1) }, 0));
        Assert.Throws<ArgumentException>("table", () => Mdf4ConversionDefinition.TextToText(new[] { new KeyValuePair<string, string>(null!, "value") }));
        Assert.Throws<ArgumentException>("table", () => Mdf4ConversionDefinition.TextToText(new[] { new KeyValuePair<string, string>("key", null!) }));
    }

    [Fact]
    public void Algebraic_Definition_Requires_A_Complete_Formula()
    {
        Assert.Throws<ArgumentNullException>("formula", () => Mdf4ConversionDefinition.Algebraic(null!));
        Assert.Throws<ArgumentException>("formula", () => Mdf4ConversionDefinition.Algebraic("X\0+1"));
    }

    [Fact]
    public void Bitfield_Tables_Require_A_Representable_Count_And_A_Text_Table_Per_Mask()
    {
        Assert.Throws<ArgumentNullException>("fields", () => Mdf4ConversionDefinition.BitfieldText(null!));
        Assert.Throws<ArgumentException>("fields", () => Mdf4ConversionDefinition.BitfieldText(Array.Empty<(ulong, Mdf4ConversionDefinition)>()));
        var table = Mdf4ConversionDefinition.ValueToText(new Dictionary<double, string> { [1] = "on" });
        Assert.Throws<ArgumentException>("fields", () => Mdf4ConversionDefinition.BitfieldText(Enumerable.Repeat((1UL, table), ushort.MaxValue + 1)));
        Assert.Throws<ArgumentException>("fields", () => Mdf4ConversionDefinition.BitfieldText(new (ulong, Mdf4ConversionDefinition)[] { (1UL, null!) }));
        Assert.Throws<ArgumentException>("fields", () => Mdf4ConversionDefinition.BitfieldText(new[] { (1UL, Mdf4ConversionDefinition.Linear(1)) }));
    }

    [Theory]
    [InlineData(Mdf4DataType.UnsignedIntegerLe)]
    [InlineData(Mdf4DataType.ByteArray)]
    public void Text_Input_Conversions_Require_A_String_Channel(Mdf4DataType type)
    {
        var group = new Mdf4ChannelGroupDefinition("values");
        var channel = new Mdf4ChannelDefinition("v", type, 8)
        {
            Conversion = Mdf4ConversionDefinition.TextToValue(new Dictionary<string, double>(), 0),
        };
        Assert.Contains("requires text samples", Assert.Throws<ArgumentException>(() => group.Add(channel)).Message);
    }

    [Fact]
    public void Bitfield_Conversion_Requires_An_Integer_Channel()
    {
        var group = new Mdf4ChannelGroupDefinition("values");
        var table = Mdf4ConversionDefinition.ValueToText(new Dictionary<double, string> { [1] = "on" });
        var channel = new Mdf4ChannelDefinition("v", Mdf4DataType.FloatLe, 64)
        {
            Conversion = Mdf4ConversionDefinition.BitfieldText(new[] { (1UL, table) }),
        };
        Assert.Contains("requires integer samples", Assert.Throws<ArgumentException>(() => group.Add(channel)).Message);
    }

    [Fact]
    public void Complex_Samples_Require_A_Complex_Channel_With_A_Supported_Component_Width()
    {
        var group = new Mdf4ChannelGroupDefinition("values");
        Assert.Contains("components", Assert.Throws<ArgumentException>(() => group.Add(new Mdf4ChannelDefinition("z", Mdf4DataType.ComplexLe, 48))).Message);
        Mdf4ChannelDefinition scalar = group.Add(Mdf4ChannelDefinition.UInt8("v"));
        MdfTestFile.Write(writer =>
        {
            Mdf4RecordBuilder record = writer.AddChannelGroup(group).BeginRecord();
            Assert.Throws<ArgumentException>("channel", () => record.Set(scalar, Complex.One));
        });
    }
}
