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
        Assert.IsType<AnalyzeStaticFunctionUseCase>(services.AnalyzeStaticFunction);
        Assert.IsType<CaptureDynamicProbeUseCase>(services.CaptureDynamicProbe);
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

    private sealed class FixtureVfs : IReadOnlyVfs
    {
        public Task<Stream> OpenReadAsync(string virtualPath, CancellationToken cancellationToken) =>
            Task.FromException<Stream>(new FileNotFoundException());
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
