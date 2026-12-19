using System;
using System.Collections.Generic;
using System.Linq;

namespace Mdf4Net.BusLogging;

/// <summary>ASAM bus event structures supported in addition to CAN data frames.</summary>
public enum Mdf4BusEventType
{
    /// <summary>CAN_RemoteFrame.</summary>
    CanRemoteFrame,
    /// <summary>CAN_ErrorFrame.</summary>
    CanErrorFrame,
    /// <summary>CAN_OverloadFrame.</summary>
    CanOverloadFrame,
    /// <summary>LIN_Frame.</summary>
    LinFrame,
    /// <summary>LIN_ChecksumError.</summary>
    LinChecksumError,
    /// <summary>LIN_ReceiveError.</summary>
    LinReceiveError,
    /// <summary>LIN_TransmissionError.</summary>
    LinTransmissionError,
    /// <summary>LIN_SyncError.</summary>
    LinSyncError,
    /// <summary>LIN_WakeUp.</summary>
    LinWakeUp,
    /// <summary>LIN_Spike.</summary>
    LinSpike,
    /// <summary>LIN_LongDom.</summary>
    LinLongDom,
    /// <summary>ETH_Frame.</summary>
    EthernetFrame,
    /// <summary>ETH_ChecksumError.</summary>
    EthernetChecksumError,
    /// <summary>ETH_LengthError.</summary>
    EthernetLengthError,
    /// <summary>ETH_ReceiveError.</summary>
    EthernetReceiveError,
    /// <summary>FLX_Frame.</summary>
    FlexRayFrame,
    /// <summary>FLX_Pdu.</summary>
    FlexRayPdu,
    /// <summary>FLX_FrameHeader.</summary>
    FlexRayFrameHeader,
    /// <summary>FLX_NullFrame.</summary>
    FlexRayNullFrame,
    /// <summary>FLX_ErrorFrame.</summary>
    FlexRayErrorFrame,
    /// <summary>FLX_Symbol.</summary>
    FlexRaySymbol,
    /// <summary>MOST_Message.</summary>
    MostMessage,
    /// <summary>MOST_Packet.</summary>
    MostPacket,
    /// <summary>MOST_EthernetPacket.</summary>
    MostEthernetPacket,
    /// <summary>MOST_SignalState.</summary>
    MostSignalState,
    /// <summary>MOST_MaxPosInfo.</summary>
    MostMaxPosInfo,
    /// <summary>MOST_BoundDesc.</summary>
    MostBoundDesc,
    /// <summary>MOST_AllocTable.</summary>
    MostAllocTable,
    /// <summary>MOST_SysLockState.</summary>
    MostSysLockState,
    /// <summary>MOST_ShutdownFlag.</summary>
    MostShutdownFlag,
}

/// <summary>One bus event. Fields retain the raw structure members, including vendor-specific fields.</summary>
public sealed class Mdf4BusEvent
{
    internal Mdf4BusEvent(Mdf4BusEventType type, double timestamp, IReadOnlyDictionary<string, object?> fields, byte[] payload)
    {
        Type = type;
        Timestamp = timestamp;
        Fields = fields;
        Data = payload;
    }
    /// <summary>Bus and event kind.</summary>
    public Mdf4BusEventType Type { get; }
    /// <summary>Time in seconds.</summary>
    public double Timestamp { get; }
    /// <summary>Stored members indexed by short name, such as ID or Checksum.</summary>
    public IReadOnlyDictionary<string, object?> Fields { get; }
    /// <summary>Payload cropped to the recorded byte count.</summary>
    public ReadOnlyMemory<byte> Data { get; }
}

