using System.Buffers.Binary;
using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Inspectors.Anmc;

public sealed record AnmcUnknownChunk(uint Type, uint Offset, uint Length);

public sealed class AnmcLayout
{
    public const ushort CurrentVersion = 1;
    public const int HeaderLength = 32;
    public const int DirectoryEntryLength = 16;
    public const int LayoutEntryLength = 32;
    public const uint TextureTableChunkType = 0x52584554u;
    public const uint LayoutChunkType = 0x5259414Cu;
    public const int MaximumChunkCount = 65_536;
    public const int MaximumTextureCount = 65_536;
    public const int MaximumLayoutEntryCount = 65_536;
    public const string DefaultVirtualUri = "anmc://stream";
    public const string OutOfStreamReferenceCode = "L5-ANMC-REF-001";

    private const int ReadBufferLength = 4096;
    private const int DirectoryKindOffset = 0;
    private const int DirectoryChunkOffset = 4;
    private const int DirectoryChunkLength = 8;

    private AnmcLayout(
        string layoutUri,
        uint sourceWidth,
        uint sourceHeight,
        IReadOnlyList<uint> textureCrc32Values,
        IReadOnlyList<AnmcRawLayoutReference> references,
        IReadOnlyList<AnmcUnknownChunk> unknownChunks,
        IReadOnlyList<Diagnostic> diagnostics)
    {
        LayoutUri = layoutUri;
        SourceWidth = sourceWidth;
        SourceHeight = sourceHeight;
        TextureCrc32Values = textureCrc32Values;
        References = references;
        UnknownChunks = unknownChunks;
        Diagnostics = diagnostics;
    }

    public string LayoutUri { get; }

    public uint SourceWidth { get; }

    public uint SourceHeight { get; }

    public IReadOnlyList<AnmcUnknownChunk> UnknownChunks { get; }

    public IReadOnlyList<Diagnostic> Diagnostics { get; }

    internal IReadOnlyList<uint> TextureCrc32Values { get; }

    internal IReadOnlyList<AnmcRawLayoutReference> References { get; }

    public static Task<AnmcLayout> ReadAsync(
        Stream source,
        CancellationToken cancellationToken = default) =>
        ReadAsync(source, DefaultVirtualUri, cancellationToken);

