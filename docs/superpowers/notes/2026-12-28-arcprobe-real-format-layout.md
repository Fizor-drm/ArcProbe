# ArcProbe real Level-5 layout observations

## Scope and evidence

This note records the structural layout observed for Task 1 and extended by Task 2. The local archive was read through bounded probes that decoded only its four index streams and opened one payload slice without recording its bytes. No game strings, virtual path names, payload bytes, or archive copy are recorded here. The observations below are field offsets, integer types, counts, compression method codes, hash/compression invariants, and range checks.

## Fixed ARC0 header

The real header is 72 bytes. Integer fields are little-endian.

| Offset | Size | Type | Field |
| --- | ---: | --- | --- |
| `0x00` | 4 | bytes | `ARC0` signature |
| `0x04` | 4 | `uint32` | directory-table stream offset |
| `0x08` | 4 | `uint32` | directory-hash stream offset |
| `0x0C` | 4 | `uint32` | file-table stream offset |
| `0x10` | 4 | `uint32` | name-table stream offset |
| `0x14` | 4 | `uint32` | payload-data base offset |
| `0x18` | 2 | `uint16` | directory-row count |
| `0x1A` | 2 | `uint16` | directory-hash count |
| `0x1C` | 4 | `uint32` | file-row count |
| `0x20` | 4 | `uint32` | recorded table-buffer size |
| `0x24` | 4 | `uint32` | reserved word |
| `0x28` | 8 | `uint64` | Windows FILETIME field |
| `0x38` | 4 | `uint32` | repeated directory-row count |
| `0x3C` | 4 | `uint32` | repeated file-row count |
| `0x44` | 4 | `uint32` | reserved word |

Offsets `0x30..0x37` and `0x40..0x43` were not interpreted by the Task 1 probe. The observed value at `0x20` was `1303456`; it is a recorded size, not an equality derived from the decoded table lengths.

The observed table offsets were `72`, `63060`, `79400`, `475176`, and `614372`, in the field order above. They were all four-byte aligned and monotonic. The observed directory, hash, and file counts were `4085`, `4084`, and `30981`. Both repeated count fields agreed with the primary fields, and the two reserved words observed as zero.

The accepted header invariant is:

```text
0x48 <= directory_table <= directory_hash_table <= file_table
     <= name_table <= data_offset <= archive_length
```

The real-header reader also requires the complete 72-byte header and four-byte alignment on all five offsets.

## Compressed index streams

Each stream begins with a `uint32` little-endian header. Bits 0 through 2 select the method and bits 3 through 31 declare the decoded size:

```text
method = header & 0x7
declared_output_size = header >> 3
```

| Method code | Codec |
| ---: | --- |
| 0 | None |
| 1 | LZ10 |
| 2 | Huffman4 |
| 3 | Huffman8 |
| 4 | RLE |
| 5-7 | Unsupported by this decoder |

The local index streams selected methods `3`, `0`, `3`, and `1` in directory, directory-hash, file, and name table order. Their decoded sizes were `81700`, `16336`, `495696`, and `709689` bytes. The first three sizes equal the exact row counts multiplied by 20, 4, and 16 bytes respectively. Decoding stops at the declared output size; the stream region may contain trailing alignment bytes outside that output.

Decoder invariants are:

- None requires the stored payload size to equal the declared output size.
- LZ10 uses one flag byte per group of eight tokens, with flag bits consumed most-significant first. A set flag introduces a two-byte match token: length is the high nibble plus 3 and distance is the low 12 bits plus 1. A distance may not exceed bytes already produced; overlapping copies are valid.
- Huffman4 and Huffman8 store a tree-node count, root leaf flags, two bytes per internal node, and a bitstream in 32-bit little-endian words consumed most-significant bit first. Huffman4 emits the low nibble before the high nibble for each output byte. Every reachable child reference and leaf symbol must fit the encoded tree and method alphabet.
- RLE uses a flag byte. A clear high bit is a literal run of `flag + 1` bytes. A set high bit is a repeated run of `(flag & 0x7F) + 3` copies of the following byte. Either run may not exceed the remaining declared output.

## Decoded table models

### Directory rows

Each directory row is 20 bytes:

