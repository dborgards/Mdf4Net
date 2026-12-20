using System;
using System.Collections.Generic;
using System.IO;
using MdfLibrary;

namespace Mdf4Net.Comparison;

internal static class Exchange
{
    internal static IEnumerable<string> WriteFiles()
    {
        // MdfLibrary.Managed appends to an existing file. Always give both writers a fresh directory.
        string directory = Directory.CreateTempSubdirectory("Mdf4Net-comparison-").FullName;
        try
        {
            foreach (string layout in new[] { "managed", "managed-zlib", "plain", "invalid-bit", "transposed", "columns", "columns-transposed" })
            {
                string path = Path.Join(directory, layout + ".mf4");
                if (layout is "managed" or "managed-zlib")
                    WriteManaged(path, layout == "managed-zlib");
                else
                    WriteNet(path, layout is "columns" or "columns-transposed",
                        layout is "transposed" or "columns-transposed", layout == "invalid-bit");
                yield return path;
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void WriteNet(string path, bool columns, bool transpose, bool invalidation)
    {
        using var writer = Mdf4Writer.Create(path, new Mdf4WriterOptions
        {
            Version = columns ? Mdf4Version.V420 : Mdf4Version.V410,
            Compression = transpose ? Mdf4Compression.TransposedDeflate : Mdf4Compression.None
        });
        var clock = new Mdf4ChannelGroupDefinition("Clock") { UseColumnStorage = columns };
        clock.AddTime();
        var time = columns ? writer.AddChannelGroup(clock) : null;
        var definition = columns
            ? new Mdf4ChannelGroupDefinition("Counter") { UseColumnStorage = true, RemoteMaster = time }
            : clock;
        var count = definition.Add(new Mdf4ChannelDefinition("Count", Mdf4DataType.UnsignedIntegerLe, 32)
        {
            CanBeInvalid = invalidation
        });
        var group = writer.AddChannelGroup(definition);
        for (int i = 1; i <= 3; i++)
        {
            time?.BeginRecord(0.25 * i).Commit();
            var record = columns ? group.BeginRecord() : group.BeginRecord(0.25 * i);
            record.Set(count, (long)i).Commit();
        }
    }

    private static void WriteManaged(string path, bool compress)
    {
        const ulong Start = 1_700_000_000_000_000_000;
        var writer = new MdfWriter(MdfWriterType.Mdf4Basic);
        try
        {
            if (!writer.Init(path)) throw new InvalidDataException(path);
            writer.CompressData = compress;
            var group = writer.CreateDataGroup().ChannelGroups[0];
            group.Name = "Counter";
            var time = group.CreateChannel();
            time.Name = "t";
            time.Type = ChannelType.Master;
            time.Sync = ChannelSyncType.Time;
            time.DataType = ChannelDataType.FloatLe;
            time.BitCount = 64;
            time.Unit = "s";
            var count = group.CreateChannel();
            count.Name = "Count";
            count.DataType = ChannelDataType.UnsignedIntegerLe;
            count.BitCount = 32;
            if (!writer.InitMeasurement()) throw new InvalidDataException(path);
            writer.StartMeasurement(Start);
            for (ulong i = 1; i <= 3; i++)
            {
                count.SetChannelValue(i);
                writer.SaveSample(group, Start + 250_000_000 * i);
            }
            if (!writer.FinalizeMeasurement()) throw new InvalidDataException(path);
        }
        finally
        {
            writer.Dispose();
        }
    }
}
