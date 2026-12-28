using System.Buffers.Binary;
using System.Text;

namespace ArcProbe.Vfs.Archives;

public sealed class Level5Arc0Directory : IArchiveDirectory
{
    private const int HeaderLength = 72;
    private const int DirectoryRowLength = 20;
    private const int DirectoryHashLength = sizeof(uint);
    private const int FileRowLength = 16;
    private const int MaximumIndexBytes = 32 * 1024 * 1024;
    private const int MaximumFileCount = 1_000_000;
    private const int MaximumPathBytes = 32 * 1024;
    private const uint RootHash = uint.MaxValue;
    private const string ExpectedFormat = "ARC0 Level-5 archive";
    private static readonly Encoding Cp932 = CreateCp932();

    private readonly string _archivePath;
    private readonly IReadOnlyDictionary<string, Entry> _entries;
    private readonly IReadOnlyList<string> _virtualPaths;

    private Level5Arc0Directory(
        string archivePath,
        IReadOnlyDictionary<string, Entry> entries,
        IReadOnlyList<string> virtualPaths)
    {
        _archivePath = archivePath;
        _entries = entries;
        _virtualPaths = virtualPaths;
    }

    public IReadOnlyList<string> VirtualPaths => _virtualPaths;

    public static async Task<Level5Arc0Directory> OpenAsync(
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
                FileOptions.Asynchronous | FileOptions.SequentialScan);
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
            throw Failure(
                "header",
                0,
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
                throw Failure(
                    "header",
                    0,
                    $"Reading the archive length for header validation failed: {exception.Message}",
                    exception);
            }

            if (archiveLength < HeaderLength)
            {
                throw Failure(
                    "header",
                    0,
                    $"The header is truncated at {archiveLength} bytes; {HeaderLength} are required.");
            }

            var headerBytes = new byte[HeaderLength];
            try
            {
                await stream.ReadExactlyAsync(headerBytes, cancellationToken);
            }
            catch (EndOfStreamException exception)
            {
                throw Failure(
                    "header",
                    0,
                    "The archive header is truncated before its required 72 bytes.",
                    exception);
            }
            catch (IOException exception)
            {
                throw Failure(
                    "header",
                    0,
                    $"Reading the archive header failed: {exception.Message}",
                    exception);
            }

            var header = ParseHeader(headerBytes, archiveLength);
            cancellationToken.ThrowIfCancellationRequested();

            var directoryTable = await ReadTableAsync(
                stream,
                "directory-table",
                header.DirectoryTable,
                header.DirectoryHashTable,
                cancellationToken);
            var directoryHashTable = await ReadTableAsync(
                stream,
                "directory-hash-table",
                header.DirectoryHashTable,
                header.FileTable,
                cancellationToken);
            var fileTable = await ReadTableAsync(
                stream,
                "file-table",
                header.FileTable,
                header.NameTable,
                cancellationToken);
            var nameTable = await ReadTableAsync(
                stream,
                "name-table",
                header.NameTable,
                header.DataOffset,
                cancellationToken);

            ValidateDecodedSizes(
                header,
                directoryTable,
                directoryHashTable,
                fileTable,
                nameTable);
            var directoryRows = ParseDirectoryRows(header, directoryTable);
            var fileRows = ParseFileRows(header, fileTable);
            var fileOwners = ValidateDirectoryFileRanges(header, directoryRows, fileRows);
            var parsedDirectories = ParseDirectoryNamesAndHashes(
                header,
                directoryRows,
                nameTable,
                out var directoryPaths);
            ValidateAuxiliaryDirectoryHashes(
                header,
                directoryRows,
                directoryHashTable,
                parsedDirectories);
            var entries = ParseFileNamesAndPayloads(
            header,
            directoryRows,
            fileRows,
            fileOwners,
            parsedDirectories,
            directoryPaths,
            nameTable);
            ValidatePayloadOverlap(header, fileRows);

