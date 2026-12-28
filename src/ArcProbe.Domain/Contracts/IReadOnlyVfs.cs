namespace ArcProbe.Domain.Contracts;

public interface IReadOnlyVfs
{
    Task<Stream> OpenReadAsync(
        string virtualPath,
        CancellationToken cancellationToken);
}
