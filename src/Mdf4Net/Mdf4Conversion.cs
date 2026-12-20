using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Mdf4Net.Internal;

namespace Mdf4Net;

/// <summary>
/// A channel conversion (CC block): the rule that turns a raw value into a physical value or a
/// text.
/// </summary>
public sealed class Mdf4Conversion
{
    private readonly double[] _values;
    private readonly object?[] _references;
    private readonly ulong[] _masks;
    private readonly AlgebraicFormula? _formula;
    private readonly int _maxTextLength;

    private Mdf4Conversion(Mdf4ConversionType type, string? name, string? unit, string? comment, double[] values, object?[] references, ulong[] masks, int maxTextLength)
    {
        Height = 1 + references.OfType<Mdf4Conversion>().Select(nested => nested.Height).DefaultIfEmpty(0).Max();

        Type = type;
        Name = name;
        Unit = unit;
        Comment = comment;
        _values = values;
        _references = references;
        _masks = masks;
        _maxTextLength = maxTextLength;
        if (type == Mdf4ConversionType.Algebraic)
        {
            // Read requires a non-NIL TX reference for algebraic conversions.
            _formula = AlgebraicFormula.Parse((string)references[0]!);
        }
    }

    /// <summary>The conversion type.</summary>
    public Mdf4ConversionType Type { get; }

    /// <summary>Levels of this conversion including all nested ones (1 for a leaf).</summary>
    internal int Height { get; }

    /// <summary>The conversion name, if any.</summary>
    public string? Name { get; }

    /// <summary>The physical unit declared by the conversion, if any.</summary>
    public string? Unit { get; }

    /// <summary>The conversion comment.</summary>
    public string? Comment { get; }
    /// <summary>Structured comment, if the file carries a recognized MD block.</summary>
    public Mdf4ConversionComment? Metadata { get; internal set; }

    /// <summary>The floating-point parameters (<c>cc_val</c>), as stored.</summary>
    public IReadOnlyList<double> Values => _values;

    /// <summary>The exact unsigned masks of a bitfield text conversion.</summary>
    public IReadOnlyList<ulong> BitfieldMasks => _masks;

    /// <summary>
    /// The references (<c>cc_ref</c>): a <see cref="string"/> for a text, a nested
    /// <see cref="Mdf4Conversion"/>, or null.
    /// </summary>
    public IReadOnlyList<object?> References => _references;

    /// <summary>True if the conversion can produce a text rather than a number.</summary>
    public bool ProducesText => Type is Mdf4ConversionType.ValueToText or Mdf4ConversionType.ValueRangeToText
        or Mdf4ConversionType.TextToText or Mdf4ConversionType.BitfieldText;

    /// <summary>True if this library can apply the conversion.</summary>
    public bool IsSupported => Type == Mdf4ConversionType.Algebraic ? _formula is not null : Type <= Mdf4ConversionType.BitfieldText;

    /// <summary>Original algebraic expression, including unsupported syntax.</summary>
    public string? Formula => Type == Mdf4ConversionType.Algebraic ? (string?)_references[0] : null;

    /// <summary>Highest numbered input used by the parsed formula, or zero when unavailable.</summary>
    public int FormulaInputCount => _formula?.InputCount ?? 0;

    /// <summary>Evaluates an algebraic conversion with the supplied raw inputs X1 through Xn.</summary>
    public double EvaluateFormula(params double[] inputs)
    {
        if (_formula == null) throw new NotSupportedException("No supported formula.");
        if (inputs == null || inputs.Length < _formula.InputCount) throw new ArgumentException("Missing formula input.", nameof(inputs));
        return _formula.Evaluate(inputs[0], inputs);
    }

    /// <summary>True if the conversion takes a text as input (text-to-value, text-to-text).</summary>
    public bool TakesText => Type is Mdf4ConversionType.TextToValue or Mdf4ConversionType.TextToText;

