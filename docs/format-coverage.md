---
title: Format coverage
description: Which MDF 4 features Mdf4Net reads and writes, and what is still open.
---

# Format coverage

The [MDF 4.2.0 coverage audit](https://github.com/dborgards/Mdf4Net/blob/main/docs/mdf420-coverage-audit.md) maps the reader, writer and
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
for unsupported expressions. See the [coverage audit](https://github.com/dborgards/Mdf4Net/blob/main/docs/mdf420-coverage-audit.md) for the limits.

For bitfield text, give each mask table an explicit default label when exchanging files.
If a table has no label for a value and no default, Mdf4Net displays the exact masked
integer in decimal. Other tools can render this fallback differently.

Typed MD/XML comments cover HD, FH, CG, CN, CC, SI, EV and AT. Edits preserve unknown
elements. The API models selected fields and retains other content as XML.
The [ASAM MDF 4.2.0 base standard](https://www.asam.net/fileadmin/Standards/MDF/TOC_MDF_V4.2.pdf)
defines the file format and identifies bus logging as an associated standard.

## Interoperability limits

When exchanging short variable-length payloads with asammdf 8.8.27 or 8.8.35,
use the default SD storage (`UseVlsdGroup = false`). With a separate VLSD group,
`MDF.get("payload")` can silently omit the last sample
([issue #77](https://github.com/dborgards/Mdf4Net/issues/77)).

The [interop check](validation.md#extended-scenarios) writes two finalized MDF 4.10
files with interleaved record IDs. Mdf4Net and stock mdfr 0.8.6 read both payloads
at their original lengths in each file. All three readers return speed 300 at 1.25 s.

| First payload at 1 s | Second payload at 2 s | asammdf 8.8.27 and 8.8.35 |
| --- | --- | --- |
| `05 06 07` | `09 08` | Only the first sample |
| `05 06 07 08 09 0A 0B 0C 0D 0E 0F 10` | `09 08` | Both samples, with ten trailing zeros on the second in the returned array |

The VLSD group stores the total payload size. Signal offsets include the four-byte
length prefix of each payload, so the second offset is 7 in the short case and
16 in the control. The [size estimate in asammdf 8.8.35](https://github.com/danielhrisca/asammdf/blob/8.8.35/src/asammdf/blocks/mdf_v4.py#L638-L649)
treats the total as a per-record size
and [limits the data it reads](https://github.com/danielhrisca/asammdf/blob/8.8.35/src/asammdf/blocks/mdf_v4.py#L2067-L2071).
For the short case it reads 72 of 75 data bytes, leaving the final record incomplete.
For the control it estimates 90 bytes and reads all 84. Both files store exactly
two bytes for the second payload.

[asammdf PR #1349](https://github.com/danielhrisca/asammdf/pull/1349) corrected
the size calculation on the development branch. We verified that
[9.0.0.dev33 (30a57f0)](https://github.com/danielhrisca/asammdf/commit/30a57f0020543fe48446587e831293875015c4a3)
returns both samples at 1 s and 2 s in each file. In the short case, the returned
array pads the second payload to `09 08 00`.
