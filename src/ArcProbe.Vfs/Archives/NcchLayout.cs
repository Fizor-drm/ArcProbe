using System.Collections.Immutable;
using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Vfs.Archives;

internal enum NcchEncryptionState
{
    Decrypted,
    Encrypted,
    Unknown,
}

internal enum NcchKind
{
    Executable,
    Data,
    Update,
    Unknown,
}

/// <summary>
/// Validated byte ranges and metadata for a single NCCH content inside a CIA byte source.
/// <see cref="ExeFsOffset"/> and <see cref="RomFsOffset"/> are byte offsets relative to
/// <see cref="ContentOffset"/> (the start of the NCCH content).
/// </summary>
internal sealed record NcchLayout(
    long ContentOffset,
    long ContentLength,
    long ExeFsOffset,
    long ExeFsLength,
    long RomFsOffset,
    long RomFsLength,
    NcchKind Kind,
    NcchEncryptionState EncryptionState,
    bool CompressExefsCode)
{
    public ImmutableArray<Diagnostic> Warnings { get; init; } = ImmutableArray<Diagnostic>.Empty;
}
