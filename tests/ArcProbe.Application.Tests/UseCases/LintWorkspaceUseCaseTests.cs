using System.Buffers.Binary;
using ArcProbe.Adapters.Gdb;
using ArcProbe.Application.UseCases;
using ArcProbe.Application.Workspace;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Workspace;
using ArcProbe.Inspectors.CfgBin;
using ArcProbe.Tests.Synthetic.Archives;
using ArcProbe.Tests.Synthetic.CfgBin;
using ArcProbe.Tests.Synthetic.Ips;
using ArcProbe.Vfs.Archives;

namespace ArcProbe.Application.Tests.UseCases;

public sealed class LintWorkspaceUseCaseTests
{
    [Fact]
    public async Task ExecuteAggregatesConfiguredInspectorDiagnosticsInConfigurationOrder()
    {
        var workspace = UseCaseTestData.CreateWorkspace();
        var vfs = new FixtureVfs();
        var warning = Diagnostic("SYNTHETIC-WARNING", DiagnosticSeverity.Warning);
        var error = Diagnostic("SYNTHETIC-ERROR", DiagnosticSeverity.Error);
        var info = Diagnostic("SYNTHETIC-INFO", DiagnosticSeverity.Info);
        var first = new RecordingInspector([warning, error]);
        var second = new RecordingInspector([info]);
        var useCase = new LintWorkspaceUseCase(
            new FixtureWorkspaceLoader(workspace),
            [first, second]);

        var result = await useCase.ExecuteAsync(
            workspace,
            vfs,
            "synthetic/cfg.bin",
            CancellationToken.None);

        Assert.Equal("FAILED", result.Status);
        Assert.Equal(1, result.ErrorCount);
        Assert.Equal(1, result.WarningCount);
        Assert.Equal([warning, error, info], result.Diagnostics);
        Assert.Same(warning, result.Diagnostics[0]);
        Assert.Same(error, result.Diagnostics[1]);
        Assert.Same(info, result.Diagnostics[2]);
        Assert.Equal(
            ["synthetic/cfg.bin", "synthetic/cfg.bin"],
            first.Contexts.Concat(second.Contexts).Select(context => context.VirtualPath));
        Assert.All(first.Contexts.Concat(second.Contexts), context => Assert.Same(vfs, context.Vfs));
    }

