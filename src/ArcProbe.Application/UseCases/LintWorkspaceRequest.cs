namespace ArcProbe.Application.UseCases;

public sealed record LintWorkspaceRequest(
    string ProfilePath,
    string TargetPath,
    string? IpsPath = null,
    string? Scope = null)
{
    public const string AutoScope = "auto";
    public const string CfgScope = "cfg";
    public const string AllScope = "all";

    public static bool IsSupportedScope(string? scope) =>
        scope is null or AutoScope or CfgScope or AllScope;
}
