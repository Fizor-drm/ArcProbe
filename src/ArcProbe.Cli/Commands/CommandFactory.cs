using System.CommandLine;
using System.CommandLine.Invocation;
using System.Globalization;
using ArcProbe.Application.Composition;
using ArcProbe.Application.Requests;
using ArcProbe.Application.UseCases;
using ArcProbe.Cli.Formatting;
using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Ui;

namespace ArcProbe.Cli.Commands;

public static class CommandFactory
{
    private const string DefaultProfilePath = "workspace.profile.json";
    private const string UsageErrorCode = "L5-CLI-001";

    public static RootCommand CreateRootCommand(ApplicationServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return CreateRootCommand((_, _) => Task.FromResult(services));
    }

    public static RootCommand CreateRootCommand(
        Func<string, CancellationToken, Task<ApplicationServices>> servicesFactory)
    {
        ArgumentNullException.ThrowIfNull(servicesFactory);

        var formatter = new ResultFormatter();
        var root = new RootCommand("ArcProbe read-only workspace inspection CLI");
        var profileOption = new Option<string>(
            "--profile",
            () => DefaultProfilePath,
            "Path to the workspace profile JSON file.");
        root.AddGlobalOption(profileOption);

        root.AddCommand(CreateLintCommand(servicesFactory, profileOption, formatter));
        root.AddCommand(CreateXrefCommand(servicesFactory, profileOption, formatter));
        root.AddCommand(CreateUiTraceCommand(servicesFactory, profileOption, formatter));
        root.AddCommand(CreateStaticCommand(servicesFactory, profileOption, formatter));
        root.AddCommand(CreateProbeCommand(servicesFactory, profileOption, formatter));
        return root;
    }

    private static Command CreateLintCommand(
        Func<string, CancellationToken, Task<ApplicationServices>> servicesFactory,
        Option<string> profileOption,
        ResultFormatter formatter)
    {
        var command = new Command("lint", "Inspect a workspace asset and emit diagnostics.");
        var targetOption = new Option<string>(
            "--target",
            "Target virtual path to inspect.");
        var ipsOption = new Option<string>(
            "--ips",
            "Optional IPS patch path supplied by the workspace workflow.");
        var formatOption = CreateFormatOption();
        command.AddOption(targetOption);
        command.AddOption(ipsOption);
        command.AddOption(formatOption);

        command.SetHandler(async context =>
        {
            if (!TryGetFormat(context, formatOption, out var format))
            {
                WriteUsageError(
                    context,
                    OutputFormat.Table,
                    "--format",
                    context.ParseResult.GetValueForOption(formatOption),
                    "Use json, table, or md.");
                return;
            }

            var target = context.ParseResult.GetValueForOption(targetOption);
            if (target is null)
            {
                WriteUsageError(context, format, "--target", null, "The --target option is required.");
                return;
            }

            var ips = context.ParseResult.GetValueForOption(ipsOption);
            var profile = GetProfilePath(context, profileOption);
            await ExecuteAsync(context, format, async cancellationToken =>
            {
                var services = await servicesFactory(profile, cancellationToken);
                var result = await services.LintWorkspace.ExecuteAsync(
                    new LintWorkspaceRequest(profile, target, ips),
                    services.BaseVfs,
                    cancellationToken);
                WriteResult(context, formatter.Format(result, format));
                return GetDiagnosticExitCode(result);
            });
        });

        return command;
    }

