using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Mdf4Net.BusLogging;

namespace Mdf4Net.InteropProbe;

/// <summary>
/// What a reader must see in a file: per channel the time stamps and physical values, and for
/// bus logging files the CAN frames. The JSON format is shared with eng/interop/check_asammdf.py.
/// </summary>
/// <remarks>
/// Complex values use <c>{"complex": [real, imaginary]}</c>, byte arrays use <c>{"hex": "..."}</c>. Channel groups
/// are identified by their position among all channel groups that hold channels, which is how
/// asammdf numbers its groups.
/// </remarks>
internal sealed class Expectation
{
    public List<ExpectedChannel> Channels { get; } = new();

    public List<CanDataFrame> Frames { get; } = new();

    public List<ExpectedEvent> Events { get; } = new();
    public List<ExpectedAttachment> Attachments { get; } = new();

    /// <summary>The measurement start time the file declares, if the scenario checks it.</summary>
    public DateTimeOffset? Start { get; set; }

    public static Expectation Load(string path)
    {
        JsonNode root = JsonNode.Parse(File.ReadAllText(path))!;
        var expectation = new Expectation();
        if (root["start"] is JsonNode start)
        {
            expectation.Start = DateTimeOffset.Parse(start.GetValue<string>(), CultureInfo.InvariantCulture);
        }

        foreach (JsonNode? node in root["channels"]?.AsArray() ?? new JsonArray())
        {
            expectation.Channels.Add(new ExpectedChannel(
                node!["group"]!.GetValue<int>(),
                node["name"]!.GetValue<string>(),
                node["unit"]?.GetValue<string>(),
                node["timestamps"]!.AsArray().Select(t => t!.GetValue<double>()).ToList(),
                node["values"]!.AsArray().Select(FromJson).ToList()));
        }

        foreach (JsonNode? node in root["can"]?.AsArray() ?? new JsonArray())
        {
            CanFrameFlags flags = (node!["ext"]!.GetValue<bool>() ? CanFrameFlags.Extended : 0)
                | (node["fd"]!.GetValue<bool>() ? CanFrameFlags.FlexibleDataRate : 0)
                | (node["brs"]?.GetValue<bool>() == true ? CanFrameFlags.BitRateSwitch : 0);
            expectation.Frames.Add(new CanDataFrame(
                node["t"]!.GetValue<double>(),
                node["id"]!.GetValue<uint>(),
                Convert.FromHexString(node["data"]!.GetValue<string>()),
                flags,
                node["bus"]!.GetValue<byte>(),
                node["tx"]?.GetValue<bool>() == true ? CanDirection.Transmit : CanDirection.Receive));
        }

        foreach (JsonNode? node in root["events"]?.AsArray() ?? new JsonArray())
        {
            expectation.Events.Add(new ExpectedEvent(node!["type"]!.GetValue<int>(), node["time"]!.GetValue<double>(),
                node["name"]?.GetValue<string>(), node["comment"]?.GetValue<string>(), node["range"]!.GetValue<int>(),
                node["cause"]!.GetValue<int>()));
        }

        foreach (JsonNode? item in root["attachments"]?.AsArray() ?? new JsonArray())
        {
            expectation.Attachments.Add(new ExpectedAttachment(item!["name"]!.GetValue<string>(), item["mime"]!.GetValue<string>(),
                item["comment"]?.GetValue<string>(), item["data"]?.GetValue<string>()));
        }

        return expectation;
    }

    public void Save(string path)
    {
        var channels = new JsonArray();
        foreach (ExpectedChannel channel in Channels)
        {
            channels.Add(new JsonObject
            {
                ["group"] = channel.Group,
                ["name"] = channel.Name,
                ["unit"] = channel.Unit,
                ["timestamps"] = new JsonArray(channel.Timestamps.Select(t => (JsonNode?)JsonValue.Create(t)).ToArray()),
                ["values"] = new JsonArray(channel.Values.Select(ToJson).ToArray()),
            });
        }

        var frames = new JsonArray();
        foreach (CanDataFrame frame in Frames)
        {
            frames.Add(new JsonObject
            {
                ["t"] = frame.Timestamp,
                ["id"] = frame.Id,
                ["ext"] = frame.IsExtended,
                ["fd"] = frame.IsFd,
                ["brs"] = (frame.Flags & CanFrameFlags.BitRateSwitch) != 0,
                ["bus"] = frame.BusChannel,
                ["tx"] = frame.Direction == CanDirection.Transmit,
                ["dlc"] = frame.Dlc,
                ["data"] = Convert.ToHexString(frame.Data.ToArray()),
            });
        }

        var root = new JsonObject { ["channels"] = channels, ["can"] = frames };
        if (Events.Count != 0)
        {
            root["events"] = new JsonArray(Events.Select(item => (JsonNode)new JsonObject
            {
                ["type"] = item.Type,
                ["time"] = item.Time,
                ["name"] = item.Name,
                ["comment"] = item.Comment,
                ["range"] = item.Range,
                ["cause"] = item.Cause,
            }).ToArray());
        }

        if (Attachments.Count != 0)
        {
            root["attachments"] = new JsonArray(Attachments.Select(item => (JsonNode)new JsonObject
            {
                ["name"] = item.Name,
                ["mime"] = item.Mime,
                ["comment"] = item.Comment,
                ["data"] = item.Data,
            }).ToArray());
        }

        if (Start is DateTimeOffset start)
        {
            root["start"] = start.ToString("O", CultureInfo.InvariantCulture);
        }

        File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
    }

