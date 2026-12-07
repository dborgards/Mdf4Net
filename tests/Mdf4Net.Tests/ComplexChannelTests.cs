using System;
using System.IO;
using System.Numerics;
using AwesomeAssertions;
using Mdf4Net.Tests.Infrastructure;
using Xunit;

namespace Mdf4Net.Tests;

public class ComplexChannelTests
{
    [Theory]
    [InlineData(Mdf4DataType.ComplexLe, 32)]
    [InlineData(Mdf4DataType.ComplexBe, 32)]
    [InlineData(Mdf4DataType.ComplexLe, 64)]
    [InlineData(Mdf4DataType.ComplexBe, 64)]
    [InlineData(Mdf4DataType.ComplexLe, 128)]
    [InlineData(Mdf4DataType.ComplexBe, 128)]
    public void Reads_Complex_Components_And_Invalid_Samples(Mdf4DataType type, int bits)
    {
        var first = new Complex(1.5, -2.25);
        var last = new Complex(-3, 0.125);
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("Spectrum") { UseColumnStorage = true };
            Mdf4ChannelDefinition bin = definition.Add(new Mdf4ChannelDefinition("bin", type, bits) { CanBeInvalid = true });
            Mdf4ChannelGroupWriter group = writer.AddChannelGroup(definition);
            group.BeginRecord().Set(bin, first).Commit();
            group.BeginRecord().Commit();
            group.BeginRecord().Set(bin, last).Commit();
        }, new Mdf4WriterOptions { Version = Mdf4Version.V420 });

        using Mdf4File file = MdfTestFile.Open(bytes);
        Mdf4Channel channel = file.FindChannel("bin")!;
        channel.ReadValues().Should().Equal(first, null, last);
        channel.ReadRawValues(1, 2).Should().Equal(null, last);
        ((Action)(() => channel.ReadDoubles())).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Older_Writer_Versions_Reject_Complex_Channels()
    {
        using var recording = new MemoryStream();
        using Mdf4Writer writer = Mdf4Writer.Create(recording);
        var definition = new Mdf4ChannelGroupDefinition("Spectrum");
        definition.Add(new Mdf4ChannelDefinition("bin", Mdf4DataType.ComplexLe, 64));

        ((Action)(() => writer.AddChannelGroup(definition))).Should().Throw<ArgumentException>().WithMessage("*4.20*");
        definition.IsFrozen.Should().BeFalse();
    }
}
