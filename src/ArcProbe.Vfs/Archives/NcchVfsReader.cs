using System.Buffers.Binary;
using System.Collections.Immutable;
using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Vfs.Archives;

internal static class NcchVfsReader
{
    internal const string BoundaryDiagnosticCode = "L5-CIA-NCCH-BOUNDARY-001";
    internal const string EncryptedDiagnosticCode = "L5-CIA-NCCH-ENCRYPTED-001";
    internal const string UnsupportedDiagnosticCode = "L5-CIA-NCCH-UNSUPPORTED-001";
    internal const string ContentMismatchDiagnosticCode = "L5-CIA-CONTENT-002";

    internal const int HeaderSize = 0x200;
    internal const long BaseMediaUnit = 0x200L;
    internal const int MaxMediaUnitShift = 31;

    private const int MagicOffset = 0x100;
    private const int ContentSizeUnitsOffset = 0x104;
    private const int ExHeaderSizeBytesOffset = 0x180;
    private const int Flags5Offset = 0x18D;
    private const int Flags6Offset = 0x18E;
    private const int Flags7Offset = 0x18F;
    private const int PlainRegionOffset = 0x190;
    private const int PlainRegionSizeOffset = 0x194;
    private const int LogoRegionOffset = 0x198;
    private const int LogoRegionSizeOffset = 0x19C;
    private const int ExeFsRegionOffset = 0x1A0;
    private const int ExeFsRegionSizeOffset = 0x1A4;
    private const int ExeFsHashRegionSizeOffset = 0x1A8;
    private const int RomFsRegionOffset = 0x1B0;
    private const int RomFsRegionSizeOffset = 0x1B4;
    private const int RomFsHashRegionSizeOffset = 0x1B8;
    private const int SciCompressExefsCodeOffset = 0x0D;

    private const byte ContentTypeDataFlag = 0x01;
    private const byte ContentTypeExecutableFlag = 0x02;
    private const byte ContentTypeUpdateFlag = 0x04;
    private const byte NoCryptoFlag = 0x04;
    private const byte SciCompressExefsCodeFlag = 0x01;

    private const string EncryptedRemediationHint =
        "Provide a decrypted 3DS CIA/NCCH container. ArcProbe never searches for keys or performs decryption.";

    private const string UnsupportedRemediationHint =
        "Provide a valid decrypted NCCH content carrying the 'NCCH' header magic at offset 0x100.";

    private const string BoundaryRemediationHint =
        "Verify the NCCH header media unit, extended header length, section offsets/sizes, and non-overlapping layout.";

    private static ReadOnlySpan<byte> NcchMagic => "NCCH"u8;

    internal static async Task<NcchLayout> ReadLayoutAsync(
        IArchiveByteSource ciaSource,
        CiaContentRecord content,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ciaSource);
        ArgumentNullException.ThrowIfNull(content);
        cancellationToken.ThrowIfCancellationRequested();

        var location = $"content/{content.ContentId:x8}";

        if (content.Offset < 0 ||
            content.Length < 0 ||
            content.Offset > ciaSource.Length ||
            content.Length > ciaSource.Length - content.Offset)
        {
            throw new CiaFormatException(
                BoundaryDiagnosticCode,
                location,
                $"NCCH content range within source length {ciaSource.Length}",
                $"offset {content.Offset}, length {content.Length}",
                BoundaryRemediationHint);
        }

        if (content.Length < HeaderSize)
        {
            throw new CiaFormatException(
                BoundaryDiagnosticCode,
                location,
                $"at least 0x{HeaderSize:X} bytes for NCCH header",
                $"0x{content.Length:X} bytes",
                BoundaryRemediationHint);
        }

        var ncchSource = ciaSource.Slice(content.Offset, content.Length);
        var header = new byte[HeaderSize];
        await ReadExactAsync(ncchSource, 0, header, location, BoundaryDiagnosticCode, "NCCH header", cancellationToken)
            .ConfigureAwait(false);