    /// <summary>
    /// Applies the conversion to a numeric raw value. Returns a <see cref="double"/>, or a
    /// <see cref="string"/> for a text-producing conversion.
    /// </summary>
    /// <param name="raw">The raw value.</param>
    /// <param name="rawIsInteger">
    /// True if the raw value came from an integer channel; range tables then treat the upper bound
    /// as inclusive, as MDF 4 specifies for integers.
    /// </param>
    /// <exception cref="NotSupportedException">The conversion type is not supported.</exception>
    public object Convert(double raw, bool rawIsInteger = false)
    {
        switch (Type)
        {
            case Mdf4ConversionType.Identity:
                return raw;
            case Mdf4ConversionType.Algebraic when _formula is not null:
                return _formula.Evaluate(raw);
            case Mdf4ConversionType.Linear:
                return Param(1) * raw + Param(0);
            case Mdf4ConversionType.Rational:
                return ((Param(0) * raw * raw) + (Param(1) * raw) + Param(2)) / ((Param(3) * raw * raw) + (Param(4) * raw) + Param(5));
            case Mdf4ConversionType.ValueToValueInterpolated:
                return Table(raw, interpolate: true);
            case Mdf4ConversionType.ValueToValue:
                return Table(raw, interpolate: false);
            case Mdf4ConversionType.ValueRangeToValue:
                return RangeToValue(raw, rawIsInteger);
            case Mdf4ConversionType.ValueToText:
                return ValueToText(raw, rawIsInteger);
            case Mdf4ConversionType.ValueRangeToText:
                return RangeToText(raw, rawIsInteger);
            case Mdf4ConversionType.BitfieldText:
                // Only an exactly integral raw value has a bit pattern to mask.
                return raw >= 0 && raw < 18_446_744_073_709_551_616d && Math.Truncate(raw).Equals(raw)
                    ? ConvertBitfield((ulong)raw) : string.Empty;
            case Mdf4ConversionType.TextToValue:
            case Mdf4ConversionType.TextToText:
                throw new InvalidOperationException($"A {Type} conversion takes a text, not a number.");
            default:
                throw new NotSupportedException($"{Type} conversions are not supported.");
        }
    }

    /// <summary>Applies a numeric conversion to an unsigned integer, preserving every raw bit for bitfield text.</summary>
    public object ConvertUnsigned(ulong raw)
    {
        object result = ApplyUnsigned(raw);
        return result is ulong fallback ? (double)fallback : result;
    }

    private object ApplyUnsigned(ulong raw) => Type switch
    {
        Mdf4ConversionType.BitfieldText => ConvertBitfield(raw),
        Mdf4ConversionType.ValueToText => ValueToText(raw, true, raw),
        Mdf4ConversionType.ValueRangeToText => RangeToText(raw, true, raw),
        _ => Convert(raw, rawIsInteger: true),
    };

    /// <summary>
    /// Applies a text-input conversion (text-to-value or text-to-text). Returns a
    /// <see cref="double"/> or a <see cref="string"/>.
    /// </summary>
    public object Convert(string raw)
    {
        switch (Type)
        {
            case Mdf4ConversionType.Identity:
                return raw;
            case Mdf4ConversionType.TextToValue:
                {
                    int n = _references.Length;
                    for (int i = 0; i < n; i++)
                    {
                        if (_references[i] is string key && key == raw)
                        {
                            return i < _values.Length ? _values[i] : double.NaN;
                        }
                    }

                    return n < _values.Length ? _values[n] : double.NaN;
                }

            case Mdf4ConversionType.TextToText:
                {
                    int pairs = (_references.Length - 1) / 2;
                    for (int i = 0; i < pairs; i++)
                    {
                        if (_references[2 * i] is string key && key == raw)
                        {
                            return _references[(2 * i) + 1] as string ?? raw;
                        }
                    }

                    return _references.Length > 0 && _references[_references.Length - 1] is string fallback ? fallback : raw;
                }

            default:
                throw new InvalidOperationException($"A {Type} conversion takes a number, not a text.");
        }
    }

    /// <summary>Applies a numeric conversion and returns a number; throws if the result is a text.</summary>
    public double ConvertToDouble(double raw, bool rawIsInteger = false)
    {
        object result = Convert(raw, rawIsInteger);
        return result is double d
            ? d
            : throw new InvalidOperationException($"The {Type} conversion produced a text; read the channel with ReadValues().");
    }

