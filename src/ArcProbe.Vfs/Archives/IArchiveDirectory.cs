using System.Buffers.Binary;
using System.Text;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Vfs.Archives;

public interface IArchiveDirectory : IReadOnlyVfs
{
    IReadOnlyList<string> VirtualPaths { get; }
}

public sealed class ArchiveFormatException : Exception
{
    public const string DiagnosticCode = "L5-ARCHIVE-001";

    private readonly string _expectedFormat;
    private readonly string _actual;
    private readonly string _location;

    public ArchiveFormatException(
        string expectedFormat,
        string location,
        string actual,
        Exception? innerException = null)
        : base($"{DiagnosticCode}: {actual}", innerException)
    {
        if (string.IsNullOrWhiteSpace(expectedFormat))
        {
            throw new ArgumentException("An expected archive format is required.", nameof(expectedFormat));
        }

        if (string.IsNullOrWhiteSpace(location))
        {
            throw new ArgumentException("An archive location is required.", nameof(location));
        }

        if (string.IsNullOrWhiteSpace(actual))
        {
            throw new ArgumentException("An actual archive value is required.", nameof(actual));
        }

        _expectedFormat = expectedFormat;
        _location = location;
        _actual = actual;
    }

    public string Code => DiagnosticCode;

    public Diagnostic ToDiagnostic()
    {
        return new Diagnostic(
            DiagnosticCode,
            DiagnosticSeverity.Error,
            _location,
            _expectedFormat,
            _actual,
            "Use a supported, well-formed synthetic archive or regenerate the input archive.");
    }
}

internal sealed class SyntheticArchiveDirectory : IArchiveDirectory
{
    private const ushort SupportedVersion = 1;
    private const int FixedHeaderLength = 10;

    private readonly byte[] _archive;
    private readonly IReadOnlyDictionary<string, Entry> _entries;
    private readonly IReadOnlyList<string> _virtualPaths;

    private SyntheticArchiveDirectory(
        byte[] archive,
        IReadOnlyDictionary<string, Entry> entries,
        IReadOnlyList<string> virtualPaths)
    {
        _archive = archive;
        _entries = entries;
        _virtualPaths = virtualPaths;
    }

    public IReadOnlyList<string> VirtualPaths => _virtualPaths;

    public static SyntheticArchiveDirectory Parse(string expectedMagic, ReadOnlySpan<byte> input)
    {
        var archive = input.ToArray();
        var location = $"archive://{expectedMagic.ToLowerInvariant()}";
        if (archive.Length < 4 || !archive.AsSpan(0, 4).SequenceEqual(Encoding.ASCII.GetBytes(expectedMagic)))
        {
            throw Invalid(expectedMagic, location, "The archive header magic does not match the requested reader.");
        }

        if (archive.Length < FixedHeaderLength)
        {
            throw Invalid(expectedMagic, location, "The archive header is truncated.");
        }

        var version = BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(4, 2));
        if (version != SupportedVersion)
        {
            throw Invalid(
                expectedMagic,
                location,
                $"Archive version {version} is unsupported; version {SupportedVersion} is required.");
        }

        var entryCount = BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(6, 4));
        var remaining = (ulong)(archive.Length - FixedHeaderLength);
        if (entryCount > int.MaxValue || (ulong)entryCount * 11 > remaining)
        {
            throw Invalid(expectedMagic, location, "The archive directory entry count exceeds the available bytes.");
        }

        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        var position = FixedHeaderLength;
        for (var index = 0u; index < entryCount; index++)
        {
            if (archive.Length - position < 2)
            {
                throw Invalid(expectedMagic, location, "An archive directory entry is missing its path length.");
            }

            var pathLength = BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(position, 2));
            position += 2;
            if (pathLength == 0 || archive.Length - position < pathLength + 8)
            {
                throw Invalid(expectedMagic, location, "An archive directory entry has an invalid path or is truncated.");
            }

            string path;
            try
            {
                path = new UTF8Encoding(
                    encoderShouldEmitUTF8Identifier: false,
                    throwOnInvalidBytes: true).GetString(archive, position, pathLength);
            }
            catch (DecoderFallbackException exception)
            {
                throw new ArchiveFormatException(
                    expectedMagic,
                    location,
                    "An archive directory path is not valid UTF-8.",
                    exception);
            }

            position += pathLength;
            ValidateVirtualPath(path, expectedMagic, location);
            var dataOffset = BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(position, 4));
            var dataLength = BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(position + 4, 4));
            position += 8;
            if (!entries.TryAdd(path, new Entry(dataOffset, dataLength)))
            {
                throw Invalid(expectedMagic, location, $"The archive contains duplicate path '{path}'.");
            }
        }

        var directoryEnd = (ulong)position;
        foreach (var (path, entry) in entries)
        {
            var dataEnd = (ulong)entry.Offset + entry.Length;
            if (entry.Offset < directoryEnd || dataEnd > (ulong)archive.Length)
            {
                throw Invalid(
                    expectedMagic,
                    location,
                    $"The data range for archive path '{path}' is outside the archive payload area.");
            }
        }

        var paths = entries.Keys.Order(StringComparer.Ordinal).ToArray();
        return new SyntheticArchiveDirectory(
            archive,
            entries,
            Array.AsReadOnly(paths));
    }

    public Task<Stream> OpenReadAsync(
        string virtualPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            throw new ArgumentException("A virtual path is required.", nameof(virtualPath));
        }

        if (!_entries.TryGetValue(virtualPath, out var entry))
        {
            throw new FileNotFoundException(
                $"The archive path '{virtualPath}' was not found.",
                virtualPath);
        }

        Stream stream = new MemoryStream(
            _archive,
            checked((int)entry.Offset),
            checked((int)entry.Length),
            writable: false,
            publiclyVisible: false);
        return Task.FromResult(stream);
    }

    private static void ValidateVirtualPath(string path, string expectedMagic, string location)
    {
        if (path.Length == 0 ||
            path[0] == '/' ||
            path[^1] == '/' ||
            path.Contains('\\', StringComparison.Ordinal) ||
            IsDriveQualified(path))
        {
            throw Invalid(expectedMagic, location, $"Archive path '{path}' is not a normalized relative path.");
        }

        foreach (var segment in path.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                throw Invalid(expectedMagic, location, $"Archive path '{path}' is not a normalized relative path.");
            }
        }
    }

    private static bool IsDriveQualified(string path)
    {
        return path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':';
    }

    private static ArchiveFormatException Invalid(string expectedMagic, string location, string actual)
    {
        return new ArchiveFormatException(expectedMagic, location, actual);
    }

    private readonly record struct Entry(uint Offset, uint Length);
}
