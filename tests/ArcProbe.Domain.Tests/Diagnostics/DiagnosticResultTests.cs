using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Domain.Tests.Diagnostics;

public sealed class DiagnosticResultTests
{
    [Fact]
    public void ErrorDiagnosticSetsFailedSummary()
    {
        var result = DiagnosticResult.From(
            TimeSpan.FromMilliseconds(12),
            [new Diagnostic("L5-T2B-ALIGN-001", DiagnosticSeverity.Error,
                "memory://fixture#0x10", "offset % 16 == 0", "0x11", "add padding")]);

        Assert.Equal("FAILED", result.Status);
        Assert.Equal(1, result.ErrorCount);
        Assert.Equal(0, result.WarningCount);
    }

    [Fact]
    public void FromCountsWarningsAndIgnoresInformationalDiagnostics()
    {
        var result = DiagnosticResult.From(
            TimeSpan.FromMilliseconds(42),
            [
                new Diagnostic("L5-PAD-001", DiagnosticSeverity.Warning, "memory://fixture#0x20", "0xFF", "0x00", "use 0xFF"),
                new Diagnostic("L5-INFO-001", DiagnosticSeverity.Info, "memory://fixture#0x30", "known extension", "present", "none"),
            ]);

        Assert.Equal("PASS", result.Status);
        Assert.Equal(0, result.ErrorCount);
        Assert.Equal(1, result.WarningCount);
        Assert.Equal(42, result.ElapsedMs);
    }

    [Fact]
    public void FromCopiesDiagnosticsWithoutMutatingTheInputList()
    {
        var diagnostic = new Diagnostic("L5-TEST-001", DiagnosticSeverity.Error, "memory://fixture#0x0", "expected", "actual", "hint");
        var input = new List<Diagnostic> { diagnostic };

        var result = DiagnosticResult.From(TimeSpan.Zero, input);
        input.Clear();

        Assert.Equal(diagnostic, Assert.Single(result.Diagnostics));
        Assert.Equal(1, result.ErrorCount);
    }

    [Fact]
    public void FromReturnsImmutableDiagnosticCollection()
    {
        var result = DiagnosticResult.From(TimeSpan.Zero, []);

        var collection = Assert.IsAssignableFrom<ICollection<Diagnostic>>(result.Diagnostics);

        Assert.True(collection.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => collection.Add(
            new Diagnostic("L5-TEST-001", DiagnosticSeverity.Info, "memory://fixture#0x0", "expected", "actual", "hint")));
    }
}
