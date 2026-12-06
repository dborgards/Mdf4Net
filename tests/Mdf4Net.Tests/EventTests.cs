using System;
using System.Buffers.Binary;
using System.Linq;
using AwesomeAssertions;
using Mdf4Net.Tests.Infrastructure;
using Xunit;

namespace Mdf4Net.Tests;

public sealed class EventTests
{
    [Fact]
    public void Markers_And_Ranges_Round_Trip_With_Scopes()
    {
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("Device");
            definition.AddTime();
            Mdf4ChannelDefinition channel = definition.Add(Mdf4ChannelDefinition.UInt8("State"));
            Mdf4ChannelGroupWriter group = writer.AddChannelGroup(definition);
            writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, -1.25)
            {
                Name = "Valve",
                Comment = "set by the user",
                Cause = Mdf4EventCause.User,
                Channels = new[] { channel },
            });
            Mdf4Event begin = writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.RecordingInterrupt, 40)
            {
                Range = Mdf4EventRange.Begin,
                ChannelGroups = new[] { group },
            });
            Mdf4Event end = writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.RecordingInterrupt, 42.5)
            {
                Range = Mdf4EventRange.End,
                RangeBegin = begin,
            });
            begin.RangeEnd.Should().BeSameAs(end);
            end.Scope.Should().Equal(begin.Scope);
        });

        using Mdf4File file = MdfTestFile.Open(bytes);
        file.Events.Should().HaveCount(3);
        Mdf4Event marker = file.Events[0];
        marker.Type.Should().Be(Mdf4EventType.Marker);
        marker.Time.Should().Be(-1.25);
        marker.Cause.Should().Be(Mdf4EventCause.User);
        marker.Name.Should().Be("Valve");
        marker.Comment.Should().Be("set by the user");
        marker.Scope.Single().Channel.Should().BeSameAs(file.FindChannel("State"));
        file.Events[1].Scope.Single().ChannelGroup.Should().BeSameAs(file.ChannelGroups.Single());
        file.Events[1].RangeEnd.Should().BeSameAs(file.Events[2]);
        file.Events[2].RangeBegin.Should().BeSameAs(file.Events[1]);
        file.Events[2].Scope.Single().ChannelGroup.Should().BeSameAs(file.ChannelGroups.Single());
        file.Events[2].Time.Should().Be(42.5);
    }

    [Fact]
    public void A_Child_Event_Inherits_The_Scope_Of_Its_Parent()
    {
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("Device");
            definition.AddTime();
            Mdf4ChannelGroupWriter group = writer.AddChannelGroup(definition);
            writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 1) { ChannelGroups = new[] { group } });
            writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 2));
        });

        long first = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(64 + 24 + (4 * 8), 8));
        int next = (int)BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan((int)first + 24, 8));
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(next + 24 + 8, 8), first);
        using Mdf4File file = MdfTestFile.Open(bytes);
        file.Events[1].Scope.Single().ChannelGroup.Should().BeSameAs(file.ChannelGroups.Single());
    }

    [Fact]
    public void A_Range_End_Needs_A_Later_Time_And_The_Same_Event_Type()
    {
        using var recording = new System.IO.MemoryStream();
        using Mdf4Writer writer = Mdf4Writer.Create(recording, leaveOpen: true);
        Mdf4Event begin = writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 2) { Range = Mdf4EventRange.Begin });
        ((Action)(() => writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 2) { Range = Mdf4EventRange.End, RangeBegin = begin })))
            .Should().Throw<ArgumentException>();
        ((Action)(() => writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.RecordingInterrupt, 3) { Range = Mdf4EventRange.End, RangeBegin = begin })))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Unknown_Event_And_Sync_Types_Are_Preserved()
    {
        byte[] bytes = MdfTestFile.Write(writer => writer.AddEvent(new Mdf4EventDefinition((Mdf4EventType)211, 1)));
        int ev = checked((int)BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(64 + 24 + (4 * 8), 8)));
        bytes[ev + 24 + (5 * 8) + 1] = 212;
        using Mdf4File file = MdfTestFile.Open(bytes);
        Mdf4Event item = file.Events.Single();
        ((byte)item.Type).Should().Be(211);
        ((byte)item.SyncType).Should().Be(212);
        item.Time.Should().BeNull();
        item.SyncValue.Should().Be(1);
    }
}
