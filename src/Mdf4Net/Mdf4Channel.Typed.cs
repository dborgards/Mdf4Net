using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mdf4Net.Internal;

namespace Mdf4Net;

public sealed partial class Mdf4Channel
{
    /// <summary>
    /// Reads all raw numeric samples without applying the channel conversion. An invalid
    /// sample is null, so a valid floating-point NaN remains distinguishable from a missing value.
    /// </summary>
    /// <typeparam name="T">
    /// An integer type of matching signedness (8, 16, 32 or 64 bits), or <see cref="float"/>
    /// or <see cref="double"/> for floating-point channels. The type must cover the entire
    /// field width. Virtual channels use <see cref="ulong"/> for the zero-based record index.
    /// </typeparam>
    /// <exception cref="InvalidOperationException">The channel is not a numeric scalar or its raw type is incompatible with T.</exception>
    public T?[] ReadRawValues<T>() where T : struct
    {
        var decode = GetRawDecoder<T>();
        var values = new List<T?>();
        foreach (var record in ChannelGroup.DataGroup.EnumerateRecords(ChannelGroup))
        {
            var span = record.AsSpan();
            values.Add(IsInvalid(span) ? null : decode(span, values.Count));
        }

        return values.ToArray();
    }

    /// <summary>
    /// Reads up to <paramref name="count"/> raw numeric samples from a zero-based record.
    /// The type and invalidity rules are those of <see cref="ReadRawValues{T}()"/>.
    /// </summary>
    public T?[] ReadRawValues<T>(long start, int count) where T : struct
        => ReadRawRangeAsync<T>(default, start, count).Completed();

    /// <summary>
    /// Asynchronously reads a window of raw numeric samples with the same type and invalidity
    /// rules as <see cref="ReadRawValues{T}()"/>. Cancellation discards the partial result.
    /// </summary>
    public Task<T?[]> ReadRawValuesAsync<T>(long start, int count, CancellationToken cancellationToken = default) where T : struct
        => ReadRawRangeAsync<T>(new ReadMode(cancellationToken), start, count).AsTask();

    private async ValueTask<T?[]> ReadRawRangeAsync<T>(ReadMode mode, long start, int count) where T : struct
    {
        mode.Token.ThrowIfCancellationRequested();
        Mdf4ChannelGroup.CheckRange(start, count);
        var decode = GetRawDecoder<T>();
        T?[] result = Array.Empty<T?>();
        int used = 0;
        await foreach (var batch in ChannelGroup.DataGroup.EnumerateRangeAsync(mode, ChannelGroup, start, count).ConfigureAwait(false))
        {
            EnsureWindowCapacity(ref result, used + batch.Count, count);
            for (int i = 0; i < batch.Count; i++)
            {
                mode.Token.ThrowIfCancellationRequested();
                var span = batch[i].AsSpan();
                if (!IsInvalid(span))
                    result[used] = decode(span, start + used);
                used++;
            }
        }

        Array.Resize(ref result, used);
        return result;
    }

    private delegate T RawDecoder<T>(ReadOnlySpan<byte> record, long index);

    private RawDecoder<T> GetRawDecoder<T>() where T : struct
    {
        ValidateLayout();
        if (!IsNumeric)
            throw new InvalidOperationException($"Channel '{Name}' is not a numeric scalar. Use ReadRawValues().");

        // Select the delegate once from the declared layout, even for empty or all-invalid
        // windows. No sample is boxed or passed through double on the integer paths.
        Delegate decoder;
        if (ChannelType is Mdf4ChannelType.VirtualMaster or Mdf4ChannelType.VirtualData)
        {
            decoder = (RawDecoder<ulong>)(static (_, index) => (ulong)index);
        }
        else if (DataType is Mdf4DataType.UnsignedIntegerLe or Mdf4DataType.UnsignedIntegerBe)
        {
            if (typeof(T) == typeof(byte) && BitCount <= 8)
                decoder = (RawDecoder<byte>)((r, _) => (byte)ReadUnsigned(r));
            else if (typeof(T) == typeof(ushort) && BitCount <= 16)
                decoder = (RawDecoder<ushort>)((r, _) => (ushort)ReadUnsigned(r));
            else if (typeof(T) == typeof(uint) && BitCount <= 32)
                decoder = (RawDecoder<uint>)((r, _) => (uint)ReadUnsigned(r));
            else
                decoder = (RawDecoder<ulong>)((r, _) => ReadUnsigned(r));
        }
        else if (DataType is Mdf4DataType.SignedIntegerLe or Mdf4DataType.SignedIntegerBe)
        {
            if (typeof(T) == typeof(sbyte) && BitCount <= 8)
                decoder = (RawDecoder<sbyte>)((r, _) => (sbyte)ReadSigned(r));
            else if (typeof(T) == typeof(short) && BitCount <= 16)
                decoder = (RawDecoder<short>)((r, _) => (short)ReadSigned(r));
            else if (typeof(T) == typeof(int) && BitCount <= 32)
                decoder = (RawDecoder<int>)((r, _) => (int)ReadSigned(r));
            else
                decoder = (RawDecoder<long>)((r, _) => ReadSigned(r));
        }
        else
        {
            if (typeof(T) == typeof(float) && BitCount <= 32)
                decoder = (RawDecoder<float>)((r, _) => (float)ReadFloat(r));
            else
                decoder = (RawDecoder<double>)((r, _) => ReadFloat(r));
        }

        return decoder as RawDecoder<T> ?? throw new InvalidOperationException(
            $"Cannot read raw samples of '{Name}' ({ChannelType}, {DataType}, {BitCount} bits) as {typeof(T).Name}.");
    }
}
