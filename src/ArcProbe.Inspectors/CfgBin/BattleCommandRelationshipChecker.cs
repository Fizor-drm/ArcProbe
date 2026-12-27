using ArcProbe.Domain.Diagnostics;

namespace ArcProbe.Inspectors.CfgBin;

public sealed record BattleCommandRelationshipRule
{
    public BattleCommandRelationshipRule(
        int entryIndex,
        int expectedParentId,
        IReadOnlyList<int>? expectedChildIndexes = null,
        int? expectedChildCount = null)
    {
        if (expectedChildIndexes is not null)
        {
            ArgumentNullException.ThrowIfNull(expectedChildIndexes);
        }

        EntryIndex = entryIndex;
        ExpectedParentId = expectedParentId;
        ExpectedChildIndexes = Array.AsReadOnly(expectedChildIndexes?.ToArray() ?? []);
        ExpectedChildCount = expectedChildCount ?? ExpectedChildIndexes.Count;
        if (ExpectedChildCount < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(expectedChildCount),
                ExpectedChildCount,
                "A battle command child count cannot be negative.");
        }
    }

    public int EntryIndex { get; }

    public int ExpectedParentId { get; }

    public IReadOnlyList<int> ExpectedChildIndexes { get; }

    public int ExpectedChildCount { get; }
}

public static class BattleCommandRelationshipChecker
{
    public static IReadOnlyList<Diagnostic> Check(
        CfgBinDocument document,
        IReadOnlyList<BattleCommandRelationshipRule> rules,
        string virtualPath)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);

        var entriesByIndex = document.Entries.ToDictionary(entry => entry.Index);
        var diagnostics = new List<Diagnostic>();
        foreach (var rule in rules.OrderBy(rule => rule.EntryIndex))
        {
            if (!entriesByIndex.TryGetValue(rule.EntryIndex, out var entry))
            {
                diagnostics.Add(new Diagnostic(
                    CfgBinDiagnosticFormatting.Prefix(document.Format) + "-RELATION-ENTRY-001",
                    DiagnosticSeverity.Error,
                    CfgBinDiagnosticFormatting.Location(virtualPath, document.EntryRegionOffset),
                    $"battle command entry index {rule.EntryIndex}",
                    "entry is absent from the parsed CfgBin entry region",
                    "Restore the referenced battle command entry or update the supplied relationship rule."));
                continue;
            }

            if (entry.ParentId != rule.ExpectedParentId)
            {
                diagnostics.Add(new Diagnostic(
                    CfgBinDiagnosticFormatting.Prefix(document.Format) + "-RELATION-PARENT-001",
                    DiagnosticSeverity.Error,
                    CfgBinDiagnosticFormatting.Location(virtualPath, entry.RecordOffset + 4),
                    $"parent ID {rule.ExpectedParentId}",
                    $"parent ID {entry.ParentId}",
                    "Restore the parent command ID required by the supplied profile rule."));
            }

            if (!entry.ChildIndexes.SequenceEqual(rule.ExpectedChildIndexes))
            {
                diagnostics.Add(new Diagnostic(
                    CfgBinDiagnosticFormatting.Prefix(document.Format) + "-RELATION-CHILDREN-001",
                    DiagnosticSeverity.Error,
                    CfgBinDiagnosticFormatting.Location(virtualPath, entry.ChildIndexesOffset),
                    $"child indexes [{string.Join(", ", rule.ExpectedChildIndexes)}]",
                    $"child indexes [{string.Join(", ", entry.ChildIndexes)}]",
                    "Restore the child command indexes and their profile-defined order."));
            }

            var countMismatch = entry.DeclaredChildCount != entry.ActualChildCount ||
                entry.ActualChildCount != rule.ExpectedChildCount;
            if (countMismatch)
            {
                diagnostics.Add(new Diagnostic(
                    CfgBinDiagnosticFormatting.Prefix(document.Format) + "-RELATION-COUNT-001",
                    DiagnosticSeverity.Error,
                    CfgBinDiagnosticFormatting.Location(virtualPath, entry.RecordOffset + 8),
                    $"declared child count {rule.ExpectedChildCount}, actual child count {rule.ExpectedChildCount}",
                    $"declared child count {entry.DeclaredChildCount}, actual child count {entry.ActualChildCount}",
                    "Write the actual child index count to both the declared count and profile rule expectation."));
            }
        }

        return diagnostics;
    }

    public static IReadOnlyList<Diagnostic> Check(
        CfgBinDocument document,
        BattleCommandRelationshipRule rule,
        string virtualPath)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return Check(document, [rule], virtualPath);
    }
}
