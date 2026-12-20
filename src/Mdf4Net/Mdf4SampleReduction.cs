using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Mdf4Net.Internal;

namespace Mdf4Net;

/// <summary>One interval in raw units. For a matching master these are interval start and raster extremes.</summary>
/// <param name="Mean">Arithmetic mean or interval start.</param>
/// <param name="Minimum">Minimum or smallest positive raster.</param>
/// <param name="Maximum">Maximum or largest positive raster.</param>
/// <param name="IsInvalid">True when no usable statistic is present.</param>
public readonly record struct Mdf4ReducedSample(double Mean, double Minimum, double Maximum, bool IsInvalid);

/// <summary>Precomputed sample statistics for a fixed interval.</summary>
public sealed class Mdf4SampleReduction
{
    private readonly Mdf4ChannelGroup _group;
    internal long Offset { get; }
    internal long DataLink { get; }

    private Mdf4SampleReduction(Mdf4ChannelGroup group, RawBlock block)
    {
        _group = group;
        Offset = block.Offset;
        DataLink = block.Link(1);
        CycleCount = block.U64(0);
        Interval = block.F64(8);
        SyncType = (Mdf4SyncType)block.U8(16);
        Flags = block.U8(17);
        if (block.Links.Length < 2 || Interval <= 0 || double.IsNaN(Interval) || double.IsInfinity(Interval) ||
            group.IsVariableLengthSignalData || group.DataBytes == 0 || 3L * group.DataBytes + group.InvalidationBytes > int.MaxValue)
            throw Mdf4FormatException.At(Offset, "Invalid sample reduction layout or interval");
    }

    /// <summary>Declared interval count.</summary>
    public ulong CycleCount { get; }
    /// <summary>Interval in the synchronization domain.</summary>
    public double Interval { get; }
    /// <summary>Synchronization domain.</summary>
    public Mdf4SyncType SyncType { get; }
    /// <summary>Raw SR flags.</summary>
    public byte Flags { get; }
    /// <summary>True when the triplet is followed by invalidation bytes.</summary>
    public bool HasInvalidation => (Flags & 1) != 0;
    /// <summary>Whether invalid samples dominate an interval.</summary>
    public bool Dominant => (Flags & 2) != 0;

    internal static async ValueTask<IReadOnlyList<Mdf4SampleReduction>> ReadChainAsync(ReadMode mode, Mdf4ChannelGroup group, long link, HashSet<long> visited)
    {
        var levels = new List<Mdf4SampleReduction>();
        while (link != 0)
        {
            BlockReader.Visit(visited, link, "SR");
            var block = await group.DataGroup.File.Reader.ReadBlockAsync(mode, link, "##SR").ConfigureAwait(false);
            levels.Add(new Mdf4SampleReduction(group, block));
            link = block.Link(0);
        }
        return levels.AsReadOnly();
    }

    /// <summary>Streams raw mean, minimum and maximum without reading the full measurement.</summary>
    public IEnumerable<Mdf4ReducedSample> Read(Mdf4Channel channel)
    {
        if (channel == null || channel.ChannelGroup != _group || !channel.IsNumeric ||
            channel.ChannelType is not (Mdf4ChannelType.FixedLength or Mdf4ChannelType.Master))
            throw new ArgumentException("Expected a stored numeric scalar of this group.", nameof(channel));
        channel.ValidateLayout();
        int width = (int)_group.DataBytes;
        foreach (var bytes in Records())
        {
            bool invalid = (channel.Flags & Mdf4ChannelFlags.AllValuesInvalid) != 0 ||
                (HasInvalidation && channel.IsInvalid(bytes.AsSpan(2 * width)));
            yield return invalid ? new Mdf4ReducedSample(double.NaN, double.NaN, double.NaN, true)
                : new Mdf4ReducedSample(channel.DecodeRawNumber(bytes.AsSpan(), 0),
                    channel.DecodeRawNumber(bytes.AsSpan(width), 0), channel.DecodeRawNumber(bytes.AsSpan(2 * width), 0), false);
        }
    }

