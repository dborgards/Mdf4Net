using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using AsamMdf;
using MdfLibrary;

namespace Mdf4Net.Comparison;

internal sealed class ComparisonTests
{
    private const string Fixtures = "tests/Mdf4Net.Tests/Fixtures/asammdf";
    private const string Managed = "MdfLibrary.Managed";
    private const string Asam = "AsamMdf";
    internal record Difference(string Reader, string File, string Channel, string Reason);

    public int Series { get; private set; }
    public int MixedSeries { get; private set; }
    public int Samples { get; private set; }
    public List<Difference> FixtureDifferences { get; } = [];
    public List<Difference> ExchangeDifferences { get; } = [];
    public int ExchangeFiles { get; private set; }

    internal void Run()
    {
        CheckLateMismatch();
        foreach (string json in Directory.GetFiles(Fixtures, "*.json").Order(StringComparer.Ordinal))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(json));
            foreach (var channel in doc.RootElement.GetProperty("channels").EnumerateArray())
            {
                var values = channel.GetProperty("values").EnumerateArray().ToArray();
                string name = channel.GetProperty("name").GetString()!;
                if (values.Any(IsText) && !values.All(IsText)) MixedSeries++;
                Series++;
                Samples += values.Length;
                Check(Path.ChangeExtension(json, "mf4"), name, values, FixtureDifferences);
            }
        }
        if (Series < 65 || Samples < 10_597)
            throw new InvalidDataException("Incomplete reference set.");

        // Keep generated files separate from the fixture score.
        var counts = JsonSerializer.SerializeToElement(new[] { 1, 2, 3 }).EnumerateArray().ToArray();
        foreach (string path in Exchange.WriteFiles())
        {
            Check(path, "Count", counts, ExchangeDifferences);
            ExchangeFiles++;
        }
    }

    private static bool IsText(JsonElement value) => value.ValueKind == JsonValueKind.String;

    private static void Check(string path, string name, JsonElement[] expected, List<Difference> differences)
    {
        Program.CheckSize(path);
        string file = Path.GetFileNameWithoutExtension(path);
        bool text = expected.Any(IsText);
        foreach (string reader in new[] { "Mdf4Net", Managed, Asam })
        {
            object?[]? values;
            try
            {
                values = reader switch
                {
                    Managed => ReadManaged(path, name, text),
                    Asam => ReadAsam(path, name, text),
                    _ => ReadNet(path, name)
                };
            }
            catch (NullReferenceException) when (reader == Asam && name == "Count"
                && file is "columns" or "columns-transposed")
            {
                Record("NullReferenceException reading column data");
                continue;
            }

            if (values is null && reader == Managed && (file, name) is
                ("raw_remote_master", "r_value" or "r_chain") or ("raw_virtual_group", "v_time" or "v_index"))
            {
                Record("ReadData returned false");
                continue;
            }
            if (values is null || values.Length != expected.Length)
                throw new InvalidDataException($"{reader} {file}/{name}: expected {expected.Length} samples, got {values?.Length}.");

            if (FindDifference(reader, file, name, expected, values) is { } difference)
            {
                int i = difference.Index;
                string detail = $"Sample {i}: expected {expected[i]}, got {JsonSerializer.Serialize(values[i]?.ToString())}";
                if (!difference.Known)
                    throw new InvalidDataException($"{reader} {file}/{name}: {detail}");
                Record(detail);
            }

            void Record(string reason)
            {
                Console.WriteLine($"KNOWN {reader} {file}/{name}: {reason}");
                differences.Add(new Difference(reader, file, name, reason));
            }
        }
    }

    private static (int Index, bool Known)? FindDifference(
        string reader, string file, string name, JsonElement[] expected, object?[] values)
    {
        // Report one difference per series. Any unexpected value takes precedence.
        int? firstKnown = null;
        for (int i = 0; i < expected.Length; i++)
        {
            object wanted = ExpectedValue(expected[i]);
            if (Matches(wanted, values[i])) continue;
            if (!KnownMismatch(reader, file, name, i, wanted, values)) return (i, false);
            firstKnown ??= i;
        }
        return firstKnown is int index ? (index, true) : null;
    }

    private static void CheckLateMismatch()
    {
        // A zero is a known result for the missing and interpolated samples, but not for 10.
        var expected = JsonSerializer.SerializeToElement(new object[] { new { @float = "NaN" }, 2.5, 5.0, 7.5, 10.0 })
            .EnumerateArray().ToArray();
        (int Index, bool Known)? Compare(double last) =>
            FindDifference(Asam, "asammdf_numeric_c0", "a_table_nan", expected, [0d, 0d, 0d, 0d, last]);
        if (Compare(10) is not (0, true) || Compare(0) is not (4, false))
            throw new InvalidDataException("The comparison must reject an unexpected sample after known differences.");
    }

    private static bool KnownMismatch(string reader, string file, string name, int index, object expected, object?[] values)
    {
        if (file is "managed" or "managed-zlib" or "invalid-bit")
            return reader == Asam && name == "Count" && values.SequenceEqual(new object[] { 1U, 575U, 212968U });
        if (file is not ("asammdf_numeric_c0" or "asammdf_numeric_c1" or "asammdf_numeric_c2" or "asammdf_numeric_v420"))
            return false;
        // These projections follow the repeating inputs in eng/interop/check_asammdf.py.
        // AsamMdf 0.4.0 returns the same non-label text for the nested default conversion.
        const string NestedDefault = "\u0006\u0004\uFFFD?$@\uFFFDX@";
        return (reader, name, expected, values[index]) switch
        {
            (Managed or Asam, "a_state", 3d, "") => true,
            (Managed, "a_nested", 10d, "0") => index % 4 == 0,
            (Managed, "a_nested", 10d, "1") => index % 4 == 1,
            (Managed, "a_nested", 99d, "2") => index % 4 == 2,
            (Managed, "a_nested", "five", "5") => index % 4 == 3,
            (Asam, "a_nested", 10d or 99d, NestedDefault) => true,
            (Asam, "a_table_nan", double.NaN or 2.5d or 5d or 7.5d, 0d) => true,
            _ => false
        };
    }

    private static object ExpectedValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Number => value.GetDouble(),
        JsonValueKind.Object => double.Parse(value.GetProperty("float").GetString()!, CultureInfo.InvariantCulture),
        _ => throw new InvalidDataException($"Invalid sample expectation: {value}")
    };

    private static bool Matches(object expected, object? actual)
    {
        if (expected is string label) return label.Equals(actual);
        double number = (double)expected;
        // Mixed text/numeric channels can expose a formatted number through a string API.
        if (!double.TryParse(actual?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
            return false;
        return number.Equals(value) || (double.IsFinite(number) && Math.Abs(number - value) <= 1e-10 + Math.Abs(number) * 1e-12);
    }

    private static object?[] ReadNet(string path, string name)
    {
        using var file = Mdf4File.Open(path);
        return (file.FindChannel(name) ?? throw new InvalidDataException(name)).ReadValues();
    }

    private static object[] ReadAsam(string path, string name, bool text)
    {
        using var reader = new Mdf4FileReader(path);
        var channel = reader.GetChannelReader(name);
        object[] Get<T>() => channel.GetValues<T>().Cast<object>().ToArray();
        return name switch
        {
            "a_u8" or "r_value" or "r_chain" => Get<byte>(),
            "a_u16" => Get<ushort>(),
            "a_u32" or "Count" => Get<uint>(),
            "a_u64" => Get<ulong>(),
            "a_i8" => Get<sbyte>(),
            "a_i16" => Get<short>(),
            "a_i32" or "m_slow" => Get<int>(),
            "a_i64" => Get<long>(),
            "a_f32" => Get<float>(),
            _ => text ? Get<string>() : Get<double>()
        };
    }

    private static object?[]? ReadManaged(string path, string name, bool text)
    {
        var reader = new MdfReader(path);
        try
        {
            if (!reader.ReadEverythingButData()) throw new InvalidDataException(path);
            foreach (var data in reader.Header.DataGroups)
            {
                foreach (var group in data.ChannelGroups)
                {
                    var channel = group.Channels.FirstOrDefault(c => c.Name == name);
                    if (channel is null) continue;
                    var observer = MdfLibrary.MdfLibrary.CreateChannelObserver(data, group, channel);
                    try
                    {
                        if (!reader.ReadData(data)) return null;
                        var values = new object?[observer.NofSamples];
                        for (ulong i = 0; i < observer.NofSamples; i++)
                        {
                            double value = 0;
                            string label = "";
                            if (text) values[i] = observer.GetEngValueAsString(i, ref label) ? label : null;
                            else values[i] = observer.GetEngValueAsFloat(i, ref value) ? value : null;
                        }
                        return values;
                    }
                    finally
                    {
                        observer.Dispose();
                    }
                }
            }
            throw new InvalidDataException($"{path}: missing channel {name}.");
        }
        finally
        {
            reader.Dispose();
        }
    }
}
