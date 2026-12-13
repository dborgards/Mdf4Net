---
title: Reading untrusted files
description: The limits Mdf4Net applies when an MDF file comes from an untrusted source.
---

# Reading untrusted files

Every length and count in an MDF file is attacker-controlled when the file comes from elsewhere.
`Mdf4ReaderOptions` bounds metadata block size, decompressed block size, record size, signal data
per file, embedded attachment size, virtual record count and nesting depth. The reader checks
block chains for cycles and disables DTD processing for MD blocks. See [SECURITY.md](https://github.com/dborgards/Mdf4Net/blob/main/SECURITY.md)
for the threat model and how to report a problem.
