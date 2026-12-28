using System.Buffers.Binary;
using System.Text;

namespace ArcProbe.Tests.Synthetic.Archives;

public sealed class Level5Arc0ArchiveBuilder
{
    private static readonly Encoding Cp932 = CreateCp932();
    private readonly List<FileSpec> _files = [];
    private int[] _methods = [3, 0, 3, 1];
    private Func<byte[], byte[]>?[] _transforms = new Func<byte[], byte[]>?[4];
    private bool _unsortedDirectoryHashes;
    private bool _overlapPayloads;
    private bool _trailingDirectorySeparators;

    public Level5Arc0ArchiveBuilder AddFile(
        string directoryPath,
        string fileName,
        ReadOnlySpan<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(directoryPath);
        ArgumentNullException.ThrowIfNull(fileName);
        _files.Add(new FileSpec(directoryPath, fileName, payload.ToArray()));
        return this;
    }

    public Level5Arc0ArchiveBuilder WithMethods(params int[] methods)
    {
        if (methods.Length != 4)
        {
            throw new ArgumentException("Four table compression methods are required.", nameof(methods));
        }

        _methods = methods.ToArray();
        return this;
    }

    public Level5Arc0ArchiveBuilder WithUnsortedDirectoryHashes()
    {
        _unsortedDirectoryHashes = true;
        return this;
    }

    public Level5Arc0ArchiveBuilder WithOverlappingPayloads()
    {
        _overlapPayloads = true;
        return this;
    }

    public Level5Arc0ArchiveBuilder WithTrailingDirectorySeparators()
    {
        _trailingDirectorySeparators = true;
        return this;
    }

    public Level5Arc0ArchiveBuilder WithDirectoryTableTransform(Func<byte[], byte[]> transform)
    {
        _transforms[0] = transform;
        return this;
    }

    public Level5Arc0ArchiveBuilder WithDirectoryHashTableTransform(Func<byte[], byte[]> transform)
    {
        _transforms[1] = transform;
        return this;
    }

    public Level5Arc0ArchiveBuilder WithFileTableTransform(Func<byte[], byte[]> transform)
    {
        _transforms[2] = transform;
        return this;
    }

    public Level5Arc0ArchiveBuilder WithNameTableTransform(Func<byte[], byte[]> transform)
    {
        _transforms[3] = transform;
        return this;
    }

    public byte[] Build()
    {
        var directories = CreateDirectories();
        var nameTable = BuildNameTableAndRows(directories, out var directoryRows, out var fileRows);
        var directoryHashes = new byte[checked((directories.Count - 1) * sizeof(uint))];
        var hashPosition = 0;
        foreach (var directory in directories.Where(directory => !directory.IsRoot))
        {
            BinaryPrimitives.WriteUInt32LittleEndian(
                directoryHashes.AsSpan(hashPosition, sizeof(uint)),
                directory.Hash);
            hashPosition += sizeof(uint);
        }

        if (_unsortedDirectoryHashes)
        {
            for (var left = 0; left < directoryHashes.Length / 2; left += sizeof(uint))
            {
                var right = directoryHashes.Length - sizeof(uint) - left;
                for (var byteIndex = 0; byteIndex < sizeof(uint); byteIndex++)
                {
                    (directoryHashes[left + byteIndex], directoryHashes[right + byteIndex]) =
                        (directoryHashes[right + byteIndex], directoryHashes[left + byteIndex]);
                }
            }
        }

        var payload = BuildPayloadRows(directories, out var payloadOffsets, out var payloadBytes);
        WritePayloadRows(fileRows, payload, payloadOffsets);

        var tables = new[]
        {
            Transform(0, directoryRows),
            Transform(1, directoryHashes),
            Transform(2, fileRows),
            Transform(3, nameTable),
        };
        var encoded = new byte[4][];
        for (var index = 0; index < tables.Length; index++)
        {
            encoded[index] = AlignToFour(Encode(_methods[index], tables[index]));
        }

        var offsets = new int[5];
        offsets[0] = 72;
        for (var index = 0; index < encoded.Length; index++)
        {
            offsets[index + 1] = checked(offsets[index] + encoded[index].Length);
        }

        var archive = new byte[checked(offsets[4] + payloadBytes.Length)];
        WriteHeader(
            archive.AsSpan(0, 72),
            offsets,
            directories.Count,
            directories.Count - 1,
            payload.Count,
            tables.Sum(table => table.Length) + 35);
        for (var index = 0; index < encoded.Length; index++)
        {
            encoded[index].CopyTo(archive, offsets[index]);
        }

        payloadBytes.CopyTo(archive, offsets[4]);
        return archive;
    }

