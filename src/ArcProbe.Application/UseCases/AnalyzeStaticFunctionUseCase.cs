using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Workspace;
using ArcProbe.Vfs.Ips;
using ArcProbe.Vfs.ReadOnly;

namespace ArcProbe.Application.UseCases;

public sealed class AnalyzeStaticFunctionUseCase
{
    public const string CodeVirtualPath = "code.bin";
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
        var overlay = await CreateOverlayAsync(workspace, baseVfs, cancellationToken);
        var analyzer = _analyzerFactory(workspace.Profile.ExternalTools)
            ?? throw new InvalidOperationException("The static analyzer factory returned null.");
        var request = new StaticFunctionRequest(
            virtualAddress,
            overlay,
            includeDecompilation,
            immediateSearchValues);
        return await analyzer.AnalyzeAsync(request, cancellationToken);
    }

    private async Task<IReadOnlyVfs> CreateOverlayAsync(
        WorkspaceContext workspace,
        IReadOnlyVfs baseVfs,
        CancellationToken cancellationToken)
    {
        var ipsPath = workspace.Profile.Paths.ModCodeIpsPath;
        if (ipsPath is null)
        {
            return new OverlayReadOnlyVfs(
                baseVfs,
                new Dictionary<string, byte[]>(StringComparer.Ordinal));
        }

        var patchBytes = await _ipsReader(ipsPath, cancellationToken);
        var records = IpsParser.Parse(patchBytes);
        var originalBytes = await ReadAllBytesAsync(baseVfs, CodeVirtualPath, cancellationToken);
        if (originalBytes.Length == 0)
        {
            throw new InvalidDataException("IPS-FORMAT: The code image must not be empty when applying a patch.");
        }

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
        return new OverlayReadOnlyVfs(
            baseVfs,
            new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                [CodeVirtualPath] = patchedBytes,
            });
    }

    private static async Task<byte[]> ReadAllBytesAsync(
        IReadOnlyVfs vfs,
        string virtualPath,
        CancellationToken cancellationToken)
    {
        await using var stream = await vfs.OpenReadAsync(virtualPath, cancellationToken);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        return buffer.ToArray();
    }

    private static Task<byte[]> ReadIpsFileAsync(string path, CancellationToken cancellationToken) =>
        File.ReadAllBytesAsync(path, cancellationToken);
}
