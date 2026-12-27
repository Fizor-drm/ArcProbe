using System.Globalization;
using ArcProbe.Tests.Synthetic.Anmc;
using ArcProbe.Tests.Synthetic.Archives;
using ArcProbe.Tests.Synthetic.Imgc;
using ArcProbe.Tests.Synthetic.Profiles;

namespace ArcProbe.Tests.Synthetic.Ui;

/// <summary>
/// Builds deterministic, title-independent UI trace inputs for CLI tests.
/// </summary>
public sealed class UiTraceFixtureBuilder
{
    public const uint DefaultTextureCrc32 = 0x1234ABCD;
    public const string DefaultTextureName = "face_icon.xi";
    public const string DefaultLayoutPath = "ui/menu.xa";
    public const string DefaultScriptPath = "scripts/menu.xq";
    public const string DefaultArchiveFileName = "ui-trace.fa";
    public const string DefaultComparisonFileName = "independent-baseline.xi";

    private uint _textureCrc32 = DefaultTextureCrc32;
    private string _textureName = DefaultTextureName;
    private string _layoutPath = DefaultLayoutPath;
    private string _scriptPath = DefaultScriptPath;
    private string _archiveFileName = DefaultArchiveFileName;
    private string _comparisonFileName = DefaultComparisonFileName;
    private int _cellX = 1;
    private int _cellY = 2;
    private bool _includeTexture = true;

    public UiTraceFixtureBuilder WithTexture(uint crc32, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _textureCrc32 = crc32;
        _textureName = name.Trim();
        return this;
    }

    public UiTraceFixtureBuilder WithLayoutPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _layoutPath = path.Replace('\\', '/').Trim();
        return this;
    }

    public UiTraceFixtureBuilder WithScriptPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _scriptPath = path.Replace('\\', '/').Trim();
        return this;
    }

    public UiTraceFixtureBuilder WithArchiveFileName(string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        _archiveFileName = fileName.Trim();
        return this;
    }

    public UiTraceFixtureBuilder WithComparisonFileName(string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        _comparisonFileName = fileName.Trim();
        return this;
    }

    public UiTraceFixtureBuilder WithCell(int x, int y)
    {
        if (x is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(x), "The synthetic atlas has two columns.");
        }

        if (y is < 0 or > 2)
        {
            throw new ArgumentOutOfRangeException(nameof(y), "The synthetic atlas has three rows.");
        }

        _cellX = x;
        _cellY = y;
        return this;
    }

    public UiTraceFixtureBuilder WithoutTexture()
    {
        _includeTexture = false;
        return this;
    }

    public UiTraceFixture Build(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        var archivePath = Path.Combine(directory, _archiveFileName);
        var comparisonPath = Path.Combine(directory, _comparisonFileName);
        var schemaDirectory = Path.Combine(directory, "schema");
        var profilePath = Path.Combine(directory, "ui-trace.profile.json");
        var profileJson = new ProfileJsonBuilder()
            .WithPath("vanillaFaPath", archivePath)
            .WithPath("vanillaCodeBinPath", Path.Combine(directory, "synthetic-code.bin"))
            .WithPath("vanillaExheaderPath", Path.Combine(directory, "synthetic.exheader"))
            .WithPath("modFaPath", null)
            .WithPath("modCodeIpsPath", null)
            .WithPath("cacheDir", Path.Combine(directory, "cache"))
            .WithPath("schemaDir", schemaDirectory)
            .Build();

        return new UiTraceFixture(
            directory,
            profilePath,
            schemaDirectory,
            archivePath,
            comparisonPath,
            _textureName,
            _textureCrc32,
            _layoutPath,
            _scriptPath,
            _cellX,
            _cellY,
            BuildArchive(),
            BuildComparison(),
            profileJson,
            string.Create(
                CultureInfo.InvariantCulture,
                $"{{\"0x{_textureCrc32:X8}\":\"{_textureName}\"}}"),
            "{}",
            "Address,Name\n0x08001000,SyntheticUiTraceSymbol\n");
    }

    private byte[] BuildArchive()
    {
        var archive = new SyntheticArc0Builder()
            .AddFile(
                _layoutPath,
                new SyntheticAnmcBuilder()
                    .AddLayoutReference(
                        _textureCrc32,
                        minU: 0,
                        minV: 0,
                        maxU: 64,
                        maxV: 32,
                        checked((uint)_cellX),
                        checked((uint)_cellY),
                        slotIndex: 3)
                    .Build())
            .AddFile(_scriptPath, "synthetic-xq"u8.ToArray());
        if (_includeTexture)
        {
            archive.AddFile(_textureName, BuildTexture(SyntheticImgcPixelFormat.Rgba8888));
        }

        return archive.Build();
    }

    private byte[] BuildComparison() => BuildTexture(SyntheticImgcPixelFormat.Rgb565);

    private byte[] BuildTexture(SyntheticImgcPixelFormat pixelFormat) =>
        new SyntheticImgcBuilder(
                width: 32,
                height: 48,
                tileWidth: 16,
                tileHeight: 16,
                pixelFormat: pixelFormat)
            .SetOpaqueCell(_cellX, _cellY)
            .Build();
}

public sealed record UiTraceFixture(
    string Directory,
    string ProfilePath,
    string SchemaDirectory,
    string ArchivePath,
    string ComparisonPath,
    string TextureName,
    uint TextureCrc32,
    string LayoutPath,
    string ScriptPath,
    int CellX,
    int CellY,
    byte[] ArchiveBytes,
    byte[] ComparisonBytes,
    string ProfileJson,
    string Crc32Json,
    string MethodMappingJson,
    string SymbolsCsv)
{
    public string LayoutUri => $"arc0://{Path.GetFileName(ArchivePath)}/{LayoutPath}";

    public string ScriptUri => $"arc0://{Path.GetFileName(ArchivePath)}/{ScriptPath}";

    public async Task WriteAsync(CancellationToken cancellationToken = default)
    {
        System.IO.Directory.CreateDirectory(Directory);
        System.IO.Directory.CreateDirectory(SchemaDirectory);
        await File.WriteAllBytesAsync(ArchivePath, ArchiveBytes, cancellationToken);
        await File.WriteAllBytesAsync(ComparisonPath, ComparisonBytes, cancellationToken);
        await File.WriteAllTextAsync(ProfilePath, ProfileJson, cancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(SchemaDirectory, "crc32.json"),
            Crc32Json,
            cancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(SchemaDirectory, "methodMapping.json"),
            MethodMappingJson,
            cancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(SchemaDirectory, "symbols.csv"),
            SymbolsCsv,
            cancellationToken);
    }
}
