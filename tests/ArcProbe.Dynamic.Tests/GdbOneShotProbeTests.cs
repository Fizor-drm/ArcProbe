using ArcProbe.Adapters.Gdb;
using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Contracts;
using ArcProbe.DynamicProbe;
using ArcProbe.Tests.Synthetic.Gdb;

namespace ArcProbe.Dynamic.Tests;

public sealed class GdbOneShotProbeTests
{
    private static readonly string[] DefaultRegisters =
    [
        "r0", "r1", "r2", "r3", "r4", "r5", "r6", "r7",
        "r8", "r9", "r10", "r11", "r12", "sp", "lr", "pc", "cpsr",
    ];

    [Fact]
    public async Task CaptureAsync_NormalHit_CapturesHitAndCleansUpInRequiredOrder()
    {
        await using var server = new MockGdbMiServer(
            new MockGdbMiServerOptions(MockGdbMiScenario.NormalHit));
        var (adapter, probe) = CreateAdapterAndProbe(server);

        var result = await probe.CaptureAsync(CreateSpec(), CancellationToken.None);

        var hit = Assert.Single(result.Hits);
        Assert.Equal(0, hit.HitIndex);
        Assert.Equal(Address3DS.FromUInt32(0x00401001), hit.CallerLr);
        Assert.Equal(Address3DS.FromUInt32(0x20000100), hit.ReturnRegisterR0);
        Assert.Equal("0x20000100", hit.EntryRegisters["r0"]);
        Assert.Equal("0x0ffff000", hit.EntryRegisters["sp"]);
        Assert.Equal("0x60000030", hit.EntryRegisters["cpsr"]);
        Assert.Contains(
            result.Diagnostics,
            diagnostic => diagnostic.Code == "GDB_MEMORY_CAPTURE" &&
                          diagnostic.Actual.Contains("00112233", StringComparison.Ordinal));
        Assert.True(result.DetachedCleanly);

        var processSpecification = Assert.IsType<ArcProbe.Adapters.Processes.ProcessSpec>(
            server.ProcessSpecification);
        Assert.Equal("arm-none-eabi-gdb.exe", processSpecification.ExecutablePath);
        Assert.Equal(["--interpreter=mi3", "-nx"], processSpecification.Arguments);

        AssertCleanupLifecycle(server, expectedDetachedCleanly: true);
        await adapter.CleanupAsync();
        await adapter.DisposeAsync();
        Assert.Single(
            server.Commands,
            command => command.EndsWith("-break-delete", StringComparison.Ordinal));
        Assert.Single(
            server.Commands,
            command => command.EndsWith("-target-detach", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CaptureAsync_TimeoutBeforeHit_CleansUpAndReturnsDiagnostic()
    {
        await using var server = new MockGdbMiServer(
            new MockGdbMiServerOptions(MockGdbMiScenario.Timeout));
        var (_, probe) = CreateAdapterAndProbe(server, TimeSpan.FromMilliseconds(100));

        var result = await probe.CaptureAsync(CreateSpec(), CancellationToken.None);

        Assert.Empty(result.Hits);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "GDB_TIMEOUT");
        Assert.True(result.DetachedCleanly);
        AssertCleanupLifecycle(server, expectedDetachedCleanly: true);
    }

    [Fact]
    public async Task CaptureAsync_SpecTimeoutOverridesTheProbeDefault()
    {
        await using var server = new MockGdbMiServer(
            new MockGdbMiServerOptions(MockGdbMiScenario.Timeout));
        var (_, probe) = CreateAdapterAndProbe(server, TimeSpan.FromSeconds(10));

        var result = await probe.CaptureAsync(
            CreateSpec(timeout: TimeSpan.FromMilliseconds(100)),
            CancellationToken.None);

        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "GDB_TIMEOUT");
        Assert.True(result.DetachedCleanly);
        AssertCleanupLifecycle(server, expectedDetachedCleanly: true);
    }

    [Fact]
    public async Task CaptureAsync_ReturnCapture_UsesTemporaryLrBreakpointAndCapturesR0()
    {
        await using var server = new MockGdbMiServer(
            new MockGdbMiServerOptions(MockGdbMiScenario.NormalReturnHit));
        var (_, probe) = CreateAdapterAndProbe(server);

        var result = await probe.CaptureAsync(CreateSpec(captureReturn: true), CancellationToken.None);

        var hit = Assert.Single(result.Hits);
        Assert.Equal(Address3DS.FromUInt32(0x20000100), hit.ReturnRegisterR0);
        Assert.Contains(
            server.Commands,
            command => command.EndsWith("-break-insert -f -t *$lr", StringComparison.Ordinal));
        Assert.True(result.DetachedCleanly);
        AssertCleanupLifecycle(server, expectedDetachedCleanly: true);
    }

    [Fact]
    public async Task CaptureAsync_TargetTermination_CleansUpAndReturnsDiagnostic()
    {
        await using var server = new MockGdbMiServer(
            new MockGdbMiServerOptions(MockGdbMiScenario.TargetTerminated));
        var (_, probe) = CreateAdapterAndProbe(server);

        var result = await probe.CaptureAsync(CreateSpec(), CancellationToken.None);

        Assert.Empty(result.Hits);
        Assert.Contains(
            result.Diagnostics,
            diagnostic => diagnostic.Code == "GDB_TARGET_TERMINATED");
        Assert.True(result.DetachedCleanly);
        AssertCleanupLifecycle(server, expectedDetachedCleanly: true);
    }

    [Fact]
    public async Task CaptureAsync_MissingDetachAcknowledgement_ReportsUncleanDetach()
    {
        await using var server = new MockGdbMiServer(
            new MockGdbMiServerOptions(
                MockGdbMiScenario.NormalHit,
                AcknowledgeDetach: false));
        var (_, probe) = CreateAdapterAndProbe(server);

        var result = await probe.CaptureAsync(CreateSpec(), CancellationToken.None);

        Assert.False(result.DetachedCleanly);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "GDB_DETACH_FAILED");
        AssertCleanupLifecycle(server, expectedDetachedCleanly: false);
    }

