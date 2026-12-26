using System.Collections.ObjectModel;

namespace ArcProbe.Domain.Contracts;

internal static class ContractCollections
{
    public static IReadOnlyList<T> Copy<T>(IEnumerable<T> items, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(items, parameterName);
        return Array.AsReadOnly(items.ToArray());
    }

    public static IReadOnlyDictionary<string, string> Copy(
        IReadOnlyDictionary<string, string> values,
        string parameterName)
    {
        ArgumentNullException.ThrowIfNull(values, parameterName);
        return new ReadOnlyDictionary<string, string>(
            new Dictionary<string, string>(values, StringComparer.Ordinal));
    }
}
