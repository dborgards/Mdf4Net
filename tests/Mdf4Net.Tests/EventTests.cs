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
    public void Events_And_Attachments_Survive_A_Checkpoint_Together()
    {
        using var recording = new System.IO.MemoryStream();
        using Mdf4Writer writer = Mdf4Writer.Create(recording, leaveOpen: true);
        var definition = new Mdf4ChannelGroupDefinition("Device");
        definition.AddTime();
        definition.Add(Mdf4ChannelDefinition.UInt8("State"));
        Mdf4ChannelGroupWriter group = writer.AddChannelGroup(definition);
        group.BeginRecord(0).Commit();
        writer.AddAttachment(new Mdf4AttachmentDefinition("config.txt", "text/plain", new byte[] { 1, 2, 3 }));
        writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 1.5) { Name = "Valve" });
        writer.Flush();

        using Mdf4File file = MdfTestFile.Open(recording.ToArray());
        file.IsFinalized.Should().BeFalse();
        file.Events.Select(e => e.Name).Should().Equal("Valve");
        file.Attachments.Select(a => a.FileName).Should().Equal("config.txt");
        using System.IO.Stream content = file.Attachments[0].Open();
        var data = new System.IO.MemoryStream();
        content.CopyTo(data);
        data.ToArray().Should().Equal(1, 2, 3);
    }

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
        marker.Scope.Single().ChannelGroupName.Should().Be("Device");
        marker.Scope.Single().ChannelName.Should().Be("State");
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
    public void A_Range_End_Cannot_Precede_Its_Start_Or_Have_A_Different_Event_Type()
    {
        using var recording = new System.IO.MemoryStream();
        using Mdf4Writer writer = Mdf4Writer.Create(recording, leaveOpen: true);
        Mdf4Event begin = writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 2) { Range = Mdf4EventRange.Begin });
        ((Action)(() => writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 1) { Range = Mdf4EventRange.End, RangeBegin = begin })))
            .Should().Throw<ArgumentException>();
        ((Action)(() => writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.RecordingInterrupt, 3) { Range = Mdf4EventRange.End, RangeBegin = begin })))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public void A_Zero_Duration_Range_Round_Trips_At_Nanosecond_Resolution()
    {
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            Mdf4Event start = writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.AcquisitionInterrupt, 1.0)
            {
                Range = Mdf4EventRange.Begin,
            });
            Mdf4Event end = writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.AcquisitionInterrupt, 1.0000000004)
            {
                Range = Mdf4EventRange.End,
                RangeBegin = start,
            });
            start.RangeEnd.Should().BeSameAs(end);
        });

        using Mdf4File file = MdfTestFile.Open(bytes);
        file.Events.Should().HaveCount(2);
        file.Events[0].Time.Should().Be(1.0);
        file.Events[1].Time.Should().Be(1.0);
        file.Events[1].RangeBegin.Should().BeSameAs(file.Events[0]);
    }

    [Fact]
    public void A_Long_Range_Uses_The_Stored_Time_For_Its_Order_And_Handle()
    {
        const double time = 10_000_000.1;
        double earlier = BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(time) - 1);
        double handleTime = double.NaN;
        byte[] bytes = MdfTestFile.Write(writer =>
        {
            Mdf4Event start = writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, time) { Range = Mdf4EventRange.Begin });
            handleTime = start.SyncValue;
            ((Action)(() => writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, earlier)
            {
                Range = Mdf4EventRange.End,
                RangeBegin = start,
            }))).Should().Throw<ArgumentException>();
            writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, time)
            {
                Range = Mdf4EventRange.End,
                RangeBegin = start,
            });
        });

        using Mdf4File file = MdfTestFile.Open(bytes);
        file.Events[0].SyncValue.Should().Be(handleTime);
        file.Events[1].SyncValue.Should().Be(handleTime);
        file.Events[1].RangeBegin.Should().BeSameAs(file.Events[0]);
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

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(double.PositiveInfinity)]
    public void Event_Time_Must_Fit_Signed_Nanoseconds(double time)
    {
        MdfTestFile.Write(writer =>
            ((Action)(() => writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, time))))
                .Should().Throw<ArgumentOutOfRangeException>().WithMessage("*signed nanoseconds*"));
    }

    [Theory]
    [InlineData(Mdf4EventType.Trigger, Mdf4EventRange.Begin)]
    [InlineData(Mdf4EventType.StartRecordingTrigger, Mdf4EventRange.Begin)]
    [InlineData(Mdf4EventType.StopRecordingTrigger, Mdf4EventRange.Begin)]
    [InlineData(Mdf4EventType.Recording, Mdf4EventRange.Point)]
    public void Event_Type_Can_Require_A_Point_Or_A_Range(Mdf4EventType type, Mdf4EventRange invalidRange)
    {
        MdfTestFile.Write(writer =>
        {
            ((Action)(() => writer.AddEvent(new Mdf4EventDefinition(type, 1) { Range = invalidRange })))
                .Should().Throw<ArgumentException>().WithMessage("*incompatible*");
            Mdf4EventRange valid = invalidRange == Mdf4EventRange.Point ? Mdf4EventRange.Begin : Mdf4EventRange.Point;
            writer.AddEvent(new Mdf4EventDefinition(type, 1) { Range = valid }).Range.Should().Be(valid);
        });
    }

    [Fact]
    public void Event_Definition_And_Scope_Lists_Cannot_Be_Null()
    {
        MdfTestFile.Write(writer =>
        {
            ((Action)(() => writer.AddEvent(null!))).Should().Throw<ArgumentNullException>();
            ((Action)(() => writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 1) { Channels = null! })))
                .Should().Throw<ArgumentException>().WithMessage("*channels cannot be null*");
            ((Action)(() => writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 1) { ChannelGroups = null! })))
                .Should().Throw<ArgumentException>().WithMessage("*channel groups cannot be null*");
        });
    }

    [Fact]
    public void Event_Scope_Requires_An_Owned_Group_With_A_Time_Master_And_An_Unambiguous_Channel()
    {
        using var otherBytes = new System.IO.MemoryStream();
        using Mdf4Writer other = Mdf4Writer.Create(otherBytes);
        var otherDefinition = new Mdf4ChannelGroupDefinition("Foreign");
        otherDefinition.AddTime();
        Mdf4ChannelGroupWriter foreign = other.AddChannelGroup(otherDefinition);

        MdfTestFile.Write(writer =>
        {
            var noMaster = new Mdf4ChannelGroupDefinition("No master");
            noMaster.Add(Mdf4ChannelDefinition.UInt8("data"));
            var angle = new Mdf4ChannelGroupDefinition("Angle");
            angle.Add(new Mdf4ChannelDefinition("angle", Mdf4DataType.FloatLe, 64)
            {
                ChannelType = Mdf4ChannelType.Master,
                SyncType = Mdf4SyncType.Angle,
            });
            foreach (Mdf4ChannelGroupDefinition definition in new[] { noMaster, angle })
            {
                Mdf4ChannelGroupWriter group = writer.AddChannelGroup(definition);
                Reject(new Mdf4EventDefinition(Mdf4EventType.Marker, 1) { ChannelGroups = new[] { group } }, "*needs a time master*");
            }

            Reject(new Mdf4EventDefinition(Mdf4EventType.Marker, 1) { ChannelGroups = new[] { foreign } }, "*another writer*");
            Reject(new Mdf4EventDefinition(Mdf4EventType.Marker, 1) { Channels = new Mdf4ChannelDefinition[] { null! } }, "*exactly one group*");

            Mdf4ChannelDefinition shared = Mdf4ChannelDefinition.UInt8("shared");
            for (int i = 0; i < 3; i++)
            {
                var definition = new Mdf4ChannelGroupDefinition($"Group {i}");
                definition.AddTime();
                definition.Add(shared);
                writer.AddChannelGroup(definition);
            }

            Reject(new Mdf4EventDefinition(Mdf4EventType.Marker, 1) { Channels = new[] { shared } }, "*exactly one group*");

            void Reject(Mdf4EventDefinition definition, string message)
                => ((Action)(() => writer.AddEvent(definition))).Should().Throw<ArgumentException>().WithMessage(message);
        });
    }

    [Fact]
    public void A_Range_End_Uses_An_Unpaired_Start_From_This_Writer_And_Inherits_Its_Scope()
    {
        using var otherBytes = new System.IO.MemoryStream();
        using Mdf4Writer other = Mdf4Writer.Create(otherBytes);
        Mdf4Event foreign = other.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 1) { Range = Mdf4EventRange.Begin });
        MdfTestFile.Write(writer =>
        {
            var definition = new Mdf4ChannelGroupDefinition("Scope");
            definition.AddTime();
            Mdf4ChannelDefinition channel = definition.Add(Mdf4ChannelDefinition.UInt8("value"));
            Mdf4ChannelGroupWriter group = writer.AddChannelGroup(definition);
            Mdf4Event point = writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 1));
            Mdf4Event start = writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 1) { Range = Mdf4EventRange.Begin });

            foreach (Mdf4Event? invalid in new[] { null, foreign, point })
            {
                Reject(() => End(invalid), "*at or before its time*");
            }

            Reject(() => writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 2)
            {
                Range = Mdf4EventRange.End,
                RangeBegin = start,
                ChannelGroups = new[] { group },
            }), "*scope on the range start*");
            Reject(() => writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 2)
            {
                Range = Mdf4EventRange.End,
                RangeBegin = start,
                Channels = new[] { channel },
            }), "*scope on the range start*");
            Reject(() => writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 2) { RangeBegin = start }), "*Only a range end*");
            Reject(() => writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 2) { Range = (Mdf4EventRange)255 }), "*Only a range end*");

            End(start).RangeBegin.Should().BeSameAs(start);
            Reject(() => End(start), "*at or before its time*");

            Mdf4Event End(Mdf4Event? begin) => writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 2)
            {
                Range = Mdf4EventRange.End,
                RangeBegin = begin,
            });

            static void Reject(Action add, string message)
                => add.Should().Throw<ArgumentException>().WithMessage(message);
        });
    }

    [Theory]
    [InlineData("non-event parent", "*EV parent*")]
    [InlineData("parent cycle", "*loop back*")]
    [InlineData("non-channel scope", "*EV scope does not reference*")]
    [InlineData("non-event range start", "*unpaired range start*")]
    [InlineData("point as range start", "*unpaired range start*")]
    [InlineData("point as range end", "*unpaired range start*")]
    [InlineData("second range end", "*unpaired range start*")]
    public void Malformed_Event_References_Are_Rejected(string corruption, string message)
    {
        var raw = new RawMdf();
        var startLinks = new object?[5];
        var endLinks = new object?[6];
        byte[] startFields = Fields(Mdf4EventRange.Begin);
        byte[] endFields = Fields(Mdf4EventRange.End);
        var start = raw.Block("##EV", startLinks, startFields);
        var end = raw.Block("##EV", endLinks, endFields);
        var text = raw.Text("not an event or scope");
        startLinks[0] = end;
        raw.Header.Links[4] = start;

        switch (corruption)
        {
            case "non-event parent":
                endLinks[1] = text;
                break;
            case "parent cycle":
                startLinks[1] = end;
                endLinks[1] = start;
                break;
            case "non-channel scope":
                BinaryPrimitives.WriteUInt32LittleEndian(endFields.AsSpan(8), 1);
                endLinks[5] = text;
                break;
            case "non-event range start":
                endLinks[2] = text;
                break;
            case "point as range start":
                startFields[2] = (byte)Mdf4EventRange.Point;
                endLinks[2] = start;
                break;
            case "point as range end":
                endFields[2] = (byte)Mdf4EventRange.Point;
                endLinks[2] = start;
                break;
            case "second range end":
                endLinks[2] = start;
                endLinks[0] = raw.Block("##EV", new object?[] { null, null, start, null, null }, Fields(Mdf4EventRange.End));
                break;
        }

        ((Action)(() => MdfTestFile.Open(raw.Build(null)))).Should().Throw<Mdf4FormatException>().WithMessage(message);

        static byte[] Fields(Mdf4EventRange range)
        {
            var bytes = new byte[32];
            bytes[0] = (byte)Mdf4EventType.Marker;
            bytes[1] = (byte)Mdf4SyncType.Time;
            bytes[2] = (byte)range;
            return bytes;
        }
    }

}