| Row offset | Size | Type | Meaning |
| --- | ---: | --- | --- |
| `0` | 4 | `uint32` | CRC32 of the stored directory-path bytes |
| `4` | 4 | `uint32` | uninterpreted word |
| `8` | 2 | `uint16` | first file-row index |
| `10` | 2 | `int16` | number of file rows owned by the directory |
| `12` | 4 | `uint32` | file-name base, relative to the decoded name table |
| `16` | 4 | `uint32` | directory-name offset, relative to the decoded name table |

### File rows

Each file row is 16 bytes:

| Row offset | Size | Type | Meaning |
| --- | ---: | --- | --- |
| `0` | 4 | `uint32` | CRC32 of the bare file name |
| `4` | 4 | `uint32` | name offset, relative to the owning directory's file-name base |
| `8` | 4 | `uint32` | payload offset, relative to `data_offset` |
| `12` | 4 | `uint32` | payload size in bytes |

Payload position is calculated as `(int64)data_offset + file_row.payload_offset`. File-name position is calculated as `(int64)directory.file_name_base + file_row.name_offset`. Both additions must be checked before range validation.

The word at directory-row offset `4` is not a zero-reserved field: the local probe found zero on the root row and a nonzero value on each of the `4084` non-root rows. The Task 2 reader preserves it as uninterpreted data and does not use it for path or range validation.

### Name table

The decoded name table contains NUL-terminated CP932/Shift-JIS byte sequences. Directory names use absolute offsets into the decoded name table; file names use offsets relative to the owning directory's file-name base. The observed root directory is an empty byte sequence at a NUL terminator. All `35066` observed directory and file name entries decoded as strict CP932 and had NUL terminators.

All `4084` observed non-root directory-name byte sequences ended with one `/` separator. The Task 2 directory model removes that storage separator when forming the normalized directory path, then joins a file name with `/`. The directory-row CRC32 remains the CRC32 of the stored directory-name bytes including the trailing separator. The file-name bytes contain no separator and are hashed as stored. Both slash-terminated directory names and already-normalized directory names are accepted; double separators, empty segments, and traversal segments are rejected.

## CRC32 and ordering invariants

CRC32 uses the reflected IEEE 802.3 polynomial `0xEDB88320`, initial value `0xFFFFFFFF`, and final XOR `0xFFFFFFFF`. It is calculated over CP932 name bytes without the terminating NUL.

- File-row CRC32 values are calculated over bare file-name bytes. All `30981` observed rows matched.
- Non-root directory-row CRC32 values are calculated over the stored CP932 directory-path bytes, with `/` between components and the observed trailing storage separator included. All `4084` non-root directory rows matched.
- The root directory is the sole directory row that does not equal CRC32 of the empty byte sequence. It is represented by a special root hash and is omitted from the auxiliary directory-hash stream.
- Directory rows were sorted by unsigned CRC32. File rows were sorted by unsigned CRC32 within each owning directory.
- The auxiliary directory-hash stream has one `uint32` per non-root directory and contained all `4084` non-root directory hashes. In the observed archive its physical sequence was not unsigned-sorted (52 adjacent unsigned inversions), so membership is an invariant while sequence order is not.

## Range and path invariants

- All `30981` payload ranges were within the archive and began at or after `data_offset`.
- No duplicate normalized full paths were observed.
- File ranges must not overlap each other or the metadata region before `data_offset`.
- Directory file ranges must cover file rows without duplicate ownership.
- Normalized paths are relative, use `/`, and reject empty, `.`, `..`, rooted, drive-qualified, and backslash-containing components.

## Streaming directory-reader observations

Task 2 opened the supplied local archive through `ArchiveDirectoryFactory` and `Arc0VfsReader`. The reader exposed `30981` decoded file paths, matching the file-row count, and retained no archive file handle after index construction. A fresh bounded stream for a payload slice was readable and seekable, was not writable, and reported a non-negative range length. Opening the archive with `FileShare.None` succeeded after index construction, confirming that the directory owned only decoded indexes.

The reader validates the four compressed index regions independently, checks exact decoded row counts, preserves the auxiliary directory-hash stream's physical order while comparing its multiset membership and count, and applies unsigned CRC32 ordering only to directory rows and to file rows within each owning directory. For a method-0 table, it removes at most three zero alignment bytes before calling the exact-length decoder. A local structural probe observed that a method-0 stream with a non-four-byte decoded size can be followed by such padding within the next aligned table offset.
