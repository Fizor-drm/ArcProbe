using ArcProbe.Application.Archives;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Vfs.Archives;

namespace ArcProbe.Application.Tests.Archives;

public sealed class ArchiveDiagnosticMapperTests
{
    [Fact]
    public void MapConvertsArchiveFormatExceptionToStableDiagnostic()
    {
        var exception = new ArchiveFormatException(
            "ARC0",
            "archive://arc0",
            "The archive header is malformed.");

        var diagnostic = ArchiveDiagnosticMapper.Map(exception);

        Assert.Equal("L5-ARCHIVE-001", diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("archive://arc0", diagnostic.Location);
        Assert.Equal("ARC0", diagnostic.Expected);
        Assert.Equal("The archive header is malformed.", diagnostic.Actual);
    }

    [Fact]
    public void TryMapLeavesUnrelatedExceptionsForOtherMappings()
    {
        var mapped = ArchiveDiagnosticMapper.TryMap(
            new InvalidOperationException("unrelated"),
            out var diagnostic);

        Assert.False(mapped);
        Assert.Null(diagnostic);
    }
}
