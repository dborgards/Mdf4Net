using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Mdf4Net;

#if DEBUG
Console.Error.WriteLine("Use Release configuration for published measurements.");
#endif
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
const int Records = 262_144;
const int Window = 4_096;
const int BlockSize = 256 * 1024;
const int Iterations = 11;
const int First = Records - Window - 17;
string directory = args.Length == 1 ? args[0] : "artifacts/benchmarks";
Directory.CreateDirectory(directory);
string environment = $"{RuntimeInformation.FrameworkDescription}, {RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}, {Environment.ProcessorCount} logical processors";
var report = new StringBuilder();
report.AppendLine($"Environment — {environment}");
report.AppendLine();
report.AppendLine($"Median of {Iterations} runs per case with {Records:N0} records and {BlockSize / 1024} KiB data blocks. Window reads return {Window:N0} values.");
report.AppendLine();
report.AppendLine("| Storage | File bytes | Operation | Median (ms) | Managed bytes per operation |");
report.AppendLine("| --- | ---: | --- | ---: | ---: |");
var results = new System.Collections.Generic.List<object>();

foreach (var compression in new[] { Mdf4Compression.None, Mdf4Compression.Deflate, Mdf4Compression.TransposedDeflate })
{
    string path = Path.Join(directory, compression + ".mf4");
    var options = new Mdf4WriterOptions
    {
        Compression = compression,
        StartTime = DateTimeOffset.UnixEpoch,
        DataBlockSize = BlockSize,
    };
    using (var writer = Mdf4Writer.Create(path, options))
    {
        var definition = new Mdf4ChannelGroupDefinition("Test bench");
        definition.AddTime();
        var value = definition.Add(Mdf4ChannelDefinition.Float64("Pressure"));
        var group = writer.AddChannelGroup(definition);
        for (int i = 0; i < Records; i++)
            group.BeginRecord(i / 1024d).Set(value, Pressure(i)).Commit();
    }

    long bytes = new FileInfo(path).Length;
    await Measure("Open and read full channel", bytes, Records, Verify, () =>
    {
        using var file = Mdf4File.Open(path);
        return new ValueTask<double[]>(file.FindChannel("Pressure")!.ReadDoubles());
    });
    await Measure("Open, find time and read window", bytes, Window, Verify, () =>
    {
        using var file = Mdf4File.Open(path);
        var channel = file.FindChannel("Pressure")!;
        long start = channel.ChannelGroup.FindRecord(First / 1024d);
        return new ValueTask<double[]>(channel.ReadDoubles(start, Window));
    });
    await Measure("Open, find time and read window (async)", bytes, Window, Verify, async () =>
    {
        using var file = await Mdf4File.OpenAsync(path);
        var channel = file.FindChannel("Pressure")!;
        long start = await channel.ChannelGroup.FindRecordAsync(First / 1024d);
        return await channel.ReadDoublesAsync(start, Window);
    });

    using var indexed = Mdf4File.Open(path);
    var signal = indexed.FindChannel("Pressure")!;
    await Measure("Indexed window", bytes, Window, Verify, () => new ValueTask<double[]>(signal.ReadDoubles(First, Window)));

    // Keep the pressure workload unchanged. Both counter cases return the same nullable
    // array, including missing records and integers that would lose precision as doubles.
    string counterPath = Path.Join(directory, compression + "-counter.mf4");
    using (var writer = Mdf4Writer.Create(counterPath, options))
    {
        var definition = new Mdf4ChannelGroupDefinition("Counters");
        var counter = definition.Add(new Mdf4ChannelDefinition("Counter", Mdf4DataType.UnsignedIntegerLe, 64) { CanBeInvalid = true });
        var group = writer.AddChannelGroup(definition);
        for (int i = 0; i < Records; i++)
        {
            var record = group.BeginRecord();
            if (Counter(i) is ulong sample)
                record.Set(counter, sample);
            record.Commit();
        }
    }

    long counterBytes = new FileInfo(counterPath).Length;
    using var counters = Mdf4File.Open(counterPath);
    var raw = counters.FindChannel("Counter")!;
    await Measure("Raw UInt64 window (object + LINQ)", counterBytes, Window, VerifyCounters,
        () => new ValueTask<ulong?[]>(raw.ReadRawValues(First, Window).Select(value => (ulong?)value).ToArray()));
    await Measure("Raw UInt64 window (typed)", counterBytes, Window, VerifyCounters,
        () => new ValueTask<ulong?[]>(raw.ReadRawValues<ulong>(First, Window)));

    async Task Measure<T>(string name, long fileBytes, int count, Action<T[], int> verify, Func<ValueTask<T[]>> operation)
    {
        // Warm both the file system and the decoder. A fresh file instance still builds
        // a fresh block index on every iteration of the open-and-read cases.
        for (int i = 0; i < 3; i++)
            verify(await operation(), count);

        var samples = new (double Ms, long Allocated)[Iterations];
        for (int i = 0; i < Iterations; i++)
        {
            long before = GC.GetTotalAllocatedBytes(precise: true);
            long start = Stopwatch.GetTimestamp();
            T[] values = await operation();
            double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            samples[i] = (elapsed, GC.GetTotalAllocatedBytes(precise: true) - before);
            verify(values, count);
        }

        double medianMs = samples.Select(s => s.Ms).Order().ElementAt(Iterations / 2);
        long medianBytes = samples.Select(s => s.Allocated).Order().ElementAt(Iterations / 2);
        report.AppendLine($"| {compression} | {fileBytes:N0} | {name} | {medianMs:F3} | {medianBytes:N0} |");
        results.Add(new
        {
            storage = compression.ToString(),
            fileBytes,
            operation = name,
            count,
            runs = samples.Select(s => new { ms = s.Ms, allocatedBytes = s.Allocated })
        });
    }
}

File.WriteAllText(Path.Join(directory, "results.json"), JsonSerializer.Serialize(new
{
    environment,
    records = Records,
    window = Window,
    blockBytes = BlockSize,
    results,
}, new JsonSerializerOptions { WriteIndented = true }));
File.WriteAllText(Path.Join(directory, "results.md"), report.ToString());
Console.Write(report);

static double Pressure(int i) => 50 + ((i * 73) % 4093) / 128d;

static ulong? Counter(int i) => i % 53 == 0 ? null : (1UL << 53) + (ulong)i;

static void VerifyCounters(ulong?[] values, int count)
{
    if (values.Length != count) throw new InvalidDataException($"Expected {count} counters, read {values.Length}.");
    for (int i = 0; i < count; i++)
        if (values[i] != Counter(First + i))
            throw new InvalidDataException($"Incorrect raw counter at {First + i}.");
}

static void Verify(double[] values, int count)
{
    if (values.Length != count) throw new InvalidDataException($"Expected {count} values, read {values.Length}.");
    int start = count == Records ? 0 : First;
    // Pressure uses multiples of 1/128. A lossless Float64 round trip must preserve every bit.
    for (int i = 0; i < count; i++)
        if (BitConverter.DoubleToInt64Bits(values[i]) != BitConverter.DoubleToInt64Bits(Pressure(start + i)))
            throw new InvalidDataException($"Incorrect sample at {start + i}.");
}