    [Fact]
    public async Task CaptureAsync_BreakpointDeleteFailure_MarksCleanupUnclean()
    {
        await using var server = new MockGdbMiServer(
            new MockGdbMiServerOptions(
                MockGdbMiScenario.NormalHit,
                FailBreakDelete: true));
        var (adapter, probe) = CreateAdapterAndProbe(server);

        var result = await probe.CaptureAsync(CreateSpec(), CancellationToken.None);

        Assert.False(result.DetachedCleanly);
        Assert.False(adapter.BreakpointsDeletedCleanly);
        Assert.True(adapter.DetachAcknowledged);
        Assert.False(adapter.DetachedCleanly);
        Assert.Contains(
            result.Diagnostics,
            diagnostic => diagnostic.Code == "GDB_CLEANUP_FAILED" &&
                          diagnostic.Severity == ArcProbe.Domain.Diagnostics.DiagnosticSeverity.Error);
        Assert.Contains(
            result.Diagnostics,
            diagnostic => diagnostic.Code == "GDB_CLEANUP_DIAGNOSTIC" &&
                          diagnostic.Actual.Contains("breakpoint deletion", StringComparison.OrdinalIgnoreCase));
        AssertCleanupLifecycle(server, expectedDetachedCleanly: true);
    }

    [Fact]
    public async Task CaptureAsync_CallerCancellation_UsesSameCleanupPath()
    {
        await using var server = new MockGdbMiServer(
            new MockGdbMiServerOptions(
                MockGdbMiScenario.Timeout));
        var (_, probe) = CreateAdapterAndProbe(server, TimeSpan.FromSeconds(10));
        using var cancellationSource = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => probe.CaptureAsync(CreateSpec(), cancellationSource.Token));