    public async Task<List<string>> VerifyAsync(string path)
    {
        var problems = new List<string>();
        try
        {
            using Mdf4File file = await Mdf4File.OpenAsync(path);
            // asammdf computes the stored nanoseconds through a double (2,048 ns resolution near the
            // year 2500), so its files hold a start time to within a few microseconds.
            if (Start is DateTimeOffset start && (Math.Abs((file.StartTime - start).Ticks) > 40 || file.StartTime.Offset != start.Offset))
            {
                problems.Add($"start time {file.StartTime:O}, expected {start:O}");
            }

            List<Mdf4ChannelGroup> groups = file.ChannelGroups.Where(g => !g.IsVariableLengthSignalData).ToList();
            foreach (ExpectedChannel expected in Channels)
            {
                if (expected.Group >= groups.Count)
                {
                    problems.Add($"group {expected.Group} missing");
                    continue;
                }

                Mdf4ChannelGroup group = groups[expected.Group];
                Mdf4Channel? channel = group.FindChannel(expected.Name);
                if (channel is null)
                {
                    problems.Add($"group {expected.Group}: channel '{expected.Name}' missing");
                    continue;
                }

                string label = $"{expected.Group}/{expected.Name}";
                if (expected.Unit is not null && channel.Unit != expected.Unit)
                {
                    problems.Add($"{label}: unit '{channel.Unit}', expected '{expected.Unit}'");
                }

                int first = Math.Min(17, expected.Values.Count);
                int count = Math.Min(80, expected.Values.Count - first);
                object?[] window = channel.ReadValues(first, count);
                double[] times = group.ReadTimestamps(first, count);
                if (window.Length != count || times.Length != count
                    || window.Where((value, i) => !Same(value, expected.Values[first + i])).Any()
                    || times.Where((time, i) => !Close(time, expected.Timestamps[first + i])).Any())
                {
                    problems.Add($"{label}: ranged values or timestamps differ from the reference");
                }

                double[] asyncTimes = await group.ReadTimestampsAsync(first, count);
                if (!times.SequenceEqual(asyncTimes))
                    problems.Add($"{label}: asynchronous timestamps differ from the synchronous window");
                if (channel.IsNumeric && channel.Conversion?.ProducesText != true)
                {
                    double[] numbers = await channel.ReadDoublesAsync(first, count);
                    // Invalid samples are null in the object API and JSON, but NaN in double arrays.
                    if (numbers.Length != count || numbers.Where((value, i) => !Same(value, expected.Values[first + i] ?? double.NaN)).Any())
                        problems.Add($"{label}: asynchronous values differ from the reference");
                }

                double[] timestamps = group.ReadTimestamps();
                object?[] values = channel.ReadValues();
                if (values.Length != expected.Values.Count || timestamps.Length != expected.Timestamps.Count)
                {
                    problems.Add($"{label}: {values.Length} values / {timestamps.Length} time stamps, expected {expected.Values.Count} / {expected.Timestamps.Count}");
                    continue;
                }

                for (int i = 0; i < values.Length; i++)
                {
                    if (!Close(timestamps[i], expected.Timestamps[i]))
                    {
                        problems.Add($"{label}[{i}]: time {timestamps[i]}, expected {expected.Timestamps[i]}");
                        break;
                    }

                    if (!Same(values[i], expected.Values[i]))
                    {
                        problems.Add($"{label}[{i}]: {Show(values[i])}, expected {Show(expected.Values[i])}");
                        break;
                    }
                }
            }

            if (Frames.Count > 0)
            {
                IReadOnlyList<CanDataFrame> frames = file.ReadCanDataFrames();
                if (frames.Count != Frames.Count)
                {
                    problems.Add($"{frames.Count} CAN frames, expected {Frames.Count}");
                }
                else
                {
                    for (int i = 0; i < frames.Count; i++)
                    {
                        CanDataFrame a = frames[i], e = Frames[i];
                        if (!Close(a.Timestamp, e.Timestamp) || a.Id != e.Id || a.Flags != e.Flags || a.BusChannel != e.BusChannel
                            || a.Direction != e.Direction || !a.Data.Span.SequenceEqual(e.Data.Span))
                        {
                            problems.Add($"CAN frame {i}: {a}, expected {e}");
                            break;
                        }
                    }
                }
            }

            if (Events.Count != file.Events.Count)
            {
                problems.Add($"{file.Events.Count} events, expected {Events.Count}");
            }
            else
            {
                for (int i = 0; i < Events.Count; i++)
                {
                    Mdf4Event item = file.Events[i];
                    ExpectedEvent expected = Events[i];
                    if ((int)item.Type != expected.Type || (int)item.Cause != expected.Cause || (int)item.Range != expected.Range
                        || item.Time is not double time || !Close(time, expected.Time) || (item.Name ?? "") != (expected.Name ?? "")
                        || (item.Comment ?? "") != (expected.Comment ?? ""))
                    {
                        problems.Add($"Event {i} differs from {expected}");
                    }
                }
            }

            if (file.Attachments.Count != Attachments.Count)
            {
                problems.Add($"{file.Attachments.Count} attachments, expected {Attachments.Count}");
            }
            else
            {
                for (int i = 0; i < Attachments.Count; i++)
                {
                    Mdf4Attachment attachment = file.Attachments[i];
                    ExpectedAttachment expected = Attachments[i];
                    if (attachment.FileName != expected.Name || attachment.MimeType != expected.Mime || attachment.Comment != expected.Comment
                        || attachment.IsEmbedded != (expected.Data is not null))
                    {
                        problems.Add($"attachment {i} metadata differs from the reference");
                    }
                    else if (expected.Data is not null)
                    {
                        using Stream content = attachment.Open();
                        using var data = new MemoryStream();
                        content.CopyTo(data);
                        if (!data.ToArray().AsSpan().SequenceEqual(Convert.FromHexString(expected.Data)))
                        {
                            problems.Add($"attachment {i} content differs from the reference");
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is Mdf4FormatException or InvalidOperationException or NotSupportedException)
        {
            problems.Add($"{ex.GetType().Name}: {ex.Message}");
        }

        return problems;
    }

    private static bool Close(double a, double b)
        => a.Equals(b) || Math.Abs(a - b) <= 1e-9 * Math.Max(1, Math.Max(Math.Abs(a), Math.Abs(b)));

    private static bool Same(object? actual, object? expected) => (actual, expected) switch
    {
        (null, null) => true,
        (byte[] a, byte[] e) => a.AsSpan().SequenceEqual(e),
        (string a, string e) => a == e,
        (double a, double e) => Close(a, e) || (double.IsNaN(a) && double.IsNaN(e)),
        (Complex a, Complex e) => Close(a.Real, e.Real) && Close(a.Imaginary, e.Imaginary),
        _ => false,
    };

    private static string Show(object? value) => value switch
    {
        null => "null",
        byte[] bytes => "0x" + Convert.ToHexString(bytes),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    private static object? FromJson(JsonNode? node) => node switch
    {
        null => null,
        JsonObject o when o["hex"] is not null => Convert.FromHexString(o["hex"]!.GetValue<string>()),
        JsonObject o when o["float"] is not null => double.Parse(o["float"]!.GetValue<string>(), CultureInfo.InvariantCulture),
        JsonObject o when o["complex"] is JsonArray z => new Complex((double)FromJson(z[0])!, (double)FromJson(z[1])!),
        JsonValue v when v.TryGetValue(out string? s) => s,
        JsonValue v => v.GetValue<double>(),
        _ => throw new FormatException($"Unexpected JSON value {node.ToJsonString()}"),
    };

    private static JsonNode? ToJson(object? value) => value switch
    {
        null => null,
        byte[] bytes => new JsonObject { ["hex"] = Convert.ToHexString(bytes) },
        string s => JsonValue.Create(s),
        // JSON has no NaN or infinity; they travel as {"float": "NaN"}.
        double d when double.IsNaN(d) || double.IsInfinity(d) => new JsonObject { ["float"] = d.ToString(CultureInfo.InvariantCulture) },
        double d => JsonValue.Create(d),
        Complex z => new JsonObject { ["complex"] = new JsonArray(ToJson(z.Real), ToJson(z.Imaginary)) },
        _ => throw new FormatException($"Unexpected value type {value.GetType()}"),
    };
}

internal sealed record ExpectedChannel(int Group, string Name, string? Unit, List<double> Timestamps, List<object?> Values);

internal sealed record ExpectedEvent(int Type, double Time, string? Name, string? Comment, int Range, int Cause);
internal sealed record ExpectedAttachment(string Name, string Mime, string? Comment, string? Data);
