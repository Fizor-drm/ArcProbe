namespace ArcProbe.Adapters.Processes;

public interface IExternalProcessSession : IAsyncDisposable
{
    Stream StandardInput { get; }

    Stream StandardOutput { get; }

    Stream StandardError { get; }

    Task TerminateAsync();
}
