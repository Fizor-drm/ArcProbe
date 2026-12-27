using System.Text.Json;
using ArcProbe.Adapters.Ghidra;
using ArcProbe.Adapters.Processes;
using ArcProbe.Application.Caching;

namespace ArcProbe.Application.Tests.Caching;

public sealed class AnalysisCacheStoreTests : IDisposable
{
    private const ulong TargetAddress = 0x004EBA0C;
    private const string InputSha256 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string SymbolsHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string GhidraJson =
        "{\"address\":\"0x004EBA0C\",\"function\":{\"name\":\"MenuIcon_Update\"," +
        "\"signature\":\"void MenuIcon_Update(void)\",\"returnType\":\"void\"," +
        "\"callingConvention\":\"__cdecl\",\"isThunk\":false}," +
        "\"pseudocode\":\"void MenuIcon_Update(void) {}\"," +
        "\"localTypes\":[{\"name\":\"MenuIconState\",\"declaration\":\"struct MenuIconState;\"}]}";

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "ArcProbe.Application.Tests",
        Guid.NewGuid().ToString("N"));

    public AnalysisCacheStoreTests()
    {
        Directory.CreateDirectory(_directory);
    }

    [Fact]
    public void AnalysisCacheKey_SerializesAllDimensionsInCanonicalOrder()
    {
        var first = new AnalysisCacheKey(
            InputSha256.ToUpperInvariant(),
            TargetAddress,
            "12.2",
            SymbolsHash.ToUpperInvariant(),
            new Dictionary<string, string>
            {
                ["decompiler"] = "normal",
                ["analysis"] = "aggressive",
            });
        var second = new AnalysisCacheKey(
            InputSha256,
            TargetAddress,
            "12.2",
            SymbolsHash,
            new Dictionary<string, string>
            {
                ["analysis"] = "aggressive",
                ["decompiler"] = "normal",
            });
        var serializedFirst = new AnalysisCacheKey(
            InputSha256,
            TargetAddress,
            "12.2",
            SymbolsHash,
            "{ \"decompiler\": \"normal\", \"analysis\": \"aggressive\" }");
        var serializedSecond = new AnalysisCacheKey(
            InputSha256,
            TargetAddress,
            "12.2",
            SymbolsHash,
            "{\"analysis\":\"aggressive\",\"decompiler\":\"normal\"}");

        Assert.Equal(first, second);
        Assert.Equal(first.CacheFileName, second.CacheFileName);
        Assert.Equal(first, serializedFirst);
        Assert.Equal(first.CacheFileName, serializedFirst.CacheFileName);
        Assert.Equal(first, serializedSecond);
        Assert.Equal(first.CacheFileName, serializedSecond.CacheFileName);
        var rawOptions = new AnalysisCacheKey(
            InputSha256,
            TargetAddress,
            "12.2",
            SymbolsHash,
            " decompiler=normal ");
        Assert.Equal(
            rawOptions.CacheFileName,
            new AnalysisCacheKey(
                InputSha256,
                TargetAddress,
                "12.2",
                SymbolsHash,
                "decompiler=normal").CacheFileName);
        const string optionsJson = "{\"analysis\":\"aggressive\",\"decompiler\":\"normal\"}";
        var expected =
            $$"""{"inputSha256":"{{InputSha256}}","virtualAddress":"0x004EBA0C","ghidraVersion":"12.2","symbolsHash":"{{SymbolsHash}}","requestOptions":{{JsonSerializer.Serialize(optionsJson)}}}""";
        Assert.Equal(expected, first.ToCanonicalJson());

        var differentVersion = new AnalysisCacheKey(
            InputSha256,
            TargetAddress,
            "12.3",
            SymbolsHash,
            first.RequestOptions);
        Assert.NotEqual(first.CacheFileName, differentVersion.CacheFileName);

        var variations = new[]
        {
            new AnalysisCacheKey(new string('c', 64), TargetAddress, "12.2", SymbolsHash, first.RequestOptions),
            new AnalysisCacheKey(InputSha256, TargetAddress + 4, "12.2", SymbolsHash, first.RequestOptions),
            differentVersion,
            new AnalysisCacheKey(InputSha256, TargetAddress, "12.2", new string('d', 64), first.RequestOptions),
            new AnalysisCacheKey(
                InputSha256,
                TargetAddress,
                "12.2",
                SymbolsHash,
                "{\"decompiler\":\"aggressive\"}"),
        };
        Assert.Equal(5, variations.Select(key => key.CacheFileName).Distinct().Count());
        Assert.DoesNotContain(first.CacheFileName, variations.Select(key => key.CacheFileName));
    }

    [Fact]
    public async Task DecompileAsync_ReadsCacheOnSecondCallAndReplacesCorruptEntry()
    {
        var cacheDirectory = Path.Combine(_directory, "cache");
        var sourceDirectory = Path.Combine(_directory, "source");
        Directory.CreateDirectory(sourceDirectory);
        var binaryPath = Path.Combine(sourceDirectory, "code.bin");
        await File.WriteAllBytesAsync(binaryPath, [0x01, 0x02, 0x03, 0x04]);
        var originalWriteTime = File.GetLastWriteTimeUtc(binaryPath);

        var runner = new FakeExternalProcessRunner([
            CreateSuccess(GhidraJson),
            CreateSuccess(GhidraJson.Replace("MenuIcon_Update", "MenuIcon_Reloaded", StringComparison.Ordinal)),
        ]);
        var store = new AnalysisCacheStore(cacheDirectory);
        var adapter = new GhidraHeadlessAdapter("analyzeHeadless.bat", runner, store);
        var request = CreateRequest(binaryPath, cacheDirectory);

        var first = await adapter.DecompileAsync(request);
        var second = await adapter.DecompileAsync(request);

        Assert.Equal(1, runner.RunCount);
        Assert.Equal(first.Function.Name, second.Function.Name);
        var cacheFile = Assert.Single(Directory.GetFiles(cacheDirectory));
        Assert.Equal(Path.GetDirectoryName(cacheFile), Path.GetFullPath(cacheDirectory));

        await File.WriteAllTextAsync(cacheFile, "{corrupt");
        var reloaded = await adapter.DecompileAsync(request);

        Assert.Equal(2, runner.RunCount);
        Assert.Equal("MenuIcon_Reloaded", reloaded.Function.Name);
        using (var document = JsonDocument.Parse(await File.ReadAllTextAsync(cacheFile)))
        {
            Assert.Equal(JsonValueKind.Object, document.RootElement.ValueKind);
        }

        Assert.Empty(Directory.GetFiles(cacheDirectory, "*.tmp", SearchOption.TopDirectoryOnly));
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x04 }, await File.ReadAllBytesAsync(binaryPath));
        Assert.Equal(originalWriteTime, File.GetLastWriteTimeUtc(binaryPath));
    }

    [Fact]
    public async Task AnalysisCacheStore_IgnoresStaleAdapterAndSchemaVersions()
    {
        var cacheDirectory = Path.Combine(_directory, "cache");
        var key = CreateKey();
        var result = CreateResult();
        var original = new AnalysisCacheStore(cacheDirectory, adapterVersion: "1", schemaVersion: "1");
        await original.PutAsync(key, result);

        var staleAdapter = new AnalysisCacheStore(cacheDirectory, adapterVersion: "2", schemaVersion: "1");
        var staleSchema = new AnalysisCacheStore(cacheDirectory, adapterVersion: "1", schemaVersion: "2");

        Assert.Null(await staleAdapter.GetAsync(key));
        Assert.Null(await staleSchema.GetAsync(key));

        await staleAdapter.PutAsync(key, result);
        Assert.NotNull(await staleAdapter.GetAsync(key));
        Assert.Null(await original.GetAsync(key));
    }

    [Fact]
    public async Task GetAsync_TreatsTruncatedAndInvalidUtf8EntriesAsMissesThenAllowsReplacement()
    {
        var cacheDirectory = Path.Combine(_directory, "cache");
        var store = new AnalysisCacheStore(cacheDirectory);
        var key = CreateKey();
        var result = CreateResult();
        Directory.CreateDirectory(cacheDirectory);
        var cachePath = Path.Combine(cacheDirectory, key.CacheFileName);

        await File.WriteAllTextAsync(cachePath, "{\"adapterVersion\":\"1.0.0\"");
        Assert.Null(await store.GetAsync(key));
        await store.PutAsync(key, result);
        Assert.Equal(result.Pseudocode, (await store.GetAsync(key))?.Pseudocode);

        await File.WriteAllBytesAsync(cachePath, [0xFF, 0xFE, 0xFD]);
        Assert.Null(await store.GetAsync(key));
        await store.PutAsync(key, result);
        Assert.NotNull(await store.GetAsync(key));
        Assert.Single(Directory.GetFiles(cacheDirectory));
    }

    [Fact]
    public async Task GetAsync_TreatsConcurrentPartialAndUnreadableFilesAsMissesThenReplaces()
    {
        var cacheDirectory = Path.Combine(_directory, "cache");
        var store = new AnalysisCacheStore(cacheDirectory);
        var key = CreateKey();
        var result = CreateResult();
        Directory.CreateDirectory(cacheDirectory);
        var cachePath = Path.Combine(cacheDirectory, key.CacheFileName);
        var partialBytes = System.Text.Encoding.UTF8.GetBytes("{\"adapterVersion\":\"1.0.0\"");

        await using (var partialWriter = new FileStream(
            cachePath,
            FileMode.Create,
            FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete))
        {
            await partialWriter.WriteAsync(partialBytes);
            await partialWriter.FlushAsync();
            Assert.Null(await store.GetAsync(key));
        }

        await store.PutAsync(key, result);
        Assert.NotNull(await store.GetAsync(key));
        await using (var exclusiveReader = new FileStream(
            cachePath,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.None))
        {
            Assert.Null(await store.GetAsync(key));
        }

        await store.PutAsync(key, result);
        Assert.NotNull(await store.GetAsync(key));
    }

    [Fact]
    public async Task PutAsync_WithCanceledTokenDoesNotCreateEntry()
    {
        var cacheDirectory = Path.Combine(_directory, "cache");
        var store = new AnalysisCacheStore(cacheDirectory);
        using var cancellationSource = new CancellationTokenSource();
        cancellationSource.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => store.PutAsync(CreateKey(), CreateResult(), cancellationSource.Token));

        Assert.False(Directory.Exists(cacheDirectory));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static AnalysisCacheKey CreateKey() =>
        new(InputSha256, TargetAddress, "12.2", SymbolsHash, "{\"decompiler\":\"normal\"}");

    private static GhidraRequest CreateRequest(string binaryPath, string cacheDirectory) =>
        new(
            Path.Combine(cacheDirectory, "ghidra-project"),
            binaryPath,
            TargetAddress,
            InputSha256,
            "12.2",
            SymbolsHash,
            new Dictionary<string, string> { ["decompiler"] = "normal" });

    private static GhidraResult CreateResult() =>
        new(
            TargetAddress,
            new GhidraFunctionMetadata("MenuIcon_Update", "void MenuIcon_Update(void)", "void", "__cdecl", false),
            "void MenuIcon_Update(void) {}",
            [new GhidraLocalType("MenuIconState", "struct MenuIconState;")]);

    private static ProcessResult CreateSuccess(string output) =>
        new(0, output, string.Empty, TimeSpan.FromMilliseconds(10), timedOut: false);

    private sealed class FakeExternalProcessRunner(IEnumerable<ProcessResult> results) : IExternalProcessRunner
    {
        private readonly Queue<ProcessResult> _results = new(results);

        public int RunCount { get; private set; }

        public Task<ProcessResult> RunAsync(
            ProcessSpec specification,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RunCount++;
            return Task.FromResult(_results.Dequeue());
        }
    }
}