    private static Command CreateXrefCommand(
        Func<string, CancellationToken, Task<ApplicationServices>> servicesFactory,
        Option<string> profileOption,
        ResultFormatter formatter)
    {
        var xrefCommand = new Command("xref", "Query and compare cross-reference graphs.");
        var compareCommand = new Command("compare", "Compare two IDs through the Application xref boundary.");
        var baseIdOption = new Option<string>("--id-base", "Baseline query ID.");
        var targetIdOption = new Option<string>("--id-target", "Target query ID.");
        var domainOption = new Option<string>("--domain", "Cross-reference domain.");
        var includeNativeTablesOption = new Option<bool>(
            "--include-native-tables",
            "Include native lookup-table edges in both queries.");
        var formatOption = CreateFormatOption();
        compareCommand.AddOption(baseIdOption);
        compareCommand.AddOption(targetIdOption);
        compareCommand.AddOption(domainOption);
        compareCommand.AddOption(includeNativeTablesOption);
        compareCommand.AddOption(formatOption);
        xrefCommand.AddCommand(compareCommand);

        compareCommand.SetHandler(async context =>
        {
            if (!TryGetFormat(context, formatOption, out var format))
            {
                WriteUsageError(
                    context,
                    OutputFormat.Table,
                    "--format",
                    context.ParseResult.GetValueForOption(formatOption),
                    "Use json, table, or md.");
                return;
            }

            var baseId = context.ParseResult.GetValueForOption(baseIdOption);
            var targetId = context.ParseResult.GetValueForOption(targetIdOption);
            var domain = context.ParseResult.GetValueForOption(domainOption);
            var missingOption = baseId is null
                ? "--id-base"
                : targetId is null
                    ? "--id-target"
                    : domain is null
                        ? "--domain"
                        : null;
            if (missingOption is not null)
            {
                WriteUsageError(context, format, missingOption, null, $"The {missingOption} option is required.");
                return;
            }

            var profile = GetProfilePath(context, profileOption);
            var includeNativeTables = context.ParseResult.GetValueForOption(includeNativeTablesOption);
            await ExecuteAsync(context, format, async cancellationToken =>
            {
                var services = await servicesFactory(profile, cancellationToken);
                var compare = services.CompareXref
                    ?? throw new InvalidOperationException("The xref diff query is not configured.");
                var result = await compare.ExecuteAsync(
                    new XrefQuery(baseId!, domain!, includeNativeTables),
                    new XrefQuery(targetId!, domain!, includeNativeTables),
                    cancellationToken);
                WriteResult(context, formatter.Format(result, format));
                return ExitCode.Success;
            });
        });

        return xrefCommand;
    }

    private static Command CreateUiTraceCommand(
        Func<string, CancellationToken, Task<ApplicationServices>> servicesFactory,
        Option<string> profileOption,
        ResultFormatter formatter)
    {
        var command = new Command("ui-trace", "Trace UI layouts and scripts that reference a texture.");
        var textureOption = new Option<string>(
            "--texture",
            "Texture name or CRC32 to trace.");
        var cellXOption = new Option<string>(
            "--cell-x",
            "Optional non-negative atlas cell X coordinate.");
        var cellYOption = new Option<string>(
            "--cell-y",
            "Optional non-negative atlas cell Y coordinate.");
        var compareIndependentOption = new Option<string>(
            "--compare-independent",
            "Optional independent IMGC texture used as a format and resolution baseline.");
        var formatOption = CreateFormatOption();
        command.AddOption(textureOption);
        command.AddOption(cellXOption);
        command.AddOption(cellYOption);
        command.AddOption(compareIndependentOption);
        command.AddOption(formatOption);

        command.SetHandler(async context =>
        {
            if (!TryGetFormat(context, formatOption, out var format))
            {
                WriteUsageError(
                    context,
                    OutputFormat.Table,
                    "--format",
                    context.ParseResult.GetValueForOption(formatOption),
                    "Use json, table, or md.");
                return;
            }

            var texture = context.ParseResult.GetValueForOption(textureOption);
            if (texture is null)
            {
                WriteUsageError(context, format, "--texture", null, "The --texture option is required.");
                return;
            }

            var cellXValue = context.ParseResult.GetValueForOption(cellXOption);
            var cellYValue = context.ParseResult.GetValueForOption(cellYOption);
            if ((cellXValue is null) != (cellYValue is null))
            {
                WriteUsageError(
                    context,
                    format,
                    "--cell-x/--cell-y",
                    cellXValue is null ? "--cell-y only" : "--cell-x only",
                    "Supply both cell coordinates together or omit both.",
                    ExitCode.EnvironmentError);
                return;
            }

            int? cellX = null;
            int? cellY = null;
            if (cellXValue is not null)
            {
                if (!int.TryParse(
                        cellXValue,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out var parsedCellX) ||
                    !int.TryParse(
                        cellYValue,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out var parsedCellY))
                {
                    WriteUsageError(
                        context,
                        format,
                        "--cell-x/--cell-y",
                        $"{cellXValue},{cellYValue}",
                        "Provide both cell coordinates as 32-bit integers.",
                        ExitCode.EnvironmentError);
                    return;
                }

                cellX = parsedCellX;
                cellY = parsedCellY;
            }

            var comparisonPath = context.ParseResult.GetValueForOption(compareIndependentOption);
            var profile = GetProfilePath(context, profileOption);
            await ExecuteAsync(context, format, async cancellationToken =>
            {
                var services = await servicesFactory(profile, cancellationToken);
                var request = new UiTraceRequest(
                    profile,
                    texture,
                    cellX,
                    cellY,
                    comparisonPath);
                var result = await services.TraceMenuIconSource.ExecuteAsync(
                    request,
                    cancellationToken);
                WriteResult(context, formatter.Format(result, format, request.CompareIndependentPath));
                return GetUiTraceExitCode(result);
            });
        });

        return command;
    }

