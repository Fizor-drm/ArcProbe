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
        var document = ParseDocument(bytes);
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

    private static CfgBinDocument ParseDocument(ReadOnlyMemory<byte> bytes)
    {
        var span = bytes.Span;
        if (Level5CfgBinaryCodec.HasCompleteSyntheticT2bContract(span))
        {
            return new T2bReader().Parse(bytes);
        }

        if (Level5CfgBinaryCodec.HasCompleteSyntheticRdbnContract(span))
        {
            return new RdbnReader().Parse(bytes);
        }

        var codec = new Level5CfgBinaryCodec();
        if (span.Length >= 4 && span[..4].SequenceEqual("RDBN"u8))
        {
            return codec.ParseUnsupportedRdbn(bytes);
        }

        if (Level5CfgBinaryCodec.TryParseRealLayoutEvidence(bytes, out var document))
        {
            return document;
        }

        if (span.Length >= 4 && span[..4].SequenceEqual("T2B\0"u8))
        {
            return codec.ParseUnsupportedT2b(bytes);
        }

        return codec.ParseUnsupportedHeader(bytes);
    }
}
