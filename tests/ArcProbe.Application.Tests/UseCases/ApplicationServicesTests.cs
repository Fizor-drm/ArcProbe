using ArcProbe.Adapters.Processes;
using ArcProbe.Application.Composition;
using ArcProbe.Application.Tests.UseCases;
using ArcProbe.Application.UseCases;
using ArcProbe.Application.Workspace;
using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Contracts;

namespace ArcProbe.Application.Tests.UseCases;

public sealed class ApplicationServicesTests
{
    [Fact]
    public async Task CreateProductionRegistersRealServicesAndUsesTheInjectedProcessSessionBoundary()
    {
        var workspace = UseCaseTestData.CreateWorkspace(timeoutSeconds: 23);
        var staticAnalyzer = new UnusedStaticAnalyzer();
        var sessionFactory = new FailingSessionFactory();
        var services = ApplicationServices.CreateProduction(
            workspace.Profile,
            new FixtureVfs(),
            _ => staticAnalyzer,
            sessionFactory);

        Assert.IsType<WorkspaceProfileLoader>(services.WorkspaceLoader);
        Assert.IsType<LintWorkspaceUseCase>(services.LintWorkspace);
        Assert.IsType<QueryXrefUseCase>(services.QueryXref);
        Assert.IsType<CompareXrefUseCase>(services.CompareXref);
        Assert.IsType<AnalyzeStaticFunctionUseCase>(services.AnalyzeStaticFunction);
        Assert.IsType<CaptureDynamicProbeUseCase>(services.CaptureDynamicProbe);
        Assert.IsType<TraceMenuIconSourceUseCase>(services.TraceMenuIconSource);
        Assert.Equal(0, sessionFactory.CallCount);

        var spec = new ProbeSpec(
            Address3DS.FromUInt32(0x004EBA0C),
            ProbeInstructionSet.Arm,
            condition: null,
            maxHits: 1,
            registers: [],
            memoryDumps: [],
            captureReturn: false);
        var result = await services.CaptureDynamicProbe.ExecuteAsync(
            workspace,
            spec,
            CancellationToken.None);

        Assert.Equal(1, sessionFactory.CallCount);
        Assert.False(result.DetachedCleanly);
        Assert.Equal("L5-ENV-001", Assert.Single(result.Diagnostics).Code);
    }

    [Fact]
    public async Task CreateProductionWithRizinComposesTheIsolatedStaticAnalyzer()
    {
        var workspace = UseCaseTestData.CreateWorkspace(modCodeIpsPath: null);
        var baseVfs = new CodeVfs();
        var runner = new RecordingProcessRunner();
        var services = ApplicationServices.CreateProductionWithRizin(
            workspace.Profile,
            baseVfs,
            runner);

        var result = await services.AnalyzeStaticFunction.ExecuteAsync(
            workspace,
            baseVfs,
            Address3DS.FromUInt32(0x00100000),
            includeDecompilation: false,
            immediateSearchValues: [],
            CancellationToken.None);

        Assert.Contains("nop", result.Disassembly, StringComparison.Ordinal);
        var specification = Assert.Single(runner.Specifications);
        Assert.Equal("synthetic-rizin.exe", specification.ExecutablePath);
    }

    private sealed class FixtureVfs : IReadOnlyVfs
    {
        public Task<Stream> OpenReadAsync(string virtualPath, CancellationToken cancellationToken) =>
            Task.FromException<Stream>(new FileNotFoundException());
    }

    private sealed class CodeVfs : IReadOnlyVfs
    {
        public Task<Stream> OpenReadAsync(string virtualPath, CancellationToken cancellationToken)
        {
            if (virtualPath != "code.bin")
            {
                return Task.FromException<Stream>(new FileNotFoundException(virtualPath, virtualPath));
            }

            Stream stream = new MemoryStream([0x00, 0xBF, 0x70, 0x47], writable: false);
            return Task.FromResult(stream);
        }
    }

    private sealed class RecordingProcessRunner : IExternalProcessRunner
    {
        public List<ProcessSpec> Specifications { get; } = [];

        public Task<ProcessResult> RunAsync(
            ProcessSpec specification,
            CancellationToken cancellationToken = default)
        {
            Specifications.Add(specification);
            const string output =
                "[{\"offset\":1048576,\"size\":4,\"bytes\":\"00bf7047\",\"opcode\":\"nop\"," +
                "\"disasm\":\"nop\",\"family\":\"cpu\",\"type\":\"nop\"}]";
            return Task.FromResult(new ProcessResult(
                0,
                output,
                string.Empty,
                TimeSpan.FromMilliseconds(1),
                false));
        }
    }

    private sealed class UnusedStaticAnalyzer : IStaticAnalyzer
    {
        public Task<StaticAnalysisResult> AnalyzeAsync(
            StaticFunctionRequest request,
            CancellationToken cancellationToken) =>
            Task.FromException<StaticAnalysisResult>(new InvalidOperationException("This analyzer is unused."));
    }

    private sealed class FailingSessionFactory : IExternalProcessSessionFactory
    {
        public int CallCount { get; private set; }

        public Task<IExternalProcessSession> StartSessionAsync(
            ProcessSpec specification,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromException<IExternalProcessSession>(
                new IOException("Synthetic process startup failure."));
        }
    }
}