    internal IEnumerable<ArraySegment<byte>> Records()
    {
        var file = _group.DataGroup.File;
        file.ThrowIfDisposed();
        ulong count = 0;
        if (DataLink != 0 && file.Reader.ReadHeader(DataLink).Id == "##LD")
        {
            foreach (var record in ColumnData.CreateAsync(default, _group, this).Completed().ReadAsync(default, 0, long.MaxValue).Synchronous())
            {
                count++;
                yield return record;
            }
        }
        else if (DataLink != 0)
        {
            int size = 3 * (int)_group.DataBytes + (HasInvalidation ? (int)_group.InvalidationBytes : 0);
            using var stream = new ChunkStream(DataChain.Enumerate(file.Reader, DataLink, "##RD"));
            var record = new byte[size];
            while (stream.TryRead(record, 0, size))
            {
                count++;
                yield return new ArraySegment<byte>(record);
            }
            if (stream.Truncated) throw Mdf4FormatException.At(Offset, "Truncated reduction record");
        }
        if (file.IsFinalized && count != CycleCount)
            throw Mdf4FormatException.At(Offset, "SR cycle count disagrees with reduction data");
    }
}

public sealed partial class Mdf4Writer
{
    /// <summary>
    /// Finishes a group and appends a raw reduction level. Requires a readable stream and an
    /// unconverted time master. Multiple levels may be added after the last sample.
    /// </summary>
    /// <param name="group">The completed group.</param>
    /// <param name="interval">Interval in seconds.</param>
    /// <param name="dominant">Invalidate an interval if any input is invalid, instead of only when all are invalid.</param>
    public void AddSampleReduction(Mdf4ChannelGroupWriter group, double interval, bool dominant = false)
    {
        ThrowIfCompleted();
        if (!_groups.Contains(group)) throw new ArgumentException("Unknown group.", nameof(group));
        if (interval <= 0 || double.IsNaN(interval) || double.IsInfinity(interval)) throw new ArgumentOutOfRangeException(nameof(interval));
        if (!_stream.CanRead || group.Master is not { SyncType: Mdf4SyncType.Time, Conversion: null } ||
            group.TopLevel.Any(l => l.Definition.ChannelArray != null || l.Members.Count > 0 || l.BitCount > 64 ||
                !(l.Definition.IsFloat || l.Definition.IsInteger)))
            throw new NotSupportedException("Reduction requires a readable stream, a raw time master and scalar numeric signals.");
        Flush();
        using var file = Mdf4File.Open(_stream, leaveOpen: true);
        var source = file.FindChannelGroup(group.GroupBlockOffset)!;
        var master = source.MasterChannel!;
        var channels = source.Channels;
        foreach (var channel in channels) channel.ValidateLayout();
        var stats = new ReductionAccumulator[channels.Count];
        var fields = new byte[24];
        WriteDouble(fields, 8, interval);
        fields[16] = (byte)Mdf4SyncType.Time;
        fields[17] = group.InvalidationBytes == 0 ? (byte)0 : dominant ? (byte)3 : (byte)1;
        long sr = AppendBlock("##SR", new long[2], Array.Empty<byte>(), fields, fields.Length);
        int width = group.DataBytes;
        var bytes = new byte[checked(3 * width + group.InvalidationBytes)];
        var sink = new DataSink(this, "##RD", _options.Compression, _options.DataBlockSize, bytes.Length)
        {
            NextLinkPosition = LinkPosition(sr, 1),
        };
        long cycles = 0;
        double? previous = null;
        double start = 0;
        long bucket = 0;
        void Emit()
        {
            Array.Clear(bytes, 0, bytes.Length);
            for (int j = 0; j < channels.Count; j++)
            {
                var layout = group.TopLevel[j];
                var stat = stats[j];
                bool axis = channels[j] == master;
                if (!axis && (stat.Count == 0 || (dominant && stat.SawInvalid)))
                {
                    if (layout.InvalidationBit >= 0)
                        bytes[3 * width + layout.InvalidationBit / 8] |= (byte)(1 << (layout.InvalidationBit % 8));
                    continue;
                }
                WriteStatistic(bytes, layout, 0, axis ? start : stat.Mean);
                WriteStatistic(bytes, layout, width, stat.Minimum);
                WriteStatistic(bytes, layout, 2 * width, stat.Maximum);
            }
            sink.Append(bytes);
            cycles++;
            Array.Clear(stats, 0, stats.Length);
        }

        void Accumulate(ReadOnlySpan<byte> span)
        {
            double time = ReadStatistic(master, span);
            if (master.IsInvalid(span) || double.IsNaN(time) || double.IsInfinity(time) || time < previous)
                throw new InvalidOperationException("Sample reduction requires valid nondecreasing timestamps.");
            // Compare interval indices, not elapsed times. A decimal timestamp such as
            // 0.3 divided by 0.1 can land one rounding step below its boundary.
            double quotient = time / interval;
            if (Math.Abs(quotient) >= 9007199254740992d)
                throw new ArgumentOutOfRangeException(nameof(interval), "The interval is too small for this timestamp.");
            double nearest = Math.Round(quotient);
            long current = (long)(Math.Abs(quotient - nearest) <= Math.Min(0.25, Math.Abs(quotient) * 2.22e-16)
                ? nearest : Math.Floor(quotient));
            if (!previous.HasValue || current != bucket)
            {
                if (previous.HasValue) Emit();
                bucket = current;
                start = bucket * interval;
                if (double.IsInfinity(start)) throw new ArgumentOutOfRangeException(nameof(interval));
            }
            for (int j = 0; j < channels.Count; j++)
            {
                var channel = channels[j];
                if (channel == master)
                {
                    if (previous.HasValue && time > previous.Value) stats[j].Add(time - previous.Value);
                }
                else if (channel.IsInvalid(span)) stats[j].SawInvalid = true;
                else stats[j].Add(ReadStatistic(channel, span));
            }
            previous = time;
        }

        foreach (var record in source.DataGroup.EnumerateRecords(source))
            Accumulate(record.AsSpan());
        if (previous.HasValue) Emit();
        sink.FlushBlock();
        WriteNumber(LinkPosition(sr, 2), cycles, 8);
        PublishLink(group.Reduced ? group.NextReductionLink : LinkPosition(group.GroupBlockOffset, 4), sr);
        group.NextReductionLink = LinkPosition(sr, 0);
        group.Reduced = true;
    }

