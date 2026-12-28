using System.CommandLine;
using System.CommandLine.IO;
using System.Text.Json;
using ArcProbe.Adapters.XtractQuery;
using ArcProbe.Application.Composition;
using ArcProbe.Application.UseCases;
using ArcProbe.Application.Workspace;
using ArcProbe.Cli.Commands;
using ArcProbe.Cli.Formatting;
using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Identifiers;
using ArcProbe.Domain.Schema;
using ArcProbe.Domain.Ui;
using ArcProbe.Domain.Xref;
using ArcProbe.Tests.Synthetic.Ui;
using ArcProbe.Vfs.Archives;
using ArcProbe.Xref.Queries;

namespace ArcProbe.Cli.Tests;

public sealed class UiTraceCommandTests
{
    [Fact]
    public async Task UiTraceJsonMapsRequestAndEmitsDeterministicRequiredFields()
    {
        await using var context = await UiTraceTestContext.CreateAsync();
        var xref = new FixtureXrefQuery(context.Fixture);
        var xq = new RecordingXqAnalyzer();
        var services = CreateServices(context.Fixture, xref, xq);

        var first = await InvokeAsync(
            services,
            context.Fixture,
            "json",
            includeCell: true,
            includeComparison: true);
        var second = await InvokeAsync(
            services,
            context.Fixture,
            "json",
            includeCell: true,
            includeComparison: true);

        Assert.Equal(0, first.ExitCode);
        Assert.Equal(first.Output, second.Output);
        Assert.Equal(2, xref.Queries.Count);
        Assert.All(xref.Queries, query =>
        {
            Assert.Equal(
                new CellCoordinate(context.Fixture.CellX, context.Fixture.CellY),
                query.RequestedCell);
            Assert.Contains(context.Fixture.TextureName, query.TextureKeys);
        });
        Assert.True(xq.SourceWasReadOnly);
        Assert.Equal(
            context.Fixture.ArchiveBytes,
            await File.ReadAllBytesAsync(context.Fixture.ArchivePath));

        using var document = JsonDocument.Parse(first.Output);
        var root = document.RootElement;
        Assert.Equal(context.Fixture.TextureName, root.GetProperty("textureName").GetString());
        var layout = Assert.Single(root.GetProperty("layouts").EnumerateArray());
        Assert.Equal(context.Fixture.LayoutUri, layout.GetProperty("layoutUri").GetString());
        Assert.Equal(context.Fixture.TextureName, layout.GetProperty("textureName").GetString());
        Assert.Equal(context.Fixture.CellX, layout.GetProperty("cell").GetProperty("x").GetInt32());
        Assert.Equal(context.Fixture.CellY, layout.GetProperty("cell").GetProperty("y").GetInt32());
        var script = Assert.Single(root.GetProperty("scripts").EnumerateArray());
        Assert.Equal(context.Fixture.ScriptUri, script.GetProperty("scriptUri").GetString());
        Assert.Equal("OpenMenu", script.GetProperty("caller").GetString());
        Assert.Equal("DrawIcon", script.GetProperty("callee").GetString());
        Assert.Contains(
            root.GetProperty("diagnostics").EnumerateArray(),
            diagnostic => diagnostic.GetProperty("code").GetString() == "L5-IMGC-FORMAT-001");
        Assert.Equal(
            context.Fixture.ComparisonPath,
            root.GetProperty("comparison").GetProperty("independentPath").GetString());
    }

