using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Contracts;
using ArcProbe.DynamicProbe.Diff;

namespace ArcProbe.Dynamic.Tests.Diff;

public sealed class ProbeDiffAnalyzerTests
{
    private const uint CommandId = 1761u;
    private static readonly Address3DS TargetAddress = Address3DS.FromUInt32(0x004EBA0Cu);
    private static readonly Address3DS HeapPointer = Address3DS.FromUInt32(0x08421A40u);

    [Fact]
    public void Compare_UnregisteredNativeLookup_ReturnsUnregisteredConclusion()
    {
        var conclusion = ProbeDiffAnalyzer.Compare(
            CreateProbe("1761", 0, heapContext: null),
            CreateSnapshot(),
            CreateStaticAnalysis());

        Assert.Equal("NATIVE_LOOKUP_UNREGISTERED", conclusion.Code);
        Assert.DoesNotContain('\n', conclusion.Message);
        Assert.DoesNotContain('\r', conclusion.Message);
        Assert.Collection(
            conclusion.References,
            reference => Assert.StartsWith("static:", reference, StringComparison.Ordinal),
            reference => Assert.StartsWith("dynamic:", reference, StringComparison.Ordinal),
            reference => Assert.StartsWith("xref:", reference, StringComparison.Ordinal));
    }

    [Fact]
    public void Compare_RegisteredLookupWithValidPointer_ReturnsRegisteredConclusion()
    {
        var lookup = CreateLookupGraph();

        var conclusion = ProbeDiffAnalyzer.Compare(
            CreateProbe("1761", HeapPointer.ToUInt32(), CreateValidHeapContext()),
            lookup.Snapshot,
            CreateStaticAnalysis());

        Assert.Equal("NATIVE_LOOKUP_REGISTERED", conclusion.Code);
        Assert.DoesNotContain('\n', conclusion.Message);
        Assert.DoesNotContain('\r', conclusion.Message);
        Assert.Contains(
            conclusion.References,
            reference => reference.Contains("LookupTable", StringComparison.Ordinal));
    }

    [Fact]
    public void Compare_StaticLookupRegistrationWithValidPointer_ReturnsRegisteredConclusion()
    {
        var lookup = CreateLookupGraph();

        var conclusion = ProbeDiffAnalyzer.Compare(
            CreateProbe("1761", HeapPointer.ToUInt32(), CreateValidHeapContext()),
            CreateSnapshot(),
            CreateStaticAnalysis(lookup.Nodes, lookup.Edges));

        Assert.Equal("NATIVE_LOOKUP_REGISTERED", conclusion.Code);
        Assert.Contains(
            conclusion.References,
            reference => reference.StartsWith("static:", StringComparison.Ordinal) &&
                         reference.Contains("LookupTable", StringComparison.Ordinal));
    }

    [Fact]
    public void Compare_NonZeroReturnWithInvalidHeapPointer_ReturnsInvalidPointerConclusion()
    {
        var invalidContext = new ArcProbe.Domain.Contracts.HeapPointerContext(
            Address3DS.FromUInt32(HeapPointer.ToUInt32() + 4),
            HeapPointer,
            0x20,
            0,
            "DU");

        var conclusion = ProbeDiffAnalyzer.Compare(
            CreateProbe("1761", HeapPointer.ToUInt32(), invalidContext),
            CreateSnapshot(),
            CreateStaticAnalysis());

        Assert.Equal("INVALID_HEAP_POINTER", conclusion.Code);
        Assert.DoesNotContain("unregistered", conclusion.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            conclusion.References,
            reference => reference.StartsWith("dynamic:", StringComparison.Ordinal));
        Assert.Contains(
            conclusion.References,
            reference => reference.StartsWith("heap:", StringComparison.Ordinal));
    }

