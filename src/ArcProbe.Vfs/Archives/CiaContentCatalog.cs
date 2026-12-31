using System.Buffers.Binary;
using System.Collections.Immutable;

namespace ArcProbe.Vfs.Archives;

internal enum TmdEncryptionState
{
    Encrypted,
    Unencrypted,
    Unknown,
}

internal sealed record CiaContentRecord(
    int ContentIndex,
    uint ContentId,
    ushort TmdContentType,
    long TmdContentSize,
    long Offset,
    long Length)
{
    public TmdEncryptionState EncryptionState =>
        (TmdContentType & 0x0001) != 0
            ? TmdEncryptionState.Encrypted
            : TmdEncryptionState.Unencrypted;
}

internal sealed record CiaHeader(
    uint HeaderSize,
    ushort Type,
    ushort Version,
    long CertificateChainSize,
    long TicketSize,
    long TmdSize,
    long MetaSize,
    long ContentSize,
    long CertificateChainOffset,
    long TicketOffset,
    long TmdOffset,
    long ContentOffset,
    long MetaOffset,
    long EndOffset);

internal sealed class CiaContentCatalog
{
    internal const int HeaderSize = 0x2020;
    internal const int ContentIndexOffset = 0x20;
    internal const int ContentIndexLength = 0x2000;
    internal const int Alignment = 64;
    internal const int OptionalCertificateChainLength = 0x700;
    internal const int TmdHeaderAndContentInfoLength = 0x9C4;
    internal const int TmdContentCountOffset = 0x9E;
    internal const int TmdContentChunkLength = 0x30;
    internal const int MaximumContentCount = 4096;
    internal const int MaximumTmdBytes = 16 * 1024 * 1024;
    internal const uint Rsa4096SignatureType = 0x00010003;
    internal const uint Rsa2048SignatureType = 0x00010004;
    internal const uint EcdsaSignatureType = 0x00010005;

    private CiaContentCatalog(
        CiaHeader header,
        ImmutableArray<CiaContentRecord> records,
        int totalTmdContentCount,
        bool hasOptionalCertificateChain)
    {
        Header = header;
        Records = records;
        TotalTmdContentCount = totalTmdContentCount;
        HasOptionalCertificateChain = hasOptionalCertificateChain;
    }

    public CiaHeader Header { get; }

    public ImmutableArray<CiaContentRecord> Records { get; }

    public int TotalTmdContentCount { get; }

    public bool HasOptionalCertificateChain { get; }

    public long ContentRegionOffset => Header.ContentOffset;

    public long ContentRegionLength => Header.ContentSize;

    public long MetaOffset => Header.MetaOffset;

    public long MetaLength => Header.MetaSize;

