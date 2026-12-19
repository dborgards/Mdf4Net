# ASAM MDF 4.2.0 coverage audit

## Specification and test evidence

ASAM released MDF 4.2.0 on September 30, 2019. The public table of contents lists the base
standard's versioning rules, block definitions and XML metadata requirements. It provides
section numbers for a coverage audit. A rule-by-rule assessment requires the full standard.
ASAM lists the standard as free for members and publishes the contents, release presentation
and known-issues list as free downloads.
[ASAM previous releases](https://www.asam.net/standards/detail/mdf/older/)
· [MDF 4.2.0 base-standard contents](https://www.asam.net/fileadmin/Standards/MDF/TOC_MDF_V4.2.pdf)
· [MDF 4.2.0 known issues](https://www.asam.net/fileadmin/Standards/MDF/LOKI_ASAM_MDF_V4-2-0.pdf)

The base standard's foreword identifies four associated standards for naming conventions,
bus logging, measurement environment and classification results. A coverage statement for
the base file format can specify which of these associated standards it also covers.
[MDF 4.2.0 foreword](https://www.asam.net/fileadmin/Standards/MDF/TOC_MDF_V4.2.pdf#page=7)

The same foreword says that binary example files are included in the applicable standard
deliverable or available on request from the MDF working group at `mdfproject@asam.net`.
The ASAM MDF wiki also offers a public demonstration archive. Its format description covers
versions through MDF 4.1.0.
[MDF 4.2.0 foreword](https://www.asam.net/fileadmin/Standards/MDF/TOC_MDF_V4.2.pdf#page=7)
· [ASAM MDF wiki](https://www.asam.net/standards/detail/mdf/wiki/)

ASAM's compliance guidance says that it offers no official product certification. It advises
vendors to document the supported versions, limitations and deviations. It mentions test suites
on request for some cross-testing events. The public MDF 4.2.0 release listing and ASAM checker
bundle inventory give no indication that an exhaustive MDF 4.2.0 test suite or official MDF
checker bundle is publicly available.
[ASAM standard compliance](https://www.asam.net/standards/standard-compliance/)
· [MDF 4.2.0 release listing](https://www.asam.net/standards/detail/mdf/older/)
· [Published ASAM checker bundles](https://github.com/asam-ev#asam-checker-bundles)

Vector's free MDF4 Validator checks the block structure of an individual MDF file. It reports
format errors that can prevent Vector tools from loading the file and flags unfamiliar features
as warnings. A result provides structural evidence for the file tested. Assessing a library's
read and write coverage also requires input fixtures, output files and assertions about the
values and metadata exchanged.
[Vector MDF4 Validator product listing](https://www.asam.net/members/product-directory/detail/mdf4-validator/)

## Mdf4Net coverage audit

This table tracks the code on the MDF 4.20 feature branch. It covers
all 26 block kinds named in the public 4.2.0 contents. The read and write columns describe
implemented variants. A row can cover a block without covering all its flags, links or
combinations with other blocks. [ASAM MDF 4.2.0 base-standard contents, §§4.5–4.32](https://www.asam.net/fileadmin/Standards/MDF/TOC_MDF_V4.2.pdf#page=3)

| ASAM section | Block | Read | Write | Evidence and limits |
| --- | --- | --- | --- | --- |
| 4.5 | ID | MDF 4.x signatures and unfinalized variants | 4.10 and 4.20 | Recovery includes counters, block lengths, DL tails and VLSD offsets. [Limitations](recording-lifecycle.md), [tests](../tests/Mdf4Net.Tests/ExtendedStorageTests.cs) |
| 4.6 | HD | Start time, comment, hierarchy and other block lists | Header for new recordings | [File reader](../src/Mdf4Net/Mdf4File.cs), [writer](../src/Mdf4Net/Mdf4Writer.cs) |
| 4.7 | MD | Typed HD, FH, CG, CN, CC, SI, EV and AT comments | Selected fields and retained unknown elements | Common property trees, names and extensions. [Comment model](../src/Mdf4Net/Mdf4Comment.cs), [schema checks](validation.md) |
| 4.8 | TX | UTF-8 text via supported links | UTF-8 text blocks | [Text reader](../src/Mdf4Net/Internal/TextBlocks.cs), [block writer](../src/Mdf4Net/Internal/BlockWriter.cs) |
| 4.9 | FH | File history chain | Creation history entry | Appending history to existing files is outside the writer API. [File reader](../src/Mdf4Net/Mdf4File.cs), [writer](../src/Mdf4Net/Mdf4Writer.cs) |
| 4.10 | CH | Nested nodes and resolved element references | Trees built from group and channel definitions | [Hierarchies](../src/Mdf4Net/Mdf4Hierarchy.cs), [reference tests](../tests/Mdf4Net.Tests/ReferenceTests.cs) |
| 4.11 | AT | Embedded attachments and external references | Embedded attachments and external references | Embedded Deflate is supported. The general-compression flag is recognized and rejected when opening the payload. [Attachments](../src/Mdf4Net/Mdf4Attachment.cs), [tests](../tests/Mdf4Net.Tests/AttachmentTests.cs) |
| 4.12 | EV | Classic events, parent, attachments, range and scope, EV-backed event signals | Time-based classic events with links | Event signals use the group master and a template. [Event reader](../src/Mdf4Net/Mdf4File.cs), [signal tests](../tests/Mdf4Net.Tests/MetadataAndSignalTests.cs) |
| 4.13 | DG | Sorted and unsorted groups, 1/2/4/8-byte IDs | Sorted or shared DG with 4-byte IDs | [Data group](../src/Mdf4Net/Mdf4DataGroup.cs), [storage tests](../tests/Mdf4Net.Tests/ExtendedStorageTests.cs) |
| 4.14 | CG | Stored, virtual and VLSD groups, including remote masters | Stored and VLSD groups, remote masters for column groups | [Group writer](../src/Mdf4Net/Mdf4ChannelGroupWriter.cs), [short VLSD interop limit](format-coverage.md#interoperability-limits) |
| 4.15 | SI | Source type, bus type, name, path and comment | Channel and group sources | A bus type in source metadata alone gives no bus-event decoding coverage. [Source information](../src/Mdf4Net/Mdf4SourceInformation.cs), [writer](../src/Mdf4Net/Mdf4Writer.cs) |
| 4.16 | CN | Scalar, complex, structure, array, VLSD, maximum-length, virtual, CANopen DATE/TIME and default X references | Stored channels and default X links | Virtual channels are read-only. [Definitions](../src/Mdf4Net/Mdf4ChannelDefinition.cs), [reference tests](../tests/Mdf4Net.Tests/ReferenceTests.cs) |
| 4.17 | CC | Numeric and text tables, linear, rational, bitfield text and algebraic expressions | Supported conversions with implicit identity | Numbered inputs require explicit bindings. Full general expressions and arbitrary nested scale writing remain open. [Evaluator](../src/Mdf4Net/Internal/AlgebraicFormula.cs) |
| 4.19 | CA | CN, CG and DG templates, fixed axes, axis channels, conversions and quantity links | Fixed-size numeric CN templates with optional axes | Fragmented components have independent timelines. Dynamic sizes are exposed as references. Nested compositions are unsupported. [Array reader](../src/Mdf4Net/Mdf4ChannelArray.cs), [tests](../tests/Mdf4Net.Tests/ChannelArrayTests.cs) |
| 4.21 | DT | Sorted and unsorted record data | Sorted and unsorted record data | [Data group](../src/Mdf4Net/Mdf4DataGroup.cs), [data sink](../src/Mdf4Net/Internal/DataSink.cs) |
| 4.22 | DV | Value records via LD | Value records via LD | Plain, Deflate and transposed Deflate payloads. [Column reader](../src/Mdf4Net/Internal/ColumnData.cs), [column tests](../tests/Mdf4Net.Tests/ColumnStorageTests.cs) |
| 4.23 | DI | Parallel invalidation data via LD | Parallel invalidation data via LD | The reader accepts omitted invalidation payloads for all-valid samples. [Column reader](../src/Mdf4Net/Internal/ColumnData.cs), [column tests](../tests/Mdf4Net.Tests/ColumnStorageTests.cs) |
| 4.24 | SR | Chain, counts, interval, sync type and flags | Multiple time-based levels per group | [Sample reduction](../src/Mdf4Net/Mdf4SampleReduction.cs), [tests](../tests/Mdf4Net.Tests/ExtendedStorageTests.cs) |
| 4.25 | RD | Raw mean, minimum, maximum and invalidation data | Numeric scalars and a raw time master | Supports compressed chains. [Sample reduction](../src/Mdf4Net/Mdf4SampleReduction.cs) |
| 4.26 | RV | Reduction values in LD | — | [Column reader](../src/Mdf4Net/Internal/ColumnData.cs) |
| 4.27 | RI | Parallel reduction invalidation via LD | — | One invalidation section per triplet. [Column tests](../tests/Mdf4Net.Tests/ExtendedStorageTests.cs) |
| 4.28 | SD | Variable-length signal payloads | Variable-length signal payloads | VLSD strings and bytes. Separate VLSD groups use a different storage path. [Channel reader](../src/Mdf4Net/Mdf4Channel.cs), [group writer](../src/Mdf4Net/Mdf4ChannelGroupWriter.cs) |
| 4.29 | DL | Distributed data block chains | Distributed data block chains | The writer appends one entry per list block. The reader traverses lists and indexes payload lengths. [Data chain](../src/Mdf4Net/Internal/DataChain.cs), [writer](../src/Mdf4Net/Mdf4Writer.cs) |
| 4.30 | LD | Column and reduction lists with separate invalidation links | Column lists with explicit sample offsets and separate invalidation links | The reader validates sample offsets and equal-count declarations. [Column reader](../src/Mdf4Net/Internal/ColumnData.cs) |
| 4.31 | DZ | Deflate and transposed Deflate | Deflate and transposed Deflate | Applied to supported payload types. [Data chain](../src/Mdf4Net/Internal/DataChain.cs), [data sink](../src/Mdf4Net/Internal/DataSink.cs), [compression tests](../tests/Mdf4Net.Tests/Internal/CompressionTests.cs) |
| 4.32 | HL | Header of a DL chain | Header for compressed DL chains | [Data chain](../src/Mdf4Net/Internal/DataChain.cs), [writer](../src/Mdf4Net/Mdf4Writer.cs) |

The associated bus-logging API includes CAN and CAN FD data, remote, error and overload
events, LIN and Ethernet structures, and readers for FlexRay and MOST. The
[bus matrix](bus-logging.md) lists the supported event kinds. Coverage of a block
or event type does not imply full compliance with the associated standards.

### Test scope

- The algebraic CC tests exercise the area formula in the ASAM wiki and the sine formula in
  the asammdf demo. Bidirectional interop compares physical samples for the sine formula.
  The text evaluator accepts up to 4096 characters, 128 operands (including unary operations
  and grouping), and 32 nesting levels. Negative signed inputs to bitfield text return empty
  text, matching asammdf 8.8.34.
  [ASAM MDF wiki](https://www.asam.net/standards/detail/mdf/wiki/) · [asammdf example](https://github.com/danielhrisca/asammdf/blob/8.8.34/examples/mf4_demo.py)
- Unit tests run on .NET 10 and .NET Framework 4.8. The fixtures
  under `Fixtures/asammdf` come from asammdf or are constructed by the project.
  [Fixture tests](../tests/Mdf4Net.Tests/AsammdfFixtureTests.cs) · [Fixture files](../tests/Mdf4Net.Tests/Fixtures/asammdf)
- The interop run checks 25 Mdf4Net-written files with asammdf and 13 files in the other
  direction. A separate [scenario set](../tools/Mdf4Net.InteropProbe/ExtendedScenarios.cs)
  adds seven output files and an incoming array fixture. The two interleaved VLSD files
  are also checked with [mdfr](format-coverage.md#interoperability-limits).
  The column scenarios use a test-only workaround for an error opening LD blocks
  in asammdf 8.8.34. [Interop script](../eng/interop/check_asammdf.py) · [Writer scenarios](../tools/Mdf4Net.InteropProbe/Scenarios.cs)
- Vector MDF Validator 2.9.20.0 opened the original 25 writer scenarios. The extended set awaits a Windows validator run. For the five MDF 4.20
  files it reported zero format errors and one efficiency warning for a compressed block
  larger than its original payload. Regression tests cover the sample-based LD offsets
  and the acquisition metadata links shared by remote groups and their master.
  A producer that puts byte offsets into a multi-block LD can appear to work with one-byte
  samples. With wider samples the offsets disagree with the data, and Mdf4Net rejects the
  inconsistent index.
  [Column storage tests](../tests/Mdf4Net.Tests/ColumnStorageTests.cs) · [Vector MDF4 Validator](https://www.asam.net/members/product-directory/detail/mdf4-validator/)
- The repo has no recorded run on ASAM's MDF 4.2.0 examples or against a clause-by-clause
  checklist from the full standard. That would add evidence for the general compatibility
  and layout rules, XML schemas, block variants and any associated standards in scope.
  [Repository validation](../README.md#validation) · [ASAM MDF 4.2.0 contents](https://www.asam.net/fileadmin/Standards/MDF/TOC_MDF_V4.2.pdf)