    private List<DirectoryBuild> CreateDirectories()
    {
        var names = _files
            .Select(file => file.DirectoryPath)
            .Where(path => path.Length != 0)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Prepend(string.Empty)
            .ToArray();
        return names.Select(name =>
        {
            var storageName = _trailingDirectorySeparators && name.Length != 0
                ? string.Concat(name, "/")
                : name;
            var bytes = Cp932.GetBytes(storageName);
            return new DirectoryBuild(
                name,
                bytes,
                name.Length == 0 ? uint.MaxValue : ComputeCrc32(bytes),
                _files.Where(file => file.DirectoryPath == name).ToList());
        }).ToList();
    }

    private byte[] BuildNameTableAndRows(
        List<DirectoryBuild> directories,
        out byte[] directoryRows,
        out byte[] fileRows)
    {
        using var names = new MemoryStream();
        foreach (var directory in directories)
        {
            directory.NameOffset = checked((uint)names.Length);
            names.Write(directory.NameBytes);
            names.WriteByte(0);
        }

        var orderedDirectories = directories
            .OrderBy(directory => directory.IsRoot ? 0 : 1)
            .ThenBy(directory => directory.Name, StringComparer.Ordinal)
            .ToArray();
        var allFiles = new List<FileBuild>();
        foreach (var directory in orderedDirectories)
        {
            directory.FirstFile = checked((ushort)allFiles.Count);
            directory.FileNameBase = checked((uint)names.Length);
            var orderedFiles = directory.Files
                .Select(file => new FileBuild(
                    file,
                    ComputeCrc32(Cp932.GetBytes(file.FileName))))
                .OrderBy(file => file.Hash)
                .ThenBy(file => file.Spec.FileName, StringComparer.Ordinal)
                .ToArray();
            directory.FileCount = checked((short)orderedFiles.Length);
            foreach (var file in orderedFiles)
            {
                file.NameOffset = checked((uint)(names.Length - directory.FileNameBase));
                names.Write(Cp932.GetBytes(file.Spec.FileName));
                names.WriteByte(0);
                allFiles.Add(file);
            }
        }

        directoryRows = new byte[checked(directories.Count * 20)];
        var row = 0;
        foreach (var directory in directories.OrderBy(directory => directory.Hash))
        {
            var destination = directoryRows.AsSpan(row * 20, 20);
            BinaryPrimitives.WriteUInt32LittleEndian(destination, directory.Hash);
            BinaryPrimitives.WriteUInt32LittleEndian(destination[4..], 0);
            BinaryPrimitives.WriteUInt16LittleEndian(destination[8..], directory.FirstFile);
            BinaryPrimitives.WriteInt16LittleEndian(destination[10..], directory.FileCount);
            BinaryPrimitives.WriteUInt32LittleEndian(destination[12..], directory.FileNameBase);
            BinaryPrimitives.WriteUInt32LittleEndian(destination[16..], directory.NameOffset);
            row++;
        }

        fileRows = new byte[checked(allFiles.Count * 16)];
        for (var index = 0; index < allFiles.Count; index++)
        {
            var destination = fileRows.AsSpan(index * 16, 16);
            BinaryPrimitives.WriteUInt32LittleEndian(destination, allFiles[index].Hash);
            BinaryPrimitives.WriteUInt32LittleEndian(destination[4..], allFiles[index].NameOffset);
        }

        return names.ToArray();
    }

    private List<FileBuild> BuildPayloadRows(
        List<DirectoryBuild> directories,
        out uint[] payloadOffsets,
        out byte[] payloadBytes)
    {
        var files = directories
            .OrderBy(directory => directory.IsRoot ? 0 : 1)
            .ThenBy(directory => directory.Name, StringComparer.Ordinal)
            .SelectMany(directory => directory.Files
                .Select(file => new FileBuild(file, ComputeCrc32(Cp932.GetBytes(file.FileName))))
                .OrderBy(file => file.Hash)
                .ThenBy(file => file.Spec.FileName, StringComparer.Ordinal))
            .ToList();
        payloadOffsets = new uint[files.Count];
        if (_overlapPayloads)
        {
            var maximumLength = files.Count == 0 ? 0 : files.Max(file => file.Spec.Payload.Length);
            payloadBytes = new byte[maximumLength];
            return files;
        }

        using var payload = new MemoryStream();
        for (var index = 0; index < files.Count; index++)
        {
            payloadOffsets[index] = checked((uint)payload.Length);
            payload.Write(files[index].Spec.Payload);
        }

        payloadBytes = payload.ToArray();
        return files;
    }

