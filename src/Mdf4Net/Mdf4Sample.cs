namespace Mdf4Net;

/// <summary>One numeric sample from a channel.</summary>
public readonly struct Mdf4Sample
{
    internal Mdf4Sample(long index, double value, bool isInvalid)
    {
        Index = index;
        Value = value;
        IsInvalid = isInvalid;
    }

    /// <summary>The zero-based record index in the channel group.</summary>
    public long Index { get; }
    /// <summary>The physical value, or NaN if the sample is invalid.</summary>
    public double Value { get; }
    /// <summary>Whether the MDF record marks the sample as invalid.</summary>
    public bool IsInvalid { get; }
}
