using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Mdf4Net;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length is < 1 or > 3)
{
    Console.Error.WriteLine("Usage: Mdf4Net.Viewer <file.mf4> [channel number] [start time]");
    return 2;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};
CancellationToken token = stop.Token;
try
{
    using var file = await Mdf4File.OpenAsync(args[0], cancellationToken: token);
    var channels = file.Channels.Where(c => c.IsNumeric && c.Conversion is null or
    { IsSupported: true, ProducesText: false, TakesText: false }).ToArray();
    if (args.Length == 1)
    {
        Console.WriteLine($"MDF {file.VersionText}    {channels.Length} numeric channels");
        for (int i = 0; i < channels.Length; i++)
        {
            var c = channels[i];
            Console.WriteLine($"{i,4}   {Label(c.ChannelGroup.Name),-20}  {Label(c.Name)}  {Label(c.Unit)}");
        }
        Console.WriteLine("Pass a channel number after the file name to plot its values.");
        return 0;
    }

    if (!int.TryParse(args[1], out int id) || id < 0 || id >= channels.Length)
    {
        Console.Error.WriteLine("Unknown channel number. Run with only the file name to list numeric channels.");
        return 2;
    }

    var channel = channels[id];
    var group = channel.ChannelGroup;
    long first = 0;
    if (args.Length == 3)
    {
        if (!double.TryParse(args[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double time) || !double.IsFinite(time))
        {
            Console.Error.WriteLine("The start time must be a finite number.");
            return 2;
        }
        first = await group.FindRecordAsync(time, token);
    }

    int width = 512;
    while (true)
    {
        double[] times = await group.ReadTimestampsAsync(first, width, token);
        double[] values = await channel.ReadDoublesAsync(first, width, token);
        Console.WriteLine($"\n{Label(channel.Name)}  {Label(channel.Unit)}    {values.Length} samples from record {first}");
        if (values.Length > 0)
        {
            Plot(values);
            string unit = group.ResolvedMasterChannel is { } master ? Label(master.Unit) : "record";
            Console.WriteLine($"Master range    {times[0]:G8} … {times[^1]:G8} {unit}");
        }
        else
        {
            Console.WriteLine("End of recording.");
        }

        Console.WriteLine("[n] next   [p] previous   [+/-] zoom   [number] jump to time   [q] quit");
        string? command = await Console.In.ReadLineAsync(token);
        switch (command?.Trim())
        {
            case null or "q": return 0;
            case "n": first += values.Length; break;
            case "p": first = Math.Max(0, first - width); break;
            case "+": width = Math.Max(16, width / 2); break;
            case "-": width = Math.Min(65_536, width * 2); break;
            default:
                if (double.TryParse(command, NumberStyles.Float, CultureInfo.InvariantCulture, out double target) && double.IsFinite(target))
                    first = await group.FindRecordAsync(target, token);
                else
                    Console.WriteLine("Enter a command or a finite master value.");
                break;
        }
    }
}
catch (OperationCanceledException) when (token.IsCancellationRequested)
{
    return 130;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or Mdf4FormatException or NotSupportedException)
{
    Console.Error.WriteLine(Label(error.Message));
    return 1;
}

// Do not send control sequences from file metadata to the terminal.
static string Label(string? text) => new((text ?? "").Where(c => !char.IsControl(c)).Take(100).ToArray());

static void Plot(double[] values)
{
    const int Height = 12;
    int columns = Math.Min(60, values.Length);
    var finite = values.Where(double.IsFinite).ToArray();
    if (finite.Length == 0)
    {
        Console.WriteLine("No finite values in this window.");
        return;
    }

    double min = finite.Min(), max = finite.Max();
    double scale = Math.Max(Math.Abs(min), Math.Abs(max));
    int Row(double v) => max > min
        ? (int)Math.Round((max / scale - v / scale) / (max / scale - min / scale) * (Height - 1))
        : Height / 2;

    // Draw the envelope of each bin so a brief peak survives zooming out.
    var plot = Enumerable.Range(0, Height).Select(_ => new string(' ', columns).ToCharArray()).ToArray();
    for (int x = 0; x < columns; x++)
    {
        int top = Height, bottom = -1;
        for (int i = x * values.Length / columns; i < (x + 1) * values.Length / columns; i++)
        {
            if (!double.IsFinite(values[i])) continue;
            int y = Row(values[i]);
            top = Math.Min(top, y);
            bottom = Math.Max(bottom, y);
        }
        for (int y = top; y <= bottom; y++)
            plot[y][x] = top == bottom ? '•' : '│';
    }

    Console.WriteLine($"Min {min:G6}    Max {max:G6}    Non-finite {values.Length - finite.Length}");
    foreach (char[] row in plot) Console.WriteLine($"  │{new string(row)}│");
}
