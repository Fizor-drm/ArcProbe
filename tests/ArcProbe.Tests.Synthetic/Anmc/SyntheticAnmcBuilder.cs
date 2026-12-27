using System.Buffers.Binary;

namespace ArcProbe.Tests.Synthetic.Anmc;

/// <summary>
/// Builds deterministic, title-independent ANMC fixtures for inspector tests.
/// </summary>
public sealed class SyntheticAnmcBuilder
{
    public const int HeaderLength = 32;
    public const int DirectoryEntryLength = 16;
    public const int DirectoryOffset = HeaderLength;
    public const int DirectoryKindOffset = 0;
    public const int DirectoryChunkOffset = 4;
    public const int DirectoryChunkLength = 8;
    public const int DirectoryFlagsOffset = 12;
    public const uint TextureTableChunkType = 0x52584554u;
    public const uint LayoutChunkType = 0x5259414Cu;
    public const int LayoutEntryLength = 32;

    private readonly List<uint> _textureCrc32Values = [];
    private readonly List<LayoutEntry> _layoutEntries = [];
    private readonly List<UnknownChunk> _unknownChunks = [];

    public SyntheticAnmcBuilder(uint sourceWidth = 256, uint sourceHeight = 128)
    {
        if (sourceWidth == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceWidth));
        }

        if (sourceHeight == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceHeight));
        }

        SourceWidth = sourceWidth;
        SourceHeight = sourceHeight;
    }

    public uint SourceWidth { get; }

    public uint SourceHeight { get; }

    public SyntheticAnmcBuilder AddUnknownChunk(uint type, ReadOnlySpan<byte> payload)
    {
        if (type is TextureTableChunkType or LayoutChunkType)
        {
            throw new ArgumentException("Known ANMC chunk types cannot be added as unknown chunks.", nameof(type));
        }

        _unknownChunks.Add(new UnknownChunk(type, payload.ToArray()));
        return this;
    }

    public int AddTextureReference(uint crc32)
    {
        var existingIndex = _textureCrc32Values.IndexOf(crc32);
        if (existingIndex >= 0)
        {
            return existingIndex;
        }

        _textureCrc32Values.Add(crc32);
        return _textureCrc32Values.Count - 1;
    }

    public SyntheticAnmcBuilder AddLayoutReference(
        uint textureCrc32,
        uint minU,
        uint minV,
        uint maxU,
        uint maxV,
        uint cellX,
        uint cellY,
        uint slotIndex)
    {
        var textureIndex = AddTextureReference(textureCrc32);
        return AddLayoutEntry(
            checked((uint)textureIndex),
            minU,
            minV,
            maxU,
            maxV,
            cellX,
            cellY,
            slotIndex);
    }

    public SyntheticAnmcBuilder AddLayoutEntry(
        uint textureIndex,
        uint minU,
        uint minV,
        uint maxU,
        uint maxV,
        uint cellX,
        uint cellY,
        uint slotIndex)
    {
        ValidateUv(minU, minV, maxU, maxV);
        _layoutEntries.Add(new LayoutEntry(
            textureIndex,
            minU,
            minV,
            maxU,
            maxV,
            cellX,
            cellY,
            slotIndex));
        return this;
    }

    public byte[] Build()
    {
        var texturePayload = BuildTexturePayload();
        var layoutPayload = BuildLayoutPayload();
        var chunks = new List<Chunk>(_unknownChunks.Count + 2);
        foreach (var unknownChunk in _unknownChunks)
        {
            chunks.Add(new Chunk(unknownChunk.Type, unknownChunk.Payload));
        }

        chunks.Add(new Chunk(TextureTableChunkType, texturePayload));
        chunks.Add(new Chunk(LayoutChunkType, layoutPayload));

        var directoryLength = checked(chunks.Count * DirectoryEntryLength);
        var totalLength = checked(HeaderLength + directoryLength);
        var offsets = new int[chunks.Count];
        for (var index = 0; index < chunks.Count; index++)
        {
            offsets[index] = totalLength;
            totalLength = checked(totalLength + chunks[index].Payload.Length);
        }

        var result = new byte[totalLength];
        "ANMC"u8.CopyTo(result.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(4, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(6, 2), HeaderLength);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8, 4), SourceWidth);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(12, 4), SourceHeight);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(16, 4), checked((uint)totalLength));
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(20, 4), checked((uint)chunks.Count));
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(24, 4), HeaderLength);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(28, 4), 0);

        for (var index = 0; index < chunks.Count; index++)
        {
            var directoryEntry = result.AsSpan(DirectoryOffset + (index * DirectoryEntryLength), DirectoryEntryLength);
            BinaryPrimitives.WriteUInt32LittleEndian(directoryEntry[DirectoryKindOffset..], chunks[index].Type);
            BinaryPrimitives.WriteUInt32LittleEndian(directoryEntry[DirectoryChunkOffset..], checked((uint)offsets[index]));
            BinaryPrimitives.WriteUInt32LittleEndian(
                directoryEntry[DirectoryChunkLength..],
                checked((uint)chunks[index].Payload.Length));
            BinaryPrimitives.WriteUInt32LittleEndian(directoryEntry[DirectoryFlagsOffset..], 0);
            chunks[index].Payload.CopyTo(result.AsSpan(offsets[index]));
        }

        return result;
    }

    private byte[] BuildTexturePayload()
    {
        var payload = new byte[checked(sizeof(uint) + (_textureCrc32Values.Count * sizeof(uint)))];
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, sizeof(uint)), checked((uint)_textureCrc32Values.Count));
        for (var index = 0; index < _textureCrc32Values.Count; index++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(
                payload.AsSpan(sizeof(uint) + (index * sizeof(uint)), sizeof(uint)),
                _textureCrc32Values[index]);
        }

        return payload;
    }

    private byte[] BuildLayoutPayload()
    {
        var payload = new byte[checked(sizeof(uint) + (_layoutEntries.Count * LayoutEntryLength))];
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, sizeof(uint)), checked((uint)_layoutEntries.Count));
        for (var index = 0; index < _layoutEntries.Count; index++)
        {
            var entry = _layoutEntries[index];
            var destination = payload.AsSpan(sizeof(uint) + (index * LayoutEntryLength), LayoutEntryLength);
            BinaryPrimitives.WriteUInt32LittleEndian(destination[0..], entry.TextureIndex);
            BinaryPrimitives.WriteUInt32LittleEndian(destination[4..], entry.MinU);
            BinaryPrimitives.WriteUInt32LittleEndian(destination[8..], entry.MinV);
            BinaryPrimitives.WriteUInt32LittleEndian(destination[12..], entry.MaxU);
            BinaryPrimitives.WriteUInt32LittleEndian(destination[16..], entry.MaxV);
            BinaryPrimitives.WriteUInt32LittleEndian(destination[20..], entry.CellX);
            BinaryPrimitives.WriteUInt32LittleEndian(destination[24..], entry.CellY);
            BinaryPrimitives.WriteUInt32LittleEndian(destination[28..], entry.SlotIndex);
        }

        return payload;
    }

    private void ValidateUv(uint minU, uint minV, uint maxU, uint maxV)
    {
        if (minU > maxU || minV > maxV)
        {
            throw new ArgumentException("The UV rectangle minimum must not exceed its maximum.");
        }

        if (maxU > SourceWidth || maxV > SourceHeight)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxU),
                "The UV rectangle must remain within the declared source dimensions.");
        }
    }

    private sealed record UnknownChunk(uint Type, byte[] Payload);

    private sealed record Chunk(uint Type, byte[] Payload);

    private readonly record struct LayoutEntry(
        uint TextureIndex,
        uint MinU,
        uint MinV,
        uint MaxU,
        uint MaxV,
        uint CellX,
        uint CellY,
        uint SlotIndex);
}
