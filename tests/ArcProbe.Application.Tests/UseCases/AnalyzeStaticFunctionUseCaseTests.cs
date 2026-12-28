using ArcProbe.Adapters.Gdb;
using System.Text;
using ArcProbe.Application.UseCases;
using ArcProbe.Application.Workspace;
using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Workspace;
using ArcProbe.Tests.Synthetic.Archives;
using ArcProbe.Tests.Synthetic.Ips;
using ArcProbe.Vfs.Archives;

namespace ArcProbe.Application.Tests.UseCases;

public sealed class AnalyzeStaticFunctionUseCaseTests
{
    [Fact]
    public async Task ExecutePrefersArchiveCodeBinOverProfileFallback()
    {
        var directory = Directory.CreateTempSubdirectory("arcprobe-static-archive-code-");
        try
        {
            var archiveBytes = new byte[] { 0x10, 0x20, 0x30, 0x40 };
            var fallbackBytes = new byte[] { 0x90, 0xA0, 0xB0, 0xC0 };
            var archivePath = Path.Combine(directory.FullName, "vanilla.fa");
            var fallbackPath = Path.Combine(directory.FullName, "fallback-code.bin");
            await File.WriteAllBytesAsync(
                archivePath,
                new SyntheticArc0Builder()
                    .AddFile("code.bin", archiveBytes)
                    .Build());
            await File.WriteAllBytesAsync(fallbackPath, fallbackBytes);
            var workspace = UseCaseTestData.CreateWorkspace(
                modCodeIpsPath: null,
                vanillaCodeBinPath: fallbackPath);
            var baseVfs = new ArchiveFileVfs(archivePath);
            var analyzer = new RecordingAnalyzer();
            var useCase = new AnalyzeStaticFunctionUseCase(
                new FixtureWorkspaceLoader(workspace),
                _ => analyzer);

            await useCase.ExecuteAsync(
                workspace,
                baseVfs,
                Address3DS.FromUInt32(0x00100000),
                includeDecompilation: false,
                [],
                CancellationToken.None);

            var request = Assert.Single(analyzer.Requests);
            Assert.Equal(archiveBytes.Length, Assert.Single(request.MemorySegments).Length);
            Assert.Equal(archiveBytes, await ReadAllAsync(request.Overlay, "code.bin"));
            Assert.Equal(fallbackBytes, await File.ReadAllBytesAsync(fallbackPath));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteUsesProfileCodeFileWhenBaseVfsHasNoCodeBin()
    {
        var directory = Directory.CreateTempSubdirectory("arcprobe-static-file-code-");
        try
        {
            var fallbackBytes = new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66 };
            var fallbackPath = Path.Combine(directory.FullName, "vanilla-code.bin");
            await File.WriteAllBytesAsync(fallbackPath, fallbackBytes);
            var workspace = UseCaseTestData.CreateWorkspace(
                modCodeIpsPath: null,
                vanillaCodeBinPath: fallbackPath);
            var analyzer = new RecordingAnalyzer();
            var useCase = new AnalyzeStaticFunctionUseCase(
                new FixtureWorkspaceLoader(workspace),
                _ => analyzer);

            await useCase.ExecuteAsync(
                workspace,
                new FixtureVfs(new Dictionary<string, byte[]>()),
                Address3DS.FromUInt32(0x00100000),
                includeDecompilation: false,
                [],
                CancellationToken.None);

            var request = Assert.Single(analyzer.Requests);
            Assert.Equal(fallbackBytes.Length, Assert.Single(request.MemorySegments).Length);
            Assert.Equal(fallbackBytes, await ReadAllAsync(request.Overlay, "code.bin"));
            Assert.Equal(fallbackBytes, await File.ReadAllBytesAsync(fallbackPath));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAppliesIpsOverlayToProfileCodeFallbackWithoutChangingFile()
    {
        var directory = Directory.CreateTempSubdirectory("arcprobe-static-file-ips-");
        try
        {
            var fallbackBytes = Enumerable.Range(0, 8).Select(value => (byte)value).ToArray();
            var fallbackPath = Path.Combine(directory.FullName, "vanilla-code.bin");
            await File.WriteAllBytesAsync(fallbackPath, fallbackBytes);
            var workspace = UseCaseTestData.CreateWorkspace(
                modCodeIpsPath: "synthetic/fallback.ips",
                vanillaCodeBinPath: fallbackPath);
            var patchBytes = new SyntheticIpsBuilder()
                .AddReplacement(2, [0xAA, 0xBB])
                .Build();
            var analyzer = new RecordingAnalyzer();
            string? readIpsPath = null;
            var useCase = new AnalyzeStaticFunctionUseCase(
                new FixtureWorkspaceLoader(workspace),
                _ => analyzer,
                (path, cancellationToken) =>
                {
                    readIpsPath = path;
                    return Task.FromResult(patchBytes);
                });

            await useCase.ExecuteAsync(
                workspace,
                new FixtureVfs(new Dictionary<string, byte[]>()),
                Address3DS.FromUInt32(0x00100000),
                includeDecompilation: false,
                [],
                CancellationToken.None);

            var request = Assert.Single(analyzer.Requests);
            Assert.Equal("synthetic/fallback.ips", readIpsPath);
            Assert.Equal(fallbackBytes.Length, Assert.Single(request.MemorySegments).Length);
            Assert.Equal(
                new byte[] { 0, 1, 0xAA, 0xBB, 4, 5, 6, 7 },
                await ReadAllAsync(request.Overlay, "code.bin"));
            Assert.Equal(fallbackBytes, await File.ReadAllBytesAsync(fallbackPath));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteFailsWithEnvironmentDiagnosticWhenBaseAndProfileCodeAreMissing()
    {
        var directory = Directory.CreateTempSubdirectory("arcprobe-static-missing-code-");
        try
        {
            var fallbackPath = Path.Combine(directory.FullName, "missing-code.bin");
            var workspace = UseCaseTestData.CreateWorkspace(
                modCodeIpsPath: "synthetic/missing-code.ips",
                vanillaCodeBinPath: fallbackPath);
            var analyzer = new RecordingAnalyzer();
            var ipsReadCount = 0;
            var useCase = new AnalyzeStaticFunctionUseCase(
                new FixtureWorkspaceLoader(workspace),
                _ => analyzer,
                (_, _) =>
                {
                    ipsReadCount++;
                    return Task.FromResult(Array.Empty<byte>());
                });

            var exception = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
                useCase.ExecuteAsync(
                    workspace,
                    new FixtureVfs(new Dictionary<string, byte[]>()),
                    Address3DS.FromUInt32(0x00100000),
                    includeDecompilation: false,
                    [],
                    CancellationToken.None));

            Assert.Equal(UseCaseDiagnostics.EnvironmentErrorCode, exception.Diagnostic.Code);
            Assert.False(File.Exists(fallbackPath));
            Assert.Equal(0, ipsReadCount);
            Assert.Empty(analyzer.Requests);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteBuildsPatchedOverlayWithoutChangingBaseVfsOrInputArrays()
    {
        var workspace = UseCaseTestData.CreateWorkspace();
        var originalBytes = Enumerable.Range(0, 8).Select(value => (byte)value).ToArray();
        var baseVfs = new FixtureVfs(new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["code.bin"] = originalBytes,
        });
        var patchBytes = new SyntheticIpsBuilder()
            .AddReplacement(2, [0xAA, 0xBB])
            .Build();
        var analyzer = new RecordingAnalyzer();
        var immediateSearchValues = new uint[] { 1626, 1761 };
        var useCase = new AnalyzeStaticFunctionUseCase(
            new FixtureWorkspaceLoader(workspace),
            _ => analyzer,
            (path, cancellationToken) => Task.FromResult(patchBytes));

        var result = await useCase.ExecuteAsync(
            workspace,
            baseVfs,
            Address3DS.FromUInt32(0x00100000),
            includeDecompilation: true,
            immediateSearchValues,
            CancellationToken.None);

        Assert.Same(analyzer.ExpectedResult, result);
        var request = Assert.Single(analyzer.Requests);
        Assert.Equal(Address3DS.FromUInt32(0x00100000), request.VirtualAddress);
        Assert.True(request.IncludeDecompilation);
        Assert.Equal([1626u, 1761u], request.ImmediateSearchValues);
        var memorySegment = Assert.Single(request.MemorySegments);
        Assert.Equal(0u, memorySegment.FileOffset);
        Assert.Equal(Address3DS.FromUInt32(0x00100000), memorySegment.VirtualAddress);
        Assert.Equal(originalBytes.Length, memorySegment.Length);
        Assert.NotSame(baseVfs, request.Overlay);
        Assert.Equal(new byte[] { 0, 1, 0xAA, 0xBB, 4, 5, 6, 7 }, await ReadAllAsync(request.Overlay, "code.bin"));
        Assert.Equal(originalBytes, await ReadAllAsync(baseVfs, "code.bin"));
        Assert.Equal(new byte[] { 0, 1, 2, 3, 4, 5, 6, 7 }, originalBytes);
        immediateSearchValues[0] = 0;
        Assert.Equal([1626u, 1761u], request.ImmediateSearchValues);
    }

    [Fact]
    public async Task ExecuteMapsMalformedIpsToStableDiagnosticBeforeCallingAnalyzer()
    {
        var workspace = UseCaseTestData.CreateWorkspace();
        var analyzer = new RecordingAnalyzer();
        var useCase = new AnalyzeStaticFunctionUseCase(
            new FixtureWorkspaceLoader(workspace),
            _ => analyzer,
            (_, _) => Task.FromResult(Encoding.ASCII.GetBytes("not-ips")));

        var exception = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            useCase.ExecuteAsync(
                workspace,
                new FixtureVfs(new Dictionary<string, byte[]> { ["code.bin"] = [1, 2, 3] }),
                Address3DS.FromUInt32(0x00100000),
                includeDecompilation: false,
                [],
                CancellationToken.None));

        Assert.Equal("L5-IPS-001", exception.Diagnostic.Code);
        Assert.Empty(analyzer.Requests);
    }

    [Fact]
    public async Task ExecuteMapsAnalyzerCancellationToStableDiagnosticException()
    {
        var workspace = UseCaseTestData.CreateWorkspace(modCodeIpsPath: null);
        var analyzer = new FailingAnalyzer(new OperationCanceledException("Synthetic cancellation."));
        var useCase = new AnalyzeStaticFunctionUseCase(
            new FixtureWorkspaceLoader(workspace),
            _ => analyzer,
            (_, _) => Task.FromResult(Array.Empty<byte>()));

        var exception = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            useCase.ExecuteAsync(
                workspace,
                new FixtureVfs(new Dictionary<string, byte[]> { ["code.bin"] = [1, 2, 3] }),
                Address3DS.FromUInt32(0x00100000),
                includeDecompilation: false,
                [],
                CancellationToken.None));

        Assert.Equal("L5-CANCEL-001", exception.Diagnostic.Code);
    }

    [Fact]
    public async Task ExecuteMapsAnalyzerAdapterFailureToStableDiagnosticException()
    {
        var workspace = UseCaseTestData.CreateWorkspace(modCodeIpsPath: null);
        var failure = new GdbMiAdapterException(
            GdbMiAdapterFailureKind.ProtocolError,
            "Synthetic analyzer failure.",
            "-analyze",
            response: null);
        var useCase = new AnalyzeStaticFunctionUseCase(
            new FixtureWorkspaceLoader(workspace),
            _ => new FailingAnalyzer(failure),
            (_, _) => Task.FromResult(Array.Empty<byte>()));

        var exception = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            useCase.ExecuteAsync(
                workspace,
                new FixtureVfs(new Dictionary<string, byte[]> { ["code.bin"] = [1, 2, 3] }),
                Address3DS.FromUInt32(0x00100000),
                includeDecompilation: false,
                [],
                CancellationToken.None));

        Assert.Equal("L5-ADAPTER-001", exception.Diagnostic.Code);
    }

    [Fact]
    public async Task ExecutePathOverloadMapsProfileValidationToStableDiagnosticException()
    {
        var failure = new WorkspaceProfileValidationException("paths.modCodeIpsPath", "Invalid patch path.");
        var useCase = new AnalyzeStaticFunctionUseCase(
            new FailingWorkspaceLoader(failure),
            _ => new RecordingAnalyzer(),
            (_, _) => Task.FromResult(Array.Empty<byte>()));

        var exception = await Assert.ThrowsAsync<ApplicationOperationException>(() =>
            useCase.ExecuteAsync(
                "synthetic.profile.json",
                new FixtureVfs(new Dictionary<string, byte[]> { ["code.bin"] = [1, 2, 3] }),
                Address3DS.FromUInt32(0x00100000),
                includeDecompilation: false,
                [],
                CancellationToken.None));

        Assert.Equal("L5-PROFILE-001", exception.Diagnostic.Code);
    }

    private static async Task<byte[]> ReadAllAsync(IReadOnlyVfs vfs, string path)
    {
        await using var stream = await vfs.OpenReadAsync(path, CancellationToken.None);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    private sealed class FixtureVfs(IReadOnlyDictionary<string, byte[]> files) : IReadOnlyVfs
    {
        public Task<Stream> OpenReadAsync(string virtualPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!files.TryGetValue(virtualPath, out var bytes))
            {
                return Task.FromException<Stream>(
                    new FileNotFoundException($"The virtual file '{virtualPath}' was not found.", virtualPath));
            }

            Stream stream = new MemoryStream(bytes, writable: false);
            return Task.FromResult(stream);
        }
    }

    private sealed class FixtureWorkspaceLoader(WorkspaceContext workspace) : IWorkspaceLoader
    {
        public Task<WorkspaceContext> LoadAsync(string profilePath, CancellationToken cancellationToken) =>
            Task.FromResult(workspace);
    }

    private sealed class FailingWorkspaceLoader(Exception failure) : IWorkspaceLoader
    {
        public Task<WorkspaceContext> LoadAsync(string profilePath, CancellationToken cancellationToken) =>
            Task.FromException<WorkspaceContext>(failure);
    }

    private sealed class RecordingAnalyzer : IStaticAnalyzer
    {
        public StaticAnalysisResult ExpectedResult { get; } = new(
            "synthetic disassembly",
            new XrefQueryResult([], [], new Dictionary<string, string>()),
            [],
            "synthetic decompilation");

        public List<StaticFunctionRequest> Requests { get; } = [];

        public Task<StaticAnalysisResult> AnalyzeAsync(
            StaticFunctionRequest request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(ExpectedResult);
        }
    }

    private sealed class FailingAnalyzer(Exception failure) : IStaticAnalyzer
    {
        public Task<StaticAnalysisResult> AnalyzeAsync(
            StaticFunctionRequest request,
            CancellationToken cancellationToken) =>
            Task.FromException<StaticAnalysisResult>(failure);
    }
}
