using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Cli.Formatting;

public sealed class ResultFormatter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new DiagnosticSeverityJsonConverter() },
    };

    public string Format(DiagnosticResult result, OutputFormat format)
    {
        ArgumentNullException.ThrowIfNull(result);

        return format switch
        {
            OutputFormat.Json => JsonSerializer.Serialize(result, JsonOptions),
            OutputFormat.Table => FormatDiagnosticTable(result),
            OutputFormat.Markdown => FormatDiagnosticMarkdown(result),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported output format."),
        };
    }

    public string Format(
        XrefQueryResult baseResult,
        XrefQueryResult targetResult,
        OutputFormat format)
    {
        ArgumentNullException.ThrowIfNull(baseResult);
        ArgumentNullException.ThrowIfNull(targetResult);

        return format switch
        {
            OutputFormat.Json => JsonSerializer.Serialize(
                new
                {
                    @base = ToXrefJson(baseResult),
                    target = ToXrefJson(targetResult),
                },
                JsonOptions),
            OutputFormat.Table => FormatXrefTable(baseResult, targetResult),
            OutputFormat.Markdown => FormatXrefMarkdown(baseResult, targetResult),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported output format."),
        };
    }

    public string Format(StaticAnalysisResult result, OutputFormat format)
    {
        ArgumentNullException.ThrowIfNull(result);

        return format switch
        {
            OutputFormat.Json => JsonSerializer.Serialize(ToStaticJson(result), JsonOptions),
            OutputFormat.Table => FormatStaticTable(result),
            OutputFormat.Markdown => FormatStaticMarkdown(result),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported output format."),
        };
    }

    public string Format(ProbeCaptureResult result, OutputFormat format)
    {
        ArgumentNullException.ThrowIfNull(result);

        return format switch
        {
            OutputFormat.Json => JsonSerializer.Serialize(ToProbeJson(result), JsonOptions),
            OutputFormat.Table => FormatProbeTable(result),
            OutputFormat.Markdown => FormatProbeMarkdown(result),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported output format."),
        };
    }

    private static string FormatDiagnosticTable(DiagnosticResult result)
    {
        var builder = new StringBuilder();
        builder.Append("STATUS: ").Append(result.Status).AppendLine();
        builder.Append("ERRORS: ").Append(result.ErrorCount).AppendLine();
        builder.Append("WARNINGS: ").Append(result.WarningCount).AppendLine();
        builder.AppendLine();

        if (result.Diagnostics.Count == 0)
        {
            builder.Append("No diagnostics.");
            return builder.ToString();
        }

        AppendTable(
            builder,
            ["Code", "Severity", "Location", "Remediation"],
            result.Diagnostics.Select(diagnostic => new[]
            {
                diagnostic.Code,
                diagnostic.Severity.ToString().ToUpperInvariant(),
                diagnostic.Location,
                diagnostic.RemediationHint,
            }));
        return builder.ToString().TrimEnd();
    }

    private static string FormatDiagnosticMarkdown(DiagnosticResult result)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# ArcProbe lint");
        builder.AppendLine();
        builder.AppendLine("## Summary");
        builder.AppendLine();
        builder.Append("- Status: ").AppendLine(result.Status);
        builder.Append("- Errors: ").AppendLine(result.ErrorCount.ToString(CultureInfo.InvariantCulture));
        builder.Append("- Warnings: ").AppendLine(result.WarningCount.ToString(CultureInfo.InvariantCulture));
        builder.AppendLine();
        builder.AppendLine("## Diagnostics");
        builder.AppendLine();

        if (result.Diagnostics.Count == 0)
        {
            builder.Append("No diagnostics.");
            return builder.ToString();
        }

        AppendMarkdownTable(
            builder,
            ["Code", "Severity", "Location", "Expected", "Actual", "Remediation"],
            result.Diagnostics.Select(diagnostic => new[]
            {
                diagnostic.Code,
                diagnostic.Severity.ToString().ToUpperInvariant(),
                diagnostic.Location,
                diagnostic.Expected,
                diagnostic.Actual,
                diagnostic.RemediationHint,
            }));
        return builder.ToString().TrimEnd();
    }

    private static string FormatXrefTable(XrefQueryResult baseResult, XrefQueryResult targetResult)
    {
        var builder = new StringBuilder();
        AppendXrefSection(builder, "BASE", baseResult);
        builder.AppendLine();
        AppendXrefSection(builder, "TARGET", targetResult);
        return builder.ToString().TrimEnd();
    }

    private static string FormatXrefMarkdown(XrefQueryResult baseResult, XrefQueryResult targetResult)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# ArcProbe xref compare");
        AppendXrefMarkdownSection(builder, "Base", baseResult);
        AppendXrefMarkdownSection(builder, "Target", targetResult);
        return builder.ToString().TrimEnd();
    }

    private static void AppendXrefSection(
        StringBuilder builder,
        string heading,
        XrefQueryResult result)
    {
        builder.Append(heading).AppendLine(":");
        builder.Append("NODES: ").Append(result.Nodes.Count).AppendLine();
        if (result.Nodes.Count > 0)
        {
            AppendTable(
                builder,
                ["Id", "Kind", "DomainKey", "SourceUri", "ContentHash", "MetadataJson"],
                result.Nodes.Select(node => new[]
                {
                    node.Id,
                    node.Kind,
                    node.DomainKey,
                    node.SourceUri,
                    node.ContentHash,
                    node.MetadataJson,
                }));
        }

        builder.Append("EDGES: ").Append(result.Edges.Count).AppendLine();
        if (result.Edges.Count > 0)
        {
            AppendTable(
                builder,
                ["SourceId", "TargetId", "Relation", "ArgumentsJson"],
                result.Edges.Select(edge => new[]
                {
                    edge.SourceId,
                    edge.TargetId,
                    edge.Relation,
                    edge.ArgumentsJson,
                }));
        }

        builder.Append("INPUT SHA-256: ").Append(result.InputSha256.Count).AppendLine();
        foreach (var input in result.InputSha256.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            builder.Append("  ").Append(input.Key).Append(" = ").AppendLine(input.Value);
        }
    }

    private static void AppendXrefMarkdownSection(
        StringBuilder builder,
        string heading,
        XrefQueryResult result)
    {
        builder.AppendLine();
        builder.Append("## ").AppendLine(heading);
        builder.AppendLine();
        builder.AppendLine("### Nodes");
        builder.AppendLine();
        if (result.Nodes.Count == 0)
        {
            builder.AppendLine("No nodes.");
        }
        else
        {
            AppendMarkdownTable(
                builder,
                ["Id", "Kind", "DomainKey", "SourceUri", "ContentHash", "MetadataJson"],
                result.Nodes.Select(node => new[]
                {
                    node.Id,
                    node.Kind,
                    node.DomainKey,
                    node.SourceUri,
                    node.ContentHash,
                    node.MetadataJson,
                }));
        }

        builder.AppendLine();
        builder.AppendLine("### Edges");
        builder.AppendLine();
        if (result.Edges.Count == 0)
        {
            builder.AppendLine("No edges.");
        }
        else
        {
            AppendMarkdownTable(
                builder,
                ["SourceId", "TargetId", "Relation", "ArgumentsJson"],
                result.Edges.Select(edge => new[]
                {
                    edge.SourceId,
                    edge.TargetId,
                    edge.Relation,
                    edge.ArgumentsJson,
                }));
        }

        builder.AppendLine();
        builder.AppendLine("### Input SHA-256");
        builder.AppendLine();
        if (result.InputSha256.Count == 0)
        {
            builder.AppendLine("No input hashes.");
        }
        else
        {
            AppendMarkdownTable(
                builder,
                ["Input", "SHA-256"],
                result.InputSha256
                    .OrderBy(item => item.Key, StringComparer.Ordinal)
                    .Select(item => new[] { item.Key, item.Value }));
        }
    }

    private static string FormatStaticTable(StaticAnalysisResult result)
    {
        var builder = new StringBuilder();
        builder.AppendLine("DISASSEMBLY");
        builder.AppendLine(result.Disassembly);
        builder.AppendLine();
        builder.AppendLine("IMMEDIATE SEARCH MATCHES");
        if (result.ImmediateSearchMatches.Count == 0)
        {
            builder.AppendLine("No immediate search matches.");
        }
        else
        {
            AppendTable(
                builder,
                ["Address", "Value"],
                result.ImmediateSearchMatches.Select(match => new[]
                {
                    FormatAddress(match.Address),
                    match.Value.ToString(CultureInfo.InvariantCulture),
                }));
        }

        builder.AppendLine();
        AppendXrefSection(builder, "XREF", result.Xref);
        if (result.Decompilation is not null)
        {
            builder.AppendLine();
            builder.AppendLine("DECOMPILATION");
            builder.AppendLine(result.Decompilation);
        }

        return builder.ToString().TrimEnd();
    }

    private static string FormatStaticMarkdown(StaticAnalysisResult result)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# ArcProbe static inspect");
        builder.AppendLine();
        builder.AppendLine("## Disassembly");
        builder.AppendLine();
        builder.AppendLine("```text");
        builder.AppendLine(result.Disassembly);
        builder.AppendLine("```");
        builder.AppendLine();
        builder.AppendLine("## Immediate search matches");
        builder.AppendLine();
        if (result.ImmediateSearchMatches.Count == 0)
        {
            builder.AppendLine("No immediate search matches.");
        }
        else
        {
            AppendMarkdownTable(
                builder,
                ["Address", "Value"],
                result.ImmediateSearchMatches.Select(match => new[]
                {
                    FormatAddress(match.Address),
                    match.Value.ToString(CultureInfo.InvariantCulture),
                }));
        }

        AppendXrefMarkdownSection(builder, "Xref", result.Xref);
        if (result.Decompilation is not null)
        {
            builder.AppendLine();
            builder.AppendLine("## Decompilation");
            builder.AppendLine();
            builder.AppendLine("```c");
            builder.AppendLine(result.Decompilation);
            builder.AppendLine("```");
        }

        return builder.ToString().TrimEnd();
    }

    private static string FormatProbeTable(ProbeCaptureResult result)
    {
        var builder = new StringBuilder();
        builder.Append("TARGET: ").AppendLine(FormatAddress(result.TargetAddress));
        builder.Append("SYMBOL: ").AppendLine(result.SymbolName ?? "(none)");
        builder.Append("DETACHED CLEANLY: ").AppendLine(result.DetachedCleanly ? "yes" : "no");
        builder.Append("HITS: ").AppendLine(result.Hits.Count.ToString(CultureInfo.InvariantCulture));
        builder.AppendLine();
        if (result.Hits.Count > 0)
        {
            AppendTable(
                builder,
                ["Hit", "CallerLr", "R0", "EntryRegisters"],
                result.Hits.Select(hit => new[]
                {
                    hit.HitIndex.ToString(CultureInfo.InvariantCulture),
                    FormatAddress(hit.CallerLr),
                    FormatAddress(hit.ReturnRegisterR0),
                    FormatRegisters(hit.EntryRegisters),
                }));
        }

        builder.AppendLine();
        AppendDiagnosticTableBody(builder, result.Diagnostics);
        return builder.ToString().TrimEnd();
    }

    private static string FormatProbeMarkdown(ProbeCaptureResult result)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# ArcProbe probe once");
        builder.AppendLine();
        builder.Append("- Target: `").Append(FormatAddress(result.TargetAddress)).AppendLine("`");
        builder.Append("- Symbol: `").Append(result.SymbolName ?? "(none)").AppendLine("`");
        builder.Append("- Detached cleanly: `")
            .Append(result.DetachedCleanly ? "true" : "false")
            .AppendLine("`");
        builder.AppendLine();
        builder.AppendLine("## Hits");
        builder.AppendLine();
        if (result.Hits.Count == 0)
        {
            builder.AppendLine("No hits.");
        }
        else
        {
            AppendMarkdownTable(
                builder,
                ["Hit", "Caller LR", "R0", "Entry registers"],
                result.Hits.Select(hit => new[]
                {
                    hit.HitIndex.ToString(CultureInfo.InvariantCulture),
                    FormatAddress(hit.CallerLr),
                    FormatAddress(hit.ReturnRegisterR0),
                    FormatRegisters(hit.EntryRegisters),
                }));
        }

        builder.AppendLine();
        builder.AppendLine("## Diagnostics");
        builder.AppendLine();
        if (result.Diagnostics.Count == 0)
        {
            builder.AppendLine("No diagnostics.");
        }
        else
        {
            AppendMarkdownTable(
                builder,
                ["Code", "Severity", "Location", "Expected", "Actual", "Remediation"],
                result.Diagnostics.Select(diagnostic => new[]
                {
                    diagnostic.Code,
                    diagnostic.Severity.ToString().ToUpperInvariant(),
                    diagnostic.Location,
                    diagnostic.Expected,
                    diagnostic.Actual,
                    diagnostic.RemediationHint,
                }));
        }

        return builder.ToString().TrimEnd();
    }

    private static void AppendDiagnosticTableBody(
        StringBuilder builder,
        IReadOnlyList<Diagnostic> diagnostics)
    {
        builder.AppendLine("DIAGNOSTICS");
        if (diagnostics.Count == 0)
        {
            builder.Append("No diagnostics.");
            return;
        }

        AppendTable(
            builder,
            ["Code", "Severity", "Location", "Remediation"],
            diagnostics.Select(diagnostic => new[]
            {
                diagnostic.Code,
                diagnostic.Severity.ToString().ToUpperInvariant(),
                diagnostic.Location,
                diagnostic.RemediationHint,
            }));
    }

    private static object ToXrefJson(XrefQueryResult result) =>
        new
        {
            nodes = result.Nodes,
            edges = result.Edges,
            inputSha256 = SortDictionary(result.InputSha256),
        };

    private static object ToStaticJson(StaticAnalysisResult result) =>
        new
        {
            disassembly = result.Disassembly,
            xref = ToXrefJson(result.Xref),
            immediateSearchMatches = result.ImmediateSearchMatches.Select(match => new
            {
                address = FormatAddress(match.Address),
                value = match.Value,
            }),
            decompilation = result.Decompilation,
        };

    private static object ToProbeJson(ProbeCaptureResult result) =>
        new
        {
            targetAddress = FormatAddress(result.TargetAddress),
            symbolName = result.SymbolName,
            detachedCleanly = result.DetachedCleanly,
            hits = result.Hits.Select(hit => new
            {
                hitIndex = hit.HitIndex,
                timestampUtc = hit.TimestampUtc.ToString("O", CultureInfo.InvariantCulture),
                callerLr = FormatAddress(hit.CallerLr),
                entryRegisters = SortDictionary(hit.EntryRegisters),
                returnRegisterR0 = FormatAddress(hit.ReturnRegisterR0),
                heapContext = hit.HeapContext is null
                    ? null
                    : new
                    {
                        pointer = FormatAddress(hit.HeapContext.Pointer),
                        blockStart = FormatAddress(hit.HeapContext.BlockStart),
                        blockSize = hit.HeapContext.BlockSize,
                        offsetInStruct = hit.HeapContext.OffsetInStruct,
                        signature = hit.HeapContext.Signature,
                    },
            }),
            diagnostics = result.Diagnostics,
        };

    private static string FormatAddress(Address3DS address) =>
        $"0x{address.ToUInt32():X8}";

    private static SortedDictionary<string, string> SortDictionary(
        IReadOnlyDictionary<string, string> values)
    {
        var sorted = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in values)
        {
            sorted.Add(item.Key, item.Value);
        }

        return sorted;
    }

    private static string FormatRegisters(IReadOnlyDictionary<string, string> registers) =>
        string.Join(
            ", ",
            registers
                .OrderBy(item => item.Key, StringComparer.Ordinal)
                .Select(item => $"{item.Key}={item.Value}"));

    private static void AppendTable(
        StringBuilder builder,
        IReadOnlyList<string> headers,
        IEnumerable<string[]> rows)
    {
        var materializedRows = rows.Select(row => row.Select(TableValue).ToArray()).ToArray();
        var widths = headers
            .Select((header, index) => Math.Max(
                header.Length,
                materializedRows.Length == 0 ? 0 : materializedRows.Max(row => row[index].Length)))
            .ToArray();

        AppendRow(builder, headers, widths);
        builder.AppendLine(string.Join("+", widths.Select(width => new string('-', width + 2))));
        foreach (var row in materializedRows)
        {
            AppendRow(builder, row, widths);
        }
    }

    private static void AppendRow(StringBuilder builder, IReadOnlyList<string> cells, IReadOnlyList<int> widths)
    {
        for (var index = 0; index < cells.Count; index++)
        {
            if (index > 0)
            {
                builder.Append(" | ");
            }

            builder.Append(cells[index].PadRight(widths[index]));
        }

        builder.AppendLine();
    }

    private static void AppendMarkdownTable(
        StringBuilder builder,
        IReadOnlyList<string> headers,
        IEnumerable<string[]> rows)
    {
        builder.Append("| ").AppendJoin(" | ", headers.Select(MarkdownValue)).AppendLine(" |");
        builder.Append('|').AppendJoin("|", headers.Select(_ => " --- ")).AppendLine("|");
        foreach (var row in rows)
        {
            builder.Append("| ").AppendJoin(" | ", row.Select(MarkdownValue)).AppendLine(" |");
        }
    }

    private static string TableValue(string? value) =>
        (value ?? string.Empty).ReplaceLineEndings(" ").Trim();

    private static string MarkdownValue(string? value) =>
        (value ?? string.Empty)
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("|", "\\|", StringComparison.Ordinal)
            .ReplaceLineEndings("<br>");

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
