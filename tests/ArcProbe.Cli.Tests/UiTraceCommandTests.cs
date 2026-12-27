using System.CommandLine;
using System.CommandLine.IO;
using System.Text.Json;
using ArcProbe.Adapters.XtractQuery;
using ArcProbe.Application.Composition;
using ArcProbe.Application.UseCases;
using ArcProbe.Application.Workspace;
using ArcProbe.Cli.Commands;
using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Identifiers;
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
        string format,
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

        arguments.AddRange(["--format", format]);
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

    private sealed class FixtureXrefQuery(
        UiTraceFixture fixture,
        Exception? failure = null) : IUiTraceXrefQuery
    {
        public List<UiTraceXrefQuery> Queries { get; } = [];

        public Task<UiTraceXrefResult> QueryAsync(
            UiTraceXrefQuery query,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Queries.Add(query);
            if (failure is not null)
            {
                return Task.FromException<UiTraceXrefResult>(failure);
            }

            return Task.FromResult(new UiTraceXrefResult(
                [
                    new UiLayoutReference(
                        fixture.LayoutUri,
                        Crc32Id.FromUInt32(fixture.TextureCrc32),
                        fixture.TextureName,
                        new UvRectangle(0, 0, 64, 32),
                        new CellCoordinate(fixture.CellX, fixture.CellY),
                        slotIndex: 3),
                ],
                [fixture.ScriptUri],
                [
                    new XqCallReference(
                        fixture.ScriptUri,
                        "sub100",
                        "OpenMenu",
                        "sub200",
                        "DrawIcon",
                        sourceLine: 12,
                        arguments: ["slot", "cell"]),
                ],
                []));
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