    [Fact]
    public async Task UiTraceTableAndMarkdownAreStableAndIncludeRequiredSections()
    {
        await using var context = await UiTraceTestContext.CreateAsync();
        var services = CreateServices(
            context.Fixture,
            new FixtureXrefQuery(context.Fixture),
            new RecordingXqAnalyzer());

        var markdown = await InvokeAsync(
            services,
            context.Fixture,
            "md",
            includeCell: true,
            includeComparison: true);
        var repeatedMarkdown = await InvokeAsync(
            services,
            context.Fixture,
            "md",
            includeCell: true,
            includeComparison: true);
        var table = await InvokeAsync(
            services,
            context.Fixture,
            "table",
            includeCell: true,
            includeComparison: true);

        Assert.Equal(0, markdown.ExitCode);
        Assert.Equal(markdown.Output, repeatedMarkdown.Output);
        Assert.StartsWith(
            $"# ArcProbe ui-trace: {context.Fixture.TextureName}",
            markdown.Output,
            StringComparison.Ordinal);
        Assert.Contains("## Layouts", markdown.Output, StringComparison.Ordinal);
        Assert.Contains("## Scripts", markdown.Output, StringComparison.Ordinal);
        Assert.Contains("## Diagnostics", markdown.Output, StringComparison.Ordinal);
        Assert.Contains(
            UiTraceFixtureBuilder.DefaultComparisonFileName,
            markdown.Output,
            StringComparison.Ordinal);
        Assert.Equal(0, table.ExitCode);
        Assert.Contains("TEXTURE:", table.Output, StringComparison.Ordinal);
        Assert.Contains("COMPARISON:", table.Output, StringComparison.Ordinal);
        Assert.Contains("LAYOUTS:", table.Output, StringComparison.Ordinal);
        Assert.Contains("SCRIPTS:", table.Output, StringComparison.Ordinal);
        Assert.Contains("DIAGNOSTICS", table.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void UiTraceTableEscapesMetadataValuesLikeOtherTableCells()
    {
        var result = new UiTraceResult(
            "face|icon\\name\nline",
            null,
            [],
            [],
            []);
        var formatter = new ResultFormatter();

        var output = formatter.Format(
            result,
            OutputFormat.Table,
            "baseline|path\\name\nline");

        Assert.Contains(@"TEXTURE: face\|icon\\name line", output, StringComparison.Ordinal);
        Assert.Contains(@"COMPARISON: baseline\|path\\name line", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UiTraceOmittedCellAndComparisonUseDefaultTableFormat()
    {
        await using var context = await UiTraceTestContext.CreateAsync();
        var xref = new FixtureXrefQuery(context.Fixture);
        var services = CreateServices(context.Fixture, xref, new RecordingXqAnalyzer());

        var result = await InvokeAsync(
            services,
            context.Fixture,
            format: null,
            includeCell: false,
            includeComparison: false);

        Assert.Equal(0, result.ExitCode);
        var query = Assert.Single(xref.Queries);
        Assert.Null(query.RequestedCell);
        Assert.StartsWith($"TEXTURE: {context.Fixture.TextureName}", result.Output, StringComparison.Ordinal);
        Assert.Contains("CELL: (all)", result.Output, StringComparison.Ordinal);
        Assert.Contains("COMPARISON: (none)", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("\"textureName\"", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UiTraceEmitsCanonicallySortedSectionsForUnorderedXrefResults()
    {
        await using var context = await UiTraceTestContext.CreateAsync();
        var fixture = context.Fixture;
        var laterLayout = new UiLayoutReference(
            $"arc0://ui-trace.fa/ui/z-{fixture.LayoutPath}",
            Crc32Id.FromUInt32(fixture.TextureCrc32),
            fixture.TextureName,
            new UvRectangle(0, 0, 64, 32),
            new CellCoordinate(fixture.CellX, fixture.CellY),
            slotIndex: 3);
        var earlierLayout = new UiLayoutReference(
            $"arc0://ui-trace.fa/ui/a-{fixture.LayoutPath}",
            Crc32Id.FromUInt32(fixture.TextureCrc32),
            fixture.TextureName,
            new UvRectangle(0, 0, 64, 32),
            new CellCoordinate(fixture.CellX, fixture.CellY),
            slotIndex: 3);
        var laterCall = new XqCallReference(
            fixture.ScriptUri,
            "sub900",
            "Zulu",
            "sub901",
            "Target",
            sourceLine: 20);
        var earlierCall = new XqCallReference(
            fixture.ScriptUri,
            "sub100",
            "Alpha",
            "sub101",
            "Target",
            sourceLine: 10);
        var laterDiagnostic = new Diagnostic(
            "Z-001",
            DiagnosticSeverity.Warning,
            "synthetic://z",
            "expected",
            "actual",
            "remediation");
        var earlierDiagnostic = new Diagnostic(
            "A-001",
            DiagnosticSeverity.Warning,
            "synthetic://a",
            "expected",
            "actual",
            "remediation");
        var xref = new FixtureXrefQuery(
            fixture,
            layouts: [laterLayout, earlierLayout],
            scriptCalls: [laterCall, earlierCall],
            diagnostics: [laterDiagnostic, earlierDiagnostic]);
        var services = CreateServices(fixture, xref, new RecordingXqAnalyzer());

        var first = await InvokeAsync(
            services,
            fixture,
            "json",
            includeCell: false,
            includeComparison: false);
        var second = await InvokeAsync(
            services,
            fixture,
            "json",
            includeCell: false,
            includeComparison: false);

        Assert.Equal(0, first.ExitCode);
        Assert.Equal(first.Output, second.Output);
        using var document = JsonDocument.Parse(first.Output);
        var root = document.RootElement;
        Assert.Equal(
            [earlierLayout.LayoutUri, laterLayout.LayoutUri],
            root.GetProperty("layouts").EnumerateArray()
                .Select(layout => layout.GetProperty("layoutUri").GetString()!));
        Assert.Equal(
            ["Alpha", "Zulu"],
            root.GetProperty("scripts").EnumerateArray()
                .Select(script => script.GetProperty("caller").GetString()!));
        Assert.Equal(
            ["A-001", "Z-001"],
            root.GetProperty("diagnostics").EnumerateArray()
                .Select(diagnostic => diagnostic.GetProperty("code").GetString()!));
    }

    [Theory]
    [InlineData("json")]
    [InlineData("table")]
    [InlineData("md")]
    public async Task UiTraceFormatsCallsIndependentlyOfPermutationAndKeepsDistinctArguments(
        string format)
    {
        await using var context = await UiTraceTestContext.CreateAsync();
        var fixture = context.Fixture;
        var calls = new[]
        {
            new XqCallReference(
                fixture.ScriptUri,
                "sub100",
                "OpenMenu",
                "sub200",
                "DrawIcon",
                sourceLine: 12,
                arguments: ["slot", "cell"]),
            new XqCallReference(
                fixture.ScriptUri,
                "sub100",
                "OpenMenu",
                "sub200",
                "DrawIcon",
                sourceLine: 12,
                arguments: ["slot", "other"]),
            new XqCallReference(
                fixture.ScriptUri,
                "sub101",
                "OpenMenu",
                "sub200",
                "DrawIcon",
                sourceLine: 12,
                arguments: ["slot", "cell"]),
            new XqCallReference(
                fixture.ScriptUri,
                "sub100",
                "OpenAlternate",
                "sub200",
                "DrawIcon",
                sourceLine: 12,
                arguments: ["slot", "cell"]),
        };
        var forward = await InvokeAsync(
            CreateServices(
                fixture,
                new FixtureXrefQuery(fixture, scriptCalls: calls),
                new RecordingXqAnalyzer()),
            fixture,
            format,
            includeCell: false,
            includeComparison: false);
        var reversed = await InvokeAsync(
            CreateServices(
                fixture,
                new FixtureXrefQuery(fixture, scriptCalls: calls.Reverse().ToArray()),
                new RecordingXqAnalyzer()),
            fixture,
            format,
            includeCell: false,
            includeComparison: false);

        Assert.Equal(0, forward.ExitCode);
        Assert.Equal(forward.Output, reversed.Output);
        Assert.Contains("other", forward.Output, StringComparison.Ordinal);
        Assert.Contains("cell", forward.Output, StringComparison.Ordinal);
        Assert.Equal(
            4,
            forward.Output.Split('\n')
                .Count(line => line.Contains(fixture.ScriptUri, StringComparison.Ordinal)));
        if (format == "json")
        {
            using var document = JsonDocument.Parse(forward.Output);
            Assert.Equal(4, document.RootElement.GetProperty("scripts").GetArrayLength());
        }
    }

    [Theory]
    [InlineData("--cell-x", "1")]
    [InlineData("--cell-y", "1")]
    public async Task UiTraceRejectsPartialCellPairWithEnvironmentExitCode(
        string option,
        string value)
    {
        var root = CommandFactory.CreateRootCommand(
            (_, _) => Task.FromException<ApplicationServices>(
                new InvalidOperationException("The service factory must not run for invalid option shape.")));
        var console = new TestConsole();

        var exitCode = await root.InvokeAsync(
            [
                "ui-trace",
                "--texture",
                UiTraceFixtureBuilder.DefaultTextureName,
                option,
                value,
                "--format",
                "json",
            ],
            console);

        Assert.Equal(2, exitCode);
        using var document = JsonDocument.Parse(GetOutput(console));
        Assert.Equal(
            "L5-CLI-001",
            document.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task UiTraceMissingTextureReturnsValidationExitCode()
    {
        await using var context = await UiTraceTestContext.CreateAsync(withoutTexture: true);
        var services = CreateServices(
            context.Fixture,
            new FixtureXrefQuery(context.Fixture),
            new RecordingXqAnalyzer());

        var result = await InvokeAsync(
            services,
            context.Fixture,
            "json",
            includeCell: false,
            includeComparison: false);

        Assert.Equal(1, result.ExitCode);
        using var document = JsonDocument.Parse(result.Output);
        var diagnostic = Assert.Single(
            document.RootElement.GetProperty("diagnostics").EnumerateArray(),
            item => item.GetProperty("code").GetString() ==
                TraceMenuIconSourceUseCase.MissingTextureCode);
        Assert.Equal("ERROR", diagnostic.GetProperty("severity").GetString());
        Assert.Contains(
            context.Fixture.TextureName,
            diagnostic.GetProperty("actual").GetString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task UiTraceEnvironmentFailurePreservesEnvironmentExitCode()
    {
        await using var context = await UiTraceTestContext.CreateAsync();
        var xref = new FixtureXrefQuery(
            context.Fixture,
            new InvalidDataException("Synthetic Xref failure."));
        var services = CreateServices(
            context.Fixture,
            xref,
            new RecordingXqAnalyzer());

        var result = await InvokeAsync(
            services,
            context.Fixture,
            "json",
            includeCell: false,
            includeComparison: false);

        Assert.Equal(2, result.ExitCode);
        using var document = JsonDocument.Parse(result.Output);
        var diagnostic = Assert.Single(document.RootElement.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal(UseCaseDiagnostics.EnvironmentErrorCode, diagnostic.GetProperty("code").GetString());
        Assert.Equal("ERROR", diagnostic.GetProperty("severity").GetString());
    }

    [Theory]
    [InlineData("missing", SchemaRegistry.MissingRequiredFileCode)]
    [InlineData("invalid", SchemaRegistry.MalformedRequiredDataCode)]
    public async Task UiTraceRequiredSchemaConfigurationFailureReturnsEnvironmentExitCode(
        string scenario,
        string expectedCode)
    {
        await using var context = await UiTraceTestContext.CreateAsync();
        var methodMappingPath = Path.Combine(
            context.Fixture.SchemaDirectory,
            "methodMapping.json");
        if (scenario == "missing")
        {
            File.Delete(methodMappingPath);
        }
        else
        {
            await File.WriteAllTextAsync(methodMappingPath, "[]");
        }

        var services = CreateServices(
            context.Fixture,
            new FixtureXrefQuery(context.Fixture),
            new RecordingXqAnalyzer());

        var result = await InvokeAsync(
            services,
            context.Fixture,
            "json",
            includeCell: false,
            includeComparison: false);

        Assert.Equal(2, result.ExitCode);
        using var document = JsonDocument.Parse(result.Output);
        var diagnostic = Assert.Single(
            document.RootElement.GetProperty("diagnostics").EnumerateArray(),
            item => item.GetProperty("code").GetString() == expectedCode);
        Assert.Equal("ERROR", diagnostic.GetProperty("severity").GetString());
    }

    private static ApplicationServices CreateServices(
        UiTraceFixture fixture,
        IUiTraceXrefQuery xref,
        IUiTraceXqAnalyzer xq) =>
        new(
            workspaceLoader: new WorkspaceProfileLoader(),
            baseVfs: new ArchiveFileVfs(fixture.ArchivePath),
            inspectors: [],
            xrefQuery: new EmptyXrefQuery(),
            staticAnalyzerFactory: _ => new EmptyStaticAnalyzer(),
            dynamicProbeFactory: _ => new EmptyDynamicProbe(),
            uiTraceXqAnalyzer: xq,
            uiTraceXrefQuery: xref);

    private static async Task<CommandResult> InvokeAsync(
        ApplicationServices services,
        UiTraceFixture fixture,
        string? format,
        bool includeCell,
        bool includeComparison)
    {
        var arguments = new List<string>
        {
            "ui-trace",
            "--profile",
            fixture.ProfilePath,
            "--texture",
            fixture.TextureName,
        };
        if (includeCell)
        {
            arguments.AddRange(
            [
                "--cell-x",
                fixture.CellX.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--cell-y",
                fixture.CellY.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ]);
        }

        if (includeComparison)
        {
            arguments.AddRange(["--compare-independent", fixture.ComparisonPath]);
        }

        if (format is not null)
        {
            arguments.AddRange(["--format", format]);
        }

        var root = CommandFactory.CreateRootCommand(services);
        var console = new TestConsole();
        var exitCode = await root.InvokeAsync(arguments.ToArray(), console);
        return new CommandResult(exitCode, GetOutput(console));
    }

    private static string GetOutput(TestConsole console) =>
        console.Out.ToString() ?? throw new InvalidOperationException("The test console did not capture output.");

    private sealed record CommandResult(int ExitCode, string Output);

    private sealed class UiTraceTestContext : IAsyncDisposable
    {
        private UiTraceTestContext(UiTraceFixture fixture)
        {
            Fixture = fixture;
        }

        public UiTraceFixture Fixture { get; }

        public static async Task<UiTraceTestContext> CreateAsync(bool withoutTexture = false)
        {
            var directory = Directory.CreateTempSubdirectory("arcprobe-cli-ui-trace-").FullName;
            var builder = new UiTraceFixtureBuilder();
            if (withoutTexture)
            {
                builder.WithoutTexture();
            }

            var fixture = builder.Build(directory);
            await fixture.WriteAsync();
            return new UiTraceTestContext(fixture);
        }

        public ValueTask DisposeAsync()
        {
            if (Directory.Exists(Fixture.Directory))
            {
                Directory.Delete(Fixture.Directory, recursive: true);
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class FixtureXrefQuery : IUiTraceXrefQuery
    {
        private readonly UiTraceFixture _fixture;
        private readonly Exception? _failure;
        private readonly IReadOnlyList<UiLayoutReference>? _layouts;
        private readonly IReadOnlyList<XqCallReference>? _scriptCalls;
        private readonly IReadOnlyList<Diagnostic>? _diagnostics;

        public FixtureXrefQuery(
            UiTraceFixture fixture,
            Exception? failure = null,
            IReadOnlyList<UiLayoutReference>? layouts = null,
            IReadOnlyList<XqCallReference>? scriptCalls = null,
            IReadOnlyList<Diagnostic>? diagnostics = null)
        {
            _fixture = fixture;
            _failure = failure;
            _layouts = layouts;
            _scriptCalls = scriptCalls;
            _diagnostics = diagnostics;
        }

        public List<UiTraceXrefQuery> Queries { get; } = [];

        public Task<UiTraceXrefResult> QueryAsync(
            UiTraceXrefQuery query,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Queries.Add(query);
            if (_failure is not null)
            {
                return Task.FromException<UiTraceXrefResult>(_failure);
            }

            return Task.FromResult(new UiTraceXrefResult(
                _layouts ??
                [
                    new UiLayoutReference(
                        _fixture.LayoutUri,
                        Crc32Id.FromUInt32(_fixture.TextureCrc32),
                        _fixture.TextureName,
                        new UvRectangle(0, 0, 64, 32),
                        new CellCoordinate(_fixture.CellX, _fixture.CellY),
                        slotIndex: 3),
                ],
                [_fixture.ScriptUri],
                _scriptCalls ??
                [
                    new XqCallReference(
                        _fixture.ScriptUri,
                        "sub100",
                        "OpenMenu",
                        "sub200",
                        "DrawIcon",
                        sourceLine: 12,
                        arguments: ["slot", "cell"]),
                ],
                _diagnostics ?? []));
        }
    }

    private sealed class RecordingXqAnalyzer : IUiTraceXqAnalyzer
    {
        public bool SourceWasReadOnly { get; private set; } = true;

        public async Task<XtractQueryResult> AnalyzeAsync(
            Stream source,
            string scriptUri,
            ArcProbe.Domain.Schema.SchemaRegistry schemaRegistry,
            CancellationToken cancellationToken)
        {
            SourceWasReadOnly &= !source.CanWrite;
            await source.CopyToAsync(Stream.Null, cancellationToken);
            return new XtractQueryResult([], [], [], [], "{}", []);
        }
    }

    private sealed class EmptyXrefQuery : IXrefQuery
    {
        public Task<XrefQueryResult> QueryAsync(
            XrefQuery query,
            CancellationToken cancellationToken) =>
            Task.FromResult(new XrefQueryResult([], [], new Dictionary<string, string>()));
    }

    private sealed class EmptyStaticAnalyzer : IStaticAnalyzer
    {
        public Task<StaticAnalysisResult> AnalyzeAsync(
            StaticFunctionRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new StaticAnalysisResult(
                string.Empty,
                new XrefQueryResult([], [], new Dictionary<string, string>()),
                [],
                null));
    }

    private sealed class EmptyDynamicProbe : IDynamicProbe
    {
        public Task<ProbeCaptureResult> CaptureAsync(
            ProbeSpec spec,
            CancellationToken cancellationToken) =>
            Task.FromResult(new ProbeCaptureResult(
                spec.TargetAddress,
                null,
                detachedCleanly: true,
                [],
                []));
    }
}
