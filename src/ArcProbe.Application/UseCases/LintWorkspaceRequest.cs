namespace ArcProbe.Application.UseCases;

public sealed record LintWorkspaceRequest(
    string ProfilePath,
    string TargetPath,
    string? IpsPath = null);