    internal static async ValueTask<Mdf4Conversion?> ReadAsync(ReadMode mode, BlockReader reader, long link, int depth)
    {
        if (link == 0)
        {
            return null;
        }

        if (reader.Conversions.TryGetValue(link, out Mdf4Conversion? cached))
        {
            return cached;
        }

        if (depth > reader.Options.MaxNestingDepth)
        {
            throw Mdf4FormatException.At(link, "Conversions are nested deeper than MaxNestingDepth");
        }

        if (!reader.ActiveConversions.Add(link))
        {
            throw Mdf4FormatException.At(link, "A conversion refers back to itself");
        }

        try
        {
            Mdf4Conversion conversion = await ParseAsync(mode, reader, link, depth).ConfigureAwait(false);

            // The recursion depth alone is not enough: a nested conversion may come from the cache,
            // already parsed for another channel, and stack arbitrarily many levels under this one.
            // The height counts every level, cached or not, and bounds evaluation as well.
            if (conversion.Height > reader.Options.MaxNestingDepth + 1)
            {
                throw Mdf4FormatException.At(link, "Conversions are nested deeper than MaxNestingDepth");
            }

            reader.Conversions[link] = conversion;
            return conversion;
        }
        finally
        {
            reader.ActiveConversions.Remove(link);
        }
    }

    private static async ValueTask<Mdf4Conversion> ParseAsync(ReadMode mode, BlockReader reader, long link, int depth)
    {
        RawBlock block = await reader.ReadBlockAsync(mode, link, "##CC").ConfigureAwait(false);
        var type = (Mdf4ConversionType)block.U8(0);
        ushort refCount = block.U16(4);
        ushort valCount = block.U16(6);
        if (block.Links.Length < 4 + refCount)
        {
            throw Mdf4FormatException.At(link, $"CC block declares {refCount} references but has {block.Links.Length - 4}");
        }

        // Checked before any referenced block is followed: a block that does not fit its type is
        // refused as a whole, not partly parsed and cached.
        CheckShape(link, type, valCount, refCount);

        bool bitfield = type == Mdf4ConversionType.BitfieldText;
        double[] values = bitfield ? Array.Empty<double>() : new double[valCount];
        ulong[] masks = bitfield ? new ulong[valCount] : Array.Empty<ulong>();
        for (int i = 0; i < valCount; i++)
        {
            int offset = 24 + (i * 8);
            if (bitfield)
            {
                masks[i] = block.U64(offset);
            }
            else
            {
                values[i] = block.F64(offset);
            }
        }

        // Value-to-value tables are searched as sorted: keys that are not strictly increasing
        // would silently map values to the wrong entry.
        if (type is Mdf4ConversionType.ValueToValue or Mdf4ConversionType.ValueToValueInterpolated)
        {
            for (int i = 2; i < valCount; i += 2)
            {
                if (values[i].CompareTo(values[i - 2]) <= 0)
                {
                    throw Mdf4FormatException.At(link, $"The keys of a {type} conversion are not strictly increasing");
                }
            }

            if (double.IsNaN(values[0]))
            {
                throw Mdf4FormatException.At(link, $"The keys of a {type} conversion are not strictly increasing");
            }
        }

        // A range is searched as min..max: an inverted or NaN range could never match, and the
        // values it covers would silently map to the default.
        if (type is Mdf4ConversionType.ValueRangeToValue or Mdf4ConversionType.ValueRangeToText)
        {
            int step = type == Mdf4ConversionType.ValueRangeToValue ? 3 : 2;
            for (int i = 0; i + 1 < valCount; i += step)
            {
                if (double.IsNaN(values[i]) || double.IsNaN(values[i + 1]) || values[i] > values[i + 1])
                {
                    throw Mdf4FormatException.At(link, $"A {type} conversion has a range from {values[i]} to {values[i + 1]}");
                }
            }
        }

        var references = new object?[refCount];
        for (int i = 0; i < refCount; i++)
        {
            long reference = block.Links[4 + i];
            if (type == Mdf4ConversionType.Algebraic && reference == 0)
            {
                throw Mdf4FormatException.At(link, "An algebraic conversion requires a TX formula block");
            }

            if (reference == 0)
            {
                continue;
            }

            BlockHeader header = await reader.ReadHeaderAsync(mode, reference).ConfigureAwait(false);
            if (header.Id == "##CC" && !MayReferToConversions(type))
            {
                throw Mdf4FormatException.At(link, $"A {type} conversion cannot refer to a conversion");
            }

            if (type == Mdf4ConversionType.Algebraic && header.Id != "##TX")
            {
                throw Mdf4FormatException.At(link, "An algebraic conversion requires a TX formula block");
            }

            references[i] = header.Id == "##CC"
                ? await ReadAsync(mode, reader, reference, depth + 1).ConfigureAwait(false)
                : await TextBlocks.ReadTextAsync(mode, reader, reference).ConfigureAwait(false);
            if (bitfield && references[i] is Mdf4Conversion nested
                && nested.Type is not (Mdf4ConversionType.ValueToText or Mdf4ConversionType.ValueRangeToText))
            {
                throw Mdf4FormatException.At(link, $"A bitfield text conversion cannot use a {nested.Type} table for a mask");
            }
        }

        // Value/range-to-text tables pass the numeric raw value on to a nested conversion, which
        // therefore has to take a number.
        if (type is Mdf4ConversionType.ValueToText or Mdf4ConversionType.ValueRangeToText)
        {
            foreach (object? reference in references)
            {
                if (reference is Mdf4Conversion { TakesText: true } nested)
                {
                    throw Mdf4FormatException.At(link, $"A {type} conversion refers to a {nested.Type} conversion, which takes a text");
                }

            }
        }

        return new Mdf4Conversion(
            type,
            await TextBlocks.ReadTextAsync(mode, reader, block.Link(0)).ConfigureAwait(false),
            await TextBlocks.ReadTextAsync(mode, reader, block.Link(1)).ConfigureAwait(false),
            await TextBlocks.ReadTextAsync(mode, reader, block.Link(2)).ConfigureAwait(false),
            values,
            references,
            masks,
            reader.Options.MaxMetadataBlockSize)
        {
            Metadata = (await TextBlocks.ReadAsync(mode, reader, block.Link(2)).ConfigureAwait(false)).Metadata as Mdf4ConversionComment,
        };
    }

