namespace ArcProbe.Adapters.Processes;

public interface IExternalProcessRunner
{
    Task<ProcessResult> RunAsync(ProcessSpec specification, CancellationToken cancellationToken = default);
}
