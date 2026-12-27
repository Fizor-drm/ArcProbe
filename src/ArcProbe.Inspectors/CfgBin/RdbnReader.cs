namespace ArcProbe.Inspectors.CfgBin;

public sealed class RdbnReader
{
    public CfgBinDocument Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return Parse(CfgBinReaderCore.ReadBytes(stream));
    }

    public async Task<CfgBinDocument> ReadAsync(
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var bytes = await CfgBinReaderCore.ReadBytesAsync(stream, cancellationToken);
        return Parse(bytes);
    }

    public CfgBinDocument Parse(ReadOnlyMemory<byte> bytes) =>
        CfgBinReaderCore.Parse(bytes.ToArray(), CfgBinFormat.Rdbn);
}
