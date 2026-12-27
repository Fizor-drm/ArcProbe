namespace ArcProbe.Domain.Schema;

public sealed record SchemaRegistryProfile
{
    public const string DefaultCrc32FileName = "crc32.json";
    public const string DefaultMethodMappingFileName = "methodMapping.json";
    public const string DefaultSymbolsFileName = "symbols.csv";

    public SchemaRegistryProfile(
        string schemaDirectory,
        string? crc32FileName = DefaultCrc32FileName,
        string methodMappingFileName = DefaultMethodMappingFileName,
        string symbolsFileName = DefaultSymbolsFileName,
        IEnumerable<string>? optionalDictionaryFileNames = null)
    {
        if (string.IsNullOrWhiteSpace(schemaDirectory))
        {
            throw new ArgumentException("A schema directory is required.", nameof(schemaDirectory));
        }

        SchemaDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(schemaDirectory));
        Crc32FileName = crc32FileName is null
            ? null
            : NormalizeFileName(crc32FileName, SchemaDirectory, nameof(crc32FileName));
        MethodMappingFileName = NormalizeFileName(
            methodMappingFileName,
            SchemaDirectory,
            nameof(methodMappingFileName));
        SymbolsFileName = NormalizeFileName(symbolsFileName, SchemaDirectory, nameof(symbolsFileName));

        var optionalFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Crc32FileName is not null)
        {
            optionalFiles.Add(Crc32FileName);
        }

        if (optionalDictionaryFileNames is not null)
        {
            foreach (var fileName in optionalDictionaryFileNames)
            {
                optionalFiles.Add(NormalizeFileName(
                    fileName,
                    SchemaDirectory,
                    nameof(optionalDictionaryFileNames)));
            }
        }

        OptionalDictionaryFileNames = Array.AsReadOnly(
            optionalFiles.OrderBy(fileName => fileName, StringComparer.Ordinal).ToArray());
    }

    public string SchemaDirectory { get; }

    public string? Crc32FileName { get; }

    public string MethodMappingFileName { get; }

    public string SymbolsFileName { get; }

    public IReadOnlyList<string> OptionalDictionaryFileNames { get; }

    public string? Crc32Path => Crc32FileName is null ? null : ResolvePath(Crc32FileName);

    public string MethodMappingPath => ResolvePath(MethodMappingFileName);

    public string SymbolsPath => ResolvePath(SymbolsFileName);

    public string ResolvePath(string relativePath)
    {
        var normalizedRelativePath = NormalizeFileName(
            relativePath,
            SchemaDirectory,
            nameof(relativePath));
        var fullPath = Path.GetFullPath(Path.Combine(SchemaDirectory, normalizedRelativePath));
        return fullPath;
    }

    private static string NormalizeFileName(
        string fileName,
        string schemaDirectory,
        string parameterName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new ArgumentException("A schema file name is required.", parameterName);
        }

        if (Path.IsPathRooted(fileName))
        {
            throw new ArgumentException("Schema file names must be relative paths.", parameterName);
        }

        var fullPath = Path.GetFullPath(Path.Combine(schemaDirectory, fileName));
        var relativePath = Path.GetRelativePath(schemaDirectory, fullPath);
        if (relativePath == "." ||
            relativePath == ".." ||
            relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
            Path.IsPathRooted(relativePath))
        {
            throw new ArgumentException(
                "Schema file paths must remain inside the schema directory.",
                parameterName);
        }

        return relativePath;
    }
}
