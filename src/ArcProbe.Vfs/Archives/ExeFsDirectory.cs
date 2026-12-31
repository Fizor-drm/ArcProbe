using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text;

namespace ArcProbe.Vfs.Archives;

internal sealed class ExeFsDirectory : IArchiveDirectory
{
    internal const int HeaderSize = 0x200;
    internal const int MaximumEntryCount = 10;
    internal const int EntrySize = 0x10;
    internal const int EntryNameLength = 8;
    internal const string PhysicalCodeEntryName = ".code";
    internal const string CodeAliasName = "code.bin";

    private const string BoundaryRemediationHint =
        "Verify the ExeFS header table, entry names, non-overlapping ranges, and NCCH ExeFS bounds.";

    private readonly IArchiveByteSource _ciaSource;
    private readonly IReadOnlyDictionary<string, EntryRecord> _entries;
    private readonly IReadOnlyList<string> _virtualPaths;
    private readonly bool _compressExefsCode;
    private readonly string _location;

    private ExeFsDirectory(
        IArchiveByteSource ciaSource,
        IReadOnlyDictionary<string, EntryRecord> entries,
        IReadOnlyList<string> virtualPaths,
        bool compressExefsCode,
        string location)
    {
        _ciaSource = ciaSource;
        _entries = entries;
        _virtualPaths = virtualPaths;
        _compressExefsCode = compressExefsCode;
        _location = location;
    }

    public IReadOnlyList<string> VirtualPaths => _virtualPaths;

    internal static async Task<ExeFsDirectory> OpenAsync(
        IArchiveByteSource ciaSource,
        NcchLayout layout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ciaSource);
        ArgumentNullException.ThrowIfNull(layout);
        cancellationToken.ThrowIfCancellationRequested();

        var location = $"content@{layout.ContentOffset:x}/exefs";

        if (layout.EncryptionState != NcchEncryptionState.Decrypted)
        {
            var code = layout.EncryptionState == NcchEncryptionState.Encrypted
                ? NcchVfsReader.EncryptedDiagnosticCode
                : NcchVfsReader.UnsupportedDiagnosticCode;
            throw new CiaFormatException(
                code,
                location,
                "decrypted NCCH layout before reading ExeFS",
                $"encryption state is {layout.EncryptionState}");
        }

        if (layout.ContentOffset < 0 ||
            layout.ContentLength < 0 ||
            layout.ContentOffset > ciaSource.Length ||
            layout.ContentLength > ciaSource.Length - layout.ContentOffset)
        {
            throw BoundaryError(
                location,
                $"NCCH content range within source length {ciaSource.Length}",
                $"offset {layout.ContentOffset}, length {layout.ContentLength}");
        }

        if (layout.ExeFsOffset < 0 ||
            layout.ExeFsLength < HeaderSize ||
            layout.ExeFsOffset > layout.ContentLength ||
            layout.ExeFsLength > layout.ContentLength - layout.ExeFsOffset)
        {
            throw BoundaryError(
                location,
                $"ExeFS range within NCCH length 0x{layout.ContentLength:X} and size >= 0x{HeaderSize:X}",
                $"offset 0x{layout.ExeFsOffset:X}, length 0x{layout.ExeFsLength:X}");
        }

        var exeFsAbsoluteOffset = checked(layout.ContentOffset + layout.ExeFsOffset);
        var header = new byte[HeaderSize];
        await NcchVfsReader.ReadExactAsync(
            ciaSource,
            exeFsAbsoluteOffset,
            header,
            location,
            NcchVfsReader.BoundaryDiagnosticCode,
            "ExeFS header table",
            cancellationToken).ConfigureAwait(false);

        var (entryMap, virtualPaths) = ParseHeaderTable(
            header,
            checked(exeFsAbsoluteOffset + HeaderSize),
            layout.ExeFsLength - HeaderSize,
            location);

