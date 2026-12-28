using System.Buffers.Binary;

namespace ArcProbe.Vfs.Archives;

public sealed class XpckVfsReader : IArchiveDirectory
{
    private const int RealHeaderLength = 20;
    private readonly IArchiveDirectory _directory;

    public XpckVfsReader(ReadOnlyMemory<byte> archive)
    {
        _directory = SyntheticArchiveDirectory.Parse("XPCK", archive.Span);
    }

    private XpckVfsReader(IArchiveDirectory directory)
    {
        _directory = directory;
    }

    public IReadOnlyList<string> VirtualPaths => _directory.VirtualPaths;

    public bool IsRealFormat => _directory is Level5XpckDirectory;

    public Task<Stream> OpenReadAsync(
        string virtualPath,
        CancellationToken cancellationToken)
    {
        return _directory.OpenReadAsync(virtualPath, cancellationToken);
    }

    public Task<XpckMemberVerification> VerifyMemberAsync(
        string virtualPath,
        CancellationToken cancellationToken)
    {
        return RealDirectory.VerifyMemberAsync(virtualPath, cancellationToken);
    }

    public Task<IReadOnlyList<XpckMemberVerification>> VerifyAllMembersAsync(
        CancellationToken cancellationToken)
    {
        return RealDirectory.VerifyAllMembersAsync(cancellationToken);
    }

    public Task<byte[]> DecodeLevel5MemberAsync(
        string virtualPath,
        int maximumOutputBytes,
        CancellationToken cancellationToken)
    {
        return RealDirectory.DecodeLevel5MemberAsync(
            virtualPath,
            maximumOutputBytes,
            cancellationToken);
    }

    public static async Task<XpckVfsReader> OpenAsync(
        string archivePath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        cancellationToken.ThrowIfCancellationRequested();
        var prefix = new byte[RealHeaderLength];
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

        if (prefixLength >= 4 && prefix.AsSpan(0, 4).SequenceEqual("XFSP"u8))
        {
            return await OpenRealAsync(archivePath, cancellationToken).ConfigureAwait(false);
        }

        if (prefixLength < 4 || !prefix.AsSpan(0, 4).SequenceEqual("XPCK"u8))
        {
            throw new ArchiveFormatException(
                "XPCK Level-5 archive",
                "header@0x0",
                "The archive signature is neither XPCK nor XFSP.");
        }

        // A one-member real XPCK also has 0x0001 at +4, the synthetic version field.
        // Select synthetic only after its complete directory has validated. Every other
        // header shape, including malformed real input, goes through the bounded real reader.
        if (prefixLength >= 10 && BinaryPrimitives.ReadUInt16LittleEndian(prefix.AsSpan(4, 2)) == 1)
        {
            var syntheticIsValid = false;
            try
            {
                await SyntheticArchiveDirectory.ValidateFileAsync(
                    "XPCK",
                    archivePath,
                    archiveLength,
                    cancellationToken).ConfigureAwait(false);
                syntheticIsValid = true;
            }
            catch (ArchiveFormatException)
            {
                // The real reader supplies the stable failure for a malformed or real-shaped file.
            }

            if (syntheticIsValid)
            {
                var archive = await ReadAllBytesAsync(archivePath, cancellationToken)
                    .ConfigureAwait(false);
                return new XpckVfsReader(archive);
            }
        }

        return await OpenRealAsync(archivePath, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<XpckVfsReader> OpenRealAsync(
        string archivePath,
        CancellationToken cancellationToken)
    {
        var directory = await Level5XpckDirectory.OpenAsync(archivePath, cancellationToken)
            .ConfigureAwait(false);
        return new XpckVfsReader(directory);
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

    private Level5XpckDirectory RealDirectory =>
        _directory as Level5XpckDirectory ??
        throw new InvalidOperationException("Member verification requires a path-based real XPCK reader.");
}
