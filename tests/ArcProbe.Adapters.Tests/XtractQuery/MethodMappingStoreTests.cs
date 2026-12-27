using ArcProbe.Adapters.XtractQuery;
using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Adapters.Tests.XtractQuery;

public sealed class MethodMappingStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "arcprobe-method-mapping-tests",
        Guid.NewGuid().ToString("N"));

    public MethodMappingStoreTests()
    {
        Directory.CreateDirectory(_directory);
    }

    [Fact]
    public async Task LoadAsync_ResolvesStringAndObjectEntries()
    {
        var mappingPath = Path.Combine(_directory, MethodMappingStore.DefaultFileName);
        await File.WriteAllTextAsync(
            mappingPath,
            """{"sub15470":"DrawMenuIcon","sub24680":{"value":"ResolveMenuAsset"}}""");

        var store = await MethodMappingStore.LoadAsync(_directory, CancellationToken.None);

        Assert.Equal(mappingPath, store.MappingFilePath);
        Assert.Equal("DrawMenuIcon", store.Resolve("sub15470"));
        Assert.Equal("ResolveMenuAsset", store.Resolve("sub24680"));
        Assert.Equal("DrawMenuIcon", store.ResolveWithDiagnostic("sub15470").MethodName);
        Assert.True(store.ResolveWithDiagnostic("sub15470").IsMapped);
        Assert.Null(store.ResolveWithDiagnostic("sub15470").Warning);

        var unresolved = store.ResolveWithDiagnostic("sub99999");
        Assert.Equal("sub99999", unresolved.MethodName);
        Assert.Equal(mappingPath, unresolved.Warning?.Location);
    }

    [Fact]
    public void Resolve_ReturnsOriginalSubIdAndWarningPathForUnmappedMethod()
    {
        var store = new MethodMappingStore(new Dictionary<string, string>
        {
            ["sub15470"] = "DrawMenuIcon",
        });

        Assert.Equal("sub99999", store.Resolve("sub99999"));

        var resolution = store.ResolveWithDiagnostic("sub99999");
        Assert.False(resolution.IsMapped);
        Assert.Equal("sub99999", resolution.MethodName);
        var warning = Assert.IsType<Diagnostic>(resolution.Warning);
        Assert.Equal(MethodMappingStore.UnmappedMethodWarningCode, warning.Code);
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Equal(MethodMappingStore.DefaultFileName, warning.Location);
        Assert.Equal("sub99999", warning.Actual);
    }

    [Fact]
    public async Task LoadAsync_RejectsMalformedDuplicateAndOversizedDocuments()
    {
        var mappingPath = Path.Combine(_directory, MethodMappingStore.DefaultFileName);
        await File.WriteAllTextAsync(mappingPath, "{ broken");

        var malformed = await Assert.ThrowsAsync<MethodMappingStoreException>(
            () => MethodMappingStore.LoadAsync(_directory, CancellationToken.None));
        Assert.Equal(MethodMappingStoreFailureKind.InvalidJson, malformed.FailureKind);
        Assert.Equal(mappingPath, malformed.MappingFilePath);

        await File.WriteAllTextAsync(mappingPath, """{"sub1":"One","sub1":"Two"}""");
        var duplicate = await Assert.ThrowsAsync<MethodMappingStoreException>(
            () => MethodMappingStore.LoadAsync(_directory, CancellationToken.None));
        Assert.Equal(MethodMappingStoreFailureKind.InvalidData, duplicate.FailureKind);

        await File.WriteAllTextAsync(
            mappingPath,
            "{\"sub1\":\"" + new string('x', MethodMappingStore.MaxMappingFileBytes) + "\"}");
        var oversized = await Assert.ThrowsAsync<MethodMappingStoreException>(
            () => MethodMappingStore.LoadAsync(_directory, CancellationToken.None));
        Assert.Equal(MethodMappingStoreFailureKind.FileTooLarge, oversized.FailureKind);
    }

    [Fact]
    public void Constructor_CopiesMappingsAndExposesReadOnlyDictionary()
    {
        var source = new Dictionary<string, string> { ["sub15470"] = "DrawMenuIcon" };
        var store = new MethodMappingStore(source);
        source["sub15470"] = "Changed";

        Assert.Equal("DrawMenuIcon", store.Resolve("sub15470"));
        var mappings = Assert.IsAssignableFrom<ICollection<KeyValuePair<string, string>>>(store.Mappings);
        Assert.True(mappings.IsReadOnly);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
