---
title: Read and write MDF 4 measurement files in C#
description: Mdf4Net reads and writes ASAM MDF 4 (MF4) measurement data files in pure .NET, with CAN and CAN FD bus logging and no native dependencies.
hide:
  - navigation
  - toc
---

<div class="m4-home" markdown>

<section class="m4-hero" markdown>
<div class="m4-hero__grid" markdown>
<div markdown>

<span class="m4-hero__eyebrow">.NET · MDF 4.20 · MF4 · CAN FD · no native dependencies</span>

# Read and write <em>MDF 4</em> measurement files in C\# { .m4-hero__title }

Open recordings from ECUs, data loggers and test benches, and write your own: sorted and
unsorted data groups, deflate-compressed blocks, conversions, bus logging and column-oriented
MDF 4.20, in a single strong-named package.
{ .m4-hero__lead }

<div class="m4-hero__actions" markdown>
[Get started](getting-started.md){ .md-button .md-button--primary }
[API reference](api/index.md){ .md-button }
[:fontawesome-brands-github: GitHub](https://github.com/dborgards/Mdf4Net){ .md-button }
</div>

<div class="m4-hero__badges" markdown>
[![NuGet](https://img.shields.io/nuget/v/Mdf4Net?style=flat-square&logo=nuget&label=nuget&color=f5a623)](https://www.nuget.org/packages/Mdf4Net)
[![CI](https://img.shields.io/github/actions/workflow/status/dborgards/Mdf4Net/ci.yml?branch=main&style=flat-square&logo=github&label=CI)](https://github.com/dborgards/Mdf4Net/actions/workflows/ci.yml)
![Targets](https://img.shields.io/badge/targets-netstandard2.0%20%7C%20net10.0-512bd4?style=flat-square&logo=dotnet)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue?style=flat-square)](https://github.com/dborgards/Mdf4Net/blob/main/LICENSE)
</div>

</div>
<div class="m4-hero__code" markdown>

```csharp title="Write a signal with a conversion"
using Mdf4Net;

using var writer = Mdf4Writer.Create("drive.mf4", new Mdf4WriterOptions
{
    Compression = Mdf4Compression.TransposedDeflate,
});

var engine = new Mdf4ChannelGroupDefinition("Engine");
engine.AddTime();                                  // master channel "t", seconds
var rpm = engine.Add(new Mdf4ChannelDefinition("Rpm", Mdf4DataType.UnsignedIntegerLe, 16)
{
    Unit = "1/min",
    Conversion = Mdf4ConversionDefinition.Linear(factor: 0.25),
});

var group = writer.AddChannelGroup(engine);
group.BeginRecord(0.010).SetPhysical(rpm, 2400).Commit();
```

</div>
</div>
</section>

<section class="m4-section" markdown>

## What a recording needs

Mdf4Net is implemented from the publicly documented parts of the format. It reads
**record-oriented MDF 4.00, 4.10 and 4.20** and **column-oriented MDF 4.20** files, and writes
record-oriented 4.10 or 4.20, or column-oriented 4.20.
{ .m4-section__lead }

<div class="grid cards" markdown>

-   :material-pencil-outline:{ .lg .middle } __Writing__

    ---

    Channel groups with their own time master, integer, float, complex and string channels,
    invalidation bits, and conversions that are inverted for you when you set a physical value.

    [:octicons-arrow-right-24: Writing signals](writing.md)

-   :material-file-search-outline:{ .lg .middle } __Reading__

    ---

    Whole-channel reads, ranges by record or by time, and enumeration of numeric samples. Unsorted
    groups, variable-length data and unfinalized files are read too.

    [:octicons-arrow-right-24: Reading signals](reading.md)

-   :material-lifebuoy:{ .lg .middle } __Recordings that survive__

    ---

    Flush a recording and read it while it is still running, or repair an interrupted one with
    `Mdf4Finalizer` so that it becomes a finalized file.

    [:octicons-arrow-right-24: Recording lifecycle](recording-lifecycle.md)

-   :material-flag-outline:{ .lg .middle } __Events and attachments__

    ---

    Time-synchronized markers, triggers and interruptions, and files embedded in, or referenced
    from, the recording.

    [:octicons-arrow-right-24: Events and attachments](events-attachments.md)

-   :material-lan:{ .lg .middle } __CAN and CAN FD__

    ---

    Log data frames in the ASAM bus logging layout and read them back, ready for DBC decoding in
    tools that follow the same convention.

    [:octicons-arrow-right-24: Bus logging](bus-logging.md)

-   :material-view-column-outline:{ .lg .middle } __Column-oriented storage__

    ---

    MDF 4.20 `LD` lists with separate value and invalidation blocks, including deflate and
    transposed deflate.

    [:octicons-arrow-right-24: Column-oriented storage](column-storage.md)

</div>

</section>

<section class="m4-section" markdown>

## Checked, not assumed

Files are exchanged with other implementations in both directions, and the reader is built to
treat every length and count in a file as attacker-controlled.
{ .m4-section__lead }

<div class="grid cards m4-cards-2" markdown>

-   :material-swap-horizontal:{ .lg .middle } __Interoperability__

    ---

    A CI job has Mdf4Net write scenario files and verifies every value with asammdf, then reads
    files that asammdf wrote. Files from asammdf are also committed as fixtures.

    [:octicons-arrow-right-24: Validation](validation.md) ·
    [Format coverage](format-coverage.md) ·
    [Compare .NET readers](reader-comparison.md)

-   :material-shield-check-outline:{ .lg .middle } __Untrusted input__

    ---

    `Mdf4ReaderOptions` bounds block sizes, record size, attachment size and nesting depth;
    block chains are checked for cycles and DTD processing is off.

    [:octicons-arrow-right-24: Reading untrusted files](security.md)

-   :material-package-variant-closed-check:{ .lg .middle } __Supply chain__

    ---

    Each release ships a CycloneDX 1.6 SBOM and signed build-provenance and SBOM attestations.

    [:octicons-arrow-right-24: Supply chain](supply-chain.md)

-   :material-source-branch:{ .lg .middle } __Versioned from commits__

    ---

    Semantic versioning computed from Conventional Commits by semantic-release, cut by hand
    from `main`.

    [:octicons-arrow-right-24: Release process](release-process.md) ·
    [Changelog](changelog.md)

</div>

</section>

<section class="m4-section" markdown>

## Install

```bash
dotnet add package Mdf4Net
```

Targets `netstandard2.0` and `net10.0`. MIT licensed. ASAM and MDF are names of ASAM e.V.; this
project is not affiliated with or endorsed by ASAM.

[Getting started](getting-started.md){ .md-button .md-button--primary }
[Format coverage](format-coverage.md){ .md-button }
[Contributing](contributing.md){ .md-button }

</section>

</div>
