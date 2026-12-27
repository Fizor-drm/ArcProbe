using System.Globalization;
using System.Text.Json;
using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Contracts;

namespace ArcProbe.DynamicProbe.Diff;

public static class ProbeDiffAnalyzer
{
    public static ProbeDiffConclusion Compare(
        ProbeCaptureResult capture,
        XrefSnapshot snapshot,
        StaticAnalysisResult staticAnalysis)
    {
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(staticAnalysis);

        if (capture.Hits.Count == 0)
        {
            return new ProbeDiffConclusion(
                ProbeDiffConclusionCodes.InsufficientEvidence,
                "The capture contains no hit from which to evaluate a native lookup.",
                ["dynamic:hits=0"]);
        }

        var evaluations = capture.Hits
            .Select((hit, index) => EvaluateHit(index, hit, snapshot, staticAnalysis.Xref))
            .ToArray();
        return evaluations
            .OrderBy(evaluation => Severity(evaluation.Conclusion.Code))
            .ThenBy(evaluation => evaluation.HitIndex)
            .First()
            .Conclusion;
    }

    private static HitEvaluation EvaluateHit(
        int hitIndex,
        ProbeCaptureHit hit,
        XrefSnapshot snapshot,
        XrefQueryResult staticXref)
    {
        var references = new List<string>();
        if (!TryReadCommandId(hit, out var commandId))
        {
            references.Add($"dynamic:hit-{hitIndex}:command-id=missing");
            return Create(
                hitIndex,
                ProbeDiffConclusionCodes.InsufficientEvidence,
                "The capture does not identify a native lookup command ID.",
                references);
        }

        var staticLookupEdges = FindLookupEdges(staticXref.Nodes, staticXref.Edges, commandId);
        AddLookupReferences(
            references,
            "static",
            hitIndex,
            commandId,
            staticLookupEdges);

        var returnValue = hit.ReturnRegisterR0;
        references.Add(
            $"dynamic:hit-{hitIndex}:command-id={commandId.ToString(CultureInfo.InvariantCulture)};return={FormatAddress(returnValue)}");

        if (staticLookupEdges.Count > 0 && returnValue.ToUInt32() == 0)
        {
            return Create(
                hitIndex,
                ProbeDiffConclusionCodes.StaticDynamicMismatch,
                $"Command ID {commandId.ToString(CultureInfo.InvariantCulture)} is registered, but the dynamic return value is zero.",
                references);
        }

        if (returnValue.ToUInt32() != 0)
        {
            var heapResult = EvaluateHeapPointer(hitIndex, hit, returnValue, references);
            if (heapResult != HeapEvaluation.Valid)
            {
                var conclusion = heapResult == HeapEvaluation.Missing
                    ? new ProbeDiffConclusion(
                        ProbeDiffConclusionCodes.InsufficientEvidence,
                        "The non-zero dynamic return cannot be classified because heap pointer evidence is incomplete.",
                        references)
                    : new ProbeDiffConclusion(
                        ProbeDiffConclusionCodes.InvalidHeapPointer,
                        $"Dynamic return {FormatAddress(returnValue)} does not match a valid in-use heap pointer context.",
                        references);
                return new HitEvaluation(hitIndex, conclusion);
            }
        }

        var snapshotLookupEdges = FindLookupEdges(snapshot.Nodes, snapshot.Edges, commandId);
        AddLookupReferences(
            references,
            "xref",
            hitIndex,
            commandId,
            snapshotLookupEdges);

        var isRegistered = staticLookupEdges.Count > 0 || snapshotLookupEdges.Count > 0;
        if (isRegistered && returnValue.ToUInt32() == 0)
        {
            return Create(
                hitIndex,
                ProbeDiffConclusionCodes.StaticDynamicMismatch,
                $"Command ID {commandId.ToString(CultureInfo.InvariantCulture)} is registered, but the dynamic return value is zero.",
                references);
        }

        if (isRegistered)
        {
            return Create(
                hitIndex,
                ProbeDiffConclusionCodes.NativeLookupRegistered,
                $"Native lookup for command ID {commandId.ToString(CultureInfo.InvariantCulture)} is registered and the dynamic result is consistent with the supplied evidence.",
                references);
        }

        return Create(
            hitIndex,
            ProbeDiffConclusionCodes.NativeLookupUnregistered,
            $"Native lookup for command ID {commandId.ToString(CultureInfo.InvariantCulture)} is not registered in the supplied xref evidence.",
            references);
    }

    private static HeapEvaluation EvaluateHeapPointer(
        int hitIndex,
        ProbeCaptureHit hit,
        Address3DS returnValue,
        List<string> references)
    {
        var context = hit.HeapContext;
        if (context is null)
        {
            references.Add($"heap:hit-{hitIndex}:not-captured");
            return HeapEvaluation.Missing;
        }

        references.Add(
            string.Create(
                CultureInfo.InvariantCulture,
                $"heap:hit-{hitIndex}:pointer={FormatAddress(context.Pointer)};block={FormatAddress(context.BlockStart)};offset=0x{context.OffsetInStruct:X8};size=0x{context.BlockSize:X8};signature={EscapeReference(context.Signature)}"));

        if (context.Pointer != returnValue ||
            context.BlockSize == 0 ||
            context.OffsetInStruct >= context.BlockSize ||
            !string.Equals(context.Signature, "DU", StringComparison.OrdinalIgnoreCase))
        {
            return HeapEvaluation.Invalid;
        }

        if (context.Pointer.ToUInt32() < context.BlockStart.ToUInt32())
        {
            return HeapEvaluation.Invalid;
        }

        var pointerOffset = context.Pointer.ToUInt32() - context.BlockStart.ToUInt32();
        return pointerOffset == context.OffsetInStruct
            ? HeapEvaluation.Valid
            : HeapEvaluation.Invalid;
    }

