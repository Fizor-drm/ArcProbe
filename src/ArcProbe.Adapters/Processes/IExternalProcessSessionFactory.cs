namespace ArcProbe.Adapters.Processes;

public interface IExternalProcessSessionFactory
{
    Task<IExternalProcessSession> StartSessionAsync(
        ProcessSpec specification,
        CancellationToken cancellationToken = default);
}
