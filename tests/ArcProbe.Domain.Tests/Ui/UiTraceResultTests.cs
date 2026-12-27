using System.Text.Json;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Identifiers;
using ArcProbe.Domain.Ui;
using ArcProbe.Domain.Xref;

namespace ArcProbe.Domain.Tests.Ui;

public sealed class UiTraceResultTests
{
    [Fact]
    public void ConstructorSortsLayoutPathsAndScriptCallsDeterministically()
    {
        var layouts = new List<UiLayoutReference>
        {
            Layout("romfs:/ui/z.xa", "z_icon.xi", 2, 1),
            Layout("romfs:/ui/a.xa", "b_icon.xi", 1, 0),
            Layout("romfs:/ui/a.xa", "a_icon.xi", 0, 1),
        };
        var calls = new List<XqCallReference>
        {
            new("romfs:/script/z.xq", "Open", "Draw", 20),
            new("romfs:/script/a.xq", "Open", "Select", 30),
            new("romfs:/script/a.xq", "Open", "Draw", 10),
        };

        var result = new UiTraceResult(
            "face_icon.xi",
            new CellCoordinate(2, 1),
            layouts,
            calls,
            [new Diagnostic("L5-TEST-001", DiagnosticSeverity.Info, "test", "a", "b", "none")]);

        Assert.Equal(
            ["romfs:/ui/a.xa", "romfs:/ui/a.xa", "romfs:/ui/z.xa"],
            result.Layouts.Select(layout => layout.LayoutUri));
        Assert.Equal(
            ["a_icon.xi", "b_icon.xi", "z_icon.xi"],
            result.Layouts.Select(layout => layout.TextureName));
        Assert.Equal(
            [
                ("romfs:/script/a.xq", "Draw", 10),
                ("romfs:/script/a.xq", "Select", 30),
                ("romfs:/script/z.xq", "Draw", 20),
            ],
            result.ScriptCalls.Select(call => (call.ScriptUri, call.Callee, call.SourceLine)));
    }

    [Fact]
    public void ConstructorCopiesInputsIntoReadOnlyCollections()
    {
        var layouts = new List<UiLayoutReference> { Layout("romfs:/ui/a.xa", "icon.xi", 0, 0) };
        var calls = new List<XqCallReference> { new("romfs:/script/a.xq", "Open", "Draw") };
        var diagnostics = new List<Diagnostic>();

        var result = new UiTraceResult(
            "icon.xi",
            requestedCell: null,
            layouts,
            calls,
            diagnostics);
        layouts.Clear();
        calls.Clear();
        diagnostics.Add(new Diagnostic("L5-TEST-001", DiagnosticSeverity.Info, "test", "a", "b", "none"));

        Assert.Single(result.Layouts);
        Assert.Single(result.ScriptCalls);
        Assert.Empty(result.Diagnostics);
        var layoutCollection = Assert.IsAssignableFrom<ICollection<UiLayoutReference>>(result.Layouts);
        var callCollection = Assert.IsAssignableFrom<ICollection<XqCallReference>>(result.ScriptCalls);
        Assert.True(layoutCollection.IsReadOnly);
        Assert.True(callCollection.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => layoutCollection.Clear());
        Assert.Throws<NotSupportedException>(() => callCollection.Clear());
    }

    [Fact]
    public void ConstructorSortsScriptCallsByTheCompleteSemanticKeyForEveryPermutation()
    {
        var calls = new[]
        {
            Call("romfs:/script/a.xq", "sub100", "Open", "sub200", "Draw", 10, ["slot"]),
            Call("romfs:/script/a.xq", "sub100", "Open", "sub200", "Draw", 10, ["slot", "cell"]),
            Call("romfs:/script/a.xq", "sub100", "Open", "sub200", "DrawAlternate", 10, ["slot"]),
            Call("romfs:/script/a.xq", "sub100", "OpenAlternate", "sub200", "Draw", 10, ["slot"]),
            Call("romfs:/script/a.xq", "sub100", "Open", "sub201", "Draw", 10, ["slot"]),
            Call(
                "romfs:/script/a.xq",
                "sub100",
                "Open",
                "sub200",
                "Draw",
                10,
                ["slot"],
                calleeScriptUri: "romfs:/script/b.xq"),
            Call("romfs:/script/a.xq", "sub100", "Open", "sub200", "Draw", 11, ["slot"]),
            Call("romfs:/script/a.xq", "sub101", "Open", "sub200", "Draw", 10, ["slot"]),
            Call("romfs:/script/b.xq", "sub100", "Open", "sub200", "Draw", 10, ["slot"]),
            Call("romfs:/script/a.xq", "sub100", "Open", "sub200", "Draw", int.MaxValue, ["line"]),
            Call("romfs:/script/a.xq", "sub100", "Open", "sub200", "Draw", null, ["line"]),
        };
        var reference = new UiTraceResult("icon.xi", null, [], calls, []);
        var permutations = new[]
        {
            calls.Reverse().ToArray(),
            [
                calls[4],
                calls[8],
                calls[0],
                calls[10],
                calls[6],
                calls[2],
                calls[7],
                calls[9],
                calls[1],
                calls[5],
                calls[3],
            ],
        };

        var expectedKeys = reference.ScriptCalls.Select(call => call.CreateSemanticKey()).ToArray();
        Assert.Equal(calls.Length, expectedKeys.Distinct(StringComparer.Ordinal).Count());
        foreach (var permutation in permutations)
        {
            var result = new UiTraceResult("icon.xi", null, [], permutation, []);
            Assert.Equal(
                expectedKeys,
                result.ScriptCalls.Select(call => call.CreateSemanticKey()));
        }
    }