        return new ExeFsDirectory(
            ciaSource,
            entryMap,
            virtualPaths,
            layout.CompressExefsCode,
            location);
    }

    public async Task<Stream> OpenReadAsync(string virtualPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            throw new ArgumentException("A virtual path is required.", nameof(virtualPath));
        }

        if (!_entries.TryGetValue(virtualPath, out var entry))
        {
            throw new FileNotFoundException(
                $"The ExeFS entry '{virtualPath}' was not found.",
                virtualPath);
        }

        if (entry.IsCodeAlias && _compressExefsCode)
        {
            if (entry.Size > BlzCompression.MaximumInputBytes)
            {
                throw new CiaFormatException(
                    BlzCompression.DiagnosticCode,
                    $"{_location}/{CodeAliasName}",
                    $"compressed .code size <= {BlzCompression.MaximumInputBytes} bytes",
                    $"{entry.Size} bytes");
            }

            var compressed = new byte[checked((int)entry.Size)];
            await NcchVfsReader.ReadExactAsync(
                _ciaSource,
                entry.AbsoluteOffset,
                compressed,
                $"{_location}/{PhysicalCodeEntryName}",
                BlzCompression.DiagnosticCode,
                "ExeFS .code BLZ payload",
                cancellationToken).ConfigureAwait(false);

            var decompressed = BlzCompression.Decompress(
                compressed,
                $"{_location}/{CodeAliasName}",
                BlzCompression.MaximumOutputBytes,
                cancellationToken);
            return new MemoryStream(decompressed, writable: false);
        }

        return _ciaSource.OpenSlice(entry.AbsoluteOffset, entry.Size);
    }

    private static (IReadOnlyDictionary<string, EntryRecord> Entries, IReadOnlyList<string> VirtualPaths) ParseHeaderTable(
        ReadOnlySpan<byte> header,
        long dataRegionBaseOffset,
        long dataRegionLength,
        string location)
    {
        var parsedEntries = new List<EntryRecord>(MaximumEntryCount);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < MaximumEntryCount; i++)
        {
            var slot = header.Slice(i * EntrySize, EntrySize);
            var rawName = slot[..EntryNameLength];
            var offset = (long)BinaryPrimitives.ReadUInt32LittleEndian(slot[0x08..0x0C]);
            var size = (long)BinaryPrimitives.ReadUInt32LittleEndian(slot[0x0C..0x10]);

            var allZeroName = true;
            for (var b = 0; b < rawName.Length; b++)
            {
                if (rawName[b] != 0)
                {
                    allZeroName = false;
                    break;
                }
            }

            if (allZeroName)
            {
                if (offset != 0 || size != 0)
                {
                    throw BoundaryError(
                        location,
                        "empty ExeFS slot to have zero offset and size",
                        $"slot {i} has empty name with offset=0x{offset:X}, size=0x{size:X}");
                }

                continue;
            }

            var name = ParseAndValidateName(rawName, i, location);
            if (!seenNames.Add(name))
            {
                throw BoundaryError(
                    location,
                    "unique ExeFS entry names",
                    $"duplicate ExeFS entry name '{name}'");
            }

            if (offset > dataRegionLength || size > dataRegionLength - offset)
            {
                throw BoundaryError(
                    location,
                    $"ExeFS entry '{name}' within data region [0, 0x{dataRegionLength:X}]",
                    $"offset 0x{offset:X}, size 0x{size:X}");
            }

            parsedEntries.Add(new EntryRecord(
                name,
                checked(dataRegionBaseOffset + offset),
                offset,
                size,
                IsCodeAlias: false));
        }

        ValidateNoPayloadOverlap(parsedEntries, location);

        var entryMap = new Dictionary<string, EntryRecord>(parsedEntries.Count + 1, StringComparer.Ordinal);
        var virtualPaths = new List<string>(parsedEntries.Count + 1);
        EntryRecord? physicalCodeEntry = null;

        foreach (var entry in parsedEntries)
        {
            entryMap.Add(entry.Name, entry);
            virtualPaths.Add(entry.Name);

            if (string.Equals(entry.Name, PhysicalCodeEntryName, StringComparison.Ordinal))
            {
                physicalCodeEntry = entry;
            }
        }

        if (physicalCodeEntry is not null)
        {
            if (seenNames.Contains(CodeAliasName))
            {
                throw BoundaryError(
                    location,
                    $"no physical ExeFS entry colliding with alias '{CodeAliasName}'",
                    $"both '{PhysicalCodeEntryName}' and '{CodeAliasName}' exist");
            }

            var aliasEntry = physicalCodeEntry.Value with
            {
                Name = CodeAliasName,
                IsCodeAlias = true,
            };
            entryMap.Add(CodeAliasName, aliasEntry);
            virtualPaths.Add(CodeAliasName);
        }

        virtualPaths.Sort(StringComparer.Ordinal);
        return (entryMap, virtualPaths.ToImmutableArray());
    }

    private static string ParseAndValidateName(ReadOnlySpan<byte> rawName, int slotIndex, string location)
    {
        var terminator = rawName.IndexOf((byte)0);
        var nameLength = terminator >= 0 ? terminator : rawName.Length;

        if (terminator >= 0)
        {
            for (var i = terminator + 1; i < rawName.Length; i++)
            {
                if (rawName[i] != 0)
                {
                    throw BoundaryError(
                        location,
                        "ExeFS entry name without embedded NUL bytes",
                        $"slot {slotIndex} has non-zero byte after NUL terminator");
                }
            }
        }

        if (nameLength == 0)
        {
            throw BoundaryError(
                location,
                "non-empty ExeFS entry name",
                $"slot {slotIndex} has empty name");
        }

        for (var i = 0; i < nameLength; i++)
        {
            var value = rawName[i];
            if (value < 0x20 || value > 0x7E)
            {
                throw BoundaryError(
                    location,
                    "printable ASCII ExeFS entry name",
                    $"slot {slotIndex} contains byte 0x{value:X2}");
            }

            if (value == (byte)'/' || value == (byte)'\\')
            {
                throw BoundaryError(
                    location,
                    "ExeFS entry name without path separators",
                    $"slot {slotIndex} contains separator character");
            }
        }

        var name = Encoding.ASCII.GetString(rawName[..nameLength]);
        if (name is "." or "..")
        {
            throw BoundaryError(
                location,
                "ExeFS entry name other than '.' or '..'",
                $"slot {slotIndex} has traversal name '{name}'");
        }

        return name;
    }

    private static void ValidateNoPayloadOverlap(List<EntryRecord> entries, string location)
    {
        var nonEmpty = entries.Where(static entry => entry.Size > 0)
            .OrderBy(static entry => entry.RelativeOffset)
            .ToArray();

        for (var i = 1; i < nonEmpty.Length; i++)
        {
            var previous = nonEmpty[i - 1];
            var current = nonEmpty[i];
            var previousEnd = checked(previous.RelativeOffset + previous.Size);
            if (current.RelativeOffset < previousEnd)
            {
                throw BoundaryError(
                    location,
                    "non-overlapping ExeFS entry payloads",
                    $"'{previous.Name}' [0x{previous.RelativeOffset:X}, 0x{previousEnd:X}) overlaps '{current.Name}' [0x{current.RelativeOffset:X}, 0x{checked(current.RelativeOffset + current.Size):X})");
            }
        }
    }

    private static CiaFormatException BoundaryError(string location, string expected, string actual)
    {
        return new CiaFormatException(
            NcchVfsReader.BoundaryDiagnosticCode,
            location,
            expected,
            actual,
            BoundaryRemediationHint);
    }

    private readonly record struct EntryRecord(
        string Name,
        long AbsoluteOffset,
        long RelativeOffset,
        long Size,
        bool IsCodeAlias);
}
