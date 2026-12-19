using System;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using Mdf4Net.Tests.Infrastructure;
using Xunit;

namespace Mdf4Net.Tests;

public sealed class ReferenceTests
{
    [Fact]
    public void Hierarchy_Axis_And_Event_References_Preserve_Identity()
    {
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("ECU");
            definition.AddTime();
            var x = definition.Add(Mdf4ChannelDefinition.UInt8("X"));
            var y = definition.Add(new Mdf4ChannelDefinition("Y", Mdf4DataType.FloatLe, 32) { DefaultX = x });
            var group = writer.AddChannelGroup(definition);
            writer.AddHierarchy(new Mdf4HierarchyDefinition
            {
                Name = "F",
                Type = Mdf4HierarchyType.Function,
                Comment = "function",
                Children = new[] { new Mdf4HierarchyDefinition
                {
                    Name = "input", Elements = new (Mdf4ChannelGroupWriter, Mdf4ChannelDefinition?)[] { (group, null), (group, y) },
                }, new Mdf4HierarchyDefinition { Name = "output" } },
            });
            writer.AddHierarchy(new Mdf4HierarchyDefinition { Name = "G" });
            var at = new Mdf4AttachmentDefinition("config", "text/plain", new byte[] { 1 });
            writer.AddAttachment(at);
            var parent = writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 0) { Channels = new[] { y } });
            writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 1) { Parent = parent, Attachments = new[] { at } });
        });
        using var file = MdfTestFile.Open(bytes);
        file.Hierarchies.Select(n => n.Name).Should().Equal("F", "G");
        var node = file.Hierarchies[0];
        node.Type.Should().Be(Mdf4HierarchyType.Function);
        node.Children.Select(n => n.Name).Should().Equal("input", "output");
        var elements = node.Children[0].Elements;
        elements[0].ChannelGroup.Should().BeSameAs(file.ChannelGroups.Single());
        elements[1].Channel.Should().BeSameAs(file.FindChannel("Y"));
        elements[1].Channel!.DefaultX.Should().BeSameAs(file.FindChannel("X"));
        file.Events[1].Parent.Should().BeSameAs(file.Events[0]);
        file.Events[1].Scope.Single().Channel.Should().BeSameAs(elements[1].Channel);
        file.Events[1].Attachments.Single().Should().BeSameAs(file.Attachments.Single());
    }

    [Fact]
    public void Unregistered_References_Are_Rejected_Before_Publication()
    {
        using var stream = new MemoryStream();
        using var writer = Mdf4Writer.Create(stream, leaveOpen: true);
        var group = new Mdf4ChannelGroupDefinition("scope");
        group.Add(new Mdf4ChannelDefinition("z", Mdf4DataType.FloatLe, 32) { DefaultX = Mdf4ChannelDefinition.UInt8("absent") });
        Action add = () => writer.AddChannelGroup(group);
        add.Should().Throw<ArgumentException>();
        Action ev = () => writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 0)
        {
            Attachments = new[] { new Mdf4AttachmentDefinition("file", "text/plain", new byte[] { 0 }) },
        });
        ev.Should().Throw<ArgumentException>();
        writer.Complete();
        using var file = MdfTestFile.Open(stream.ToArray());
        file.Events.Should().BeEmpty();
        file.ChannelGroups.Should().BeEmpty();
    }
}
