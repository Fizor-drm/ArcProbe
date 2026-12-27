using ArcProbe.Domain.Addresses;

namespace ArcProbe.Domain.Contracts;

public interface IStaticAnalyzer
{
    Task<StaticAnalysisResult> AnalyzeAsync(
        StaticFunctionRequest request,
        CancellationToken cancellationToken);
}

public sealed record StaticFunctionRequest
{
    public StaticFunctionRequest(
        Address3DS virtualAddress,
        IReadOnlyVfs overlay,
        bool includeDecompilation,
        IEnumerable<uint> immediateSearchValues,
        IEnumerable<StaticMemorySegment>? memorySegments = null)
    {
        ArgumentNullException.ThrowIfNull(overlay);

        VirtualAddress = virtualAddress;
        Overlay = overlay;
        IncludeDecompilation = includeDecompilation;
        ImmediateSearchValues = ContractCollections.Copy(immediateSearchValues, nameof(immediateSearchValues));
        MemorySegments = ContractCollections.Copy(memorySegments ?? [], nameof(memorySegments));
    }

    public Address3DS VirtualAddress { get; }

    public IReadOnlyVfs Overlay { get; }

    public bool IncludeDecompilation { get; }

    public IReadOnlyList<uint> ImmediateSearchValues { get; }

    public IReadOnlyList<StaticMemorySegment> MemorySegments { get; }
}

public sealed record StaticMemorySegment(
    uint FileOffset,
    Address3DS VirtualAddress,
    int Length);

public sealed record StaticAnalysisResult
{
    public StaticAnalysisResult(
        string disassembly,
        XrefQueryResult xref,
        IEnumerable<ImmediateSearchMatch> immediateSearchMatches,
        string? decompilation)
    {
        ArgumentNullException.ThrowIfNull(disassembly);
        ArgumentNullException.ThrowIfNull(xref);

        Disassembly = disassembly;
        Xref = xref;
        ImmediateSearchMatches = ContractCollections.Copy(immediateSearchMatches, nameof(immediateSearchMatches));
        Decompilation = decompilation;
    }

    public string Disassembly { get; }

    public XrefQueryResult Xref { get; }

    public IReadOnlyList<ImmediateSearchMatch> ImmediateSearchMatches { get; }

    public string? Decompilation { get; }
}

public sealed record ImmediateSearchMatch(
    Address3DS Address,
    uint Value);
