using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Vfs.ReadOnly;

namespace ArcProbe.Application.UseCases;

internal static class StaticCodeImageResolver
{
    public const string CodeVirtualPath = "code.bin";

    public static async Task<IReadOnlyVfs> ResolveAsync(
        IReadOnlyVfs baseVfs,
        string profileCodePath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(baseVfs);
        ArgumentException.ThrowIfNullOrWhiteSpace(profileCodePath);

        if (await ContainsCodeAsync(baseVfs, cancellationToken).ConfigureAwait(false))
        {
            return baseVfs;
        }

        var fileVfs = new FileReadOnlyVfs(profileCodePath, CodeVirtualPath);
        if (await ContainsCodeAsync(fileVfs, cancellationToken).ConfigureAwait(false))
        {
            return fileVfs;
        }

        var failure = new FileNotFoundException(
            $"Neither the base VFS nor the profile code file '{profileCodePath}' provides '{CodeVirtualPath}'.",
            CodeVirtualPath);
        throw new ApplicationOperationException(
            new Diagnostic(
                UseCaseDiagnostics.EnvironmentErrorCode,
                DiagnosticSeverity.Error,
                CodeVirtualPath,
                "A code image in the base VFS or at paths.vanillaCodeBinPath",
                failure.Message,
                "Provide code.bin in the base archive or configure paths.vanillaCodeBinPath to an existing code image."),
            failure);
    }

    private static async Task<bool> ContainsCodeAsync(
        IReadOnlyVfs vfs,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await vfs.OpenReadAsync(
                CodeVirtualPath,
                cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }
}