        var hasMagic = header.AsSpan(MagicOffset, 4).SequenceEqual(NcchMagic);
        if (!hasMagic)
        {
            if (content.EncryptionState == TmdEncryptionState.Encrypted)
            {
                throw new CiaFormatException(
                    EncryptedDiagnosticCode,
                    location,
                    "decrypted NCCH content with 'NCCH' magic",
                    "NCCH magic is absent and TMD ContentType bit 0 indicates encrypted content",
                    EncryptedRemediationHint);
            }

            throw new CiaFormatException(
                UnsupportedDiagnosticCode,
                location,
                "'NCCH' magic at offset 0x100",
                "NCCH magic is absent and TMD ContentType bit 0 does not indicate encryption",
                UnsupportedRemediationHint);
        }

        var flags7 = header[Flags7Offset];
        var noCrypto = (flags7 & NoCryptoFlag) != 0;
        if (!noCrypto)
        {
            throw new CiaFormatException(
                EncryptedDiagnosticCode,
                location,
                "NCCH Flags[7] NoCrypto bit 2 set",
                $"NCCH Flags[7] is 0x{flags7:X2} with NoCrypto bit clear",
                EncryptedRemediationHint);
        }

        var warnings = ImmutableArray<Diagnostic>.Empty;
        if (content.EncryptionState == TmdEncryptionState.Encrypted)
        {
            warnings = ImmutableArray.Create(new Diagnostic(
                ContentMismatchDiagnosticCode,
                DiagnosticSeverity.Warning,
                location,
                "TMD ContentType bit 0 agrees with NCCH Flags[7] NoCrypto bit 2",
                "TMD ContentType bit 0 indicates encrypted, but NCCH header has valid magic and NoCrypto bit 2 set; using NCCH header evidence.",
                "Re-check the CIA TMD metadata if strict header consistency is expected."));
        }

        var kind = ClassifyKind(header[Flags5Offset]);
        var flags6 = header[Flags6Offset];
        if (flags6 > MaxMediaUnitShift)
        {
            throw new CiaFormatException(
                BoundaryDiagnosticCode,
                location,
                $"NCCH Flags[6] media-unit shift in [0, {MaxMediaUnitShift}]",
                $"Flags[6] is {flags6}",
                BoundaryRemediationHint);
        }