    [Fact]
    public void Compare_NonZeroReturnWithoutHeapContext_DoesNotInventInvalidPointerCause()
    {
        var conclusion = ProbeDiffAnalyzer.Compare(
            CreateProbe("1761", HeapPointer.ToUInt32(), heapContext: null),
            CreateSnapshot(),
            CreateStaticAnalysis());

        Assert.Equal("INSUFFICIENT_EVIDENCE", conclusion.Code);
        Assert.DoesNotContain("invalid", conclusion.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("unregistered", conclusion.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            conclusion.References,
            reference => reference.StartsWith("dynamic:", StringComparison.Ordinal));
        Assert.Contains(
            conclusion.References,
            reference => reference.StartsWith("heap:", StringComparison.Ordinal) &&
                         reference.Contains("not-captured", StringComparison.Ordinal));
    }

    [Fact]
    public void Compare_RegisteredLookupWithZeroReturn_ReturnsMismatchConclusion()
    {
        var lookup = CreateLookupGraph();

        var conclusion = ProbeDiffAnalyzer.Compare(
            CreateProbe("1761", 0, heapContext: null),
            lookup.Snapshot,
            CreateStaticAnalysis());

        Assert.Equal("STATIC_DYNAMIC_MISMATCH", conclusion.Code);
        Assert.DoesNotContain("unregistered", conclusion.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compare_MatchingNativeTargetId_DoesNotRegisterAnotherCommand()
    {
        var lookup = CreateLookupGraph();

        var conclusion = ProbeDiffAnalyzer.Compare(
            CreateProbe("500", 0, heapContext: null),
            lookup.Snapshot,
            CreateStaticAnalysis());

        Assert.Equal("NATIVE_LOOKUP_UNREGISTERED", conclusion.Code);
        Assert.DoesNotContain(
            conclusion.References,
            reference => reference.Contains("LookupTable:command:1761->native:500", StringComparison.Ordinal));
    }

    private static ProbeCaptureResult CreateProbe(
        string r1Decimal,
        uint returnValue,
        ArcProbe.Domain.Contracts.HeapPointerContext? heapContext)
    {
        var hit = new ProbeCaptureHit(
            0,
            DateTimeOffset.UnixEpoch,
            TargetAddress,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["r1_decimal"] = r1Decimal,
            },
            Address3DS.FromUInt32(returnValue),
            heapContext);
        return new ProbeCaptureResult(
            TargetAddress,
            "NativeLookup",
            detachedCleanly: true,
            [hit],
            []);
    }

    private static ArcProbe.Domain.Contracts.HeapPointerContext CreateValidHeapContext() =>
        new(
            HeapPointer,
            HeapPointer,
            0x20,
            0,
            "DU");

    private static XrefSnapshot CreateSnapshot() => new([], [], EmptyHashes());

    private static StaticAnalysisResult CreateStaticAnalysis(
        IEnumerable<XrefNode>? nodes = null,
        IEnumerable<XrefEdge>? edges = null) =>
        new(
            string.Empty,
            new XrefQueryResult(nodes ?? [], edges ?? [], EmptyHashes()),
            [],
            decompilation: null);

    private static LookupGraph CreateLookupGraph()
    {
        var nodes = new[]
        {
            new XrefNode(
                "command:1761",
                "BattleCommand",
                "1761",
                "synthetic://command/1761",
                "command-hash",
                "{}"),
            new XrefNode(
                "native:500",
                "NativeCode",
                "500",
                "synthetic://native/500",
                "native-hash",
                "{}"),
        };
        var edges = new[]
        {
            new XrefEdge(
                "command:1761",
                "native:500",
                "LookupTable",
                "{}"),
        };
        return new LookupGraph(
            new XrefSnapshot(nodes, edges, EmptyHashes()),
            nodes,
            edges);
    }

    private static IReadOnlyDictionary<string, string> EmptyHashes() =>
        new Dictionary<string, string>(StringComparer.Ordinal);

    private sealed record LookupGraph(
        XrefSnapshot Snapshot,
        IReadOnlyList<XrefNode> Nodes,
        IReadOnlyList<XrefEdge> Edges);
}
