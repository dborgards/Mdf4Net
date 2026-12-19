using System;
using System.Collections.Generic;
using System.Linq;
using Mdf4Net.Internal;

namespace Mdf4Net;

/// <summary>
/// A conversion to write with a channel: how a reader turns the stored raw value into a
/// physical value or a text. Create one with the static factory methods.
/// </summary>
public sealed class Mdf4ConversionDefinition
{
    private Mdf4ConversionDefinition(Mdf4ConversionType type, double[] values, string?[] texts)
    {
        // cc_val_count and cc_ref_count are 16-bit fields.
        if (values.Length > ushort.MaxValue || texts.Length > ushort.MaxValue)
        {
            throw new ArgumentException(
                $"A {type} conversion stores {values.Length} values and {texts.Length} texts; MDF allows at most {ushort.MaxValue} of each, so the table is too large.");
        }

        Type = type;
        Values = values;
        Texts = texts;
    }

    /// <summary>The conversion type.</summary>
    public Mdf4ConversionType Type { get; }

    /// <summary>An optional name for the conversion.</summary>
    public string? Name { get; init; }

    /// <summary>
    /// An optional unit on the conversion. Prefer <see cref="Mdf4ChannelDefinition.Unit"/>, which
    /// readers look at first.
    /// </summary>
    public string? Unit { get; init; }

    /// <summary>An optional comment.</summary>
    public string? Comment { get; init; }
    /// <summary>Structured MD comment. Takes precedence over plain text.</summary>
    public Mdf4ConversionComment? Metadata { get; set; }

    internal double[] Values { get; }

    internal string?[] Texts { get; }

    internal (ulong Mask, Mdf4ConversionDefinition Table)[] Bitfields { get; private init; } = Array.Empty<(ulong, Mdf4ConversionDefinition)>();

    /// <summary><c>physical = factor * raw + offset</c>.</summary>
    public static Mdf4ConversionDefinition Linear(double factor, double offset = 0)
        => new(Mdf4ConversionType.Linear, new[] { offset, factor }, Array.Empty<string?>());

    /// <summary><c>physical = (p1 x² + p2 x + p3) / (p4 x² + p5 x + p6)</c>.</summary>
    public static Mdf4ConversionDefinition Rational(double p1, double p2, double p3, double p4, double p5, double p6)
        => new(Mdf4ConversionType.Rational, new[] { p1, p2, p3, p4, p5, p6 }, Array.Empty<string?>());

    /// <summary>A single-input text formula using X, arithmetic, parentheses, PI and supported math functions.</summary>
    public static Mdf4ConversionDefinition Algebraic(string formula)
    {
        if (formula is null)
        {
            throw new ArgumentNullException(nameof(formula));
        }

        if (AlgebraicFormula.Parse(formula) is null)
        {
            throw new ArgumentException("Unsupported algebraic formula syntax or complexity.", nameof(formula));
        }

        return new(Mdf4ConversionType.Algebraic, Array.Empty<double>(), new[] { formula });
    }

    /// <summary>A value-to-value table, with or without linear interpolation between keys.</summary>
    public static Mdf4ConversionDefinition ValueToValue(IEnumerable<KeyValuePair<double, double>> table, bool interpolate)
    {
        KeyValuePair<double, double>[] entries = (table ?? throw new ArgumentNullException(nameof(table))).OrderBy(e => e.Key).ToArray();
        if (entries.Length == 0)
        {
            throw new ArgumentException("The table needs at least one entry.", nameof(table));
        }

        for (int i = 1; i < entries.Length; i++)
        {
            if (entries[i].Key.CompareTo(entries[i - 1].Key) == 0)
            {
                throw new ArgumentException($"The table has the key {entries[i].Key} twice.", nameof(table));
            }
        }

        if (entries.Any(e => double.IsNaN(e.Key)))
        {
            throw new ArgumentException("A table key cannot be NaN.", nameof(table));
        }

        double[] values = entries.SelectMany(e => new[] { e.Key, e.Value }).ToArray();
        return new(interpolate ? Mdf4ConversionType.ValueToValueInterpolated : Mdf4ConversionType.ValueToValue, values, Array.Empty<string?>());
    }

    private static void RequireRange(double min, double max)
    {
        if (double.IsNaN(min) || double.IsNaN(max) || min > max)
        {
            throw new ArgumentException($"The range from {min} to {max} is not valid: the minimum has to be at most the maximum.", "ranges");
        }
    }

    /// <summary>A value range to value table; values outside every range map to <paramref name="defaultValue"/>.</summary>
    public static Mdf4ConversionDefinition RangeToValue(IEnumerable<(double Min, double Max, double Value)> ranges, double defaultValue)
    {
        var values = new List<double>();
        foreach ((double min, double max, double value) in ranges ?? throw new ArgumentNullException(nameof(ranges)))
        {
            RequireRange(min, max);
            values.Add(min);
            values.Add(max);
            values.Add(value);
        }

        values.Add(defaultValue);
        return new(Mdf4ConversionType.ValueRangeToValue, values.ToArray(), Array.Empty<string?>());
    }

