using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mdf4Net.Internal;

namespace Mdf4Net;

/// <summary>A channel (CN block): one signal of a channel group.</summary>
public sealed partial class Mdf4Channel
{
    private static readonly Encoding Latin1 = Encoding.GetEncoding("ISO-8859-1");

    private readonly List<Mdf4Channel> _children = new();
    private readonly long _dataLink;
    private Mdf4ChannelGroup? _signalDataGroup;
    private Mdf4Channel? _lengthChannel;
    private byte[]? _signalData;
    private volatile bool _layoutValid;

    private Mdf4Channel(Mdf4ChannelGroup group, Mdf4Channel? parent, RawBlock block)
    {
        ChannelGroup = group;
        Parent = parent;
        Offset = block.Offset;

        ChannelType = (Mdf4ChannelType)block.U8(0);
        SyncType = (Mdf4SyncType)block.U8(1);
        DataType = (Mdf4DataType)block.U8(2);
        BitOffset = block.U8(3);
        ByteOffset = block.U32(4);
        BitCount = block.U32(8);
        Flags = (Mdf4ChannelFlags)block.U32(12);
        if ((Flags & Mdf4ChannelFlags.DefaultX) != 0)
        {
            int link = 8 + block.U16(22);
            if (block.Links.Length < link + 3)
            {
                throw Mdf4FormatException.At(Offset, "Missing default X triple");
            }
            DefaultXLinks = (block.Link(link), block.Link(link + 1), block.Link(link + 2));
        }
        InvalidationBitPosition = block.U32(16);
        Precision = (Flags & Mdf4ChannelFlags.PrecisionValid) != 0 ? block.U8(20) : null;
        if ((Flags & Mdf4ChannelFlags.ValueRangeValid) != 0 && block.HasData(24, 16))
        {
            MinimumValue = block.F64(24);
            MaximumValue = block.F64(32);
        }

        _dataLink = block.Link(5);
    }

    internal static async ValueTask<Mdf4Channel> ReadAsync(ReadMode mode, Mdf4ChannelGroup group, Mdf4Channel? parent, RawBlock block, HashSet<long> visited, int depth)
    {
        var result = new Mdf4Channel(group, parent, block);
        await result.LoadAsync(mode, block, visited, depth).ConfigureAwait(false);
        return result;
    }

    private async ValueTask LoadAsync(ReadMode mode, RawBlock block, HashSet<long> visited, int depth)
    {
        BlockReader reader = ChannelGroup.DataGroup.File.Reader;
        Name = await TextBlocks.ReadTextAsync(mode, reader, block.Link(2)).ConfigureAwait(false) ?? string.Empty;
        Source = await Mdf4SourceInformation.ReadAsync(mode, reader, block.Link(3)).ConfigureAwait(false);
        Conversion = await Mdf4Conversion.ReadAsync(mode, reader, block.Link(4), 0).ConfigureAwait(false);
        Unit = await TextBlocks.ReadTextAsync(mode, reader, block.Link(6)).ConfigureAwait(false) ?? Conversion?.Unit;
        var comment = await TextBlocks.ReadAsync(mode, reader, block.Link(7)).ConfigureAwait(false);
        Comment = comment.Text;
        Metadata = comment.Metadata as Mdf4ChannelComment;

        long composition = block.Link(1);
        if (composition != 0)
        {
            if (depth >= reader.Options.MaxNestingDepth)
            {
                throw Mdf4FormatException.At(block.Offset, "Channel compositions are nested deeper than MaxNestingDepth");
            }

            BlockHeader header = await reader.ReadHeaderAsync(mode, composition).ConfigureAwait(false);
            if (header.Id == "##CA")
            {
                IsArray = true;
                ArrayLink = composition;
            }
            else
            {
                for (long cn = composition; cn != 0;)
                {
                    BlockReader.Visit(visited, cn, "CN");
                    RawBlock child = await reader.ReadBlockAsync(mode, cn, "##CN").ConfigureAwait(false);
                    _children.Add(await ReadAsync(mode, ChannelGroup, this, child, visited, depth + 1).ConfigureAwait(false));
                    cn = child.Link(0);
                }
            }
        }
    }

    /// <summary>The channel group this channel belongs to.</summary>
    public Mdf4ChannelGroup ChannelGroup { get; }

    /// <summary>The enclosing structure channel, for a composition member.</summary>
    public Mdf4Channel? Parent { get; }

    /// <summary>File offset of the CN block.</summary>
    public long Offset { get; }

    /// <summary>The channel name.</summary>
    public string Name { get; private set; } = string.Empty;

    /// <summary>The channel comment.</summary>
    public string? Comment { get; private set; }
    /// <summary>Structured comment, if the file carries a recognized MD block.</summary>
    public Mdf4ChannelComment? Metadata { get; internal set; }

    /// <summary>The physical unit: the channel's own, or else the conversion's.</summary>
    public string? Unit { get; private set; }

    /// <summary>The kind of channel.</summary>
    public Mdf4ChannelType ChannelType { get; }

    /// <summary>What a master channel measures.</summary>
    public Mdf4SyncType SyncType { get; }