/// <summary>Readers and writers for bus events other than CAN data frames.</summary>
public static class BusEvents
{
    private static readonly Dictionary<string, (Mdf4BusType Bus, Mdf4BusEventType Type)> Structures = new(StringComparer.Ordinal)
    {
        ["CAN_RemoteFrame"] = (Mdf4BusType.Can, Mdf4BusEventType.CanRemoteFrame),
        ["CAN_ErrorFrame"] = (Mdf4BusType.Can, Mdf4BusEventType.CanErrorFrame),
        ["CAN_OverloadFrame"] = (Mdf4BusType.Can, Mdf4BusEventType.CanOverloadFrame),
        ["LIN_Frame"] = (Mdf4BusType.Lin, Mdf4BusEventType.LinFrame),
        ["LIN_ChecksumError"] = (Mdf4BusType.Lin, Mdf4BusEventType.LinChecksumError),
        ["LIN_ReceiveError"] = (Mdf4BusType.Lin, Mdf4BusEventType.LinReceiveError),
        ["LIN_TransmissionError"] = (Mdf4BusType.Lin, Mdf4BusEventType.LinTransmissionError),
        ["LIN_SyncError"] = (Mdf4BusType.Lin, Mdf4BusEventType.LinSyncError),
        ["LIN_WakeUp"] = (Mdf4BusType.Lin, Mdf4BusEventType.LinWakeUp),
        ["LIN_Spike"] = (Mdf4BusType.Lin, Mdf4BusEventType.LinSpike),
        ["LIN_LongDom"] = (Mdf4BusType.Lin, Mdf4BusEventType.LinLongDom),
        ["ETH_Frame"] = (Mdf4BusType.Ethernet, Mdf4BusEventType.EthernetFrame),
        ["ETH_ChecksumError"] = (Mdf4BusType.Ethernet, Mdf4BusEventType.EthernetChecksumError),
        ["ETH_LengthError"] = (Mdf4BusType.Ethernet, Mdf4BusEventType.EthernetLengthError),
        ["ETH_ReceiveError"] = (Mdf4BusType.Ethernet, Mdf4BusEventType.EthernetReceiveError),
        ["FLX_Frame"] = (Mdf4BusType.FlexRay, Mdf4BusEventType.FlexRayFrame),
        ["FLX_Pdu"] = (Mdf4BusType.FlexRay, Mdf4BusEventType.FlexRayPdu),
        ["FLX_FrameHeader"] = (Mdf4BusType.FlexRay, Mdf4BusEventType.FlexRayFrameHeader),
        ["FLX_NullFrame"] = (Mdf4BusType.FlexRay, Mdf4BusEventType.FlexRayNullFrame),
        ["FLX_ErrorFrame"] = (Mdf4BusType.FlexRay, Mdf4BusEventType.FlexRayErrorFrame),
        ["FLX_Symbol"] = (Mdf4BusType.FlexRay, Mdf4BusEventType.FlexRaySymbol),
        ["MOST_Message"] = (Mdf4BusType.Most, Mdf4BusEventType.MostMessage),
        ["MOST_Packet"] = (Mdf4BusType.Most, Mdf4BusEventType.MostPacket),
        ["MOST_EthernetPacket"] = (Mdf4BusType.Most, Mdf4BusEventType.MostEthernetPacket),
        ["MOST_SignalState"] = (Mdf4BusType.Most, Mdf4BusEventType.MostSignalState),
        ["MOST_MaxPosInfo"] = (Mdf4BusType.Most, Mdf4BusEventType.MostMaxPosInfo),
        ["MOST_BoundDesc"] = (Mdf4BusType.Most, Mdf4BusEventType.MostBoundDesc),
        ["MOST_AllocTable"] = (Mdf4BusType.Most, Mdf4BusEventType.MostAllocTable),
        ["MOST_SysLockState"] = (Mdf4BusType.Most, Mdf4BusEventType.MostSysLockState),
        ["MOST_ShutdownFlag"] = (Mdf4BusType.Most, Mdf4BusEventType.MostShutdownFlag),
    };

    private static readonly Dictionary<Mdf4BusEventType, (string Name, Mdf4BusType Bus)> EventTypes =
        Structures.ToDictionary(s => s.Value.Type, s => (s.Key, s.Value.Bus));

    /// <summary>Registers a CAN, LIN or Ethernet bus-event group.</summary>
    public static Mdf4BusEventWriter AddBusEventGroup(this Mdf4Writer writer, Mdf4BusEventType type, int ethernetCapacity = 1500)
    {
        if (writer == null) throw new ArgumentNullException(nameof(writer));
        if (ethernetCapacity is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(ethernetCapacity));
        if (!EventTypes.TryGetValue(type, out var item)) throw new ArgumentOutOfRangeException(nameof(type));
        if (item.Bus is Mdf4BusType.FlexRay or Mdf4BusType.Most)
            throw new NotSupportedException("FlexRay and MOST events support reading only.");
        return new Mdf4BusEventWriter(writer, type, item.Bus, item.Name, ethernetCapacity);
    }

    /// <summary>Enumerates additional bus events in group order.</summary>
    public static IEnumerable<Mdf4BusEvent> ReadBusEvents(this Mdf4File file)
        => file.ChannelGroups.SelectMany(ReadBusEvents);