    private static Command CreateStaticCommand(
        Func<string, CancellationToken, Task<ApplicationServices>> servicesFactory,
        Option<string> profileOption,
        ResultFormatter formatter)
    {
        var staticCommand = new Command("static", "Run static code inspection workflows.");
        var inspectCommand = new Command("inspect", "Inspect a function at a virtual address.");
        var addressOption = new Option<string>("--addr", "Virtual address in hexadecimal or decimal form.");
        var decompileOption = new Option<bool>(
            "--with-decompile",
            "Request decompilation with the disassembly.");
        var searchImmediateOption = new Option<string>(
            "--search-imm",
            "Comma-separated unsigned immediate values to search for.");
        var formatOption = CreateFormatOption();
        inspectCommand.AddOption(addressOption);
        inspectCommand.AddOption(decompileOption);
        inspectCommand.AddOption(searchImmediateOption);
        inspectCommand.AddOption(formatOption);
        staticCommand.AddCommand(inspectCommand);

        inspectCommand.SetHandler(async context =>
        {
            if (!TryGetFormat(context, formatOption, out var format))
            {
                WriteUsageError(
                    context,
                    OutputFormat.Table,
                    "--format",
                    context.ParseResult.GetValueForOption(formatOption),
                    "Use json, table, or md.");
                return;
            }

            var addressValue = context.ParseResult.GetValueForOption(addressOption);
            if (addressValue is null)
            {
                WriteUsageError(context, format, "--addr", null, "The --addr option is required.");
                return;
            }

            if (!TryParseUInt32(addressValue, out var address))
            {
                WriteUsageError(context, format, "--addr", addressValue, "The address must fit in UInt32.");
                return;
            }

            var searchValue = context.ParseResult.GetValueForOption(searchImmediateOption);
            if (!TryParseImmediateValues(searchValue, out var immediateValues))
            {
                WriteUsageError(
                    context,
                    format,
                    "--search-imm",
                    searchValue,
                    "Provide comma-separated unsigned values that fit in UInt32.");
                return;
            }

            var profile = GetProfilePath(context, profileOption);
            var includeDecompilation = context.ParseResult.GetValueForOption(decompileOption);
            await ExecuteAsync(context, format, async cancellationToken =>
            {
                var services = await servicesFactory(profile, cancellationToken);
                var result = await services.AnalyzeStaticFunction.ExecuteAsync(
                    profile,
                    services.BaseVfs,
                    Address3DS.FromUInt32(address),
                    includeDecompilation,
                    immediateValues,
                    cancellationToken);
                WriteResult(context, formatter.Format(result, format));
                return ExitCode.Success;
            });
        });

        return staticCommand;
    }

