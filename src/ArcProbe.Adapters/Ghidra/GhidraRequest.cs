using System.Collections.ObjectModel;
using ArcProbe.Domain.Addresses;

namespace ArcProbe.Adapters.Ghidra;

public sealed record GhidraRequest
{
    public GhidraRequest(
        string projectDirectory,
        string binaryPath,
        ulong virtualAddress,
        string inputSha256 = "",
        string ghidraVersion = "",
        string symbolsHash = "",
        IReadOnlyDictionary<string, string>? requestOptions = null)
    {
        if (string.IsNullOrWhiteSpace(projectDirectory))
        {
            throw new ArgumentException("A Ghidra project directory is required.", nameof(projectDirectory));
        }

        if (string.IsNullOrWhiteSpace(binaryPath))
        {
            throw new ArgumentException("A binary path is required.", nameof(binaryPath));
        }

        var options = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (requestOptions is not null)
        {
            foreach (var option in requestOptions)
            {
                if (string.IsNullOrWhiteSpace(option.Key))
                {
                    throw new ArgumentException(
                        "Ghidra request option names cannot be empty.",
                        nameof(requestOptions));
                }

                if (option.Value is null)
                {
                    throw new ArgumentException(
                        "Ghidra request option values cannot be null.",
                        nameof(requestOptions));
                }

                options.Add(option.Key, option.Value);
            }
        }

        ProjectDirectory = projectDirectory;
        BinaryPath = binaryPath;
        VirtualAddress = virtualAddress;
        InputSha256 = inputSha256 ?? throw new ArgumentNullException(nameof(inputSha256));
        GhidraVersion = ghidraVersion ?? throw new ArgumentNullException(nameof(ghidraVersion));
        SymbolsHash = symbolsHash ?? throw new ArgumentNullException(nameof(symbolsHash));
        RequestOptions = new ReadOnlyDictionary<string, string>(options);
    }

    public GhidraRequest(
        string projectDirectory,
        string binaryPath,
        Address3DS virtualAddress,
        string inputSha256 = "",
        string ghidraVersion = "",
        string symbolsHash = "",
        IReadOnlyDictionary<string, string>? requestOptions = null)
        : this(
            projectDirectory,
            binaryPath,
            virtualAddress.Value,
            inputSha256,
            ghidraVersion,
            symbolsHash,
            requestOptions)
    {
    }

    public string ProjectDirectory { get; }

    public string BinaryPath { get; }

    public ulong VirtualAddress { get; }

    public string InputSha256 { get; }

    public string GhidraVersion { get; }

    public string SymbolsHash { get; }

    public IReadOnlyDictionary<string, string> RequestOptions { get; }
}
