using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ArcProbe.Application.Composition;
using ArcProbe.Application.Requests;
using ArcProbe.Application.UseCases;
using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Application.Mcp;

public sealed class ArcProbeToolFacade
{
    public const string MethodNotFoundErrorCode = "METHOD_NOT_FOUND";
    public const string InvalidParamsErrorCode = "INVALID_PARAMS";
    public const string ExecutionFailedErrorCode = "EXECUTION_FAILED";

    private const string LintArchiveToolName = "arcprobe_lint_archive";
    private const string XrefQueryToolName = "arcprobe_xref_query";
    private const string XrefDiffIdsToolName = "arcprobe_xref_diff_ids";
    private const string UiIconTraceToolName = "arcprobe_ui_icon_trace";
    private const string StaticFunctionToolName = "arcprobe_static_function";
    private const string GdbOneShotProbeToolName = "arcprobe_gdb_oneshot_probe";
    private const string AddressPattern =
        @"^(?:0[xX][0-9A-Fa-f]{1,8}|0[0-9]{0,9}|[0-9]{1,9}|[1-3][0-9]{9}|" +
        @"4[01][0-9]{8}|42[0-8][0-9]{7}|429[0-3][0-9]{6}|4294[0-8][0-9]{5}|" +
        @"42949[0-5][0-9]{4}|429496[0-6][0-9]{3}|4294967[0-1][0-9]{2}|" +
        @"42949672[0-8][0-9]|429496729[0-5])(?![\s\S])";

    private static readonly Regex AddressRegex = new(
        AddressPattern,
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly JsonSerializerOptions ResultSerializerOptions = CreateResultSerializerOptions();

    private readonly string _profilePath;
    private readonly IReadOnlyVfs _baseVfs;
    private readonly LintWorkspaceUseCase _lintWorkspace;
    private readonly QueryXrefUseCase _queryXref;
    private readonly CompareXrefUseCase _compareXref;
    private readonly TraceMenuIconSourceUseCase _traceMenuIconSource;
    private readonly AnalyzeStaticFunctionUseCase _analyzeStaticFunction;
    private readonly CaptureDynamicProbeUseCase _captureDynamicProbe;

    public ArcProbeToolFacade(ApplicationServices services, string profilePath)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.CompareXref is null)
        {
            throw new ArgumentException(
                "The Application services must provide the xref comparison use case.",
                nameof(services));
        }

