using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using Mdf4Net.Internal;

namespace Mdf4Net;

/// <summary>
/// Assembles one record of a channel group. Obtained from
/// <see cref="Mdf4ChannelGroupWriter.BeginRecord()"/>; set values with the <c>Set</c> methods and
/// finish with <see cref="Commit"/>. Unset values are invalid if the channel supports
/// invalidation, otherwise they are zero (or empty).
/// </summary>
/// <remarks>
/// The <c>Set</c> methods take the <em>raw</em> value, i.e. before the channel's conversion is
/// applied. <see cref="SetPhysical"/> inverts an identity or linear conversion for you.
/// Out-of-range values are rejected rather than truncated.
/// </remarks>
public sealed class Mdf4RecordBuilder
{
    private static readonly Encoding Latin1 = Encoding.GetEncoding("ISO-8859-1");

    private readonly Mdf4ChannelGroupWriter _group;
    private readonly byte[] _record;
    private readonly byte[] _initialInvalidation;
    private readonly Dictionary<ChannelLayout, byte[]> _variable = new();

    internal Mdf4RecordBuilder(Mdf4ChannelGroupWriter group, int invalidationBits)
    {
        _group = group;
        _record = new byte[group.RecordSize];
        _initialInvalidation = new byte[group.InvalidationBytes];
        int fullBytes = invalidationBits / 8;
        _initialInvalidation.AsSpan(0, fullBytes).Fill(byte.MaxValue);
        int remainingBits = invalidationBits % 8;
        if (remainingBits != 0)
        {
            _initialInvalidation[fullBytes] = (byte)((1 << remainingBits) - 1);
        }

        Reset();
    }

