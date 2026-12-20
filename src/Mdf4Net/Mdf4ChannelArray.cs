using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Mdf4Net.Internal;

namespace Mdf4Net;

/// <summary>How the elements of a channel array are stored.</summary>
public enum Mdf4ArrayStorage : byte
{
    /// <summary>Components in one record.</summary>
    Channel,
    /// <summary>Separate record identifiers in one data group.</summary>
    ChannelGroup,
    /// <summary>Separate data streams.</summary>
    DataGroup,
}

/// <summary>Fixed-size row-major array of numeric samples, optionally with one axis per dimension.</summary>
public sealed class Mdf4ArrayDefinition
{
    /// <summary>Copies the shape and optional raw axis coordinates.</summary>
    public Mdf4ArrayDefinition(int[] dimensions, params double[][] axes)
    {
        if (dimensions is null || dimensions.Length is 0 or > 32 || dimensions.Any(d => d < 1))
            throw new ArgumentException("Expected 1 to 32 positive dimensions.", nameof(dimensions));
        if (axes is null || (axes.Length != 0 && (axes.Length != dimensions.Length || axes.Where((a, i) => a?.Length != dimensions[i]).Any())))
            throw new ArgumentException("Provide one matching axis per dimension.", nameof(axes));
        Dimensions = Array.AsReadOnly((int[])dimensions.Clone());
        Axes = Array.AsReadOnly(axes.Select(a => (IReadOnlyList<double>)Array.AsReadOnly((double[])a.Clone())).ToArray());
        Count = 1;
        foreach (int d in dimensions)
        {
            if (Count > int.MaxValue / d) throw new ArgumentOutOfRangeException(nameof(dimensions));
            Count *= d;
        }
    }
    /// <summary>Length along each dimension.</summary>
    public IReadOnlyList<int> Dimensions { get; }
    /// <summary>Optional fixed coordinates.</summary>
    public IReadOnlyList<IReadOnlyList<double>> Axes { get; }
    internal int Count { get; }

    internal PendingBlock Build(MetadataBuilder meta, int width)
    {
        var data = new byte[checked(16 + 8 * (Dimensions.Count + Axes.Sum(a => a.Count)))];
        data[0] = Axes.Count == 0 ? (byte)0 : (byte)2;
        data[4] = Axes.Count == 0 ? (byte)0 : (byte)0x30;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2), (ushort)Dimensions.Count);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), width);
        int p = 16;
        foreach (var size in Dimensions)
        {
            BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(p), size);
            p += 8;
        }
        foreach (var axis in Axes)
            foreach (double x in axis)
            {
                BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(p), BitConverter.DoubleToInt64Bits(x));
                p += 8;
            }
        return meta.Add("##CA", new object?[1 + Axes.Count], data);
    }
}

/// <summary>Shape, storage and optional axis metadata from a CA block.</summary>
public sealed class Mdf4ChannelArray
{
    internal static async ValueTask<Mdf4ChannelArray> ReadAsync(ReadMode mode, BlockReader reader, RawBlock block, Dictionary<long, Mdf4Channel> channels)
    {
        var array = new Mdf4ChannelArray(reader, block, channels, out var links);
        var conversions = new Mdf4Conversion?[links.Length];
        for (int i = 0; i < links.Length; i++)
        {
            conversions[i] = await Mdf4Conversion.ReadAsync(mode, reader, links[i], 0).ConfigureAwait(false);
        }
        array.AxisConversions = Array.AsReadOnly(conversions);
        return array;
    }