    /// <summary>The raw value encoding.</summary>
    public Mdf4DataType DataType { get; }

    /// <summary>Byte offset of the value in the record (after the record id).</summary>
    public uint ByteOffset { get; }

    /// <summary>Bit offset of the value within its first byte (0..7).</summary>
    public byte BitOffset { get; }

    /// <summary>Number of bits of the raw value.</summary>
    public uint BitCount { get; }

    /// <summary>The channel flags.</summary>
    public Mdf4ChannelFlags Flags { get; }

    /// <summary>Position of the invalidation bit, valid if <see cref="Mdf4ChannelFlags.InvalidationBitValid"/> is set.</summary>
    public uint InvalidationBitPosition { get; }

    /// <summary>Decimal places for display, if declared.</summary>
    public byte? Precision { get; }

    /// <summary>The lower end of the value range, if declared.</summary>
    public double? MinimumValue { get; }

    /// <summary>The upper end of the value range, if declared.</summary>
    public double? MaximumValue { get; }

    /// <summary>The conversion from raw to physical values, if any.</summary>
    public Mdf4Conversion? Conversion { get; private set; }

    /// <summary>The source of this channel, if any.</summary>
    public Mdf4SourceInformation? Source { get; private set; }

    /// <summary>The members of a structure (composition), in file order.</summary>
    public IReadOnlyList<Mdf4Channel> Children => _children;

    /// <summary>True for a channel array (CA composition).</summary>
    public bool IsArray { get; private set; }

    internal (long Dg, long Cg, long Cn)? DefaultXLinks { get; }

    /// <summary>Default plot axis. Its group and data group complete the CN reference triple.</summary>
    public Mdf4Channel? DefaultX { get; internal set; }

    /// <summary>True if the raw value is a number (integer or float).</summary>
    public bool IsNumeric => !IsArray && IsNumericElement;

    private bool IsNumericElement => ChannelType is Mdf4ChannelType.VirtualMaster or Mdf4ChannelType.VirtualData
        || DataType <= Mdf4DataType.FloatBe;

    /// <summary>
    /// Reads every sample as a physical number. Invalid samples are <see cref="double.NaN"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The channel is not numeric, or its conversion produces texts.</exception>
    /// <exception cref="NotSupportedException">The conversion type is not supported.</exception>
    public double[] ReadDoubles() => ReadDoubles(invalid: null);

    /// <summary>Reads up to <paramref name="count"/> physical numbers starting at a zero-based record.</summary>
    public double[] ReadDoubles(long start, int count)
    {
        return ReadDoublesCoreAsync(default, start, count).Completed();
    }

    /// <summary>Asynchronously reads up to <paramref name="count"/> physical numeric values, starting at a zero-based record.</summary>
    /// <remarks>Invalid samples are returned as NaN. Cancellation discards the partial result.</remarks>
    public Task<double[]> ReadDoublesAsync(long start, int count, CancellationToken cancellationToken = default)
        => ReadDoublesCoreAsync(new ReadMode(cancellationToken), start, count).AsTask();

    internal async ValueTask<double[]> ReadDoublesCoreAsync(ReadMode mode, long start, int count)
    {
        mode.Token.ThrowIfCancellationRequested();
        Mdf4ChannelGroup.CheckRange(start, count);
        ValidateNumericRead();
        // A caller can request int.MaxValue records near EOF. Grow only as data arrives,
        // and return the buffer directly when the window was filled.
        double[] result = Array.Empty<double>();
        int used = 0;
        await foreach (var batch in ChannelGroup.DataGroup.EnumerateRangeAsync(mode, ChannelGroup, start, count).ConfigureAwait(false))
        {
            EnsureWindowCapacity(ref result, used + batch.Count, count);

            for (int i = 0; i < batch.Count; i++)
            {
                mode.Token.ThrowIfCancellationRequested();
                result[used] = ReadNumber(batch[i], start + used).Value;
                used++;
            }
        }

        Array.Resize(ref result, used);
        return result;
    }

    private static void EnsureWindowCapacity<T>(ref T[] buffer, int required, int count)
    {
        if (required > buffer.Length)
        {
            int capacity = (int)Math.Min(count, Math.Max(required, Math.Max(4, 2L * buffer.Length)));
            Array.Resize(ref buffer, capacity);
        }
    }

    /// <summary>Enumerates physical numbers forward without retaining previously returned samples.</summary>
    public IEnumerable<Mdf4Sample> EnumerateDoubles() => ReadNumbers(ChannelGroup.DataGroup.EnumerateRecords(ChannelGroup), 0);

    /// <summary>
    /// <see cref="ReadDoubles()"/>, also recording per sample whether it is invalid, which a NaN
    /// alone does not tell from a valid sample whose value is NaN.
    /// </summary>
    internal double[] ReadDoubles(List<bool>? invalid)
    {
        var result = new List<double>();
        foreach (Mdf4Sample sample in EnumerateDoubles())
        {
            invalid?.Add(sample.IsInvalid);
            result.Add(sample.Value);
        }

        return result.ToArray();
    }

    private IEnumerable<Mdf4Sample> ReadNumbers(IEnumerable<ArraySegment<byte>> records, long index)
    {
        ValidateNumericRead();
        foreach (ArraySegment<byte> record in records)
        {
            yield return ReadNumber(record, index++);
        }
    }