    /// <summary>Sets an integer value on an integer or float channel.</summary>
    public Mdf4RecordBuilder Set(Mdf4ChannelDefinition channel, long value)
    {
        ChannelLayout layout = _group.Layout(channel);
        if (channel.ChannelArray != null) throw new ArgumentException("Use SetArray for array channels.", nameof(channel));
        if (channel.IsFloat)
        {
            BitField.WriteFloat(_record, layout.ByteOffset, layout.BitCount, channel.IsBigEndian, value);
            return MarkValid(layout);
        }

        RequireInteger(channel);
        if (channel.IsSigned)
        {
            CheckSignedRange(channel, layout.BitCount, value);
        }
        else if (value < 0 || (ulong)value > BitField.Mask(layout.BitCount))
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, $"Channel '{channel.Name}' holds unsigned {layout.BitCount}-bit values.");
        }

        BitField.WriteUnsigned(_record, layout.ByteOffset, layout.BitOffset, layout.BitCount, channel.IsBigEndian, unchecked((ulong)value));
        return MarkValid(layout);
    }

    /// <summary>Sets an unsigned integer value on an integer or float channel.</summary>
    public Mdf4RecordBuilder Set(Mdf4ChannelDefinition channel, ulong value)
    {
        ChannelLayout layout = _group.Layout(channel);
        if (channel.ChannelArray != null) throw new ArgumentException("Use SetArray for array channels.", nameof(channel));
        if (channel.IsFloat)
        {
            BitField.WriteFloat(_record, layout.ByteOffset, layout.BitCount, channel.IsBigEndian, value);
            return MarkValid(layout);
        }

        RequireInteger(channel);
        if (channel.IsSigned)
        {
            if (value > long.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, $"Channel '{channel.Name}' holds signed values.");
            }

            return Set(channel, (long)value);
        }

        if (value > BitField.Mask(layout.BitCount))
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, $"Channel '{channel.Name}' holds unsigned {layout.BitCount}-bit values.");
        }

        BitField.WriteUnsigned(_record, layout.ByteOffset, layout.BitOffset, layout.BitCount, channel.IsBigEndian, value);
        return MarkValid(layout);
    }

    /// <summary>
    /// Sets a floating-point value. On an integer channel the value must be a whole number in the
    /// channel's range.
    /// </summary>
    public Mdf4RecordBuilder Set(Mdf4ChannelDefinition channel, double value)
    {
        ChannelLayout layout = _group.Layout(channel);
        if (channel.ChannelArray != null) throw new ArgumentException("Use SetArray for array channels.", nameof(channel));
        if (channel.IsFloat)
        {
            BitField.WriteFloat(_record, layout.ByteOffset, layout.BitCount, channel.IsBigEndian, value);
            return MarkValid(layout);
        }

        RequireInteger(channel);
        if (double.IsNaN(value) || double.IsInfinity(value) || !Math.Floor(value).Equals(value))
        {
            throw new ArgumentException($"Channel '{channel.Name}' holds integers; {value} is not a whole number.", nameof(value));
        }

        if (value >= 0 && value >= 9.2233720368547758E18)
        {
            return value >= 18446744073709551616.0
                ? throw new ArgumentOutOfRangeException(nameof(value), value, $"Value is out of range for channel '{channel.Name}'.")
                : Set(channel, (ulong)value);
        }

        if (value < -9.2233720368547758E18)
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, $"Value is out of range for channel '{channel.Name}'.");
        }

        return Set(channel, (long)value);
    }

    /// <summary>Sets a flag: 1 for true, 0 for false.</summary>
    public Mdf4RecordBuilder Set(Mdf4ChannelDefinition channel, bool value) => Set(channel, value ? 1L : 0L);

    /// <summary>Sets the real and imaginary components of an MDF 4.20 complex channel.</summary>
    public Mdf4RecordBuilder Set(Mdf4ChannelDefinition channel, Complex value)
    {
        ChannelLayout layout = _group.Layout(channel);
        if (!channel.IsComplex)
        {
            throw new ArgumentException($"Channel '{channel.Name}' does not hold complex values.", nameof(channel));
        }

        int componentBits = layout.BitCount / 2;
        BitField.WriteFloat(_record, layout.ByteOffset, componentBits, channel.IsBigEndian, value.Real);
        BitField.WriteFloat(_record, layout.ByteOffset + componentBits / 8, componentBits, channel.IsBigEndian, value.Imaginary);
        return MarkValid(layout);
    }

    /// <summary>Marks this value invalid. A later <c>Set</c> makes it valid again.</summary>
    /// <exception cref="ArgumentException">The channel does not have an invalidation bit.</exception>
    public Mdf4RecordBuilder SetInvalid(Mdf4ChannelDefinition channel)
    {
        int bit = _group.Layout(channel).InvalidationBit;
        if (bit < 0)
        {
            throw new ArgumentException($"Channel '{channel.Name}' does not have an invalidation bit.", nameof(channel));
        }

        _record[_group.DataBytes + (bit / 8)] |= (byte)(1 << (bit % 8));
        return this;
    }

    /// <summary>
    /// Sets a string on a string channel. A fixed-length field must be large enough for the
    /// encoded text; shorter texts are zero-padded.
    /// </summary>
    public Mdf4RecordBuilder Set(Mdf4ChannelDefinition channel, string value)
    {
        if (value is null)
        {
            throw new ArgumentNullException(nameof(value));
        }

        ChannelLayout layout = _group.Layout(channel);
        byte[] encoded = channel.DataType switch
        {
            Mdf4DataType.StringLatin1 => Latin1.GetBytes(value),
            Mdf4DataType.StringUtf8 => Encoding.UTF8.GetBytes(value),
            Mdf4DataType.StringUtf16Le => Encoding.Unicode.GetBytes(value),
            Mdf4DataType.StringUtf16Be => Encoding.BigEndianUnicode.GetBytes(value),
            _ => throw new ArgumentException($"Channel '{channel.Name}' does not hold strings.", nameof(channel)),
        };

        return SetBytes(channel, layout, encoded);
    }

    /// <summary>
    /// Sets the bytes of a byte-array channel (fixed length: zero-padded; variable length: any
    /// length).
    /// </summary>
    public Mdf4RecordBuilder Set(Mdf4ChannelDefinition channel, ReadOnlySpan<byte> value)
    {
        ChannelLayout layout = _group.Layout(channel);
        if (channel.DataType is not (Mdf4DataType.ByteArray or Mdf4DataType.MimeSample or Mdf4DataType.MimeStream))
        {
            throw new ArgumentException($"Channel '{channel.Name}' does not hold bytes.", nameof(channel));
        }

        return SetBytes(channel, layout, value.ToArray());
    }

    /// <summary>Sets the bytes of a byte-array channel.</summary>
    public Mdf4RecordBuilder Set(Mdf4ChannelDefinition channel, byte[] value)
        => Set(channel, (ReadOnlySpan<byte>)(value ?? throw new ArgumentNullException(nameof(value))));

    /// <summary>
    /// Sets a physical value: inverts the channel's identity or linear conversion and rounds to
    /// the nearest raw value for an integer channel.
    /// </summary>
    /// <exception cref="NotSupportedException">The channel's conversion cannot be inverted.</exception>
    public Mdf4RecordBuilder SetPhysical(Mdf4ChannelDefinition channel, double value)
    {
        if (channel is null)
        {
            throw new ArgumentNullException(nameof(channel));
        }

        double raw = value;
        if (channel.Conversion is not null && !channel.Conversion.TryInvert(value, out raw))
        {
            throw new NotSupportedException($"The {channel.Conversion.Type} conversion of channel '{channel.Name}' cannot be inverted.");
        }

        return Set(channel, channel.IsInteger ? Math.Round(raw, MidpointRounding.AwayFromZero) : raw);
    }

    /// <summary>Sets the wall-clock fields of a CANopen DATE or TIME, with millisecond precision.</summary>
    public Mdf4RecordBuilder Set(Mdf4ChannelDefinition channel, DateTime value)
    {
        var layout = _group.Layout(channel);
        var target = _record.AsSpan(layout.ByteOffset, layout.ByteLength);
        if (channel.DataType == Mdf4DataType.CanOpenDate)
        {
            if (value.Year is < 2000 or > 2127) throw new ArgumentOutOfRangeException(nameof(value));
            BinaryPrimitives.WriteUInt16LittleEndian(target, (ushort)(1000 * value.Second + value.Millisecond));
            target[2] = (byte)value.Minute;
            target[3] = (byte)value.Hour;
            target[4] = (byte)(value.Day | (((int)value.DayOfWeek + 6) % 7 + 1) << 5);
            target[5] = (byte)value.Month;
            target[6] = (byte)(value.Year - 2000);
        }
        else if (channel.DataType == Mdf4DataType.CanOpenTime)
        {
            int days = (value.Date - new DateTime(1984, 1, 1)).Days;
            if ((uint)days > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(value));
            BinaryPrimitives.WriteUInt32LittleEndian(target, (uint)value.TimeOfDay.TotalMilliseconds);
            BinaryPrimitives.WriteUInt16LittleEndian(target.Slice(4), (ushort)days);
        }
        else throw new ArgumentException("A CANopen DATE or TIME channel is required.", nameof(channel));
        return MarkValid(layout);
    }

    /// <summary>Sets all numeric elements in row-major order.</summary>
    public Mdf4RecordBuilder SetArray(Mdf4ChannelDefinition channel, ReadOnlySpan<double> values)
    {
        var layout = _group.Layout(channel);
        if (channel.ChannelArray?.Count != values.Length)
            throw new ArgumentException("Value count must match the channel array shape.", nameof(values));
        int bits = layout.BitCount;
        int offset = layout.ByteOffset;
        for (int i = 0; i < values.Length; i++, offset += (bits + 7) / 8)
        {
            double value = values[i];
            if (channel.IsFloat) BitField.WriteFloat(_record, offset, bits, channel.IsBigEndian, value);
            else
            {
                bool signed = channel.IsSigned;
                double limit = Math.Pow(2, signed ? bits - 1 : bits);
                if (double.IsNaN(value) || !Math.Truncate(value).Equals(value) || value >= limit || value < (signed ? -limit : 0))
                    throw new ArgumentOutOfRangeException(nameof(values));
                BitField.WriteUnsigned(_record, offset, 0, bits, channel.IsBigEndian,
                    value < 0 ? unchecked((ulong)(long)value) : (ulong)value);
            }
        }
        return MarkValid(layout);
    }

    /// <summary>Appends the record to the channel group.</summary>
    public void Commit()
    {
        // Before any sink is touched: a builder obtained before Complete must not add signal data
        // to a finalized file.
        _group.ThrowIfWriterCompleted();
        foreach (ChannelLayout layout in _group.VariableLengthLayouts)
        {
            byte[] value = _variable.TryGetValue(layout, out byte[]? bytes) ? bytes : Array.Empty<byte>();
            long offset;
            if (layout.VlsdId != 0)
            {
                offset = layout.VlsdBytes;
                var prefix = new byte[8];
                BinaryPrimitives.WriteUInt32LittleEndian(prefix, layout.VlsdId);
                BinaryPrimitives.WriteUInt32LittleEndian(prefix.AsSpan(4), (uint)value.Length);
                _group.Records.Append(prefix, value);
                layout.VlsdBytes += 4L + value.Length;
            }
            else
            {
                DataSink signal = layout.SignalData!;
                offset = signal.Length;
                var length = new byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(length, (uint)value.Length);
                signal.Append(length, value);
            }
            BinaryPrimitives.WriteUInt64LittleEndian(_record.AsSpan(layout.ByteOffset, 8), (ulong)offset);
        }

        _group.Commit(_record);
        Reset();
    }

    internal void Reset()
    {
        Array.Clear(_record, 0, _record.Length);
        _initialInvalidation.CopyTo(_record, _group.DataBytes);
        _variable.Clear();
    }

    private Mdf4RecordBuilder SetBytes(Mdf4ChannelDefinition channel, ChannelLayout layout, byte[] value)
    {
        if (channel.IsVariableLength)
        {
            _variable[layout] = value;
            return MarkValid(layout);
        }

        int field = layout.BitCount / 8;
        if (value.Length > field)
        {
            throw new ArgumentException($"Channel '{channel.Name}' has a {field}-byte field; the value needs {value.Length}.", nameof(value));
        }

        if (channel.LengthChannel != null) Set(channel.LengthChannel, (long)value.Length);
        Span<byte> target = _record.AsSpan(layout.ByteOffset, field);
        target.Clear();
        value.CopyTo(target);
        return MarkValid(layout);
    }

    private Mdf4RecordBuilder MarkValid(ChannelLayout layout)
    {
        int bit = layout.InvalidationBit;
        if (bit >= 0)
        {
            _record[_group.DataBytes + (bit / 8)] &= unchecked((byte)~(1 << (bit % 8)));
        }

        return this;
    }

    private static void RequireInteger(Mdf4ChannelDefinition channel)
    {
        if (!channel.IsInteger)
        {
            throw new ArgumentException($"Channel '{channel.Name}' holds {channel.DataType} values, not numbers.", nameof(channel));
        }
    }

    private static void CheckSignedRange(Mdf4ChannelDefinition channel, int bits, long value)
    {
        if (bits >= 64)
        {
            return;
        }

        long max = (1L << (bits - 1)) - 1;
        long min = -(1L << (bits - 1));
        if (value < min || value > max)
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, $"Channel '{channel.Name}' holds signed {bits}-bit values ({min}..{max}).");
        }
    }
}