    internal static async Task<AnmcLayout> ReadAsync(
        Stream source,
        string layoutUri,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(layoutUri);
        cancellationToken.ThrowIfCancellationRequested();

        var header = new byte[HeaderLength];
        try
        {
            await ReadExactlyAsync(source, header, cancellationToken);
        }
        catch (AnmcChunkTruncatedException)
        {
            throw new InvalidDataException(
                $"The ANMC header requires {HeaderLength} bytes.");
        }
        var (sourceWidth, sourceHeight, declaredLength, chunkCount) = ParseHeader(header);
        var directoryEnd = checked((ulong)HeaderLength + ((ulong)chunkCount * DirectoryEntryLength));
        if (directoryEnd > declaredLength)
        {
            throw new InvalidDataException(
                "The ANMC chunk directory extends beyond the declared stream length.");
        }

        var directory = await ReadDirectoryAsync(
            source,
            checked((int)chunkCount),
            cancellationToken);
        var diagnostics = new List<Diagnostic>();
        var unknownChunks = new List<AnmcUnknownChunk>();
        IReadOnlyList<uint>? textureCrc32Values = null;
        IReadOnlyList<AnmcRawLayoutReference>? layoutReferences = null;
        var readBuffer = new byte[ReadBufferLength];
        var cursor = directoryEnd;

        foreach (var reference in directory.OrderBy(item => item.Offset).ThenBy(item => item.EntryIndex))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var end = checked((ulong)reference.Offset + reference.Length);
            if (end > declaredLength)
            {
                diagnostics.Add(OutOfStreamDiagnostic(
                    layoutUri,
                    reference.DirectoryOffset,
                    reference.Offset,
                    reference.Length,
                    declaredLength));
                continue;
            }

            if (reference.Offset < directoryEnd || reference.Offset < cursor)
            {
                throw new InvalidDataException(
                    "ANMC chunks overlap the header, directory, or another chunk.");
            }

            try
            {
                await SkipExactlyAsync(
                    source,
                    reference.Offset - cursor,
                    readBuffer,
                    cancellationToken);
                cursor = reference.Offset;

                switch (reference.Type)
                {
                    case TextureTableChunkType:
                        if (textureCrc32Values is not null)
                        {
                            throw new InvalidDataException(
                                "An ANMC stream cannot contain more than one texture table chunk.");
                        }

                        textureCrc32Values = await ReadTextureTableAsync(
                            source,
                            reference.Length,
                            cancellationToken);
                        break;
                    case LayoutChunkType:
                        if (layoutReferences is not null)
                        {
                            throw new InvalidDataException(
                                "An ANMC stream cannot contain more than one layout chunk.");
                        }

                        layoutReferences = await ReadLayoutChunkAsync(
                            source,
                            reference.Length,
                            cancellationToken);
                        break;
                    default:
                        unknownChunks.Add(new AnmcUnknownChunk(
                            reference.Type,
                            reference.Offset,
                            reference.Length));
                        await SkipExactlyAsync(
                            source,
                            reference.Length,
                            readBuffer,
                            cancellationToken);
                        break;
                }

                cursor = end;
            }
            catch (AnmcChunkTruncatedException)
            {
                diagnostics.Add(TruncatedReferenceDiagnostic(
                    layoutUri,
                    reference.DirectoryOffset,
                    reference.Offset,
                    reference.Length));
                break;
            }
        }

        if (textureCrc32Values is null && diagnostics.Count == 0)
        {
            throw new InvalidDataException("The ANMC stream does not contain a texture table chunk.");
        }

        if (layoutReferences is null && diagnostics.Count == 0)
        {
            throw new InvalidDataException("The ANMC stream does not contain a layout chunk.");
        }

