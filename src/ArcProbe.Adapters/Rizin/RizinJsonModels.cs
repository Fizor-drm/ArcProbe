using System.Text.Json.Serialization;

namespace ArcProbe.Adapters.Rizin;

public sealed record RizinDisassembly
{
    public RizinDisassembly(IEnumerable<RizinInstruction> instructions)
    {
        ArgumentNullException.ThrowIfNull(instructions);
        Instructions = Array.AsReadOnly(instructions.ToArray());
    }

    public IReadOnlyList<RizinInstruction> Instructions { get; }
}

public sealed record RizinInstruction
{
    public RizinInstruction(
        uint offset,
        int size,
        string bytes,
        string opcode,
        string disassembly,
        string? esil = null,
        string? family = null,
        string? type = null,
        uint? jump = null,
        uint? fail = null,
        uint? functionAddress = null,
        bool? referencePointer = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        ArgumentNullException.ThrowIfNull(opcode);
        ArgumentNullException.ThrowIfNull(disassembly);

        if (size <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "An instruction size must be positive.");
        }

        Offset = offset;
        Size = size;
        Bytes = bytes;
        Opcode = opcode;
        Disassembly = disassembly;
        Esil = esil;
        Family = family;
        Type = type;
        Jump = jump;
        Fail = fail;
        FunctionAddress = functionAddress;
        ReferencePointer = referencePointer;
    }

    public uint Offset { get; }

    public int Size { get; }

    public string Bytes { get; }

    public string Opcode { get; }

    public string Disassembly { get; }

    public string? Esil { get; }

    public string? Family { get; }

    public string? Type { get; }

    public uint? Jump { get; }

    public uint? Fail { get; }

    public uint? FunctionAddress { get; }

    public bool? ReferencePointer { get; }
}

public sealed record RizinSearchHit
{
    public RizinSearchHit(
        uint address,
        int size,
        string flag,
        IEnumerable<RizinXref>? xrefs = null)
    {
        if (size <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "A search hit size must be positive.");
        }

        if (string.IsNullOrWhiteSpace(flag))
        {
            throw new ArgumentException("A search hit flag is required.", nameof(flag));
        }

        Address = address;
        Size = size;
        Flag = flag;
        Xrefs = Array.AsReadOnly((xrefs ?? []).ToArray());
    }

    public uint Address { get; }

    public int Size { get; }

    public string Flag { get; }

    public IReadOnlyList<RizinXref> Xrefs { get; }
}

public sealed record RizinXref
{
    public RizinXref(uint from, uint to, string type)
    {
        if (string.IsNullOrWhiteSpace(type))
        {
            throw new ArgumentException("An xref type is required.", nameof(type));
        }

        From = from;
        To = to;
        RawType = type;
        Type = ParseType(type);
    }

    public uint From { get; }

    public uint To { get; }

    public RizinXrefType Type { get; }

    public string RawType { get; }

    private static RizinXrefType ParseType(string type)
    {
        return type.ToUpperInvariant() switch
        {
            "CALL" => RizinXrefType.Call,
            "JUMP" or "JMP" => RizinXrefType.Jump,
            "CODE" => RizinXrefType.Code,
            "DATA" => RizinXrefType.Data,
            _ => RizinXrefType.Unknown,
        };
    }
}

public enum RizinXrefType
{
    Unknown,
    Call,
    Jump,
    Code,
    Data,
}

internal sealed class RizinInstructionDto
{
    [JsonPropertyName("offset")]
    public uint? Offset { get; init; }

    [JsonPropertyName("size")]
    public int? Size { get; init; }

    [JsonPropertyName("bytes")]
    public string? Bytes { get; init; }

    [JsonPropertyName("opcode")]
    public string? Opcode { get; init; }

    [JsonPropertyName("disasm")]
    public string? Disassembly { get; init; }

    [JsonPropertyName("esil")]
    public string? Esil { get; init; }

    [JsonPropertyName("family")]
    public string? Family { get; init; }

    [JsonPropertyName("type")]
    public string? Type { get; init; }

    [JsonPropertyName("jump")]
    public uint? Jump { get; init; }

    [JsonPropertyName("fail")]
    public uint? Fail { get; init; }

    [JsonPropertyName("fcn_addr")]
    public uint? FunctionAddress { get; init; }

    [JsonPropertyName("refptr")]
    public bool? ReferencePointer { get; init; }
}

internal sealed class RizinSearchHitDto
{
    [JsonPropertyName("address")]
    public uint? Address { get; init; }

    [JsonPropertyName("size")]
    public int? Size { get; init; }

    [JsonPropertyName("flag")]
    public string? Flag { get; init; }
}

internal sealed class RizinXrefDto
{
    [JsonPropertyName("from")]
    public uint? From { get; init; }

    [JsonPropertyName("to")]
    public uint? To { get; init; }

    [JsonPropertyName("type")]
    public string? Type { get; init; }
}