    private Mdf4ChannelArray(BlockReader reader, RawBlock block, Dictionary<long, Mdf4Channel> channels, out long[] axisLinks)
    {
        Type = block.U8(0);
        Storage = (Mdf4ArrayStorage)block.U8(1);
        Flags = block.U32(4);
        ByteOffsetBase = unchecked((int)block.U32(8));
        InvalidationBitBase = block.U32(12);
        int rank = block.U16(2);
        if (rank == 0 || block.Links.Length == 0 || Storage > Mdf4ArrayStorage.DataGroup)
            throw Mdf4FormatException.At(block.Offset, "Invalid CA header");
        if (rank > 32) throw new NotSupportedException("Array rank exceeds 32.");
        if (block.Link(0) != 0) throw new NotSupportedException("Nested CA compositions are not supported.");
        int pos = 16, link = 1;
        var shape = new int[rank];
        Count = 1;
        for (int i = 0; i < rank; i++, pos += 8)
        {
            ulong size = block.U64(pos);
            if (size == 0 || size > (ulong)(reader.Options.MaxRecordSize / Count))
                throw Mdf4FormatException.At(block.Offset, "Invalid or oversized CA dimensions");
            Count *= shape[i] = (int)size;
        }
        Dimensions = Array.AsReadOnly(shape);
        long Next()
        {
            if (link >= block.Links.Length) throw Mdf4FormatException.At(block.Offset, "Truncated CA links");
            return block.Link(link++);
        }
        Mdf4Channel? Channel()
        {
            long dg = Next(), cg = Next(), cn = Next();
            return dg == 0 && cg == 0 && cn == 0 ? null : Mdf4File.ResolveChannel(channels, dg, cg, cn, block.Offset);
        }
        var data = new List<long>();
        if (Storage == Mdf4ArrayStorage.DataGroup)
            for (int i = 0; i < Count; i++) data.Add(Next());
        DataLinks = data.AsReadOnly();
        if ((Flags & 1) != 0) DynamicSizes = Array.AsReadOnly(shape.Select(_ => Channel()).ToArray());
        if ((Flags & 2) != 0) Inputs = Array.AsReadOnly(shape.Select(_ => Channel()).ToArray());
        if ((Flags & 4) != 0) Output = Channel();
        if ((Flags & 8) != 0) Comparison = Channel();
        axisLinks = Array.Empty<long>();
        if ((Flags & 16) != 0)
        {
            axisLinks = shape.Select(_ => Next()).ToArray();
            if ((Flags & 32) == 0) AxisChannels = Array.AsReadOnly(shape.Select(_ => Channel()).ToArray());
        }
        var axes = new List<IReadOnlyList<double>>();
        if ((Flags & 32) != 0)
        {
            foreach (int size in shape)
            {
                if (size > (block.Data.Length - pos) / 8) throw Mdf4FormatException.At(block.Offset, "Truncated CA axis");
                var axis = new double[size];
                for (int j = 0; j < size; j++, pos += 8) axis[j] = block.F64(pos);
                axes.Add(Array.AsReadOnly(axis));
            }
        }
        FixedAxes = axes.AsReadOnly();
        var counts = new List<ulong>();
        if (Storage != Mdf4ArrayStorage.Channel)
            for (int j = 0; j < Count; j++, pos += 8) counts.Add(block.U64(pos));
        CycleCounts = counts.AsReadOnly();
    }

    internal int Count { get; }
    /// <summary>CA type code, e.g. 2 for lookup.</summary>
    public byte Type { get; }
    /// <summary>Storage template.</summary>
    public Mdf4ArrayStorage Storage { get; }
    /// <summary>CA flags.</summary>
    public uint Flags { get; }
    /// <summary>Signed component stride in bytes.</summary>
    public int ByteOffsetBase { get; }
    /// <summary>Stride in the invalidation field.</summary>
    public uint InvalidationBitBase { get; }
    /// <summary>Maximum shape.</summary>
    public IReadOnlyList<int> Dimensions { get; }
    /// <summary>Raw fixed axis coordinates.</summary>
    public IReadOnlyList<IReadOnlyList<double>> FixedAxes { get; }
    /// <summary>Per-axis conversion, null for identity.</summary>
    public IReadOnlyList<Mdf4Conversion?> AxisConversions { get; private set; } = Array.Empty<Mdf4Conversion?>();
    /// <summary>Axis channels in dimension order.</summary>
    public IReadOnlyList<Mdf4Channel?> AxisChannels { get; } = Array.Empty<Mdf4Channel?>();
    /// <summary>Size signals in dimension order.</summary>
    public IReadOnlyList<Mdf4Channel?> DynamicSizes { get; } = Array.Empty<Mdf4Channel?>();
    /// <summary>Input quantities.</summary>
    public IReadOnlyList<Mdf4Channel?> Inputs { get; } = Array.Empty<Mdf4Channel?>();
    /// <summary>Output quantity.</summary>
    public Mdf4Channel? Output { get; }
    /// <summary>Comparison quantity.</summary>
    public Mdf4Channel? Comparison { get; }
    /// <summary>Per-component data links for a DG template.</summary>
    public IReadOnlyList<long> DataLinks { get; }
    /// <summary>Sample counts for fragmented storage.</summary>
    public IReadOnlyList<ulong> CycleCounts { get; }
}

/// <summary>One array component sample and its synchronization value.</summary>
/// <param name="Timestamp">Physical master value, or ordinal if no master is present.</param>
/// <param name="Value">Physical component value. Invalid values are null.</param>
public readonly record struct Mdf4ArraySample(double Timestamp, object? Value);