    internal void ValidateNumericRead()
    {
        ValidateLayout();
        if (!IsNumeric)
        {
            throw new InvalidOperationException($"Channel '{Name}' holds {DataType} values; read it with ReadValues().");
        }

        if (Conversion is { IsSupported: false })
        {
            throw new NotSupportedException($"Channel '{Name}' uses a {Conversion.Type} conversion, which is not supported.");
        }

        if (Conversion is { ProducesText: true })
        {
            throw new InvalidOperationException($"Channel '{Name}' converts to texts; read it with ReadValues().");
        }

        if (Conversion is { TakesText: true })
        {
            throw Mdf4FormatException.At(Offset, $"Channel '{Name}' is numeric but its conversion takes texts");
        }
    }

    internal Mdf4Sample ReadNumber(ArraySegment<byte> record, long index)
    {
        ReadOnlySpan<byte> span = record.AsSpan();
        if (IsInvalid(span))
        {
            return new Mdf4Sample(index, double.NaN, isInvalid: true);
        }

        double raw = DecodeRawNumber(span, index);
        return new Mdf4Sample(index, Conversion is null ? raw : Conversion.ConvertToDouble(raw, IsInteger), isInvalid: false);
    }

    /// <summary>
    /// Reads every sample as a physical value: a <see cref="double"/> for real numbers, a
    /// <see cref="Complex"/> for complex numbers, a <see cref="string"/> for texts and text
    /// conversions, a <see cref="byte"/> array for byte arrays, or a <see cref="DateTime"/> for
    /// CANopen date and time. Compact arrays return one shaped Array per record. Fragmented
    /// arrays expose the first component here. Use ReadArrayElement for other components.
    /// Invalid samples are null.
    /// </summary>
    public object?[] ReadValues() => Read(physical: true, ChannelGroup.DataGroup.EnumerateRecords(ChannelGroup), 0);

    /// <summary>Reads up to <paramref name="count"/> physical values starting at a zero-based record.</summary>
    public object?[] ReadValues(long start, int count)
    {
        Mdf4ChannelGroup.CheckRange(start, count);
        return Read(physical: true, ChannelGroup.DataGroup.EnumerateRange(ChannelGroup, start, count), start, indexedSignal: true);
    }

    /// <summary>
    /// Reads every sample without applying the conversion: <see cref="long"/> or
    /// <see cref="ulong"/> for integers, <see cref="double"/> for floats, otherwise as
    /// <see cref="ReadValues()"/>. Invalid samples are null.
    /// </summary>
    public object?[] ReadRawValues() => Read(physical: false, ChannelGroup.DataGroup.EnumerateRecords(ChannelGroup), 0);

    /// <summary>Reads up to <paramref name="count"/> raw values starting at a zero-based record.</summary>
    public object?[] ReadRawValues(long start, int count)
    {
        Mdf4ChannelGroup.CheckRange(start, count);
        return Read(physical: false, ChannelGroup.DataGroup.EnumerateRange(ChannelGroup, start, count), start, indexedSignal: true);
    }

    /// <summary>
    /// A master channel has to yield numbers: a non-numeric channel or a conversion to or from
    /// texts makes the file unusable, which is a format error, not a caller's mistake.
    /// </summary>
    internal void EnsureUsableAsMaster()
    {
        ValidateLayout();
        if (!IsNumeric)
        {
            throw Mdf4FormatException.At(Offset, $"Master channel '{Name}' holds {DataType} values");
        }

        if (Conversion is { ProducesText: true } or { TakesText: true })
        {
            throw Mdf4FormatException.At(Offset, $"Master channel '{Name}' has a {Conversion.Type} conversion, which does not yield numbers");
        }
    }

    internal bool IsInteger => DataType <= Mdf4DataType.SignedIntegerBe
        || ChannelType is Mdf4ChannelType.VirtualMaster or Mdf4ChannelType.VirtualData;

    internal bool IsInvalid(ReadOnlySpan<byte> record)
    {
        if ((Flags & Mdf4ChannelFlags.AllValuesInvalid) != 0)
        {
            return true;
        }

        if ((Flags & Mdf4ChannelFlags.InvalidationBitValid) == 0)
        {
            return false;
        }

        CheckInvalidationLayout();
        long byteIndex = ChannelGroup.DataBytes + (InvalidationBitPosition >> 3);
        if (byteIndex >= record.Length)
        {
            throw Mdf4FormatException.At(Offset, $"Invalidation bit of channel '{Name}' lies outside the record");
        }

        return ((record[(int)byteIndex] >> (int)(InvalidationBitPosition & 7)) & 1) != 0;
    }

    private object? DecodePhysical(ReadOnlySpan<byte> record, long index, bool indexedSignal, GroupedSignalReader? groupedSignal)
    {
        object? raw = DecodeRaw(record, index, indexedSignal, groupedSignal);
        if (Conversion is null || raw is null)
        {
            return raw switch
            {
                long l => (double)l,
                ulong u => (double)u,
                _ => raw,
            };
        }

