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
}
