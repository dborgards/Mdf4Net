using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mdf4Net.BusLogging;

namespace Mdf4Net.InteropProbe;

internal static class ExtendedScenarios
{
    internal static void Write(string directory)
    {
        var header = new Mdf4HeaderComment { Author = "interop", Text = "recording" };
        header.SetProperty("gain", "2", "sensor");
        var channel = new Mdf4ChannelComment { Formula = "X1", LinkerName = "probe", Text = "description" };
        channel.SetName("display", "Druck", "de");
        channel.SetName("display", "Pressure", "en");
        channel.AddExtension(new System.Xml.Linq.XElement(System.Xml.Linq.XName.Get("extra", "urn:probe"), "kept"));
        var conversion = Mdf4ConversionDefinition.Linear(1);
        conversion.Metadata = new Mdf4ConversionComment { Text = "scale" };
        conversion.Metadata.AddFormula("X", "probe", "1.0");
        using (var writer = Mdf4Writer.Create(Path.Join(directory, "metadata.mf4"),
            new Mdf4WriterOptions { Metadata = header, HistoryMetadata = new Mdf4HistoryComment { ToolVersion = "1.0", Text = "history" } }))
        {
            var definition = new Mdf4ChannelGroupDefinition("data")
            {
                Metadata = new Mdf4GroupComment { Text = "group" },
                Source = new Mdf4SourceDefinition("device", Mdf4SourceType.Bus, Mdf4BusType.Can)
                {
                    Metadata = new Mdf4SourceComment { Protocol = "CANopen", Bus = "CAN", Text = "device" },
                },
            };
            definition.AddTime();
            var sensor = definition.Add(new Mdf4ChannelDefinition("pressure", Mdf4DataType.UnsignedIntegerLe, 8)
            {
                Metadata = channel,
                Conversion = conversion,
            });
            writer.AddChannelGroup(definition).BeginRecord(0).Set(sensor, 42).Commit();
            writer.AddAttachment(new Mdf4AttachmentDefinition("log.txt", "text/plain", new byte[] { 49 })
            {
                Metadata = new Mdf4AttachmentComment { Text = "text" },
            });
            writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 0)
            {
                Metadata = new Mdf4EventComment { Text = "event", PreTriggerInterval = "0.5" },
            });
        }
        using (var writer = Mdf4Writer.Create(Path.Join(directory, "matrix.mf4"),
            new Mdf4WriterOptions { Metadata = new Mdf4HeaderComment { Author = "interop" } }))
        {
            var definition = new Mdf4ChannelGroupDefinition("maps");
            definition.AddTime();
            var map = definition.Add(new Mdf4ChannelDefinition("table", Mdf4DataType.UnsignedIntegerLe, 16)
            {
                ChannelArray = new Mdf4ArrayDefinition(new[] { 2, 3 }, new[] { 10d, 20 }, new[] { 100d, 200, 300 }),
            });
            var group = writer.AddChannelGroup(definition);
            group.BeginRecord(1).SetArray(map, new[] { 1d, 2, 3, 4, 5, 6 }).Commit();
            writer.AddHierarchy(new Mdf4HierarchyDefinition
            {
                Name = "maps",
                Type = Mdf4HierarchyType.Group,
                Elements = new (Mdf4ChannelGroupWriter, Mdf4ChannelDefinition?)[] { (group, map) },
            });
        }
        using (var writer = Mdf4Writer.Create(Path.Join(directory, "bus-events.mf4")))
        {
            writer.AddBusEventGroup(Mdf4BusEventType.CanRemoteFrame).Write(1.0,
                new Dictionary<string, ulong> { ["ID"] = 0x321, ["DLC"] = 6 });
            writer.AddBusEventGroup(Mdf4BusEventType.LinFrame).Write(2.0,
                new Dictionary<string, ulong> { ["ID"] = 33, ["Checksum"] = 73 }, new byte[] { 11, 12, 13 });
            writer.AddBusEventGroup(Mdf4BusEventType.EthernetFrame).Write(3.0,
                new Dictionary<string, ulong> { ["EtherType"] = 0x800 }, new byte[] { 1, 2, 3, 4 });
        }
        WriteInterleaved(Path.Join(directory, "interleaved.mf4"), new byte[] { 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 });
        WriteInterleaved(Path.Join(directory, "interleaved-short.mf4"), new byte[] { 5, 6, 7 });
        using (var writer = Mdf4Writer.Create(Path.Join(directory, "calendar.mf4")))
        {
            var g = new Mdf4ChannelGroupDefinition("calendar");
            g.AddTime();
            var date = g.Add(Mdf4ChannelDefinition.CanOpenDate("date"));
            var time = g.Add(Mdf4ChannelDefinition.CanOpenTime("clock"));
            var size = g.Add(Mdf4ChannelDefinition.UInt8("size"));
            var field = g.Add(new Mdf4ChannelDefinition("message", Mdf4DataType.ByteArray, 64)
            {
                ChannelType = Mdf4ChannelType.MaximumLength,
                LengthChannel = size,
            });
            var stamp = new DateTime(2026, 1, 2, 12, 13, 14);
            writer.AddChannelGroup(g).BeginRecord(0).Set(date, stamp).Set(time, stamp).Set(field, new byte[] { 8, 2 }).Commit();
        }
        using (var writer = Mdf4Writer.Create(Path.Join(directory, "overview.mf4")))
        {
            var g = new Mdf4ChannelGroupDefinition("analog");
            g.AddTime();
            var c = g.Add(Mdf4ChannelDefinition.Float64("signal"));
            var group = writer.AddChannelGroup(g);
            group.BeginRecord(0).Set(c, 2).Commit();
            group.BeginRecord(0.5).Set(c, 6).Commit();
            writer.AddSampleReduction(group, 1);
        }
    }

    private static void WriteInterleaved(string path, byte[] firstPayload)
    {
        using var writer = Mdf4Writer.Create(path, new Mdf4WriterOptions { Version = Mdf4Version.V410 });
        var a = new Mdf4ChannelGroupDefinition("a");
        a.AddTime();
        var payload = a.Add(new Mdf4ChannelDefinition("payload", Mdf4DataType.ByteArray, 64)
        {
            ChannelType = Mdf4ChannelType.VariableLength,
            UseVlsdGroup = true,
        });
        var ga = writer.AddChannelGroup(a);
        var b = new Mdf4ChannelGroupDefinition("b") { ShareDataGroupWith = ga };
        b.AddTime();
        var speed = b.Add(Mdf4ChannelDefinition.UInt16("speed"));
        var gb = writer.AddChannelGroup(b);
        ga.BeginRecord(1).Set(payload, firstPayload).Commit();
        gb.BeginRecord(1.25).Set(speed, 300).Commit();
        ga.BeginRecord(2).Set(payload, new byte[] { 9, 8 }).Commit();
    }

    internal static void Verify(string directory)
    {
        using var file = Mdf4File.Open(Path.Join(directory, "reference-matrix.mf4"));
        var channel = file.FindChannel("table")!;
        var matrix = (Array)channel.ReadValues().Single()!;
        if (!channel.ChannelArray!.Dimensions.SequenceEqual(new[] { 2, 3 }) || !Equals(matrix.GetValue(1, 2), 6d))
            throw new InvalidDataException("asammdf array shape or value differs.");
    }
}
