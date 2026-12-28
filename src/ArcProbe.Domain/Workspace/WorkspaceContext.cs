using System.Collections.ObjectModel;

namespace ArcProbe.Domain.Workspace;

public sealed record WorkspaceContext
{
    public WorkspaceContext(
        WorkspaceProfile profile,
        IReadOnlyDictionary<string, string> inputSha256)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(inputSha256);

        Profile = profile;
        InputSha256 = new ReadOnlyDictionary<string, string>(
            new Dictionary<string, string>(inputSha256, StringComparer.Ordinal));
    }

    public WorkspaceProfile Profile { get; }

    public IReadOnlyDictionary<string, string> InputSha256 { get; }
}
