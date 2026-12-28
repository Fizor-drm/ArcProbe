using System.Text.Json.Serialization;
using ArcProbe.Domain.Addresses;

namespace ArcProbe.Adapters.Ghidra;

public sealed record GhidraFunctionMetadata(
    string Name,
    string Signature,
    string? ReturnType,
    string? CallingConvention,
    bool IsThunk);

public sealed record GhidraLocalType(string Name, string Declaration);

public sealed record GhidraResult
{
    public GhidraResult(
        ulong address,
        GhidraFunctionMetadata function,
        string pseudocode,
        IReadOnlyList<GhidraLocalType> localTypes)
    {
        ArgumentNullException.ThrowIfNull(function);
        ArgumentNullException.ThrowIfNull(pseudocode);
        ArgumentNullException.ThrowIfNull(localTypes);

        Address = address;
        Function = function;
        Pseudocode = pseudocode;
        LocalTypes = Array.AsReadOnly(localTypes.ToArray());
    }

    public GhidraResult(
        Address3DS address,
        GhidraFunctionMetadata function,
        string pseudocode,
        IReadOnlyList<GhidraLocalType> localTypes)
        : this(address.Value, function, pseudocode, localTypes)
    {
    }

    public ulong Address { get; }

    public GhidraFunctionMetadata Function { get; }

    public string Pseudocode { get; }

    public IReadOnlyList<GhidraLocalType> LocalTypes { get; }

    [JsonIgnore]
    public GhidraFunctionMetadata FunctionMetadata => Function;

    [JsonIgnore]
    public string DecompiledCode => Pseudocode;

    [JsonIgnore]
    public string CPseudocode => Pseudocode;
}
