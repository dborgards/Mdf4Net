---
title: Validation
description: How Mdf4Net is checked against other MDF implementations and against damaged files.
---

# Validation

Interoperability for the implemented features is tested with asammdf in both directions.
Official ASAM reference files and a complete ASAM conformance run are still open.

- **Interop job (CI):** `eng/interop/check_asammdf.py` has Mdf4Net write a set of scenario files
  (representative data types and bit layouts, the written conversions, block chaining, both compression
  modes, variable-length data, several groups, column-oriented MDF 4.20, CAN and CAN FD including DBC decoding)
  and checks every value with [asammdf](https://github.com/danielhrisca/asammdf); then asammdf
  writes its own files and Mdf4Net reads them. The asammdf version is pinned in `eng/interop/requirements.txt`.
- **Fixtures:** files written by asammdf are committed under `tests/Mdf4Net.Tests/Fixtures`, so
  the reader is checked against them on every test run, on every platform.
- **Robustness:** the reader is driven through truncations of a sample file at every third byte,
  thousands of random corruptions and rewired block links; the only acceptable outcome is success or
  `Mdf4FormatException` (see [SECURITY.md](https://github.com/dborgards/Mdf4Net/blob/main/SECURITY.md)).

For an additional check on Windows, the free *Vector MDF Validator* can be run over files the
interop probe writes (`dotnet run --project tools/Mdf4Net.InteropProbe -- write <dir>`).

Mdf4Net was implemented from the publicly documented parts of the format and validated against the
behaviour of open implementations; it contains no code from them.