    private static double ReadStatistic(Mdf4Channel channel, ReadOnlySpan<byte> record)
    {
        double value = channel.DecodeRawNumber(record, 0);
        if (channel.IsInteger && Math.Abs(value) >= 9007199254740992d)
            throw new NotSupportedException("Reduction requires integer samples within the exact range of a double.");
        return value;
    }

    private struct ReductionAccumulator
    {
        internal double Mean, Minimum, Maximum;
        internal long Count;
        internal bool SawInvalid;

        internal void Add(double value)
        {
            Minimum = Count == 0 ? value : Math.Min(Minimum, value);
            Maximum = Count == 0 ? value : Math.Max(Maximum, value);
            Count++;
            double delta = value - Mean;
            Mean = double.IsInfinity(delta)
                ? Mean * ((Count - 1d) / Count) + value / Count
                : Mean + delta / Count;
        }
    }

    private static void WriteStatistic(byte[] bytes, ChannelLayout layout, int baseOffset, double value)
    {
        int position = baseOffset + layout.ByteOffset;
        if (layout.Definition.IsFloat) BitField.WriteFloat(bytes, position, layout.BitCount, layout.Definition.IsBigEndian, value);
        else
        {
            double rounded = Math.Round(value);
            bool signed = layout.Definition.IsSigned;
            double limit = Math.Pow(2, signed ? layout.BitCount - 1 : layout.BitCount);
            if (rounded >= limit || rounded < (signed ? -limit : 0))
                throw new NotSupportedException("Reduction statistic exceeds the integer channel width.");
            ulong raw = rounded < 0 ? unchecked((ulong)(long)rounded) : (ulong)rounded;
            BitField.WriteUnsigned(bytes, position, layout.BitOffset, layout.BitCount, layout.Definition.IsBigEndian, raw);
        }
    }
}
