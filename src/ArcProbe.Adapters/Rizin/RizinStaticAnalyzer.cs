using System.Globalization;
using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Contracts;
using ArcProbe.Vfs.Ips;

namespace ArcProbe.Adapters.Rizin;

public sealed class RizinStaticAnalyzer : IStaticAnalyzer
{
    private const string CodeVirtualPath = "code.bin";
    private const int DefaultInstructionCount = 16;
    private readonly RizinCliAdapter _adapter;
    private readonly int _instructionCount;

    public RizinStaticAnalyzer(RizinCliAdapter adapter, int instructionCount = DefaultInstructionCount)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        if (instructionCount <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(instructionCount),
                instructionCount,
                "The instruction count must be positive.");
        }

        _adapter = adapter;
        _instructionCount = instructionCount;
    }

    public async Task<StaticAnalysisResult> AnalyzeAsync(
        StaticFunctionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var codeBytes = await ReadAllBytesAsync(request.Overlay, cancellationToken);
        var memoryMap = CreateMemoryMap(request, codeBytes);
        var disassembly = await _adapter.DisassembleAsync(
            memoryMap,
            request.VirtualAddress,
            _instructionCount,
            cancellationToken: cancellationToken);
        var formattedDisassembly = string.Join(
            Environment.NewLine,
            disassembly.Instructions.Select(instruction => string.Create(
                CultureInfo.InvariantCulture,
                $"0x{instruction.Offset:X8}  {instruction.Bytes,-8}  {instruction.Disassembly}")));

        var immediateMatches = new List<ImmediateSearchMatch>();
        foreach (var value in request.ImmediateSearchValues.Distinct())
        {
            var hits = await _adapter.SearchImmediateValuesAsync(
                memoryMap,
                value,
                byteWidth: sizeof(uint),
                cancellationToken);
            immediateMatches.AddRange(hits.Select(hit =>
                new ImmediateSearchMatch(Address3DS.FromUInt32(hit.Address), value)));
        }

        var orderedMatches = immediateMatches
            .DistinctBy(match => (match.Address, match.Value))
            .OrderBy(match => match.Address.Value)
            .ThenBy(match => match.Value)
            .ToArray();
        return new StaticAnalysisResult(
            formattedDisassembly,
            new XrefQueryResult([], [], new Dictionary<string, string>(StringComparer.Ordinal)),
            orderedMatches,
            request.IncludeDecompilation ? formattedDisassembly : null);
    }

    private static IpsMemoryMap CreateMemoryMap(StaticFunctionRequest request, byte[] codeBytes)
    {
        if (request.MemorySegments.Count == 0)
        {
            throw new InvalidDataException("Static analysis requires at least one code memory segment.");
        }

        var segments = request.MemorySegments.Select(segment =>
        {
            if (segment.FileOffset > int.MaxValue ||
                segment.Length <= 0 ||
                (long)segment.FileOffset + segment.Length > codeBytes.Length)
            {
                throw new InvalidDataException(
                    "A static memory segment is outside the code image supplied by the overlay.");
            }

            return new MemorySegment(
                segment.FileOffset,
                segment.VirtualAddress,
                codeBytes.AsSpan(checked((int)segment.FileOffset), segment.Length).ToArray());
        }).ToArray();
        return new IpsMemoryMap(segments, []);
    }

    private static async Task<byte[]> ReadAllBytesAsync(
        IReadOnlyVfs vfs,
        CancellationToken cancellationToken)
    {
        await using var stream = await vfs.OpenReadAsync(CodeVirtualPath, cancellationToken);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        return buffer.ToArray();
    }
}
