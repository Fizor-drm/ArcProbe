using ArcProbe.Application.Workspace;
using ArcProbe.Domain.Contracts;
using ArcProbe.Tests.Synthetic.Profiles;

namespace ArcProbe.Application.Tests.Workspace;

public sealed class WorkspaceProfileLoaderTests
{
    [Fact]
    public async Task LoadAsync_MapsValidProfileIntoImmutableDomainRecords()
    {
        using var profileFile = new TemporaryProfile(new ProfileJsonBuilder().Build());
        var loader = new WorkspaceProfileLoader();

        var profile = await loader.LoadAsync(profileFile.Path, CancellationToken.None);

        Assert.Equal("synthetic", profile.ProfileName);
        Assert.Equal(new[] { "0004000000123400", "0004000000999900" }, profile.TitleIds);
        Assert.Equal("vanilla/title.fa", profile.Paths.VanillaFaPath);
        Assert.Equal("vanilla/code.bin", profile.Paths.VanillaCodeBinPath);
        Assert.Equal("vanilla/exheader.bin", profile.Paths.VanillaExheaderPath);
        Assert.Equal("mods/title.fa", profile.Paths.ModFaPath);
        Assert.Null(profile.Paths.ModCodeIpsPath);
        Assert.Equal("cache", profile.Paths.CacheDir);
        Assert.Equal("schema", profile.Paths.SchemaDir);
        Assert.Null(profile.ExternalTools.RizinExe);
        Assert.Equal("tools/analyzeHeadless.bat", profile.ExternalTools.GhidraHeadlessBat);
        Assert.Equal("tools/arm-none-eabi-gdb.exe", profile.ExternalTools.ArmGdbExe);
        Assert.Null(profile.ExternalTools.XtractQueryExe);
        Assert.Equal("127.0.0.1", profile.GdbStub.Host);
        Assert.Equal(24680, profile.GdbStub.Port);
        Assert.Equal(15, profile.GdbStub.DefaultTimeoutSec);
    }

    [Fact]
    public async Task LoadAsync_KeepsOptionalModCodeIpsPathNull()
    {
        var json = new ProfileJsonBuilder()
            .WithPath("modCodeIpsPath", null)
            .Build();
        using var profileFile = new TemporaryProfile(json);

        var profile = await new WorkspaceProfileLoader().LoadAsync(profileFile.Path, CancellationToken.None);

        Assert.Null(profile.Paths.ModCodeIpsPath);
    }

    [Fact]
    public async Task LoadAsync_RejectsMissingRequiredPathWithStableDiagnostic()
    {
        var json = new ProfileJsonBuilder()
            .WithoutPath("vanillaCodeBinPath")
            .Build();
        using var profileFile = new TemporaryProfile(json);

        var exception = await Assert.ThrowsAsync<WorkspaceProfileValidationException>(
            () => new WorkspaceProfileLoader().LoadAsync(profileFile.Path, CancellationToken.None));

        Assert.Equal("paths.vanillaCodeBinPath", exception.FieldName);
        Assert.Equal("L5-PROFILE-001", exception.Code);
    }

    [Theory]
    [InlineData("vanillaFaPath")]
    [InlineData("vanillaCodeBinPath")]
    [InlineData("vanillaExheaderPath")]
    [InlineData("cacheDir")]
    [InlineData("schemaDir")]
    public async Task LoadAsync_RejectsEmptyRequiredPathWithStableDiagnostic(string pathProperty)
    {
        var json = new ProfileJsonBuilder()
            .WithPath(pathProperty, " ")
            .Build();
        using var profileFile = new TemporaryProfile(json);

        var exception = await Assert.ThrowsAsync<WorkspaceProfileValidationException>(
            () => new WorkspaceProfileLoader().LoadAsync(profileFile.Path, CancellationToken.None));

        Assert.Equal($"paths.{pathProperty}", exception.FieldName);
        Assert.Equal("L5-PROFILE-001", exception.Code);
    }

    [Theory]
    [InlineData("paths")]
    [InlineData("externalTools")]
    [InlineData("gdbStub")]
    public async Task LoadAsync_RejectsMissingJsonSectionWithStableDiagnostic(string sectionName)
    {
        var json = new ProfileJsonBuilder()
            .WithoutSection(sectionName)
            .Build();
        using var profileFile = new TemporaryProfile(json);

        var exception = await Assert.ThrowsAsync<WorkspaceProfileValidationException>(
            () => new WorkspaceProfileLoader().LoadAsync(profileFile.Path, CancellationToken.None));

        Assert.Equal(sectionName, exception.FieldName);
        Assert.Equal("L5-PROFILE-001", exception.Code);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    public async Task LoadAsync_RejectsInvalidGdbPortWithStableDiagnostic(int port)
    {
        var json = new ProfileJsonBuilder()
            .WithGdbPort(port)
            .Build();
        using var profileFile = new TemporaryProfile(json);

        var exception = await Assert.ThrowsAsync<WorkspaceProfileValidationException>(
            () => new WorkspaceProfileLoader().LoadAsync(profileFile.Path, CancellationToken.None));

        Assert.Equal("gdbStub.port", exception.FieldName);
        Assert.Equal("L5-PROFILE-001", exception.Code);
    }

    [Fact]
    public async Task LoadAsync_RejectsCaseMismatchedPropertyName()
    {
        var json = new ProfileJsonBuilder()
            .Build()
            .Replace("\"profileName\"", "\"ProfileName\"", StringComparison.Ordinal);
        using var profileFile = new TemporaryProfile(json);

        var exception = await Assert.ThrowsAsync<WorkspaceProfileValidationException>(
            () => new WorkspaceProfileLoader().LoadAsync(profileFile.Path, CancellationToken.None));

        Assert.Equal("profileName", exception.FieldName);
        Assert.Equal("L5-PROFILE-001", exception.Code);
    }

    [Fact]
    public async Task LoadAsync_RejectsTrailingGarbage()
    {
        var json = new ProfileJsonBuilder().Build() + "\n{}";
        using var profileFile = new TemporaryProfile(json);

        var exception = await Assert.ThrowsAsync<WorkspaceProfileValidationException>(
            () => new WorkspaceProfileLoader().LoadAsync(profileFile.Path, CancellationToken.None));

        Assert.Equal("$", exception.FieldName);
        Assert.Equal("L5-PROFILE-001", exception.Code);
    }

    [Fact]
    public async Task LoadAsync_ImplementsWorkspaceLoaderContract()
    {
        using var profileFile = new TemporaryProfile(new ProfileJsonBuilder().Build());
        IWorkspaceLoader loader = new WorkspaceProfileLoader();

        var context = await loader.LoadAsync(profileFile.Path, CancellationToken.None);

        Assert.Equal("synthetic", context.Profile.ProfileName);
        Assert.Empty(context.InputSha256);
    }

    private sealed class TemporaryProfile : IDisposable
    {
        private readonly string _directory;

        public TemporaryProfile(string json)
        {
            _directory = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "ArcProbe.Application.Tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            Path = System.IO.Path.Combine(_directory, "workspace.profile.json");
            File.WriteAllText(Path, json);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
    }
}
