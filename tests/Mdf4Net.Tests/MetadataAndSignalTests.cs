using System;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using Mdf4Net.Tests.Infrastructure;
using Xunit;

namespace Mdf4Net.Tests;

public sealed class MetadataAndSignalTests
{
    [Fact]
    public void Metadata_Trees_Unknown_Elements_And_Names_Survive_Editing()
    {
        var header = new Mdf4HeaderComment { Text = "Run", Author = "Author" };
        header.SetProperty("sensor", "P1", "rig", "input");
        var channel = (Mdf4ChannelComment)Mdf4Comment.Parse("<CNcomment><TX>before</TX><vendor attr='keep'/><extensions><x/></extensions></CNcomment>");
        channel.Text = "after";
        channel.SetName("display", "P");
        var cc = Mdf4ConversionDefinition.Linear(1);
        cc.Metadata = new Mdf4ConversionComment { Text = "CC" };
        var bytes = MdfTestFile.Write(writer =>
        {
            var group = new Mdf4ChannelGroupDefinition("data")
            {
                Metadata = new Mdf4GroupComment { Text = "CG" },
                Source = new Mdf4SourceDefinition("device", Mdf4SourceType.Ecu) { Metadata = new Mdf4SourceComment { Text = "SI" } },
            };
            group.Add(new Mdf4ChannelDefinition("pressure", Mdf4DataType.UnsignedIntegerLe, 8) { Metadata = channel, Conversion = cc });
            writer.AddChannelGroup(group);
            writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 0) { Metadata = new Mdf4EventComment { Text = "EV" } });
            writer.AddAttachment(new Mdf4AttachmentDefinition("a", "text/plain", new byte[] { 1 }) { Metadata = new Mdf4AttachmentComment { Text = "AT" } });
        }, new Mdf4WriterOptions { Metadata = header, HistoryMetadata = new Mdf4HistoryComment { ToolId = "test" } });
        using var file = MdfTestFile.Open(bytes);
        file.Metadata!.Author.Should().Be("Author");
        file.Metadata.CommonProperties.Last().Children.Single().Children.Single().Value.Should().Be("P1");
        file.FileHistory.Single().Metadata!.ToolId.Should().Be("test");
        var cn = file.FindChannel("pressure")!;
        cn.Metadata!.Text.Should().Be("after");
        cn.Metadata.ToXml().Should().Contain("keep");
        cn.Metadata.AlternativeNames.Single().Value.Should().Be("P");
        cn.Metadata.Extensions.Single().Name.LocalName.Should().Be("x");
        cn.ChannelGroup.Metadata!.Text.Should().Be("CG");
        cn.ChannelGroup.Source!.Metadata!.Text.Should().Be("SI");
        cn.Conversion!.Metadata!.Text.Should().Be("CC");
        file.Events.Single().Metadata!.Text.Should().Be("EV");
        file.Attachments.Single().Metadata!.Text.Should().Be("AT");
        Action parse = () => Mdf4Comment.Parse("<!DOCTYPE a><CNcomment><TX/></CNcomment>");
        parse.Should().Throw<Mdf4FormatException>();
    }

    [Fact]
    public void Event_Structure_Uses_Master_And_Template()
    {
        var raw = new RawMdf();
        var ev = raw.Block("##EV", new object?[] { null, null, null, raw.Text("trip"), null }, new byte[32]);
        ev.Data[0] = 6;
        ev.Data[1] = 1;
        var member = raw.Channel("event.code", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 1, 8);
        var signal = raw.Channel("event", Mdf4ChannelType.FixedLength, Mdf4DataType.ByteArray, 1, 8,
            flags: Mdf4ChannelFlags.EventSignal, data: ev, composition: member);
        var time = raw.Channel("time", Mdf4ChannelType.Master, Mdf4DataType.UnsignedIntegerLe, 0, 8, signal, Mdf4SyncType.Time);
        var group = raw.ChannelGroup(0, 2, 2, 0, time, flags: 16);
        using var file = MdfTestFile.Open(raw.Build(raw.DataGroup(0, group, raw.DataBlock(new byte[] { 1, 8, 2, 9 })), version: 420));
        file.Events.Select(e => e.Time).Should().Equal(1d, 2d);
        file.Events[0].Name.Should().Be("trip");
        file.Events[1].Fields["code"].Should().Be(9UL);
    }

    [Fact]
    public void Numbered_Inputs_Have_Explicit_Bindings_And_Preserve_Raw_Values()
    {
        const string Formula = "IF(X1 >= 2 && X2 < 5, MAX(X1**3, X2 % 2), 0)";
        using var file = MdfTestFile.Open(RawMdf.AlgebraicFile(raw => raw.Text(Formula)));
        var channel = file.FindChannel("value")!;
        var conversion = channel.Conversion!;
        conversion.Formula.Should().Be(Formula);
        conversion.EvaluateFormula(2, 3).Should().Be(8d);
        conversion.EvaluateFormula(2, 6).Should().Be(0d);
        channel.ReadRawValues().Should().Equal(2UL);
        Action read = () => channel.ReadDoubles();
        read.Should().Throw<NotSupportedException>();
    }

    [Theory]
    [InlineData("X1 == X2", double.NaN, double.NaN, 0d)]
    [InlineData("X1 != X2", double.NaN, double.NaN, 1d)]
    [InlineData("X1 == X2", -0.0, 0.0, 1d)]
    [InlineData("X1 == X2", 1.0, 1.0000000000000002, 0d)]
    [InlineData("IF(X1 || X2, 2, 3)", -0.0, 0.0, 3d)]
    [InlineData("IF(X1 && X2, 2, 3)", double.Epsilon, -1.0, 2d)]
    public void Formula_Comparisons_Keep_Ieee_Equality_And_Numeric_Truth(string formula, double x, double y, double expected)
    {
        using var file = MdfTestFile.Open(RawMdf.AlgebraicFile(raw => raw.Text(formula)));
        file.FindChannel("value")!.Conversion!.EvaluateFormula(x, y).Should().Be(expected);
    }
}
