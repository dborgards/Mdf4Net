# Mdf4Net

[![CI](https://github.com/dborgards/Mdf4Net/actions/workflows/ci.yml/badge.svg)](https://github.com/dborgards/Mdf4Net/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/Mdf4Net.svg)](https://www.nuget.org/packages/Mdf4Net)
[![NuGet Downloads](https://img.shields.io/nuget/dt/Mdf4Net)](https://www.nuget.org/packages/Mdf4Net)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![Docs](https://img.shields.io/badge/docs-www.mdf4.net-10303a)](https://www.mdf4.net/)

Read **record-oriented MDF 4.00, 4.10 and 4.20** and **column-oriented MDF 4.20** measurement files
in pure C#. Write record-oriented MDF 4.10 or 4.20, or opt into column-oriented storage with
MDF 4.20. See [format coverage](#format-coverage) for the supported features. The strong-named
package targets `netstandard2.0` and `net10.0` and has no native dependencies.

MDF is the standard file format for measurement data in automotive and industrial engineering:
signal recordings from ECUs, data loggers and test benches, and raw bus traffic (CAN, CAN FD, LIN,
…) for later decoding. Mdf4Net exchanges files in supported layouts with tools such as asammdf,
CANape, CANoe and MATLAB.

```
dotnet add package Mdf4Net
```

## Quick start

### Write signals

```csharp
using Mdf4Net;

using var writer = Mdf4Writer.Create("drive.mf4", new Mdf4WriterOptions
{
    Compression = Mdf4Compression.TransposedDeflate,   // DZ blocks
    Comment = "Test drive 42",
});

var engine = new Mdf4ChannelGroupDefinition("Engine");
engine.AddTime();                                       // master channel "t", seconds
var rpm = engine.Add(new Mdf4ChannelDefinition("Rpm", Mdf4DataType.UnsignedIntegerLe, 16)
{
    Unit = "1/min",
    Conversion = Mdf4ConversionDefinition.Linear(factor: 0.25),
});
var coolant = engine.Add(Mdf4ChannelDefinition.Float32("CoolantTemp"));
var state = engine.Add(new Mdf4ChannelDefinition("State", Mdf4DataType.UnsignedIntegerLe, 8)
{
    Conversion = Mdf4ConversionDefinition.ValueToText(
        new Dictionary<double, string> { [0] = "Off", [1] = "Idle", [2] = "Run" }),
});

Mdf4ChannelGroupWriter group = writer.AddChannelGroup(engine);
group.BeginRecord(0.010)
    .SetPhysical(rpm, 2400)       // inverts the linear conversion: raw 9600
    .Set(coolant, 87.5)
    .Set(state, 2L)
    .Commit();
```

### Mark invalid samples

Set `CanBeInvalid` on a channel that can miss a value. `SetInvalid` sets the invalidation bit;
a later `Set` on the same record clears it.

```csharp
using Mdf4Net;

using var writer = Mdf4Writer.Create("sensor.mf4");
var sensors = new Mdf4ChannelGroupDefinition("Sensors");
sensors.AddTime();
var pressure = sensors.Add(new Mdf4ChannelDefinition("Pressure", Mdf4DataType.FloatLe, 32)
{
    CanBeInvalid = true,
});
Mdf4ChannelGroupWriter group = writer.AddChannelGroup(sensors);
group.BeginRecord(0.010).Set(pressure, 2.0).Commit();
group.BeginRecord(0.020).SetInvalid(pressure).Commit();
```

`ReadDoubles()` returns `NaN` where a sample is invalid.

### Record signals at different rates

Put signals sampled at different times in separate channel groups and give each group its own
time master. You can call `AddChannelGroup` until the first call to `Complete()` or `Dispose()`.

```csharp
using Mdf4Net;

using var writer = Mdf4Writer.Create("rates.mf4");

var fast = new Mdf4ChannelGroupDefinition("Engine");
fast.AddTime();
var rpm = fast.Add(Mdf4ChannelDefinition.UInt16("Rpm"));
var engine = writer.AddChannelGroup(fast);

var slow = new Mdf4ChannelGroupDefinition("Temperatures");
slow.AddTime();
var coolant = slow.Add(Mdf4ChannelDefinition.Float32("CoolantTemp"));
var temperatures = writer.AddChannelGroup(slow);

for (int tick = 0; tick < 100; tick++)
{
    double time = tick * 0.01;
    engine.BeginRecord(time).Set(rpm, 2400L).Commit();
    if (tick % 10 == 0)
    {
        temperatures.BeginRecord(time).Set(coolant, 87.5).Commit();
    }
}

writer.Flush();
```

The engine group has one record every 10 ms and the temperature group has one every 100 ms.
Each group buffers records and writes data blocks as its buffer fills. `Flush()` writes the
remaining buffered records and flushes the stream. At that point the file contains its metadata
and every committed record. A reader that supports unfinalized MDF can reopen it while the writer
is active or after an interruption that prevents finalization. At that stage the identification
says `UnFinMF`. Mdf4Net reads such files, and `Mdf4Finalizer.Finalize(path)` turns an interrupted
recording into a finalized file.
`Complete()` writes any remaining data, updates cycle counts and sets the identification to `MDF`.
When the example exits its scope normally, `using var` calls `Dispose()` and the file is finalized.
`Dispose()` also calls `Complete()` when you pass `leaveOpen: true`. That option keeps the supplied
stream open after completion.

### Read a flushed recording

After `Flush()`, Mdf4Net can open the same path while the writer is still active, or after an
interruption that left the identification as `UnFinMF`. `CycleCount` then reflects the records
that are actually stored.

```csharp
writer.Flush();

using var snapshot = Mdf4File.Open("rates.mf4");
bool finished = snapshot.IsFinalized;    // false
ulong records = snapshot.FindChannel("Rpm")!.ChannelGroup.CycleCount;
double[] values = snapshot.FindChannel("Rpm")!.ReadDoubles();
```

### Finalize an interrupted recording

When the writer never completed, `Mdf4Finalizer.Finalize` repairs the file in place and returns
the retained record counts, in file order. The original is replaced only after the repaired copy
has been validated.

```csharp
IReadOnlyList<long> counts = Mdf4Finalizer.Finalize("recording.mf4");

using var file = Mdf4File.Open("recording.mf4");
bool finished = file.IsFinalized;    // true
```

### Read signals

```csharp
using var file = Mdf4File.Open("drive.mf4");

Mdf4Channel rpm = file.FindChannel("Rpm")!;
double[] time = rpm.ChannelGroup.ReadTimestamps();
double[] values = rpm.ReadDoubles();            // physical values; NaN where invalid
object?[] states = file.FindChannel("State")!.ReadValues();   // "Off", "Idle", "Run", …

foreach (Mdf4ChannelGroup cg in file.ChannelGroups)
{
    Console.WriteLine($"{cg.Name}: {string.Join(", ", cg.Channels.Select(c => c.Name))}");
}
```

`Open` reads the file metadata. Whole-channel methods decode the selected channel into an array.
Whole reads of variable-length channels also load and cache their signal data, within the
configured limits. Use a range or enumerate numeric samples when you only need part of a recording.

```csharp
long first = rpm.ChannelGroup.FindRecord(time: 3600.0);
double[] windowTimes = rpm.ChannelGroup.ReadTimestamps(first, count: 10_000);
double[] windowValues = rpm.ReadDoubles(first, count: 10_000);
foreach (Mdf4Sample sample in rpm.EnumerateDoubles())
{
    Console.WriteLine(sample.Value);
}
```

`FindRecord` assumes that valid master timestamps are nondecreasing. It skips invalid timestamps
and returns the first matching record index, or the number of readable records if none matches.
For finalized VLSD groups that number can differ from the declared `CycleCount`.

Sorted groups index data block sizes on the first range read, then read or inflate only blocks
that overlap the requested records. For unsorted groups, the reader scans interleaved record IDs
up to the requested range. In a finalized file `CycleCount` comes from the group metadata. For an
unfinalized file it is computed on first access.

For exact counters and bit fields, [read typed raw values](docs/reading.md#typed-raw-values)
before conversion. For example, `counter.ReadRawValues<ulong>(first, 1_000)` returns
a `ulong?[]` with `null` at each invalid sample.

For cancellable I/O, use `OpenAsync`, `FindRecordAsync`, `ReadTimestampsAsync`,
`ReadDoublesAsync` and `ReadRawValuesAsync<T>`. The [reading guide](docs/reading.md#cancellable-range-reads) shows
how to pass a cancellation token through a window request and reuse a file across requests.
Try the [terminal viewer](docs/reading.md#terminal-viewer) to explore a recording locally.

### Record events

Events are time-synchronized markers, triggers or interruptions. A range end must refer to a
start of the same type from the same writer. Leave the scope empty for a file-wide event.

```csharp
writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.Marker, 1.25)
{
    Name = "Valve",
    Comment = "manual",
    Cause = Mdf4EventCause.User,
});
Mdf4Event begin = writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.RecordingInterrupt, 2)
{
    Range = Mdf4EventRange.Begin,
});
writer.AddEvent(new Mdf4EventDefinition(Mdf4EventType.RecordingInterrupt, 3)
{
    Range = Mdf4EventRange.End,
    RangeBegin = begin,
});
```

```csharp
foreach (Mdf4Event ev in file.Events)
{
    Console.WriteLine($"{ev.Type} at {ev.Time}: {ev.Name}");
}
```

### Attach files

An attachment can be embedded, optionally compressed, or stored as a path reference. Adding an
external reference does not open that path.

```csharp
byte[] notes = System.Text.Encoding.UTF8.GetBytes("Test bench settings");
byte[] payload = new byte[1024];
writer.AddAttachment(new Mdf4AttachmentDefinition("notes.txt", "text/plain", notes)
{
    Comment = "Parameters",
});
writer.AddAttachment(new Mdf4AttachmentDefinition("capture.bin", "application/octet-stream", payload)
{
    Compress = true,
});
writer.AddAttachment(new Mdf4AttachmentDefinition("device/configuration.ini", "text/plain"));
```

```csharp
foreach (Mdf4Attachment attachment in file.Attachments)
{
    if (attachment.IsEmbedded)
    {
        using Stream content = attachment.Open();
    }
}
```

### Log CAN / CAN FD frames

```csharp
using Mdf4Net.BusLogging;

CanDataFrameWriter can = writer.AddCanDataFrameGroup(new CanBusLoggingOptions { NetworkName = "CAN1" });
can.Write(0.0012, 0x181, pdoBytes);                                   // classic CAN
can.Write(0.0015, 0x18FF0102, fdBytes, CanFrameFlags.Extended | CanFrameFlags.FlexibleDataRate);

IReadOnlyList<CanDataFrame> frames = Mdf4File.Open("can.mf4").ReadCanDataFrames();
```

The group follows the ASAM bus logging layout (`CAN_DataFrame` with `ID`, `IDE`, `DLC`,
`DataLength`, `DataBytes`, `BusChannel`, `Dir`, `EDL`, `BRS`, `ESI`). The interop job checks that
asammdf's `extract_bus_logging` decodes such a file against a DBC; tools that follow the same ASAM
convention read it the same way.

### Write column-oriented MDF 4.20

Set `UseColumnStorage` on each group you want to store in `LD` lists with separate value and
invalidation blocks. Put each independently read signal in its own group and reference the group
that owns the master channel. Write one sample per group for each master sample.

```csharp
using var writer = Mdf4Writer.Create("columns.mf4", new Mdf4WriterOptions { Version = Mdf4Version.V420 });
var clock = new Mdf4ChannelGroupDefinition("Clock") { UseColumnStorage = true };
clock.AddTime();
Mdf4ChannelGroupWriter time = writer.AddChannelGroup(clock);

var engine = new Mdf4ChannelGroupDefinition("Engine speed") { UseColumnStorage = true, RemoteMaster = time };
Mdf4ChannelDefinition rpm = engine.Add(Mdf4ChannelDefinition.UInt16("rpm"));
Mdf4ChannelGroupWriter speed = writer.AddChannelGroup(engine);

time.BeginRecord(0.5).Commit();
speed.BeginRecord().Set(rpm, 1800L).Commit();
```

## Format coverage

The [MDF 4.2.0 coverage audit](docs/mdf420-coverage-audit.md) maps the reader, writer and
test evidence to the block types listed by ASAM.

| Area | Read | Write |
| --- | :---: | :---: |
| MDF 4.00 / 4.10 / 4.20 identification, unfinalized files (`UnFinMF`) | ✅ | 4.10, 4.20 |
| Sorted data groups | ✅ | ✅ (one group per data group) |
| Unsorted data groups (record IDs of 1/2/4/8 bytes) | ✅ | 4-byte IDs |
| DT, DL, DZ (deflate, transposed deflate), HL | ✅ | ✅ |
| Integers 1–64 bit at any bit offset, little and big endian | ✅ | ✅ |
| Floats 16/32/64 bit, both byte orders | ✅ | ✅ |
| Complex samples (MDF 4.20), two 16/32/64-bit components, both byte orders | ✅ | ✅ |
| Strings (Latin-1, UTF-8, UTF-16 LE/BE), byte arrays, MIME | ✅ | ✅ |
| CANopen DATE / TIME | ✅ | ✅ |
| Variable-length data: SD blocks | ✅ | ✅ |
| Variable-length data: VLSD channel groups | ✅ | ✅ |
| Maximum-length channels | ✅ | ✅ |
| Virtual master/data channels | ✅ | — |
| Invalidation bits | ✅ | ✅ |
| Remote master channel groups (`cg_cg_master`, MDF 4.20) | ✅ | ✅ (column groups) |
| Structures (CN compositions) | ✅ | ✅ |
| Arrays (CA blocks) | CN, CG and DG templates | Fixed numeric CN templates, optional fixed axes |
| Conversions: identity, linear, rational, value↔value tables, ranges, value/range→text, text→value, text→text | ✅ | ✅ (implicit identity) |
| Conversions: nested scale conversions in value/range→text tables | ✅ | — |
| Conversions: bitfield text (MDF 4.20) | ✅ | ✅ (value-to-text or range-to-text tables) |
| Conversions: algebraic (CC type 3) | Expression subset, explicit input bindings | Supported syntax |
| Source information, file history, comments (TX and MD/XML) | ✅ | ✅ |
| Bus logging: CAN / CAN FD data frames | ✅ | ✅ |
| Default X links, event parents and event attachments | ✅ | ✅ |
| Events (EV): markers, triggers and interruptions | ✅ | ✅ |
| Attachments (AT), embedded or external | ✅ | ✅ |
| Column-oriented storage (LD/DV/DI, MDF 4.20), including deflate and transposed deflate | ✅ | ✅ |
| Channel hierarchies (CH) | ✅ | ✅ |
| Sample reduction | SR/RD and LD with RV/RI | SR/RD for numeric time series |
| MDF 4.20 event signals | EV templates and signal fields | — |
| CAN remote, error and overload frames | ✅ | ✅ |
| LIN and Ethernet event layouts | ✅ | ✅ |
| FlexRay and MOST bus events | Recognized structures | — |
| MDF 3.x | — | — |

Algebraic conversions support arithmetic, powers, comparisons, logical operators and
functions such as `IF`, `MIN` and `MAX`. Names are case-insensitive. Automatic sample
conversion binds `X` or `X1`. Supply numbered inputs explicitly with
`conversion.EvaluateFormula(x1, x2)`. Formula text and raw samples remain accessible
for unsupported expressions. See the [coverage audit](docs/mdf420-coverage-audit.md) for the limits.

For bitfield text, give each mask table an explicit default label when exchanging files.
If a table has no label for a value and no default, Mdf4Net displays the exact masked
integer in decimal. Other tools can render this fallback differently.

Typed MD/XML comments cover HD, FH, CG, CN, CC, SI, EV and AT. Edits preserve unknown
elements. The API models selected fields and retains other content as XML.
The [ASAM MDF 4.2.0 base standard](https://www.asam.net/fileadmin/Standards/MDF/TOC_MDF_V4.2.pdf)
defines the file format and identifies bus logging as an associated standard.

## Comparing .NET readers

<!-- --8<-- [start:reader-comparison] -->
Mdf4Net `0b10a598` · MdfLibrary.Managed 1.0.0 · AsamMdf 0.4.0

On macOS 27.2.1 (Arm64, .NET 10.0.12), each reader opened the same
MDF 4.10 files and returned a Float64 channel as a `double[]`. Each cell shows the median
**milliseconds / managed MiB allocated** across 15 warm-cache runs. The window starts near the end
of the file. AsamMdf uses sequential `Skip` and `Take` for this request.

| Storage and selection | Mdf4Net | MdfLibrary.Managed | AsamMdf |
| --- | ---: | ---: | ---: |
| Uncompressed, 262,144 values | 5.04 / 10.17 | 46.38 / 34.18 | 82.10 / 107.78 |
| Deflate, 262,144 values | 25.35 / 11.28 | 90.67 / 44.61 | 86.86 / 111.68 |
| Transposed deflate, 262,144 values | 14.78 / 14.30 | 83.16 / 50.48 | 87.30 / 116.16 |
| Uncompressed, 4,096 values | 0.41 / 0.26 | 0.50 / 0.66 | 94.58 / 105.82 |
| Deflate, 4,096 values | 1.56 / 0.52 | 3.26 / 1.31 | 89.28 / 109.71 |
| Transposed deflate, 4,096 values | 0.91 / 0.71 | 2.87 / 1.68 | 87.55 / 114.19 |

Across 65 reference series (10,597 values), Mdf4Net matched 65,
MdfLibrary.Managed matched 53 and AsamMdf matched 53.
These counts include 8 series mixing numbers and text. The chosen text projections
affect those results. All three readers returned every benchmark sample correctly.
<!-- --8<-- [end:reader-comparison] -->

This pre-0.5.0 sample covers a single signal with a repeating pattern. Allocations measure
managed bytes allocated per call. Peak RAM usage and performance on other layouts can differ.
[Reproduce the comparison and inspect the raw measurements](https://www.mdf4.net/reader-comparison/)
or see the [comparison source](tools/Mdf4Net.Comparison).

## Validation

Interoperability for the implemented features is tested with asammdf in both directions.
Official ASAM reference files and a complete ASAM conformance run are still open.
The [reader benchmarks](docs/benchmarks.md) cover execution time and managed allocations.

- **Interop job (CI):** `eng/interop/check_asammdf.py` has Mdf4Net write a set of scenario files
  (representative data types and bit layouts, the written conversions, block chaining, both compression
  modes, variable-length data, several groups, column-oriented MDF 4.20, CAN and CAN FD including DBC decoding)
  and checks them with [asammdf](https://github.com/danielhrisca/asammdf). Then asammdf writes
  its own files and Mdf4Net reads them. The job also uses [mdfr](https://github.com/ratal/mdfr)
  for [interleaved VLSD](docs/format-coverage.md#interoperability-limits). Both versions are pinned in `eng/interop/requirements.txt`.
- **CAN and CAN FD interoperability** runs in both directions with
  [MdfLibrary.Managed](https://github.com/sensboston/mdflib.net). The CI job checks all 16
  CAN FD DLCs followed by a classic CAN frame, including lengths, payloads, identifiers,
  flags, bus and timestamps. It compares stored and converted lengths.
  Run it locally with `dotnet run -c Release --project tools/Mdf4Net.ManagedInterop`.
- **Fixtures:** files written by asammdf are committed under `tests/Mdf4Net.Tests/Fixtures`, so
  the reader is checked against them on every test run, on every platform.
- **Robustness:** the reader is driven through truncations of a sample file at every third byte,
  thousands of random corruptions and rewired block links; the only acceptable outcome is success or
  `Mdf4FormatException` (see [SECURITY.md](SECURITY.md)).

**asammdf and MDF 4.20 column storage:** Unmodified asammdf 8.8.35 cannot open the
plain or transposed column-storage fixtures. CI uses a workaround in the Python
test reader, not in Mdf4Net or in the files it writes. For exchange with asammdf
8.8.35, use the default record-oriented layout (`UseColumnStorage = false`).
The tested asammdf development snapshot (9.0.0.dev33) reads both column fixtures
by file path but still fails to read the channels from `BytesIO`.
See [issue #81](https://github.com/dborgards/Mdf4Net/issues/81) for the test matrix
and the criteria for removing the workaround.

For an additional check on Windows, the free *Vector MDF Validator* can be run over files the
interop probe writes (`dotnet run --project tools/Mdf4Net.InteropProbe -- write <dir>`).

Mdf4Net was implemented from the publicly documented parts of the format and validated against the
behaviour of open implementations; it contains no code from them.

## Reading untrusted files

Every length and count in an MDF file is attacker-controlled when the file comes from elsewhere.
`Mdf4ReaderOptions` bounds metadata block size, decompressed block size, record size, signal data
per file, embedded attachment size, virtual record count and nesting depth. The reader checks
block chains for cycles and disables DTD processing for MD blocks. See [SECURITY.md](SECURITY.md)
for the threat model and how to report a problem.

## Supply chain

Each release ships a CycloneDX 1.6 SBOM enriched for BSI TR-03183-2, plus signed build-provenance
and SBOM attestations — see [docs/supply-chain.md](docs/supply-chain.md).

## Versioning and releases

[Semantic Versioning](https://semver.org/), computed from [Conventional Commits](https://www.conventionalcommits.org/)
by semantic-release — see [docs/release-process.md](docs/release-process.md) and the
[changelog](CHANGELOG.md).

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md). Bug reports with a small `.mf4` file that shows the problem
are the most useful kind.

## License

[MIT](LICENSE). ASAM and MDF are names of ASAM e.V.; this project is not affiliated with or endorsed
by ASAM.
