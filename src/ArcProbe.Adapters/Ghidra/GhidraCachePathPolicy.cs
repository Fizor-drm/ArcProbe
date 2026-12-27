namespace ArcProbe.Adapters.Ghidra;

public static class GhidraCachePathPolicy
{
    public static string NormalizeCacheRoot(string cacheDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(cacheDirectory));
    }

    public static void ValidateCacheRoot(string cacheDirectory)
    {
        var cacheRoot = NormalizeCacheRoot(cacheDirectory);
        InspectPathAndAncestors(cacheRoot, "cache root");
    }

    public static string ValidateProjectDirectory(
        string cacheDirectory,
        string projectDirectory)
    {
        var cacheRoot = NormalizeCacheRoot(cacheDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectDirectory);
        var projectPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDirectory));
        var relativePath = Path.GetRelativePath(cacheRoot, projectPath);
        if (relativePath == ".." ||
            relativePath.StartsWith(
                $"..{Path.DirectorySeparatorChar}",
                StringComparison.Ordinal) ||
            Path.IsPathRooted(relativePath))
        {
            throw new ArgumentException(
                "The Ghidra project directory must be the configured cache directory or a child of it.",
                nameof(projectDirectory));
        }

        InspectPathAndAncestors(cacheRoot, "cache root");
        InspectDescendantComponents(cacheRoot, projectPath);
        return projectPath;
    }

    private static void InspectPathAndAncestors(string path, string description)
    {
        var current = path;
        while (current is not null)
        {
            InspectDirectoryComponent(current, description);
            var parent = Path.GetDirectoryName(current);
            if (parent is null || string.Equals(parent, current, PathComparison))
            {
                break;
            }

            current = Path.TrimEndingDirectorySeparator(parent);
        }
    }

    private static void InspectDescendantComponents(string cacheRoot, string projectPath)
    {
        var current = projectPath;
        while (!string.Equals(current, cacheRoot, PathComparison))
        {
            InspectDirectoryComponent(current, "Ghidra project path");
            var parent = Path.GetDirectoryName(current);
            if (parent is null)
            {
                throw new ArgumentException(
                    "The Ghidra project directory must be the configured cache directory or a child of it.",
                    nameof(projectPath));
            }

            current = Path.TrimEndingDirectorySeparator(parent);
        }

        InspectDirectoryComponent(cacheRoot, "cache root");
    }

    private static void InspectDirectoryComponent(string path, string description)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return;
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"The {description} path '{path}' could not be inspected safely.",
                exception);
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException(
                $"The {description} path '{path}' cannot be a reparse point, junction, or symbolic link.");
        }

        if ((attributes & FileAttributes.Directory) == 0)
        {
            throw new ArgumentException(
                $"The {description} path '{path}' must be a directory.",
                nameof(path));
        }
    }

    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;
}