    /// <summary>
    /// The numbers of values and references each conversion type is defined with: no parameters
    /// for the identity, two linear and six rational parameters, a formula text, key/value pairs,
    /// range triples plus a default, one text per key plus a default, one value-to-text table per
    /// bit mask. A block that does not have them would otherwise be applied with missing
    /// parameters read as zero, or carry references nothing reads.
    /// </summary>
    private static void CheckShape(long link, Mdf4ConversionType type, int values, int references)
    {
        bool valid = type switch
        {
            Mdf4ConversionType.Identity => values == 0 && references == 0,
            Mdf4ConversionType.Linear => values == 2 && references == 0,
            Mdf4ConversionType.Rational => values == 6 && references == 0,
            Mdf4ConversionType.Algebraic => values == 0 && references == 1,
            Mdf4ConversionType.ValueToValueInterpolated or Mdf4ConversionType.ValueToValue => values >= 2 && values % 2 == 0 && references == 0,
            Mdf4ConversionType.ValueRangeToValue => values % 3 == 1 && references == 0,
            Mdf4ConversionType.ValueToText => references == values + 1,
            Mdf4ConversionType.ValueRangeToText => values % 2 == 0 && references == (values / 2) + 1,
            Mdf4ConversionType.TextToValue => values == references + 1,
            Mdf4ConversionType.TextToText => values == 0 && references % 2 == 1,
            Mdf4ConversionType.BitfieldText => values >= 1 && references == values,
            _ => true, // unknown types are refused when applied
        };

        if (!valid)
        {
            throw Mdf4FormatException.At(link, $"A {type} conversion cannot have {values} values and {references} references");
        }
    }

    /// <summary>
    /// Whether the references may be nested conversions: the outputs of the value and range text
    /// tables and the tables of a bitfield conversion. Keys and formulas are texts.
    /// </summary>
    private static bool MayReferToConversions(Mdf4ConversionType type)
        => type is Mdf4ConversionType.ValueToText or Mdf4ConversionType.ValueRangeToText or Mdf4ConversionType.BitfieldText;

    private double Param(int index) => index < _values.Length ? _values[index] : 0;

    private double Table(double raw, bool interpolate)
    {
        int pairs = _values.Length / 2;
        if (pairs == 0 || double.IsNaN(raw))
        {
            // NaN compares false with every key; it stays NaN rather than becoming a table value.
            return raw;
        }

        double Key(int i) => _values[2 * i];
        double Val(int i) => _values[(2 * i) + 1];

        if (raw <= Key(0))
        {
            return Val(0);
        }

        if (raw >= Key(pairs - 1))
        {
            return Val(pairs - 1);
        }

        for (int i = 1; i < pairs; i++)
        {
            if (raw <= Key(i))
            {
                double k0 = Key(i - 1), k1 = Key(i);
                if (raw.Equals(k1))
                {
                    return Val(i);
                }

                if (interpolate)
                {
                    return Val(i - 1) + ((Val(i) - Val(i - 1)) * (raw - k0) / (k1 - k0));
                }

                // Nearest key; a tie goes to the lower one.
                return raw - k0 <= k1 - raw ? Val(i - 1) : Val(i);
            }
        }

        return Val(pairs - 1);
    }

