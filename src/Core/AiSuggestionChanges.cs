namespace FileLibrary.Core;

/// <summary>Review-list prediction only; the store rechecks the current state in its write transaction.</summary>
public static class AiSuggestionChanges
{
    public static bool HasChanges(AiTarget target, IReadOnlyList<string> tags, string? group, string? newName,
        IReadOnlyDictionary<string, string>? groupNames = null)
    {
        if (newName is not null)
            return !string.Equals(target.File.Name, newName, StringComparison.OrdinalIgnoreCase);
        var existing = target.File.Tags.Split([',', '，', ';', '；', '\n', '\r'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (tags.Any(tag => !existing.Contains(tag.Trim()))) return true;
        if (string.IsNullOrWhiteSpace(group)) return false;
        return groupNames is null || !target.GroupIds.Any(id => groupNames.TryGetValue(id, out var name)
            && SearchLanguage.Normalize(name) == SearchLanguage.Normalize(group));
    }
}