    private static bool TryReadCommandId(ProbeCaptureHit hit, out uint commandId)
    {
        commandId = 0;
        var values = new List<uint>();
        foreach (var register in hit.EntryRegisters)
        {
            if (!register.Key.Equals("r1_decimal", StringComparison.OrdinalIgnoreCase) &&
                !register.Key.Equals("r1", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!TryParseUInt32(register.Value, out var parsed))
            {
                return false;
            }

            values.Add(parsed);
        }

        if (values.Count == 0 || values.Distinct().Count() != 1)
        {
            return false;
        }

        commandId = values[0];
        return true;
    }

    private static bool TryParseUInt32(string? text, out uint value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return uint.TryParse(
                trimmed.AsSpan(2),
                NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture,
                out value);
        }

        return uint.TryParse(
            trimmed,
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out value);
    }

    private static IReadOnlyList<XrefEdge> FindLookupEdges(
        IReadOnlyList<XrefNode> nodes,
        IReadOnlyList<XrefEdge> edges,
        uint commandId)
    {
        var nodesById = nodes
            .GroupBy(node => node.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        return edges
            .Where(edge => IsLookupRelation(edge.Relation))
            .Where(edge => EdgeReferencesCommandId(edge, nodesById, commandId))
            .DistinctBy(CreateEdgeIdentity)
            .OrderBy(CreateEdgeIdentity, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool EdgeReferencesCommandId(
        XrefEdge edge,
        IReadOnlyDictionary<string, XrefNode> nodesById,
        uint commandId)
    {
        if (nodesById.TryGetValue(edge.SourceId, out var source) &&
            NodeReferencesCommandId(source, commandId))
        {
            return true;
        }

        return IdReferencesCommandId(edge.SourceId, commandId) ||
               ArgumentsReferenceCommandId(edge.ArgumentsJson, commandId);
    }

    private static bool NodeReferencesCommandId(XrefNode node, uint commandId) =>
        TryParseUInt32(node.DomainKey, out var domainKey) && domainKey == commandId ||
        IdReferencesCommandId(node.Id, commandId);

    private static bool IdReferencesCommandId(string id, uint commandId)
    {
        var separator = id.LastIndexOf(':');
        if (separator < 0 || separator == id.Length - 1)
        {
            return false;
        }

        return TryParseUInt32(id[(separator + 1)..], out var parsed) && parsed == commandId;
    }

    private static bool ArgumentsReferenceCommandId(string argumentsJson, uint commandId)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            return ArgumentsReferenceCommandId(document.RootElement, commandId);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool ArgumentsReferenceCommandId(JsonElement element, uint commandId)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if ((property.Name.Equals("commandId", StringComparison.OrdinalIgnoreCase) ||
                     property.Name.Equals("dynamicCommandId", StringComparison.OrdinalIgnoreCase)) &&
                    JsonValueReferencesCommandId(property.Value, commandId))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool JsonValueReferencesCommandId(JsonElement value, uint commandId)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetUInt32(out var number))
        {
            return number == commandId;
        }

        return value.ValueKind == JsonValueKind.String &&
               TryParseUInt32(value.GetString(), out var parsed) &&
               parsed == commandId;
    }

    private static bool IsLookupRelation(string relation)
    {
        if (string.IsNullOrWhiteSpace(relation))
        {
            return false;
        }

        var normalized = string.Concat(
            relation.Where(character => char.IsAsciiLetterOrDigit(character)));
        return normalized.Equals("LookupTable", StringComparison.OrdinalIgnoreCase);
    }

    private static void AddLookupReferences(
        List<string> references,
        string source,
        int hitIndex,
        uint commandId,
        IReadOnlyList<XrefEdge> edges)
    {
        if (edges.Count == 0)
        {
            references.Add(
                $"{source}:hit-{hitIndex}:LookupTable:missing(command-id={commandId.ToString(CultureInfo.InvariantCulture)})");
            return;
        }

        foreach (var edge in edges.DistinctBy(CreateEdgeIdentity))
        {
            references.Add(
                $"{source}:hit-{hitIndex}:LookupTable:{EscapeReference(edge.SourceId)}->{EscapeReference(edge.TargetId)}");
        }
    }

    private static string CreateEdgeIdentity(XrefEdge edge) =>
        string.Join('\u001f', edge.SourceId, edge.TargetId, edge.Relation, edge.ArgumentsJson);

    private static string FormatAddress(Address3DS address) =>
        $"0x{address.ToUInt32():X8}";

    private static string EscapeReference(string value) =>
        value.Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);

    private static HitEvaluation Create(
        int hitIndex,
        string code,
        string message,
        IEnumerable<string> references) =>
        new(hitIndex, new ProbeDiffConclusion(code, message, references));

    private static int Severity(string code) => code switch
    {
        ProbeDiffConclusionCodes.InvalidHeapPointer => 0,
        ProbeDiffConclusionCodes.StaticDynamicMismatch => 1,
        ProbeDiffConclusionCodes.InsufficientEvidence => 2,
        ProbeDiffConclusionCodes.NativeLookupUnregistered => 3,
        ProbeDiffConclusionCodes.NativeLookupRegistered => 4,
        _ => int.MaxValue,
    };

    private enum HeapEvaluation
    {
        Valid,
        Missing,
        Invalid,
    }

    private sealed record HitEvaluation(int HitIndex, ProbeDiffConclusion Conclusion);
}
