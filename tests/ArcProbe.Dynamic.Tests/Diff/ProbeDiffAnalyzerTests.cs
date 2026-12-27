using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.DynamicProbe.Diff;
using ArcProbe.DynamicProbe.Heap;
using ArcProbe.Tests.Synthetic.Heap;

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
    public void Compare_ParserProducedPayloadContext_AcceptsValidPointer()
    {
        const uint blockStart = 0x08421A00u;
        var heapCapture = new SyntheticExpHeapBuilder(blockStart)
            .AddBlock(blockStart, "DU", 0x20)
            .Build();
        var pointer = Address3DS.FromUInt32(checked(blockStart + (uint)ExpHeapParser.HeaderLength + 4u));
        var parserContext = ExpHeapParser.FindContainingBlock(
            heapCapture,
            pointer,
            Address3DS.FromUInt32(blockStart));
        var captureContext = new ArcProbe.Domain.Contracts.HeapPointerContext(
            parserContext.Pointer,
            parserContext.BlockStart,
            parserContext.BlockSize,
            parserContext.OffsetInStruct,
            parserContext.Signature);
        var lookup = CreateLookupGraph();

        var conclusion = ProbeDiffAnalyzer.Compare(
            CreateProbe("1761", pointer.ToUInt32(), captureContext),
            lookup.Snapshot,
            CreateStaticAnalysis());

        Assert.True(parserContext.IsFound);
        Assert.Equal(Address3DS.FromUInt32(blockStart), parserContext.BlockStart);
        Assert.Equal(4u, parserContext.OffsetInStruct);
        Assert.Equal("NATIVE_LOOKUP_REGISTERED", conclusion.Code);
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

    [Fact]
    public void Compare_NativeCodeLookupSource_DoesNotRegisterBattleCommand()
    {
        var nodes = new[]
        {
            new XrefNode(
                "native:1761",
                "NativeCode",
                "1761",
                "synthetic://native/1761",
                "source-hash",
                "{}"),
            new XrefNode(
                "native:500",
                "NativeCode",
                "500",
                "synthetic://native/500",
                "target-hash",
                "{}"),
        };
        var edges = new[]
        {
            new XrefEdge("native:1761", "native:500", "LookupTable", "{}"),
        };

        var conclusion = ProbeDiffAnalyzer.Compare(
            CreateProbe("1761", 0, heapContext: null),
            new XrefSnapshot(nodes, edges, EmptyHashes()),
            CreateStaticAnalysis());

        Assert.Equal("NATIVE_LOOKUP_UNREGISTERED", conclusion.Code);
    }

    [Fact]
    public void Compare_ReversedLookupEdge_DoesNotRegisterBattleCommand()
    {
        var lookup = CreateLookupGraph();
        var reversed = new XrefEdge(
            "native:500",
            "command:1761",
            "LookupTable",
            "{}");

        var conclusion = ProbeDiffAnalyzer.Compare(
            CreateProbe("1761", 0, heapContext: null),
            new XrefSnapshot(lookup.Nodes, [reversed], EmptyHashes()),
            CreateStaticAnalysis());

        Assert.Equal("NATIVE_LOOKUP_UNREGISTERED", conclusion.Code);
    }

    [Fact]
    public void Compare_ForeignBattleCommandSource_DoesNotRegisterLookup()
    {
        var nodes = new[]
        {
            new XrefNode(
                "command:1761",
                "BattleCommand",
                "999",
                "synthetic://command/999",
                "source-hash",
                "{}"),
            new XrefNode(
                "native:500",
                "NativeCode",
                "500",
                "synthetic://native/500",
                "target-hash",
                "{}"),
        };
        var edges = new[]
        {
            new XrefEdge(
                "command:1761",
                "native:500",
                "LookupTable",
                "{\"commandId\":1761}"),
        };

        var conclusion = ProbeDiffAnalyzer.Compare(
            CreateProbe("1761", 0, heapContext: null),
            new XrefSnapshot(nodes, edges, EmptyHashes()),
            CreateStaticAnalysis());

        Assert.Equal("NATIVE_LOOKUP_UNREGISTERED", conclusion.Code);
    }

    [Fact]
    public void Compare_FailedCleanupCapture_ReturnsInsufficientEnvironmentConclusion()
    {
        var conclusion = ProbeDiffAnalyzer.Compare(
            CreateProbe(
                "1761",
                0,
                heapContext: null,
                detachedCleanly: false,
                diagnostics:
                [
                    new Diagnostic(
                        "GDB_DETACH_FAILED",
                        DiagnosticSeverity.Error,
                        "GDB/MI cleanup",
                        "Successful detach",
                        "No detach acknowledgement",
                        "Retry after stopping the target."),
                ]),
            CreateSnapshot(),
            CreateStaticAnalysis());

        Assert.Equal("INSUFFICIENT_ENVIRONMENT", conclusion.Code);
        Assert.Contains(
            conclusion.References,
            reference => reference == "environment:detached-cleanly=false");
    }

    [Theory]
    [InlineData("GDB_CLEANUP_DIAGNOSTIC", DiagnosticSeverity.Warning)]
    [InlineData("GDB_MEMORY_CAPTURE_FAILED", DiagnosticSeverity.Error)]
    public void Compare_CaptureDiagnosticIndicatingInvalidEvidence_ReturnsInsufficientEnvironmentConclusion(
        string code,
        DiagnosticSeverity severity)
    {
        var conclusion = ProbeDiffAnalyzer.Compare(
            CreateProbe(
                "1761",
                0,
                heapContext: null,
                diagnostics:
                [
                    new Diagnostic(
                        code,
                        severity,
                        "GDB/MI capture",
                        "Valid capture evidence",
                        "Incomplete capture",
                        "Repeat the capture after resolving the environment error."),
                ]),
            CreateSnapshot(),
            CreateStaticAnalysis());

        Assert.Equal("INSUFFICIENT_ENVIRONMENT", conclusion.Code);
        Assert.Contains(
            conclusion.References,
            reference => reference.StartsWith("environment:diagnostic:", StringComparison.Ordinal));
    }

    private static ProbeCaptureResult CreateProbe(
        string r1Decimal,
        uint returnValue,
        ArcProbe.Domain.Contracts.HeapPointerContext? heapContext,
        bool detachedCleanly = true,
        IEnumerable<Diagnostic>? diagnostics = null)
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
            detachedCleanly,
            [hit],
            diagnostics ?? []);
    }

    private static ArcProbe.Domain.Contracts.HeapPointerContext CreateValidHeapContext() =>
        new(
            HeapPointer,
            Address3DS.FromUInt32(checked(HeapPointer.ToUInt32() - (uint)ExpHeapParser.HeaderLength)),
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
