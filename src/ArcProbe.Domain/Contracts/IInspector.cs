using ArcProbe.Domain.Diagnostics;
using ArcProbe.Domain.Workspace;

namespace ArcProbe.Domain.Contracts;

public interface IInspector
{
    Task<IReadOnlyList<Diagnostic>> InspectAsync(
        InspectionContext context,
        CancellationToken cancellationToken);
}

public sealed record InspectionContext(
    WorkspaceContext Workspace,
    IReadOnlyVfs Vfs,
    string VirtualPath);
