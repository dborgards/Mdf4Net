---
title: Validation
description: How Mdf4Net is checked against other MDF implementations and against damaged files.
---

# Validation

Interoperability for the implemented features is tested with asammdf in both directions.
Official ASAM reference files and a complete ASAM conformance run are still open.
The [reader benchmarks](benchmarks.md) cover execution time and managed allocations.
The [three-reader comparison](reader-comparison.md) checks the same reference values
and generated files with Mdf4Net, MdfLibrary.Managed and AsamMdf.

- **Interop job (CI):** `eng/interop/check_asammdf.py` has Mdf4Net write a set of scenario files
  (representative data types and bit layouts, the written conversions, block chaining, both compression
  modes, variable-length data, several groups, column-oriented MDF 4.20, CAN and CAN FD including DBC decoding)
  and checks them with [asammdf](https://github.com/danielhrisca/asammdf). Then asammdf writes
  its own files and Mdf4Net reads them. The job also uses [mdfr](https://github.com/ratal/mdfr)
  for interleaved VLSD. Both versions are pinned in `eng/interop/requirements.txt`.
- **CAN and CAN FD interoperability** runs in both directions with
  [MdfLibrary.Managed](https://github.com/sensboston/mdflib.net). The CI job checks all 16
  CAN FD DLCs followed by a classic CAN frame, including lengths, payloads, identifiers,
  flags, bus and timestamps. It compares stored and converted lengths.
  Run it locally with `dotnet run -c Release --project tools/Mdf4Net.ManagedInterop`.
- **Fixtures:** files written by asammdf are committed under `tests/Mdf4Net.Tests/Fixtures`, so
  the reader is checked against them on every test run, on every platform.
- **Robustness:** the reader is driven through truncations of a sample file at every third byte,
  thousands of random corruptions and rewired block links; the only acceptable outcome is success or
  `Mdf4FormatException` (see [SECURITY.md](https://github.com/dborgards/Mdf4Net/blob/main/SECURITY.md)).

For an additional check on Windows, the free *Vector MDF Validator* can be run over files the
interop probe writes (`dotnet run --project tools/Mdf4Net.InteropProbe -- write <dir>`).

Mdf4Net was implemented from the publicly documented parts of the format and validated against the
behaviour of open implementations; it contains no code from them.

## Testing MDF 4.20 storage with an unmodified reader

To check a candidate asammdf release for [issue #81](https://github.com/dborgards/Mdf4Net/issues/81),
install it in a separate environment with the other interop dependencies and run

```bash
python3 eng/interop/check_asammdf.py --stock-420
```

The probe generates two column-oriented measurements (plain and transposed)
and a record-oriented control. It opens each by file path and from `BytesIO`,
then reads the channels and checks the sample counts, timestamps, units, values
and invalidation masks against the generated JSON. A failure in any of the six
cases returns a nonzero exit code.

The regular CI run labels the two path-based checks that use the `ListData`
workaround for asammdf 8.8.35. The command above bypasses it and is expected
to fail with that version. A different CI pin must pass both input modes
without the workaround.

## Extended scenarios

`python3 eng/interop/check_asammdf.py --keep /tmp/mdf-check` also generates
`extended/` with arrays, hierarchy references, typed comments, additional bus events,
interleaved groups, CANopen, maximum-length channels and a sample reduction.
The probe reads an array created independently by asammdf. The script follows CH and SR links
from asammdf directly to check hierarchy references and the stored RD triplet.
The .NET tests also exercise separate RV and RI blocks.

The probe varies the first payload between `interleaved-short.mf4` and the
control `interleaved.mf4`. The check requires mdfr and
Mdf4Net to return both timestamps, the exact byte strings and the intervening
speed sample. It reports the [known asammdf omission](format-coverage.md#interoperability-limits)
as `KNOWN` and checks every other sample, including the control's padded array.

To validate the eight generated MD comment types, add `--schemas /path/to/xml`.
The script invokes `xmllint --nonet` with each `*_comment.xsd`. Keep the included
schemas together with the top-level files. One tested set is the
[OpenATFX schema directory](https://github.com/Jsparrow/org.eclipse.mdm.openatfx.mdf/tree/bb350eb1fdf5ab9917c105fbb98356e6d7f19391/src/main/resources/org/eclipse/mdm/openatfx/mdf/mdf4/xml).
These checks cover the example documents and the supplied schema revision.
