# Synthetic fixture policy

ArcProbe fixtures must not contain real title assets or copies of material extracted from them. Do not add retail game images, title update or DLC content, ROM or archive dumps, exheaders, CFG binaries, screenshots containing title content, or fragments copied from those sources to this repository.

All fixtures used by the test projects are generated at runtime by the builders in `ArcProbe.Tests.Synthetic`. Builders produce deterministic bytes from synthetic names, offsets, identifiers, and payloads defined in source code. A fixture must remain understandable and reproducible without an external title, private dataset, emulator, debugger, disassembler, or network service.

The Phase 1 verification gate follows the same rule. Its standalone smoke script writes only small deterministic temporary equivalents of the synthetic profile and T2B bytes, removes them after the run, and never reads an external tool installation or a real workspace.

Generated fixtures belong in a temporary directory or in memory and must be cleaned up by their test or script. Do not commit generated archives, extracted binaries, coverage output, `bin` directories, `obj` directories, or other build output.
