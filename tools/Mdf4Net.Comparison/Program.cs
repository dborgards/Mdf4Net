using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Mdf4Net.Comparison;

internal static class Program
{
    internal const string Output = "artifacts/reader-comparison";

    public static void Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Directory.CreateDirectory(Output);
        switch (args)
        {
            case ["check"]:
                var checks = new ComparisonTests();
                checks.Run();
                var report = new
                {
                    runtime = RuntimeInformation.FrameworkDescription,
                    os = RuntimeInformation.OSDescription,
                    architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                    mdf4Net = typeof(Mdf4File).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
                    checks.Series,
                    checks.MixedSeries,
                    checks.Samples,
                    checks.FixtureDifferences,
                    checks.ExchangeFiles,
                    checks.ExchangeDifferences
                };
                File.WriteAllText(Path.Join(Output, "checks.json"), JsonSerializer.Serialize(report,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
                break;
            case ["bench"]:
                Benchmarks.Run();
                break;
            default:
                throw new ArgumentException("Expected 'check' or 'bench'. Run from the repository root.");
        }
    }

    // Only the small, known comparison inputs are eligible for the free AsamMdf package.
    internal static void CheckSize(string path)
    {
        if (new FileInfo(path).Length > 50_000_000)
            throw new InvalidDataException($"Comparison input exceeds 50 MB: {path}");
    }
}
