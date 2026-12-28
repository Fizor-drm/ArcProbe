using System.Globalization;
using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.DynamicProbe.Heap;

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

        if (HasInvalidCaptureEnvironment(capture))
        {
            return new ProbeDiffConclusion(
                ProbeDiffConclusionCodes.InsufficientEnvironment,
                "Capture evidence cannot be analyzed because the capture environment or cleanup did not complete cleanly.",
                CreateEnvironmentReferences(capture));
        }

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

        var payloadStart = (ulong)context.BlockStart.ToUInt32() + (uint)ExpHeapParser.HeaderLength;
        var pointer = context.Pointer.ToUInt32();
        if (payloadStart > uint.MaxValue ||
            payloadStart + context.BlockSize > (ulong)uint.MaxValue + 1 ||
            pointer < payloadStart)
        {
            return HeapEvaluation.Invalid;
        }

        var pointerOffset = pointer - payloadStart;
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
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        return edges
            .Where(edge => IsLookupRelation(edge.Relation))
            .Where(edge => IsBattleCommandLookupSource(edge.SourceId, nodesById, commandId))
            .DistinctBy(CreateEdgeIdentity)
            .OrderBy(CreateEdgeIdentity, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool IsBattleCommandLookupSource(
        string sourceId,
        IReadOnlyDictionary<string, XrefNode> nodesById,
        uint commandId) =>
        nodesById.TryGetValue(sourceId, out var source) &&
        IsBattleCommandKind(source.Kind) &&
        TryReadCommandDomainKey(source.DomainKey, out var sourceCommandId) &&
        sourceCommandId == commandId;

    private static bool IsBattleCommandKind(string kind) =>
        !string.IsNullOrWhiteSpace(kind) &&
        NormalizeToken(kind).Equals("BattleCommand", StringComparison.OrdinalIgnoreCase);

    private static bool TryReadCommandDomainKey(string domainKey, out uint commandId)
    {
        if (TryParseUInt32(domainKey, out commandId))
        {
            return true;
        }

        const string prefix = "command:";
        return domainKey is not null &&
               domainKey.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
               TryParseUInt32(domainKey[prefix.Length..], out commandId);
    }

    private static bool IsLookupRelation(string relation)
    {
        if (string.IsNullOrWhiteSpace(relation))
        {
            return false;
        }

        var normalized = NormalizeToken(relation);
        return normalized.Equals("LookupTable", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeToken(string value) =>
        string.Concat(value.Where(character => char.IsAsciiLetterOrDigit(character)));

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

    private static bool HasInvalidCaptureEnvironment(ProbeCaptureResult capture) =>
        !capture.DetachedCleanly || capture.Diagnostics.Any(IsInvalidEvidenceDiagnostic);

    private static bool IsInvalidEvidenceDiagnostic(Diagnostic diagnostic) =>
        diagnostic.Severity == DiagnosticSeverity.Error ||
        string.Equals(diagnostic.Code, "GDB_CLEANUP_DIAGNOSTIC", StringComparison.Ordinal) ||
        string.Equals(diagnostic.Code, "GDB_DETACH_FAILED", StringComparison.Ordinal);

    private static IReadOnlyList<string> CreateEnvironmentReferences(ProbeCaptureResult capture)
    {
        var references = new List<string>
        {
            $"environment:detached-cleanly={capture.DetachedCleanly.ToString().ToLowerInvariant()}",
        };
        references.AddRange(
            capture.Diagnostics
                .Where(IsInvalidEvidenceDiagnostic)
                .Select(diagnostic =>
                    $"environment:diagnostic:{diagnostic.Severity.ToString().ToLowerInvariant()}:{EscapeReference(diagnostic.Code ?? string.Empty)}")
                .Order(StringComparer.Ordinal)
                .Distinct(StringComparer.Ordinal));
        return references;
    }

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
