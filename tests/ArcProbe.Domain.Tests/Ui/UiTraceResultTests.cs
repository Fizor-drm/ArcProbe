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

    private static UiLayoutReference Layout(
        string layoutUri,
        string textureName,
        int cellX,
        int slotIndex)
    {
        return new UiLayoutReference(
            layoutUri,
            Crc32Id.FromUInt32(0x1234ABCD),
            textureName,
            new UvRectangle(0, 0, 1, 1),
            new CellCoordinate(cellX, 0),
            slotIndex);
    }
}
