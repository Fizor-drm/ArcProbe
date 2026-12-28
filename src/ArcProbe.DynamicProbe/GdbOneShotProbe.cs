using System.Globalization;
using System.Runtime.ExceptionServices;
using ArcProbe.Adapters.Gdb;
using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.DynamicProbe;

public sealed class GdbOneShotProbe : IDynamicProbe
{
    private static readonly IReadOnlyDictionary<string, int> RegisterNumbers =
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["r0"] = 0,
            ["r1"] = 1,
            ["r2"] = 2,
            ["r3"] = 3,
            ["r4"] = 4,
            ["r5"] = 5,
            ["r6"] = 6,
            ["r7"] = 7,
            ["r8"] = 8,
            ["r9"] = 9,
            ["r10"] = 10,
            ["r11"] = 11,
            ["r12"] = 12,
            ["sp"] = 13,
            ["lr"] = 14,
            ["pc"] = 15,
            ["cpsr"] = 25,
        };

    private static readonly string[] RequiredRegisters =
    [
        "r0", "r1", "r2", "r3", "r4", "r5", "r6", "r7",
        "r8", "r9", "r10", "r11", "r12", "sp", "lr", "pc", "cpsr",
    ];

    private readonly GdbMiAdapter _adapter;
    private readonly TimeSpan _timeout;

    public GdbOneShotProbe(GdbMiAdapter adapter, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        if (timeout is not null && timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "The timeout must be positive.");
        }

        _adapter = adapter;
        _timeout = timeout ?? TimeSpan.FromSeconds(30);
    }

    public async Task<ProbeCaptureResult> CaptureAsync(
        ProbeSpec spec,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ValidateSpec(spec);
        var timeout = spec.Timeout ?? _timeout;

        var hits = new List<ProbeCaptureHit>();
        var diagnostics = new List<Diagnostic>();
        OperationCanceledException? callerCancellation = null;
        Exception? operationFailure = null;
        Exception? cleanupFailure = null;
        var timedOut = false;

        using var timeoutSource = new CancellationTokenSource(timeout);
        using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutSource.Token);

        try
        {
            await _adapter.ConnectAsync(linkedSource.Token);
            await ExecuteCaptureAsync(
                spec,
                hits,
                diagnostics,
                linkedSource.Token);
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            callerCancellation = exception;
        }
        catch (OperationCanceledException) when (
            timeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            timedOut = true;
        }
        catch (GdbTargetTerminatedException exception)
        {
            diagnostics.Add(CreateDiagnostic(
                "GDB_TARGET_TERMINATED",
                DiagnosticSeverity.Error,
                "GDB/MI target",
                "Target remains attached through capture",
                exception.Message,
                "Restart the emulator target and retry the one-shot capture."));
        }
        catch (Exception exception)
        {
            operationFailure = exception;
        }
        finally
        {
            try
            {
                await _adapter.CleanupAsync();
            }
            catch (Exception exception)
            {
                cleanupFailure = exception;
            }
        }

        if (timedOut)
        {
            diagnostics.Add(CreateDiagnostic(
                "GDB_TIMEOUT",
                DiagnosticSeverity.Error,
                "GDB/MI capture",
                $"Breakpoint hit within {timeout.TotalMilliseconds:F0} ms",
                "No matching stop event arrived before the timeout.",
                "Confirm the target is running and the breakpoint condition can match."));
        }

        AppendCleanupDiagnostics(diagnostics);
        var cleanupIsUnhealthy =
            cleanupFailure is not null ||
            (_adapter.CleanupAttempted && !_adapter.DetachedCleanly);

        if (callerCancellation is not null)
        {
            if (cleanupIsUnhealthy)
            {
                throw new AggregateException(
                    "Capture cancellation completed, but GDB cleanup failed.",
                    callerCancellation,
                    CreateCleanupFailure("GDB cleanup failed after capture cancellation.", cleanupFailure, diagnostics));
            }

            throw new OperationCanceledException(
                "GDB one-shot capture was canceled after cleanup completed.",
                callerCancellation,
                cancellationToken);
        }

        if (operationFailure is not null)
        {
            if (cleanupIsUnhealthy)
            {
                throw new AggregateException(
                    "GDB capture and cleanup both failed.",
                    operationFailure,
                    CreateCleanupFailure("GDB cleanup failed after capture failure.", cleanupFailure, diagnostics));
            }

            ExceptionDispatchInfo.Capture(operationFailure).Throw();
        }

        if (cleanupFailure is not null)
        {
            throw CreateCleanupFailure("GDB cleanup failed after capture.", cleanupFailure, diagnostics);
        }

        return new ProbeCaptureResult(
            spec.TargetAddress,
            symbolName: null,
            _adapter.DetachedCleanly,
            hits,
            diagnostics);
    }

    private async Task ExecuteCaptureAsync(
        ProbeSpec spec,
        List<ProbeCaptureHit> hits,
        List<Diagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        var forceMode = spec.InstructionSet == ProbeInstructionSet.Thumb ? "thumb" : "arm";
        await _adapter.SendCommandAsync(
            new GdbMiCommand("-gdb-set", "arm", "force-mode", forceMode),
            cancellationToken);

        var mainBreakpointResponse = await _adapter.SendCommandAsync(
            GdbMiCommand.BreakInsert($"*0x{spec.TargetAddress.Value:X8}"),
            cancellationToken);
        var mainBreakpoint = ReadBreakpointNumber(mainBreakpointResponse, "main breakpoint");

        if (!string.IsNullOrWhiteSpace(spec.Condition))
        {
            await _adapter.SendCommandAsync(
                GdbMiCommand.BreakCondition(mainBreakpoint, spec.Condition),
                cancellationToken);
        }

        await _adapter.SendCommandAsync(GdbMiCommand.ContinueExecution(), cancellationToken);
        while (hits.Count < spec.MaxHits)
        {
            var stop = await ReadStopAsync(cancellationToken);
            var reason = stop.GetString("reason") ?? "unknown";
            if (IsTargetTermination(reason))
            {
                throw new GdbTargetTerminatedException(stop.RawText);
            }

            if (reason != "breakpoint-hit")
            {
                throw new GdbMiAdapterException(
                    GdbMiAdapterFailureKind.ProtocolError,
                    $"The GDB/MI probe received an unexpected stop reason '{reason}'.",
                    "-exec-continue",
                    stop);
            }

            var hitBreakpoint = ParseBreakpointNumber(stop);
            if (hitBreakpoint != mainBreakpoint)
            {
                throw new GdbMiAdapterException(
                    GdbMiAdapterFailureKind.ProtocolError,
                    $"The GDB/MI probe stopped at breakpoint {hitBreakpoint} instead of {mainBreakpoint}.",
                    "-exec-continue",
                    stop);
            }

            var timestamp = DateTimeOffset.UtcNow;
            var entryRegisters = await CaptureRegistersAsync(
                RequiredRegisters.Concat(spec.Registers),
                requireCompletePlan: true,
                cancellationToken);
            await CaptureMemoryAsync(spec.MemoryDumps, diagnostics, cancellationToken);

            var returnRegisterR0 = entryRegisters["r0"];
            if (spec.CaptureReturn)
            {
                returnRegisterR0 = await CaptureReturnAsync(cancellationToken);
            }

            hits.Add(new ProbeCaptureHit(
                hits.Count,
                timestamp,
                ParseAddress(entryRegisters["lr"], "lr"),
                entryRegisters,
                ParseAddress(returnRegisterR0, "return r0"),
                heapContext: null));

            if (hits.Count < spec.MaxHits)
            {
                await _adapter.SendCommandAsync(GdbMiCommand.ContinueExecution(), cancellationToken);
            }
        }
    }

    private async Task<GdbMiResponse> ReadStopAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var response = await _adapter.ReadEventAsync(cancellationToken);
            if (response.Kind == GdbMiRecordKind.ExecutionAsync &&
                response.RecordClass == "stopped")
            {
                return response;
            }
        }
    }

    private async Task<IReadOnlyDictionary<string, string>> CaptureRegistersAsync(
        IEnumerable<string> requestedRegisters,
        bool requireCompletePlan,
        CancellationToken cancellationToken)
    {
        var requested = requestedRegisters
            .Select(register => register.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (requested.Any(string.IsNullOrEmpty))
        {
            throw new ArgumentException("Register names cannot be empty.", nameof(requestedRegisters));
        }

        var numberedRegisters = requested
            .Where(RegisterNumbers.ContainsKey)
            .Select(register => RegisterNumbers[register])
            .Distinct()
            .Order()
            .ToArray();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (numberedRegisters.Length > 0)
        {
            var arguments = new string[numberedRegisters.Length + 1];
            arguments[0] = "x";
            for (var index = 0; index < numberedRegisters.Length; index++)
            {
                arguments[index + 1] = numberedRegisters[index].ToString(CultureInfo.InvariantCulture);
            }

            var response = await _adapter.SendCommandAsync(
                new GdbMiCommand("-data-list-register-values", arguments),
                cancellationToken);
            var capturedNumbers = response.GetRegisterValues()
                .ToDictionary(value => value.Number, value => value.Value);
            foreach (var (name, number) in RegisterNumbers)
            {
                if (!numberedRegisters.Contains(number))
                {
                    continue;
                }

                if (!capturedNumbers.TryGetValue(number, out var value))
                {
                    throw new GdbMiAdapterException(
                        GdbMiAdapterFailureKind.ProtocolError,
                        $"GDB/MI did not return register '{name}' ({number}).",
                        "-data-list-register-values",
                        response);
                }

                values.Add(name, value);
            }
        }

        foreach (var register in requested.Where(name => !RegisterNumbers.ContainsKey(name)))
        {
            if (!register.All(character => char.IsAsciiLetterOrDigit(character) || character == '_'))
            {
                throw new ArgumentException($"Invalid register name '{register}'.", nameof(requestedRegisters));
            }

            var response = await _adapter.SendCommandAsync(
                new GdbMiCommand("-data-evaluate-expression", $"${register}"),
                cancellationToken);
            var value = response.GetString("value")
                ?? throw new GdbMiAdapterException(
                    GdbMiAdapterFailureKind.ProtocolError,
                    $"GDB/MI did not return a value for register '{register}'.",
                    "-data-evaluate-expression",
                    response);
            values.Add(register, value);
        }

        foreach (var required in requireCompletePlan ? RequiredRegisters : Array.Empty<string>())
        {
            if (!values.ContainsKey(required))
            {
                throw new GdbMiAdapterException(
                    GdbMiAdapterFailureKind.ProtocolError,
                    $"The required register '{required}' was not captured.",
                    "-data-list-register-values",
                    response: null);
            }
        }

        return values;
    }

    private async Task CaptureMemoryAsync(
        IReadOnlyList<MemoryDumpSpec> memoryDumps,
        List<Diagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        foreach (var memoryDump in memoryDumps)
        {
            try
            {
                var response = await _adapter.SendCommandAsync(
                    new GdbMiCommand(
                        "-data-read-memory-bytes",
                        memoryDump.Expression,
                        memoryDump.ByteCount.ToString(CultureInfo.InvariantCulture)),
                    cancellationToken);
                var bytes = response.GetMemoryValues()
                    .SelectMany(memory => memory.Bytes)
                    .Take(memoryDump.ByteCount)
                    .ToArray();
                if (bytes.Length == memoryDump.ByteCount)
                {
                    diagnostics.Add(CreateDiagnostic(
                        "GDB_MEMORY_CAPTURE",
                        DiagnosticSeverity.Info,
                        memoryDump.Expression,
                        $"{memoryDump.ByteCount} bytes",
                        Convert.ToHexString(bytes).ToLowerInvariant(),
                        "Use the captured bytes with the target-specific heap context analysis."));
                }
                else
                {
                    diagnostics.Add(CreateDiagnostic(
                        "GDB_MEMORY_CAPTURE_FAILED",
                        DiagnosticSeverity.Error,
                        memoryDump.Expression,
                        $"{memoryDump.ByteCount} bytes",
                        $"{bytes.Length} bytes returned",
                        "Check that the memory range is readable at the breakpoint hit."));
                }
            }
            catch (GdbMiAdapterException exception) when (
                exception.FailureKind == GdbMiAdapterFailureKind.CommandFailed)
            {
                diagnostics.Add(CreateDiagnostic(
                    "GDB_MEMORY_CAPTURE_FAILED",
                    DiagnosticSeverity.Error,
                    memoryDump.Expression,
                    $"{memoryDump.ByteCount} bytes",
                    exception.Message,
                    "Check that the memory expression is valid and readable at the hit."));
            }
        }
    }

    private async Task<string> CaptureReturnAsync(CancellationToken cancellationToken)
    {
        var returnBreakpointResponse = await _adapter.SendCommandAsync(
            GdbMiCommand.BreakInsert("*$lr", temporary: true),
            cancellationToken);
        var returnBreakpoint = ReadBreakpointNumber(
            returnBreakpointResponse,
            "temporary return breakpoint");
        await _adapter.SendCommandAsync(GdbMiCommand.ContinueExecution(), cancellationToken);
        var stop = await ReadStopAsync(cancellationToken);
        var reason = stop.GetString("reason") ?? "unknown";
        if (IsTargetTermination(reason))
        {
            throw new GdbTargetTerminatedException(stop.RawText);
        }

        if (reason != "breakpoint-hit" || ParseBreakpointNumber(stop) != returnBreakpoint)
        {
            throw new GdbMiAdapterException(
                GdbMiAdapterFailureKind.ProtocolError,
                "The temporary return breakpoint did not produce the expected stop.",
                "-exec-continue",
                stop);
        }

        var returnRegisters = await CaptureRegistersAsync(
            ["r0"],
            requireCompletePlan: false,
            cancellationToken);
        return returnRegisters["r0"];
    }

    private void AppendCleanupDiagnostics(List<Diagnostic> diagnostics)
    {
        var cleanupSeverity = _adapter.DetachedCleanly && _adapter.TerminationFailure is null
            ? DiagnosticSeverity.Warning
            : DiagnosticSeverity.Error;
        foreach (var cleanupDiagnostic in _adapter.GetCleanupDiagnostics())
        {
            diagnostics.Add(CreateDiagnostic(
                "GDB_CLEANUP_DIAGNOSTIC",
                cleanupSeverity,
                "GDB/MI cleanup",
                "Breakpoint deletion, target detach, and process termination",
                cleanupDiagnostic,
                "Inspect the emulator connection and GDB process before retrying."));
        }

        if (!_adapter.CleanupAttempted)
        {
            return;
        }

        if (!_adapter.DetachAcknowledged)
        {
            diagnostics.Add(CreateDiagnostic(
                "GDB_DETACH_FAILED",
                DiagnosticSeverity.Error,
                "GDB/MI cleanup",
                "-target-detach acknowledgement",
                "No successful detach result was received.",
                "Verify that the emulator target has stopped before continuing."));
        }
        else if (!_adapter.DetachedCleanly)
        {
            diagnostics.Add(CreateDiagnostic(
                "GDB_CLEANUP_FAILED",
                DiagnosticSeverity.Error,
                "GDB/MI cleanup",
                "Breakpoint deletion, target detach, and process termination",
                "One or more GDB cleanup operations did not complete successfully.",
                "Inspect the GDB cleanup diagnostics and restart the target before retrying."));
        }
    }

    private static GdbOneShotProbeException CreateCleanupFailure(
        string message,
        Exception? cleanupFailure,
        IReadOnlyList<Diagnostic> diagnostics) =>
        new(message, cleanupFailure, diagnostics);

    private static int ReadBreakpointNumber(GdbMiResponse response, string description)
    {
        var number = response.GetTuple("bkpt")?.GetString("number");
        if (number is null ||
            !int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ||
            parsed <= 0)
        {
            throw new GdbMiAdapterException(
                GdbMiAdapterFailureKind.ProtocolError,
                $"GDB/MI did not return a number for the {description}.",
                "-break-insert",
                response);
        }

        return parsed;
    }

    private static int ParseBreakpointNumber(GdbMiResponse response)
    {
        var number = response.GetString("bkptno");
        if (number is null ||
            !int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
        {
            throw new GdbMiAdapterException(
                GdbMiAdapterFailureKind.ProtocolError,
                "The GDB/MI breakpoint stop event did not include a breakpoint number.",
                "-exec-continue",
                response);
        }

        return parsed;
    }

    private static Address3DS ParseAddress(string value, string description)
    {
        var text = value.Trim();
        uint address;
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (!uint.TryParse(
                    text.AsSpan(2),
                    NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture,
                    out address))
            {
                throw new GdbMiAdapterException(
                    GdbMiAdapterFailureKind.ProtocolError,
                    $"The captured {description} value '{value}' is not a 32-bit address.",
                    "-data-list-register-values",
                    response: null);
            }
        }
        else if (!uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out address))
        {
            throw new GdbMiAdapterException(
                GdbMiAdapterFailureKind.ProtocolError,
                $"The captured {description} value '{value}' is not a 32-bit address.",
                "-data-list-register-values",
                response: null);
        }

        return Address3DS.FromUInt32(address);
    }

    private static bool IsTargetTermination(string reason)
    {
        return reason is "exited" or "exited-normally" or "exited-signalled" or "process-exited";
    }

    private static void ValidateSpec(ProbeSpec spec)
    {
        if (spec.MaxHits <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(spec),
                spec.MaxHits,
                "The maximum hit count must be positive.");
        }

        foreach (var memoryDump in spec.MemoryDumps)
        {
            if (string.IsNullOrWhiteSpace(memoryDump.Expression))
            {
                throw new ArgumentException("Memory dump expressions cannot be empty.", nameof(spec));
            }

            if (memoryDump.ByteCount <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(spec),
                    memoryDump.ByteCount,
                    "Memory dump byte counts must be positive.");
            }
        }
    }

    private static Diagnostic CreateDiagnostic(
        string code,
        DiagnosticSeverity severity,
        string location,
        string expected,
        string actual,
        string remediationHint)
    {
        return new Diagnostic(code, severity, location, expected, actual, remediationHint);
    }

    private sealed class GdbTargetTerminatedException(string stopRecord)
        : Exception($"The target terminated during capture: {stopRecord}");
}
