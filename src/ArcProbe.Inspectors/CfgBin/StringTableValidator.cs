using System.Text;
using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Inspectors.CfgBin;

public static class StringTableValidator
{
    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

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
            for (var referenceIndex = 0; referenceIndex < entry.StringOffsets.Count; referenceIndex++)
            {
                var tableOffset = entry.StringOffsets[referenceIndex];
                var referenceOffset = checked(
                    entry.StringReferenceOffset + (referenceIndex * sizeof(uint)));
                if (tableOffset >= (uint)table.Length)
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
                if (offset > 0 && table[offset - 1] != 0)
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
                if (!IsValidUtf8(encodedString) && !IsValidShiftJis(encodedString))
                {
                    diagnostics.Add(new Diagnostic(
                        CfgBinDiagnosticFormatting.Prefix(document.Format) + "-STRING-001",
                        DiagnosticSeverity.Error,
                        CfgBinDiagnosticFormatting.Location(virtualPath, referenceOffset),
                        "valid UTF-8 or Shift-JIS string bytes",
                        FormattableString.Invariant($"invalid byte sequence at string offset 0x{tableOffset:X8}"),
                        "Re-encode the complete string as valid UTF-8 or Shift-JIS."));
                }
            }
        }

        return diagnostics;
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
}
