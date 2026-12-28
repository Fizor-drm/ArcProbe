using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Contracts;
using ArcProbe.Vfs.Ips;
using ArcProbe.Vfs.ReadOnly;

namespace ArcProbe.Application.UseCases;

internal sealed record WorkspaceOverlayResult(
    IReadOnlyVfs Vfs,
    byte[] OriginalCodeBytes);

internal static class WorkspaceIpsOverlay
{
    public const string CodeVirtualPath = "code.bin";

    public static async Task<WorkspaceOverlayResult> CreateAsync(
        IReadOnlyVfs baseVfs,
        string? ipsPath,
        Func<string, CancellationToken, Task<byte[]>> ipsReader,
        CancellationToken cancellationToken,
        IReadOnlyVfs? codeImageSourceVfs = null)
    {
        ArgumentNullException.ThrowIfNull(baseVfs);
        ArgumentNullException.ThrowIfNull(ipsReader);

        if (ipsPath is null)
        {
            return new WorkspaceOverlayResult(
                new OverlayReadOnlyVfs(
                    baseVfs,
                    new Dictionary<string, byte[]>(StringComparer.Ordinal)),
                []);
        }

        var originalBytes = await ReadAllBytesAsync(
            codeImageSourceVfs ?? baseVfs,
            cancellationToken);
        if (originalBytes.Length == 0)
        {
            throw new InvalidDataException("IPS-FORMAT: The code image must not be empty when applying a patch.");
        }

        var patchBytes = await ipsReader(ipsPath, cancellationToken);
        var records = IpsParser.Parse(patchBytes);
        var memoryMap = new IpsMemoryMap(
            [new MemorySegment(0, Address3DS.FromUInt32(0), originalBytes)],
            records);
        if (memoryMap.Diagnostics.Count > 0)
        {
            var diagnostic = memoryMap.Diagnostics[0];
            throw new ApplicationOperationException(
                diagnostic,
                new InvalidDataException($"{diagnostic.Code}: {diagnostic.Actual}"));
        }

        var patchedBytes = memoryMap.ReadBytes(Address3DS.FromUInt32(0), originalBytes.Length);
        return new WorkspaceOverlayResult(
            new OverlayReadOnlyVfs(
                baseVfs,
                new Dictionary<string, byte[]>(StringComparer.Ordinal)
                {
                    [CodeVirtualPath] = patchedBytes,
                }),
            originalBytes);
    }

    private static async Task<byte[]> ReadAllBytesAsync(
        IReadOnlyVfs vfs,
        CancellationToken cancellationToken)
    {
        await using var stream = await vfs.OpenReadAsync(CodeVirtualPath, cancellationToken);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        return buffer.ToArray();
    }
}