    private static Command CreateProbeCommand(
        Func<string, CancellationToken, Task<ApplicationServices>> servicesFactory,
        Option<string> profileOption,
        ResultFormatter formatter)
    {
        var probeCommand = new Command("probe", "Run non-invasive dynamic probes.");
        var onceCommand = new Command("once", "Capture one breakpoint sequence and detach cleanly.");
        var addressOption = new Option<string>("--addr", "Virtual address in hexadecimal or decimal form.");
        var captureReturnOption = new Option<bool>(
            "--capture-return",
            "Capture the return register after a hit.");
        var maxHitsOption = new Option<string>(
            "--max-hits",
            () => "1",
            "Maximum number of hits.");
        var timeoutOption = new Option<string>(
            "--timeout-sec",
            "Optional positive timeout in seconds.");
        var formatOption = CreateFormatOption();
        onceCommand.AddOption(addressOption);
        onceCommand.AddOption(captureReturnOption);
        onceCommand.AddOption(maxHitsOption);
        onceCommand.AddOption(timeoutOption);
        onceCommand.AddOption(formatOption);
        probeCommand.AddCommand(onceCommand);

        onceCommand.SetHandler(async context =>
        {
            if (!TryGetFormat(context, formatOption, out var format))
            {
                WriteUsageError(
                    context,
                    OutputFormat.Table,
                    "--format",
                    context.ParseResult.GetValueForOption(formatOption),
                    "Use json, table, or md.");
                return;
            }

            var addressValue = context.ParseResult.GetValueForOption(addressOption);
            if (addressValue is null)
            {
                WriteUsageError(context, format, "--addr", null, "The --addr option is required.");
                return;
            }

            if (!TryParseUInt32(addressValue, out var address))
            {
                WriteUsageError(context, format, "--addr", addressValue, "The address must fit in UInt32.");
                return;
            }

            var maxHitsValue = context.ParseResult.GetValueForOption(maxHitsOption);
            if (!int.TryParse(maxHitsValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxHits))
            {
                WriteUsageError(context, format, "--max-hits", maxHitsValue, "The hit count must be an integer.");
                return;
            }

            if (maxHits <= 0)
            {
                WriteUsageError(context, format, "--max-hits", maxHitsValue, "The hit count must be positive.");
                return;
            }

            var timeoutValue = context.ParseResult.GetValueForOption(timeoutOption);
            int? timeoutSeconds = null;
            if (timeoutValue is not null)
            {
                if (!int.TryParse(
                        timeoutValue,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out var parsedTimeout) ||
                    parsedTimeout <= 0)
                {
                    WriteUsageError(
                        context,
                        format,
                        "--timeout-sec",
                        timeoutValue,
                        "The timeout must be a positive integer.");
                    return;
                }

                timeoutSeconds = parsedTimeout;
            }

            var profile = GetProfilePath(context, profileOption);
            var captureReturn = context.ParseResult.GetValueForOption(captureReturnOption);
            await ExecuteAsync(context, format, async cancellationToken =>
            {
                var services = await servicesFactory(profile, cancellationToken);
                var spec = new ProbeSpec(
                    Address3DS.FromUInt32(address),
                    ProbeInstructionSet.Arm,
                    condition: null,
                    maxHits,
                    registers: [],
                    memoryDumps: [],
                    captureReturn,
                    timeoutSeconds is null ? null : TimeSpan.FromSeconds(timeoutSeconds.Value));
                var result = await services.CaptureDynamicProbe.ExecuteAsync(
                    profile,
                    spec,
                    cancellationToken);
                WriteResult(context, formatter.Format(result, format));
                return GetProbeExitCode(result);
            });
        });

        return probeCommand;
    }

    private static Option<string> CreateFormatOption() =>
        new(
            "--format",
            () => "table",
            "Output format: json, table, or md.");

    private static string GetProfilePath(InvocationContext context, Option<string> profileOption) =>
        context.ParseResult.GetValueForOption(profileOption) ?? DefaultProfilePath;

    private static bool TryGetFormat(
        InvocationContext context,
        Option<string> formatOption,
        out OutputFormat format) =>
        OutputFormatParser.TryParse(context.ParseResult.GetValueForOption(formatOption), out format);

