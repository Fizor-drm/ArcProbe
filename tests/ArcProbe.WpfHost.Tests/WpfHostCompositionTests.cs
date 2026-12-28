using ArcProbe.Application.Requests;
using ArcProbe.Application.UseCases;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Ui;
using ArcProbe.WpfHost;

namespace ArcProbe.WpfHost.Tests;

public sealed class WpfHostCompositionTests
{
    [Fact]
    public async Task FirstTabViewModelDisplaysApplicationResultsFromInjectedService()
    {
        var lintDiagnostic = new Diagnostic(
            "L5-LINT-001",
            DiagnosticSeverity.Warning,
            "mod/cfg.bin#0x18",
            "aligned offset",
            "unaligned offset",
            "Align the value to 16 bytes.");
        var uiDiagnostic = new Diagnostic(
            "L5-UI-001",
            DiagnosticSeverity.Error,
            "menu.xi#cell(2,3)",
            "opaque cell",
            "transparent cell",
            "Fill the referenced cell.");
        var lintResult = DiagnosticResult.From(
            TimeSpan.FromMilliseconds(12),
            [lintDiagnostic]);
        var uiTraceResult = new UiTraceResult(
            "icon.xi",
            null,
            [],
            [],
            [uiDiagnostic]);
        var application = new FakeApplicationService(lintResult, uiTraceResult);
        var composition = new WpfHostComposition(application);
        var viewModel = composition.CreateMainViewModel();
        var lintRequest = new LintWorkspaceRequest(
            "profile.json",
            "mod.fa");
        var uiTraceRequest = new UiTraceRequest(
            "profile.json",
            "icon.xi");

        await viewModel.LintWorkspaceAsync(lintRequest, CancellationToken.None);
        await viewModel.TraceMenuIconSourceAsync(uiTraceRequest, CancellationToken.None);

        Assert.Same(lintRequest, application.LintRequest);
        Assert.Same(uiTraceRequest, application.UiTraceRequest);
        var displayedLintResult = Assert.IsType<DiagnosticResult>(viewModel.LintResult);
        var displayedUiTraceResult = Assert.IsType<UiTraceResult>(viewModel.UiTraceResult);
        Assert.Same(lintResult, displayedLintResult);
        Assert.Same(uiTraceResult, displayedUiTraceResult);
        Assert.Equal("PASS", displayedLintResult.Status);
        Assert.Equal("icon.xi", displayedUiTraceResult.RequestedTextureName);
        Assert.Collection(
            viewModel.Diagnostics,
            row =>
            {
                Assert.Equal(lintDiagnostic.Code, row.Code);
                Assert.Equal(lintDiagnostic.Severity, row.Severity);
                Assert.Equal(lintDiagnostic.Location, row.Location);
                Assert.Equal(lintDiagnostic.RemediationHint, row.Remediation);
            },
            row =>
            {
                Assert.Equal(uiDiagnostic.Code, row.Code);
                Assert.Equal(uiDiagnostic.Severity, row.Severity);
                Assert.Equal(uiDiagnostic.Location, row.Location);
                Assert.Equal(uiDiagnostic.RemediationHint, row.Remediation);
            });
    }

    private sealed class FakeApplicationService(
        DiagnosticResult lintResult,
        UiTraceResult uiTraceResult) : IArcProbeApplicationService
    {
        public LintWorkspaceRequest? LintRequest { get; private set; }

        public UiTraceRequest? UiTraceRequest { get; private set; }

        public Task<DiagnosticResult> LintWorkspaceAsync(
            LintWorkspaceRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LintRequest = request;
            return Task.FromResult(lintResult);
        }

        public Task<UiTraceResult> TraceMenuIconSourceAsync(
            UiTraceRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            UiTraceRequest = request;
            return Task.FromResult(uiTraceResult);
        }
    }
}
