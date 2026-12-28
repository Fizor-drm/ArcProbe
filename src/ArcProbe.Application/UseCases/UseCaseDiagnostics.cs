using ArcProbe.Adapters.Gdb;
using ArcProbe.Adapters.Ghidra;
using ArcProbe.Adapters.Rizin;
using ArcProbe.Application.Archives;
using ArcProbe.Application.Workspace;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Vfs.Archives;

namespace ArcProbe.Application.UseCases;

public static class UseCaseDiagnostics
{
    public const string EnvironmentErrorCode = "L5-ENV-001";
    public const string AdapterErrorCode = "L5-ADAPTER-001";
    public const string CancellationCode = "L5-CANCEL-001";
    public const string IpsErrorCode = "L5-IPS-001";

    public static Diagnostic Map(Exception exception, string operation)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);

        if (exception is AggregateException aggregateException)
        {
            var mappedException = aggregateException
                .Flatten()
                .InnerExceptions
                .FirstOrDefault(IsStable);
            return mappedException is null
                ? EnvironmentFailure(exception, operation)
                : Map(mappedException, operation);
        }

        return exception switch
        {
            ApplicationOperationException applicationException => applicationException.Diagnostic,
            OperationCanceledException => Cancellation(exception, operation),
            WorkspaceProfileValidationException profileException => ProfileValidation(profileException),
            ArchiveFormatException archiveException => ArchiveDiagnosticMapper.Map(archiveException),
            RizinAdapterException rizinException => AdapterFailure(
                rizinException.ExecutablePath,
                operation,
                rizinException.FailureKind.ToString(),
                rizinException.Message),
            GhidraAdapterException ghidraException => ghidraException.Diagnostic,
            GdbMiAdapterException gdbException => AdapterFailure(
                gdbException.Command ?? operation,
                operation,
                gdbException.FailureKind.ToString(),
                gdbException.Message),
            InvalidDataException invalidDataException when
                invalidDataException.Message.StartsWith("IPS-FORMAT:", StringComparison.Ordinal) =>
                IpsFailure(invalidDataException),
            _ => EnvironmentFailure(exception, operation),
        };
    }

    public static bool TryMap(Exception exception, string operation, out Diagnostic? diagnostic)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);

        if (exception is AggregateException aggregateException)
        {
            foreach (var innerException in aggregateException.Flatten().InnerExceptions)
            {
                if (IsStable(innerException))
                {
                    diagnostic = Map(innerException, operation);
                    return true;
                }
            }

            diagnostic = null;
            return false;
        }

        if (!IsStable(exception))
        {
            diagnostic = null;
            return false;
        }

        diagnostic = Map(exception, operation);
        return true;
    }

    private static bool IsStable(Exception exception) =>
        exception is ApplicationOperationException or
            OperationCanceledException or
            WorkspaceProfileValidationException or
            ArchiveFormatException or
            RizinAdapterException or
            GhidraAdapterException or
            GdbMiAdapterException or
            InvalidDataException or
            IOException or
            UnauthorizedAccessException or
            InvalidOperationException;

    private static Diagnostic ProfileValidation(WorkspaceProfileValidationException exception) =>
        new(
            exception.DiagnosticCode,
            DiagnosticSeverity.Error,
            exception.FieldName,
            "A valid workspace profile field",
            exception.Message,
            "Correct the reported profile field and retry the operation.");

    private static Diagnostic Cancellation(Exception exception, string operation) =>
        new(
            CancellationCode,
            DiagnosticSeverity.Error,
            operation,
            "The operation completes before cancellation",
            exception.Message,
            "Retry the operation after cancellation has been cleared.");

    private static Diagnostic AdapterFailure(
        string location,
        string operation,
        string failureKind,
        string message) =>
        new(
            AdapterErrorCode,
            DiagnosticSeverity.Error,
            location,
            $"{operation} completes without an adapter failure",
            $"{failureKind}: {message}",
            "Check the configured executable, target connection, and adapter input before retrying.");

    private static Diagnostic IpsFailure(InvalidDataException exception) =>
        new(
            IpsErrorCode,
            DiagnosticSeverity.Error,
            "code.ips",
            "A valid IPS patch stream",
            exception.Message,
            "Regenerate the IPS patch and retry static analysis.");

    private static Diagnostic EnvironmentFailure(Exception exception, string operation) =>
        new(
            EnvironmentErrorCode,
            DiagnosticSeverity.Error,
            operation,
            "The operation completes in a healthy runtime environment",
            exception.Message,
            "Check the workspace inputs and runtime environment before retrying.");
}

public sealed class ApplicationOperationException : Exception
{
    public ApplicationOperationException(Diagnostic diagnostic, Exception innerException)
        : base(FormatMessage(diagnostic, innerException), innerException)
    {
        Diagnostic = diagnostic;
    }

    public Diagnostic Diagnostic { get; }

    private static string FormatMessage(Diagnostic diagnostic, Exception innerException)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        ArgumentNullException.ThrowIfNull(innerException);
        return $"{diagnostic.Code}: {diagnostic.Actual}";
    }
}