    private static async Task ExecuteAsync(
        InvocationContext context,
        OutputFormat format,
        Func<CancellationToken, Task<ExitCode>> action)
    {
        try
        {
            context.ExitCode = (int)await action(context.GetCancellationToken());
        }
        catch (Exception exception)
        {
            var diagnostic = UseCaseDiagnostics.Map(exception, "CLI command execution");
            var result = DiagnosticResult.From(TimeSpan.Zero, [diagnostic]);
            WriteResult(context, new ResultFormatter().Format(result, format));
            context.ExitCode = (int)ExitCode.EnvironmentError;
        }
    }

    private static void WriteUsageError(
        InvocationContext context,
        OutputFormat format,
        string location,
        string? actual,
        string remediation,
        ExitCode exitCode = ExitCode.ValidationError)
    {
        var diagnostic = new Diagnostic(
            UsageErrorCode,
            DiagnosticSeverity.Error,
            location,
            "A complete and well-formed CLI option",
            actual ?? "missing",
            remediation);
        var result = DiagnosticResult.From(TimeSpan.Zero, [diagnostic]);
        WriteResult(context, new ResultFormatter().Format(result, format));
        context.ExitCode = (int)exitCode;
    }

    private static void WriteResult(InvocationContext context, string output) =>
        context.Console.WriteLine(output);

    private static ExitCode GetDiagnosticExitCode(DiagnosticResult result)
    {
        if (result.ErrorCount == 0)
        {
            return ExitCode.Success;
        }

        return result.Diagnostics.Any(IsEnvironmentDiagnostic)
            ? ExitCode.EnvironmentError
            : ExitCode.ValidationError;
    }

    private static ExitCode GetProbeExitCode(ProbeCaptureResult result)
    {
        if (!result.DetachedCleanly || result.Diagnostics.Any(IsEnvironmentDiagnostic))
        {
            return ExitCode.EnvironmentError;
        }

        return result.Diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            ? ExitCode.ValidationError
            : ExitCode.Success;
    }

    private static ExitCode GetUiTraceExitCode(UiTraceResult result)
    {
        if (!result.Diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
        {
            return ExitCode.Success;
        }

        return result.Diagnostics.Any(IsEnvironmentDiagnostic)
            ? ExitCode.EnvironmentError
            : ExitCode.ValidationError;
    }

    private static bool IsEnvironmentDiagnostic(Diagnostic diagnostic)
    {
        var code = diagnostic.Code;
        return code.StartsWith("L5-ENV-", StringComparison.Ordinal) ||
               code.StartsWith("L5-ADAPTER-", StringComparison.Ordinal) ||
               code.StartsWith("L5-CANCEL-", StringComparison.Ordinal) ||
               code.StartsWith("L5-IPS-", StringComparison.Ordinal) ||
               code.StartsWith("L5-PROFILE-", StringComparison.Ordinal) ||
               code.StartsWith("L5-ARCHIVE-", StringComparison.Ordinal) ||
               code is "GDB_TIMEOUT" or
                   "GDB_TARGET_TERMINATED" or
                   "GDB_CLEANUP_DIAGNOSTIC" or
                   "GDB_DETACH_FAILED" or
                   "GDB_MEMORY_CAPTURE_FAILED";
    }

    private static bool TryParseUInt32(string value, out uint parsed)
    {
        var trimmed = value.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return uint.TryParse(
                trimmed.AsSpan(2),
                NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture,
                out parsed);
        }

        return uint.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out parsed);
    }

    private static bool TryParseImmediateValues(string? value, out IReadOnlyList<uint> values)
    {
        if (value is null)
        {
            values = [];
            return true;
        }

        var parsedValues = new List<uint>();
        foreach (var item in value.Split(',', StringSplitOptions.TrimEntries))
        {
            if (item.Length == 0 || !TryParseUInt32(item, out var parsed))
            {
                values = [];
                return false;
            }

            parsedValues.Add(parsed);
        }

        values = Array.AsReadOnly(parsedValues.ToArray());
        return true;
    }
}