            var paths = entries.Keys.Order(StringComparer.Ordinal).ToArray();
            return new Level5Arc0Directory(
                fullPath,
                entries,
                Array.AsReadOnly(paths));
        }
    }

    internal static void ValidateHeader(ReadOnlySpan<byte> header, long archiveLength)
    {
        _ = ParseHeader(header, archiveLength);
    }

    public Task<Stream> OpenReadAsync(
        string virtualPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        if (!_entries.TryGetValue(virtualPath, out var entry))
        {
            throw new FileNotFoundException(
                $"The archive path '{virtualPath}' was not found.",
                virtualPath);
        }

        var file = new FileStream(
            _archivePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            if (file.Length < entry.End)
            {
                throw new ArchiveFormatException(
                    ExpectedFormat,
                    "payload-slice@0x0",
                    $"The archive is shorter than the indexed payload end at byte offset {entry.End}.");
            }

            file.Position = entry.Offset;
            Stream stream = new BoundedArchiveStream(file, entry.Length);
            return Task.FromResult(stream);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private static Header ParseHeader(ReadOnlySpan<byte> header, long archiveLength)
    {
        if (header.Length < HeaderLength)
        {
            throw Failure(
                "header",
                0,
                $"The header contains {header.Length} bytes; {HeaderLength} are required.");
        }

        if (archiveLength < HeaderLength)
        {
            throw Failure("header", 0, $"The header is truncated at {archiveLength} bytes; {HeaderLength} are required.");
        }

        if (!header[..4].SequenceEqual("ARC0"u8))
        {
            throw Failure("header", 0, "The archive signature is not ARC0.");
        }

        var directoryTable = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        var directoryHashTable = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        var fileTable = BinaryPrimitives.ReadUInt32LittleEndian(header[12..]);
        var nameTable = BinaryPrimitives.ReadUInt32LittleEndian(header[16..]);
        var dataOffset = BinaryPrimitives.ReadUInt32LittleEndian(header[20..]);
        var directoryCount = BinaryPrimitives.ReadUInt16LittleEndian(header[24..]);
        var directoryHashCount = BinaryPrimitives.ReadUInt16LittleEndian(header[26..]);
        var fileCount = BinaryPrimitives.ReadUInt32LittleEndian(header[28..]);
        var tableBufferSize = BinaryPrimitives.ReadUInt32LittleEndian(header[32..]);
        var reservedFirst = BinaryPrimitives.ReadUInt32LittleEndian(header[36..]);
        var repeatedDirectoryCount = BinaryPrimitives.ReadUInt32LittleEndian(header[56..]);
        var repeatedFileCount = BinaryPrimitives.ReadUInt32LittleEndian(header[60..]);
        var reservedLast = BinaryPrimitives.ReadUInt32LittleEndian(header[68..]);

        if ((directoryTable & 3) != 0 ||
            (directoryHashTable & 3) != 0 ||
            (fileTable & 3) != 0 ||
            (nameTable & 3) != 0 ||
            (dataOffset & 3) != 0)
        {
            throw Failure("header", 0, "The table and payload offsets must all be four-byte aligned.");
        }

        if (directoryTable < HeaderLength ||
            directoryTable > directoryHashTable ||
            directoryHashTable > fileTable ||
            fileTable > nameTable ||
            nameTable > dataOffset ||
            dataOffset > archiveLength)
        {
            throw Failure(
                "header",
                0,
                "The offsets must satisfy 0x48 <= directory <= directory-hash <= file <= name <= data <= archive length in monotonic order.");
        }

        if (directoryCount == 0)
        {
            throw Failure("header", 0, "The directory count is zero, so the required root directory is missing.");
        }

        if (directoryHashCount != directoryCount - 1)
        {
            throw Failure(
                "header",
                0,
                $"The directory-hash count {directoryHashCount} does not equal the non-root directory count {directoryCount - 1}.");
        }

        if (fileCount > MaximumFileCount)
        {
            throw Failure(
                "header",
                0,
                $"The file count {fileCount} exceeds the configured maximum {MaximumFileCount}.");
        }

        if (repeatedDirectoryCount != directoryCount)
        {
            throw Failure(
                "header",
                0,
                $"The repeated directory count {repeatedDirectoryCount} does not match {directoryCount}.");
        }

        if (repeatedFileCount != fileCount)
        {
            throw Failure(
                "header",
                0,
                $"The repeated file count {repeatedFileCount} does not match {fileCount}.");
        }

        if (tableBufferSize == 0 || tableBufferSize > MaximumIndexBytes)
        {
            throw Failure(
                "header",
                0,
                $"The recorded table buffer size {tableBufferSize} is outside the supported range 1..{MaximumIndexBytes}.");
        }

        if (reservedFirst != 0 || reservedLast != 0)
        {
            throw Failure("header", 0, "A reserved header word is nonzero.");
        }

        return new Header(
            directoryTable,
            directoryHashTable,
            fileTable,
            nameTable,
            dataOffset,
            directoryCount,
            directoryHashCount,
            checked((int)fileCount),
            tableBufferSize,
            archiveLength);
    }

    internal static async Task<byte[]> ReadTableAsync(
        Stream stream,
        string tableName,
        uint offset,
        uint nextOffset,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var regionLength = checked((long)nextOffset - offset);
        if (regionLength > MaximumIndexBytes)
        {
            throw Failure(
                tableName,
                offset,
                $"The encoded table region length {regionLength} exceeds the configured maximum {MaximumIndexBytes}.");
        }

        if (regionLength == 0)
        {
            throw Failure(tableName, offset, "The encoded table region is empty.");
        }

        var encoded = new byte[checked((int)regionLength)];
        try
        {
            stream.Position = offset;
            await stream.ReadExactlyAsync(encoded, cancellationToken).ConfigureAwait(false);
        }
        catch (EndOfStreamException exception)
        {
            throw Failure(
                tableName,
                offset,
                $"The encoded {tableName} region is truncated before the declared table boundary.",
                exception);
        }
        catch (IOException exception)
        {
            throw Failure(
                tableName,
                offset,
                $"Reading the encoded {tableName} region failed: {exception.Message}",
                exception);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return DecodeTable(encoded, tableName, offset, cancellationToken);
    }

    private static byte[] DecodeTable(
        byte[] encoded,
        string tableName,
        uint tableOffset,
        CancellationToken cancellationToken)
    {
        var decoderInput = ExcludeMethodZeroPadding(encoded, tableName, tableOffset);
        try
        {
            return Level5CompressionDecoder.Decode(
                decoderInput,
                MaximumIndexBytes,
                cancellationToken);
        }
        catch (ArchiveFormatException exception)
        {
            throw Failure(
                tableName,
                tableOffset,
                $"The stream at archive byte offset 0x{tableOffset:X} is invalid: {exception.Message}",
                exception);
        }
    }

    private static ReadOnlySpan<byte> ExcludeMethodZeroPadding(
        byte[] encoded,
        string tableName,
        uint tableOffset)
    {
        if (encoded.Length < sizeof(uint))
        {
            return encoded;
        }

        var streamHeader = BinaryPrimitives.ReadUInt32LittleEndian(encoded);
        if ((streamHeader & 7u) != 0)
        {
            return encoded;
        }

        var declaredOutput = streamHeader >> 3;
        if (declaredOutput > MaximumIndexBytes)
        {
            return encoded;
        }

        var exactLength = checked(sizeof(uint) + (int)declaredOutput);
        if (encoded.Length <= exactLength)
        {
            return encoded;
        }

        var paddingLength = encoded.Length - exactLength;
        if (paddingLength > 3)
        {
            throw Failure(
                tableName,
                tableOffset,
                $"The uncompressed stream has {paddingLength} trailing bytes; alignment padding can contain at most three bytes.");
        }

        if (encoded.AsSpan(exactLength).IndexOfAnyExcept((byte)0) >= 0)
        {
            throw Failure(
                tableName,
                tableOffset,
                "The alignment bytes after the uncompressed stream are not zero.");
        }

        return encoded.AsSpan(0, exactLength);
    }

    private static void ValidateDecodedSizes(
        Header header,
        byte[] directoryTable,
        byte[] directoryHashTable,
        byte[] fileTable,
        byte[] nameTable)
    {
        var expectedDirectoryBytes = checked((int)header.DirectoryCount * DirectoryRowLength);
        if (directoryTable.Length != expectedDirectoryBytes)
        {
            throw Failure(
                "directory-table",
                header.DirectoryTable,
                $"The decoded byte count {directoryTable.Length} does not match directory count {header.DirectoryCount} times {DirectoryRowLength}.");
        }

        var expectedHashBytes = checked((int)header.DirectoryHashCount * DirectoryHashLength);
        if (directoryHashTable.Length != expectedHashBytes)
        {
            throw Failure(
                "directory-hash-table",
                header.DirectoryHashTable,
                $"The decoded byte count {directoryHashTable.Length} does not match directory-hash count {header.DirectoryHashCount} times {DirectoryHashLength}.");
        }

        var expectedFileBytes = checked(header.FileCount * FileRowLength);
        if (fileTable.Length != expectedFileBytes)
        {
            throw Failure(
                "file-table",
                header.FileTable,
                $"The decoded byte count {fileTable.Length} does not match file count {header.FileCount} times {FileRowLength}.");
        }

        var totalDecodedBytes = checked(
            (long)directoryTable.Length +
            directoryHashTable.Length +
            fileTable.Length +
            nameTable.Length);
        if (totalDecodedBytes > MaximumIndexBytes)
        {
            throw Failure(
                "directory-table",
                header.DirectoryTable,
                $"The decoded index tables exceed the configured maximum of {MaximumIndexBytes} bytes.");
        }

        if (header.TableBufferSize < totalDecodedBytes)
        {
            throw Failure(
                "header",
                0,
                $"The recorded table buffer size {header.TableBufferSize} is smaller than the decoded table byte count {totalDecodedBytes}.");
        }
    }

    private static DirectoryRow[] ParseDirectoryRows(Header header, byte[] table)
    {
        var rows = new DirectoryRow[header.DirectoryCount];
        uint previousHash = 0;
        for (var index = 0; index < rows.Length; index++)
        {
            var source = table.AsSpan(index * DirectoryRowLength, DirectoryRowLength);
            var hash = BinaryPrimitives.ReadUInt32LittleEndian(source);
            if (index > 0 && previousHash > hash)
            {
                throw Failure(
                    "directory-table",
                    header.DirectoryTable,
                    $"Directory row {index} at table byte offset {index * DirectoryRowLength} violates unsigned CRC32 ordering: {previousHash:X8} > {hash:X8}.");
            }

            var firstFile = BinaryPrimitives.ReadUInt16LittleEndian(source[8..]);
            var fileCount = BinaryPrimitives.ReadInt16LittleEndian(source[10..]);
            if (fileCount < 0)
            {
                throw Failure(
                    "directory-table",
                    header.DirectoryTable,
                    $"Directory row {index} has a negative file count.");
            }

            rows[index] = new DirectoryRow(
                hash,
                firstFile,
                fileCount,
                BinaryPrimitives.ReadUInt32LittleEndian(source[12..]),
                BinaryPrimitives.ReadUInt32LittleEndian(source[16..]));
            previousHash = hash;
        }

        return rows;
    }

    private static FileRow[] ParseFileRows(Header header, byte[] table)
    {
        var rows = new FileRow[header.FileCount];
        for (var index = 0; index < rows.Length; index++)
        {
            var source = table.AsSpan(index * FileRowLength, FileRowLength);
            rows[index] = new FileRow(
                BinaryPrimitives.ReadUInt32LittleEndian(source),
                BinaryPrimitives.ReadUInt32LittleEndian(source[4..]),
                BinaryPrimitives.ReadUInt32LittleEndian(source[8..]),
                BinaryPrimitives.ReadUInt32LittleEndian(source[12..]));
        }

        return rows;
    }

    private static int[] ValidateDirectoryFileRanges(
        Header header,
        IReadOnlyList<DirectoryRow> directoryRows,
        IReadOnlyList<FileRow> fileRows)
    {
        var owners = new int[header.FileCount];
        Array.Fill(owners, -1);
        for (var directoryIndex = 0; directoryIndex < directoryRows.Count; directoryIndex++)
        {
            var directory = directoryRows[directoryIndex];
            if (directory.FirstFile > header.FileCount ||
                directory.FileCount > header.FileCount - directory.FirstFile)
            {
                throw Failure(
                    "directory-table",
                    header.DirectoryTable,
                    $"Directory row {directoryIndex} has a file range outside the {header.FileCount} decoded file rows.");
            }

            uint previousHash = 0;
            for (var fileIndex = directory.FirstFile;
                 fileIndex < directory.FirstFile + directory.FileCount;
                 fileIndex++)
            {
                if (owners[fileIndex] >= 0)
                {
                    throw Failure(
                        "directory-table",
                        header.DirectoryTable,
                        $"Directory rows {owners[fileIndex]} and {directoryIndex} both own file row {fileIndex}.");
                }

                var hash = fileRows[fileIndex].Hash;
                if (fileIndex > directory.FirstFile && previousHash > hash)
                {
                    throw Failure(
                        "file-table",
                        header.FileTable,
                        $"File row {fileIndex} at table byte offset {fileIndex * FileRowLength} violates unsigned CRC32 ordering within its directory.");
                }

                owners[fileIndex] = directoryIndex;
                previousHash = hash;
            }
        }

        for (var fileIndex = 0; fileIndex < owners.Length; fileIndex++)
        {
            if (owners[fileIndex] < 0)
            {
                throw Failure(
                    "directory-table",
                    header.DirectoryTable,
                    $"The directory file ranges do not cover file row {fileIndex}.");
            }
        }

        return owners;
    }

    private static ParsedDirectory[] ParseDirectoryNamesAndHashes(
        Header header,
        IReadOnlyList<DirectoryRow> directoryRows,
        byte[] nameTable,
        out string[] directoryPaths)
    {
        var parsed = new ParsedDirectory[directoryRows.Count];
        directoryPaths = new string[directoryRows.Count];
        var nonRootPaths = new HashSet<string>(StringComparer.Ordinal);
        var rootIndex = -1;
        for (var index = 0; index < directoryRows.Count; index++)
        {
            var row = directoryRows[index];
            var nameBytes = ReadNameBytes(
                nameTable,
                row.NameOffset,
                "directory-table",
                header.DirectoryTable,
                index,
                16);
            var name = DecodeName(
                nameBytes,
                "directory-table",
                header.DirectoryTable,
                index,
                16);
            if (nameBytes.Length == 0)
            {
                if (row.Hash != RootHash)
                {
                    throw Failure(
                        "directory-table",
                        header.DirectoryTable,
                        $"The empty root directory row {index} does not use the Level-5 root hash.");
                }

                if (rootIndex >= 0)
                {
                    throw Failure(
                        "directory-table",
                        header.DirectoryTable,
                        $"Directory rows {rootIndex} and {index} both represent the empty root path.");
                }

                rootIndex = index;
                parsed[index] = new ParsedDirectory(
                    string.Empty,
                    row.FileNameBase,
                    true);
                continue;
            }

            var normalizedName = name.EndsWith('/')
                ? name[..^1]
                : name;
            ValidateVirtualPath(
                normalizedName,
                "directory-table",
                header.DirectoryTable,
                $"Directory row {index}");
            if (!nonRootPaths.Add(normalizedName))
            {
                throw Failure(
                    "directory-table",
                    header.DirectoryTable,
                    $"The archive contains duplicate normalized directory path at row {index}.");
            }

            var calculatedHash = ComputeCrc32(nameBytes);
            if (calculatedHash != row.Hash)
            {
                throw Failure(
                    "directory-table",
                    header.DirectoryTable,
                    $"Directory CRC32 at row {index} does not match the stored directory-name CP932 bytes.");
            }

            directoryPaths[index] = normalizedName;
            parsed[index] = new ParsedDirectory(normalizedName, row.FileNameBase, false);
        }

        if (rootIndex < 0)
        {
            throw Failure("directory-table", header.DirectoryTable, "The required empty root directory row is missing.");
        }

        return parsed;
    }

    private static void ValidateAuxiliaryDirectoryHashes(
        Header header,
        IReadOnlyList<DirectoryRow> directoryRows,
        byte[] hashTable,
        IReadOnlyList<ParsedDirectory> directories)
    {
        var actual = new uint[header.DirectoryHashCount];
        for (var index = 0; index < actual.Length; index++)
        {
            actual[index] = BinaryPrimitives.ReadUInt32LittleEndian(
                hashTable.AsSpan(index * DirectoryHashLength, DirectoryHashLength));
        }

        var expected = new List<uint>(actual.Length);
        for (var index = 0; index < directoryRows.Count; index++)
        {
            if (!directories[index].IsRoot)
            {
                expected.Add(directoryRows[index].Hash);
            }
        }

        Array.Sort(actual);
        expected.Sort();
        if (!actual.AsSpan().SequenceEqual(expected.ToArray()))
        {
            throw Failure(
                "directory-hash-table",
                header.DirectoryHashTable,
                "The auxiliary directory-hash membership and count do not match the non-root directory rows.");
        }
    }

    private static Dictionary<string, Entry> ParseFileNamesAndPayloads(
        Header header,
        IReadOnlyList<DirectoryRow> directoryRows,
        IReadOnlyList<FileRow> fileRows,
        IReadOnlyList<int> fileOwners,
        IReadOnlyList<ParsedDirectory> directories,
        IReadOnlyList<string> directoryPaths,
        byte[] nameTable)
    {
        var entries = new Dictionary<string, Entry>(header.FileCount, StringComparer.Ordinal);
        var directoryPathSet = directoryPaths
            .Where(path => !string.IsNullOrEmpty(path))
            .ToHashSet(StringComparer.Ordinal);
        for (var fileIndex = 0; fileIndex < fileRows.Count; fileIndex++)
        {
            var row = fileRows[fileIndex];
            var ownerIndex = fileOwners[fileIndex];
            var owner = directories[ownerIndex];
            var absoluteNameOffset = checked((long)owner.FileNameBase + row.NameOffset);
            var nameBytes = ReadNameBytes(
                nameTable,
                absoluteNameOffset,
                "file-table",
                header.FileTable,
                fileIndex,
                4);
            var fileName = DecodeName(
                nameBytes,
                "file-table",
                header.FileTable,
                fileIndex,
                4);
            ValidateFileName(
                fileName,
                "file-table",
                header.FileTable,
                fileIndex);

            var calculatedHash = ComputeCrc32(nameBytes);
            if (calculatedHash != row.Hash)
            {
                throw Failure(
                    "file-table",
                    header.FileTable,
                    $"File CRC32 at row {fileIndex} does not match the bare CP932 name bytes.");
            }

            var fullPath = owner.Path.Length == 0
                ? fileName
                : string.Concat(owner.Path, "/", fileName);
            if (directoryPathSet.Contains(fullPath) || !entries.TryAdd(fullPath, new Entry(0, 0)))
            {
                throw Failure(
                    "file-table",
                    header.FileTable,
                    $"File row {fileIndex} produces a duplicate normalized full path.");
            }

            var payloadStart = checked((long)header.DataOffset + row.PayloadOffset);
            var payloadEnd = checked(payloadStart + row.Length);
            if (payloadStart < header.DataOffset || payloadEnd > header.ArchiveLength)
            {
                throw Failure(
                    "file-table",
                    header.FileTable,
                    $"The payload range for file row {fileIndex} is outside the archive payload area.");
            }

            entries[fullPath] = new Entry(payloadStart, row.Length);
        }

        return entries;
    }

    private static void ValidatePayloadOverlap(Header header, IReadOnlyList<FileRow> fileRows)
    {
        var ranges = new List<PayloadRange>(fileRows.Count);
        for (var index = 0; index < fileRows.Count; index++)
        {
            var row = fileRows[index];
            if (row.Length == 0)
            {
                continue;
            }

            var start = checked((long)header.DataOffset + row.PayloadOffset);
            var end = checked(start + row.Length);
            ranges.Add(new PayloadRange(start, end, index));
        }

        ranges.Sort(static (left, right) =>
        {
            var comparison = left.Start.CompareTo(right.Start);
            return comparison != 0 ? comparison : left.End.CompareTo(right.End);
        });
        long previousEnd = -1;
        var previousIndex = -1;
        foreach (var range in ranges)
        {
            if (range.Start < previousEnd)
            {
                throw Failure(
                    "file-table",
                    header.FileTable,
                    $"File rows {previousIndex} and {range.RowIndex} have overlapping payload ranges.");
            }

            previousEnd = range.End;
            previousIndex = range.RowIndex;
        }
    }

    private static byte[] ReadNameBytes(
        byte[] nameTable,
        long offset,
        string tableName,
        uint tableOffset,
        int rowIndex,
        int fieldOffset)
    {
        if (offset < 0 || offset >= nameTable.Length)
        {
            throw Failure(
                tableName,
                tableOffset,
                $"Row {rowIndex} field +0x{fieldOffset:X} points outside the decoded name table.");
        }

        var available = nameTable.Length - checked((int)offset);
        var searchLength = Math.Min(available, MaximumPathBytes + 1);
        var relativeTerminator = nameTable.AsSpan(checked((int)offset), searchLength).IndexOf((byte)0);
        if (relativeTerminator < 0)
        {
            throw Failure(
                tableName,
                tableOffset,
                $"The CP932 name for row {rowIndex} is missing a NUL terminator or exceeds {MaximumPathBytes} bytes.");
        }

        if (relativeTerminator > MaximumPathBytes)
        {
            throw Failure(
                tableName,
                tableOffset,
                $"The CP932 name for row {rowIndex} exceeds {MaximumPathBytes} bytes.");
        }

        return nameTable.AsSpan(checked((int)offset), relativeTerminator).ToArray();
    }

    private static string DecodeName(
        byte[] nameBytes,
        string tableName,
        uint tableOffset,
        int rowIndex,
        int fieldOffset)
    {
        try
        {
            return Cp932.GetString(nameBytes);
        }
        catch (DecoderFallbackException exception)
        {
            throw Failure(
                tableName,
                tableOffset,
                $"The name for row {rowIndex} field +0x{fieldOffset:X} is not valid strict CP932.",
                exception);
        }
    }

    private static void ValidateVirtualPath(
        string path,
        string tableName,
        uint tableOffset,
        string rowDescription)
    {
        if (path.Length == 0 ||
            path[0] == '/' ||
            path[^1] == '/' ||
            path.Contains(':', StringComparison.Ordinal) ||
            path.Contains('\\', StringComparison.Ordinal) ||
            IsDriveQualified(path))
        {
            throw Failure(
                tableName,
                tableOffset,
                $"{rowDescription} is not a normalized relative path.");
        }

        foreach (var segment in path.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                throw Failure(
                    tableName,
                    tableOffset,
                    $"{rowDescription} is not a normalized relative path.");
            }
        }
    }

    private static void ValidateFileName(
        string name,
        string tableName,
        uint tableOffset,
        int rowIndex)
    {
        if (name.Length == 0 ||
            name is "." or ".." ||
            name.Contains(':', StringComparison.Ordinal) ||
            name.Contains('/', StringComparison.Ordinal) ||
            name.Contains('\\', StringComparison.Ordinal) ||
            IsDriveQualified(name))
        {
            throw Failure(
                tableName,
                tableOffset,
                $"File row {rowIndex} is not a normalized relative file name.");
        }
    }

    private static bool IsDriveQualified(string path)
    {
        return path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':';
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) == 0
                    ? crc >> 1
                    : (crc >> 1) ^ 0xEDB88320u;
            }
        }

        return ~crc;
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
        string tableName,
        uint tableOffset,
        string actual,
        Exception? innerException = null)
    {
        return new ArchiveFormatException(
            ExpectedFormat,
            $"{tableName}@0x{tableOffset:X}",
            $"{tableName} at archive byte offset 0x{tableOffset:X}: {actual}",
            innerException);
    }

    private readonly record struct Header(
        uint DirectoryTable,
        uint DirectoryHashTable,
        uint FileTable,
        uint NameTable,
        uint DataOffset,
        int DirectoryCount,
        int DirectoryHashCount,
        int FileCount,
        uint TableBufferSize,
        long ArchiveLength);

    private readonly record struct DirectoryRow(
        uint Hash,
        int FirstFile,
        int FileCount,
        uint FileNameBase,
        uint NameOffset);

    private readonly record struct FileRow(
        uint Hash,
        uint NameOffset,
        uint PayloadOffset,
        uint Length);

    private readonly record struct ParsedDirectory(
        string Path,
        uint FileNameBase,
        bool IsRoot);

    private readonly record struct PayloadRange(long Start, long End, int RowIndex);

    private readonly record struct Entry(long Offset, long Length)
    {
        public long End => checked(Offset + Length);
    }
}