    private static void WritePayloadRows(
        byte[] fileRows,
        IReadOnlyList<FileBuild> files,
        uint[] payloadOffsets)
    {
        for (var index = 0; index < files.Count; index++)
        {
            var destination = fileRows.AsSpan(index * 16, 16);
            BinaryPrimitives.WriteUInt32LittleEndian(destination[8..], payloadOffsets[index]);
            BinaryPrimitives.WriteUInt32LittleEndian(
                destination[12..],
                checked((uint)files[index].Spec.Payload.Length));
        }
    }

    private byte[] Transform(int index, byte[] table)
    {
        return _transforms[index]?.Invoke(table) ?? table;
    }

    private static byte[] Encode(int method, ReadOnlySpan<byte> content)
    {
        return method switch
        {
            0 => Level5ArchiveFixtureBuilder.CreateNone(content),
            1 => Level5ArchiveFixtureBuilder.CreateLz10(content),
            2 => Level5ArchiveFixtureBuilder.CreateHuffman4(content),
            3 => Level5ArchiveFixtureBuilder.CreateHuffman8(content),
            4 => Level5ArchiveFixtureBuilder.CreateRle(content),
            _ => throw new ArgumentOutOfRangeException(nameof(method)),
        };
    }

    private static byte[] AlignToFour(byte[] stream)
    {
        var alignedLength = checked((stream.Length + 3) & ~3);
        if (alignedLength == stream.Length)
        {
            return stream;
        }

        Array.Resize(ref stream, alignedLength);
        return stream;
    }

    private static void WriteHeader(
        Span<byte> header,
        IReadOnlyList<int> offsets,
        int directoryCount,
        int directoryHashCount,
        int fileCount,
        int tableBufferSize)
    {
        "ARC0"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], checked((uint)offsets[0]));
        BinaryPrimitives.WriteUInt32LittleEndian(header[8..], checked((uint)offsets[1]));
        BinaryPrimitives.WriteUInt32LittleEndian(header[12..], checked((uint)offsets[2]));
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..], checked((uint)offsets[3]));
        BinaryPrimitives.WriteUInt32LittleEndian(header[20..], checked((uint)offsets[4]));
        BinaryPrimitives.WriteUInt16LittleEndian(header[24..], checked((ushort)directoryCount));
        BinaryPrimitives.WriteUInt16LittleEndian(header[26..], checked((ushort)directoryHashCount));
        BinaryPrimitives.WriteUInt32LittleEndian(header[28..], checked((uint)fileCount));
        BinaryPrimitives.WriteUInt32LittleEndian(header[32..], checked((uint)tableBufferSize));
        BinaryPrimitives.WriteUInt32LittleEndian(header[56..], checked((uint)directoryCount));
        BinaryPrimitives.WriteUInt32LittleEndian(header[60..], checked((uint)fileCount));
    }

    private static Encoding CreateCp932()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(932);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) == 0 ? crc >> 1 : (crc >> 1) ^ 0xEDB88320u;
            }
        }

        return ~crc;
    }

    private sealed record FileSpec(string DirectoryPath, string FileName, byte[] Payload);

    private sealed class DirectoryBuild(
        string name,
        byte[] nameBytes,
        uint hash,
        List<FileSpec> files)
    {
        public string Name { get; } = name;
        public byte[] NameBytes { get; } = nameBytes;
        public uint Hash { get; } = hash;
        public List<FileSpec> Files { get; } = files;
        public bool IsRoot => Name.Length == 0;
        public uint NameOffset { get; set; }
        public uint FileNameBase { get; set; }
        public ushort FirstFile { get; set; }
        public short FileCount { get; set; }
    }

    private sealed class FileBuild(FileSpec spec, uint hash)
    {
        public FileSpec Spec { get; } = spec;
        public uint Hash { get; } = hash;
        public uint NameOffset { get; set; }
    }
}
