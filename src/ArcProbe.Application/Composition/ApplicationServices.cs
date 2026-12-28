using ArcProbe.Adapters.Gdb;
using ArcProbe.Adapters.Ghidra;
using ArcProbe.Adapters.Processes;
using ArcProbe.Adapters.Rizin;
using ArcProbe.Application.Caching;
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
        Func<string, CancellationToken, Task<byte[]>>? ipsReader = null,
        IXrefDiffQuery? xrefDiffQuery = null,
        IUiTraceAssetSource? uiTraceAssetSource = null,
        IUiTraceAnmcExtractor? uiTraceAnmcExtractor = null,
        IUiTraceImgcValidator? uiTraceImgcValidator = null,
        IUiTraceXqAnalyzer? uiTraceXqAnalyzer = null,
        IUiTraceXrefQuery? uiTraceXrefQuery = null)
    {
        ArgumentNullException.ThrowIfNull(workspaceLoader);
        ArgumentNullException.ThrowIfNull(baseVfs);
        ArgumentNullException.ThrowIfNull(inspectors);
        ArgumentNullException.ThrowIfNull(xrefQuery);
        ArgumentNullException.ThrowIfNull(staticAnalyzerFactory);
        ArgumentNullException.ThrowIfNull(dynamicProbeFactory);

        WorkspaceLoader = workspaceLoader;
        BaseVfs = baseVfs;
        LintWorkspace = new LintWorkspaceUseCase(workspaceLoader, inspectors, ipsReader);
        QueryXref = new QueryXrefUseCase(xrefQuery);
        CompareXref = xrefDiffQuery is null ? null : new CompareXrefUseCase(xrefDiffQuery);
        AnalyzeStaticFunction = new AnalyzeStaticFunctionUseCase(
            workspaceLoader,
            staticAnalyzerFactory,
            ipsReader);
        CaptureDynamicProbe = new CaptureDynamicProbeUseCase(workspaceLoader, dynamicProbeFactory);
        TraceMenuIconSource = new TraceMenuIconSourceUseCase(
            workspaceLoader,
            uiTraceAssetSource ?? new WorkspaceArchiveUiTraceAssetSource(),
            uiTraceAnmcExtractor ?? new AnmcUiTraceExtractor(),
            uiTraceImgcValidator ?? new ImgcUiTraceValidator(),
            uiTraceXqAnalyzer ?? new TemporaryFileXqScriptAnalyzer(
                executablePath: null,
                TimeSpan.FromSeconds(30)),
            uiTraceXrefQuery ?? new UiTraceXrefQueryService(xrefQuery));
    }

    public IWorkspaceLoader WorkspaceLoader { get; }

    public IReadOnlyVfs BaseVfs { get; }

    public LintWorkspaceUseCase LintWorkspace { get; }

    public QueryXrefUseCase QueryXref { get; }

    public CompareXrefUseCase? CompareXref { get; }

    public AnalyzeStaticFunctionUseCase AnalyzeStaticFunction { get; }

    public CaptureDynamicProbeUseCase CaptureDynamicProbe { get; }

    public TraceMenuIconSourceUseCase TraceMenuIconSource { get; }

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
        var database = new XrefDatabase(databasePath);
        var xrefQuery = new XrefQueryService(database);
        var xrefDiffQuery = new XrefDiffService(database);
        var sessionFactory = processSessionFactory ?? new ExternalProcessRunner();
        var uiTraceXqAnalyzer = new TemporaryFileXqScriptAnalyzer(
            profile.ExternalTools.XtractQueryExe,
            TimeSpan.FromSeconds(profile.GdbStub.DefaultTimeoutSec));
        return new ApplicationServices(
            workspaceLoader,
            baseVfs,
            inspectors,
            xrefQuery,
            staticAnalyzerFactory,
            settings => CreateDynamicProbe(profile, settings, sessionFactory),
            ipsReader,
            xrefDiffQuery,
            uiTraceXqAnalyzer: uiTraceXqAnalyzer);
    }

    public static ApplicationServices CreateProductionWithRizin(
        WorkspaceProfile profile,
        IReadOnlyVfs baseVfs,
        IExternalProcessRunner? externalProcessRunner = null,
        IExternalProcessSessionFactory? processSessionFactory = null,
        Func<string, CancellationToken, Task<byte[]>>? ipsReader = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(baseVfs);

        var runner = externalProcessRunner ?? new ExternalProcessRunner();
        return CreateProduction(
            profile,
            baseVfs,
            tools => CreateProductionStaticAnalyzer(profile, tools, runner),
            processSessionFactory,
            ipsReader);
    }

    private static IStaticAnalyzer CreateProductionStaticAnalyzer(
        WorkspaceProfile profile,
        ExternalToolPaths tools,
        IExternalProcessRunner processRunner)
    {
        var baseAnalyzer = CreateRizinStaticAnalyzer(tools, processRunner);
        GhidraHeadlessAdapter? ghidraAdapter = null;
        if (!string.IsNullOrWhiteSpace(tools.GhidraHeadlessBat))
        {
            var cache = new AnalysisCacheStore(profile.Paths.CacheDir);
            ghidraAdapter = new GhidraHeadlessAdapter(
                tools.GhidraHeadlessBat,
                processRunner,
                cache,
                cacheDirectory: profile.Paths.CacheDir);
        }

        return new GhidraAugmentedStaticAnalyzer(
            baseAnalyzer,
            ghidraAdapter,
            profile.Paths.CacheDir,
            profile.Paths.SchemaDir);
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

    private static IStaticAnalyzer CreateRizinStaticAnalyzer(
        ExternalToolPaths tools,
        IExternalProcessRunner processRunner)
    {
        var executablePath = tools.RizinExe
            ?? throw new InvalidOperationException(
                "The workspace profile does not configure externalTools.rizinExe.");
        return new RizinStaticAnalyzer(
            new RizinCliAdapter(executablePath, processRunner));
    }
}
