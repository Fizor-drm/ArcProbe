using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Inspectors.CfgBin;

public static class TypeDescriptorValidator
{
    private const byte ReservedDescriptor = 0b11;

    public static IReadOnlyList<Diagnostic> Validate(
        CfgBinDocument document,
        string virtualPath)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);

        var diagnostics = new List<Diagnostic>();
        foreach (var entry in document.Entries.OrderBy(entry => entry.Index))
        {
            var expectedByteCount = (entry.ParameterCount + 3) / 4;
            if (entry.DescriptorBytes.Length != expectedByteCount)
            {
                diagnostics.Add(new Diagnostic(
                    CfgBinDiagnosticFormatting.Prefix(document.Format) + "-TYPE-001",
                    DiagnosticSeverity.Error,
                    CfgBinDiagnosticFormatting.Location(virtualPath, entry.RecordOffset + 12),
                    $"{expectedByteCount} descriptor bytes for {entry.ParameterCount} parameters (four 2-bit descriptors per byte)",
                    $"{entry.DescriptorBytes.Length} descriptor bytes",
                    "Regenerate the packed 2-bit descriptor sequence from the entry's actual parameter count."));
            }

            var descriptorBytes = entry.DescriptorBytes.Span;
            var parameterCount = Math.Min(
                (int)entry.ParameterCount,
                descriptorBytes.Length * 4);
            for (var parameterIndex = 0; parameterIndex < parameterCount; parameterIndex++)
            {
                var descriptor = (byte)((descriptorBytes[parameterIndex / 4] >> ((parameterIndex % 4) * 2)) & 0b11);
                if (descriptor != ReservedDescriptor)
                {
                    continue;
                }

                diagnostics.Add(new Diagnostic(
                    CfgBinDiagnosticFormatting.Prefix(document.Format) + "-TYPE-002",
                    DiagnosticSeverity.Error,
                    CfgBinDiagnosticFormatting.Location(
                        virtualPath,
                        entry.DescriptorOffset + (parameterIndex / 4)),
                    "a defined 2-bit parameter descriptor (00 String, 01 Int, or 10 Float)",
                    $"reserved descriptor 11 for parameter {parameterIndex}",
                    "Replace the reserved descriptor bits with the parameter's actual type."));
            }
        }

        return diagnostics;
    }
}