        var mediaUnit = ComputeCheckedMediaUnit(flags6, location);
        var headerContentSizeUnits = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(ContentSizeUnitsOffset, 4));
        var headerContentSizeBytes = MultiplyMediaUnits(headerContentSizeUnits, mediaUnit, "NCCH ContentSize", location);
        if (headerContentSizeBytes < HeaderSize || headerContentSizeBytes > content.Length)
        {
            throw new CiaFormatException(
                BoundaryDiagnosticCode,
                location,
                $"NCCH header ContentSize in [0x{HeaderSize:X}, 0x{content.Length:X}]",
                $"0x{headerContentSizeBytes:X}",
                BoundaryRemediationHint);
        }

        var exHeaderSizeBytes = (long)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(ExHeaderSizeBytesOffset, 4));
        if (exHeaderSizeBytes > headerContentSizeBytes - HeaderSize)
        {
            throw new CiaFormatException(
                BoundaryDiagnosticCode,
                location,
                $"ExHeader size <= 0x{headerContentSizeBytes - HeaderSize:X}",
                $"0x{exHeaderSizeBytes:X}",
                BoundaryRemediationHint);
        }

        var compressExefsCode = false;
        if (exHeaderSizeBytes > 0)
        {
            if (exHeaderSizeBytes < SciCompressExefsCodeOffset + 1)
            {
                throw new CiaFormatException(
                    BoundaryDiagnosticCode,
                    location,
                    $"ExHeader size >= 0x{SciCompressExefsCodeOffset + 1:X} when present",
                    $"0x{exHeaderSizeBytes:X}",
                    BoundaryRemediationHint);
            }

            var sciFlag = new byte[1];
            await ReadExactAsync(
                ncchSource,
                HeaderSize + SciCompressExefsCodeOffset,
                sciFlag,
                location,
                BoundaryDiagnosticCode,
                "ExHeader SCI flags byte",
                cancellationToken).ConfigureAwait(false);
            compressExefsCode = (sciFlag[0] & SciCompressExefsCodeFlag) != 0;
        }

        var plain = ReadSection(header, PlainRegionOffset, PlainRegionSizeOffset, mediaUnit, headerContentSizeBytes, "Plain", location);
        var logo = ReadSection(header, LogoRegionOffset, LogoRegionSizeOffset, mediaUnit, headerContentSizeBytes, "Logo", location);
        var exeFs = ReadSection(header, ExeFsRegionOffset, ExeFsRegionSizeOffset, mediaUnit, headerContentSizeBytes, "ExeFS", location);
        var romFs = ReadSection(header, RomFsRegionOffset, RomFsRegionSizeOffset, mediaUnit, headerContentSizeBytes, "RomFS", location);

        ValidateHashRegionSize(header, ExeFsHashRegionSizeOffset, mediaUnit, exeFs.Length, "ExeFS", location);
        ValidateHashRegionSize(header, RomFsHashRegionSizeOffset, mediaUnit, romFs.Length, "RomFS", location);

        ValidateNoOverlap(
            headerContentSizeBytes,
            exHeaderSizeBytes,
            plain,
            logo,
            exeFs,
            romFs,
            location);

        return new NcchLayout(
            content.Offset,
            headerContentSizeBytes,
            exeFs.Offset,
            exeFs.Length,
            romFs.Offset,
            romFs.Length,
            kind,
            NcchEncryptionState.Decrypted,
            compressExefsCode)
        {
            Warnings = warnings,
        };
    }

    internal static async Task ReadExactAsync(
        IArchiveByteSource source,
        long offset,
        Memory<byte> destination,
        string location,
        string diagnosticCode,
        string description,
        CancellationToken cancellationToken)
    {
        var totalRead = 0;
        while (totalRead < destination.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = await source
                .ReadAtAsync(checked(offset + totalRead), destination[totalRead..], cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                throw new CiaFormatException(
                    diagnosticCode,
                    location,
                    $"{destination.Length} bytes for {description}",
                    $"truncated read after {totalRead} bytes at offset 0x{offset:X}",
                    BoundaryRemediationHint);
            }

            totalRead += read;
        }
    }

    private static NcchKind ClassifyKind(byte flags5)
    {
        if ((flags5 & ContentTypeUpdateFlag) != 0)
        {
            return NcchKind.Update;
        }

        if ((flags5 & ContentTypeExecutableFlag) != 0)
        {
            return NcchKind.Executable;
        }

        if ((flags5 & ContentTypeDataFlag) != 0)
        {
            return NcchKind.Data;
        }

        return NcchKind.Unknown;
    }

    private static long ComputeCheckedMediaUnit(byte flags6, string location)
    {
        try
        {
            var scale = 1L << flags6;
            return checked(BaseMediaUnit * scale);
        }
        catch (OverflowException ex)
        {
            throw new CiaFormatException(
                BoundaryDiagnosticCode,
                location,
                "media unit size that fits in signed 64-bit integer",
                $"overflow for Flags[6]={flags6}",
                BoundaryRemediationHint,
                ex);
        }
    }

    private static long MultiplyMediaUnits(uint units, long mediaUnit, string fieldName, string location)
    {
        try
        {
            return checked((long)units * mediaUnit);
        }
        catch (OverflowException ex)
        {
            throw new CiaFormatException(
                BoundaryDiagnosticCode,
                location,
                $"{fieldName} byte value that fits in signed 64-bit integer",
                $"overflow for {units} units * 0x{mediaUnit:X}",
                BoundaryRemediationHint,
                ex);
        }
    }

    private static SectionRange ReadSection(
        ReadOnlySpan<byte> header,
        int offsetField,
        int sizeField,
        long mediaUnit,
        long contentLength,
        string sectionName,
        string location)
    {
        var sizeUnits = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(sizeField, 4));
        if (sizeUnits == 0)
        {
            return new SectionRange(sectionName, 0, 0);
        }

        var offsetUnits = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(offsetField, 4));
        var offsetBytes = MultiplyMediaUnits(offsetUnits, mediaUnit, $"{sectionName} offset", location);
        var lengthBytes = MultiplyMediaUnits(sizeUnits, mediaUnit, $"{sectionName} size", location);

        if (offsetBytes < HeaderSize || offsetBytes > contentLength || lengthBytes > contentLength - offsetBytes)
        {
            throw new CiaFormatException(
                BoundaryDiagnosticCode,
                location,
                $"{sectionName} range within [0x{HeaderSize:X}, 0x{contentLength:X}]",
                $"offset 0x{offsetBytes:X}, length 0x{lengthBytes:X}",
                BoundaryRemediationHint);
        }

        return new SectionRange(sectionName, offsetBytes, lengthBytes);
    }

    private static void ValidateHashRegionSize(
        ReadOnlySpan<byte> header,
        int hashRegionFieldOffset,
        long mediaUnit,
        long sectionLength,
        string sectionName,
        string location)
    {
        var hashUnits = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(hashRegionFieldOffset, 4));
        if (hashUnits == 0)
        {
            return;
        }

        var hashBytes = MultiplyMediaUnits(hashUnits, mediaUnit, $"{sectionName} hash region size", location);
        if (sectionLength > 0 && hashBytes > sectionLength)
        {
            throw new CiaFormatException(
                BoundaryDiagnosticCode,
                location,
                $"{sectionName} hash region size <= 0x{sectionLength:X}",
                $"0x{hashBytes:X}",
                BoundaryRemediationHint);
        }
    }

    private static void ValidateNoOverlap(
        long contentLength,
        long exHeaderSizeBytes,
        SectionRange plain,
        SectionRange logo,
        SectionRange exeFs,
        SectionRange romFs,
        string location)
    {
        var regions = new List<SectionRange>(6)
        {
            new("Header", 0, HeaderSize),
        };

        if (exHeaderSizeBytes > 0)
        {
            regions.Add(new SectionRange("ExHeader", HeaderSize, exHeaderSizeBytes));
        }

        if (plain.Length > 0)
        {
            regions.Add(plain);
        }

        if (logo.Length > 0)
        {
            regions.Add(logo);
        }

        if (exeFs.Length > 0)
        {
            regions.Add(exeFs);
        }

        if (romFs.Length > 0)
        {
            regions.Add(romFs);
        }

        regions.Sort(static (left, right) => left.Offset.CompareTo(right.Offset));

        for (var i = 0; i < regions.Count; i++)
        {
            var current = regions[i];
            if (current.Offset < 0 || current.Length < 0 || current.Offset > contentLength || current.Length > contentLength - current.Offset)
            {
                throw new CiaFormatException(
                    BoundaryDiagnosticCode,
                    location,
                    $"NCCH section within decoded ContentSize 0x{contentLength:X}",
                    $"{current.Name} [0x{current.Offset:X}, length 0x{current.Length:X})",
                    BoundaryRemediationHint);
            }

            if (i == 0)
            {
                continue;
            }

            var previous = regions[i - 1];
            var previousEnd = checked(previous.Offset + previous.Length);
            if (current.Offset < previousEnd)
            {
                throw new CiaFormatException(
                    BoundaryDiagnosticCode,
                    location,
                    "non-overlapping NCCH sections",
                    $"{previous.Name} [0x{previous.Offset:X}, 0x{previousEnd:X}) overlaps {current.Name} [0x{current.Offset:X}, 0x{checked(current.Offset + current.Length):X})",
                    BoundaryRemediationHint);
            }
        }
    }

    private readonly record struct SectionRange(string Name, long Offset, long Length);
}
