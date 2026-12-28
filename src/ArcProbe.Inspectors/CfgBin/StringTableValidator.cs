using System.Text;
using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Inspectors.CfgBin;

public static class StringTableValidator
{
    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);
    private static readonly Encoding StrictShiftJis = CreateStrictShiftJis();

    public static IReadOnlyList<Diagnostic> Validate(
        CfgBinDocument document,
        string virtualPath)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);

        var diagnostics = new List<Diagnostic>();
        var table = document.StringTableBytes.Span;
        foreach (var entry in document.Entries.OrderBy(entry => entry.Index))
        {
            foreach (var reference in entry.StringReferences)
            {
                var tableOffset = reference.Value;
                var referenceOffset = reference.Offset;
                if (tableOffset == -1)
                {
                    continue;
                }

                if (tableOffset < 0 || tableOffset >= table.Length)
                {
                    diagnostics.Add(new Diagnostic(
                        CfgBinDiagnosticFormatting.Prefix(document.Format) + "-STRING-001",
                        DiagnosticSeverity.Error,
                        CfgBinDiagnosticFormatting.Location(virtualPath, referenceOffset),
                        $"string offset inside the {table.Length}-byte string table",
                        $"string offset {FormattableString.Invariant($"0x{tableOffset:X8}")}",
                        "Point the string reference at a NUL-delimited string in the string table."));
                    continue;
                }

                var offset = (int)tableOffset;
                if (!document.StringLayout.AllowsSharedSuffixes && offset > 0 && table[offset - 1] != 0)
                {
                    diagnostics.Add(new Diagnostic(
                        CfgBinDiagnosticFormatting.Prefix(document.Format) + "-STRING-001",
                        DiagnosticSeverity.Error,
                        CfgBinDiagnosticFormatting.Location(virtualPath, referenceOffset),
                        "string offset immediately after a NUL boundary (or at offset 0)",
                        FormattableString.Invariant($"string offset 0x{tableOffset:X8} follows byte 0x{table[offset - 1]:X2}"),
                        "Reference the beginning of a NUL-delimited string rather than an interior byte."));
                    continue;
                }

                if (document.StringLayout.AllowsSharedSuffixes &&
                    offset > 0 &&
                    table[offset - 1] != 0 &&
                    !IsCharacterBoundary(table, offset, document.TextEncoding))
                {
                    diagnostics.Add(new Diagnostic(
                        CfgBinDiagnosticFormatting.Prefix(document.Format) + "-STRING-001",
                        DiagnosticSeverity.Error,
                        CfgBinDiagnosticFormatting.Location(virtualPath, referenceOffset),
                        "a shared string offset at an encoded-character boundary",
                        FormattableString.Invariant($"string offset 0x{tableOffset:X8} splits an encoded character"),
                        "Move the shared suffix offset to the first byte of an encoded character."));
                    continue;
                }

                var terminator = table[offset..].IndexOf((byte)0);
                if (terminator < 0)
                {
                    diagnostics.Add(new Diagnostic(
                        CfgBinDiagnosticFormatting.Prefix(document.Format) + "-STRING-001",
                        DiagnosticSeverity.Error,
                        CfgBinDiagnosticFormatting.Location(virtualPath, referenceOffset),
                        "a NUL-terminated string before the end of the string table",
                        "string reaches the end of the table without a NUL terminator",
                        "Restore the string terminator and keep all references inside the table."));
                    continue;
                }

                var encodedString = table.Slice(offset, terminator);
                if (!IsValidEncoding(document.TextEncoding, encodedString))
                {
                    var expectedEncoding = document.TextEncoding switch
                    {
                        CfgBinTextEncoding.ShiftJis => "valid CP932/Shift-JIS string bytes",
                        CfgBinTextEncoding.Utf8 => "valid UTF-8 string bytes",
                        _ => "valid UTF-8 or Shift-JIS string bytes",
                    };
                    diagnostics.Add(new Diagnostic(
                        CfgBinDiagnosticFormatting.Prefix(document.Format) + "-STRING-001",
                        DiagnosticSeverity.Error,
                        CfgBinDiagnosticFormatting.Location(virtualPath, referenceOffset),
                        expectedEncoding,
                        FormattableString.Invariant($"invalid byte sequence at string offset 0x{tableOffset:X8}"),
                        "Re-encode the complete string with the encoding declared by the CfgBin metadata."));
                }
            }
        }

        return diagnostics;
    }

    private static bool IsValidEncoding(CfgBinTextEncoding encoding, ReadOnlySpan<byte> bytes)
    {
        try
        {
            switch (encoding)
            {
                case CfgBinTextEncoding.ShiftJis:
                    _ = StrictShiftJis.GetCharCount(bytes);
                    return true;
                case CfgBinTextEncoding.Utf8:
                    _ = StrictUtf8.GetCharCount(bytes);
                    return true;
                default:
                    return IsValidUtf8(bytes) || IsValidShiftJis(bytes);
            }
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static bool IsCharacterBoundary(
        ReadOnlySpan<byte> table,
        int offset,
        CfgBinTextEncoding encoding)
    {
        var segmentStart = offset - 1;
        while (segmentStart >= 0 && table[segmentStart] != 0)
        {
            segmentStart--;
        }

        segmentStart++;
        return IsValidEncoding(encoding, table[segmentStart..offset]);
    }

    private static bool IsValidUtf8(ReadOnlySpan<byte> bytes)
    {
        try
        {
            _ = StrictUtf8.GetCharCount(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static bool IsValidShiftJis(ReadOnlySpan<byte> bytes)
    {
        var index = 0;
        while (index < bytes.Length)
        {
            var value = bytes[index++];
            if (value <= 0x7F || value is >= 0xA1 and <= 0xDF)
            {
                continue;
            }

            if (value is not (>= 0x81 and <= 0x9F) and not (>= 0xE0 and <= 0xFC))
            {
                return false;
            }

            if (index >= bytes.Length)
            {
                return false;
            }

            var trail = bytes[index++];
            if (trail is not (>= 0x40 and <= 0x7E) and not (>= 0x80 and <= 0xFC))
            {
                return false;
            }
        }

        return true;
    }

    private static Encoding CreateStrictShiftJis()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(
            932,
            EncoderFallback.ExceptionFallback,
            DecoderFallback.ExceptionFallback);
    }
}
