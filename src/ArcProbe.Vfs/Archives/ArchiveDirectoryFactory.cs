using System.Buffers;
using System.Buffers.Binary;
using ArcProbe.Domain.Contracts;

namespace ArcProbe.Vfs.Archives;

public static class ArchiveDirectoryFactory
{
    private const int SpoolBufferSize = 64 * 1024;
    private const long MaximumContainerSpoolBytes = 512L * 1024 * 1024;
    private const int MaximumDecodedMemberBytes = 64 * 1024 * 1024;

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

    public static async Task<bool> VerifyXpckContainerIfPresentAsync(
        IReadOnlyVfs vfs,
        string virtualPath,
        Func<ReadOnlyMemory<byte>, bool> isCompleteRealCfg,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(vfs);
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        ArgumentNullException.ThrowIfNull(isCompleteRealCfg);
        cancellationToken.ThrowIfCancellationRequested();
        var prefix = new byte[4];
        await using (var source = await vfs.OpenReadAsync(virtualPath, cancellationToken)
                         .ConfigureAwait(false))
        {
            var prefixLength = await source.ReadAtLeastAsync(
                prefix,
                prefix.Length,
                throwOnEndOfStream: false,
                cancellationToken).ConfigureAwait(false);
            if (prefixLength < prefix.Length ||
                (!prefix.AsSpan().SequenceEqual("XPCK"u8) &&
                 !prefix.AsSpan().SequenceEqual("XFSP"u8)))
            {
                return false;
            }
        }

        var temporaryPath = Path.Combine(
            Path.GetTempPath(),
            string.Concat("arcprobe-xpck-container-", Guid.NewGuid().ToString("N"), ".bin"));
        try
        {
            await SpoolBoundedAsync(vfs, virtualPath, prefix, temporaryPath, cancellationToken)
                .ConfigureAwait(false);
            var reader = await XpckVfsReader.OpenAsync(temporaryPath, cancellationToken)
                .ConfigureAwait(false);
            if (!reader.IsRealFormat)
            {
                throw new ArchiveFormatException(
                    "XPCK/XFSP Level-5 container",
                    "container@0x0",
                    "A real archive payload used a synthetic XPCK layout instead of a complete real container header.");
            }

            var verifications = await reader.VerifyAllMembersAsync(cancellationToken)
                .ConfigureAwait(false);
            foreach (var verification in verifications)
            {
                await VerifyLevel5CandidateAsync(
                    reader,
                    verification,
                    isCompleteRealCfg,
                    cancellationToken)
                    .ConfigureAwait(false);
            }

            return true;
        }
        finally
        {
            File.Delete(temporaryPath);
        }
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

    private static async Task SpoolBoundedAsync(
        IReadOnlyVfs vfs,
        string virtualPath,
        ReadOnlyMemory<byte> prefix,
        string temporaryPath,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(SpoolBufferSize);
        try
        {
            await using var source = await vfs.OpenReadAsync(virtualPath, cancellationToken)
                .ConfigureAwait(false);
            var actualPrefix = new byte[prefix.Length];
            var prefixLength = await source.ReadAtLeastAsync(
                actualPrefix,
                actualPrefix.Length,
                throwOnEndOfStream: false,
                cancellationToken).ConfigureAwait(false);
            if (prefixLength != actualPrefix.Length ||
                !actualPrefix.AsSpan().SequenceEqual(prefix.Span))
            {
                throw new ArchiveFormatException(
                    "XPCK/XFSP Level-5 container",
                    "container@0x0",
                    "The archive payload changed while its container was being copied for validation.");
            }

            await using var target = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: SpoolBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await target.WriteAsync(actualPrefix, cancellationToken).ConfigureAwait(false);
            long totalBytes = actualPrefix.Length;
            while (true)
            {
                var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                if (read > MaximumContainerSpoolBytes - totalBytes)
                {
                    throw new ArchiveFormatException(
                        "XPCK/XFSP Level-5 container",
                        $"container@0x{totalBytes:X}",
                        $"The archive payload exceeds the {MaximumContainerSpoolBytes}-byte bounded validation limit.");
                }

                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                    .ConfigureAwait(false);
                totalBytes = checked(totalBytes + read);
            }

            await target.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task VerifyLevel5CandidateAsync(
        XpckVfsReader reader,
        XpckMemberVerification member,
        Func<ReadOnlyMemory<byte>, bool> isCompleteRealCfg,
        CancellationToken cancellationToken)
    {
        if (member.Length < sizeof(uint))
        {
            return;
        }

        var header = new byte[sizeof(uint)];
        await using (var stream = await reader.OpenReadAsync(member.VirtualPath, cancellationToken)
                         .ConfigureAwait(false))
        {
            var length = await stream.ReadAtLeastAsync(
                header,
                header.Length,
                throwOnEndOfStream: false,
                cancellationToken).ConfigureAwait(false);
            if (length != header.Length)
            {
                return;
            }
        }

        var word = BinaryPrimitives.ReadUInt32LittleEndian(header);
        var method = (int)(word & 0x7u);
        var declaredOutput = word >> 3;
        var isCandidate = method switch
        {
            0 => declaredOutput == (ulong)(member.Length - sizeof(uint)),
            >= 1 and <= 4 => declaredOutput is > 0 and <= MaximumDecodedMemberBytes,
            _ => false,
        };
        if (!isCandidate)
        {
            return;
        }

        var memberBytes = await ReadMemberBytesAsync(reader, member, cancellationToken)
            .ConfigureAwait(false);
        var cfgEvidence = Level5CfgLayoutEvidence.Inspect(memberBytes);
        if (isCompleteRealCfg(memberBytes))
        {
            return;
        }

        if (cfgEvidence != Level5CfgLayoutEvidenceKind.None &&
            member.VirtualPath.EndsWith(".cfg.bin", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArchiveFormatException(
                "Level-5 CfgBin member",
                $"member[{member.RowIndex}]@row+0x{member.RowOffset:X}/payload+0x{member.PayloadOffset:X}/cfg-layout",
                $"Member row {member.RowIndex} at table byte offset 0x{member.RowOffset:X} has real CFG header evidence but incomplete section or footer bounds.");
        }

        await reader.DecodeLevel5MemberAsync(
            member.VirtualPath,
            MaximumDecodedMemberBytes,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadMemberBytesAsync(
        XpckVfsReader reader,
        XpckMemberVerification member,
        CancellationToken cancellationToken)
    {
        var bytes = new byte[checked((int)member.Length)];
        await using var stream = await reader.OpenReadAsync(member.VirtualPath, cancellationToken)
            .ConfigureAwait(false);
        var bytesRead = 0;
        while (bytesRead < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(bytesRead), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                throw new ArchiveFormatException(
                    "XPCK Level-5 archive member",
                    $"member[{member.RowIndex}]@row+0x{member.RowOffset:X}/payload+0x{member.PayloadOffset:X}/read",
                    $"The bounded member ended after {bytesRead} of {bytes.Length} bytes.");
            }

            bytesRead = checked(bytesRead + read);
        }

        return bytes;
    }
}
