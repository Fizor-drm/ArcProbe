using System.Diagnostics;
using System.Runtime.InteropServices;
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
        var queryFirst = new AnalysisCacheKey(
            InputSha256,
            TargetAddress,
            "12.2",
            SymbolsHash,
            "b=2&a=1");
        var querySecond = new AnalysisCacheKey(
            InputSha256,
            TargetAddress,
            "12.2",
            SymbolsHash,
            "a=1&b=2");
        var queryDictionary = new AnalysisCacheKey(
            InputSha256,
            TargetAddress,
            "12.2",
            SymbolsHash,
            new Dictionary<string, string>
            {
                ["b"] = "2",
                ["a"] = "1",
            });
        Assert.Equal(queryFirst, querySecond);
        Assert.Equal(queryFirst, queryDictionary);
        Assert.Equal(queryFirst.CacheFileName, querySecond.CacheFileName);
        Assert.Equal(queryFirst.CacheFileName, queryDictionary.CacheFileName);

        var opaque = new AnalysisCacheKey(
            InputSha256,
            TargetAddress,
            "12.2",
            SymbolsHash,
            "  opaque://token?x=1&flag  ");
        Assert.Equal("opaque://token?x=1&flag", opaque.RequestOptions);
        Assert.NotEqual(queryFirst.CacheFileName, opaque.CacheFileName);
        var invalidJson = new AnalysisCacheKey(
            InputSha256,
            TargetAddress,
            "12.2",
            SymbolsHash,
            "  {not-json  ");
        Assert.Equal("{not-json", invalidJson.RequestOptions);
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

    [Fact]
    public async Task PutAsync_RejectsReparsePointCacheRootBeforeWriting()
    {
        var targetDirectory = Path.Combine(_directory, "target");
        var linkedCacheRoot = Path.Combine(_directory, "cache-link");
        Directory.CreateDirectory(targetDirectory);
        var sentinelPath = Path.Combine(targetDirectory, "sentinel.txt");
        await File.WriteAllTextAsync(sentinelPath, "unchanged");

        try
        {
            Assert.True(
                TryCreateDirectoryLink(linkedCacheRoot, targetDirectory),
                "The filesystem must support a symbolic link or Windows junction for this safety regression.");
            var store = new AnalysisCacheStore(linkedCacheRoot);

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => store.PutAsync(CreateKey(), CreateResult()));

            Assert.Equal([sentinelPath], Directory.GetFiles(targetDirectory));
            Assert.Equal("unchanged", await File.ReadAllTextAsync(sentinelPath));
        }
        finally
        {
            if (Directory.Exists(linkedCacheRoot))
            {
                Directory.Delete(linkedCacheRoot);
            }
        }
    }

    [Fact]
    public async Task GetAndPut_RejectHardLinkedCacheEntryWithoutChangingTarget()
    {
        var cacheDirectory = Path.Combine(_directory, "cache");
        var targetDirectory = Path.Combine(_directory, "target");
        Directory.CreateDirectory(cacheDirectory);
        Directory.CreateDirectory(targetDirectory);
        var targetPath = Path.Combine(targetDirectory, "marker.txt");
        const string marker = "target-marker-unchanged";
        await File.WriteAllTextAsync(targetPath, marker);
        var targetWriteTime = File.GetLastWriteTimeUtc(targetPath);
        var key = CreateKey();
        var entryPath = Path.Combine(cacheDirectory, key.CacheFileName);
        Assert.True(
            TryCreateHardLink(entryPath, targetPath),
            "The filesystem must support hard links for this safety regression.");

        var store = new AnalysisCacheStore(cacheDirectory);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.GetAsync(key));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.PutAsync(key, CreateResult()));

        Assert.Equal(marker, await File.ReadAllTextAsync(targetPath));
        Assert.Equal(marker, await File.ReadAllTextAsync(entryPath));
        Assert.Equal(targetWriteTime, File.GetLastWriteTimeUtc(targetPath));
        Assert.Empty(Directory.GetFiles(cacheDirectory, "*.tmp", SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task GetAndPut_RejectReparsePointCacheEntryWithoutChangingTarget()
    {
        var cacheDirectory = Path.Combine(_directory, "cache");
        var targetDirectory = Path.Combine(_directory, "target");
        Directory.CreateDirectory(cacheDirectory);
        Directory.CreateDirectory(targetDirectory);
        var targetPath = Path.Combine(targetDirectory, "marker.txt");
        const string marker = "target-marker-unchanged";
        await File.WriteAllTextAsync(targetPath, marker);
        var targetWriteTime = File.GetLastWriteTimeUtc(targetPath);
        var key = CreateKey();
        var entryPath = Path.Combine(cacheDirectory, key.CacheFileName);
        Assert.True(
            TryCreateEntryReparsePoint(entryPath, targetPath, targetDirectory),
            "The filesystem must support a file symbolic link or directory junction for this safety regression.");

        var store = new AnalysisCacheStore(cacheDirectory);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.GetAsync(key));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.PutAsync(key, CreateResult()));

        Assert.Equal(marker, await File.ReadAllTextAsync(targetPath));
        Assert.Equal(targetWriteTime, File.GetLastWriteTimeUtc(targetPath));
        Assert.Empty(Directory.GetFiles(cacheDirectory, "*.tmp", SearchOption.TopDirectoryOnly));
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

    private static bool TryCreateHardLink(string linkPath, string targetPath)
    {
        if (OperatingSystem.IsWindows())
        {
            return CreateHardLinkW(linkPath, targetPath, IntPtr.Zero);
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            return Link(targetPath, linkPath) == 0;
        }

        return false;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(
        [MarshalAs(UnmanagedType.LPWStr)] string fileName,
        [MarshalAs(UnmanagedType.LPWStr)] string existingFileName,
        IntPtr securityAttributes);

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string oldPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath);

    private static bool TryCreateEntryReparsePoint(
        string entryPath,
        string targetFile,
        string targetDirectory)
    {
        try
        {
            File.CreateSymbolicLink(entryPath, targetFile);
            return true;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return TryCreateDirectoryLink(entryPath, targetDirectory);
        }
    }

    private static bool TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add("mklink");
            startInfo.ArgumentList.Add("/J");
            startInfo.ArgumentList.Add(linkPath);
            startInfo.ArgumentList.Add(targetPath);
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return false;
            }

            if (!process.WaitForExit(5000))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
                return false;
            }

            return process.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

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
