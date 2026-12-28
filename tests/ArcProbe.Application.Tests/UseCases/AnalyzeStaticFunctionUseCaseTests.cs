using ArcProbe.Adapters.Gdb;
using System.Text;
using ArcProbe.Application.UseCases;
using ArcProbe.Application.Workspace;
using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Workspace;
using ArcProbe.Tests.Synthetic.Ips;

namespace ArcProbe.Application.Tests.UseCases;

public sealed class AnalyzeStaticFunctionUseCaseTests
{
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
            Stream stream = new MemoryStream(files[virtualPath], writable: false);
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
