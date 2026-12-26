using ArcProbe.Domain.Workspace;

namespace ArcProbe.Domain.Contracts;

public interface IWorkspaceLoader
{
    Task<WorkspaceContext> LoadAsync(
        string profilePath,
        CancellationToken cancellationToken);
}
