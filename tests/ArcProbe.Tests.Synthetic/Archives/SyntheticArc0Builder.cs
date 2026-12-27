using System.Buffers.Binary;
using System.Text;

namespace ArcProbe.Tests.Synthetic.Archives;

public sealed class SyntheticArc0Builder
{
    private const ushort FormatVersion = 1;
    private readonly string _magic;
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);

    public SyntheticArc0Builder(string magic = "ARC0")
    {
        if (magic is not ("ARC0" or "XPCK"))
        {
            throw new ArgumentException("The synthetic archive magic must be ARC0 or XPCK.", nameof(magic));
        }

        _magic = magic;
    }

    public SyntheticArc0Builder AddFile(string virtualPath, byte[] bytes)
    {
        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            throw new ArgumentException("A virtual path is required.", nameof(virtualPath));
        }

        ArgumentNullException.ThrowIfNull(bytes);
        if (!_files.TryAdd(virtualPath, bytes.ToArray()))
        {
            throw new ArgumentException($"The archive already contains '{virtualPath}'.", nameof(virtualPath));
        }

        return this;
    }

    public byte[] Build()
    {
        var entries = _files.OrderBy(entry => entry.Key, StringComparer.Ordinal).ToArray();
        var encodedPaths = entries
            .Select(entry => new UTF8Encoding(false).GetBytes(entry.Key))
            .ToArray();
        var directoryLength = entries.Sum(entry => 2 + Encoding.UTF8.GetByteCount(entry.Key) + 8);
        var dataLength = entries.Sum(entry => entry.Value.Length);
        var archive = new byte[10 + directoryLength + dataLength];
        Encoding.ASCII.GetBytes(_magic).CopyTo(archive, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(archive.AsSpan(4, 2), FormatVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(6, 4), (uint)entries.Length);

        var directoryPosition = 10;
        var dataPosition = 10 + directoryLength;
        for (var index = 0; index < entries.Length; index++)
        {
            var path = encodedPaths[index];
            BinaryPrimitives.WriteUInt16LittleEndian(
                archive.AsSpan(directoryPosition, 2),
                checked((ushort)path.Length));
            directoryPosition += 2;
            path.CopyTo(archive, directoryPosition);
            directoryPosition += path.Length;
            BinaryPrimitives.WriteUInt32LittleEndian(
                archive.AsSpan(directoryPosition, 4),
                checked((uint)dataPosition));
            BinaryPrimitives.WriteUInt32LittleEndian(
                archive.AsSpan(directoryPosition + 4, 4),
                checked((uint)entries[index].Value.Length));
            directoryPosition += 8;
            entries[index].Value.CopyTo(archive, dataPosition);
            dataPosition += entries[index].Value.Length;
        }

        return archive;
    }
}
