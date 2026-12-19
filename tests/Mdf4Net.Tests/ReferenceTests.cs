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

    [Fact]
    public void Default_Axis_Can_Refer_To_An_Earlier_Data_Group()
    {
        var bytes = MdfTestFile.Write(writer =>
        {
            var clock = new Mdf4ChannelGroupDefinition("clock");
            var axis = clock.Add(Mdf4ChannelDefinition.UInt32("angle"));
            writer.AddChannelGroup(clock);
            var samples = new Mdf4ChannelGroupDefinition("samples");
            samples.Add(new Mdf4ChannelDefinition("force", Mdf4DataType.FloatLe, 32) { DefaultX = axis });
            writer.AddChannelGroup(samples);
        });
        using var file = MdfTestFile.Open(bytes);
        file.FindChannel("force")!.DefaultX.Should().BeSameAs(file.FindChannel("angle"));
    }

    [Theory]
    [InlineData("short")]
    [InlineData("group")]
    [InlineData("data")]
    [InlineData("channel")]
    [InlineData("mismatch")]
    [InlineData("nesting")]
    public void Hierarchy_Requires_Complete_Consistent_Triples_And_Respects_Depth(string error)
    {
        var raw = new RawMdf();
        var cn = raw.Channel("a", Mdf4ChannelType.FixedLength, Mdf4DataType.UnsignedIntegerLe, 0, 8);
        var cg = raw.ChannelGroup(0, 0, 1, 0, cn);
        var second = raw.ChannelGroup(0, 0, 1, 0, null);
        var other = raw.DataGroup(0, second, null);
        var dg = raw.DataGroup(0, cg, null, other);
        var links = new object?[] { null, null, null, null, dg, cg, cn };
        switch (error)
        {
            case "short": Array.Resize(ref links, 4); break;
            case "group": links[5] = null; break;
            case "data": links[4] = other; break;
            case "channel": links[6] = cg; break;
            case "mismatch": links[4] = other; links[5] = second; break;
            case "nesting": links[1] = raw.Block("##CH", new object?[4], new byte[8]); break;
        }
        var fields = new byte[8];
        fields[0] = 1;
        raw.Header.Links[2] = raw.Block("##CH", links, fields);
        var bytes = raw.Build(dg);
        Assert.Throws<Mdf4FormatException>(() => MdfTestFile.Open(bytes, new Mdf4ReaderOptions { MaxNestingDepth = 1 }));
    }

    [Fact]
    public void Function_Rejects_Direct_Elements_Before_Publication()
    {
        var bytes = MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("maps");
            definition.AddTime();
            var channel = definition.Add(Mdf4ChannelDefinition.UInt8("table"));
            var group = writer.AddChannelGroup(definition);
            var elements = new (Mdf4ChannelGroupWriter, Mdf4ChannelDefinition?)[] { (group, channel) };
            Assert.Throws<ArgumentException>(() => writer.AddHierarchy(new Mdf4HierarchyDefinition
            {
                Type = Mdf4HierarchyType.Function,
                Elements = elements,
            }));
            writer.AddHierarchy(new Mdf4HierarchyDefinition { Type = Mdf4HierarchyType.Group, Elements = elements });
        });
        using var file = MdfTestFile.Open(bytes);
        var node = file.Hierarchies.Single();
        node.Type.Should().Be(Mdf4HierarchyType.Group);
        node.Elements.Single().Channel.Should().BeSameAs(file.FindChannel("table"));
    }

    [Fact]
    public void Rejected_Trees_And_Foreign_References_Are_Not_Published()
    {
        using var otherStream = new MemoryStream();
        using var other = Mdf4Writer.Create(otherStream, leaveOpen: true);
        var definition = new Mdf4ChannelGroupDefinition("external");
        definition.AddTime();
        var foreign = other.AddChannelGroup(definition);
        var parent = other.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 0));
        var bytes = MdfTestFile.Write(writer =>
        {
            var child = new Mdf4HierarchyDefinition();
            var shared = new Mdf4HierarchyDefinition { Children = new[] { child, child } };
            var invalid = new Mdf4HierarchyDefinition { Elements = new (Mdf4ChannelGroupWriter, Mdf4ChannelDefinition?)[] { (foreign, null) } };
            var deep = child;
            for (int i = 0; i < Mdf4ReaderOptions.Default.MaxNestingDepth; i++)
                deep = new Mdf4HierarchyDefinition { Children = new[] { deep } };
            foreach (var tree in new[] { null, invalid, shared, deep })
                Assert.Throws<ArgumentException>(() => writer.AddHierarchy(tree!));

            Assert.Throws<ArgumentException>(() => writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 1) { Parent = parent }));
            var attachment = new Mdf4AttachmentDefinition("a", "text/plain", new byte[] { 1 });
            writer.AddAttachment(attachment);
            writer.AddAttachment(attachment);
            foreach (var attachments in new[] { null, new[] { attachment }, new Mdf4AttachmentDefinition[65536] })
                Assert.Throws<ArgumentException>(() => writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 1) { Attachments = attachments! }));
            writer.AddHierarchy(child);
        });
        using var file = MdfTestFile.Open(bytes);
        file.Hierarchies.Should().ContainSingle();
        file.Events.Should().BeEmpty();
    }

    [Fact]
    public void Event_Attachments_Must_Belong_To_The_Header_Attachment_Chain()
    {
        var raw = new RawMdf();
        var fields = new byte[32];
        fields[12] = 1;
        raw.Header.Links[4] = raw.Block("##EV", new object?[] { null, null, null, null, null, raw.Text("not an attachment") }, fields);
        Assert.Throws<Mdf4FormatException>(() => MdfTestFile.Open(raw.Build(null))).Message.Should().Contain("attachment");
    }
}
