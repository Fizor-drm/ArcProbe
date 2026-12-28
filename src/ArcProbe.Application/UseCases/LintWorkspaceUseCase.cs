using System.Diagnostics;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Workspace;
using ArcProbe.Inspectors.CfgBin;
using ArcProbe.Vfs.Archives;
using ArcProbe.Vfs.ReadOnly;

namespace ArcProbe.Application.UseCases;

public sealed class LintWorkspaceUseCase
{
    public const string UnsupportedRealAssetSkipCode = "L5-LINT-SKIP-001";
    private const string Operation = "workspace lint";
    private readonly IWorkspaceLoader _workspaceLoader;
    private readonly IReadOnlyList<IInspector> _inspectors;
    private readonly Func<string, CancellationToken, Task<byte[]>> _ipsReader;

    public LintWorkspaceUseCase(
        IWorkspaceLoader workspaceLoader,
        IEnumerable<IInspector> inspectors,
        Func<string, CancellationToken, Task<byte[]>>? ipsReader = null)
    {
        ArgumentNullException.ThrowIfNull(workspaceLoader);
        ArgumentNullException.ThrowIfNull(inspectors);

        _workspaceLoader = workspaceLoader;
        _inspectors = Array.AsReadOnly(inspectors.ToArray());
        _ipsReader = ipsReader ?? File.ReadAllBytesAsync;
        if (_inspectors.Any(inspector => inspector is null))
        {
            throw new ArgumentException("Configured inspectors cannot be null.", nameof(inspectors));
        }
    }

    public async Task<DiagnosticResult> ExecuteAsync(
        LintWorkspaceRequest request,
        IReadOnlyVfs baseVfs,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ProfilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.TargetPath);
        ArgumentNullException.ThrowIfNull(baseVfs);
        var scope = NormalizeScope(request.Scope);

        var stopwatch = Stopwatch.StartNew();
        WorkspaceContext workspace;
        try
        {
            workspace = await _workspaceLoader.LoadAsync(request.ProfilePath, cancellationToken);
        }
        catch (Exception exception) when (UseCaseDiagnostics.TryMap(
            exception,
            Operation,
            out var diagnostic))
        {
            return DiagnosticResult.From(stopwatch.Elapsed, [diagnostic!]);
        }