    /// <summary>Reads recognized CAN, LIN, Ethernet, FlexRay and MOST structures in record order.</summary>
    public static IEnumerable<Mdf4BusEvent> ReadBusEvents(this Mdf4ChannelGroup group)
    {
        if ((group.Flags & Mdf4ChannelGroupFlags.BusEvent) == 0) yield break;
        for (int frameIndex = 0; frameIndex < group.Channels.Count; frameIndex++)
        {
            var frame = group.Channels[frameIndex];
            if (!Structures.TryGetValue(frame.Name, out var item)) continue;
            if (group.Source is { BusType: not Mdf4BusType.None } source && source.BusType != item.Bus)
                throw Mdf4FormatException.At(group.Offset, "Bus source conflicts with the event structure");
            var master = group.MasterChannel;
            master?.EnsureUsableAsMaster();
            var invalid = new List<bool>();
            double[]? remote = group.RemoteMasterGroup?.ReadTimestamps(invalid);
            if (master == null && remote == null)
                throw Mdf4FormatException.At(group.Offset, "Bus events require timestamps");
            frame.ValidateLayout();
            foreach (var member in frame.Children) member.ValidateLayout();
            long i = -1;
            foreach (var record in group.DataGroup.EnumerateRecords(group))
            {
                i++;
                if (remote != null && i >= remote.Length) throw group.RecordCountMismatch(i + 1, remote.Length);
                if (frame.IsInvalid(record.AsSpan()) || (master?.IsInvalid(record.AsSpan()) ?? invalid[(int)i])) continue;
                double time;
                if (master != null)
                {
                    double raw = master.DecodeRawNumber(record.AsSpan(), i);
                    time = master.Conversion?.ConvertToDouble(raw, master.IsInteger) ?? raw;
                }
                else time = remote![i];
                var values = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var member in frame.Children)
                {
                    string key = member.Name.Substring(member.Name.LastIndexOf('.') + 1);
                    if (values.ContainsKey(key)) throw Mdf4FormatException.At(member.Offset, "Duplicate bus field");
                    values[key] = member.IsInvalid(record.AsSpan()) ? null : member.DecodeRaw(record.AsSpan(), i);
                }
                var data = ReadPayload(frame, values, "DataBytes", "DataLength")
                    ?? ReadPayload(frame, values, "FillDataBytes", "FillDataLength")
                    ?? ReadPayload(frame, values, "TableData", "TableLength")
                    ?? Array.Empty<byte>();
                yield return new Mdf4BusEvent(item.Type, time, values, data);
            }
            if (remote != null && i + 1 != remote.Length) throw group.RecordCountMismatch(i + 1, remote.Length);
        }
    }

    private static byte[]? ReadPayload(Mdf4Channel frame, Dictionary<string, object?> values, string key, string length)
    {
        if (!values.TryGetValue(key, out var bytes) || bytes == null) return null;
        if (bytes is not byte[] data)
            throw Mdf4FormatException.At(frame.Offset, "Expected a byte-array payload");
        if (!values.TryGetValue(length, out var size) || size == null) return data;
        if (size is not ulong count || count > (ulong)data.Length)
            throw Mdf4FormatException.At(frame.Offset, "Invalid bus payload length");
        return (int)count == data.Length ? data : data.AsSpan(0, (int)count).ToArray();
    }
}

/// <summary>Writes a single type of bus event with named raw fields.</summary>
public sealed class Mdf4BusEventWriter
{
    private readonly Dictionary<string, Mdf4ChannelDefinition> _members = new(StringComparer.Ordinal);
    private readonly Mdf4ChannelGroupWriter _group;