        switch (raw)
        {
            case string text:
                return Conversion.Type is Mdf4ConversionType.TextToValue or Mdf4ConversionType.TextToText
                    ? Conversion.Convert(text)
                    : text;
            case long or ulong or double when Conversion.TakesText:
                throw Mdf4FormatException.At(Offset, $"Channel '{Name}' is numeric but its conversion takes texts");
            case long l:
                return l >= 0 ? Conversion.ConvertUnsigned((ulong)l) : Conversion.Convert(l, rawIsInteger: true);
            case ulong u:
                return Conversion.ConvertUnsigned(u);
            case double d:
                return Conversion.Convert(d, rawIsInteger: false);
            default:
                return raw;
        }
    }

    internal double DecodeRawNumber(ReadOnlySpan<byte> record, long index)
    {
        ValidateLayout();
        switch (ChannelType)
        {
            case Mdf4ChannelType.VirtualMaster:
            case Mdf4ChannelType.VirtualData:
                return index;
        }

        switch (DataType)
        {
            case Mdf4DataType.UnsignedIntegerLe:
            case Mdf4DataType.UnsignedIntegerBe:
                return ReadUnsigned(record);
            case Mdf4DataType.SignedIntegerLe:
            case Mdf4DataType.SignedIntegerBe:
                return ReadSigned(record);
            case Mdf4DataType.FloatLe:
            case Mdf4DataType.FloatBe:
                return ReadFloat(record);
            default:
                throw Mdf4FormatException.At(Offset, $"Channel '{Name}' holds {DataType} values where a number is required");
        }
    }

    private ulong ReadUnsigned(ReadOnlySpan<byte> record)
    {
        CheckInteger(record);
        return BitField.ReadUnsigned(record, (int)ByteOffset, BitOffset, (int)BitCount, DataType == Mdf4DataType.UnsignedIntegerBe);
    }

    private long ReadSigned(ReadOnlySpan<byte> record)
    {
        CheckInteger(record);
        return BitField.ReadSigned(record, (int)ByteOffset, BitOffset, (int)BitCount, DataType == Mdf4DataType.SignedIntegerBe);
    }

    private double ReadFloat(ReadOnlySpan<byte> record)
    {
        CheckFits(record, (int)(BitCount / 8));
        return BitField.ReadFloat(record, (int)ByteOffset, (int)BitCount, DataType == Mdf4DataType.FloatBe);
    }

    internal object? DecodeRaw(ReadOnlySpan<byte> record, long index)
        => DecodeRaw(record, index, indexedSignal: false, groupedSignal: null);

    private object? DecodeRaw(ReadOnlySpan<byte> record, long index, bool indexedSignal, GroupedSignalReader? groupedSignal)
    {
        ValidateLayout();
        switch (ChannelType)
        {
            case Mdf4ChannelType.VirtualMaster:
            case Mdf4ChannelType.VirtualData:
                return (ulong)index;
            case Mdf4ChannelType.VariableLength:
                return DecodeBytes(SignalDataAt(record, indexedSignal, groupedSignal));
            case Mdf4ChannelType.MaximumLength:
                return DecodeBytes(MaximumLengthBytes(record, index));
        }

        switch (DataType)
        {
            case Mdf4DataType.UnsignedIntegerLe:
            case Mdf4DataType.UnsignedIntegerBe:
                return ReadUnsigned(record);
            case Mdf4DataType.SignedIntegerLe:
            case Mdf4DataType.SignedIntegerBe:
                return ReadSigned(record);
            case Mdf4DataType.FloatLe:
            case Mdf4DataType.FloatBe:
                return ReadFloat(record);
            case Mdf4DataType.ComplexLe:
            case Mdf4DataType.ComplexBe:
                CheckFits(record, (int)(BitCount / 8));
                int componentBits = (int)BitCount / 2;
                bool bigEndian = DataType == Mdf4DataType.ComplexBe;
                return new Complex(
                    BitField.ReadFloat(record, (int)ByteOffset, componentBits, bigEndian),
                    BitField.ReadFloat(record, (int)ByteOffset + componentBits / 8, componentBits, bigEndian));
            default:
                return DecodeBytes(FieldBytes(record));
        }
    }

