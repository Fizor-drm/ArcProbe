using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace ArcProbe.Vfs.Archives;

public sealed record XpckMemberVerification(
    string VirtualPath,
    int RowIndex,
    long RowOffset,
    long PayloadOffset,
    long Length,
    long BytesRead);

public sealed class Level5XpckDirectory : IArchiveDirectory
{
    private const int HeaderLength = 20;
    private const int MaximumMemberCount = 0x0fff;
    private const int MaximumNameTableBytes = 16 * 1024 * 1024;
    private const int MaximumPathBytes = 32 * 1024;
    private const string XpckFormat = "XPCK Level-5 archive";
    private const string XfspFormat = "XFSP Level-5 archive";
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);
    private static readonly Encoding StrictCp932 = CreateCp932();

    private readonly string _archivePath;
    private readonly string _expectedFormat;
    private readonly IReadOnlyDictionary<string, Entry> _entries;
    private readonly IReadOnlyList<string> _virtualPaths;
    private readonly IReadOnlyList<Entry> _rows;

    private Level5XpckDirectory(
        string archivePath,
        string expectedFormat,
        IReadOnlyDictionary<string, Entry> entries,
        IReadOnlyList<string> virtualPaths,
        IReadOnlyList<Entry> rows)
    {
        _archivePath = archivePath;
        _expectedFormat = expectedFormat;
        _entries = entries;
        _virtualPaths = virtualPaths;
        _rows = rows;
    }

    public IReadOnlyList<string> VirtualPaths => _virtualPaths;

    public static async Task<Level5XpckDirectory> OpenAsync(
        string archivePath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        cancellationToken.ThrowIfCancellationRequested();
        var fullPath = Path.GetFullPath(archivePath);
        FileStream stream;
        try
        {
            stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.RandomAccess);
        }
        catch (FileNotFoundException)
        {
            throw;
        }
        catch (DirectoryNotFoundException)
        {
            throw;
        }
        catch (IOException exception)
        {
            throw new ArchiveFormatException(
                XpckFormat,
                "header@0x0",
                $"Opening the archive for header validation failed: {exception.Message}",
                exception);
        }

        await using (stream)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long archiveLength;
            try
            {
                archiveLength = stream.Length;
            }
            catch (IOException exception)
            {
                throw new ArchiveFormatException(
                    XpckFormat,
                    "header@0x0",
                    $"Reading the archive length failed: {exception.Message}",
                    exception);
            }

            var headerBytes = new byte[HeaderLength];
            await ReadExactlyAsync(
                stream,
                headerBytes,
                XpckFormat,
                "header",
                0,
                cancellationToken).ConfigureAwait(false);
            var header = ParseHeader(headerBytes, archiveLength);

            var rowBytes = new byte[checked((header.RawRowsLength + 3) & ~3)];
            stream.Position = header.RowsOffset;
            await ReadExactlyAsync(
                stream,
                rowBytes,
                header.ExpectedFormat,
                "rows",
                header.RowsOffset,
                cancellationToken).ConfigureAwait(false);
            ValidateRowTablePadding(header, rowBytes);

            var encodedNames = new byte[checked((int)header.NamesLength)];
            stream.Position = header.NamesOffset;
            await ReadExactlyAsync(
                stream,
                encodedNames,
                header.ExpectedFormat,
                "name-table",
                header.NamesOffset,
                cancellationToken).ConfigureAwait(false);

            Level5DecodedStream decodedNames;
            try
            {
                decodedNames = Level5CompressionDecoder.DecodeWithUsage(
                    encodedNames,
                    MaximumNameTableBytes,
                    cancellationToken);
            }
            catch (ArchiveFormatException exception)
            {
                var compressionLocation = exception.ToDiagnostic().Location;
                throw new ArchiveFormatException(
                    header.ExpectedFormat,
                    $"name-table@0x{header.NamesOffset:X}/{compressionLocation}",
                    $"The compressed name table at archive byte offset 0x{header.NamesOffset:X} is invalid: {exception.Message}",
                    exception);
            }

            ValidateNameTablePadding(header, decodedNames, encodedNames);
            var names = ParseNames(header, decodedNames.Bytes);
            var parsedRows = ParseRows(header, rowBytes, names);
            var entries = BuildEntries(
                archiveLength,
                header,
                parsedRows);
            var paths = entries.Keys.Order(StringComparer.Ordinal).ToArray();
            var rows = entries.Values.OrderBy(entry => entry.RowIndex).ToArray();
            return new Level5XpckDirectory(
                fullPath,
                header.ExpectedFormat,
                entries,
                Array.AsReadOnly(paths),
                Array.AsReadOnly(rows));
        }
    }

    public Task<Stream> OpenReadAsync(
        string virtualPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entry = GetEntry(virtualPath);
        var file = new FileStream(
            _archivePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.RandomAccess);
        try
        {
            if (file.Length < entry.End)
            {
                throw MemberFailure(
                    entry,
                    "payload-range",
                    0,
                    $"The archive is shorter than the indexed payload end at byte offset 0x{entry.End:X}.");
            }

            file.Position = entry.PayloadOffset;
            Stream stream = new BoundedArchiveStream(file, entry.Length);
            return Task.FromResult(stream);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public async Task<XpckMemberVerification> VerifyMemberAsync(
        string virtualPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entry = GetEntry(virtualPath);
        await using var stream = await OpenReadAsync(virtualPath, cancellationToken).ConfigureAwait(false);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        long bytesRead = 0;
        try
        {
            while (true)
            {
                int read;
                try
                {
                    read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException)
                {
                    throw MemberFailure(
                        entry,
                        "read",
                        bytesRead,
                        $"Reading the bounded payload failed: {exception.Message}",
                        exception);
                }

                if (read == 0)
                {
                    break;
                }

                bytesRead = checked(bytesRead + read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (bytesRead != entry.Length)
        {
            throw MemberFailure(
                entry,
                "read",
                bytesRead,
                $"The bounded payload ended after {bytesRead} of {entry.Length} bytes.");
        }

        return new XpckMemberVerification(
            entry.VirtualPath,
            entry.RowIndex,
            entry.RowOffset,
            entry.PayloadOffset,
            entry.Length,
            bytesRead);
    }

    public async Task<IReadOnlyList<XpckMemberVerification>> VerifyAllMembersAsync(
        CancellationToken cancellationToken)
    {
        var verifications = new List<XpckMemberVerification>(_rows.Count);
        foreach (var row in _rows)
        {
            verifications.Add(await VerifyMemberAsync(row.VirtualPath, cancellationToken)
                .ConfigureAwait(false));
        }

        return verifications.AsReadOnly();
    }

    public async Task<byte[]> DecodeLevel5MemberAsync(
        string virtualPath,
        int maximumOutputBytes,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumOutputBytes);
        cancellationToken.ThrowIfCancellationRequested();
        var entry = GetEntry(virtualPath);
        var encoded = new byte[checked((int)entry.Length)];
        await using (var stream = await OpenReadAsync(virtualPath, cancellationToken)
                         .ConfigureAwait(false))
        {
            var bytesRead = 0;
            try
            {
                while (bytesRead < encoded.Length)
                {
                    var read = await stream.ReadAsync(
                        encoded.AsMemory(bytesRead),
                        cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    bytesRead = checked(bytesRead + read);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                throw MemberFailure(
                    entry,
                    "read",
                    bytesRead,
                    $"Reading the bounded payload for Level-5 decoding failed: {exception.Message}",
                    exception);
            }

            if (bytesRead != encoded.Length)
            {
                throw MemberFailure(
                    entry,
                    "read",
                    bytesRead,
                    $"The bounded payload ended after {bytesRead} of {encoded.Length} bytes.");
            }
        }

        try
        {
            return Level5CompressionDecoder.Decode(
                encoded,
                maximumOutputBytes,
                cancellationToken);
        }
        catch (ArchiveFormatException exception)
        {
            var compressionLocation = exception.ToDiagnostic().Location;
            var location = $"member[{entry.RowIndex}]@row+0x{entry.RowOffset:X}/payload+0x{entry.PayloadOffset:X}/{compressionLocation}";
            var actual = $"Member row {entry.RowIndex} at table byte offset 0x{entry.RowOffset:X} " +
                $"(payload byte offset 0x{entry.PayloadOffset:X}, length {entry.Length}) " +
                $"could not be decoded as a Level-5 stream: {exception.Message}";
            throw new ArchiveFormatException(_expectedFormat, location, actual, exception);
        }
    }

    private Entry GetEntry(string virtualPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        if (!_entries.TryGetValue(virtualPath, out var entry))
        {
            throw new FileNotFoundException(
                $"The archive path '{virtualPath}' was not found.",
                virtualPath);
        }

        return entry;
    }

    private static Header ParseHeader(ReadOnlySpan<byte> bytes, long archiveLength)
    {
        var expectedFormat = XpckFormat;
        var isXfsp = false;
        if (bytes.Length < HeaderLength || archiveLength < HeaderLength)
        {
            throw Failure(
                expectedFormat,
                "header",
                0,
                $"The header is truncated at {Math.Min(bytes.Length, archiveLength)} bytes; {HeaderLength} are required.");
        }

        if (bytes[..4].SequenceEqual("XFSP"u8))
        {
            expectedFormat = XfspFormat;
            isXfsp = true;
        }
        else if (!bytes[..4].SequenceEqual("XPCK"u8))
        {
            throw Failure(expectedFormat, "header", 0, "The archive signature is neither XPCK nor XFSP.");
        }

        var packed = BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]);
        var memberCount = packed & 0x0fff;
        var depth = packed >> 12;
        if (memberCount == 0 || memberCount > MaximumMemberCount)
        {
            throw Failure(
                expectedFormat,
                "header",
                4,
                $"The member count {memberCount} is outside the supported range 1 to {MaximumMemberCount}.");
        }

        var expectedDepth = SearchDepth(memberCount);
        if (depth != expectedDepth)
        {
            throw Failure(
                expectedFormat,
                "header",
                5,
                $"The stored binary-search depth {depth} does not match the required depth {expectedDepth}.");
        }

        var rowLength = isXfsp ? 10 : 12;
        var hashLength = isXfsp ? 2 : 4;
        var rowsOffset = ReadWordOffset(bytes, 6);
        var namesOffset = ReadWordOffset(bytes, 8);
        var dataOffset = ReadWordOffset(bytes, 10);
        var rowsLength = ReadWordOffset(bytes, 12);
        var namesLength = ReadWordOffset(bytes, 14);
        var dataLength = checked((long)BinaryPrimitives.ReadUInt32LittleEndian(bytes[16..]) << 2);
        if (rowsOffset != HeaderLength)
        {
            throw Failure(
                expectedFormat,
                "header",
                6,
                $"The row table starts at 0x{rowsOffset:X}; the required offset is 0x{HeaderLength:X}.");
        }

        // XPCK rows are 12 bytes. XFSP rows are 10 bytes, so an odd count ends two bytes
        // into a four-byte header word; its table includes two zero padding bytes.
        var rawRowsLength = checked((long)memberCount * rowLength);
        var expectedRowsLength = checked((rawRowsLength + 3) & ~3L);
        if (rowsLength != expectedRowsLength)
        {
            throw Failure(
                expectedFormat,
                "header",
                12,
                $"The row table length {rowsLength} does not match {memberCount} rows of {rowLength} bytes padded to whole four-byte header words ({expectedRowsLength} bytes).");
        }

        var expectedNamesOffset = checked(rowsOffset + rowsLength);
        if (namesOffset != expectedNamesOffset)
        {
            throw Failure(
                expectedFormat,
                "header",
                8,
                $"The name table starts at 0x{namesOffset:X}; the row table ends at 0x{expectedNamesOffset:X}.");
        }

        var expectedDataOffset = checked(namesOffset + namesLength);
        if (dataOffset != expectedDataOffset)
        {
            throw Failure(
                expectedFormat,
                "header",
                10,
                $"The payload section starts at 0x{dataOffset:X}; the name table ends at 0x{expectedDataOffset:X}.");
        }

        var dataEnd = checked(dataOffset + dataLength);
        if (dataEnd != archiveLength)
        {
            throw Failure(
                expectedFormat,
                "header",
                16,
                $"The declared payload section ends at 0x{dataEnd:X}, but the archive ends at 0x{archiveLength:X}.");
        }

        return new Header(
            expectedFormat,
            isXfsp,
            rowLength,
            hashLength,
            memberCount,
            checked((int)rawRowsLength),
            rowsOffset,
            namesOffset,
            dataOffset,
            namesLength,
            dataLength);
    }

    private static void ValidateNameTablePadding(
        Header header,
        Level5DecodedStream decoded,
        ReadOnlySpan<byte> encoded)
    {
        var alignedLength = checked((decoded.ConsumedInputBytes + 3) & ~3);
        if (alignedLength != header.NamesLength)
        {
            throw Failure(
                header.ExpectedFormat,
                "name-table",
                checked(header.NamesOffset + decoded.ConsumedInputBytes),
                $"The name-table stream uses {decoded.ConsumedInputBytes} bytes and needs {alignedLength} aligned bytes, but the header declares {header.NamesLength}.");
        }

        for (var position = decoded.ConsumedInputBytes; position < encoded.Length; position++)
        {
            if (encoded[position] != 0)
            {
                throw Failure(
                    header.ExpectedFormat,
                    "name-table-padding",
                    checked(header.NamesOffset + position),
                    "The name-table padding contains a nonzero byte.");
            }
        }
    }

    private static void ValidateRowTablePadding(Header header, ReadOnlySpan<byte> rowBytes)
    {
        for (var position = header.RawRowsLength; position < rowBytes.Length; position++)
        {
            if (rowBytes[position] != 0)
            {
                throw Failure(
                    header.ExpectedFormat,
                    "row-table-padding",
                    checked(header.RowsOffset + position),
                    $"The XFSP row-table padding at relative offset 0x{position:X} contains a nonzero byte.");
            }
        }
    }

    private static List<NameRecord> ParseNames(Header header, ReadOnlySpan<byte> table)
    {
        var names = new List<NameRecord>(header.MemberCount);
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        var position = 0;
        while (position < table.Length)
        {
            var remaining = table[position..];
            var terminator = remaining.IndexOf((byte)0);
            if (terminator < 0)
            {
                throw Failure(
                    header.ExpectedFormat,
                    "name-table",
                    header.NamesOffset,
                    $"The name at decoded offset {position} has no NUL terminator before the table ends.");
            }

            if (terminator == 0)
            {
                throw Failure(
                    header.ExpectedFormat,
                    "name-table",
                    header.NamesOffset,
                    $"The name at decoded offset {position} is empty.");
            }

            var encodedName = remaining[..terminator].ToArray();
            if (names.Count > 0)
            {
                var comparison = names[^1].EncodedName.AsSpan().SequenceCompareTo(encodedName);
                if (comparison == 0)
                {
                    throw Failure(
                        header.ExpectedFormat,
                        "name-table",
                        header.NamesOffset,
                        $"The name table contains a duplicate name at decoded offset {position}.");
                }

                if (comparison > 0)
                {
                    throw Failure(
                        header.ExpectedFormat,
                        "name-table",
                        header.NamesOffset,
                        $"The name at decoded offset {position} is not in strictly ascending byte order.");
                }
            }

            var path = DecodeName(header, encodedName, position);
            ValidateVirtualPath(header, path, position);
            if (!seenPaths.Add(path))
            {
                throw Failure(
                    header.ExpectedFormat,
                    "name-table",
                    header.NamesOffset,
                    $"The name at decoded offset {position} duplicates another member path after decoding.");
            }

            names.Add(new NameRecord(position, encodedName, path, names.Count));
            position = checked(position + terminator + 1);
        }

        if (names.Count != header.MemberCount)
        {
            throw Failure(
                header.ExpectedFormat,
                "name-table",
                header.NamesOffset,
                $"The name table contains {names.Count} names for {header.MemberCount} member rows.");
        }

        return names;
    }

    private static string DecodeName(Header header, ReadOnlySpan<byte> encodedName, int decodedOffset)
    {
        try
        {
            return StrictUtf8.GetString(encodedName);
        }
        catch (DecoderFallbackException utf8Exception)
        {
            try
            {
                return StrictCp932.GetString(encodedName);
            }
            catch (DecoderFallbackException cp932Exception)
            {
                throw Failure(
                    header.ExpectedFormat,
                    "name-table",
                    header.NamesOffset,
                    $"The name at decoded offset {decodedOffset} is neither valid UTF-8 nor valid CP932.",
                    new AggregateException(utf8Exception, cp932Exception));
            }
        }
    }

    private static void ValidateVirtualPath(Header header, string path, int decodedOffset)
    {
        if (path.Length == 0 ||
            path.Length > MaximumPathBytes ||
            path[0] == '/' ||
            path[^1] == '/' ||
            path.Contains(':', StringComparison.Ordinal) ||
            path.Contains('\\', StringComparison.Ordinal) ||
            IsDriveQualified(path) ||
            path.Any(char.IsControl))
        {
            throw Failure(
                header.ExpectedFormat,
                "name-table",
                header.NamesOffset,
                $"The name at decoded offset {decodedOffset} is not a normalized relative member path.");
        }

        foreach (var segment in path.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                throw Failure(
                    header.ExpectedFormat,
                    "name-table",
                    header.NamesOffset,
                    $"The name at decoded offset {decodedOffset} is not a normalized relative member path.");
            }
        }
    }

    private static List<ParsedRow> ParseRows(
        Header header,
        ReadOnlySpan<byte> rowBytes,
        IReadOnlyList<NameRecord> names)
    {
        var namesByOffset = names.ToDictionary(name => name.Offset);
        var usedNames = new HashSet<int>();
        var rows = new List<ParsedRow>(header.MemberCount);
        uint previousHash = 0;
        for (var index = 0; index < header.MemberCount; index++)
        {
            var rowOffset = checked(header.RowsOffset + (long)index * header.RowLength);
            var row = rowBytes.Slice(index * header.RowLength, header.RowLength);
            var hash = header.IsXfsp
                ? BinaryPrimitives.ReadUInt16LittleEndian(row)
                : BinaryPrimitives.ReadUInt32LittleEndian(row);
            var nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(row[header.HashLength..]);
            if (!namesByOffset.TryGetValue(nameOffset, out var name))
            {
                throw Failure(
                    header.ExpectedFormat,
                    "row",
                    rowOffset,
                    $"Row {index} has name offset {nameOffset}, which is not the start of a name-table entry.");
            }

            if (!usedNames.Add(nameOffset))
            {
                throw Failure(
                    header.ExpectedFormat,
                    "row",
                    checked(rowOffset + header.HashLength),
                    $"Row {index} duplicates the name-table membership of another row.");
            }

            var expectedHash = header.IsXfsp
                ? ComputeCrc16(name.EncodedName)
                : ComputeCrc32(name.EncodedName);
            if (hash == 0 && !header.IsXfsp)
            {
                throw Failure(
                    header.ExpectedFormat,
                    "row",
                    rowOffset,
                    $"Row {index} has reserved CRC-32 hash 0, which cannot be found by the archive lookup.");
            }

            if (hash != expectedHash)
            {
                var algorithm = header.IsXfsp ? "CRC-16/X-25" : "CRC-32";
                throw Failure(
                    header.ExpectedFormat,
                    "row",
                    rowOffset,
                    $"Row {index} has hash 0x{hash:X}, not the {algorithm} value 0x{expectedHash:X} of its member name.");
            }

            if (index > 0 && previousHash >= hash)
            {
                throw Failure(
                    header.ExpectedFormat,
                    "row",
                    rowOffset,
                    $"Row {index} is not in strictly ascending unsigned hash order.");
            }

            var offsetWords = BinaryPrimitives.ReadUInt16LittleEndian(row[(header.HashLength + 2)..]) |
                (uint)row[header.HashLength + 6] << 16;
            var relativeOffset = checked((long)offsetWords << 2);
            var length = BinaryPrimitives.ReadUInt16LittleEndian(row[(header.HashLength + 4)..]) |
                (uint)row[header.HashLength + 7] << 16;
            rows.Add(new ParsedRow(
                index,
                rowOffset,
                relativeOffset,
                length,
                name));
            previousHash = hash;
        }

        return rows;
    }

    private static IReadOnlyDictionary<string, Entry> BuildEntries(
        long archiveLength,
        Header header,
        IReadOnlyList<ParsedRow> rows)
    {
        var entries = new Dictionary<string, Entry>(rows.Count, StringComparer.Ordinal);
        var orderedRows = rows.OrderBy(row => row.RelativeOffset).ToArray();
        var previousEnd = 0L;
        foreach (var row in orderedRows)
        {
            var relativeEnd = checked(row.RelativeOffset + row.Length);
            if (relativeEnd > header.DataLength || relativeEnd > archiveLength - header.DataOffset)
            {
                throw Failure(
                    header.ExpectedFormat,
                    "row",
                    checked(row.RowOffset + header.HashLength + 2),
                    $"The payload range for row {row.Index} reaches 0x{relativeEnd:X}, outside the declared payload section of {header.DataLength} bytes.");
            }

            if (row.Length > 0 && row.RelativeOffset < previousEnd)
            {
                throw Failure(
                    header.ExpectedFormat,
                    "row",
                    checked(row.RowOffset + header.HashLength + 2),
                    $"The payload range for row {row.Index} overlaps the preceding payload at relative offset 0x{row.RelativeOffset:X}.");
            }

            var entry = new Entry(
                row.Name.Path,
                row.Index,
                row.RowOffset,
                checked(header.DataOffset + row.RelativeOffset),
                row.Length);
            if (!entries.TryAdd(entry.VirtualPath, entry))
            {
                throw Failure(
                    header.ExpectedFormat,
                    "row",
                    row.RowOffset,
                    $"Row {row.Index} duplicates an existing normalized member path.");
            }

            if (row.Length > 0)
            {
                previousEnd = relativeEnd;
            }
        }

        return entries;
    }

    private ArchiveFormatException MemberFailure(
        Entry entry,
        string stage,
        long stageOffset,
        string actual,
        Exception? innerException = null)
    {
        var location = $"member[{entry.RowIndex}]@row+0x{entry.RowOffset:X}/payload+0x{entry.PayloadOffset:X}/{stage}+0x{stageOffset:X}";
        var description = $"Member row {entry.RowIndex} at table byte offset 0x{entry.RowOffset:X} " +
            $"(payload byte offset 0x{entry.PayloadOffset:X}, length {entry.Length}): {actual}";
        return new ArchiveFormatException(_expectedFormat, location, description, innerException);
    }

    private static async Task ReadExactlyAsync(
        FileStream stream,
        byte[] destination,
        string expectedFormat,
        string section,
        long offset,
        CancellationToken cancellationToken)
    {
        try
        {
            await stream.ReadExactlyAsync(destination, cancellationToken).ConfigureAwait(false);
        }
        catch (EndOfStreamException exception)
        {
            throw Failure(
                expectedFormat,
                section,
                offset,
                $"The {section} is truncated before {destination.Length} bytes can be read.",
                exception);
        }
        catch (IOException exception)
        {
            throw Failure(
                expectedFormat,
                section,
                offset,
                $"Reading the {section} failed: {exception.Message}",
                exception);
        }
    }

    private static long ReadWordOffset(ReadOnlySpan<byte> header, int offset)
    {
        return checked((long)BinaryPrimitives.ReadUInt16LittleEndian(header[offset..]) << 2);
    }

    private static int SearchDepth(int count)
    {
        var depth = 0;
        while ((1 << depth) < count)
        {
            depth++;
        }

        return depth;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) == 0 ? crc >> 1 : (crc >> 1) ^ 0xedb88320u;
            }
        }

        return ~crc;
    }

    private static uint ComputeCrc16(ReadOnlySpan<byte> bytes)
    {
        ushort crc = ushort.MaxValue;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) == 0 ? (ushort)(crc >> 1) : (ushort)((crc >> 1) ^ 0x8408);
            }
        }

        return (ushort)~crc;
    }

    private static bool IsDriveQualified(string path)
    {
        return path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':';
    }

    private static Encoding CreateCp932()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(
            932,
            EncoderFallback.ExceptionFallback,
            DecoderFallback.ExceptionFallback);
    }

    private static ArchiveFormatException Failure(
        string expectedFormat,
        string section,
        long offset,
        string actual,
        Exception? innerException = null)
    {
        return new ArchiveFormatException(
            expectedFormat,
            $"{section}@0x{offset:X}",
            $"{section} at archive byte offset 0x{offset:X}: {actual}",
            innerException);
    }

    private readonly record struct Header(
        string ExpectedFormat,
        bool IsXfsp,
        int RowLength,
        int HashLength,
        int MemberCount,
        int RawRowsLength,
        long RowsOffset,
        long NamesOffset,
        long DataOffset,
        long NamesLength,
        long DataLength);

    private sealed record NameRecord(
        int Offset,
        byte[] EncodedName,
        string Path,
        int TableIndex);

    private sealed record ParsedRow(
        int Index,
        long RowOffset,
        long RelativeOffset,
        long Length,
        NameRecord Name);

    private sealed record Entry(
        string VirtualPath,
        int RowIndex,
        long RowOffset,
        long PayloadOffset,
        long Length)
    {
        public long End => checked(PayloadOffset + Length);
    }
}
