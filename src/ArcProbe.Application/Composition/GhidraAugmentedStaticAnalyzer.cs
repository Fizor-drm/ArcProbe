using System.Security.Cryptography;
using ArcProbe.Adapters.Ghidra;
using ArcProbe.Application.StaticBridge;
using ArcProbe.Application.UseCases;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Application.Composition;

internal sealed class GhidraAugmentedStaticAnalyzer : IStaticAnalyzer
{
    private const string CodeVirtualPath = "code.bin";
    private readonly IStaticAnalyzer _baseAnalyzer;
    private readonly GhidraHeadlessAdapter? _ghidraAdapter;
    private readonly string _projectDirectory;
    private readonly string _schemaDirectory;

    public GhidraAugmentedStaticAnalyzer(
        IStaticAnalyzer baseAnalyzer,
        GhidraHeadlessAdapter? ghidraAdapter,
        string projectDirectory,
        string schemaDirectory)
    {
        ArgumentNullException.ThrowIfNull(baseAnalyzer);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaDirectory);
        _baseAnalyzer = baseAnalyzer;
        _ghidraAdapter = ghidraAdapter;
        _projectDirectory = Path.GetFullPath(projectDirectory);
        _schemaDirectory = Path.GetFullPath(schemaDirectory);
    }

    public async Task<StaticAnalysisResult> AnalyzeAsync(
        StaticFunctionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.IncludeDecompilation)
        {
            return await _baseAnalyzer.AnalyzeAsync(request, cancellationToken).ConfigureAwait(false);
        }

        if (_ghidraAdapter is null)
        {
            throw MissingGhidraConfiguration();
        }

        cancellationToken.ThrowIfCancellationRequested();
        var baseResult = await _baseAnalyzer.AnalyzeAsync(request, cancellationToken).ConfigureAwait(false);
        var codeBytes = await ReadAllBytesAsync(request.Overlay, cancellationToken).ConfigureAwait(false);
        var inputSha256 = ComputeSha256(codeBytes);
        var symbolsHash = await ComputeSymbolsHashAsync(cancellationToken).ConfigureAwait(false);
        EnsureProjectDirectory();

        var temporaryPath = Path.Combine(
            Path.GetTempPath(),
            $"arcprobe-ghidra-{Guid.NewGuid():N}.bin");
        var temporaryBinaryCreated = false;
        try
        {
            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 8192,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                temporaryBinaryCreated = true;
                await stream.WriteAsync(codeBytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            var ghidraRequest = new GhidraRequest(
                _projectDirectory,
                temporaryPath,
                request.VirtualAddress,
                inputSha256,
                _ghidraAdapter.AdapterVersion,
                symbolsHash);
            var ghidraResult = await _ghidraAdapter.DecompileAsync(
                ghidraRequest,
                cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            return new StaticAnalysisResult(
                baseResult.Disassembly,
                baseResult.Xref,
                baseResult.ImmediateSearchMatches,
                ghidraResult.Pseudocode);
        }
        finally
        {
            if (temporaryBinaryCreated)
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private void EnsureProjectDirectory()
    {
        GhidraCachePathPolicy.ValidateCacheRoot(_projectDirectory);
        Directory.CreateDirectory(_projectDirectory);
        GhidraCachePathPolicy.ValidateCacheRoot(_projectDirectory);
    }

    private async Task<string> ComputeSymbolsHashAsync(CancellationToken cancellationToken)
    {
        var symbolsPath = Path.Combine(_schemaDirectory, SymbolStore.DefaultFileName);
        if (!File.Exists(symbolsPath))
        {
            return ComputeSha256([]);
        }

        cancellationToken.ThrowIfCancellationRequested();
        await using var stream = new FileStream(
            symbolsPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 8192,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > SymbolStore.MaximumFileBytes)
        {
            throw new InvalidDataException(
                $"The symbols file exceeds {SymbolStore.MaximumFileBytes} bytes.");
        }

        var bytes = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return ComputeSha256(bytes);
    }

    private static async Task<byte[]> ReadAllBytesAsync(
        IReadOnlyVfs overlay,
        CancellationToken cancellationToken)
    {
        await using var stream = await overlay.OpenReadAsync(
            CodeVirtualPath,
            cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return buffer.ToArray();
    }

    private static string ComputeSha256(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static ApplicationOperationException MissingGhidraConfiguration() =>
        new(
            new Diagnostic(
                GhidraHeadlessAdapter.AdapterErrorCode,
                DiagnosticSeverity.Error,
                "externalTools.ghidraHeadlessBat",
                "A configured Ghidra headless executable when decompile=true",
                "Ghidra decompilation was requested, but externalTools.ghidraHeadlessBat is not configured.",
                "Configure externalTools.ghidraHeadlessBat or retry with decompile=false."),
            new InvalidOperationException(
                "The workspace profile does not configure externalTools.ghidraHeadlessBat."));
}