    internal async ValueTask ResolveDataLinkAsync(ReadMode mode)
    {
        if (_dataLink == 0)
        {
            if (ChannelType == Mdf4ChannelType.MaximumLength)
            {
                throw Mdf4FormatException.At(Offset, $"Maximum-length channel '{Name}' has no size channel");
            }

            return;
        }

        BlockReader reader = ChannelGroup.DataGroup.File.Reader;
        if (ChannelType == Mdf4ChannelType.VariableLength)
        {
            BlockHeader header = await reader.ReadHeaderAsync(mode, _dataLink).ConfigureAwait(false);
            if (header.Id == "##CG")
            {
                _signalDataGroup = ChannelGroup.DataGroup.FindByOffset(_dataLink)
                    ?? throw Mdf4FormatException.At(Offset, $"VLSD channel '{Name}' refers to a channel group of another data group");
                if (!_signalDataGroup.IsVariableLengthSignalData)
                {
                    throw Mdf4FormatException.At(Offset, $"VLSD channel '{Name}' refers to a channel group that is not a VLSD group");
                }
            }
            else if (header.Id is not ("##SD" or "##DZ" or "##DL" or "##HL"))
            {
                throw Mdf4FormatException.At(Offset, $"VLSD channel '{Name}' refers to a {header.Id} block, not to signal data");
            }
        }
        else if (ChannelType == Mdf4ChannelType.MaximumLength)
        {
            // The size of a maximum-length value is held by another integer channel of the same
            // record; a link that resolves to anything else must not read as "no size limit".
            _lengthChannel = ChannelGroup.ChannelAt(_dataLink);
            // A VLSD, maximum-length or virtual channel holds no size in the record.
            if (_lengthChannel is null || ReferenceEquals(_lengthChannel, this) || !_lengthChannel.IsInteger
                || _lengthChannel.ChannelType != Mdf4ChannelType.FixedLength)
            {
                throw Mdf4FormatException.At(Offset, $"Maximum-length channel '{Name}' does not refer to an integer size channel of its channel group");
            }
        }
    }

    private object?[] Read(bool physical, IEnumerable<ArraySegment<byte>> records, long index, bool indexedSignal = false)
    {
        // Before anything else: invalidation flags must not let a broken layout pass as a channel
        // of null samples.
        ValidateLayout();
        if (physical)
        {
            CheckConversionFits();
        }

        var result = new List<object?>();
        using GroupedSignalReader? groupedSignal = indexedSignal && _signalDataGroup is not null && _signalData is null
            ? new GroupedSignalReader(_signalDataGroup, Offset) : null;
        foreach (ArraySegment<byte> record in records)
        {
            ReadOnlySpan<byte> span = record.AsSpan();
            if (ChannelArray is { Storage: Mdf4ArrayStorage.Channel })
            {
                result.Add(DecodeArray(ChannelArray, span, index, physical));
            }
            else if (IsInvalid(span))
            {
                result.Add(null);
            }
            else
            {
                object? raw = physical ? DecodePhysical(span, index, indexedSignal, groupedSignal) : DecodeRaw(span, index, indexedSignal, groupedSignal);
                result.Add(raw);
            }

            index++;
        }

        return result.ToArray();
    }

    /// <summary>
    /// Whether the conversion can be applied to this channel at all, decided once before any
    /// sample so that it does not depend on which samples happen to be valid: numbers take the
    /// numeric conversions, strings the text-input ones (or the identity).
    /// </summary>
    private void CheckConversionFits()
    {
        if (Conversion is null)
        {
            return;
        }

        if (!Conversion.IsSupported)
        {
            throw new NotSupportedException($"Channel '{Name}' uses a {Conversion.Type} conversion, which is not supported.");
        }

        if (IsNumericElement && Conversion.TakesText)
        {
            throw Mdf4FormatException.At(Offset, $"Channel '{Name}' is numeric but its conversion takes texts");
        }

        bool isString = DataType is >= Mdf4DataType.StringLatin1 and <= Mdf4DataType.StringUtf16Be && !IsNumericElement;
        if (!IsNumericElement && !isString && Conversion.Type != Mdf4ConversionType.Identity)
        {
            throw Mdf4FormatException.At(Offset, $"Channel '{Name}' holds {DataType} values, which a {Conversion.Type} conversion cannot be applied to");
        }

        if (isString && Conversion.Type != Mdf4ConversionType.Identity && !Conversion.TakesText)
        {
            throw Mdf4FormatException.At(Offset, $"Channel '{Name}' holds {DataType} texts but has a {Conversion.Type} conversion, which takes numbers");
        }
    }

    private void CheckInteger(ReadOnlySpan<byte> record)
    {
        if (BitCount == 0 || BitCount > 64 || BitOffset > 7)
        {
            throw Mdf4FormatException.At(Offset, $"Integer channel '{Name}' has an invalid bit layout ({BitOffset}+{BitCount})");
        }

        CheckFits(record, BitField.ByteSpan(BitOffset, (int)BitCount));
    }

    private void CheckFits(ReadOnlySpan<byte> record, int bytes)
    {
        if (BitOffset != 0 && !IsInteger)
        {
            throw Mdf4FormatException.At(Offset, $"Channel '{Name}' declares a bit offset of {BitOffset}, which only integer channels may have");
        }

        if (BitOffset > 7 || bytes < 0 || ByteOffset > int.MaxValue || (long)ByteOffset + bytes > record.Length)
        {
            throw Mdf4FormatException.At(Offset, $"Channel '{Name}' lies outside its record ({ByteOffset}+{bytes} > {record.Length})");
        }

        if (DataType is Mdf4DataType.FloatLe or Mdf4DataType.FloatBe && BitCount is not (16 or 32 or 64))
        {
            throw Mdf4FormatException.At(Offset, $"Float channel '{Name}' has {BitCount} bits");
        }
    }

