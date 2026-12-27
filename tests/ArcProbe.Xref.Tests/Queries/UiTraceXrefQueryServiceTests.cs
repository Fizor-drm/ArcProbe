using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Ui;
using ArcProbe.Xref.Model;
using ArcProbe.Xref.Queries;

namespace ArcProbe.Xref.Tests.Queries;

public sealed class UiTraceXrefQueryServiceTests
{
    private const uint TextureCrc32 = 0x1234ABCD;
    private const string TextureName = "synthetic_texture.xi";
    private const string LayoutUri = "synthetic://ui/menu.xa";
    private const string ScriptUri = "synthetic://scripts/menu.xq";

    [Fact]
    public async Task QueryDecodesLayoutsAndCallsFromUiAndXqEdges()
    {
        var dependency = new FakeQuery(CreateGraph());
        var service = new UiTraceXrefQueryService(dependency);

        var result = await service.QueryAsync(
            new UiTraceXrefQuery([TextureName], new CellCoordinate(3, 4)),
            CancellationToken.None);

        var layout = Assert.Single(result.Layouts);
        Assert.Equal(LayoutUri, layout.LayoutUri);
        Assert.Equal(TextureName, layout.TextureName);
        Assert.Equal(TextureCrc32, layout.TextureCrc32.Value);
        Assert.Equal(new CellCoordinate(3, 4), layout.CellCoordinate);
        Assert.Equal(2, layout.SlotIndex);
        Assert.Equal(new UvRectangle(0.25f, 0.5f, 0.5f, 0.75f), layout.UvRectangle);
        Assert.Equal([ScriptUri], result.ScriptUris);
        var call = Assert.Single(result.ScriptCalls);
        Assert.Equal(ScriptUri, call.ScriptUri);
        Assert.Equal("OpenMenu", call.Caller);
        Assert.Equal("DrawIcon", call.Callee);
        Assert.Equal(["slot", "cell"], call.Arguments);
        Assert.Equal(12, call.SourceLine);
        Assert.Empty(result.Diagnostics);
        Assert.Equal(
            [
                new XrefQuery(TextureName, "FaceIconCell"),
                new XrefQuery(LayoutUri, "UiLayout"),
                new XrefQuery("sub100", "XqScript"),
            ],
            dependency.Queries);
    }

