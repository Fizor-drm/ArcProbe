namespace ArcProbe.Integrations.Save;

public sealed record SaveLintRequest(
    string ProfilePath,
    string TargetArchivePath,
    string? IpsPath,
    string EditorTransactionId)
{
    public SaveLintRequest(
        string profilePath,
        string targetArchivePath,
        string editorTransactionId)
        : this(profilePath, targetArchivePath, IpsPath: null, editorTransactionId)
    {
    }
}