    /// <summary>
    /// A value-to-text table (an enumeration). A value without an entry maps to
    /// <paramref name="defaultText"/>, or to the raw value if that is null.
    /// </summary>
    public static Mdf4ConversionDefinition ValueToText(IEnumerable<KeyValuePair<double, string>> table, string? defaultText = null)
    {
        KeyValuePair<double, string>[] entries = (table ?? throw new ArgumentNullException(nameof(table))).ToArray();
        double[] keys = entries.Select(e => e.Key).ToArray();
        var texts = new string?[entries.Length + 1];
        for (int i = 0; i < entries.Length; i++)
        {
            texts[i] = entries[i].Value;
        }

        texts[entries.Length] = defaultText;
        return new(Mdf4ConversionType.ValueToText, keys, texts);
    }

    /// <summary>
    /// A value range to text table. A value outside every range maps to
    /// <paramref name="defaultText"/>, or to the raw value if that is null.
    /// </summary>
    public static Mdf4ConversionDefinition RangeToText(IEnumerable<(double Min, double Max, string Text)> ranges, string? defaultText = null)
    {
        var values = new List<double>();
        var texts = new List<string?>();
        foreach ((double min, double max, string text) in ranges ?? throw new ArgumentNullException(nameof(ranges)))
        {
            RequireRange(min, max);
            values.Add(min);
            values.Add(max);
            texts.Add(text);
        }

        texts.Add(defaultText);
        return new(Mdf4ConversionType.ValueRangeToText, values.ToArray(), texts.ToArray());
    }

    /// <summary>A text-to-value table with a numeric default for unlisted text.</summary>
    public static Mdf4ConversionDefinition TextToValue(IEnumerable<KeyValuePair<string, double>> table, double defaultValue)
    {
        var keys = new List<string?>();
        var values = new List<double>();
        foreach (KeyValuePair<string, double> entry in table ?? throw new ArgumentNullException(nameof(table)))
        {
            keys.Add(entry.Key ?? throw new ArgumentException("Keys must be text.", nameof(table)));
            values.Add(entry.Value);
        }

        values.Add(defaultValue);
        return new(Mdf4ConversionType.TextToValue, values.ToArray(), keys.ToArray());
    }

    /// <summary>A text-to-text table. A null default preserves unlisted text.</summary>
    public static Mdf4ConversionDefinition TextToText(IEnumerable<KeyValuePair<string, string>> table, string? defaultText = null)
    {
        var texts = new List<string?>();
        foreach (KeyValuePair<string, string> entry in table ?? throw new ArgumentNullException(nameof(table)))
        {
            texts.Add(entry.Key ?? throw new ArgumentException("Keys must be text.", nameof(table)));
            texts.Add(entry.Value ?? throw new ArgumentException("Values must be text.", nameof(table)));
        }

        texts.Add(defaultText);
        return new(Mdf4ConversionType.TextToText, Array.Empty<double>(), texts.ToArray());
    }

    /// <summary>
    /// An MDF 4.20 bitfield text conversion. Each table receives the unsigned masked raw value
    /// without shifting. Named tables add a name prefix to the result.
    /// </summary>
    public static Mdf4ConversionDefinition BitfieldText(IEnumerable<(ulong Mask, Mdf4ConversionDefinition Table)> fields)
    {
        (ulong Mask, Mdf4ConversionDefinition Table)[] entries = (fields ?? throw new ArgumentNullException(nameof(fields))).ToArray();
        if (entries.Length is 0 or > ushort.MaxValue)
        {
            throw new ArgumentException($"A bitfield text conversion requires 1..{ushort.MaxValue} masks.", nameof(fields));
        }

        if (entries.Any(field => field.Table?.Type is not (Mdf4ConversionType.ValueToText or Mdf4ConversionType.ValueRangeToText)))
        {
            throw new ArgumentException("Each bitfield mask needs a value-to-text or range-to-text table.", nameof(fields));
        }

        return new Mdf4ConversionDefinition(Mdf4ConversionType.BitfieldText, Array.Empty<double>(), Array.Empty<string?>()) { Bitfields = entries };
    }

    /// <summary>Inverts identity and linear conversions; false for anything else.</summary>
    internal bool TryInvert(double physical, out double raw)
    {
        if (Type == Mdf4ConversionType.Linear && !Values[1].Equals(0d))
        {
            raw = (physical - Values[0]) / Values[1];
            return true;
        }

        raw = 0;
        return false;
    }
}