    [Fact]
    public async Task QueryReturnsDiagnosticForMalformedEdgeMetadata()
    {
        var texture = Node("face-icon-cell:" + TextureName, "FaceIconCell", TextureName, "texture://" + TextureName);
        var layout = Node("ui-layout:" + LayoutUri, "UiLayout", LayoutUri, LayoutUri);
        var dependency = new FakeQuery(new Dictionary<XrefQuery, XrefQueryResult>
        {
            [new XrefQuery(TextureName, "FaceIconCell")] = Result(
                [layout, texture],
                [new XrefEdge(layout.Id, texture.Id, XrefRelations.ReferencesTexture, "{}")]),
        });
        var service = new UiTraceXrefQueryService(dependency);

        var result = await service.QueryAsync(
            new UiTraceXrefQuery([TextureName]),
            CancellationToken.None);

        Assert.Empty(result.Layouts);
        Assert.Empty(result.ScriptUris);
        Assert.Empty(result.ScriptCalls);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(UiTraceXrefQueryService.MalformedMetadataCode, diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.StartsWith("ReferencesTexture:", diagnostic.Location, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QueryPropagatesCancellationFromTheGraphDependency()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var service = new UiTraceXrefQueryService(new CancellationQuery());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.QueryAsync(
            new UiTraceXrefQuery([TextureName]),
            source.Token));
    }

    [Fact]
    public async Task QueryDeduplicatesAndSortsCallsUsingTheirCompleteSemanticKey()
    {
        var forward = await new UiTraceXrefQueryService(new FakeQuery(CreateCallVariantGraph(reverse: false)))
            .QueryAsync(new UiTraceXrefQuery([TextureName]), CancellationToken.None);
        var reversed = await new UiTraceXrefQueryService(new FakeQuery(CreateCallVariantGraph(reverse: true)))
            .QueryAsync(new UiTraceXrefQuery([TextureName]), CancellationToken.None);

        Assert.Equal(6, forward.ScriptCalls.Count);
        Assert.Equal(
            forward.ScriptCalls.Select(call => call.CreateSemanticKey()),
            reversed.ScriptCalls.Select(call => call.CreateSemanticKey()));
        Assert.Contains(forward.ScriptCalls, call => call.Arguments!.SequenceEqual(["slot", "other"]));
        Assert.Contains(forward.ScriptCalls, call => call.CalleeName == "DrawAlternate");
        Assert.Contains(forward.ScriptCalls, call => call.CallerName == "OpenAlternate");
        Assert.Contains(forward.ScriptCalls, call => call.CalleeSubId == "sub201");
        Assert.Contains(forward.ScriptCalls, call => call.CalleeScriptUri == "synthetic://scripts/other.xq");
    }

    private static Dictionary<XrefQuery, XrefQueryResult> CreateGraph()
    {
        var texture = Node(
            "face-icon-cell:" + TextureName,
            "FaceIconCell",
            TextureName,
            "texture://" + TextureName);
        var layout = Node("ui-layout:" + LayoutUri, "UiLayout", LayoutUri, LayoutUri);
        var script = Node("xq-script:sub100", "XqScript", "sub100", ScriptUri);
        var callee = Node("xq-script:sub200", "XqScript", "sub200", ScriptUri);
        var textureEdge = new XrefEdge(
            layout.Id,
            texture.Id,
            XrefRelations.ReferencesTexture,
            $$"""
                {"cellX":3,"cellY":4,"slotIndex":2,"textureCrc32":"0x{{TextureCrc32:X8}}","textureName":"{{TextureName}}","uvMaxU":0.5,"uvMaxV":0.75,"uvMinU":0.25,"uvMinV":0.5}
                """);
        var controlsEdge = new XrefEdge(
            script.Id,
            layout.Id,
            XrefRelations.ControlsUiLayout,
            $$"""{"layoutUri":"{{LayoutUri}}","sourceLine":10}""");
        var callEdge = new XrefEdge(
            script.Id,
            callee.Id,
            XrefRelations.CallsExternalSub,
            """{"arguments":["slot","cell"],"calleeMappedName":"DrawIcon","calleeSubId":"sub200","callerMappedName":"OpenMenu","callerSubId":"sub100","sourceLine":12}""");
        return new Dictionary<XrefQuery, XrefQueryResult>
        {
            [new XrefQuery(TextureName, "FaceIconCell")] = Result([layout, texture], [textureEdge]),
            [new XrefQuery(LayoutUri, "UiLayout")] = Result([layout, script], [controlsEdge]),
            [new XrefQuery("sub100", "XqScript")] = Result([script, callee], [callEdge]),
        };
    }

    private static Dictionary<XrefQuery, XrefQueryResult> CreateCallVariantGraph(bool reverse)
    {
        var texture = Node(
            "face-icon-cell:" + TextureName,
            "FaceIconCell",
            TextureName,
            "texture://" + TextureName);
        var layout = Node("ui-layout:" + LayoutUri, "UiLayout", LayoutUri, LayoutUri);
        var script = Node("xq-script:sub100", "XqScript", "sub100", ScriptUri);
        var callee = Node("xq-script:sub200", "XqScript", "sub200", ScriptUri);
        var rawCallee = Node("xq-script:sub201", "XqScript", "sub201", ScriptUri);
        var textureEdge = new XrefEdge(
            layout.Id,
            texture.Id,
            XrefRelations.ReferencesTexture,
            $$"""
                {"cellX":3,"cellY":4,"slotIndex":2,"textureCrc32":"0x{{TextureCrc32:X8}}","textureName":"{{TextureName}}","uvMaxU":0.5,"uvMaxV":0.75,"uvMinU":0.25,"uvMinV":0.5}
                """);
        var controlsEdge = new XrefEdge(
            script.Id,
            layout.Id,
            XrefRelations.ControlsUiLayout,
            $$"""{"layoutUri":"{{LayoutUri}}","sourceLine":10}""");
        var callEdges = new List<XrefEdge>
        {
            CallEdge(
                script.Id,
                callee.Id,
                "sub100",
                "OpenMenu",
                "sub200",
                "DrawIcon",
                sourceLine: 12,
                arguments: """["slot","cell"]"""),
            CallEdge(
                script.Id,
                callee.Id,
                "sub100",
                "  OpenMenu  ",
                "sub200",
                "DrawIcon",
                sourceLine: 12,
                arguments: """["slot","cell"]""",
                reverseMetadataOrder: true),
            CallEdge(
                script.Id,
                callee.Id,
                "sub100",
                "OpenMenu",
                "sub200",
                "DrawIcon",
                sourceLine: 12,
                arguments: """["slot","other"]"""),
            CallEdge(
                script.Id,
                callee.Id,
                "sub100",
                "OpenMenu",
                "sub200",
                "DrawAlternate",
                sourceLine: 12,
                arguments: """["slot","cell"]"""),
            CallEdge(
                script.Id,
                callee.Id,
                "sub100",
                "OpenAlternate",
                "sub200",
                "DrawIcon",
                sourceLine: 12,
                arguments: """["slot","cell"]"""),
            CallEdge(
                script.Id,
                rawCallee.Id,
                "sub100",
                "OpenMenu",
                "sub201",
                "DrawIcon",
                sourceLine: 12,
                arguments: """["slot","cell"]"""),
            CallEdge(
                script.Id,
                callee.Id,
                "sub100",
                "OpenMenu",
                "sub200",
                "DrawIcon",
                sourceLine: 12,
                arguments: """["slot","cell"]""",
                calleeScriptUri: "synthetic://scripts/other.xq"),
        };
        if (reverse)
        {
            callEdges.Reverse();
        }

        return new Dictionary<XrefQuery, XrefQueryResult>
        {
            [new XrefQuery(TextureName, "FaceIconCell")] = Result([layout, texture], [textureEdge]),
            [new XrefQuery(LayoutUri, "UiLayout")] = Result([layout, script], [controlsEdge]),
            [new XrefQuery("sub100", "XqScript")] = Result(
                [script, callee, rawCallee],
                callEdges),
        };
    }

    private static XrefEdge CallEdge(
        string sourceId,
        string targetId,
        string callerSubId,
        string callerMappedName,
        string calleeSubId,
        string calleeMappedName,
        int sourceLine,
        string arguments,
        string? calleeScriptUri = null,
        bool reverseMetadataOrder = false)
    {
        var calleeScriptProperty = calleeScriptUri is null
            ? string.Empty
            : $",\"calleeScriptUri\":\"{calleeScriptUri}\"";
        var metadata = reverseMetadataOrder
            ? $$"""{"sourceLine":{{sourceLine}},"arguments":{{arguments}},"calleeMappedName":"{{calleeMappedName}}","calleeSubId":"{{calleeSubId}}","callerMappedName":"{{callerMappedName}}","callerSubId":"{{callerSubId}}"{{calleeScriptProperty}}}"""
            : $$"""{"callerSubId":"{{callerSubId}}","callerMappedName":"{{callerMappedName}}","calleeSubId":"{{calleeSubId}}","calleeMappedName":"{{calleeMappedName}}","sourceLine":{{sourceLine}},"arguments":{{arguments}}{{calleeScriptProperty}}}""";
        return new XrefEdge(sourceId, targetId, XrefRelations.CallsExternalSub, metadata);
    }

    private static XrefQueryResult Result(
        IReadOnlyList<XrefNode> nodes,
        IReadOnlyList<XrefEdge> edges) =>
        new(nodes, edges, new Dictionary<string, string>());

    private static XrefNode Node(
        string id,
        string kind,
        string domainKey,
        string sourceUri) =>
        new(id, kind, domainKey, sourceUri, "sha256:fixture", "{}");

    private sealed class FakeQuery : IXrefQuery
    {
        private readonly IReadOnlyDictionary<XrefQuery, XrefQueryResult> _results;

        public FakeQuery(IReadOnlyDictionary<XrefQuery, XrefQueryResult> results)
        {
            _results = results;
        }

        public List<XrefQuery> Queries { get; } = [];

        public Task<XrefQueryResult> QueryAsync(XrefQuery query, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Queries.Add(query);
            return Task.FromResult(
                _results.TryGetValue(query, out var result)
                    ? result
                    : new XrefQueryResult([], [], new Dictionary<string, string>()));
        }
    }

    private sealed class CancellationQuery : IXrefQuery
    {
        public Task<XrefQueryResult> QueryAsync(XrefQuery query, CancellationToken cancellationToken) =>
            Task.FromException<XrefQueryResult>(new OperationCanceledException(cancellationToken));
    }
}
