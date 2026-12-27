using ArcProbe.Domain.Diagnostics;
using ArcProbe.Vfs.Archives;

namespace ArcProbe.Application.Archives;

public static class ArchiveDiagnosticMapper
{
    public static Diagnostic Map(ArchiveFormatException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception.ToDiagnostic();
    }

    public static bool TryMap(Exception? exception, out Diagnostic? diagnostic)
    {
        if (exception is ArchiveFormatException archiveException)
        {
            diagnostic = Map(archiveException);
            return true;
        }

        diagnostic = null;
        return false;
    }
}