    private double RangeToValue(double raw, bool rawIsInteger)
    {
        int ranges = (_values.Length - 1) / 3;
        for (int i = 0; i < ranges; i++)
        {
            if (InRange(raw, _values[3 * i], _values[(3 * i) + 1], rawIsInteger))
            {
                return _values[(3 * i) + 2];
            }
        }

        return _values.Length > 0 ? _values[_values.Length - 1] : raw;
    }

    private object ValueToText(double raw, bool rawIsInteger, ulong? unsigned = null)
    {
        int n = _values.Length;
        for (int i = 0; i < n; i++)
        {
            if (unsigned.HasValue ? CompareUnsigned(unsigned.Value, _values[i]) == 0 : _values[i].Equals(raw))
            {
                return Resolve(_references[i], raw, rawIsInteger, unsigned);
            }
        }

        return Resolve(_references[n], raw, rawIsInteger, unsigned);
    }

    private object RangeToText(double raw, bool rawIsInteger, ulong? unsigned = null)
    {
        int n = _values.Length / 2;
        for (int i = 0; i < n; i++)
        {
            double min = _values[2 * i], max = _values[(2 * i) + 1];
            if (unsigned.HasValue ? CompareUnsigned(unsigned.Value, min) >= 0 && CompareUnsigned(unsigned.Value, max) <= 0
                : InRange(raw, min, max, rawIsInteger))
            {
                return Resolve(_references[i], raw, rawIsInteger, unsigned);
            }
        }

        return Resolve(_references[n], raw, rawIsInteger, unsigned);
    }

    private static int CompareUnsigned(ulong raw, double bound)
    {
        // Compare in integer space when rounding the sample could merge distinct bit patterns.
        // CompareTo orders NaN below every number, so it cannot match an integer key.
        double rounded = raw;
        int comparison = rounded.CompareTo(bound);
        if (comparison != 0)
        {
            return comparison;
        }

        // UInt64.MaxValue and nearby values round up to 2^64 in binary64.
        return bound >= 18_446_744_073_709_551_616d ? -1 : raw.CompareTo((ulong)bound);
    }

    private static bool InRange(double raw, double min, double max, bool rawIsInteger)
        => rawIsInteger ? raw >= min && raw <= max : raw >= min && raw < max;

    private string ConvertBitfield(ulong raw)
    {
        var result = new StringBuilder();
        for (int i = 0; i < _masks.Length; i++)
        {
            string? name = null;
            string? text = _references[i] as string;
            if (_references[i] is Mdf4Conversion table)
            {
                name = table.Name;
                text = System.Convert.ToString(table.ApplyUnsigned(raw & _masks[i]), CultureInfo.InvariantCulture);
            }

            if (!string.IsNullOrEmpty(name) || !string.IsNullOrEmpty(text))
            {
                long length = (long)result.Length + (result.Length > 0 ? 1 : 0)
                    + (string.IsNullOrEmpty(name) ? 0L : (long)name!.Length + 1) + text.AsSpan().Length;
                if (length > _maxTextLength)
                {
                    throw new Mdf4FormatException("The converted bitfield text exceeds MaxMetadataBlockSize characters.");
                }

                if (result.Length > 0)
                {
                    result.Append('|');
                }

                if (!string.IsNullOrEmpty(name))
                {
                    result.Append(name).Append('=');
                }

                result.Append(text);
            }
        }

        return result.ToString();
    }

    private static object Resolve(object? reference, double raw, bool rawIsInteger, ulong? unsigned) => reference switch
    {
        string text => text,
        Mdf4Conversion { Type: Mdf4ConversionType.BitfieldText } => throw new NotSupportedException("Bitfield text conversions cannot be used as nested scale conversions."),
        Mdf4Conversion nested => unsigned.HasValue ? nested.ApplyUnsigned(unsigned.Value) : nested.Convert(raw, rawIsInteger),
        _ when unsigned.HasValue => unsigned.Value,
        _ => raw,
    };
}
