using System.Buffers.Binary;

namespace ArcProbe.Vfs.Archives;

public sealed class Arc0VfsReader : IArchiveDirectory
{
    private const int HeaderLength = 72;
    private readonly IArchiveDirectory _directory;

    public Arc0VfsReader(ReadOnlyMemory<byte> archive)
    {
        _directory = SyntheticArchiveDirectory.Parse("ARC0", archive.Span);
    }

    private Arc0VfsReader(IArchiveDirectory directory)
    {
        _directory = directory;
    }

    public IReadOnlyList<string> VirtualPaths => _directory.VirtualPaths;

    public bool IsRealFormat => _directory is Level5Arc0Directory;

    public Task<Stream> OpenReadAsync(
        string virtualPath,
        CancellationToken cancellationToken)
    {
        return _directory.OpenReadAsync(virtualPath, cancellationToken);
    }

    public static async Task<Arc0VfsReader> OpenAsync(
        string archivePath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        cancellationToken.ThrowIfCancellationRequested();
        var prefix = new byte[HeaderLength];
        var prefixLength = 0;
        long archiveLength;
        await using (var stream = new FileStream(
                         archivePath,
                         FileMode.Open,
                         FileAccess.Read,
                         FileShare.ReadWrite,
                         bufferSize: 4096,
                         FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            archiveLength = stream.Length;
            while (prefixLength < prefix.Length)
            {
                var read = await stream.ReadAsync(
                    prefix.AsMemory(prefixLength),
                    cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                prefixLength = checked(prefixLength + read);
            }
        }

        if (prefixLength < HeaderLength)
        {
            var versionIsSynthetic = prefixLength >= 6 &&
                BinaryPrimitives.ReadUInt16LittleEndian(prefix.AsSpan(4, 2)) == 1;
            if (!versionIsSynthetic && prefixLength >= 6)
            {
                var directory = await Level5Arc0Directory.OpenAsync(archivePath, cancellationToken)
                    .ConfigureAwait(false);
                return new Arc0VfsReader(directory);
            }

            var shortArchive = await ReadAllBytesAsync(archivePath, cancellationToken).ConfigureAwait(false);
            return new Arc0VfsReader(shortArchive);
        }

        try
        {
            Level5Arc0Directory.ValidateHeader(prefix, archiveLength);
        }
        catch (ArchiveFormatException headerException)
        {
            var versionIsSynthetic = prefix.AsSpan(0, 4).SequenceEqual("ARC0"u8) &&
                BinaryPrimitives.ReadUInt16LittleEndian(prefix.AsSpan(4, 2)) == 1;
            if (!versionIsSynthetic)
            {
                throw;
            }

            try
            {
                await SyntheticArchiveDirectory.ValidateFileAsync(
                    "ARC0",
                    archivePath,
                    archiveLength,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (ArchiveFormatException)
            {
                throw headerException;
            }

            var archive = await ReadAllBytesAsync(archivePath, cancellationToken).ConfigureAwait(false);
            return new Arc0VfsReader(archive);
        }

        var realDirectory = await Level5Arc0Directory.OpenAsync(archivePath, cancellationToken)
            .ConfigureAwait(false);
        return new Arc0VfsReader(realDirectory);
    }

    private static async Task<byte[]> ReadAllBytesAsync(
        string archivePath,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            archivePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var copy = new MemoryStream(
            stream.CanSeek && stream.Length <= int.MaxValue
                ? checked((int)stream.Length)
                : 0);
        await stream.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
        return copy.ToArray();
    }
}