        return await ExecuteRequestCoreAsync(
            workspace,
            baseVfs,
            request,
            scope,
            stopwatch,
            cancellationToken);
    }

    public async Task<DiagnosticResult> ExecuteAsync(
        string profilePath,
        IReadOnlyVfs vfs,
        string targetVirtualPath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profilePath);
        ArgumentNullException.ThrowIfNull(vfs);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetVirtualPath);

        var stopwatch = Stopwatch.StartNew();
        WorkspaceContext workspace;
        try
        {
            workspace = await _workspaceLoader.LoadAsync(profilePath, cancellationToken);
        }
        catch (Exception exception) when (UseCaseDiagnostics.TryMap(
            exception,
            Operation,
            out var diagnostic))
        {
            return DiagnosticResult.From(stopwatch.Elapsed, [diagnostic!]);
        }

        return await ExecuteCoreAsync(
            workspace,
            vfs,
            targetVirtualPath,
            stopwatch,
            cancellationToken);
    }

    public Task<DiagnosticResult> ExecuteAsync(
        WorkspaceContext workspace,
        IReadOnlyVfs vfs,
        string targetVirtualPath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(vfs);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetVirtualPath);
        return ExecuteCoreAsync(
            workspace,
            vfs,
            targetVirtualPath,
            Stopwatch.StartNew(),
            cancellationToken);
    }

    private async Task<DiagnosticResult> ExecuteRequestCoreAsync(
        WorkspaceContext workspace,
        IReadOnlyVfs baseVfs,
        LintWorkspaceRequest request,
        string scope,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        var diagnostics = new List<Diagnostic>();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = await ResolveTargetAsync(
                request.TargetPath,
                baseVfs,
                scope,
                cancellationToken);
            var ipsPath = request.IpsPath ?? workspace.Profile.Paths.ModCodeIpsPath;
            var codeImageSourceVfs = ipsPath is null
                ? null
                : await StaticCodeImageResolver.ResolveAsync(
                    target.Vfs,
                    workspace.Profile.Paths.VanillaCodeBinPath,
                    cancellationToken);
            var overlay = await WorkspaceIpsOverlay.CreateAsync(
                target.Vfs,
                ipsPath,
                _ipsReader,
                cancellationToken,
                codeImageSourceVfs);
            foreach (var virtualPath in target.VirtualPaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var skipDiagnostic = target.IsRealArchive
                    ? CreateUnsupportedRealAssetSkip(virtualPath)
                    : null;
                if (skipDiagnostic is not null)
                {
                    var isContainer = await ArchiveDirectoryFactory.VerifyXpckContainerIfPresentAsync(
                        overlay.Vfs,
                        virtualPath,
                        Level5CfgBinaryCodec.IsCompleteRealLayoutEvidence,
                        cancellationToken);
                    if (RequiresRealContainer(virtualPath) && !isContainer)
                    {
                        throw new ArchiveFormatException(
                            "XPCK/XFSP Level-5 container",
                            $"container@{virtualPath}",
                            $"The real archive member '{virtualPath}' does not contain a complete XPCK/XFSP container header.");
                    }

                    diagnostics.Add(skipDiagnostic);
                    continue;
                }

                await InspectPathAsync(
                    workspace,
                    overlay.Vfs,
                    virtualPath,
                    diagnostics,
                    cancellationToken);
            }
        }
        catch (Exception exception) when (UseCaseDiagnostics.TryMap(
            exception,
            Operation,
            out var diagnostic))
        {
            diagnostics.Add(diagnostic!);
        }

        return DiagnosticResult.From(stopwatch.Elapsed, diagnostics);
    }

    private async Task<DiagnosticResult> ExecuteCoreAsync(
        WorkspaceContext workspace,
        IReadOnlyVfs vfs,
        string targetVirtualPath,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        var diagnostics = new List<Diagnostic>();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await InspectPathAsync(
                workspace,
                vfs,
                targetVirtualPath,
                diagnostics,
                cancellationToken);
        }
        catch (Exception exception) when (UseCaseDiagnostics.TryMap(
            exception,
            Operation,
            out var diagnostic))
        {
            diagnostics.Add(diagnostic!);
        }

        return DiagnosticResult.From(stopwatch.Elapsed, diagnostics);
    }

    private async Task InspectPathAsync(
        WorkspaceContext workspace,
        IReadOnlyVfs vfs,
        string virtualPath,
        List<Diagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        var context = new InspectionContext(workspace, vfs, virtualPath);
        foreach (var inspector in _inspectors)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                diagnostics.AddRange(await inspector.InspectAsync(context, cancellationToken));
            }
            catch (Exception exception) when (UseCaseDiagnostics.TryMap(
                exception,
                Operation,
                out var diagnostic))
            {
                diagnostics.Add(diagnostic!);
                if (diagnostic!.Code == UseCaseDiagnostics.CancellationCode)
                {
                    break;
                }
            }
        }
    }

    private static async Task<ResolvedLintTarget> ResolveTargetAsync(
        string targetPath,
        IReadOnlyVfs baseVfs,
        string scope,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(targetPath))
        {
            var isArchiveTarget = baseVfs is ArchiveFileVfs;
            var isRealArchive = baseVfs is ArchiveFileVfs archiveVfs &&
                await archiveVfs.IsRealFormatAsync(cancellationToken);
            return new ResolvedLintTarget(
                baseVfs,
                SelectExplicitTarget(targetPath, scope),
                isRealArchive,
                isArchiveTarget);
        }

        var magic = await ReadMagicAsync(targetPath, cancellationToken);
        if (ArchiveDirectoryFactory.IsArchiveHeader(magic))
        {
            IArchiveDirectory archive = await ArchiveDirectoryFactory.OpenAsync(
                targetPath,
                cancellationToken);
            var isRealArchive = ArchiveDirectoryFactory.IsRealFormat(archive);
            return new ResolvedLintTarget(
                archive,
                SelectArchivePaths(archive.VirtualPaths, scope, isRealArchive),
                isRealArchive,
                IsArchive: true);
        }

        var bytes = await File.ReadAllBytesAsync(targetPath, cancellationToken);

        var virtualPath = Path.GetFileName(targetPath);
        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            virtualPath = "target";
        }

        return new ResolvedLintTarget(
            new MemoryReadOnlyVfs(new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                [virtualPath] = bytes,
            }),
            SelectExplicitTarget(virtualPath, scope));
    }

    private static IReadOnlyList<string> SelectArchivePaths(
        IReadOnlyList<string> paths,
        string scope,
        bool isRealArchive)
    {
        var orderedPaths = paths
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        if (scope == LintWorkspaceRequest.AllScope)
        {
            return Array.AsReadOnly(orderedPaths);
        }

        var cfgBinPaths = orderedPaths
            .Where(path => IsCfgCandidate(path, isRealArchive))
            .ToArray();
        if (scope == LintWorkspaceRequest.CfgScope || cfgBinPaths.Length > 0)
        {
            return Array.AsReadOnly(cfgBinPaths);
        }

        return orderedPaths.Length == 1
            ? Array.AsReadOnly([orderedPaths[0]])
            : Array.AsReadOnly(Array.Empty<string>());
    }

    private static IReadOnlyList<string> SelectExplicitTarget(
        string virtualPath,
        string scope)
    {
        if (scope == LintWorkspaceRequest.CfgScope &&
            !Path.GetFileName(virtualPath).EndsWith("cfg.bin", StringComparison.OrdinalIgnoreCase))
        {
            return Array.AsReadOnly(Array.Empty<string>());
        }

        return Array.AsReadOnly([virtualPath]);
    }

    private static bool IsCfgCandidate(string virtualPath, bool isRealArchive)
    {
        var suffix = isRealArchive ? ".cfg.bin" : "cfg.bin";
        return virtualPath.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
    }

    private static Diagnostic? CreateUnsupportedRealAssetSkip(string virtualPath)
    {
        var (codec, extension) = virtualPath switch
        {
            _ when virtualPath.EndsWith(".xa", StringComparison.OrdinalIgnoreCase) => ("ANMC", ".xa"),
            _ when virtualPath.EndsWith(".xi", StringComparison.OrdinalIgnoreCase) => ("IMGC", ".xi"),
            _ when virtualPath.EndsWith(".pck", StringComparison.OrdinalIgnoreCase) => ("XPCK", ".pck"),
            _ when virtualPath.EndsWith(".xc", StringComparison.OrdinalIgnoreCase) => ("XPCK", ".xc"),
            _ => (string.Empty, string.Empty),
        };
        if (codec.Length == 0)
        {
            return null;
        }

        return new Diagnostic(
            UnsupportedRealAssetSkipCode,
            DiagnosticSeverity.Info,
            virtualPath,
            $"an informational skip for a real {extension} asset whose internal codec support is incomplete",
            codec == "XPCK"
                ? "Validated real XPCK container inspection was skipped because its internal asset codecs are not migrated."
                : $"Synthetic-only {codec} inspection was skipped for the real archive asset.",
            "Use the cfg or auto scope for migrated CFG assets until the remaining asset codecs are available.");
    }

    private static bool RequiresRealContainer(string virtualPath)
    {
        return virtualPath.EndsWith(".xa", StringComparison.OrdinalIgnoreCase) ||
            virtualPath.EndsWith(".pck", StringComparison.OrdinalIgnoreCase) ||
            virtualPath.EndsWith(".xc", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeScope(string? scope)
    {
        if (!LintWorkspaceRequest.IsSupportedScope(scope))
        {
            throw new ArgumentException(
                $"Unsupported lint scope '{scope}'. Use auto, cfg, or all.",
                nameof(scope));
        }

        return scope ?? LintWorkspaceRequest.AutoScope;
    }

    private static async Task<byte[]> ReadMagicAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var magic = new byte[4];
        var length = 0;
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        while (length < magic.Length)
        {
            var read = await stream.ReadAsync(magic.AsMemory(length), cancellationToken);
            if (read == 0)
            {
                break;
            }

            length = checked(length + read);
        }

        return length == magic.Length ? magic : magic[..length];
    }

    private sealed record ResolvedLintTarget(
        IReadOnlyVfs Vfs,
        IReadOnlyList<string> VirtualPaths,
        bool IsRealArchive = false,
        bool IsArchive = false);
}