        AssertCleanupLifecycle(server, expectedDetachedCleanly: true);
    }

    [Fact]
    public async Task CaptureAsync_ProcessTerminationFailureAfterDetach_BlocksSuccessfulResult()
    {
        await using var server = new MockGdbMiServer(
            new MockGdbMiServerOptions(
                MockGdbMiScenario.NormalHit,
                FailProcessTermination: true));
        var (adapter, probe) = CreateAdapterAndProbe(server);

        var exception = await Assert.ThrowsAsync<GdbOneShotProbeException>(
            () => probe.CaptureAsync(CreateSpec(), CancellationToken.None));

        Assert.Contains("GDB cleanup failed", exception.Message, StringComparison.Ordinal);
        Assert.False(adapter.DetachedCleanly);
        Assert.True(adapter.CleanupCompleted);
        Assert.Contains(
            adapter.GetCleanupDiagnostics(),
            diagnostic => diagnostic.Contains("Process termination failed", StringComparison.Ordinal));
        Assert.True(server.ProcessTerminationFailed);
        AssertCleanupLifecycle(
            server,
            expectedDetachedCleanly: true,
            expectedTerminationEvent: "process-termination-failed");
    }

    [Fact]
    public async Task CaptureAsync_OversizedStdoutLine_FailsTypedAndCleansUp()
    {
        await using var server = new MockGdbMiServer(
            new MockGdbMiServerOptions(MockGdbMiScenario.OversizedOutputLine));
        var (_, probe) = CreateAdapterAndProbe(
            server,
            maximumStandardOutputBytes: 128,
            cleanupTimeout: TimeSpan.FromMilliseconds(50));

        var exception = await Assert.ThrowsAsync<AggregateException>(
            () => probe.CaptureAsync(CreateSpec(), CancellationToken.None));

        var primary = Assert.Single(
            exception.InnerExceptions.OfType<GdbMiAdapterException>());
        var cleanup = Assert.Single(
            exception.InnerExceptions.OfType<GdbOneShotProbeException>());
        Assert.Equal(GdbMiAdapterFailureKind.OutputLimitExceeded, primary.FailureKind);
        Assert.Contains("raw stdout line", primary.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            cleanup.Diagnostics,
            diagnostic => diagnostic.Code == "GDB_CLEANUP_DIAGNOSTIC");
        Assert.Equal(128, server.ProcessSpecification?.MaxCapturedBytes);
        Assert.True(server.ProcessTerminationRequested);
        AssertCleanupLifecycle(server, expectedDetachedCleanly: true);
    }

    [Fact]
    public async Task CaptureAsync_ExcessBufferedAsyncEvents_FailsTypedAndCleansUp()
    {
        await using var server = new MockGdbMiServer(
            new MockGdbMiServerOptions(MockGdbMiScenario.ExcessAsyncOutput));
        var (_, probe) = CreateAdapterAndProbe(
            server,
            maximumStandardOutputBytes: 4096,
            maximumBufferedEventBytes: 96,
            cleanupTimeout: TimeSpan.FromMilliseconds(50));

        var exception = await Assert.ThrowsAsync<AggregateException>(
            () => probe.CaptureAsync(CreateSpec(), CancellationToken.None));

        var primary = Assert.Single(
            exception.InnerExceptions.OfType<GdbMiAdapterException>());
        var cleanup = Assert.Single(
            exception.InnerExceptions.OfType<GdbOneShotProbeException>());
        Assert.Equal(GdbMiAdapterFailureKind.OutputLimitExceeded, primary.FailureKind);
        Assert.Contains("async event", primary.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            cleanup.Diagnostics,
            diagnostic => diagnostic.Code == "GDB_CLEANUP_DIAGNOSTIC");
        Assert.True(server.ProcessTerminationRequested);
        AssertCleanupLifecycle(server, expectedDetachedCleanly: true);
    }

    [Fact]
    public async Task CaptureAsync_PartiallyEstablishedSession_CleansUpAndTerminatesProcess()
    {
        await using var server = new MockGdbMiServer(
            new MockGdbMiServerOptions(
                MockGdbMiScenario.NormalHit,
                FailTargetSelection: true));
        var (_, probe) = CreateAdapterAndProbe(server);

        await Assert.ThrowsAsync<GdbMiAdapterException>(
            () => probe.CaptureAsync(CreateSpec(), CancellationToken.None));

        AssertCleanupLifecycle(server, expectedDetachedCleanly: true);
    }

    private static (GdbMiAdapter Adapter, GdbOneShotProbe Probe) CreateAdapterAndProbe(
        MockGdbMiServer server,
        TimeSpan? timeout = null,
        int maximumStandardOutputBytes = GdbMiAdapter.DefaultMaximumStandardOutputBytes,
        int maximumBufferedEventBytes = GdbMiAdapter.DefaultMaximumBufferedEventBytes,
        int maximumBufferedEventCount = GdbMiAdapter.DefaultMaximumBufferedEventCount,
        TimeSpan? cleanupTimeout = null)
    {
        var adapter = new GdbMiAdapter(
            "arm-none-eabi-gdb.exe",
            "localhost",
            24689,
            server,
            cleanupTimeout: cleanupTimeout ?? TimeSpan.FromSeconds(1),
            maximumStandardOutputBytes: maximumStandardOutputBytes,
            maximumBufferedEventBytes: maximumBufferedEventBytes,
            maximumBufferedEventCount: maximumBufferedEventCount);
        return (adapter, new GdbOneShotProbe(adapter, timeout ?? TimeSpan.FromSeconds(5)));
    }

    private static ProbeSpec CreateSpec(
        bool captureReturn = false,
        TimeSpan? timeout = null)
    {
        return new ProbeSpec(
            Address3DS.FromUInt32(0x004EBA0C),
            ProbeInstructionSet.Arm,
            "$r0 == 1",
            maxHits: 1,
            DefaultRegisters,
            [new MemoryDumpSpec("*($r0)@16", 16)],
            captureReturn,
            timeout);
    }

    private static void AssertCleanupLifecycle(
        MockGdbMiServer server,
        bool expectedDetachedCleanly,
        string expectedTerminationEvent = "process-terminated")
    {
        var lifecycle = server.Lifecycle;
        var breakDeleteIndex = lifecycle.ToList().FindIndex(
            entry => entry.StartsWith("command:", StringComparison.Ordinal) &&
                     entry.EndsWith("-break-delete", StringComparison.Ordinal));
        var detachIndex = lifecycle.ToList().FindIndex(
            entry => entry.StartsWith("command:", StringComparison.Ordinal) &&
                     entry.EndsWith("-target-detach", StringComparison.Ordinal));
        var terminationIndex = lifecycle.ToList().IndexOf(expectedTerminationEvent);

        Assert.True(breakDeleteIndex >= 0, "The cleanup did not send -break-delete.");
        Assert.True(detachIndex > breakDeleteIndex, "-target-detach did not follow -break-delete.");
        Assert.True(terminationIndex > detachIndex, "Process termination did not follow detach.");
        Assert.True(server.ProcessTerminationRequested);
        Assert.Equal(expectedDetachedCleanly, server.DetachAcknowledged);
    }
}
