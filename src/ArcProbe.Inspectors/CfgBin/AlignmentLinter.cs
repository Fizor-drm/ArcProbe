using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Inspectors.CfgBin;

public static class AlignmentLinter
{
    private const int Alignment = 16;

    public static IReadOnlyList<Diagnostic> Lint(
        CfgBinDocument document,
        string virtualPath)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);

        var boundaries = new (string Name, int Offset)[]
        {
            ("entry region start", document.EntryRegionOffset),
            ("entry region end", checked(document.EntryRegionOffset + document.EntryRegionLength)),
            ("string table start", document.StringTableOffset),
            ("string table end", checked(document.StringTableOffset + document.StringTableLength)),
            ("footer start", document.FooterOffset),
            ("file length", document.OriginalBytes.Length),
        };
        var misaligned = boundaries
            .Where(boundary => boundary.Offset % Alignment != 0)
            .ToArray();

        if (misaligned.Length == 0)
        {
            return [];
        }

        var anchor = misaligned.Min(boundary => boundary.Offset);
        var actual = string.Join(
            "; ",
            misaligned.Select(boundary => FormattableString.Invariant(
                $"{boundary.Name} at 0x{boundary.Offset:X8} (misaligned by {boundary.Offset % Alignment} bytes)")));
        var diagnostic = new Diagnostic(
            CfgBinDiagnosticFormatting.Prefix(document.Format) + "-ALIGN-001",
            DiagnosticSeverity.Error,
            CfgBinDiagnosticFormatting.Location(virtualPath, anchor),
            "all CfgBin section starts and ends, the footer start, and file length aligned to 16-byte boundaries",
            actual,
            "Pad the affected region with 0xFF bytes to the next 16-byte boundary before writing the footer.");
        return [diagnostic];
    }

    public static IReadOnlyList<Diagnostic> LintPadding(
        CfgBinDocument document,
        string virtualPath)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);

        var diagnostics = new List<Diagnostic>();
        foreach (var region in document.PaddingRegions.OrderBy(region => region.Offset))
        {
            var firstInvalidIndex = -1;
            for (var index = 0; index < region.Bytes.Length; index++)
            {
                if (region.Bytes.Span[index] != 0xFF)
                {
                    firstInvalidIndex = index;
                    break;
                }
            }

            if (firstInvalidIndex < 0)
            {
                continue;
            }

            var invalidOffset = checked(region.Offset + firstInvalidIndex);
            var actual = FormattableString.Invariant($"padding byte 0x{region.Bytes.Span[firstInvalidIndex]:X2}");
            diagnostics.Add(new Diagnostic(
                CfgBinDiagnosticFormatting.Prefix(document.Format) + "-PADDING-001",
                DiagnosticSeverity.Warning,
                CfgBinDiagnosticFormatting.Location(virtualPath, invalidOffset),
                "alignment padding bytes are 0xFF",
                actual,
                $"Replace the {region.Kind} padding bytes with 0xFF without changing region offsets."));
        }

        return diagnostics;
    }
}
