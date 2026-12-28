using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Workspace;

namespace ArcProbe.Application.UseCases;

public sealed class AnalyzeStaticFunctionUseCase
{
    public const string CodeVirtualPath = "code.bin";
    private const uint CodeSegmentVirtualAddress = 0x00100000;
    private const string Operation = "static function analysis";

    private readonly IWorkspaceLoader _workspaceLoader;
    private readonly Func<ExternalToolPaths, IStaticAnalyzer> _analyzerFactory;
    private readonly Func<string, CancellationToken, Task<byte[]>> _ipsReader;

    public AnalyzeStaticFunctionUseCase(
        IWorkspaceLoader workspaceLoader,
        Func<ExternalToolPaths, IStaticAnalyzer> analyzerFactory,
        Func<string, CancellationToken, Task<byte[]>>? ipsReader = null)
    {
        ArgumentNullException.ThrowIfNull(workspaceLoader);
        ArgumentNullException.ThrowIfNull(analyzerFactory);

        _workspaceLoader = workspaceLoader;
        _analyzerFactory = analyzerFactory;
        _ipsReader = ipsReader ?? ReadIpsFileAsync;
    }

    public async Task<StaticAnalysisResult> ExecuteAsync(
        string profilePath,
        IReadOnlyVfs baseVfs,
        Address3DS virtualAddress,
        bool includeDecompilation,
        IEnumerable<uint> immediateSearchValues,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profilePath);
        ArgumentNullException.ThrowIfNull(baseVfs);
        ArgumentNullException.ThrowIfNull(immediateSearchValues);

        try
        {
            var workspace = await _workspaceLoader.LoadAsync(profilePath, cancellationToken);
            return await ExecuteCoreAsync(
                workspace,
                baseVfs,
                virtualAddress,
                includeDecompilation,
                immediateSearchValues,
                cancellationToken);
        }
        catch (ApplicationOperationException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new ApplicationOperationException(
                UseCaseDiagnostics.Map(exception, Operation),
                exception);
        }
    }

    public async Task<StaticAnalysisResult> ExecuteAsync(
        WorkspaceContext workspace,
        IReadOnlyVfs baseVfs,
        Address3DS virtualAddress,
        bool includeDecompilation,
        IEnumerable<uint> immediateSearchValues,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(baseVfs);
        ArgumentNullException.ThrowIfNull(immediateSearchValues);

        try
        {
            return await ExecuteCoreAsync(
                workspace,
                baseVfs,
                virtualAddress,
                includeDecompilation,
                immediateSearchValues,
                cancellationToken);
        }
        catch (ApplicationOperationException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new ApplicationOperationException(
                UseCaseDiagnostics.Map(exception, Operation),
                exception);
        }
    }

    private async Task<StaticAnalysisResult> ExecuteCoreAsync(
        WorkspaceContext workspace,
        IReadOnlyVfs baseVfs,
        Address3DS virtualAddress,
        bool includeDecompilation,
        IEnumerable<uint> immediateSearchValues,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var codeVfs = await StaticCodeImageResolver.ResolveAsync(
            baseVfs,
            workspace.Profile.Paths.VanillaCodeBinPath,
            cancellationToken);
        var overlay = await WorkspaceIpsOverlay.CreateAsync(
            codeVfs,
            workspace.Profile.Paths.ModCodeIpsPath,
            _ipsReader,
            cancellationToken);
        var codeLength = overlay.OriginalCodeBytes.Length > 0
            ? overlay.OriginalCodeBytes.Length
            : await ReadCodeLengthAsync(overlay.Vfs, cancellationToken);
        var analyzer = _analyzerFactory(workspace.Profile.ExternalTools)
            ?? throw new InvalidOperationException("The static analyzer factory returned null.");
        var request = new StaticFunctionRequest(
            virtualAddress,
            overlay.Vfs,
            includeDecompilation,
            immediateSearchValues,
            [
                new StaticMemorySegment(
                    0,
                    Address3DS.FromUInt32(CodeSegmentVirtualAddress),
                    codeLength),
            ]);
        return await analyzer.AnalyzeAsync(request, cancellationToken);
    }

    private static Task<byte[]> ReadIpsFileAsync(string path, CancellationToken cancellationToken) =>
        File.ReadAllBytesAsync(path, cancellationToken);

    private static async Task<int> ReadCodeLengthAsync(
        IReadOnlyVfs vfs,
        CancellationToken cancellationToken)
    {
        await using var stream = await vfs.OpenReadAsync(CodeVirtualPath, cancellationToken);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        return checked((int)buffer.Length);
    }
}