public sealed partial class Mdf4Channel
{
    /// <summary>Reads one array element, respecting its own stream and master for fragmented arrays.</summary>
    public IEnumerable<Mdf4ArraySample> ReadArrayElement(params int[] indices)
    {
        var array = ChannelArray ?? throw new InvalidOperationException("The channel has no array composition.");
        if (indices == null || indices.Length != array.Dimensions.Count) throw new ArgumentException("Expected one index per dimension.", nameof(indices));
        int element = 0;
        var coordinates = (int[])indices.Clone();
        for (int i = 0; i < coordinates.Length; i++)
        {
            int d = (array.Flags & 64) == 0 ? i : coordinates.Length - 1 - i;
            if ((uint)coordinates[d] >= (uint)array.Dimensions[d]) throw new ArgumentOutOfRangeException(nameof(indices));
            element = element * array.Dimensions[d] + coordinates[d];
        }
        ValidateLayout();
        CheckConversionFits();
        if (array.Storage == Mdf4ArrayStorage.Channel) CheckArray(array);
        var master = ChannelGroup.MasterChannel;
        master?.EnsureUsableAsMaster();
        var remote = ChannelGroup.RemoteMasterGroup?.ReadTimestamps();
        int stream = array.Storage == Mdf4ArrayStorage.Channel ? 0 : element;
        long index = -1;
        foreach (var record in ChannelGroup.DataGroup.EnumerateRecords(ChannelGroup, element: stream))
        {
            index++;
            double timestamp = index;
            if (master != null)
            {
                double raw = master.DecodeRawNumber(record.AsSpan(), index);
                timestamp = master.IsInvalid(record.AsSpan()) ? double.NaN : master.Conversion?.ConvertToDouble(raw, master.IsInteger) ?? raw;
            }
            else if (remote != null)
                timestamp = index < remote.Length ? remote[index] : throw ChannelGroup.RecordCountMismatch(index + 1, remote.Length);
            object? value = array.Storage == Mdf4ArrayStorage.Channel
                ? DecodeElement(array, record.AsSpan(), index, true, element)
                : IsInvalid(record.AsSpan()) ? null : DecodePhysical(record.AsSpan(), index, false, null);
            yield return new Mdf4ArraySample(timestamp, value);
        }
        if (remote != null && remote.Length != index + 1) throw ChannelGroup.RecordCountMismatch(index + 1, remote.Length);
    }

    internal long ArrayLink { get; private set; }
    /// <summary>Channel array metadata. ReadValues returns one multidimensional Array per compact sample.</summary>
    public Mdf4ChannelArray? ChannelArray { get; internal set; }

    private void CheckArray(Mdf4ChannelArray array)
    {
        // Both callers select a compact CN template and validate its field width first.
        if (ChannelType != Mdf4ChannelType.FixedLength)
            throw new NotSupportedException("Only fixed CN templates have one array per record.");
        long stride = Math.Abs((long)array.ByteOffsetBase);
        long size = (BitOffset + (long)BitCount + 7) / 8;
        long last = (array.Count - 1L) * stride;
        if ((array.Count > 1 && stride < size) || ByteOffset + last + size > ChannelGroup.DataBytes)
            throw Mdf4FormatException.At(Offset, "CA components exceed data bytes or overlap");
        bool bits = (Flags & Mdf4ChannelFlags.InvalidationBitValid) != 0;
        if (bits && InvalidationBitPosition + (array.Count - 1L) * array.InvalidationBitBase >= 8L * ChannelGroup.InvalidationBytes)
            throw Mdf4FormatException.At(Offset, "CA invalidation bits exceed record");
    }

    private object? DecodeElement(Mdf4ChannelArray array, ReadOnlySpan<byte> record, long index, bool physical, int element)
    {
        long bit = InvalidationBitPosition + (long)element * array.InvalidationBitBase;
        if ((Flags & Mdf4ChannelFlags.AllValuesInvalid) != 0 ||
            ((Flags & Mdf4ChannelFlags.InvalidationBitValid) != 0 &&
            (record[(int)(ChannelGroup.DataBytes + bit / 8)] & (1 << (int)(bit % 8))) != 0)) return null;
        long stride = Math.Abs((long)array.ByteOffsetBase);
        int shift = (int)((array.ByteOffsetBase < 0 ? array.Count - 1 - element : element) * stride);
        var component = record.Slice(shift);
        return physical ? DecodePhysical(component, index, false, null) : DecodeRaw(component, index);
    }

    private Array DecodeArray(Mdf4ChannelArray array, ReadOnlySpan<byte> record, long index, bool physical)
    {
        CheckArray(array);
        var result = Array.CreateInstance(typeof(object), array.Dimensions.ToArray());
        var indices = new int[array.Dimensions.Count];
        for (int i = 0; i < array.Count; i++)
        {
            int k = i;
            for (int j = 0; j < indices.Length; j++)
            {
                int dim = (array.Flags & 64) != 0 ? j : indices.Length - 1 - j;
                indices[dim] = k % array.Dimensions[dim];
                k /= array.Dimensions[dim];
            }
            result.SetValue(DecodeElement(array, record, index, physical, i), indices);
        }
        return result;
    }
}