    internal static bool CanOpen(ReadOnlySpan<byte> header, long fileLength)
    {
        if (header.Length < HeaderSize || fileLength < HeaderSize)
        {
            return false;
        }

        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(header[0x00..0x04]);
        var type = BinaryPrimitives.ReadUInt16LittleEndian(header[0x04..0x06]);
        var certSize = BinaryPrimitives.ReadUInt32LittleEndian(header[0x08..0x0C]);
        var ticketSize = BinaryPrimitives.ReadUInt32LittleEndian(header[0x0C..0x10]);
        var tmdSize = BinaryPrimitives.ReadUInt32LittleEndian(header[0x10..0x14]);
        var metaSize = BinaryPrimitives.ReadUInt32LittleEndian(header[0x14..0x18]);
        var rawContentSize = BinaryPrimitives.ReadUInt64LittleEndian(header[0x18..0x20]);

        if (headerSize != HeaderSize || type != 0 || tmdSize == 0 || rawContentSize == 0 || rawContentSize > long.MaxValue)
        {
            return false;
        }

        try
        {
            var certOffset = AlignUp64(headerSize);
            var ticketOffset = AlignUp64(checked(certOffset + certSize));
            var tmdOffset = AlignUp64(checked(ticketOffset + ticketSize));
            var contentOffset = AlignUp64(checked(tmdOffset + tmdSize));
            var metaOffset = AlignUp64(checked(contentOffset + (long)rawContentSize));
            var endOffset = checked(metaOffset + metaSize);
            return endOffset <= fileLength;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    internal static async Task<CiaContentCatalog> ReadAsync(
        IArchiveByteSource source,
        string location,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(location);
        cancellationToken.ThrowIfCancellationRequested();

        var fileLength = source.Length;
        if (fileLength < HeaderSize)
        {
            throw new CiaFormatException(
                CiaFormatException.HeaderDiagnosticCode,
                $"{location}@0x0",
                $"CIA file length >= 0x{HeaderSize:x}",
                $"CIA file length 0x{fileLength:x}");
        }

        var headerBytes = new byte[HeaderSize];
        await ReadExactAsync(source, 0, headerBytes, $"{location}@0x0", cancellationToken)
            .ConfigureAwait(false);

        var header = ParseAndValidateHeader(headerBytes, fileLength, location);
        var presentIndices = ReadContentIndexBitmapMsbFirst(
            headerBytes.AsSpan(ContentIndexOffset, ContentIndexLength));
        if (presentIndices.Count == 0)
        {
            throw new CiaFormatException(
                CiaFormatException.ContentDiagnosticCode,
                $"{location}@0x{ContentIndexOffset:x}",
                "At least one content bit set in CIA ContentIndex bitmap",
                "CIA ContentIndex bitmap has zero bits set");
        }

        if (header.TmdSize == 0)
        {
            throw new CiaFormatException(
                CiaFormatException.ContentDiagnosticCode,
                $"{location}@0x{header.TmdOffset:x}",
                "TMD size >= 4",
                "TMD size is 0");
        }

        if (header.TmdSize > MaximumTmdBytes)
        {
            throw new CiaFormatException(
                CiaFormatException.BoundaryDiagnosticCode,
                $"{location}@0x{header.TmdOffset:x}",
                $"TMD size <= {MaximumTmdBytes} bytes",
                $"TMD size {header.TmdSize} bytes exceeds limit");
        }

        var tmdBytes = new byte[(int)header.TmdSize];
        await ReadExactAsync(
            source,
            header.TmdOffset,
            tmdBytes,
            $"{location}@0x{header.TmdOffset:x}",
            cancellationToken).ConfigureAwait(false);

        return ParseTmdAndBuildCatalog(
            header,
            tmdBytes,
            presentIndices,
            location);
    }

    private static CiaHeader ParseAndValidateHeader(
        ReadOnlySpan<byte> header,
        long fileLength,
        string location)
    {
        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(header[0x00..0x04]);
        var type = BinaryPrimitives.ReadUInt16LittleEndian(header[0x04..0x06]);
        var version = BinaryPrimitives.ReadUInt16LittleEndian(header[0x06..0x08]);
        var certSize = BinaryPrimitives.ReadUInt32LittleEndian(header[0x08..0x0C]);
        var ticketSize = BinaryPrimitives.ReadUInt32LittleEndian(header[0x0C..0x10]);
        var tmdSize = BinaryPrimitives.ReadUInt32LittleEndian(header[0x10..0x14]);
        var metaSize = BinaryPrimitives.ReadUInt32LittleEndian(header[0x14..0x18]);
        var rawContentSize = BinaryPrimitives.ReadUInt64LittleEndian(header[0x18..0x20]);

        if (headerSize != HeaderSize)
        {
            throw new CiaFormatException(
                CiaFormatException.HeaderDiagnosticCode,
                $"{location}@0x0",
                $"CIA HeaderSize == 0x{HeaderSize:x}",
                $"CIA HeaderSize == 0x{headerSize:x}");
        }

        if (type != 0)
        {
            throw new CiaFormatException(
                CiaFormatException.HeaderDiagnosticCode,
                $"{location}@0x4",
                "CIA Type == 0",
                $"CIA Type == {type}");
        }

        if (rawContentSize == 0)
        {
            throw new CiaFormatException(
                CiaFormatException.HeaderDiagnosticCode,
                $"{location}@0x18",
                "CIA ContentSize > 0",
                "CIA ContentSize == 0");
        }

        if (rawContentSize > long.MaxValue)
        {
            throw new CiaFormatException(
                CiaFormatException.BoundaryDiagnosticCode,
                $"{location}@0x18",
                $"CIA ContentSize <= {long.MaxValue}",
                $"CIA ContentSize {rawContentSize} overflows signed 64-bit offset arithmetic");
        }

        long certOffset;
        long ticketOffset;
        long tmdOffset;
        long contentOffset;
        long metaOffset;
        long endOffset;
        var contentSize = (long)rawContentSize;
        try
        {
            certOffset = AlignUp64(headerSize);
            ticketOffset = AlignUp64(checked(certOffset + certSize));
            tmdOffset = AlignUp64(checked(ticketOffset + ticketSize));
            contentOffset = AlignUp64(checked(tmdOffset + tmdSize));
            metaOffset = AlignUp64(checked(contentOffset + contentSize));
            endOffset = checked(metaOffset + metaSize);
        }
        catch (OverflowException ex)
        {
            throw new CiaFormatException(
                CiaFormatException.BoundaryDiagnosticCode,
                $"{location}@0x0",
                "CIA aligned region offsets within signed 64-bit range",
                "CIA header sizes overflowed 64-bit offset alignment",
                innerException: ex);
        }

        if (endOffset > fileLength)
        {
            throw new CiaFormatException(
                CiaFormatException.BoundaryDiagnosticCode,
                $"{location}@0x0",
                $"CIA aligned end offset 0x{endOffset:x} <= file length 0x{fileLength:x}",
                $"CIA aligned regions extend to 0x{endOffset:x}, beyond file length 0x{fileLength:x}");
        }

        return new CiaHeader(
            headerSize,
            type,
            version,
            certSize,
            ticketSize,
            tmdSize,
            metaSize,
            contentSize,
            certOffset,
            ticketOffset,
            tmdOffset,
            contentOffset,
            metaOffset,
            endOffset);
    }

    private static CiaContentCatalog ParseTmdAndBuildCatalog(
        CiaHeader header,
        ReadOnlySpan<byte> tmd,
        List<int> presentIndices,
        string location)
    {
        var tmdLocation = $"{location}@0x{header.TmdOffset:x}";
        if (tmd.Length < sizeof(uint))
        {
            throw new CiaFormatException(
                CiaFormatException.ContentDiagnosticCode,
                tmdLocation,
                "TMD signature type (4 bytes)",
                $"TMD size {tmd.Length} is too short to contain a signature type");
        }

        var signatureType = BinaryPrimitives.ReadUInt32BigEndian(tmd[0..4]);
        var signatureLength = signatureType switch
        {
            Rsa4096SignatureType => 0x240,
            Rsa2048SignatureType => 0x140,
            EcdsaSignatureType => 0x80,
            _ => throw new CiaFormatException(
                CiaFormatException.ContentDiagnosticCode,
                tmdLocation,
                "TMD signature type 0x00010003, 0x00010004, or 0x00010005",
                $"Unsupported TMD signature type 0x{signatureType:x8}"),
        };

        var minimumHeaderLength = checked(signatureLength + TmdHeaderAndContentInfoLength);
        if (tmd.Length < minimumHeaderLength)
        {
            throw new CiaFormatException(
                CiaFormatException.ContentDiagnosticCode,
                tmdLocation,
                $"TMD size >= 0x{minimumHeaderLength:x}",
                $"TMD size 0x{tmd.Length:x} is shorter than signature and TMD header");
        }

        var contentCount = BinaryPrimitives.ReadUInt16BigEndian(
            tmd.Slice(checked(signatureLength + TmdContentCountOffset), sizeof(ushort)));
        if (contentCount == 0 || contentCount > MaximumContentCount)
        {
            throw new CiaFormatException(
                CiaFormatException.ContentDiagnosticCode,
                tmdLocation,
                $"TMD ContentCount in [1, {MaximumContentCount}]",
                $"TMD ContentCount is {contentCount}");
        }

        long requiredTmdSize;
        try
        {
            requiredTmdSize = checked(minimumHeaderLength + ((long)contentCount * TmdContentChunkLength));
        }
        catch (OverflowException ex)
        {
            throw new CiaFormatException(
                CiaFormatException.BoundaryDiagnosticCode,
                tmdLocation,
                "TMD content chunk array size within 64-bit bounds",
                "TMD content chunk table size overflowed",
                innerException: ex);
        }

        if (tmd.Length < requiredTmdSize)
        {
            throw new CiaFormatException(
                CiaFormatException.ContentDiagnosticCode,
                tmdLocation,
                $"TMD size >= 0x{requiredTmdSize:x} for {contentCount} content chunk(s)",
                $"TMD size 0x{tmd.Length:x} is truncated");
        }

        var hasOptionalCertificateChain = tmd.Length - requiredTmdSize == OptionalCertificateChainLength;
        var chunksByIndex = new Dictionary<int, RawChunkRecord>(contentCount);
        var seenContentIds = new HashSet<uint>(contentCount);

        for (var i = 0; i < contentCount; i++)
        {
            var chunkOffset = checked(minimumHeaderLength + (i * TmdContentChunkLength));
            var chunk = tmd.Slice(chunkOffset, TmdContentChunkLength);
            var contentId = BinaryPrimitives.ReadUInt32BigEndian(chunk[0x00..0x04]);
            var contentIndex = BinaryPrimitives.ReadUInt16BigEndian(chunk[0x04..0x06]);
            var contentType = BinaryPrimitives.ReadUInt16BigEndian(chunk[0x06..0x08]);
            var rawSize = BinaryPrimitives.ReadUInt64BigEndian(chunk[0x08..0x10]);

            if (!seenContentIds.Add(contentId))
            {
                throw new CiaFormatException(
                    CiaFormatException.ContentDiagnosticCode,
                    $"{location}@0x{header.TmdOffset + chunkOffset:x}",
                    "Unique TMD ContentId values",
                    $"Duplicate TMD ContentId 0x{contentId:x8}");
            }

            if (chunksByIndex.ContainsKey(contentIndex))
            {
                throw new CiaFormatException(
                    CiaFormatException.ContentDiagnosticCode,
                    $"{location}@0x{header.TmdOffset + chunkOffset:x}",
                    "Unique TMD ContentIndex values",
                    $"Duplicate TMD ContentIndex {contentIndex}");
            }

            if (rawSize == 0)
            {
                throw new CiaFormatException(
                    CiaFormatException.ContentDiagnosticCode,
                    $"{location}@0x{header.TmdOffset + chunkOffset:x}",
                    $"TMD ContentSize > 0 for content 0x{contentId:x8}",
                    $"TMD ContentSize is 0 for content 0x{contentId:x8}");
            }

            if (rawSize > long.MaxValue)
            {
                throw new CiaFormatException(
                    CiaFormatException.BoundaryDiagnosticCode,
                    $"{location}@0x{header.TmdOffset + chunkOffset:x}",
                    $"TMD ContentSize <= {long.MaxValue}",
                    $"TMD ContentSize {rawSize} overflows signed 64-bit arithmetic for content 0x{contentId:x8}");
            }

            chunksByIndex[contentIndex] = new RawChunkRecord(contentIndex, contentId, contentType, (long)rawSize);
        }

        long contentRegionEnd;
        try
        {
            contentRegionEnd = checked(header.ContentOffset + header.ContentSize);
        }
        catch (OverflowException ex)
        {
            throw new CiaFormatException(
                CiaFormatException.BoundaryDiagnosticCode,
                $"{location}@0x{header.ContentOffset:x}",
                "CIA content region end within signed 64-bit range",
                "CIA content region end overflowed",
                innerException: ex);
        }

        var builder = ImmutableArray.CreateBuilder<CiaContentRecord>(presentIndices.Count);
        var currentOffset = header.ContentOffset;
        for (var i = 0; i < presentIndices.Count; i++)
        {
            var index = presentIndices[i];
            if (!chunksByIndex.TryGetValue(index, out var chunk))
            {
                throw new CiaFormatException(
                    CiaFormatException.ContentDiagnosticCode,
                    $"{location}@0x{ContentIndexOffset:x}",
                    $"TMD chunk record matching ContentIndex bitmap bit {index}",
                    $"ContentIndex bitmap references missing TMD content index {index}");
            }

            if ((currentOffset & (Alignment - 1)) != 0)
            {
                throw new CiaFormatException(
                    CiaFormatException.BoundaryDiagnosticCode,
                    $"{location}@0x{currentOffset:x}",
                    "64-byte aligned content start offset",
                    $"Content 0x{chunk.ContentId:x8} offset 0x{currentOffset:x} is not 64-byte aligned");
            }

            long recordEnd;
            try
            {
                recordEnd = checked(currentOffset + chunk.Size);
            }
            catch (OverflowException ex)
            {
                throw new CiaFormatException(
                    CiaFormatException.BoundaryDiagnosticCode,
                    $"{location}@0x{currentOffset:x}",
                    "Content end offset within signed 64-bit range",
                    $"Content 0x{chunk.ContentId:x8} end offset overflowed",
                    innerException: ex);
            }

            if (recordEnd > contentRegionEnd)
            {
                throw new CiaFormatException(
                    CiaFormatException.BoundaryDiagnosticCode,
                    $"{location}@0x{currentOffset:x}",
                    $"Content 0x{chunk.ContentId:x8} end offset 0x{recordEnd:x} <= content region end 0x{contentRegionEnd:x}",
                    $"Content 0x{chunk.ContentId:x8} extends beyond CIA content region");
            }

            builder.Add(new CiaContentRecord(
                chunk.ContentIndex,
                chunk.ContentId,
                chunk.ContentType,
                chunk.Size,
                currentOffset,
                chunk.Size));

            if (i < presentIndices.Count - 1)
            {
                try
                {
                    currentOffset = AlignUp64(recordEnd);
                }
                catch (OverflowException ex)
                {
                    throw new CiaFormatException(
                        CiaFormatException.BoundaryDiagnosticCode,
                        $"{location}@0x{recordEnd:x}",
                        "Next 64-byte aligned content offset within signed 64-bit range",
                        "Next content start offset overflowed during 64-byte alignment",
                        innerException: ex);
                }
            }
        }

        return new CiaContentCatalog(
            header,
            builder.MoveToImmutable(),
            contentCount,
            hasOptionalCertificateChain);
    }

    private static List<int> ReadContentIndexBitmapMsbFirst(ReadOnlySpan<byte> bitmap)
    {
        var indices = new List<int>();
        for (var byteIndex = 0; byteIndex < bitmap.Length; byteIndex++)
        {
            var value = bitmap[byteIndex];
            if (value == 0)
            {
                continue;
            }

            for (var bit = 0; bit < 8; bit++)
            {
                if ((value & (0x80 >> bit)) != 0)
                {
                    indices.Add((byteIndex << 3) + bit);
                }
            }
        }

        return indices;
    }

    private static async Task ReadExactAsync(
        IArchiveByteSource source,
        long offset,
        Memory<byte> destination,
        string location,
        CancellationToken cancellationToken)
    {
        var totalRead = 0;
        while (totalRead < destination.Length)
        {
            var read = await source
                .ReadAtAsync(checked(offset + totalRead), destination[totalRead..], cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                throw new CiaFormatException(
                    CiaFormatException.BoundaryDiagnosticCode,
                    location,
                    $"{destination.Length} bytes at offset 0x{offset:x}",
                    $"Unexpected end of stream after {totalRead} bytes");
            }

            totalRead = checked(totalRead + read);
        }
    }

    internal static long AlignUp64(long value)
    {
        if (value < 0)
        {
            throw new OverflowException("Cannot align a negative offset.");
        }

        const long mask = Alignment - 1;
        return checked((value + mask) & ~mask);
    }

    private readonly record struct RawChunkRecord(int ContentIndex, uint ContentId, ushort ContentType, long Size);
}
