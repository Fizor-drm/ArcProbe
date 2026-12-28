using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Inspectors.CfgBin;

public sealed class CfgBinInspector : IInspector
{
    private readonly IReadOnlyList<BattleCommandRelationshipRule> _relationshipRules;

    public CfgBinInspector(params BattleCommandRelationshipRule[]? relationshipRules)
    {
        _relationshipRules = Array.AsReadOnly(relationshipRules?.ToArray() ?? []);
    }

    public async Task<IReadOnlyList<Diagnostic>> InspectAsync(
        InspectionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        byte[] bytes;
        await using (var stream = await context.Vfs.OpenReadAsync(context.VirtualPath, cancellationToken))
        {
            bytes = await CfgBinReaderCore.ReadBytesAsync(stream, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var document = SelectReader(bytes).Parse(bytes);
        var diagnostics = new List<Diagnostic>();
        foreach (var issue in document.StructuralIssues)
        {
            diagnostics.Add(new Diagnostic(
                issue.Code,
                DiagnosticSeverity.Error,
                CfgBinDiagnosticFormatting.Location(context.VirtualPath, issue.Offset),
                issue.Expected,
                issue.Actual,
                issue.RemediationHint));
        }

        if (document.ParseStatus.CanLintLayout)
        {
            diagnostics.AddRange(AlignmentLinter.Lint(document, context.VirtualPath));
            diagnostics.AddRange(AlignmentLinter.LintPadding(document, context.VirtualPath));
        }

        if (document.ParseStatus.CanLintEntries)
        {
            diagnostics.AddRange(TypeDescriptorValidator.Validate(document, context.VirtualPath));
            diagnostics.AddRange(StringTableValidator.Validate(document, context.VirtualPath));
            diagnostics.AddRange(BattleCommandRelationshipChecker.Check(
                document,
                _relationshipRules,
                context.VirtualPath));
        }

        return Array.AsReadOnly(diagnostics.ToArray());
    }

    private static ICfgBinDocumentReader SelectReader(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 4 && bytes[..4].SequenceEqual("RDBN"u8))
        {
            return new RdbnDocumentReader();
        }

        return new T2bDocumentReader();
    }

    private interface ICfgBinDocumentReader
    {
        CfgBinDocument Parse(ReadOnlyMemory<byte> bytes);
    }

    private sealed class T2bDocumentReader : ICfgBinDocumentReader
    {
        public CfgBinDocument Parse(ReadOnlyMemory<byte> bytes) => new T2bReader().Parse(bytes);
    }

    private sealed class RdbnDocumentReader : ICfgBinDocumentReader
    {
        public CfgBinDocument Parse(ReadOnlyMemory<byte> bytes) => new RdbnReader().Parse(bytes);
    }
}
