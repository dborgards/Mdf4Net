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
| Unsorted data groups (record ids of 1/2/4/8 bytes) | ✅ | — |
| DT, DL, DZ (deflate, transposed deflate), HL | ✅ | ✅ |
| Integers 1–64 bit at any bit offset, little and big endian | ✅ | ✅ |
| Floats 16/32/64 bit, both byte orders | ✅ | ✅ |
| Complex samples (MDF 4.20), two 16/32/64-bit components, both byte orders | ✅ | ✅ |
| Strings (Latin-1, UTF-8, UTF-16 LE/BE), byte arrays, MIME | ✅ | ✅ |
| CANopen DATE / TIME | ✅ | — |
| Variable-length data: SD blocks | ✅ | ✅ |
| Variable-length data: VLSD channel groups | ✅ | — |
| Maximum-length channels, virtual master/data channels | ✅ | — |
| Invalidation bits | ✅ | ✅ |
| Remote master channel groups (`cg_cg_master`, MDF 4.20) | ✅ | ✅ (column groups) |
| Structures (CN compositions) | ✅ | ✅ |
| Arrays (CA blocks) | flagged, not expanded | — |
| Conversions: identity, linear, rational, value↔value tables, ranges, value/range→text, text→value, text→text | ✅ | ✅ (implicit identity) |
| Conversions: nested scale conversions in value/range→text tables | ✅ | — |
| Conversions: bitfield text (MDF 4.20) | ✅ | ✅ (value-to-text or range-to-text tables) |
| Conversions: algebraic (CC type 3) | Single-input text formulas | Same syntax |
| Source information, file history, comments (TX and MD/XML) | ✅ | ✅ |
| Bus logging: CAN / CAN FD data frames | ✅ | ✅ |
| Events (EV): markers, triggers and interruptions | ✅ | ✅ |
| Attachments (AT), embedded or external | ✅ | ✅ |
| Column-oriented storage (LD/DV/DI, MDF 4.20), including deflate and transposed deflate | ✅ | ✅ |
| Channel hierarchies (CH), sample reduction (SR/RD/RV/RI) | — | — |
| MDF 4.20 event signals | — | — |
| Bus logging: LIN and Ethernet event layouts | — | — |
| MDF 3.x | — | — |

Algebraic conversions accept `X` or `X1`, decimal and scientific literals, `PI`, parentheses,
unary signs, `+`, `-`, `*`, `/` and the functions `sin`, `cos`, `tan`, `abs`, `sqrt` and `exp`.
Names are case-insensitive. For other formulas, callers can inspect the formula reference and
read raw samples. See the [coverage audit](https://github.com/dborgards/Mdf4Net/blob/main/docs/mdf420-coverage-audit.md) for the limits.

For bitfield text, give each mask table an explicit default label when exchanging files.
If a table has no label for a value and no default, Mdf4Net displays the exact masked
integer in decimal. Other tools can render this fallback differently.

The MD/XML support covers header comments, file history and selected metadata fields. Full
coverage of the ASAM XML schemas and arbitrary metadata round trips are open.
The [ASAM MDF 4.2.0 base standard](https://www.asam.net/fileadmin/Standards/MDF/TOC_MDF_V4.2.pdf)
defines the file format and identifies bus logging as an associated standard.
