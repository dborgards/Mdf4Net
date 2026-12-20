using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using AsamMdf;
using MdfLibrary;

namespace Mdf4Net.Comparison;

internal static class Benchmarks
{
    private const int Records = 262_144;
    private const int Window = 4_096;
    private const int First = Records - Window - 17;
    private const int Warmups = 3;
    private const int Runs = 15;

    private static readonly (string Name, Func<string, bool, double[]> Read)[] Readers =
    [
        ("Mdf4Net", ReadNet),
        ("MdfLibrary.Managed", ReadManaged),
        ("AsamMdf", ReadAsam)
    ];

    internal static void Run()
    {
        using var csv = new StreamWriter(Path.Join(Program.Output, "runs.csv"));
        csv.WriteLine("storage,operation,reader,iteration,ms,allocatedBytes");
        foreach (string storage in new[] { "None", "Deflate", "TransposedDeflate" })
        {
            string path = Path.Join(Program.Output, $"pressure-{storage}.mf4");
            Program.CheckSize(path);
            foreach (bool window in new[] { false, true })
            {
                string operation = window ? "window" : "full";
                for (int round = 0; round < Warmups + Runs; round++)
                {
                    // Rotate the first reader each round, including during warm-up.
                    for (int slot = 0; slot < Readers.Length; slot++)
                    {
                        var (name, read) = Readers[(round + slot) % Readers.Length];
                        long before = GC.GetTotalAllocatedBytes(precise: true);
                        long start = Stopwatch.GetTimestamp();
                        double[] values = read(path, window);
                        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        long bytes = GC.GetTotalAllocatedBytes(precise: true) - before;
                        Verify(values, window, $"{name}/{storage}/{operation}");
                        if (round >= Warmups)
                            csv.WriteLine($"{storage},{operation},{name},{round - Warmups + 1},{ms},{bytes}");
                    }
                }
            }
        }
    }

    private static void Verify(double[] values, bool window, string label)
    {
        if (values.Length != (window ? Window : Records))
            throw new InvalidDataException($"{label} returned {values.Length} values.");
        for (int i = 0; i < values.Length; i++)
        {
            int record = i + (window ? First : 0);
            double expected = 50 + (record * 73 % 4093) / 128d;
            if (values[i] != expected)
                throw new InvalidDataException($"{label} record {record}: expected {expected}, got {values[i]}.");
        }
    }

    private static double[] ReadNet(string path, bool window)
    {
        using var file = Mdf4File.Open(path);
        var channel = file.FindChannel("Pressure")!;
        return window ? channel.ReadDoubles(First, Window) : channel.ReadDoubles();
    }

    private static double[] ReadAsam(string path, bool window)
    {
        using var reader = new Mdf4FileReader(path);
        var values = reader.GetChannelReader("Pressure").GetValues<double>();
        return window ? values.Skip(First).Take(Window).ToArray() : values.ToArray();
    }

    private static double[] ReadManaged(string path, bool window)
    {
        var reader = new MdfReader(path);
        try
        {
            if (!reader.ReadMeasurementInfo()) throw new InvalidDataException($"Cannot read metadata in {path}.");
            var group = reader[0];
            var observer = MdfLibrary.MdfLibrary.CreateChannelObserverByChannelName(group, "Pressure");
            try
            {
                bool ok = window ? reader.ReadPartialData(group, First, First + Window - 1) : reader.ReadData(group);
                if (!ok) throw new InvalidDataException($"Cannot read data in {path}.");
                var values = new double[window ? Window : Records];
                ulong offset = window && observer.NofSamples != Window ? (ulong)First : 0UL;
                for (int i = 0; i < values.Length; i++)
                {
                    if (!observer.GetEngValueAsFloat(offset + (ulong)i, ref values[i]))
                        throw new InvalidDataException($"Cannot read sample {i} in {path}.");
                }
                return values;
            }
            finally
            {
                observer.Dispose();
            }
        }
        finally
        {
            reader.Dispose();
        }
    }
}
