using System.Windows;
using ArcProbe.Application.Composition;
using ArcProbe.Application.Requests;
using ArcProbe.Application.UseCases;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Ui;

namespace ArcProbe.WpfHost;

public partial class App : System.Windows.Application
{
    private readonly IArcProbeApplicationService _applicationService;

    public App()
        : this(UnavailableArcProbeApplicationService.Instance)
    {
    }

    public App(IArcProbeApplicationService applicationService)
    {
        ArgumentNullException.ThrowIfNull(applicationService);

        _applicationService = applicationService;
        InitializeComponent();
    }

    public App(ApplicationServices applicationServices)
        : this(new ArcProbeApplicationService(applicationServices))
    {
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var composition = new WpfHostComposition(_applicationService);
        var window = new MainWindow(composition.CreateMainViewModel());
        MainWindow = window;
        window.Show();
    }
}

public interface IArcProbeApplicationService
{
    Task<DiagnosticResult> LintWorkspaceAsync(
        LintWorkspaceRequest request,
        CancellationToken cancellationToken);

    Task<UiTraceResult> TraceMenuIconSourceAsync(
        UiTraceRequest request,
        CancellationToken cancellationToken);
}

public sealed class WpfHostComposition
{
    private readonly IArcProbeApplicationService _applicationService;

    public WpfHostComposition(IArcProbeApplicationService applicationService)
    {
        ArgumentNullException.ThrowIfNull(applicationService);
        _applicationService = applicationService;
    }

    public static WpfHostComposition FromApplicationServices(ApplicationServices applicationServices)
    {
        ArgumentNullException.ThrowIfNull(applicationServices);
        return new WpfHostComposition(new ArcProbeApplicationService(applicationServices));
    }

    public MainViewModel CreateMainViewModel() => new(_applicationService);
}

internal sealed class ArcProbeApplicationService : IArcProbeApplicationService
{
    private readonly ApplicationServices _applicationServices;

    public ArcProbeApplicationService(ApplicationServices applicationServices)
    {
        ArgumentNullException.ThrowIfNull(applicationServices);
        _applicationServices = applicationServices;
    }

    public Task<DiagnosticResult> LintWorkspaceAsync(
        LintWorkspaceRequest request,
        CancellationToken cancellationToken) =>
        _applicationServices.LintWorkspace.ExecuteAsync(
            request,
            _applicationServices.BaseVfs,
            cancellationToken);

    public Task<UiTraceResult> TraceMenuIconSourceAsync(
        UiTraceRequest request,
        CancellationToken cancellationToken) =>
        _applicationServices.TraceMenuIconSource.ExecuteAsync(
            request,
            cancellationToken);
}

internal sealed class UnavailableArcProbeApplicationService : IArcProbeApplicationService
{
    public static UnavailableArcProbeApplicationService Instance { get; } = new();

    public Task<DiagnosticResult> LintWorkspaceAsync(
        LintWorkspaceRequest request,
        CancellationToken cancellationToken) =>
        Task.FromException<DiagnosticResult>(NotConfigured());

    public Task<UiTraceResult> TraceMenuIconSourceAsync(
        UiTraceRequest request,
        CancellationToken cancellationToken) =>
        Task.FromException<UiTraceResult>(NotConfigured());

    private static InvalidOperationException NotConfigured() =>
        new("The WPF host requires an injected ArcProbe application service.");
}