    internal Mdf4BusEventWriter(Mdf4Writer writer, Mdf4BusEventType type, Mdf4BusType bus, string name, int capacity)
    {
        void Field(string key, int bits, bool bytes = false)
        {
            _members.Add(key, new Mdf4ChannelDefinition(name + "." + key, bytes ? Mdf4DataType.ByteArray : Mdf4DataType.UnsignedIntegerLe, bits)
            {
                Flags = Mdf4ChannelFlags.BusEvent,
            });
        }
        Field("BusChannel", 8);
        switch (bus)
        {
            case Mdf4BusType.Can:
                Field("Dir", 1);
                if (type != Mdf4BusEventType.CanOverloadFrame)
                {
                    Field("ID", 29);
                    Field("IDE", 1);
                    Field("DLC", 4);
                    Field("DataLength", 8);
                    Field("SRR", 1);
                    Field("WakeUp", 1);
                    Field("SingleWire", 1);
                    Field("R0", 1);
                    Field("R1", 1);
                    Field("FrameDuration", 32);
                    Field("CRC", 32);
                }
                if (type == Mdf4BusEventType.CanErrorFrame)
                {
                    Field("ErrorType", 8);
                    Field("BitPosition", 16);
                    Field("EDL", 1);
                    Field("BRS", 1);
                    Field("ESI", 1);
                    Field("DataBytes", 64 * 8, true);
                }
                break;
            case Mdf4BusType.Lin:
                Field("SOF", 64);
                Field("Baudrate", 32);
                if (type == Mdf4BusEventType.LinLongDom)
                {
                    Field("Length", 32);
                    Field("Type", 2);
                }
                if (type is Mdf4BusEventType.LinWakeUp or Mdf4BusEventType.LinSpike or Mdf4BusEventType.LinLongDom) break;
                Field("BreakLength", 32);
                Field("BreakDelimiterLength", 32);
                if (type == Mdf4BusEventType.LinSyncError) break;
                Field("ID", 6);
                Field("ChecksumModel", 2);
                if (type is Mdf4BusEventType.LinReceiveError or Mdf4BusEventType.LinTransmissionError)
                    Field("SpecifiedDataByteCount", 4);
                if (type == Mdf4BusEventType.LinTransmissionError) break;
                if (type != Mdf4BusEventType.LinReceiveError)
                {
                    Field("Dir", 1);
                    Field("Checksum", 8);
                }
                Field("ResponseBaudrate", 32);
                Field("ReceivedDataByteCount", 4);
                Field("DataLength", 4);
                Field("DataBytes", 64, true);
                break;
            case Mdf4BusType.Ethernet:
                Field("Source", 48, true);
                Field("Destination", 48, true);
                Field("EtherType", 16);
                Field("ReceivedDataByteCount", 16);
                Field("DataLength", 16);
                Field("Dir", 1);
                Field("PadByteCount", 16);
                if (type == Mdf4BusEventType.EthernetChecksumError)
                {
                    Field("ExpectedCRC", 32);
                    Field("ReceivedCRC", 32);
                }
                else Field("CRC", 32);
                if (type == Mdf4BusEventType.EthernetReceiveError) Field("ErrorType", 8);
                Field("DataBytes", 8 * capacity, true);
                break;
        }
        var group = new Mdf4ChannelGroupDefinition(name)
        {
            Flags = Mdf4ChannelGroupFlags.BusEvent | Mdf4ChannelGroupFlags.PlainBusEvent,
            PathSeparator = '.',
            Source = new Mdf4SourceDefinition(name.Split('_')[0], Mdf4SourceType.Bus, bus),
        };
        group.AddTime();
        group.Add(new Mdf4ChannelDefinition(name, Mdf4DataType.ByteArray, 8)
        {
            Members = _members.Values.ToArray(),
            Flags = Mdf4ChannelFlags.BusEvent,
        });
        _group = writer.AddChannelGroup(group);
    }

    /// <summary>Writes a timestamp, optional payload and additional raw fields. Length is computed from the payload.</summary>
    /// <param name="timestamp">Time in seconds.</param>
    /// <param name="fields">Named unsigned fields, for example ID, DLC, Checksum or EtherType.</param>
    /// <param name="data">The captured bytes, without padding.</param>
    /// <param name="busChannel">Network number.</param>
    /// <param name="source">Ethernet source address, six bytes when specified.</param>
    /// <param name="destination">Ethernet destination address, six bytes when specified.</param>
    public void Write(double timestamp, IReadOnlyDictionary<string, ulong>? fields = null, ReadOnlySpan<byte> data = default,
        byte busChannel = 1, ReadOnlySpan<byte> source = default, ReadOnlySpan<byte> destination = default)
    {
        var builder = _group.BeginRecord(timestamp).Set(_members["BusChannel"], busChannel);
        void SetBytes(string key, ReadOnlySpan<byte> value, int? required = null)
        {
            if (value.IsEmpty) return;
            if (!_members.TryGetValue(key, out var field) || (required != null && value.Length != required))
                throw new ArgumentException("Unexpected or invalid " + key);
            builder.Set(field, value);
        }
        SetBytes("DataBytes", data);
        SetBytes("Source", source, 6);
        SetBytes("Destination", destination, 6);
        if (_members.TryGetValue("DataLength", out var length)) builder.Set(length, data.Length);
        if (_members.TryGetValue("ReceivedDataByteCount", out var count)) builder.Set(count, data.Length);
        if (fields != null)
        {
            foreach (var pair in fields)
            {
                if (pair.Key is "BusChannel" or "DataLength" || !_members.TryGetValue(pair.Key, out var member) || !member.IsInteger)
                    throw new ArgumentException("Unknown or reserved field " + pair.Key, nameof(fields));
                builder.Set(member, pair.Value);
            }
        }
        builder.Commit();
    }
}