    [Fact]
    public async Task ExecuteLoadsProfileAndMapsValidationFailureToStableDiagnostic()
    {
        var loader = new FailingWorkspaceLoader(
            new WorkspaceProfileValidationException("gdbStub.port", "The port is invalid."));
        var useCase = new LintWorkspaceUseCase(loader, []);

        var result = await useCase.ExecuteAsync(
            "synthetic.profile.json",
            new FixtureVfs(),
            "synthetic/cfg.bin",
            CancellationToken.None);

        Assert.Equal("FAILED", result.Status);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("L5-PROFILE-001", diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("gdbStub.port", diagnostic.Location);
    }

    [Fact]
    public async Task ExecuteMapsAdapterFailureAndContinuesWithRemainingInspectors()
    {
        var workspace = UseCaseTestData.CreateWorkspace();
        var failure = new GdbMiAdapterException(
            GdbMiAdapterFailureKind.ConnectionFailed,
            "Synthetic connection failure.",
            command: null,
            response: null);
        var successful = new RecordingInspector(
            [Diagnostic("SYNTHETIC-OK", DiagnosticSeverity.Info)]);
        var useCase = new LintWorkspaceUseCase(
            new FixtureWorkspaceLoader(workspace),
            [new FailingInspector(failure), successful]);

        var result = await useCase.ExecuteAsync(
            workspace,
            new FixtureVfs(),
            "synthetic/cfg.bin",
            CancellationToken.None);

        Assert.Equal("FAILED", result.Status);
        Assert.Equal(2, result.Diagnostics.Count);
        Assert.Equal("L5-ADAPTER-001", result.Diagnostics[0].Code);
        Assert.Equal(DiagnosticSeverity.Error, result.Diagnostics[0].Severity);
        Assert.Equal("SYNTHETIC-OK", result.Diagnostics[1].Code);
    }

    [Fact]
    public async Task ExecuteMapsCancellationToStableDiagnostic()
    {
        var workspace = UseCaseTestData.CreateWorkspace();
        var useCase = new LintWorkspaceUseCase(
            new FixtureWorkspaceLoader(workspace),
            [new FailingInspector(new OperationCanceledException("Synthetic cancellation."))]);

        var result = await useCase.ExecuteAsync(
            workspace,
            new FixtureVfs(),
            "synthetic/cfg.bin",
            CancellationToken.None);

        Assert.Equal("FAILED", result.Status);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("L5-CANCEL-001", diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }

    [Theory]
    [InlineData(null, "data/a.cfg.bin|other/c.cfg.bin")]
    [InlineData("auto", "data/a.cfg.bin|other/c.cfg.bin")]
    [InlineData("cfg", "data/a.cfg.bin|other/c.cfg.bin")]
    [InlineData("all", "data/a.cfg.bin|data/b.bin|other/c.cfg.bin")]
    public async Task ExecuteRequestScopeSelectsArchiveTargets(
        string? scope,
        string expectedPaths)
    {
        var workspace = UseCaseTestData.CreateWorkspace(modCodeIpsPath: null);
        var archive = new SyntheticArc0Builder()
            .AddFile("data/a.cfg.bin", [0x01])
            .AddFile("data/b.bin", [0x02])
            .AddFile("other/c.cfg.bin", [0x03])
            .Build();
        var archivePath = Path.Combine(
            Path.GetTempPath(),
            $"arcprobe-lint-{Guid.NewGuid():N}.fa");
        await File.WriteAllBytesAsync(archivePath, archive);
        try
        {
            var inspector = new RecordingInspector([]);
            var useCase = new LintWorkspaceUseCase(
                new FixtureWorkspaceLoader(workspace),
                [inspector]);

            await useCase.ExecuteAsync(
                new LintWorkspaceRequest(
                    "synthetic.profile.json",
                    archivePath,
                    Scope: scope),
                new FixtureVfs(),
                CancellationToken.None);

            Assert.Equal(
                expectedPaths.Split('|'),
                inspector.Contexts.Select(context => context.VirtualPath));
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    [Fact]
    public async Task ExecuteRequestLoadsCompressedLevel5ArchiveThroughStreamingFactory()
    {
        var workspace = UseCaseTestData.CreateWorkspace(modCodeIpsPath: null);
        var archive = new Level5Arc0ArchiveBuilder()
            .AddFile("data", "a.cfg.bin", [0x01])
            .AddFile("data", "b.bin", [0x02])
            .WithMethods(3, 0, 2, 1)
            .Build();
        var archivePath = Path.Combine(
            Path.GetTempPath(),
            $"arcprobe-lint-level5-{Guid.NewGuid():N}.fa");
        await File.WriteAllBytesAsync(archivePath, archive);
        try
        {
            var inspector = new RecordingInspector([]);
            var useCase = new LintWorkspaceUseCase(
                new FixtureWorkspaceLoader(workspace),
                [inspector]);

            await useCase.ExecuteAsync(
                new LintWorkspaceRequest(
                    "synthetic.profile.json",
                    archivePath,
                    Scope: "auto"),
                new FixtureVfs(),
                CancellationToken.None);

            Assert.Equal(
                ["data/a.cfg.bin"],
                inspector.Contexts.Select(context => context.VirtualPath));
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    [Theory]
    [InlineData("cfg")]
    [InlineData("auto")]
    public async Task ExecuteRequestScopeOnMixedRealArchiveSelectsOnlyRealCfgTargets(string scope)
    {
        var workspace = UseCaseTestData.CreateWorkspace(modCodeIpsPath: null);
        var archive = CreateMixedRealArchive();
        var archivePath = Path.Combine(
            Path.GetTempPath(),
            $"arcprobe-lint-mixed-level5-{Guid.NewGuid():N}.fa");
        await File.WriteAllBytesAsync(archivePath, archive);
        try
        {
            var inspector = new RecordingInspector([]);
            var useCase = new LintWorkspaceUseCase(
                new FixtureWorkspaceLoader(workspace),
                [inspector]);

            var result = await useCase.ExecuteAsync(
                new LintWorkspaceRequest(
                    "synthetic.profile.json",
                    archivePath,
                    Scope: scope),
                new FixtureVfs(),
                CancellationToken.None);

            Assert.True(
                result.ErrorCount == 0,
                string.Join(" | ", result.Diagnostics.Select(diagnostic =>
                    $"{diagnostic.Code}: {diagnostic.Actual}")));
            Assert.Empty(result.Diagnostics);
            Assert.Equal(
                ["assets/mixed.cfg.bin"],
                inspector.Contexts.Select(context => context.VirtualPath));
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    [Fact]
    public async Task ExecuteRequestAllScopeReportsDeterministicInformationalSkipsForUnmigratedRealAssets()
    {
        var workspace = UseCaseTestData.CreateWorkspace(modCodeIpsPath: null);
        var archive = CreateMixedRealArchive();
        var archivePath = Path.Combine(
            Path.GetTempPath(),
            $"arcprobe-lint-mixed-level5-all-{Guid.NewGuid():N}.fa");
        await File.WriteAllBytesAsync(archivePath, archive);
        try
        {
            var inspector = new RecordingInspector([]);
            var useCase = new LintWorkspaceUseCase(
                new FixtureWorkspaceLoader(workspace),
                [inspector, new CfgBinInspector()]);

            var result = await useCase.ExecuteAsync(
                new LintWorkspaceRequest(
                    "synthetic.profile.json",
                    archivePath,
                    Scope: LintWorkspaceRequest.AllScope),
                new FixtureVfs(),
                CancellationToken.None);

            Assert.Equal("PASS", result.Status);
            Assert.Equal(0, result.ErrorCount);
            Assert.Equal(
                ["assets/mixed.cfg.bin"],
                inspector.Contexts.Select(context => context.VirtualPath));
            Assert.Collection(
                result.Diagnostics,
                diagnostic =>
                {
                    Assert.Equal("L5-LINT-SKIP-001", diagnostic.Code);
                    Assert.Equal(DiagnosticSeverity.Info, diagnostic.Severity);
                    Assert.Equal("assets/ui/layout.xa", diagnostic.Location);
                    Assert.Contains("ANMC", diagnostic.Actual, StringComparison.Ordinal);
                },
                diagnostic =>
                {
                    Assert.Equal("L5-LINT-SKIP-001", diagnostic.Code);
                    Assert.Equal(DiagnosticSeverity.Info, diagnostic.Severity);
                    Assert.Equal("assets/ui/texture.xi", diagnostic.Location);
                    Assert.Contains("IMGC", diagnostic.Actual, StringComparison.Ordinal);
                });
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteRequestAllScopeSkipsSyntheticCodecsInRealXpckAndXfsp(bool isXfsp)
    {
        var workspace = UseCaseTestData.CreateWorkspace(modCodeIpsPath: null);
        var archive = CreateRealXpckArchive(isXfsp);
        var archivePath = Path.Combine(
            Path.GetTempPath(),
            $"arcprobe-lint-real-xpck-{Guid.NewGuid():N}{(isXfsp ? ".xk" : ".xpck")}");
        await File.WriteAllBytesAsync(archivePath, archive);
        try
        {
            var inspector = new RecordingInspector([]);
            var useCase = new LintWorkspaceUseCase(
                new FixtureWorkspaceLoader(workspace),
                [inspector]);

            var result = await useCase.ExecuteAsync(
                new LintWorkspaceRequest(
                    "synthetic.profile.json",
                    archivePath,
                    Scope: LintWorkspaceRequest.AllScope),
                new FixtureVfs(),
                CancellationToken.None);

            Assert.Equal("PASS", result.Status);
            Assert.Empty(inspector.Contexts);
            Assert.Collection(
                result.Diagnostics,
                diagnostic =>
                {
                    Assert.Equal(LintWorkspaceUseCase.UnsupportedRealAssetSkipCode, diagnostic.Code);
                    Assert.Equal(DiagnosticSeverity.Info, diagnostic.Severity);
                    Assert.Equal("ui/layout.xa", diagnostic.Location);
                    Assert.Contains("ANMC", diagnostic.Actual, StringComparison.Ordinal);
                },
                diagnostic =>
                {
                    Assert.Equal(LintWorkspaceUseCase.UnsupportedRealAssetSkipCode, diagnostic.Code);
                    Assert.Equal(DiagnosticSeverity.Info, diagnostic.Severity);
                    Assert.Equal("ui/texture.xi", diagnostic.Location);
                    Assert.Contains("IMGC", diagnostic.Actual, StringComparison.Ordinal);
                });
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    [Fact]
    public async Task ExecuteRequestAutoScopeRecognizesStandaloneXfspWithoutInspectingSyntheticAssets()
    {
        var workspace = UseCaseTestData.CreateWorkspace(modCodeIpsPath: null);
        var archive = CreateRealXpckArchive(isXfsp: true);
        var archivePath = Path.Combine(
            Path.GetTempPath(),
            $"arcprobe-lint-standalone-xfsp-{Guid.NewGuid():N}.xk");
        await File.WriteAllBytesAsync(archivePath, archive);
        try
        {
            var inspector = new RecordingInspector([]);
            var useCase = new LintWorkspaceUseCase(
                new FixtureWorkspaceLoader(workspace),
                [inspector]);

            var result = await useCase.ExecuteAsync(
                new LintWorkspaceRequest(
                    "synthetic.profile.json",
                    archivePath,
                    Scope: LintWorkspaceRequest.AutoScope),
                new FixtureVfs(),
                CancellationToken.None);

            Assert.Equal("PASS", result.Status);
            Assert.Empty(result.Diagnostics);
            Assert.Empty(inspector.Contexts);
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    [Theory]
    [InlineData("assets/layout.xa", "ANMC")]
    [InlineData("assets/pack.pck", "XPCK")]
    [InlineData("assets/model.xc", "XPCK")]
    public async Task ExecuteRequestAllScopeValidatesRealContainerVirtualPathsBeforeSkipping(
        string targetVirtualPath,
        string expectedCodec)
    {
        var workspace = UseCaseTestData.CreateWorkspace(modCodeIpsPath: null);
        var container = CreateValidXpckContainer();
        var archive = new Level5Arc0ArchiveBuilder()
            .AddFile("assets", "layout.xa", container)
            .AddFile("assets", "pack.pck", container)
            .AddFile("assets", "model.xc", container)
            .Build();
        var archivePath = Path.Combine(
            Path.GetTempPath(),
            $"arcprobe-lint-real-arc0-virtual-{Guid.NewGuid():N}.fa");
        await File.WriteAllBytesAsync(archivePath, archive);
        try
        {
            var inspector = new RecordingInspector([]);
            var useCase = new LintWorkspaceUseCase(
                new FixtureWorkspaceLoader(workspace),
                [inspector]);

            var result = await useCase.ExecuteAsync(
                new LintWorkspaceRequest(
                    "synthetic.profile.json",
                    targetVirtualPath,
                    Scope: LintWorkspaceRequest.AllScope),
                new ArchiveFileVfs(archivePath),
                CancellationToken.None);

            Assert.Equal("PASS", result.Status);
            Assert.Empty(inspector.Contexts);
            var diagnostic = Assert.Single(result.Diagnostics);
            Assert.Equal(LintWorkspaceUseCase.UnsupportedRealAssetSkipCode, diagnostic.Code);
            Assert.Equal(DiagnosticSeverity.Info, diagnostic.Severity);
            Assert.Equal(targetVirtualPath, diagnostic.Location);
            Assert.Contains(expectedCodec, diagnostic.Actual, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    [Fact]
    public async Task ExecuteRequestAllScopeValidatesRealAssetContainersBeforeInformationalSkips()
    {
        var workspace = UseCaseTestData.CreateWorkspace(modCodeIpsPath: null);
        var xpck = new Level5XpckArchiveBuilder()
            .AddFile("embedded/raw.bin", [0x11])
            .AddFile(
                "embedded/compressed.cfg.bin",
                Level5ArchiveFixtureBuilder.CreateLz10([0x10, 0x20, 0x30]))
            .Build();
        var xfsp = new Level5XpckArchiveBuilder(isXfsp: true)
            .AddFile("sky/one.xk", [0x01])
            .AddFile("sky/two.xk", [0x02])
            .Build();
        var archive = new Level5Arc0ArchiveBuilder()
            .AddFile("assets/ui", "layout.xa", xpck)
            .AddFile("assets/ui", "texture.xi", xfsp)
            .Build();
        var archivePath = Path.Combine(
            Path.GetTempPath(),
            $"arcprobe-lint-validated-containers-{Guid.NewGuid():N}.fa");
        await File.WriteAllBytesAsync(archivePath, archive);
        try
        {
            var inspector = new RecordingInspector([]);
            var useCase = new LintWorkspaceUseCase(
                new FixtureWorkspaceLoader(workspace),
                [inspector, new CfgBinInspector()]);

            var result = await useCase.ExecuteAsync(
                new LintWorkspaceRequest(
                    "synthetic.profile.json",
                    archivePath,
                    Scope: LintWorkspaceRequest.AllScope),
                new FixtureVfs(),
                CancellationToken.None);

            Assert.Equal("PASS", result.Status);
            Assert.Empty(inspector.Contexts);
            Assert.Collection(
                result.Diagnostics,
                diagnostic =>
                {
                    Assert.Equal(LintWorkspaceUseCase.UnsupportedRealAssetSkipCode, diagnostic.Code);
                    Assert.Equal(DiagnosticSeverity.Info, diagnostic.Severity);
                    Assert.Equal("assets/ui/layout.xa", diagnostic.Location);
                    Assert.Contains("ANMC", diagnostic.Actual, StringComparison.Ordinal);
                },
                diagnostic =>
                {
                    Assert.Equal(LintWorkspaceUseCase.UnsupportedRealAssetSkipCode, diagnostic.Code);
                    Assert.Equal(DiagnosticSeverity.Info, diagnostic.Severity);
                    Assert.Equal("assets/ui/texture.xi", diagnostic.Location);
                    Assert.Contains("IMGC", diagnostic.Actual, StringComparison.Ordinal);
                });
            Assert.Equal(archive, await File.ReadAllBytesAsync(archivePath));
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    [Theory]
    [InlineData("embedded/data.cfg.bin")]
    [InlineData("embedded/opaque.bin")]
    public async Task ExecuteRequestAllScopeAcceptsValidCfgMemberWithCompressionLikeHeader(
        string memberName)
    {
        var workspace = UseCaseTestData.CreateWorkspace(modCodeIpsPath: null);
        var cfg = CreateMisleadingRealCfg();
        Assert.Equal(43u, BinaryPrimitives.ReadUInt32LittleEndian(cfg.AsSpan(0, 4)));
        Assert.Equal(0x3a0u, BinaryPrimitives.ReadUInt32LittleEndian(cfg.AsSpan(4, 4)));
        Assert.Equal(7u, BinaryPrimitives.ReadUInt32LittleEndian(cfg.AsSpan(8, 4)));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(cfg.AsSpan(12, 4)));
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(cfg.AsSpan(0, 4)) & 0x7u);
        var container = new Level5XpckArchiveBuilder()
            .AddFile(memberName, cfg)
            .Build();
        var archive = new Level5Arc0ArchiveBuilder()
            .AddFile("assets/ui", "layout.xa", container)
            .Build();
        var archivePath = Path.Combine(
            Path.GetTempPath(),
            $"arcprobe-lint-cfg-like-compression-{Guid.NewGuid():N}.fa");
        await File.WriteAllBytesAsync(archivePath, archive);
        try
        {
            var inspector = new RecordingInspector([]);
            var useCase = new LintWorkspaceUseCase(
                new FixtureWorkspaceLoader(workspace),
                [inspector, new CfgBinInspector()]);

            var result = await useCase.ExecuteAsync(
                new LintWorkspaceRequest(
                    "synthetic.profile.json",
                    archivePath,
                    Scope: LintWorkspaceRequest.AllScope),
                new FixtureVfs(),
                CancellationToken.None);

            Assert.Equal("PASS", result.Status);
            Assert.Empty(inspector.Contexts);
            var diagnostic = Assert.Single(result.Diagnostics);
            Assert.Equal(LintWorkspaceUseCase.UnsupportedRealAssetSkipCode, diagnostic.Code);
            Assert.Equal(DiagnosticSeverity.Info, diagnostic.Severity);
            Assert.Equal("assets/ui/layout.xa", diagnostic.Location);
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    [Theory]
    [InlineData("footer")]
    [InlineData("string-bounds")]
    [InlineData("checksum-bounds")]
    [InlineData("checksum-record-crc")]
    [InlineData("checksum-record-offset")]
    [InlineData("entry-bounds")]
    [InlineData("entry-descriptor")]
    [InlineData("entry-value")]
    [InlineData("unreferenced-string")]
    [InlineData("invalid-shift-jis")]
    [InlineData("invalid-utf8")]
    [InlineData("alignment")]
    public async Task ExecuteRequestAllScopeRejectsMalformedCfgMemberWithCompressionLikeHeader(
        string corruption)
    {
        var workspace = UseCaseTestData.CreateWorkspace(modCodeIpsPath: null);
        var cfg = CorruptMisleadingRealCfg(
            CreateMisleadingRealCfg(
                includeUnreferencedString: corruption == "unreferenced-string",
                encoding: corruption == "invalid-utf8"
                    ? SyntheticLevel5CfgEncoding.Utf8
                    : SyntheticLevel5CfgEncoding.ShiftJis),
            corruption);
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(cfg.AsSpan(0, 4)) & 0x7u);
        var container = new Level5XpckArchiveBuilder()
            .AddFile("embedded/data.cfg.bin", cfg)
            .Build();
        var archive = new Level5Arc0ArchiveBuilder()
            .AddFile("assets/ui", "layout.xa", container)
            .Build();
        var archivePath = Path.Combine(
            Path.GetTempPath(),
            $"arcprobe-lint-malformed-cfg-like-compression-{Guid.NewGuid():N}.fa");
        await File.WriteAllBytesAsync(archivePath, archive);
        try
        {
            var inspector = new RecordingInspector([]);
            var useCase = new LintWorkspaceUseCase(
                new FixtureWorkspaceLoader(workspace),
                [inspector, new CfgBinInspector()]);

            var result = await useCase.ExecuteAsync(
                new LintWorkspaceRequest(
                    "synthetic.profile.json",
                    archivePath,
                    Scope: LintWorkspaceRequest.AllScope),
                new FixtureVfs(),
                CancellationToken.None);

            Assert.Equal("FAILED", result.Status);
            Assert.Empty(inspector.Contexts);
            var diagnostic = Assert.Single(result.Diagnostics);
            Assert.Equal(ArchiveFormatException.DiagnosticCode, diagnostic.Code);
            Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    [Fact]
    public async Task ExecuteRequestAllScopeRejectsMalformedOpaqueCfgWithCompressionLikeHeader()
    {
        var workspace = UseCaseTestData.CreateWorkspace(modCodeIpsPath: null);
        var cfg = CorruptMisleadingRealCfg(CreateMisleadingRealCfg(), "string-bounds");
        var container = new Level5XpckArchiveBuilder()
            .AddFile("embedded/opaque.bin", cfg)
            .Build();
        var archive = new Level5Arc0ArchiveBuilder()
            .AddFile("assets/ui", "layout.xa", container)
            .Build();
        var archivePath = Path.Combine(
            Path.GetTempPath(),
            $"arcprobe-lint-malformed-opaque-cfg-{Guid.NewGuid():N}.fa");
        await File.WriteAllBytesAsync(archivePath, archive);
        try
        {
            var inspector = new RecordingInspector([]);
            var useCase = new LintWorkspaceUseCase(
                new FixtureWorkspaceLoader(workspace),
                [inspector, new CfgBinInspector()]);

            var result = await useCase.ExecuteAsync(
                new LintWorkspaceRequest(
                    "synthetic.profile.json",
                    archivePath,
                    Scope: LintWorkspaceRequest.AllScope),
                new FixtureVfs(),
                CancellationToken.None);

            Assert.Equal("FAILED", result.Status);
            Assert.Empty(inspector.Contexts);
            var diagnostic = Assert.Single(result.Diagnostics);
            Assert.Equal(ArchiveFormatException.DiagnosticCode, diagnostic.Code);
            Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("adjacent")]
    [InlineData("zero-length")]
    public async Task ExecuteRequestAllScopeAcceptsValidEmptyCfgStringLayouts(string layout)
    {
        var workspace = UseCaseTestData.CreateWorkspace(modCodeIpsPath: null);
        var cfg = CreateEmptyStringRealCfg(layout);
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(cfg.AsSpan(0, 4)) & 0x7u);
        var container = new Level5XpckArchiveBuilder()
            .AddFile("embedded/data.cfg.bin", cfg)
            .Build();
        var archive = new Level5Arc0ArchiveBuilder()
            .AddFile("assets/ui", "layout.xa", container)
            .Build();
        var archivePath = Path.Combine(
            Path.GetTempPath(),
            $"arcprobe-lint-empty-cfg-strings-{Guid.NewGuid():N}.fa");
        await File.WriteAllBytesAsync(archivePath, archive);
        try
        {
            var inspector = new RecordingInspector([]);
            var useCase = new LintWorkspaceUseCase(
                new FixtureWorkspaceLoader(workspace),
                [inspector, new CfgBinInspector()]);

            var result = await useCase.ExecuteAsync(
                new LintWorkspaceRequest(
                    "synthetic.profile.json",
                    archivePath,
                    Scope: LintWorkspaceRequest.AllScope),
                new FixtureVfs(),
                CancellationToken.None);

            Assert.Equal("PASS", result.Status);
            Assert.Empty(inspector.Contexts);
            var diagnostic = Assert.Single(result.Diagnostics);
            Assert.Equal(LintWorkspaceUseCase.UnsupportedRealAssetSkipCode, diagnostic.Code);
            Assert.Equal(DiagnosticSeverity.Info, diagnostic.Severity);
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    [Theory]
    [InlineData("header", "layout.xa")]
    [InlineData("name-table", "texture.xi")]
    [InlineData("bounds", "layout.xa")]
    [InlineData("decode", "texture.xi")]
    [InlineData("non-container", "layout.xa")]
    [InlineData("non-container", "pack.pck")]
    [InlineData("non-container", "model.xc")]
    public async Task ExecuteRequestAllScopeFailsClosedForInvalidRealAssetContainers(
        string corruption,
        string fileName)
    {
        var workspace = UseCaseTestData.CreateWorkspace(modCodeIpsPath: null);
        var container = CreateCorruptXpckContainer(corruption);
        var archive = new Level5Arc0ArchiveBuilder()
            .AddFile("assets/ui", fileName, container)
            .Build();
        var archivePath = Path.Combine(
            Path.GetTempPath(),
            $"arcprobe-lint-invalid-container-{Guid.NewGuid():N}.fa");
        await File.WriteAllBytesAsync(archivePath, archive);
        try
        {
            var inspector = new RecordingInspector([]);
            var useCase = new LintWorkspaceUseCase(
                new FixtureWorkspaceLoader(workspace),
                [inspector, new CfgBinInspector()]);

            var result = await useCase.ExecuteAsync(
                new LintWorkspaceRequest(
                    "synthetic.profile.json",
                    archivePath,
                    Scope: LintWorkspaceRequest.AllScope),
                new FixtureVfs(),
                CancellationToken.None);

            Assert.Equal("FAILED", result.Status);
            Assert.Empty(inspector.Contexts);
            var diagnostic = Assert.Single(result.Diagnostics);
            Assert.Equal(ArchiveFormatException.DiagnosticCode, diagnostic.Code);
            Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
            Assert.NotEqual(LintWorkspaceUseCase.UnsupportedRealAssetSkipCode, diagnostic.Code);
            Assert.Equal(archive, await File.ReadAllBytesAsync(archivePath));
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteRequestArchiveTargetUsesTargetCodeBinBeforeProfileFallback(bool useArc0)
    {
        var directory = Directory.CreateTempSubdirectory("arcprobe-lint-target-code-ips-");
        var archivePath = Path.Combine(
            directory.FullName,
            useArc0 ? "target.fa" : "target.xpck");
        var fallbackPath = Path.Combine(directory.FullName, "profile-code.bin");
        try
        {
            var archive = useArc0
                ? new Level5Arc0ArchiveBuilder()
                    .AddFile(string.Empty, "code.bin", [0x11, 0x12, 0x13, 0x14])
                    .AddFile("data", "mixed.cfg.bin", CreateRealCfg())
                    .Build()
                : new Level5XpckArchiveBuilder()
                    .AddFile("code.bin", [0x11, 0x12, 0x13, 0x14])
                    .AddFile("data/mixed.cfg.bin", CreateRealCfg())
                    .Build();
            await File.WriteAllBytesAsync(archivePath, archive);
            await File.WriteAllBytesAsync(fallbackPath, [0x81, 0x82, 0x83, 0x84]);
            var workspace = UseCaseTestData.CreateWorkspace(
                modCodeIpsPath: "synthetic/profile-code.ips",
                vanillaCodeBinPath: fallbackPath);
            var patchBytes = new SyntheticIpsBuilder()
                .AddReplacement(1, [0xaa, 0xbb])
                .Build();
            var inspector = new RecordingInspector([]);
            string? requestedIpsPath = null;
            var useCase = new LintWorkspaceUseCase(
                new FixtureWorkspaceLoader(workspace),
                [inspector, new CfgBinInspector()],
                (path, _) =>
                {
                    requestedIpsPath = path;
                    return Task.FromResult(patchBytes);
                });

            var result = await useCase.ExecuteAsync(
                new LintWorkspaceRequest(
                    "synthetic.profile.json",
                    archivePath,
                    Scope: LintWorkspaceRequest.AutoScope),
                new FixtureVfs(),
                CancellationToken.None);

            Assert.Equal("PASS", result.Status);
            Assert.Equal("synthetic/profile-code.ips", requestedIpsPath);
            Assert.Empty(result.Diagnostics);
            var context = Assert.Single(inspector.Contexts);
            Assert.Equal("data/mixed.cfg.bin", context.VirtualPath);
            Assert.Equal(
                new byte[] { 0x11, 0xaa, 0xbb, 0x14 },
                await ReadAllAsync(context.Vfs, "code.bin"));
            Assert.Equal(
                new byte[] { 0x81, 0x82, 0x83, 0x84 },
                await File.ReadAllBytesAsync(fallbackPath));
            Assert.Equal(archive, await File.ReadAllBytesAsync(archivePath));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteRequestRealCfgTargetUsesProfileCodeFallbackForIpsOverlay()
    {
        var directory = Directory.CreateTempSubdirectory("arcprobe-lint-cfg-code-fallback-");
        var targetPath = Path.Combine(directory.FullName, "mixed.cfg.bin");
        var fallbackPath = Path.Combine(directory.FullName, "profile-code.bin");
        try
        {
            var targetBytes = CreateRealCfg();
            var fallbackBytes = new byte[] { 0x01, 0x02, 0x03, 0x04 };
            await File.WriteAllBytesAsync(targetPath, targetBytes);
            await File.WriteAllBytesAsync(fallbackPath, fallbackBytes);
            var workspace = UseCaseTestData.CreateWorkspace(
                modCodeIpsPath: "synthetic/profile-code.ips",
                vanillaCodeBinPath: fallbackPath);
            var patchBytes = new SyntheticIpsBuilder()
                .AddReplacement(1, [0xaa, 0xbb])
                .Build();
            var inspector = new RecordingInspector([]);
            string? requestedIpsPath = null;
            var useCase = new LintWorkspaceUseCase(
                new FixtureWorkspaceLoader(workspace),
                [inspector, new CfgBinInspector()],
                (path, _) =>
                {
                    requestedIpsPath = path;
                    return Task.FromResult(patchBytes);
                });

            var result = await useCase.ExecuteAsync(
                new LintWorkspaceRequest(
                    "synthetic.profile.json",
                    targetPath,
                    Scope: LintWorkspaceRequest.AllScope),
                new FixtureVfs(),
                CancellationToken.None);

            Assert.Equal("PASS", result.Status);
            Assert.Equal("synthetic/profile-code.ips", requestedIpsPath);
            Assert.Empty(result.Diagnostics);
            var context = Assert.Single(inspector.Contexts);
            Assert.Equal("mixed.cfg.bin", context.VirtualPath);
            Assert.Equal(
                new byte[] { 0x01, 0xaa, 0xbb, 0x04 },
                await ReadAllAsync(context.Vfs, "code.bin"));
            Assert.Equal(targetBytes, await File.ReadAllBytesAsync(targetPath));
            Assert.Equal(fallbackBytes, await File.ReadAllBytesAsync(fallbackPath));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteRequestRealCfgTargetMapsInvalidProfileCodeIpsToExistingDiagnostic()
    {
        var directory = Directory.CreateTempSubdirectory("arcprobe-lint-cfg-invalid-ips-");
        var targetPath = Path.Combine(directory.FullName, "mixed.cfg.bin");
        var fallbackPath = Path.Combine(directory.FullName, "profile-code.bin");
        try
        {
            var targetBytes = CreateRealCfg();
            var fallbackBytes = new byte[] { 0x01, 0x02, 0x03, 0x04 };
            await File.WriteAllBytesAsync(targetPath, targetBytes);
            await File.WriteAllBytesAsync(fallbackPath, fallbackBytes);
            var workspace = UseCaseTestData.CreateWorkspace(
                modCodeIpsPath: "synthetic/profile-code.ips",
                vanillaCodeBinPath: fallbackPath);
            var inspector = new RecordingInspector([]);
            var useCase = new LintWorkspaceUseCase(
                new FixtureWorkspaceLoader(workspace),
                [inspector, new CfgBinInspector()],
                (_, _) => Task.FromResult("not-ips"u8.ToArray()));

            var result = await useCase.ExecuteAsync(
                new LintWorkspaceRequest(
                    "synthetic.profile.json",
                    targetPath,
                    Scope: LintWorkspaceRequest.AllScope),
                new FixtureVfs(),
                CancellationToken.None);

            Assert.Equal("FAILED", result.Status);
            var diagnostic = Assert.Single(result.Diagnostics);
            Assert.Equal("L5-IPS-001", diagnostic.Code);
            Assert.Empty(inspector.Contexts);
            Assert.Equal(targetBytes, await File.ReadAllBytesAsync(targetPath));
            Assert.Equal(fallbackBytes, await File.ReadAllBytesAsync(fallbackPath));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteRequestRealCfgTargetFailsClosedWhenProfileCodeFallbackIsMissing()
    {
        var directory = Directory.CreateTempSubdirectory("arcprobe-lint-cfg-missing-code-");
        var targetPath = Path.Combine(directory.FullName, "mixed.cfg.bin");
        var fallbackPath = Path.Combine(directory.FullName, "missing-code.bin");
        try
        {
            var targetBytes = CreateRealCfg();
            await File.WriteAllBytesAsync(targetPath, targetBytes);
            var workspace = UseCaseTestData.CreateWorkspace(
                modCodeIpsPath: "synthetic/profile-code.ips",
                vanillaCodeBinPath: fallbackPath);
            var inspector = new RecordingInspector([]);
            var ipsReadCount = 0;
            var useCase = new LintWorkspaceUseCase(
                new FixtureWorkspaceLoader(workspace),
                [inspector, new CfgBinInspector()],
                (_, _) =>
                {
                    ipsReadCount++;
                    return Task.FromResult(Array.Empty<byte>());
                });

            var result = await useCase.ExecuteAsync(
                new LintWorkspaceRequest(
                    "synthetic.profile.json",
                    targetPath,
                    Scope: LintWorkspaceRequest.AllScope),
                new FixtureVfs(),
                CancellationToken.None);

            Assert.Equal("FAILED", result.Status);
            var diagnostic = Assert.Single(result.Diagnostics);
            Assert.Equal("L5-ENV-001", diagnostic.Code);
            Assert.Equal(0, ipsReadCount);
            Assert.Empty(inspector.Contexts);
            Assert.False(File.Exists(fallbackPath));
            Assert.Equal(targetBytes, await File.ReadAllBytesAsync(targetPath));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteRequestNonArchiveTargetPreservesProfileModCodeIpsFallback()
    {
        var workspace = UseCaseTestData.CreateWorkspace(
            modCodeIpsPath: "synthetic/profile-code.ips");
        var directory = Directory.CreateTempSubdirectory("arcprobe-lint-nonarchive-ips-");
        var targetPath = Path.Combine(directory.FullName, "code.bin");
        try
        {
            await File.WriteAllBytesAsync(targetPath, [0x01, 0x02, 0x03, 0x04]);
            var patchBytes = new SyntheticIpsBuilder()
                .AddReplacement(1, [0xaa, 0xbb])
                .Build();
            var inspector = new RecordingInspector([]);
            string? requestedIpsPath = null;
            var useCase = new LintWorkspaceUseCase(
                new FixtureWorkspaceLoader(workspace),
                [inspector],
                (path, _) =>
                {
                    requestedIpsPath = path;
                    return Task.FromResult(patchBytes);
                });

            var result = await useCase.ExecuteAsync(
                new LintWorkspaceRequest(
                    "synthetic.profile.json",
                    targetPath,
                    Scope: LintWorkspaceRequest.AllScope),
                new FixtureVfs(),
                CancellationToken.None);

            Assert.Equal("PASS", result.Status);
            Assert.Equal("synthetic/profile-code.ips", requestedIpsPath);
            var context = Assert.Single(inspector.Contexts);
            Assert.Equal("code.bin", context.VirtualPath);
            Assert.Equal(
                new byte[] { 0x01, 0xaa, 0xbb, 0x04 },
                await ReadAllAsync(context.Vfs, "code.bin"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("cfg")]
    [InlineData("auto")]
    public async Task ExecuteRequestScopeRequiresDotCfgBinSuffixForRealArchives(string scope)
    {
        var workspace = UseCaseTestData.CreateWorkspace(modCodeIpsPath: null);
        var archive = new Level5Arc0ArchiveBuilder()
            .AddFile("assets", "mixed.cfg.bin", CreateRealCfg())
            .AddFile("assets", "notcfg.bin", [0x01])
            .Build();
        var archivePath = Path.Combine(
            Path.GetTempPath(),
            $"arcprobe-lint-level5-suffix-{Guid.NewGuid():N}.fa");
        await File.WriteAllBytesAsync(archivePath, archive);
        try
        {
            var inspector = new RecordingInspector([]);
            var useCase = new LintWorkspaceUseCase(
                new FixtureWorkspaceLoader(workspace),
                [inspector]);

            await useCase.ExecuteAsync(
                new LintWorkspaceRequest(
                    "synthetic.profile.json",
                    archivePath,
                    Scope: scope),
                new FixtureVfs(),
                CancellationToken.None);

            Assert.Equal(
                ["assets/mixed.cfg.bin"],
                inspector.Contexts.Select(context => context.VirtualPath));
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    [Fact]
    public async Task ExecuteRequestAllScopePreservesSyntheticArchiveAssetInspection()
    {
        var workspace = UseCaseTestData.CreateWorkspace(modCodeIpsPath: null);
        var archive = new SyntheticArc0Builder()
            .AddFile("ui/layout.xa", [0x01])
            .AddFile("ui/texture.xi", [0x02])
            .Build();
        var archivePath = Path.Combine(
            Path.GetTempPath(),
            $"arcprobe-lint-synthetic-assets-{Guid.NewGuid():N}.fa");
        await File.WriteAllBytesAsync(archivePath, archive);
        try
        {
            var inspector = new RecordingInspector([]);
            var useCase = new LintWorkspaceUseCase(
                new FixtureWorkspaceLoader(workspace),
                [inspector]);

            await useCase.ExecuteAsync(
                new LintWorkspaceRequest(
                    "synthetic.profile.json",
                    archivePath,
                    Scope: LintWorkspaceRequest.AllScope),
                new FixtureVfs(),
                CancellationToken.None);

            Assert.Equal(
                ["ui/layout.xa", "ui/texture.xi"],
                inspector.Contexts.Select(context => context.VirtualPath));
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    [Fact]
    public async Task ExecuteRequestAllScopePreservesSyntheticXpckAssetInspection()
    {
        var workspace = UseCaseTestData.CreateWorkspace(modCodeIpsPath: null);
        var archive = new SyntheticArc0Builder("XPCK")
            .AddFile("ui/layout.xa", [0x01])
            .AddFile("ui/texture.xi", [0x02])
            .Build();
        var archivePath = Path.Combine(
            Path.GetTempPath(),
            $"arcprobe-lint-synthetic-xpck-{Guid.NewGuid():N}.xpck");
        await File.WriteAllBytesAsync(archivePath, archive);
        try
        {
            var inspector = new RecordingInspector([]);
            var useCase = new LintWorkspaceUseCase(
                new FixtureWorkspaceLoader(workspace),
                [inspector]);

            var result = await useCase.ExecuteAsync(
                new LintWorkspaceRequest(
                    "synthetic.profile.json",
                    archivePath,
                    Scope: LintWorkspaceRequest.AllScope),
                new FixtureVfs(),
                CancellationToken.None);

            Assert.Equal("PASS", result.Status);
            Assert.Empty(result.Diagnostics);
            Assert.Equal(
                ["ui/layout.xa", "ui/texture.xi"],
                inspector.Contexts.Select(context => context.VirtualPath));
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    [Theory]
    [InlineData("cfg", false)]
    [InlineData("all", true)]
    public async Task ExecuteRequestScopeAppliesToExplicitTarget(
        string scope,
        bool expectedInspected)
    {
        var workspace = UseCaseTestData.CreateWorkspace(modCodeIpsPath: null);
        var inspector = new RecordingInspector([]);
        var useCase = new LintWorkspaceUseCase(
            new FixtureWorkspaceLoader(workspace),
            [inspector]);

        await useCase.ExecuteAsync(
            new LintWorkspaceRequest(
                "synthetic.profile.json",
                "virtual/readme.bin",
                Scope: scope),
            new FixtureVfs(),
            CancellationToken.None);

        Assert.Equal(expectedInspected ? 1 : 0, inspector.Contexts.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ui")]
    public async Task ExecuteRequestRejectsUnsupportedScopeBeforeLoading(string scope)
    {
        var useCase = new LintWorkspaceUseCase(
            new FailingWorkspaceLoader(new InvalidOperationException("The loader must not run.")),
            []);

        await Assert.ThrowsAsync<ArgumentException>(() => useCase.ExecuteAsync(
            new LintWorkspaceRequest(
                "synthetic.profile.json",
                "virtual/cfg.bin",
                Scope: scope),
            new FixtureVfs(),
            CancellationToken.None));
    }

    private static Diagnostic Diagnostic(string code, DiagnosticSeverity severity) =>
        new(code, severity, "memory://synthetic#0x0", "expected", "actual", "synthetic remediation");

    private sealed class FixtureVfs : IReadOnlyVfs
    {
        public Task<Stream> OpenReadAsync(string virtualPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Stream stream = new MemoryStream([0x01], writable: false);
            return Task.FromResult(stream);
        }
    }

    private static byte[] CreateMixedRealArchive()
    {
        return new Level5Arc0ArchiveBuilder()
            .AddFile("assets", "mixed.cfg.bin", CreateRealCfg())
            .AddFile("assets/ui", "layout.xa", CreateValidXpckContainer())
            .AddFile("assets/ui", "texture.xi", [0x02])
            .Build();
    }

    private static byte[] CreateRealXpckArchive(bool isXfsp)
    {
        return new Level5XpckArchiveBuilder(isXfsp)
            .AddFile("ui/layout.xa", CreateValidXpckContainer())
            .AddFile("ui/texture.xi", [0x02])
            .Build();
    }

    private static byte[] CreateCorruptXpckContainer(string corruption)
    {
        switch (corruption)
        {
            case "header":
                var header = new Level5XpckArchiveBuilder()
                    .AddFile("embedded/raw.bin", [0x01])
                    .Build();
                BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6, 2), 0);
                return header;
            case "name-table":
                return new Level5XpckArchiveBuilder()
                    .AddFile("embedded/raw.bin", [0x01])
                    .WithNameTableMethod(5)
                    .Build();
            case "bounds":
                return new Level5XpckArchiveBuilder()
                    .AddFile("embedded/one.bin", [0x01, 0x02])
                    .AddFile("embedded/two.bin", [0x03, 0x04, 0x05])
                    .WithOverlappingPayloads()
                    .Build();
            case "decode":
                return new Level5XpckArchiveBuilder()
                    .AddFile(
                        "embedded/broken.cfg.bin",
                        Level5ArchiveFixtureBuilder.CreateStream(1, 4, [0x80, 0x00]))
                    .Build();
            case "non-container":
                return [0x4e, 0x4f, 0x54, 0x58];
            default:
                throw new ArgumentOutOfRangeException(nameof(corruption));
        }
    }

    private static byte[] CreateValidXpckContainer()
    {
        return new Level5XpckArchiveBuilder()
            .AddFile("embedded/raw.bin", [0x01])
            .Build();
    }

    private static byte[] CreateMisleadingRealCfg(
        bool includeUnreferencedString = false,
        SyntheticLevel5CfgEncoding encoding = SyntheticLevel5CfgEncoding.ShiftJis)
    {
        var builder = new Level5CfgBinBuilder().WithEncoding(encoding);
        var stringOffset = builder.AddString("value0");
        if (includeUnreferencedString)
        {
            builder.AddString("orphan");
        }

        for (var index = 0; index < 43; index++)
        {
            var values = index < 13
                ? new[]
                {
                    SyntheticLevel5CfgValue.String(stringOffset),
                    SyntheticLevel5CfgValue.Integer(0),
                    SyntheticLevel5CfgValue.Integer(0),
                    SyntheticLevel5CfgValue.Integer(0),
                }
                : new[]
                {
                    SyntheticLevel5CfgValue.String(stringOffset),
                    SyntheticLevel5CfgValue.Integer(0),
                    SyntheticLevel5CfgValue.Integer(0),
                };
            builder.AddEntry($"entry-{index:D2}", values);
        }

        return builder.Build();
    }

    private static byte[] CorruptMisleadingRealCfg(byte[] cfg, string corruption)
    {
        switch (corruption)
        {
            case "footer":
                cfg[^16] ^= 0xff;
                return cfg;
            case "string-bounds":
                BinaryPrimitives.WriteUInt32LittleEndian(cfg.AsSpan(8, 4), uint.MaxValue);
                return cfg;
            case "checksum-bounds":
                var checksumOffset = checked((int)((BinaryPrimitives.ReadUInt32LittleEndian(cfg.AsSpan(4, 4)) +
                    BinaryPrimitives.ReadUInt32LittleEndian(cfg.AsSpan(8, 4)) + 15) & ~15u));
                BinaryPrimitives.WriteUInt32LittleEndian(cfg.AsSpan(checksumOffset, 4), uint.MaxValue);
                return cfg;
            case "checksum-record-crc":
                var crcChecksumOffset = GetMisleadingCfgChecksumOffset(cfg);
                cfg[crcChecksumOffset + 16] ^= 0xff;
                return cfg;
            case "checksum-record-offset":
                var offsetChecksumOffset = GetMisleadingCfgChecksumOffset(cfg);
                BinaryPrimitives.WriteUInt32LittleEndian(
                    cfg.AsSpan(offsetChecksumOffset + 20, 4),
                    uint.MaxValue);
                return cfg;
            case "entry-bounds":
                cfg[16 + 4] = byte.MaxValue;
                return cfg;
            case "entry-descriptor":
                cfg[16 + 5] = 0xfc;
                return cfg;
            case "entry-value":
                BinaryPrimitives.WriteInt32LittleEndian(cfg.AsSpan(16 + 8, 4), 0x1000);
                return cfg;
            case "unreferenced-string":
                var stringOffset = BinaryPrimitives.ReadUInt32LittleEndian(cfg.AsSpan(4, 4));
                var stringLength = BinaryPrimitives.ReadUInt32LittleEndian(cfg.AsSpan(8, 4));
                cfg[checked((int)(stringOffset + stringLength - 1))] = (byte)'x';
                return cfg;
            case "invalid-shift-jis":
                var shiftJisStringOffset = BinaryPrimitives.ReadUInt32LittleEndian(cfg.AsSpan(4, 4));
                cfg[shiftJisStringOffset] = 0x81;
                cfg[shiftJisStringOffset + 1] = 0x20;
                return cfg;
            case "invalid-utf8":
                var utf8StringOffset = BinaryPrimitives.ReadUInt32LittleEndian(cfg.AsSpan(4, 4));
                cfg[utf8StringOffset] = 0xff;
                return cfg;
            case "alignment":
                BinaryPrimitives.WriteUInt32LittleEndian(cfg.AsSpan(4, 4), 0x3a4u);
                return cfg;
            default:
                throw new ArgumentOutOfRangeException(nameof(corruption));
        }
    }

    private static byte[] CreateEmptyStringRealCfg(string layout)
    {
        var builder = new Level5CfgBinBuilder();
        var stringOffsets = layout switch
        {
            "empty" => new[] { builder.AddString(string.Empty) },
            "adjacent" => new[] { builder.AddString(string.Empty), builder.AddString(string.Empty) },
            "zero-length" => Array.Empty<int>(),
            _ => throw new ArgumentOutOfRangeException(nameof(layout)),
        };
        for (var index = 0; index < 43; index++)
        {
            var valueCount = index < 13 ? 4 : 3;
            var values = new SyntheticLevel5CfgValue[valueCount];
            values[0] = layout == "zero-length"
                ? SyntheticLevel5CfgValue.Integer(0)
                : SyntheticLevel5CfgValue.String(
                    layout == "adjacent" ? stringOffsets[index % 2] : stringOffsets[0]);
            for (var valueIndex = 1; valueIndex < values.Length; valueIndex++)
            {
                values[valueIndex] = SyntheticLevel5CfgValue.Integer(0);
            }

            builder.AddEntry($"entry-{index:D2}", values);
        }

        return builder.Build();
    }

    private static int GetMisleadingCfgChecksumOffset(byte[] cfg)
    {
        return checked((int)((BinaryPrimitives.ReadUInt32LittleEndian(cfg.AsSpan(4, 4)) +
            BinaryPrimitives.ReadUInt32LittleEndian(cfg.AsSpan(8, 4)) + 15) & ~15u));
    }

    private static async Task<byte[]> ReadAllAsync(IReadOnlyVfs vfs, string virtualPath)
    {
        await using var stream = await vfs.OpenReadAsync(virtualPath, CancellationToken.None);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, CancellationToken.None);
        return buffer.ToArray();
    }

    private static byte[] CreateRealCfg()
    {
        var builder = new Level5CfgBinBuilder();
        var stringOffset = builder.AddString("fixture-value");
        return builder
            .AddEntry(
                "fixture-entry",
                SyntheticLevel5CfgValue.String(stringOffset),
                SyntheticLevel5CfgValue.Integer(7))
            .Build();
    }

    private sealed class FixtureWorkspaceLoader(WorkspaceContext workspace) : IWorkspaceLoader
    {
        public Task<WorkspaceContext> LoadAsync(string profilePath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(workspace);
        }
    }

    private sealed class FailingWorkspaceLoader(Exception failure) : IWorkspaceLoader
    {
        public Task<WorkspaceContext> LoadAsync(string profilePath, CancellationToken cancellationToken) =>
            Task.FromException<WorkspaceContext>(failure);
    }

    private sealed class RecordingInspector(IReadOnlyList<Diagnostic> diagnostics) : IInspector
    {
        public List<InspectionContext> Contexts { get; } = [];

        public Task<IReadOnlyList<Diagnostic>> InspectAsync(
            InspectionContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Contexts.Add(context);
            return Task.FromResult(diagnostics);
        }
    }

    private sealed class FailingInspector(Exception failure) : IInspector
    {
        public Task<IReadOnlyList<Diagnostic>> InspectAsync(
            InspectionContext context,
            CancellationToken cancellationToken) =>
            Task.FromException<IReadOnlyList<Diagnostic>>(failure);
    }
}