    /// <summary>
    /// A channel or data type this reader does not know (from a later MDF version or a broken
    /// file) is refused before a value is produced, rather than read as the nearest known kind.
    /// Listing such a channel is fine; reading it is not.
    /// </summary>
    private void ThrowIfUnknownType()
    {
        if (ChannelType > Mdf4ChannelType.VirtualData)
        {
            throw new NotSupportedException($"Channel '{Name}' has channel type {(byte)ChannelType}, which is not supported.");
        }

        if (DataType > Mdf4DataType.ComplexBe)
        {
            throw new NotSupportedException($"Channel '{Name}' has data type {(byte)DataType}, which is not supported.");
        }
    }

    /// <summary>
    /// Checks everything about the channel that does not depend on a record: its types, the bit
    /// layout of its value, the position of its invalidation bit, the sync type of a master and
    /// the size channel of a maximum-length value. Every read path calls it before it looks at a
    /// single record, so that no flag (all values invalid, an invalidation bit) can let a broken
    /// layout pass as a channel of missing values. Checked once per channel.
    /// </summary>
    internal void ValidateLayout()
    {
        if (_layoutValid)
        {
            return;
        }

        ThrowIfUnknownType();
        CheckInvalidationLayout();
        switch (ChannelType)
        {
            case Mdf4ChannelType.VirtualMaster:
            case Mdf4ChannelType.VirtualData:
                break;
            case Mdf4ChannelType.VariableLength:
                RequireByteValues();
                if (BitCount is 0 or > 64 || BitOffset != 0)
                {
                    throw Mdf4FormatException.At(Offset, $"VLSD channel '{Name}' has an invalid offset field ({BitOffset}+{BitCount})");
                }

                RequireWithinDataBytes(BitField.ByteSpan(0, (int)BitCount));
                break;
            case Mdf4ChannelType.MaximumLength:
                RequireByteValues();
                CheckValueLayout();
                if (_lengthChannel is not null)
                {
                    _lengthChannel.ValidateLayout();
                }

                break;
            default:
                CheckValueLayout();
                break;
        }

        if (ChannelType is Mdf4ChannelType.Master or Mdf4ChannelType.VirtualMaster or Mdf4ChannelType.Synchronization)
        {
            if (SyncType == Mdf4SyncType.None)
            {
                throw Mdf4FormatException.At(Offset, $"{ChannelType} channel '{Name}' declares no sync type");
            }

            if (SyncType > Mdf4SyncType.Index)
            {
                throw new NotSupportedException($"{ChannelType} channel '{Name}' has sync type {(byte)SyncType}, which is not supported.");
            }
        }

        _layoutValid = true;
    }

    private void RequireByteValues()
    {
        if (DataType < Mdf4DataType.StringLatin1)
        {
            throw Mdf4FormatException.At(Offset, $"{ChannelType} channel '{Name}' holds {DataType} values, which are not stored as variable-length data");
        }
    }

    /// <summary>The bit layout of a value stored in the record itself.</summary>
    private void CheckValueLayout()
    {
        if (BitOffset > 7 || (BitOffset != 0 && !IsInteger))
        {
            throw Mdf4FormatException.At(Offset, $"Channel '{Name}' declares a bit offset of {BitOffset}, which only integer channels may have");
        }

        bool valid = DataType switch
        {
            <= Mdf4DataType.SignedIntegerBe => BitCount is > 0 and <= 64,
            Mdf4DataType.FloatLe or Mdf4DataType.FloatBe => BitCount is 16 or 32 or 64,

            // Strings, byte arrays and the composite types are whole bytes; a bit count that is
            // not would silently drop its last bits.
            Mdf4DataType.CanOpenDate => BitCount == 56,
            Mdf4DataType.CanOpenTime => BitCount == 48,
            Mdf4DataType.ComplexLe or Mdf4DataType.ComplexBe => BitCount is 32 or 64 or 128,
            Mdf4DataType.StringUtf16Le or Mdf4DataType.StringUtf16Be => BitCount > 0 && BitCount % 16 == 0,
            _ => BitCount > 0 && BitCount % 8 == 0,
        };
        if (!valid)
        {
            throw Mdf4FormatException.At(Offset, $"Channel '{Name}' has {BitCount} bits, which is not a whole {DataType} field");
        }

        // In 64-bit arithmetic: a bit count of 2^31 or more must not wrap to a negative span.
        RequireWithinDataBytes(((long)BitOffset + BitCount + 7) / 8);
    }

    private void RequireWithinDataBytes(long bytes)
    {
        if ((long)ByteOffset + bytes > ChannelGroup.DataBytes)
        {
            throw Mdf4FormatException.At(Offset, $"Channel '{Name}' lies outside the data bytes of its record ({ByteOffset}+{bytes} > {ChannelGroup.DataBytes})");
        }
    }

    private void CheckInvalidationLayout()
    {
        if ((Flags & Mdf4ChannelFlags.InvalidationBitValid) == 0)
        {
            return;
        }

        if (ChannelGroup.InvalidationBytes == 0)
        {
            // The channel says its validity is in an invalidation bit the group does not have:
            // reading every value as valid would hide that the layout is broken.
            throw Mdf4FormatException.At(Offset, $"Channel '{Name}' has an invalidation bit, but its channel group has no invalidation bytes");
        }

        if (InvalidationBitPosition >> 3 >= ChannelGroup.InvalidationBytes)
        {
            throw Mdf4FormatException.At(Offset, $"Invalidation bit of channel '{Name}' lies outside the record");
        }
    }

