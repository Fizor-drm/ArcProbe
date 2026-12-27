using ArcProbe.Adapters.Gdb;
using ArcProbe.Adapters.Processes;
using ArcProbe.Application.UseCases;
using ArcProbe.Application.Workspace;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Workspace;
using ArcProbe.DynamicProbe;
using ArcProbe.Inspectors.CfgBin;
using ArcProbe.Xref.Queries;
using ArcProbe.Xref.Storage;

namespace ArcProbe.Application.Composition;

public sealed class ApplicationServices
{
    public ApplicationServices(
        IWorkspaceLoader workspaceLoader,
        IReadOnlyVfs baseVfs,
        IEnumerable<IInspector> inspectors,
        IXrefQuery xrefQuery,
        Func<ExternalToolPaths, IStaticAnalyzer> staticAnalyzerFactory,
        Func<GdbStubSettings, IDynamicProbe> dynamicProbeFactory,
        Func<string, CancellationToken, Task<byte[]>>? ipsReader = null)
    {
        ArgumentNullException.ThrowIfNull(workspaceLoader);
        ArgumentNullException.ThrowIfNull(baseVfs);
        ArgumentNullException.ThrowIfNull(inspectors);
        ArgumentNullException.ThrowIfNull(xrefQuery);
        ArgumentNullException.ThrowIfNull(staticAnalyzerFactory);
        ArgumentNullException.ThrowIfNull(dynamicProbeFactory);

        WorkspaceLoader = workspaceLoader;
        BaseVfs = baseVfs;
        LintWorkspace = new LintWorkspaceUseCase(workspaceLoader, inspectors);
        QueryXref = new QueryXrefUseCase(xrefQuery);
        AnalyzeStaticFunction = new AnalyzeStaticFunctionUseCase(
            workspaceLoader,
            staticAnalyzerFactory,
            ipsReader);
        CaptureDynamicProbe = new CaptureDynamicProbeUseCase(workspaceLoader, dynamicProbeFactory);
    }

    public IWorkspaceLoader WorkspaceLoader { get; }

    public IReadOnlyVfs BaseVfs { get; }

    public LintWorkspaceUseCase LintWorkspace { get; }

    public QueryXrefUseCase QueryXref { get; }

    public AnalyzeStaticFunctionUseCase AnalyzeStaticFunction { get; }

    public CaptureDynamicProbeUseCase CaptureDynamicProbe { get; }

    public static ApplicationServices CreateProduction(
        WorkspaceProfile profile,
        IReadOnlyVfs baseVfs,
        Func<ExternalToolPaths, IStaticAnalyzer> staticAnalyzerFactory,
        IExternalProcessSessionFactory? processSessionFactory = null,
        Func<string, CancellationToken, Task<byte[]>>? ipsReader = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(baseVfs);
        ArgumentNullException.ThrowIfNull(staticAnalyzerFactory);

        var workspaceLoader = new WorkspaceProfileLoader();
        var inspectors = new IInspector[] { new CfgBinInspector() };
        var databasePath = Path.Combine(profile.Paths.CacheDir, "xref.db");
        var xrefQuery = new XrefQueryService(new XrefDatabase(databasePath));
        var sessionFactory = processSessionFactory ?? new ExternalProcessRunner();
        return new ApplicationServices(
            workspaceLoader,
            baseVfs,
            inspectors,
            xrefQuery,
            staticAnalyzerFactory,
            settings => CreateDynamicProbe(profile, settings, sessionFactory),
            ipsReader);
    }

    private static IDynamicProbe CreateDynamicProbe(
        WorkspaceProfile profile,
        GdbStubSettings settings,
        IExternalProcessSessionFactory sessionFactory)
    {
        var gdbExecutablePath = profile.ExternalTools.ArmGdbExe
            ?? throw new InvalidOperationException(
                "The workspace profile does not configure externalTools.armGdbExe.");
        var adapter = new GdbMiAdapter(
            gdbExecutablePath,
            settings.Host,
            settings.Port,
            sessionFactory);
        return new GdbOneShotProbe(
            adapter,
            TimeSpan.FromSeconds(settings.DefaultTimeoutSec));
    }
}