        _profilePath = RequireProfilePath(profilePath);
        _baseVfs = services.BaseVfs;
        _lintWorkspace = services.LintWorkspace;
        _queryXref = services.QueryXref;
        _compareXref = services.CompareXref;
        _traceMenuIconSource = services.TraceMenuIconSource;
        _analyzeStaticFunction = services.AnalyzeStaticFunction;
        _captureDynamicProbe = services.CaptureDynamicProbe;
        Tools = CreateTools();
    }

    public ArcProbeToolFacade(
        string profilePath,
        IReadOnlyVfs baseVfs,
        LintWorkspaceUseCase lintWorkspace,
        QueryXrefUseCase queryXref,
        CompareXrefUseCase compareXref,
        TraceMenuIconSourceUseCase traceMenuIconSource,
        AnalyzeStaticFunctionUseCase analyzeStaticFunction,
        CaptureDynamicProbeUseCase captureDynamicProbe)
    {
        _profilePath = RequireProfilePath(profilePath);
        _baseVfs = baseVfs ?? throw new ArgumentNullException(nameof(baseVfs));
        _lintWorkspace = lintWorkspace ?? throw new ArgumentNullException(nameof(lintWorkspace));
        _queryXref = queryXref ?? throw new ArgumentNullException(nameof(queryXref));
        _compareXref = compareXref ?? throw new ArgumentNullException(nameof(compareXref));
        _traceMenuIconSource = traceMenuIconSource ??
            throw new ArgumentNullException(nameof(traceMenuIconSource));
        _analyzeStaticFunction = analyzeStaticFunction ??
            throw new ArgumentNullException(nameof(analyzeStaticFunction));
        _captureDynamicProbe = captureDynamicProbe ??
            throw new ArgumentNullException(nameof(captureDynamicProbe));
        Tools = CreateTools();
    }

    public IReadOnlyList<McpToolDescriptor> Tools { get; }

    public async Task<McpToolResponse> InvokeAsync(
        McpToolRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            return request.Name switch
            {
                LintArchiveToolName => await InvokeLintArchiveAsync(
                    request.Arguments,
                    cancellationToken),
                XrefQueryToolName => await InvokeXrefQueryAsync(
                    request.Arguments,
                    cancellationToken),
                XrefDiffIdsToolName => await InvokeXrefDiffIdsAsync(
                    request.Arguments,
                    cancellationToken),
                UiIconTraceToolName => await InvokeUiIconTraceAsync(
                    request.Arguments,
                    cancellationToken),
                StaticFunctionToolName => await InvokeStaticFunctionAsync(
                    request.Arguments,
                    cancellationToken),
                GdbOneShotProbeToolName => await InvokeGdbOneShotProbeAsync(
                    request.Arguments,
                    cancellationToken),
                _ => McpToolResponse.Failure(new McpToolError(
                    MethodNotFoundErrorCode,
                    $"Unknown ArcProbe tool '{request.Name}'.")),
            };
        }
        catch (ToolInputException exception)
        {
            return McpToolResponse.Failure(new McpToolError(
                InvalidParamsErrorCode,
                exception.Message,
                exception.Field));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ApplicationOperationException exception)
        {
            return McpToolResponse.Failure(new McpToolError(
                ExecutionFailedErrorCode,
                "The ArcProbe use case failed.",
                diagnosticCode: exception.Diagnostic.Code));
        }
        catch (Exception exception)
        {
            return McpToolResponse.Failure(new McpToolError(
                ExecutionFailedErrorCode,
                "The ArcProbe use case failed.",
                diagnosticCode: exception.GetType().Name));
        }
    }

    private async Task<McpToolResponse> InvokeLintArchiveAsync(
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        var request = ParseLintArchive(arguments);
        var result = await _lintWorkspace.ExecuteAsync(request, _baseVfs, cancellationToken);
        return SerializeSuccess(result);
    }

    private async Task<McpToolResponse> InvokeXrefQueryAsync(
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        var query = ParseXrefQuery(arguments);
        var result = await _queryXref.ExecuteAsync(query, cancellationToken);
        return SerializeSuccess(result);
    }

    private async Task<McpToolResponse> InvokeXrefDiffIdsAsync(
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        EnsureObject(arguments);
        EnsureProperties(arguments, "baseId", "targetId", "domain");
        var baseQuery = new XrefQuery(
            RequireString(arguments, "baseId"),
            RequireString(arguments, "domain"));
        var targetQuery = new XrefQuery(
            RequireString(arguments, "targetId"),
            RequireString(arguments, "domain"));
        var result = await _compareXref.ExecuteAsync(
            baseQuery,
            targetQuery,
            cancellationToken);
        return SerializeSuccess(result);
    }

    private async Task<McpToolResponse> InvokeUiIconTraceAsync(
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        EnsureObject(arguments);
        EnsureProperties(arguments, "textureName", "cellX", "cellY");
        var cellX = ReadOptionalNonNegativeInt32(arguments, "cellX");
        var cellY = ReadOptionalNonNegativeInt32(arguments, "cellY");
        if ((cellX is null) != (cellY is null))
        {
            throw Invalid(
                cellX is null ? "cellX" : "cellY",
                "cellX and cellY must be supplied together.");
        }

        var request = new UiTraceRequest(
            _profilePath,
            RequireString(arguments, "textureName"),
            cellX,
            cellY);
        var result = await _traceMenuIconSource.ExecuteAsync(request, cancellationToken);
        return SerializeSuccess(result);
    }

    private async Task<McpToolResponse> InvokeStaticFunctionAsync(
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        EnsureObject(arguments);
        EnsureProperties(arguments, "virtualAddress", "decompile");
        var virtualAddress = RequireAddress(arguments, "virtualAddress");
        var includeDecompilation = ReadOptionalBoolean(arguments, "decompile") ?? false;
        var result = await _analyzeStaticFunction.ExecuteAsync(
            _profilePath,
            _baseVfs,
            virtualAddress,
            includeDecompilation,
            [],
            cancellationToken);
        return SerializeSuccess(result);
    }

    private async Task<McpToolResponse> InvokeGdbOneShotProbeAsync(
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        EnsureObject(arguments);
        EnsureProperties(
            arguments,
            "virtualAddress",
            "condition",
            "captureReturn",
            "maxHits",
            "timeoutSec");
        var virtualAddress = RequireAddress(arguments, "virtualAddress");
        var condition = ReadOptionalString(arguments, "condition");
        var captureReturn = ReadOptionalBoolean(arguments, "captureReturn") ?? false;
        var maxHits = ReadOptionalPositiveInt32(arguments, "maxHits") ?? 1;
        var timeoutSeconds = ReadOptionalPositiveInt32(arguments, "timeoutSec");
        var spec = new ProbeSpec(
            virtualAddress,
            ProbeInstructionSet.Arm,
            condition,
            maxHits,
            registers: [],
            memoryDumps: [],
            captureReturn,
            timeoutSeconds is null ? null : TimeSpan.FromSeconds(timeoutSeconds.Value));
        var result = await _captureDynamicProbe.ExecuteAsync(
            _profilePath,
            spec,
            cancellationToken);
        return SerializeSuccess(result);
    }

    private LintWorkspaceRequest ParseLintArchive(JsonElement arguments)
    {
        EnsureObject(arguments);
        EnsureProperties(arguments, "targetPath", "ipsPath", "scope");
        var scope = ReadOptionalString(arguments, "scope");
        if (!LintWorkspaceRequest.IsSupportedScope(scope))
        {
            throw Invalid(
                "scope",
                "The 'scope' field must be one of: auto, cfg, all.");
        }

        return new LintWorkspaceRequest(
            _profilePath,
            RequireString(arguments, "targetPath"),
            ReadOptionalString(arguments, "ipsPath"),
            scope);
    }

    private static XrefQuery ParseXrefQuery(JsonElement arguments)
    {
        EnsureObject(arguments);
        EnsureProperties(arguments, "queryId", "domain", "includeNativeTables");
        return new XrefQuery(
            RequireString(arguments, "queryId"),
            RequireString(arguments, "domain"),
            ReadOptionalBoolean(arguments, "includeNativeTables") ?? false);
    }

    private static void EnsureObject(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            throw new ToolInputException(
                "Tool arguments must be a JSON object.",
                field: "arguments");
        }
    }

    private static void EnsureProperties(JsonElement arguments, params string[] allowedNames)
    {
        var allowed = new HashSet<string>(allowedNames, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in arguments.EnumerateObject())
        {
            if (!seen.Add(property.Name))
            {
                throw Invalid(property.Name, $"The '{property.Name}' field cannot be repeated.");
            }

            if (!allowed.Contains(property.Name))
            {
                throw Invalid(property.Name, $"The '{property.Name}' field is not supported.");
            }
        }
    }

    private static string RequireString(JsonElement arguments, string field)
    {
        if (!arguments.TryGetProperty(field, out var value))
        {
            throw Invalid(field, $"The '{field}' field is required.");
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw Invalid(field, $"The '{field}' field must be a string.");
        }

        var text = value.GetString();
        if (string.IsNullOrWhiteSpace(text))
        {
            throw Invalid(field, $"The '{field}' field must not be empty.");
        }

        return text;
    }

    private static string? ReadOptionalString(JsonElement arguments, string field)
    {
        if (!arguments.TryGetProperty(field, out var value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw Invalid(field, $"The '{field}' field must be a string.");
        }

        var text = value.GetString();
        if (string.IsNullOrWhiteSpace(text))
        {
            throw Invalid(field, $"The '{field}' field must not be empty.");
        }

        return text;
    }

    private static bool? ReadOptionalBoolean(JsonElement arguments, string field)
    {
        if (!arguments.TryGetProperty(field, out var value))
        {
            return null;
        }

        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw Invalid(field, $"The '{field}' field must be a boolean.");
        }

        return value.GetBoolean();
    }

    private static int? ReadOptionalNonNegativeInt32(JsonElement arguments, string field)
    {
        var value = ReadOptionalInt32(arguments, field);
        if (value is < 0)
        {
            throw Invalid(field, $"The '{field}' field must be zero or greater.");
        }

        return value;
    }

    private static int? ReadOptionalPositiveInt32(JsonElement arguments, string field)
    {
        var value = ReadOptionalInt32(arguments, field);
        if (value is <= 0)
        {
            throw Invalid(field, $"The '{field}' field must be greater than zero.");
        }

        return value;
    }

    private static int? ReadOptionalInt32(JsonElement arguments, string field)
    {
        if (!arguments.TryGetProperty(field, out var value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var result))
        {
            throw Invalid(field, $"The '{field}' field must be a 32-bit integer.");
        }

        return result;
    }

    private static Address3DS RequireAddress(JsonElement arguments, string field)
    {
        var text = RequireString(arguments, field);
        if (!AddressRegex.IsMatch(text))
        {
            throw InvalidAddress(field);
        }

        uint parsed;
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (!uint.TryParse(
                    text.AsSpan(2),
                    NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture,
                    out parsed))
            {
                throw InvalidAddress(field);
            }

            return Address3DS.FromUInt32(parsed);
        }

        if (!uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out parsed))
        {
            throw InvalidAddress(field);
        }

        return Address3DS.FromUInt32(parsed);
    }

    private static ToolInputException InvalidAddress(string field) =>
        Invalid(
            field,
            $"The '{field}' field must be a UInt32 address in hexadecimal or decimal form.");

    private static McpToolResponse SerializeSuccess<T>(T result)
    {
        var node = JsonSerializer.SerializeToNode(result, ResultSerializerOptions);
        var canonicalNode = Canonicalize(node);
        var payload = JsonSerializer.SerializeToElement(canonicalNode, ResultSerializerOptions);
        return McpToolResponse.Success(payload);
    }

    private static JsonNode? Canonicalize(JsonNode? node)
    {
        return node switch
        {
            null => null,
            JsonObject jsonObject => new JsonObject(
                jsonObject
                    .OrderBy(property => property.Key, StringComparer.Ordinal)
                    .Select(property => new KeyValuePair<string, JsonNode?>(
                        property.Key,
                        Canonicalize(property.Value)))),
            JsonArray jsonArray => new JsonArray(
                jsonArray.Select(Canonicalize).ToArray()),
            _ => node.DeepClone(),
        };
    }

    private static JsonSerializerOptions CreateResultSerializerOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new Address3DsJsonConverter());
        options.Converters.Add(new DiagnosticSeverityJsonConverter());
        return options;
    }

    private static IReadOnlyList<McpToolDescriptor> CreateTools() =>
        Array.AsReadOnly<McpToolDescriptor>(
        [
            new McpToolDescriptor(
                LintArchiveToolName,
                "Lint an archive or target through the configured ArcProbe inspectors.",
                Schema(
                    """
                    {
                      "type": "object",
                      "properties": {
                        "targetPath": {
                          "type": "string",
                          "minLength": 1,
                          "description": "Archive, configuration binary, schema file, IPS file, or virtual target path to lint."
                        },
                        "ipsPath": {
                          "type": "string",
                          "minLength": 1,
                          "description": "Optional IPS patch to apply in memory before linting."
                        },
                        "scope": {
                          "type": "string",
                          "enum": ["auto", "cfg", "all"],
                          "default": "auto",
                          "description": "Target selection scope: auto preserves existing resolution, cfg selects cfg.bin targets, and all expands archive targets to every virtual path."
                        }
                      },
                      "required": ["targetPath"],
                      "additionalProperties": false
                    }
                    """)),
            new McpToolDescriptor(
                XrefQueryToolName,
                "Query cross-references for an ID and domain.",
                Schema(
                    """
                    {
                      "type": "object",
                      "properties": {
                        "queryId": {
                          "type": "string",
                          "minLength": 1,
                          "description": "Identifier to query."
                        },
                        "domain": {
                          "type": "string",
                          "minLength": 1,
                          "description": "Identifier domain, such as battle_command, item, or CRC32."
                        },
                        "includeNativeTables": {
                          "type": "boolean",
                          "default": false,
                          "description": "Include native lookup-table relationships."
                        }
                      },
                      "required": ["queryId", "domain"],
                      "additionalProperties": false
                    }
                    """)),
            new McpToolDescriptor(
                XrefDiffIdsToolName,
                "Compare reference edges between base and target IDs in one domain.",
                Schema(
                    """
                    {
                      "type": "object",
                      "properties": {
                        "baseId": {
                          "type": "string",
                          "minLength": 1,
                          "description": "Known-good base identifier."
                        },
                        "targetId": {
                          "type": "string",
                          "minLength": 1,
                          "description": "New or modified target identifier."
                        },
                        "domain": {
                          "type": "string",
                          "minLength": 1,
                          "description": "Domain shared by both identifiers."
                        }
                      },
                      "required": ["baseId", "targetId", "domain"],
                      "additionalProperties": false
                    }
                    """)),
            new McpToolDescriptor(
                UiIconTraceToolName,
                "Trace a UI texture and optional cell to layout and script references.",
                Schema(
                    """
                    {
                      "type": "object",
                      "properties": {
                        "textureName": {
                          "type": "string",
                          "minLength": 1,
                          "description": "Texture name or CRC32 value."
                        },
                        "cellX": {
                          "type": "integer",
                          "minimum": 0,
                          "description": "Optional cell X coordinate; requires cellY."
                        },
                        "cellY": {
                          "type": "integer",
                          "minimum": 0,
                          "description": "Optional cell Y coordinate; requires cellX."
                        }
                      },
                      "required": ["textureName"],
                      "dependentRequired": {
                        "cellX": ["cellY"],
                        "cellY": ["cellX"]
                      },
                      "additionalProperties": false
                    }
                    """)),
            new McpToolDescriptor(
                StaticFunctionToolName,
                "Analyze a static function at a post-IPS virtual address.",
                AddressSchema(
                    """
                    {
                      "type": "object",
                      "properties": {
                        "virtualAddress": {
                          "type": "string",
                          "minLength": 1,
                          "pattern": "__ARCPROBE_ADDRESS_PATTERN__",
                          "description": "Virtual address in hexadecimal or decimal form."
                        },
                        "decompile": {
                          "type": "boolean",
                          "default": false,
                          "description": "Include Ghidra C pseudocode; requires externalTools.ghidraHeadlessBat."
                        }
                      },
                      "required": ["virtualAddress"],
                      "additionalProperties": false
                    }
                    """)),
            new McpToolDescriptor(
                GdbOneShotProbeToolName,
                "Capture one read-only GDB probe sequence and detach cleanly.",
                AddressSchema(
                    """
                    {
                      "type": "object",
                      "properties": {
                        "virtualAddress": {
                          "type": "string",
                          "minLength": 1,
                          "pattern": "__ARCPROBE_ADDRESS_PATTERN__",
                          "description": "Breakpoint virtual address in hexadecimal or decimal form."
                        },
                        "condition": {
                          "type": "string",
                          "minLength": 1,
                          "description": "Optional GDB breakpoint condition."
                        },
                        "captureReturn": {
                          "type": "boolean",
                          "default": false,
                          "description": "Capture the return register after a hit."
                        },
                        "maxHits": {
                          "type": "integer",
                          "minimum": 1,
                          "default": 1,
                          "description": "Maximum number of hits to capture."
                        },
                        "timeoutSec": {
                          "type": "integer",
                          "minimum": 1,
                          "description": "Optional positive timeout in seconds."
                        }
                      },
                      "required": ["virtualAddress"],
                      "additionalProperties": false
                    }
                    """)),
        ]);

    private static JsonElement Schema(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static JsonElement AddressSchema(string json) =>
        SerializeSchemaWithAddressPattern(json);

    private static JsonElement SerializeSchemaWithAddressPattern(string json)
    {
        var schema = JsonNode.Parse(json) ??
            throw new InvalidOperationException("The address input schema cannot be empty.");
        schema["properties"]!["virtualAddress"]!["pattern"] = AddressPattern;
        return JsonSerializer.SerializeToElement(schema);
    }

    private static string RequireProfilePath(string profilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profilePath);
        return profilePath;
    }

    private static ToolInputException Invalid(string field, string message) =>
        new(message, field);

    private sealed class ToolInputException(string message, string field) : Exception(message)
    {
        public string Field { get; } = field;
    }

    private sealed class Address3DsJsonConverter : JsonConverter<Address3DS>
    {
        public override Address3DS Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options)
        {
            var value = reader.GetString();
            if (value is null ||
                !value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
                !uint.TryParse(
                    value.AsSpan(2),
                    NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture,
                    out var address))
            {
                throw new JsonException("The address must be an uppercase or lowercase hexadecimal string.");
            }

            return Address3DS.FromUInt32(address);
        }

        public override void Write(
            Utf8JsonWriter writer,
            Address3DS value,
            JsonSerializerOptions options) =>
            writer.WriteStringValue(
                string.Create(CultureInfo.InvariantCulture, $"0x{value.ToUInt32():X8}"));
    }

    private sealed class DiagnosticSeverityJsonConverter : JsonConverter<DiagnosticSeverity>
    {
        public override DiagnosticSeverity Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options)
        {
            var value = reader.GetString();
            return Enum.TryParse<DiagnosticSeverity>(value, ignoreCase: true, out var severity)
                ? severity
                : throw new JsonException($"Unsupported diagnostic severity '{value}'.");
        }

        public override void Write(
            Utf8JsonWriter writer,
            DiagnosticSeverity value,
            JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString().ToUpperInvariant());
    }
}