    private ReadOnlySpan<byte> FieldBytes(ReadOnlySpan<byte> record)
    {

        int bytes = (int)Math.Min(BitCount / 8, int.MaxValue);
        CheckFits(record, bytes);
        return record.Slice((int)ByteOffset, bytes);
    }

    private ReadOnlySpan<byte> MaximumLengthBytes(ReadOnlySpan<byte> record, long index)
    {
        ReadOnlySpan<byte> field = FieldBytes(record);
        if (_lengthChannel is null)
        {
            return field;
        }

        double length = _lengthChannel.DecodeRawNumber(record, index);
        if (!(length >= 0 && length <= field.Length))
        {
            throw Mdf4FormatException.At(Offset, $"Maximum-length channel '{Name}' declares {length} bytes in a field of {field.Length}");
        }

        return field.Slice(0, (int)length);
    }

    private DataIndex? _signalIndex;

    private ReadOnlySpan<byte> SignalDataAt(ReadOnlySpan<byte> record, bool indexed, GroupedSignalReader? groupedSignal)
    {
        ulong offset = ReadSignalDataOffset(record);
        if (indexed && _signalData is null)
        {
            return groupedSignal is null ? ReadIndexedSignal(offset) : groupedSignal.Read(offset);
        }

        byte[] data = LoadSignalData();
        if (offset > (ulong)data.Length || (ulong)data.Length - offset < 4)
        {
            throw Mdf4FormatException.At(Offset, $"VLSD channel '{Name}' points at offset {offset}, outside its {data.Length} bytes of signal data");
        }

        uint length = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)offset, 4));
        if (length > (ulong)data.Length - offset - 4)
        {
            throw Mdf4FormatException.At(Offset, $"VLSD channel '{Name}' has a value running past the end of its signal data");
        }

        return data.AsSpan((int)offset + 4, (int)length);
    }

    internal long SignalDataLink => _dataLink;

    internal ulong ReadSignalDataOffset(ReadOnlySpan<byte> record)
    {
        // Callers validate the VLSD layout before reading records.
        CheckFits(record, BitField.ByteSpan(0, (int)BitCount));
        return BitCount == 64
            ? BinaryPrimitives.ReadUInt64LittleEndian(record.Slice((int)ByteOffset, 8))
            : BitField.ReadUnsigned(record, (int)ByteOffset, 0, (int)BitCount, bigEndian: false);
    }

    private byte[] ReadIndexedSignal(ulong offset)
    {
        BlockReader reader = ChannelGroup.DataGroup.File.Reader;
        _signalIndex ??= new DataIndex(reader, _dataLink, "##SD", ChannelGroup.DataGroup.File.MayHaveIncompleteDataTail);
        if (_signalIndex.Length < 4 || offset > (ulong)(_signalIndex.Length - 4))
        {
            throw Mdf4FormatException.At(Offset, $"VLSD channel '{Name}' points outside its signal data");
        }

        var prefix = new byte[4];
        using (var prefixData = new ChunkStream(_signalIndex.Read((long)offset, prefix.Length)))
        {
            if (!prefixData.TryRead(prefix, 0, prefix.Length))
            {
                throw Mdf4FormatException.At(Offset, "VLSD length is truncated");
            }
        }

        uint length = BinaryPrimitives.ReadUInt32LittleEndian(prefix);
        long maxSize = Math.Min(reader.Options.MaxSignalDataSize, int.MaxValue);
        if (length > _signalIndex.Length - (long)offset - 4 || length > maxSize)
        {
            throw Mdf4FormatException.At(Offset, "VLSD length exceeds the available signal data or MaxSignalDataSize");
        }

        if (length == 0)
        {
            return Array.Empty<byte>();
        }

        using var data = new ChunkStream(_signalIndex.Read((long)offset + 4, length));
        const int SliceSize = 64 * 1024;
        int size = (int)length;
        var buffer = new byte[Math.Min(size, SliceSize)];
        int done = 0;
        while (done < size)
        {
            if (done == buffer.Length)
            {
                int next = (int)Math.Min(size, (long)buffer.Length * 2);
                Array.Resize(ref buffer, next);
            }

            int take = buffer.Length - done;
            if (!data.TryRead(buffer, done, take))
            {
                throw Mdf4FormatException.At(Offset, "VLSD value is truncated");
            }

            done += take;
        }

        return buffer;
    }

    private sealed class GroupedSignalReader : IDisposable
    {
        private readonly Mdf4ChannelGroup _group;
        private readonly long _channelOffset;
        private IEnumerator<ArraySegment<byte>> _records;
        private ArraySegment<byte> _current;
        private ulong _position;

        public GroupedSignalReader(Mdf4ChannelGroup group, long channelOffset)
        {
            _group = group;
            _channelOffset = channelOffset;
            _records = group.DataGroup.EnumerateRecords(group).GetEnumerator();
        }

        public ReadOnlySpan<byte> Read(ulong offset)
        {
            if (offset < _position)
            {
                _records.Dispose();
                _records = _group.DataGroup.EnumerateRecords(_group).GetEnumerator();
                _current = default;
                _position = 0;
            }

            while (_current.Array is null || _position < offset)
            {
                _position += (uint)_current.Count;
                if (_position > offset || !_records.MoveNext())
                {
                    throw Mdf4FormatException.At(_channelOffset, "VLSD offset does not identify a signal data record");
                }

                _current = _records.Current;
            }

            return _current.AsSpan().Slice(4);
        }

        public void Dispose() => _records.Dispose();
    }

    private byte[] LoadSignalData()
    {
        if (_signalData is not null)
        {
            return _signalData;
        }

        // Shared per file, not per channel: several channels may point at the same signal data,
        // and loading it once per channel would multiply the memory a small file can claim. The
        // budget covers everything loaded for the file, so distinct lists over the same
        // compressed blocks cannot multiply it either.
        BlockReader reader = ChannelGroup.DataGroup.File.Reader;
        long key = _signalDataGroup?.Offset ?? _dataLink;
        if (reader.SignalData.TryGetValue(key, out byte[]? shared))
        {
            _signalData = shared;
            return shared;
        }

        long max = reader.Options.MaxSignalDataSize - reader.SignalDataBytes;
        using var buffer = new MemoryStream();
        IEnumerable<ArraySegment<byte>> chunks = _signalDataGroup is not null
            ? ChannelGroup.DataGroup.EnumerateRecords(_signalDataGroup)
            : DataChain.Enumerate(reader, _dataLink, "##SD", ChannelGroup.DataGroup.File.MayHaveIncompleteDataTail);
        foreach (ArraySegment<byte> chunk in chunks)
        {
            if (buffer.Length + chunk.Count > max || buffer.Length + chunk.Count > int.MaxValue)
            {
                throw Mdf4FormatException.At(Offset, $"Signal data of channel '{Name}' exceeds what MaxSignalDataSize leaves for this file");
            }

            buffer.Write(chunk.Array!, chunk.Offset, chunk.Count);
        }

        byte[] data = buffer.ToArray();
        reader.SignalData[key] = data;
        reader.SignalDataBytes += data.Length;
        _signalData = data;
        return data;
    }

    private object? DecodeBytes(ReadOnlySpan<byte> bytes)
    {
        switch (DataType)
        {
            case Mdf4DataType.StringLatin1:
                return Latin1.GetString(TrimAtZero(bytes, 1).ToArray());
            case Mdf4DataType.StringUtf8:
                return Encoding.UTF8.GetString(TrimAtZero(bytes, 1).ToArray());
            case Mdf4DataType.StringUtf16Le:
                return Encoding.Unicode.GetString(TrimAtZero(EvenBytes(bytes), 2).ToArray());
            case Mdf4DataType.StringUtf16Be:
                return Encoding.BigEndianUnicode.GetString(TrimAtZero(EvenBytes(bytes), 2).ToArray());
            case Mdf4DataType.CanOpenDate:
                return CanOpenDate(bytes);
            case Mdf4DataType.CanOpenTime:
                return CanOpenTime(bytes);
            default:
                return bytes.ToArray();
        }
    }

    /// <summary>A UTF-16 value of an odd number of bytes (VLSD or maximum length) is broken.</summary>
    private ReadOnlySpan<byte> EvenBytes(ReadOnlySpan<byte> bytes)
        => bytes.Length % 2 == 0
            ? bytes
            : throw Mdf4FormatException.At(Offset, $"UTF-16 value of channel '{Name}' has an odd number of bytes ({bytes.Length})");

    private static ReadOnlySpan<byte> TrimAtZero(ReadOnlySpan<byte> bytes, int width)
    {
        for (int i = 0; i + width <= bytes.Length; i += width)
        {
            bool zero = true;
            for (int k = 0; k < width; k++)
            {
                zero &= bytes[i + k] == 0;
            }

            if (zero)
            {
                return bytes.Slice(0, i);
            }
        }

        return bytes.Slice(0, bytes.Length - (bytes.Length % width));
    }

    private static DateTime? CanOpenDate(ReadOnlySpan<byte> b)
    {
        if (b.Length < 7)
        {
            return null;
        }

        int ms = BinaryPrimitives.ReadUInt16LittleEndian(b);
        int minute = b[2] & 0x3F;
        int hour = b[3] & 0x1F;
        int day = b[4] & 0x1F;
        int month = b[5] & 0x3F;
        int year = 2000 + (b[6] & 0x7F);
        if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month) || hour > 23 || minute > 59 || ms > 59999)
        {
            return null;
        }

        return new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified).AddMilliseconds(ms);
    }

    private static DateTime? CanOpenTime(ReadOnlySpan<byte> b)
    {
        if (b.Length < 6)
        {
            return null;
        }

        uint ms = BinaryPrimitives.ReadUInt32LittleEndian(b) & 0x0FFFFFFF;
        ushort days = BinaryPrimitives.ReadUInt16LittleEndian(b.Slice(4));
        if (ms >= 86_400_000)
        {
            return null;
        }

        return new DateTime(1984, 1, 1, 0, 0, 0, DateTimeKind.Unspecified).AddDays(days).AddMilliseconds(ms);
    }
}