        return new AnmcLayout(
            layoutUri,
            sourceWidth,
            sourceHeight,
            Array.AsReadOnly(textureCrc32Values?.ToArray() ?? []),
            Array.AsReadOnly(layoutReferences?.ToArray() ?? []),
            Array.AsReadOnly(unknownChunks.ToArray()),
            CanonicalDiagnostics(diagnostics));
    }

    private static (uint SourceWidth, uint SourceHeight, uint DeclaredLength, uint ChunkCount) ParseHeader(
        ReadOnlySpan<byte> header)
    {
        if (!header[..4].SequenceEqual("ANMC"u8))
        {
            throw new InvalidDataException("The stream does not contain an ANMC header.");
        }

        var version = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(4, 2));
        if (version != CurrentVersion)
        {
            throw new InvalidDataException($"Unsupported ANMC version {version}.");
        }

        var headerLength = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(6, 2));
        if (headerLength != HeaderLength)
        {
            throw new InvalidDataException(
                $"The ANMC header length must be {HeaderLength}; the stream declares {headerLength}.");
        }

        var sourceWidth = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(8, 4));
        var sourceHeight = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(12, 4));
        if (sourceWidth == 0 || sourceHeight == 0)
        {
            throw new InvalidDataException("The ANMC source dimensions must be nonzero.");
        }

        var declaredLength = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(16, 4));
        if (declaredLength < HeaderLength)
        {
            throw new InvalidDataException(
                $"The ANMC stream length cannot be smaller than its {HeaderLength}-byte header.");
        }

        var chunkCount = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(20, 4));
        if (chunkCount > MaximumChunkCount)
        {
            throw new InvalidDataException(
                $"The ANMC chunk count exceeds the supported maximum of {MaximumChunkCount}.");
        }

        var directoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(24, 4));
        if (directoryOffset != HeaderLength)
        {
            throw new InvalidDataException(
                $"The ANMC chunk directory must begin at offset {HeaderLength}.");
        }

        return (sourceWidth, sourceHeight, declaredLength, chunkCount);
    }

    private static async Task<IReadOnlyList<ChunkReference>> ReadDirectoryAsync(
        Stream source,
        int chunkCount,
        CancellationToken cancellationToken)
    {
        var result = new ChunkReference[chunkCount];
        var entry = new byte[DirectoryEntryLength];
        for (var index = 0; index < chunkCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await ReadExactlyAsync(source, entry, cancellationToken);
            }
            catch (AnmcChunkTruncatedException)
            {
                throw new InvalidDataException(
                    "The ANMC stream ended before the declared chunk directory was complete.");
            }

            var directoryOffset = checked((uint)(HeaderLength + (index * DirectoryEntryLength)));
            result[index] = new ChunkReference(
                index,
                directoryOffset,
                BinaryPrimitives.ReadUInt32LittleEndian(entry.AsSpan(DirectoryKindOffset)),
                BinaryPrimitives.ReadUInt32LittleEndian(entry.AsSpan(DirectoryChunkOffset)),
                BinaryPrimitives.ReadUInt32LittleEndian(entry.AsSpan(DirectoryChunkLength)));
        }

        return Array.AsReadOnly(result);
    }

    private static async Task<IReadOnlyList<uint>> ReadTextureTableAsync(
        Stream source,
        uint chunkLength,
        CancellationToken cancellationToken)
    {
        var count = await ReadCountAsync(source, chunkLength, MaximumTextureCount, cancellationToken);
        var expectedLength = checked(sizeof(uint) + (count * sizeof(uint)));
        ValidateChunkLength(chunkLength, expectedLength, "texture table");

        var result = new uint[count];
        var value = new byte[sizeof(uint)];
        for (var index = 0; index < result.Length; index++)
        {
            await ReadExactlyAsync(source, value, cancellationToken);
            result[index] = BinaryPrimitives.ReadUInt32LittleEndian(value);
        }

        return result;
    }

    private static async Task<IReadOnlyList<AnmcRawLayoutReference>> ReadLayoutChunkAsync(
        Stream source,
        uint chunkLength,
        CancellationToken cancellationToken)
    {
        var count = await ReadCountAsync(
            source,
            chunkLength,
            MaximumLayoutEntryCount,
            cancellationToken);
        var expectedLength = checked(sizeof(uint) + (count * LayoutEntryLength));
        ValidateChunkLength(chunkLength, expectedLength, "layout");

        var result = new AnmcRawLayoutReference[count];
        var entry = new byte[LayoutEntryLength];
        for (var index = 0; index < result.Length; index++)
        {
            await ReadExactlyAsync(source, entry, cancellationToken);
            result[index] = new AnmcRawLayoutReference(
                BinaryPrimitives.ReadUInt32LittleEndian(entry.AsSpan(0)),
                BinaryPrimitives.ReadUInt32LittleEndian(entry.AsSpan(4)),
                BinaryPrimitives.ReadUInt32LittleEndian(entry.AsSpan(8)),
                BinaryPrimitives.ReadUInt32LittleEndian(entry.AsSpan(12)),
                BinaryPrimitives.ReadUInt32LittleEndian(entry.AsSpan(16)),
                BinaryPrimitives.ReadUInt32LittleEndian(entry.AsSpan(20)),
                BinaryPrimitives.ReadUInt32LittleEndian(entry.AsSpan(24)),
                BinaryPrimitives.ReadUInt32LittleEndian(entry.AsSpan(28)));
        }

        return result;
    }

    private static async Task<int> ReadCountAsync(
        Stream source,
        uint chunkLength,
        int maximumCount,
        CancellationToken cancellationToken)
    {
        if (chunkLength < sizeof(uint))
        {
            throw new InvalidDataException("An ANMC table chunk is too short to contain its entry count.");
        }

        var countBytes = new byte[sizeof(uint)];
        await ReadExactlyAsync(source, countBytes, cancellationToken);
        var count = BinaryPrimitives.ReadUInt32LittleEndian(countBytes);
        if (count > maximumCount)
        {
            throw new InvalidDataException(
                $"An ANMC table count exceeds the supported maximum of {maximumCount}.");
        }

        return checked((int)count);
    }

    private static void ValidateChunkLength(uint actual, int expected, string chunkName)
    {
        if (actual != expected)
        {
            throw new InvalidDataException(
                $"The ANMC {chunkName} chunk length must be {expected}; the stream declares {actual}.");
        }
    }

    private static async Task ReadExactlyAsync(
        Stream source,
        Memory<byte> destination,
        CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < destination.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = await source.ReadAsync(destination[offset..], cancellationToken);
            if (read == 0)
            {
                throw new AnmcChunkTruncatedException();
            }

            offset += read;
        }
    }

    private static async Task SkipExactlyAsync(
        Stream source,
        ulong length,
        byte[] buffer,
        CancellationToken cancellationToken)
    {
        while (length > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytesToRead = checked((int)Math.Min((ulong)buffer.Length, length));
            await ReadExactlyAsync(source, buffer.AsMemory(0, bytesToRead), cancellationToken);
            length -= checked((ulong)bytesToRead);
        }
    }

    private static IReadOnlyList<Diagnostic> CanonicalDiagnostics(IEnumerable<Diagnostic> diagnostics) =>
        Array.AsReadOnly(diagnostics
            .OrderBy(diagnostic => diagnostic.Code, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.Severity)
            .ThenBy(diagnostic => diagnostic.Location, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.Expected, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.Actual, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.RemediationHint, StringComparer.Ordinal)
            .ToArray());

    private static Diagnostic OutOfStreamDiagnostic(
        string layoutUri,
        uint directoryOffset,
        uint offset,
        uint length,
        uint declaredLength)
    {
        var end = checked((ulong)offset + length);
        return new Diagnostic(
            OutOfStreamReferenceCode,
            DiagnosticSeverity.Error,
            DiagnosticLocation(layoutUri, directoryOffset),
            FormattableString.Invariant(
                $"chunk range [0x{offset:X8}, 0x{end:X8}) within ANMC stream length 0x{declaredLength:X8}"),
            FormattableString.Invariant(
                $"chunk range [0x{offset:X8}, 0x{end:X8}) extends outside the ANMC stream"),
            "Correct the ANMC chunk offset and length so the referenced range stays within the stream.");
    }

    private static Diagnostic TruncatedReferenceDiagnostic(
        string layoutUri,
        uint directoryOffset,
        uint offset,
        uint length)
    {
        var end = checked((ulong)offset + length);
        return new Diagnostic(
            OutOfStreamReferenceCode,
            DiagnosticSeverity.Error,
            DiagnosticLocation(layoutUri, directoryOffset),
            FormattableString.Invariant(
                $"referenced chunk range [0x{offset:X8}, 0x{end:X8}) within the ANMC stream"),
            FormattableString.Invariant(
                $"stream ended before the referenced chunk range [0x{offset:X8}, 0x{end:X8}) could be read"),
            "Restore the complete ANMC chunk or reduce its declared offset and length.");
    }

    private static string DiagnosticLocation(string layoutUri, uint directoryOffset) =>
        FormattableString.Invariant($"{layoutUri}#0x{directoryOffset:X8}");

    internal readonly record struct AnmcRawLayoutReference(
        uint TextureIndex,
        uint MinU,
        uint MinV,
        uint MaxU,
        uint MaxV,
        uint CellX,
        uint CellY,
        uint SlotIndex);

    private readonly record struct ChunkReference(
        int EntryIndex,
        uint DirectoryOffset,
        uint Type,
        uint Offset,
        uint Length);

    private sealed class AnmcChunkTruncatedException : Exception
    {
    }
}
