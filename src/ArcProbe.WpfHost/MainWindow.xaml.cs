using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using ArcProbe.Application.Requests;
using ArcProbe.Application.UseCases;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Ui;

namespace ArcProbe.WpfHost;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow(MainViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
    }

    private async void OnLintWorkspaceClick(object sender, RoutedEventArgs e)
    {
        var request = new LintWorkspaceRequest(
            ProfilePathBox.Text,
            TargetPathBox.Text);
        await _viewModel.LintWorkspaceAsync(request, CancellationToken.None);
    }

    private async void OnTraceMenuIconClick(object sender, RoutedEventArgs e)
    {
        var request = new UiTraceRequest(
            ProfilePathBox.Text,
            TextureNameBox.Text);
        await _viewModel.TraceMenuIconSourceAsync(request, CancellationToken.None);
    }
}

public sealed class MainViewModel : INotifyPropertyChanged
{
    private readonly IArcProbeApplicationService _applicationService;
    private DiagnosticResult? _lintResult;
    private UiTraceResult? _uiTraceResult;
    private string? _lastError;

    public MainViewModel(IArcProbeApplicationService applicationService)
    {
        ArgumentNullException.ThrowIfNull(applicationService);
        _applicationService = applicationService;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<DiagnosticRow> Diagnostics { get; } = [];

    public DiagnosticResult? LintResult
    {
        get => _lintResult;
        private set
        {
            if (ReferenceEquals(_lintResult, value))
            {
                return;
            }

            _lintResult = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(LintSummary));
            RefreshDiagnostics();
        }
    }

    public UiTraceResult? UiTraceResult
    {
        get => _uiTraceResult;
        private set
        {
            if (ReferenceEquals(_uiTraceResult, value))
            {
                return;
            }

            _uiTraceResult = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(UiTraceSummary));
            RefreshDiagnostics();
        }
    }

    public string LintSummary => LintResult is null
        ? "No result yet."
        : $"{LintResult.Status}: {LintResult.ErrorCount} error(s), {LintResult.WarningCount} warning(s), {LintResult.ElapsedMs} ms";

    public string UiTraceSummary => UiTraceResult is null
        ? "No result yet."
        : $"{UiTraceResult.RequestedTextureName}: {UiTraceResult.Layouts.Count} layout(s), {UiTraceResult.ScriptCalls.Count} script call(s), {UiTraceResult.Diagnostics.Count} diagnostic(s)";

    public string? LastError
    {
        get => _lastError;
        private set
        {
            if (_lastError == value)
            {
                return;
            }

            _lastError = value;
            OnPropertyChanged();
        }
    }

    public async Task LintWorkspaceAsync(
        LintWorkspaceRequest request,
        CancellationToken cancellationToken)
    {
        LastError = null;
        try
        {
            LintResult = await _applicationService.LintWorkspaceAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            LastError = exception.Message;
        }
    }

    public async Task TraceMenuIconSourceAsync(
        UiTraceRequest request,
        CancellationToken cancellationToken)
    {
        LastError = null;
        try
        {
            UiTraceResult = await _applicationService.TraceMenuIconSourceAsync(
                request,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            LastError = exception.Message;
        }
    }

    private void RefreshDiagnostics()
    {
        Diagnostics.Clear();
        if (LintResult is not null)
        {
            foreach (var diagnostic in LintResult.Diagnostics)
            {
                Diagnostics.Add(DiagnosticRow.From(diagnostic));
            }
        }

        if (UiTraceResult is not null)
        {
            foreach (var diagnostic in UiTraceResult.Diagnostics)
            {
                Diagnostics.Add(DiagnosticRow.From(diagnostic));
            }
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed record DiagnosticRow(
    string Code,
    DiagnosticSeverity Severity,
    string Location,
    string Remediation)
{
    internal static DiagnosticRow From(Diagnostic diagnostic) =>
        new(
            diagnostic.Code,
            diagnostic.Severity,
            diagnostic.Location,
            diagnostic.RemediationHint);
}