    [Fact]
    public void ConstructorUsesTextureCrc32ToBreakLayoutSortTies()
    {
        var highCrcLayout = Layout("romfs:/ui/a.xa", "icon.xi", 0, 0, 0x00000002);
        var lowCrcLayout = Layout("romfs:/ui/a.xa", "icon.xi", 0, 0, 0x00000001);

        var result = new UiTraceResult(
            "icon.xi",
            requestedCell: null,
            [highCrcLayout, lowCrcLayout],
            [],
            []);

        Assert.Equal(
            [0x00000001U, 0x00000002U],
            result.Layouts.Select(layout => layout.TextureCrc32.Value));
    }

    [Fact]
    public void ConstructorSortsDiagnosticsUsingAllStableFields()
    {
        var diagnostics = new List<Diagnostic>
        {
            new("L5-Z-001", DiagnosticSeverity.Info, "z", "expected", "actual", "hint"),
            new("L5-A-001", DiagnosticSeverity.Warning, "b", "expected", "actual", "hint"),
            new("L5-A-001", DiagnosticSeverity.Error, "z", "expected", "actual", "hint"),
            new("L5-A-001", DiagnosticSeverity.Error, "a", "expected", "z-actual", "hint"),
            new("L5-A-001", DiagnosticSeverity.Error, "a", "expected", "a-actual", "hint"),
        };

        var result = new UiTraceResult(
            "icon.xi",
            requestedCell: null,
            [],
            [],
            diagnostics);

        Assert.Equal(
            [
                ("L5-A-001", DiagnosticSeverity.Warning, "b", "actual"),
                ("L5-A-001", DiagnosticSeverity.Error, "a", "a-actual"),
                ("L5-A-001", DiagnosticSeverity.Error, "a", "z-actual"),
                ("L5-A-001", DiagnosticSeverity.Error, "z", "actual"),
                ("L5-Z-001", DiagnosticSeverity.Info, "z", "actual"),
            ],
            result.Diagnostics.Select(diagnostic =>
                (diagnostic.Code, diagnostic.Severity, diagnostic.Location, diagnostic.Actual)));
    }

    [Fact]
    public void DirectJsonSerializationDoesNotExposeDuplicateAliases()
    {
        var result = new UiTraceResult(
            "icon.xi",
            new CellCoordinate(1, 2),
            [Layout("romfs:/ui/a.xa", "icon.xi", 1, 0)],
            [new XqCallReference("romfs:/script/a.xq", "Open", "Draw")],
            []);

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(result));
        var root = document.RootElement;
        var layout = Assert.Single(root.GetProperty("Layouts").EnumerateArray());
        var texture = layout.GetProperty("Texture");
        var uv = layout.GetProperty("UvRectangle");

        Assert.True(root.TryGetProperty("RequestedTextureName", out _));
        Assert.False(root.TryGetProperty("TextureName", out _));
        Assert.False(layout.TryGetProperty("LayoutPath", out _));
        Assert.False(layout.TryGetProperty("TextureName", out _));
        Assert.False(layout.TryGetProperty("TextureCrc32", out _));
        Assert.False(layout.TryGetProperty("Uv", out _));
        Assert.False(layout.TryGetProperty("Cell", out _));
        Assert.False(layout.TryGetProperty("Slot", out _));
        Assert.False(texture.TryGetProperty("TextureName", out _));
        Assert.False(texture.TryGetProperty("Crc32Hex", out _));
        Assert.False(uv.TryGetProperty("Left", out _));
        Assert.False(uv.TryGetProperty("Width", out _));
    }

    private static UiLayoutReference Layout(
        string layoutUri,
        string textureName,
        int cellX,
        int slotIndex,
        uint crc32 = 0x1234ABCD)
    {
        return new UiLayoutReference(
            layoutUri,
            Crc32Id.FromUInt32(crc32),
            textureName,
            new UvRectangle(0, 0, 1, 1),
            new CellCoordinate(cellX, 0),
            slotIndex);
    }

    private static XqCallReference Call(
        string scriptUri,
        string callerSubId,
        string callerName,
        string calleeSubId,
        string calleeName,
        int? sourceLine,
        IEnumerable<string> arguments,
        string? calleeScriptUri = null) =>
        new(
            scriptUri,
            callerSubId,
            callerName,
            calleeSubId,
            calleeName,
            sourceLine,
            arguments,
            calleeScriptUri);
}
