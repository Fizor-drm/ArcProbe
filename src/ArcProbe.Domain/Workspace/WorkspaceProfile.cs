namespace ArcProbe.Domain.Workspace;

public sealed record WorkspaceProfile
{
    public WorkspaceProfile(
        string profileName,
        IReadOnlyList<string> titleIds,
        WorkspacePaths paths,
        ExternalToolPaths externalTools,
        GdbStubSettings gdbStub)
    {
        ArgumentNullException.ThrowIfNull(profileName);
        ArgumentNullException.ThrowIfNull(titleIds);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(externalTools);
        ArgumentNullException.ThrowIfNull(gdbStub);

        ProfileName = profileName;
        TitleIds = Array.AsReadOnly(titleIds.ToArray());
        Paths = paths;
        ExternalTools = externalTools;
        GdbStub = gdbStub;
    }

    public string ProfileName { get; }

    public IReadOnlyList<string> TitleIds { get; }

    public WorkspacePaths Paths { get; }

    public ExternalToolPaths ExternalTools { get; }

    public GdbStubSettings GdbStub { get; }
}

public sealed record WorkspacePaths(
    string VanillaFaPath,
    string VanillaCodeBinPath,
    string VanillaExheaderPath,
    string? ModFaPath,
    string? ModCodeIpsPath,
    string CacheDir,
    string SchemaDir);

public sealed record ExternalToolPaths(
    string? RizinExe,
    string? GhidraHeadlessBat,
    string? ArmGdbExe,
    string? XtractQueryExe);

public sealed record GdbStubSettings(
    string Host,
    int Port,
    int DefaultTimeoutSec);
