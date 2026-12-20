using System;
using System.IO;
using System.Linq;
using Mdf4Net;
using Mdf4Net.BusLogging;
using MdfLibrary;

namespace Mdf4Net.ManagedInterop;

internal static class Program
{
    private static readonly int[] Lengths = [0, 1, 2, 3, 4, 5, 6, 7, 8, 12, 16, 20, 24, 32, 48, 64];
    private const uint Identifier = 0x18DAF110;
    private const CanFrameFlags Flags = CanFrameFlags.Extended | CanFrameFlags.FlexibleDataRate | CanFrameFlags.BitRateSwitch;

    private static void Main(string[] args)
    {
        string directory = args.Length == 1 ? args[0] : "artifacts/managed-interop";
        Directory.CreateDirectory(directory);
        // MdfLibrary.Managed reopens an existing measurement instead of truncating it.
        string run = Guid.NewGuid().ToString("N");
        string managed = Path.Join(directory, $"{run}-managed.mf4");
        string net = Path.Join(directory, $"{run}-mdf4net.mf4");
        WriteManaged(managed);
        ReadNet(managed);
        Console.WriteLine($"MdfLibrary.Managed → Mdf4Net passed for all {Lengths.Length} CAN FD payload lengths.");
        WriteNet(net);
        ReadManaged(net);
        Console.WriteLine($"Mdf4Net → MdfLibrary.Managed passed for all {Lengths.Length} CAN FD payload lengths.");
    }

    private static byte[] Payload(int dlc) => Enumerable.Range(dlc, Lengths[dlc]).Select(n => (byte)n).ToArray();

    private static void Check(bool success, string detail)
    {
        if (!success) throw new InvalidDataException(detail);
    }

    private static void WriteManaged(string path)
    {
        const ulong Start = 1_700_000_000_000_000_000;
        var writer = new MdfWriter(MdfWriterType.MdfBusLogger);
        try
        {
            Check(writer.Init(path), "Cannot create managed recording");
            writer.BusType = MdfBusType.CAN;
            writer.MaxLength = 64;
            Check(writer.CreateBusLogConfiguration(), "Cannot configure CAN logging");
            var group = writer.Header.LastDataGroup.ChannelGroups.Single(c => c.Name == "CAN_DataFrame");
            Check(writer.InitMeasurement(), "Cannot initialize measurement");
            writer.StartMeasurement(Start);
            for (int dlc = 0; dlc < Lengths.Length; dlc++)
            {
                var message = new CanMessage
                {
                    TypeOfMessage = CanMessageType.Can_DataFrame,
                    BusChannel = 1,
                    MessageId = Identifier,
                    ExtendedId = true,
                    Edl = true,
                    Brs = true,
                    DataBytes = Payload(dlc),
                };
                try
                {
                    Check(message.Dlc == dlc && message.DataLength == Lengths[dlc], $"Unexpected input for DLC {dlc}");
                    writer.SaveCanMessage(group, Start + (ulong)(dlc + 1) * 250_000_000, message);
                }
                finally
                {
                    message.Dispose();
                }
            }

            Check(writer.FinalizeMeasurement(), "Cannot finalize measurement");
        }
        finally
        {
            writer.Dispose();
        }
    }

    private static void ReadNet(string path)
    {
        using var file = Mdf4File.Open(path);
        var frames = file.ReadCanDataFrames();
        Check(frames.Count == Lengths.Length, $"Mdf4Net read {frames.Count} frames");
        // This layout stores the DLC in DataLength and converts it to a byte count via CC.
        var length = file.ChannelGroups.Single(g => g.IsCanDataFrameGroup()).FindChannel("CAN_DataFrame.DataLength")!;
        var raw = length.ReadRawValues();
        var codes = length.ReadRawValues<byte>();
        var physical = length.ReadDoubles();
        Check(codes.Length == Lengths.Length, "Typed DLC sample count");
        for (int dlc = 0; dlc < Lengths.Length; dlc++)
        {
            var frame = frames[dlc];
            // A byte count must be an exact integer, including for an empty payload.
            Check(raw[dlc] is ulong code && code == (ulong)dlc && codes[dlc] == dlc && physical[dlc].Equals((double)Lengths[dlc]),
                $"Converted DataLength for DLC {dlc}");
            Check(frame.Dlc == dlc && frame.Data.Span.SequenceEqual(Payload(dlc)), $"Mdf4Net payload for DLC {dlc}");
            Check(frame.Id == Identifier && frame.Flags == Flags && frame.BusChannel == 1
                && Math.Abs(frame.Timestamp - (dlc + 1) * 0.25) < 1e-10, $"Mdf4Net frame metadata for DLC {dlc}");
        }
    }

    private static void WriteNet(string path)
    {
        using var writer = Mdf4Writer.Create(path);
        var group = writer.AddCanDataFrameGroup();
        for (int dlc = 0; dlc < Lengths.Length; dlc++)
            group.Write((dlc + 1) * 0.25, Identifier, Payload(dlc), Flags);
    }

    private static void ReadManaged(string path)
    {
        var reader = new MdfReader(path);
        try
        {
            Check(reader.ReadEverythingButData(), "Cannot read Mdf4Net metadata");
            var dataGroup = reader[0];
            Check(reader.ReadData(dataGroup), "Cannot read Mdf4Net data");
            var group = dataGroup.ChannelGroups.Single(g => g.Name == "CAN_DataFrame");
            Check(group.NofSamples == (ulong)Lengths.Length, $"MdfLibrary.Managed read {group.NofSamples} frames");
            var observers = MdfLibrary.MdfLibrary.CreateChannelObserverForChannelGroup(dataGroup, group);
            try
            {
                var fields = observers.Where(o => o != null).ToDictionary(o => o.Name.Split('.').Last());
                var master = observers.Single(o => o != null && o.IsMaster());
                for (int dlc = 0; dlc < Lengths.Length; dlc++)
                {
                    ulong Raw(string name)
                    {
                        ulong value = 0;
                        Check(fields[name].GetChannelValueAsUnsigned((ulong)dlc, ref value), $"Cannot read {name} for DLC {dlc}");
                        return value;
                    }

                    byte[] bytes = [];
                    double time = 0;
                    Check(Raw("ID") == Identifier && Raw("IDE") == 1 && Raw("EDL") == 1 && Raw("BRS") == 1 && Raw("BusChannel") == 1
                        && master.GetEngValueAsFloat((ulong)dlc, ref time) && Math.Abs(time - (dlc + 1) * 0.25) < 1e-10,
                        $"MdfLibrary.Managed frame metadata for DLC {dlc}");
                    // Mdf4Net writes a fixed-width field. Only DataLength bytes belong to the frame.
                    Check(Raw("DLC") == (ulong)dlc && Raw("DataLength") == (ulong)Lengths[dlc]
                        && fields["DataBytes"].GetChannelValueAsArray((ulong)dlc, ref bytes)
                        && bytes.Take(Lengths[dlc]).SequenceEqual(Payload(dlc)), $"MdfLibrary.Managed payload for DLC {dlc}");
                }
            }
            finally
            {
                foreach (var observer in observers) observer?.Dispose();
            }
        }
        finally
        {
            reader.Dispose();
        }
    }
}
