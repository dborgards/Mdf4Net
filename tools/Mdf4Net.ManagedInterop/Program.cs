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
    private static readonly byte[] ClassicPayload = [0x11, 0x22, 0x33];
    private const uint ClassicId = 0x123;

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
        Console.WriteLine($"MdfLibrary.Managed → Mdf4Net passed for classic CAN and all {Lengths.Length} CAN FD payload lengths.");
        WriteNet(net);
        ReadManaged(net);
        Console.WriteLine($"Mdf4Net → MdfLibrary.Managed passed for classic CAN and all {Lengths.Length} CAN FD payload lengths.");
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
            for (int index = 0; index <= Lengths.Length; index++)
            {
                bool classic = index == Lengths.Length;
                byte[] data = classic ? ClassicPayload : Payload(index);
                var message = new CanMessage
                {
                    TypeOfMessage = CanMessageType.Can_DataFrame,
                    BusChannel = 1,
                    MessageId = classic ? ClassicId : Identifier,
                    ExtendedId = !classic,
                    Edl = !classic,
                    Brs = !classic,
                    DataBytes = data,
                };
                try
                {
                    Check(message.Dlc == (classic ? data.Length : index) && message.DataLength == data.Length, $"Unexpected input at {index}");
                    writer.SaveCanMessage(group, Start + (ulong)(index + 1) * 250_000_000, message);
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
        Check(frames.Count == Lengths.Length + 1, $"Mdf4Net read {frames.Count} frames");
        // This layout stores the DLC in DataLength and converts it to a byte count via CC.
        var length = file.ChannelGroups.Single(g => g.IsCanDataFrameGroup()).FindChannel("CAN_DataFrame.DataLength")!;
        var raw = length.ReadRawValues();
        var codes = length.ReadRawValues<byte>();
        var physical = length.ReadDoubles();
        Check(codes.Length == frames.Count, "Typed DLC sample count");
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
        var classic = frames[^1];
        Check(classic.Id == ClassicId && classic.Flags == CanFrameFlags.None && classic.BusChannel == 1
            && classic.Dlc == ClassicPayload.Length && classic.Data.Span.SequenceEqual(ClassicPayload)
            && Math.Abs(classic.Timestamp - frames.Count * 0.25) < 1e-10, "Mdf4Net classic CAN frame after CAN FD");
    }

    private static void WriteNet(string path)
    {
        using var writer = Mdf4Writer.Create(path);
        var group = writer.AddCanDataFrameGroup();
        for (int dlc = 0; dlc < Lengths.Length; dlc++)
            group.Write((dlc + 1) * 0.25, Identifier, Payload(dlc), Flags);
        group.Write((Lengths.Length + 1) * 0.25, ClassicId, ClassicPayload);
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
            Check(group.NofSamples == (ulong)Lengths.Length + 1, $"MdfLibrary.Managed read {group.NofSamples} frames");
            var observers = MdfLibrary.MdfLibrary.CreateChannelObserverForChannelGroup(dataGroup, group);
            try
            {
                var fields = observers.Where(o => o != null).ToDictionary(o => o.Name.Split('.').Last());
                var master = observers.Single(o => o != null && o.IsMaster());
                for (int index = 0; index <= Lengths.Length; index++)
                {
                    bool classic = index == Lengths.Length;
                    byte[] expected = classic ? ClassicPayload : Payload(index);
                    ulong flag = classic ? 0UL : 1UL;
                    ulong Raw(string name)
                    {
                        ulong value = 0;
                        Check(fields[name].GetChannelValueAsUnsigned((ulong)index, ref value), $"Cannot read {name} at {index}");
                        return value;
                    }

                    byte[] bytes = [];
                    double time = 0;
                    Check(Raw("ID") == (classic ? ClassicId : Identifier) && Raw("IDE") == flag && Raw("EDL") == flag
                        && Raw("BRS") == flag && Raw("BusChannel") == 1
                        && master.GetEngValueAsFloat((ulong)index, ref time) && Math.Abs(time - (index + 1) * 0.25) < 1e-10,
                        $"MdfLibrary.Managed frame metadata at {index}");
                    // Mdf4Net writes a fixed-width field. Only DataLength bytes belong to the frame.
                    Check(Raw("DLC") == (ulong)(classic ? ClassicPayload.Length : index) && Raw("DataLength") == (ulong)expected.Length
                        && fields["DataBytes"].GetChannelValueAsArray((ulong)index, ref bytes)
                        && bytes.Take(expected.Length).SequenceEqual(expected), $"MdfLibrary.Managed payload at {index}");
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
