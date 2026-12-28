using ArcProbe.Domain.Addresses;
using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Domain.Contracts;

public interface IDynamicProbe
{
    Task<ProbeCaptureResult> CaptureAsync(
        ProbeSpec spec,
        CancellationToken cancellationToken);
}

public sealed record ProbeSpec
{
    public ProbeSpec(
        Address3DS targetAddress,
        ProbeInstructionSet instructionSet,
        string? condition,
        int maxHits,
        IEnumerable<string> registers,
        IEnumerable<MemoryDumpSpec> memoryDumps,
        bool captureReturn,
        TimeSpan? timeout = null)
    {
        TargetAddress = targetAddress;
        InstructionSet = instructionSet;
        Condition = condition;
        MaxHits = maxHits;
        Registers = ContractCollections.Copy(registers, nameof(registers));
        MemoryDumps = ContractCollections.Copy(memoryDumps, nameof(memoryDumps));
        CaptureReturn = captureReturn;
        if (timeout is not null && timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "The probe timeout must be positive.");
        }

        Timeout = timeout;
    }

    public Address3DS TargetAddress { get; }

    public ProbeInstructionSet InstructionSet { get; }

    public string? Condition { get; }

    public int MaxHits { get; }

    public IReadOnlyList<string> Registers { get; }

    public IReadOnlyList<MemoryDumpSpec> MemoryDumps { get; }

    public bool CaptureReturn { get; }

    public TimeSpan? Timeout { get; }
}

public enum ProbeInstructionSet
{
    Arm,
    Thumb,
}

public sealed record MemoryDumpSpec(
    string Expression,
    int ByteCount);

public sealed record ProbeCaptureResult
{
    public ProbeCaptureResult(
        Address3DS targetAddress,
        string? symbolName,
        bool detachedCleanly,
        IEnumerable<ProbeCaptureHit> hits,
        IEnumerable<Diagnostic> diagnostics)
    {
        TargetAddress = targetAddress;
        SymbolName = symbolName;
        DetachedCleanly = detachedCleanly;
        Hits = ContractCollections.Copy(hits, nameof(hits));
        Diagnostics = ContractCollections.Copy(diagnostics, nameof(diagnostics));
    }

    public Address3DS TargetAddress { get; }

    public string? SymbolName { get; }

    public bool DetachedCleanly { get; }

    public IReadOnlyList<ProbeCaptureHit> Hits { get; }

    public IReadOnlyList<Diagnostic> Diagnostics { get; }
}

public sealed record ProbeCaptureHit
{
    public ProbeCaptureHit(
        int hitIndex,
        DateTimeOffset timestampUtc,
        Address3DS callerLr,
        IReadOnlyDictionary<string, string> entryRegisters,
        Address3DS returnRegisterR0,
        HeapPointerContext? heapContext)
    {
        HitIndex = hitIndex;
        TimestampUtc = timestampUtc;
        CallerLr = callerLr;
        EntryRegisters = ContractCollections.Copy(entryRegisters, nameof(entryRegisters));
        ReturnRegisterR0 = returnRegisterR0;
        HeapContext = heapContext;
    }

    public int HitIndex { get; }

    public DateTimeOffset TimestampUtc { get; }

    public Address3DS CallerLr { get; }

    public IReadOnlyDictionary<string, string> EntryRegisters { get; }

    public Address3DS ReturnRegisterR0 { get; }

    public HeapPointerContext? HeapContext { get; }
}

public sealed record HeapPointerContext(
    Address3DS Pointer,
    Address3DS BlockStart,
    uint BlockSize,
    uint OffsetInStruct,
    string Signature);
