namespace KanbanFlow.Services;

/// <summary>One ordered company section of projects returned by <see cref="ProjectCompanyHelper.GroupByCompany{T}"/>.</summary>
public sealed record CompanyGroup<T>(string Key, string Label, bool IsUnassigned, IReadOnlyList<T> Items);

/// <summary>Validates, normalizes, and groups projects by optional company/organization metadata.</summary>
public static class ProjectCompanyHelper
{
    public const int MaxLength = 120;
    // KF-44: the same words the Organization dropdown uses for a project with none.
    public const string UnassignedLabel = "No organization";

    /// <summary>
    /// Validates and normalizes an optional company name (trims whitespace; blanks become <c>null</c>).
    /// Rejects control characters and names exceeding <see cref="MaxLength"/> characters.
    /// </summary>
    public static bool TryNormalize(string? value, out string? normalized, out string? error)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            normalized = null;
            error = null;
            return true;
        }

        var trimmed = value.Trim();
        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch))
            {
                normalized = null;
                error = "Company cannot contain control characters.";
                return false;
            }
        }

        if (trimmed.Length > MaxLength)
        {
            normalized = null;
            error = $"Company must be at most {MaxLength} characters.";
            return false;
        }

        normalized = trimmed;
        error = null;
        return true;
    }

    /// <summary>
    /// Groups items by normalized company name (case-insensitive), preserving the dominant/first
    /// casing per group, sorting named companies alphabetically, and placing unassigned items last.
    /// </summary>
    public static IReadOnlyList<CompanyGroup<T>> GroupByCompany<T>(
        IEnumerable<T> items,
        Func<T, string?> companySelector)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(companySelector);

        var namedBuckets = new Dictionary<string, List<(string RawLabel, T Item)>>(StringComparer.OrdinalIgnoreCase);
        var unassigned = new List<T>();

        foreach (var item in items)
        {
            var raw = companySelector(item);
            if (string.IsNullOrWhiteSpace(raw))
            {
                unassigned.Add(item);
                continue;
            }

            var trimmed = raw.Trim();
            if (!namedBuckets.TryGetValue(trimmed, out var bucket))
            {
                bucket = [];
                namedBuckets[trimmed] = bucket;
            }
            bucket.Add((trimmed, item));
        }

        var groups = new List<CompanyGroup<T>>(namedBuckets.Count + (unassigned.Count > 0 ? 1 : 0));
        foreach (var bucket in namedBuckets.Values)
        {
            var displayLabel = ResolvePreferredLabel(bucket);
            groups.Add(new CompanyGroup<T>(
                displayLabel,
                displayLabel,
                IsUnassigned: false,
                bucket.Select(x => x.Item).ToList()));
        }

        groups.Sort(static (a, b) =>
        {
            var cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Label, b.Label);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Label, b.Label);
        });

        if (unassigned.Count > 0)
        {
            groups.Add(new CompanyGroup<T>(
                string.Empty,
                UnassignedLabel,
                IsUnassigned: true,
                unassigned));
        }

        return groups;
    }

    /// <summary>
    /// Returns distinct normalized company labels in alphabetical order for filter pills and inputs.
    /// </summary>
    public static IReadOnlyList<string> DistinctCompanies(IEnumerable<string?> companies) =>
        GroupByCompany(companies.Where(static c => !string.IsNullOrWhiteSpace(c)), static c => c)
            .Where(static g => !g.IsUnassigned)
            .Select(static g => g.Label)
            .ToList();

    private static string ResolvePreferredLabel<T>(List<(string RawLabel, T Item)> bucket)
    {
        var counts = new Dictionary<string, (int Count, int FirstIndex)>(StringComparer.Ordinal);
        for (var i = 0; i < bucket.Count; i++)
        {
            var label = bucket[i].RawLabel;
            if (counts.TryGetValue(label, out var existing))
                counts[label] = (existing.Count + 1, existing.FirstIndex);
            else
                counts[label] = (1, i);
        }

        return counts
            .OrderByDescending(kv => kv.Value.Count)
            .ThenBy(kv => kv.Value.FirstIndex)
            .First()
            .Key;
    }
}
