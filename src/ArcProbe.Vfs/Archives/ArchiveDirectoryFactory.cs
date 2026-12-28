namespace ArcProbe.Vfs.Archives;

public static class ArchiveDirectoryFactory
{
    public static bool IsArchiveHeader(ReadOnlySpan<byte> header)
    {
        return header.Length >= 4 &&
            (header[..4].SequenceEqual("ARC0"u8) ||
             header[..4].SequenceEqual("XPCK"u8) ||
             header[..4].SequenceEqual("XFSP"u8));
    }

    public static bool IsRealFormat(IArchiveDirectory archive)
    {
        ArgumentNullException.ThrowIfNull(archive);
        return archive is
            Arc0VfsReader { IsRealFormat: true } or
            XpckVfsReader { IsRealFormat: true };
    }

    public static async Task<IArchiveDirectory> OpenAsync(
        string archivePath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        cancellationToken.ThrowIfCancellationRequested();
        var magic = new byte[4];
        var magicLength = 0;
        await using (var stream = new FileStream(
                         archivePath,
                         FileMode.Open,
                         FileAccess.Read,
                         FileShare.ReadWrite,
                         bufferSize: 4096,
                         FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            while (magicLength < magic.Length)
            {
                var read = await stream.ReadAsync(
                    magic.AsMemory(magicLength),
                    cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                magicLength = checked(magicLength + read);
            }
        }

        if (magicLength == magic.Length && magic.AsSpan().SequenceEqual("XPCK"u8))
        {
            return await XpckVfsReader.OpenAsync(archivePath, cancellationToken).ConfigureAwait(false);
        }

        if (magicLength == magic.Length && magic.AsSpan().SequenceEqual("XFSP"u8))
        {
            return await XpckVfsReader.OpenAsync(archivePath, cancellationToken).ConfigureAwait(false);
        }

        if (magicLength == magic.Length && magic.AsSpan().SequenceEqual("ARC0"u8))
        {
            return await Arc0VfsReader.OpenAsync(archivePath, cancellationToken).ConfigureAwait(false);
        }

        var archiveBytes = await ReadAllBytesAsync(archivePath, cancellationToken).ConfigureAwait(false);
        return new Arc0VfsReader(archiveBytes);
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
